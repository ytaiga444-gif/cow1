using Cow.Browser.Cdp;
using Cow.Core;
using Cow.Core.Chat;
using Cow.Core.Files;
using Cow.Core.Proposals;
using Cow.Core.Sites;

namespace Cow.App;

/// <summary>
/// メイン画面: 作業フォルダ（添付するファイルの選択）・会話・ファイル提案（差分確認→適用→元に戻す）。
/// </summary>
public sealed class MainForm : Form
{
    private readonly AppSettings _settings;
    private readonly List<SiteDefinition> _sites;
    private readonly FileLogger _log;
    private readonly UserState _state;
    private readonly SessionRecorder _recorder = new(); // 会話とログを作業フォルダの .cow/sessions に残す
    private PromptBuilder _prompt = new("", PromptBuilder.DefaultReminder); // 選んだテンプレートで作り直す

    private CdpBrowserDriver? _driver;
    private CopilotSession? _session;
    private CancellationTokenSource? _cts;

    private Workspace? _workspace;
    private readonly Dictionary<string, long> _attachments = new(StringComparer.OrdinalIgnoreCase); // 相対パス → バイト数（文字数の概算用。中身は送信の直前に読む）
    private List<PlannedChange> _plan = [];
    private bool _treeUpdating;
    private List<string>? _treeFiles;            // ツリーに表示中の一覧（null = 次の更新で必ず作り直す）
    private bool _refreshPending;                // 処理中に更新の要求があった（終わったら更新する）
    private bool _refreshFailed;                 // 一覧の取得に失敗中（自動更新のたびに同じ警告を出さないため）

    // ---- UI ----
    private readonly ToolStripComboBox _cmbSite = new() { DropDownStyle = ComboBoxStyle.DropDownList, AutoSize = false, Width = 200 };
    private readonly ToolStripButton _btnConnect = new("接続");
    private readonly ToolStripButton _btnNewChat = new("新しい会話");
    private readonly ToolStripButton _btnShowBrowser = new("ブラウザを表示");
    private readonly ToolStripButton _btnWorkspace = new("作業フォルダ…");
    private readonly ToolStripButton _btnUndo = new("元に戻す（直前の適用）");
    private readonly ToolStripDropDownButton _btnTools = new("診断");
    private readonly ToolStripButton _btnCancel = new("中断") { Enabled = false };

    private readonly SafeCheckTreeView _tree = new() { Dock = DockStyle.Fill, CheckBoxes = true, HideSelection = false, BorderStyle = BorderStyle.None };
    private readonly Label _lblWorkspace = new() { Dock = DockStyle.Top, Height = 46, AutoEllipsis = true, Padding = new Padding(4), Text = "作業フォルダ: （未選択）" };
    private readonly Label _lblAttach = new() { Dock = DockStyle.Bottom, Height = 22, Padding = new Padding(4, 3, 0, 0), Text = "添付: なし" };

    // 読み終わる前に消えないよう、表示時間は最長にする
    private readonly ToolTip _attachTip = new() { AutoPopDelay = short.MaxValue, InitialDelay = 200, ToolTipTitle = "☑ チェックしたファイルを、次の送信に添付します" };
    private const string AttachHelp =
        "・内容は送信の直前に読み込みます\n・送信後もチェックは残ります\n\n一覧は、この画面に戻ると自動で更新されます（F5 で手動更新）";

    private readonly RichTextBox _chat = NewViewer();
    private readonly RichTextBox _logView = NewViewer();

    private readonly NoToggleListView _lvPlan = new()
    {
        Dock = DockStyle.Fill, View = View.Details, CheckBoxes = true, FullRowSelect = true, GridLines = true, HideSelection = false,
    };
    private readonly Button _btnDiff = new() { Text = "差分を表示", AutoSize = true };
    private readonly Button _btnApply = new() { Text = "チェックしたファイルを適用", AutoSize = true };
    private readonly Button _btnDiscard = new() { Text = "破棄", AutoSize = true };
    private readonly CheckBox _chkSkipConfirm = new() { Text = "確認メッセージを省略", AutoSize = true }; // 作業フォルダごとに覚える
    private readonly SplitContainer _splitChatPlan = new() { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal, Panel2Collapsed = true };

    private readonly TextBox _input = new()
    {
        Multiline = true, ScrollBars = ScrollBars.Vertical, AcceptsReturn = true, Dock = DockStyle.Fill,
        Font = new Font("Yu Gothic UI", 10f), PlaceholderText = "Copilot への依頼（Ctrl+Enter で送信）",
    };
    private readonly Button _btnSend = new() { Text = "送信", Dock = DockStyle.Top, Height = 34 };
    private readonly Button _btnPreview = new() { Text = "送信内容を確認…", Dock = DockStyle.Top, Height = 28 };
    private readonly CheckBox _chkRules = new() { Text = "回答ルールを付ける", Dock = DockStyle.Top, Height = 24, Checked = true };
    private readonly ComboBox _cmbTemplate = new() { Dock = DockStyle.Top, DropDownStyle = ComboBoxStyle.DropDownList, AccessibleName = "回答ルールのテンプレート" };
    private readonly Label _lblCount = new() { Dock = DockStyle.Top, Height = 20, ForeColor = Color.DimGray };

    private readonly ToolStripStatusLabel _status = new("未接続") { Spring = true, TextAlign = ContentAlignment.MiddleLeft };
    private readonly ToolStripStatusLabel _conn = new("●") { ForeColor = Color.Gray };

    public MainForm()
    {
        string baseDir = AppContext.BaseDirectory;
        _settings = AppSettings.Load(Path.Combine(baseDir, "settings.json"));
        _log = new FileLogger(AppSettings.Expand(_settings.Log.Dir));
        _log.Written += OnLogWritten;
        _recorder.Failed += OnRecordFailed;
        _state = UserState.Load(UserState.DefaultPath);
        try { DownloadFolder.CleanUp(DownloadRoot, TimeSpan.FromHours(1)); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log.Warn("一時フォルダを掃除できません: " + ex.Message); }
        var templateErrors = new List<string>();
        var templates = PromptTemplate.LoadAll(Path.Combine(baseDir, "templates"), templateErrors);

        var siteErrors = new List<string>();
        _sites = SiteLoader.LoadAll(Path.Combine(baseDir, "sites"), siteErrors);
        foreach (var e in siteErrors) _log.Error("サイト定義の読み込み失敗: " + e);
        string? limitWarning = _settings.ApplyPromptLimit(_sites);

        Text = $"COW1 {AboutForm.GetVersion()} (PoC)";
        // Edge と左右に並べられる大きさにして、画面の左端に置く
        var area = Screen.FromPoint(Cursor.Position).WorkingArea;
        var size = LogicalToDeviceUnits(new Size(960, 700));
        StartPosition = FormStartPosition.Manual;
        Bounds = new Rectangle(area.Location, new Size(Math.Min(size.Width, area.Width), Math.Min(size.Height, area.Height)));
        Font = new Font("Yu Gothic UI", 9.5f);

        BuildLayout();
        WireEvents();

        foreach (var s in _sites) _cmbSite.Items.Add(new SiteItem(s));
        int idx = _sites.FindIndex(s => s.Id == _settings.Site);
        if (_cmbSite.Items.Count > 0) _cmbSite.SelectedIndex = Math.Max(0, idx);
        _cmbSite.SelectedIndexChanged += async (_, _) => await ResetConnectionAsync();

        AppendSystem($"サイト定義: {_sites.Count} 件 / Edge プロファイル: {AppSettings.Expand(_settings.Browser.UserDataDir)} / ポート: {_settings.Browser.DebugPort}");
        if (limitWarning is not null) AppendSystem("⚠ " + limitWarning, Color.DarkOrange);
        foreach (var e in templateErrors) AppendSystem("⚠ テンプレートを読み込めません: " + e, Color.DarkOrange);
        if (templates.Count == 0) AppendSystem("⚠ templates フォルダに使えるテンプレートがありません。回答ルールなしで送信します。", Color.DarkOrange);
        foreach (var t in templates) _cmbTemplate.Items.Add(t);
        if (templates.Count > 0)
        {
            _cmbTemplate.SelectedIndex = Math.Max(0, templates.FindIndex(t => t.Id == _state.LastTemplate));
            UseSelectedTemplate();
        }
        _cmbTemplate.SelectedIndexChanged += (_, _) => OnTemplateChanged();

        if (_state.LastWorkspace is { } last && Directory.Exists(last)) OpenWorkspace(last);
        if (_workspace is null)
        {
            AppendSystem("まず、左上の［作業フォルダ…］で、ファイルを読み書きするフォルダを選んでください。選ぶまで、ほかの操作はできません。", Color.DarkOrange);
            SetStatus("［作業フォルダ…］を選んでください");
        }
        UpdateUi();
        UpdateCount();
    }

    private SiteDefinition? CurrentSite => (_cmbSite.SelectedItem as SiteItem)?.Site;

    // ================= レイアウト =================

    private void BuildLayout()
    {
        // 固定の寸法は 100% 表示での値。拡大率に合わせないと文字が欠ける
        foreach (Control c in new Control[] { _lblWorkspace, _lblAttach, _btnSend, _btnPreview, _chkRules, _lblCount })
            c.Height = LogicalToDeviceUnits(c.Height);
        _cmbSite.Width = LogicalToDeviceUnits(_cmbSite.Width);

        _btnTools.DropDownItems.Add("セレクタ診断", null, async (_, _) => await RunAsync("セレクタ診断", DiagnoseAsync));
        _btnTools.DropDownItems.Add("画面調査", null, async (_, _) => await RunAsync("画面調査", SurveyAsync));
        // 普段は使わないので隠しておき、Shift を押しながら［診断］を開いたときだけ出す
        var miAttachSurvey = _btnTools.DropDownItems.Add("画像添付の調査（60 秒）", null, async (_, _) => await RunAsync("画像添付の調査", SurveyAttachmentAsync));
        var miZipSurvey = _btnTools.DropDownItems.Add("zip 受け取りの調査", null, async (_, _) => await RunAsync("zip 受け取りの調査", SurveyDownloadAsync));
        miAttachSurvey.Visible = miZipSurvey.Visible = false;
        _btnTools.DropDownOpening += (_, _) => miAttachSurvey.Visible = miZipSurvey.Visible = ModifierKeys.HasFlag(Keys.Shift);
        _btnTools.DropDownItems.Add("最後の応答を再解析", null, async (_, _) => await RunAsync("再解析", ReparseLastAsync));
        _btnTools.DropDownItems.Add("zip ファイルから提案を読み込む…", null, (_, _) => OpenZip());

        var tool = new ToolStrip { GripStyle = ToolStripGripStyle.Hidden, Padding = new Padding(4, 2, 4, 2) };
        tool.Items.AddRange([
            _btnWorkspace, _btnUndo,
            new ToolStripSeparator(), new ToolStripLabel("サイト:"), _cmbSite, _btnConnect, _btnNewChat, _btnShowBrowser,
            new ToolStripSeparator(), _btnTools, _btnCancel,
        ]);

        var help = new ToolStripDropDownButton("Help") { Alignment = ToolStripItemAlignment.Right };
        help.DropDownItems.Add("About COW1...", null, (_, _) =>
        {
            using var about = new AboutForm(ViewerPath());
            about.ShowDialog(this);
        });
        tool.Items.Add(help);

        // 左: 作業フォルダのツリー
        var treeMenu = new ContextMenuStrip();
        var miOpen = new ToolStripMenuItem($"{ViewerName()}で開く");
        miOpen.Click += (_, _) => { if (_tree.SelectedNode?.Tag is string rel) OpenInViewer(rel); };
        treeMenu.Items.Add(miOpen);
        var miRefresh = new ToolStripMenuItem("最新の情報に更新") { ShortcutKeyDisplayString = "F5" }; // F5 は ProcessCmdKey で受ける
        miRefresh.Click += (_, _) => RequestRefresh(manual: true);
        treeMenu.Items.Add(miRefresh);
        // ファイルの上では「開く」、それ以外（フォルダ・何もないところ）では「更新」だけを出す
        TreeNode? pressed = null;
        bool byMouse = false;
        _tree.MouseDown += (_, e) =>
        {
            if (e.Button != MouseButtons.Right) return;
            var hit = _tree.HitTest(e.Location);
            pressed = hit.Location is TreeViewHitTestLocations.Label or TreeViewHitTestLocations.Image or TreeViewHitTestLocations.StateImage ? hit.Node : null;
            byMouse = true;
        };
        treeMenu.Opening += (_, _) =>
        {
            var node = byMouse ? pressed : _tree.SelectedNode; // キーボードで開いたときは選択中のもの
            byMouse = false;
            if (node is not null) _tree.SelectedNode = node;
            bool file = node?.Tag is string; // 表示前の Visible は設定どおりの値を返さないので、変数で持つ
            miOpen.Visible = file;
            miRefresh.Visible = !file;
        };
        _tree.ContextMenuStrip = treeMenu;
        var left = new Panel { Dock = DockStyle.Fill };
        left.Controls.Add(_tree);
        left.Controls.Add(BuildAttachHint());
        left.Controls.Add(_lblWorkspace);
        left.Controls.Add(_lblAttach);

        // 右上: 会話/ログ + ファイル提案
        var tabs = new TabControl { Dock = DockStyle.Fill };
        tabs.TabPages.Add(new TabPage("会話") { Controls = { _chat } });
        tabs.TabPages.Add(new TabPage("ログ") { Controls = { _logView } });

        _lvPlan.Columns.Add("操作", LogicalToDeviceUnits(75));
        _lvPlan.Columns.Add("パス", LogicalToDeviceUnits(280));
        _lvPlan.Columns.Add("変更", LogicalToDeviceUnits(75));
        _lvPlan.Columns.Add("備考", LogicalToDeviceUnits(200));
        // 備考は残りの幅いっぱいに広げる
        _lvPlan.ClientSizeChanged += (_, _) =>
        {
            int used = _lvPlan.Columns.Cast<ColumnHeader>().Take(3).Sum(c => c.Width);
            int rest = Math.Max(LogicalToDeviceUnits(200), _lvPlan.ClientSize.Width - used);
            if (_lvPlan.Columns[3].Width != rest) _lvPlan.Columns[3].Width = rest;
        };
        var planMenu = new ContextMenuStrip();
        planMenu.Items.Add("差分を表示", null, (_, _) => ShowSelectedDiff());
        planMenu.Opening += (_, e) => e.Cancel = _lvPlan.SelectedItems.Count == 0; // 右クリックした行は選択済み。行のないところでは出さない
        _lvPlan.ContextMenuStrip = planMenu;
        var planButtons = new TableLayoutPanel { Dock = DockStyle.Bottom, AutoSize = true, ColumnCount = 3, RowCount = 2, Padding = new Padding(2) };
        planButtons.Controls.Add(_btnDiff, 0, 0);
        planButtons.Controls.Add(_btnApply, 1, 0);
        planButtons.Controls.Add(_btnDiscard, 2, 0);
        planButtons.Controls.Add(_chkSkipConfirm, 1, 1); // ［適用］の真下
        planButtons.SetColumnSpan(_chkSkipConfirm, 2);
        var planHeader = new Label
        {
            Dock = DockStyle.Top, Height = LogicalToDeviceUnits(22), Padding = new Padding(4, 3, 0, 0), Font = new Font(Font, FontStyle.Bold),
            Text = "ファイル提案（右クリックで差分。チェックしたものだけ書き込みます）",
        };
        _splitChatPlan.Panel1.Controls.Add(tabs);
        _splitChatPlan.Panel2.Controls.Add(_lvPlan);
        _splitChatPlan.Panel2.Controls.Add(planHeader);
        _splitChatPlan.Panel2.Controls.Add(planButtons);

        // 右下: 入力
        var side = new Panel { Dock = DockStyle.Right, Width = LogicalToDeviceUnits(170), Padding = new Padding(4, 0, 0, 0) };
        side.Controls.Add(_lblCount);
        side.Controls.Add(_chkRules);
        side.Controls.Add(_cmbTemplate);
        _cmbTemplate.DropDownWidth = LogicalToDeviceUnits(260); // 欄より長い名前も、一覧では全部見えるようにする
        side.Controls.Add(_btnPreview);
        side.Controls.Add(_btnSend);
        var inputPanel = new Panel { Dock = DockStyle.Fill, Padding = new Padding(4) };
        inputPanel.Controls.Add(_input);
        inputPanel.Controls.Add(side);
        inputPanel.Controls.Add(new Label
        {
            Dock = DockStyle.Top, Height = LogicalToDeviceUnits(40), AutoEllipsis = true, ForeColor = Color.DimGray,
            Text = "画像も送るには: ① cow1 が開いた Edge の入力欄に画像を貼り付ける（Ctrl+V。送信はしない）\n"
                 + "　　　　　　　② 下の欄に依頼を書いて送信する　※ ①の後に［新しい会話］は押さない",
        });

        var right = new SplitContainer { Dock = DockStyle.Fill, Orientation = Orientation.Horizontal };
        right.Panel1.Controls.Add(_splitChatPlan);
        right.Panel2.Controls.Add(inputPanel);

        var main = new SplitContainer { Dock = DockStyle.Fill };
        main.Panel1.Controls.Add(left);
        main.Panel2.Controls.Add(right);

        var statusStrip = new StatusStrip();
        statusStrip.Items.AddRange([_conn, _status]);

        Controls.Add(main);
        Controls.Add(tool);
        Controls.Add(statusStrip);

        Load += (_, _) =>
        {
            main.SplitterDistance = LogicalToDeviceUnits(230);
            right.SplitterDistance = Math.Max(200, right.Height - LogicalToDeviceUnits(200));
            _splitChatPlan.SplitterDistance = Math.Max(150, _splitChatPlan.Height * 55 / 100);
            _input.Focus();
        };
    }

    /// <summary>ツリーの上に置く「チェックで添付」の案内。マウスを乗せると説明を出す。</summary>
    private Panel BuildAttachHint()
    {
        int size = Font.Height; // 文字の拡大率に合わせる
        var icon = new PictureBox
        {
            Dock = DockStyle.Left, Width = size + 6, SizeMode = PictureBoxSizeMode.CenterImage,
            Image = SystemIcons.GetStockIcon(StockIconId.Info, size).ToBitmap(),
        };
        var text = new Label
        {
            Dock = DockStyle.Fill, AutoEllipsis = true, TextAlign = ContentAlignment.MiddleLeft, Text = "チェックで添付",
            AccessibleDescription = _attachTip.ToolTipTitle + "\n" + AttachHelp,
        };
        var panel = new Panel { Dock = DockStyle.Top, Height = size + 8, Padding = new Padding(2, 0, 0, 0) };
        panel.Controls.Add(text);
        panel.Controls.Add(icon);
        foreach (Control c in new Control[] { panel, icon, text }) _attachTip.SetToolTip(c, AttachHelp);
        return panel;
    }

    private void WireEvents()
    {
        _btnConnect.Click += async (_, _) => await RunAsync("接続", async ct =>
        {
            await EnsureConnectedAsync(ct);
            AppendSystem($"{CurrentSite!.DisplayName} に接続しました。");
        });
        _btnNewChat.Click += async (_, _) => await RunAsync("新しい会話", async ct =>
        {
            await EnsureConnectedAsync(ct);
            await _session!.NewChatAsync(ct);
            if (_workspace is not null) _recorder.Start(_workspace.Root);
            _chkRules.Checked = true;
            AppendSystem("新しい会話を開始しました。次の送信に回答ルールを付けます。");
        });
        _btnShowBrowser.Click += async (_, _) => await RunAsync("ブラウザを表示", async ct =>
        {
            await EnsureDriverAsync(ct);
            await _driver!.BringToFrontAsync(ct);
        });
        _btnWorkspace.Click += (_, _) => ChooseWorkspace();
        _btnUndo.Click += (_, _) => UndoLast();
        _btnCancel.Click += (_, _) => _cts?.Cancel();

        _btnSend.Click += async (_, _) => await SendAsync(preview: false);
        _btnPreview.Click += async (_, _) => await SendAsync(preview: true);
        _input.KeyDown += async (_, e) =>
        {
            if (e.KeyCode == Keys.Enter && e.Control) { e.SuppressKeyPress = true; await SendAsync(preview: false); }
        };
        _input.TextChanged += (_, _) => UpdateCount();
        _chkRules.CheckedChanged += (_, _) => UpdateCount();

        Activated += (_, _) => RequestRefresh(manual: false);
        _tree.AfterCheck += OnTreeAfterCheck;

        _lvPlan.ItemCheck += (_, e) =>
        {
            if (_lvPlan.Items[e.Index].Tag is PlannedChange { CanApply: false }) e.NewValue = CheckState.Unchecked;
        };
        _btnDiff.Click += (_, _) => ShowSelectedDiff();
        _btnApply.Click += (_, _) => ApplyChecked();
        _chkSkipConfirm.Click += (_, _) => SaveSkipConfirm(); // 人が切り替えたときだけ保存する
        _btnDiscard.Click += (_, _) =>
        {
            ClearPlan();
            AppendSystem("ファイル提案を破棄しました。");
        };

        Disposed += (_, _) => _attachTip.Dispose();
        FormClosing += async (_, _) =>
        {
            _cts?.Cancel();
            if (_driver is not null) await _driver.DisposeAsync(); // Edge 自体は閉じない
        };
    }

    private static RichTextBox NewViewer() => new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, BackColor = Color.White, BorderStyle = BorderStyle.None,
        Font = new Font("Yu Gothic UI", 10f), DetectUrls = false, HideSelection = false,
    };

    // ================= 接続 =================

    private async Task EnsureDriverAsync(CancellationToken ct)
    {
        var site = CurrentSite ?? throw new InvalidOperationException("サイト定義がありません（sites フォルダを確認）。");
        _driver ??= new CdpBrowserDriver(new CdpBrowserOptions
        {
            EdgePath = _settings.Browser.EdgePath,
            UserDataDir = AppSettings.Expand(_settings.Browser.UserDataDir),
            Port = _settings.Browser.DebugPort,
            StartUrl = site.StartUrl,
            ReuseTabUrlPrefixes = site.EffectiveUrlMatch,
        });
        if (!_driver.IsConnected)
        {
            SetStatus("Edge に接続しています…");
            await _driver.StartAsync(ct);
            _log.Info(_driver.LaunchedProcess is null ? "既存の Edge に接続しました。" : "Edge を起動しました。");
        }
    }

    private async Task EnsureConnectedAsync(CancellationToken ct)
    {
        await EnsureDriverAsync(ct);
        _session ??= new CopilotSession(_driver!, CurrentSite!, _log);
        await _session.WaitUntilReadyAsync(new Progress<string>(SetStatus), ct);
    }

    private async Task ResetConnectionAsync()
    {
        _cts?.Cancel();
        _session = null;
        if (_driver is not null) { await _driver.DisposeAsync(); _driver = null; }
        _chkRules.Checked = true;
        AppendSystem($"サイトを {CurrentSite?.DisplayName} に切り替えました。［接続］してください。");
        UpdateUi();
        UpdateCount();
    }

    // ================= 送信 =================

    private void UseSelectedTemplate()
    {
        if (_cmbTemplate.SelectedItem is PromptTemplate t) _prompt = new PromptBuilder(t.Rules, t.Reminder);
    }

    /// <summary>テンプレートを切り替える。会話の途中でも、次の送信に新しい回答ルールを付ける。</summary>
    private void OnTemplateChanged()
    {
        if (_cmbTemplate.SelectedItem is not PromptTemplate t) return;
        UseSelectedTemplate();
        _chkRules.Checked = true;
        _state.LastTemplate = t.Id;
        try { _state.Save(UserState.DefaultPath); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { _log.Warn("状態を保存できません: " + ex.Message); }
        AppendSystem($"回答ルールを「{t.Name}」に切り替えました。次の送信に回答ルールを付けます。");
        UpdateCount();
    }

    /// <summary>添付するファイルを読み込む。1 件でも読めなければ理由を表示して null（送信しない）。</summary>
    private IReadOnlyList<Attachment>? LoadAttachments()
    {
        if (_workspace is null || _attachments.Count == 0) return [];
        var r = AttachmentLoader.Load(_workspace, _attachments.Keys);
        if (r.Errors.Count == 0) return r.Attachments;

        foreach (var e in r.Errors) _log.Warn($"添付できません: {e.Path}（{e.Reason}）");
        string list = string.Join("\n", r.Errors.Take(15).Select(e => $"  {e.Path}\n      {e.Reason}"))
                    + (r.Errors.Count > 15 ? $"\n  …ほか {r.Errors.Count - 15} 件（ログを参照）" : "");
        var uncheck = new TaskDialogButton("読めないファイルのチェックを外す");
        var close = new TaskDialogButton("閉じる");
        var page = new TaskDialogPage
        {
            Caption = "送信できません",
            Heading = "添付できないファイルがあるため、送信を中止しました。",
            Text = list,
            Icon = TaskDialogIcon.Warning,
            Buttons = { uncheck, close },
            DefaultButton = close,
            AllowCancel = true,
        };
        if (TaskDialog.ShowDialog(this, page) == uncheck)
        {
            UncheckFiles(r.Errors.Select(e => e.Path));
            AppendSystem($"読めないファイル {r.Errors.Count} 件のチェックを外しました。残りの添付を確認して、もう一度送信してください。");
        }
        return null;
    }

    private async Task SendAsync(bool preview)
    {
        if (_cts is not null || _workspace is null) return;
        string request = _input.Text.Trim();
        if (request.Length == 0) { _input.Focus(); return; }

        // ここで読んだ内容を確認画面に出し、そのまま送る（確認後に読み直さない）
        if (LoadAttachments() is not { } attachments) return;
        string prompt = _prompt.Build(_input.Text, attachments, _chkRules.Checked);
        int max = CurrentSite?.Limits.MaxPromptChars ?? int.MaxValue;
        if (prompt.Length > max && !preview) // 確認画面では、その場で削れる
        {
            MessageBox.Show(this, $"送信テキストが上限を超えています（{prompt.Length:N0} / {max:N0} 文字）。\n添付ファイルを減らすか、［送信内容を確認…］で内容を削ってください。",
                "送信できません", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        bool edited = false;
        if (preview)
        {
            using var f = new TextPreviewForm("送信内容の確認", prompt, "この内容で送信", max);
            if (f.ShowDialog(this) != DialogResult.OK) return;
            edited = f.Edited;
            prompt = f.Result;
        }

        bool withRules = _chkRules.Checked;
        await RunAsync("送信", async ct =>
        {
            await EnsureConnectedAsync(ct);
            string shown = request + (attachments.Count > 0 ? $"\n［添付 {attachments.Count} 件: {string.Join(", ", attachments.Select(a => a.Path))}］" : "")
                                   + (withRules ? "\n［回答ルール付き］" : "")
                                   + (edited ? "\n［確認画面で編集して送信］" : "");
            AppendMessage("あなた", Color.SteelBlue, shown);
            _input.Clear();

            var progress = new Progress<ChatProgress>(p => SetStatus(p.Phase switch
            {
                ChatPhase.Sending => "送信中…",
                ChatPhase.WaitingFirstToken => $"応答待ち… ({p.Elapsed.TotalSeconds:F0} 秒)",
                ChatPhase.Streaming => $"受信中… {p.Chars} 文字 ({p.Elapsed.TotalSeconds:F0} 秒)",
                _ => $"完了 ({p.Elapsed.TotalSeconds:F1} 秒)",
            }));

            var resp = await _session!.SendAsync(prompt, progress, ct);
            if (withRules) _chkRules.Checked = false;
            _lastResponse = resp;
            AppendMessage($"Copilot（{resp.Elapsed.TotalSeconds:F1} 秒）", Color.SeaGreen, resp.Text, resp.Segments);
            HandleProposals(await AddZipAsync(ResponseParser.Parse(resp.Segments), ct));
        });
    }

    private ChatResponse? _lastResponse;

    private async Task ReparseLastAsync(CancellationToken ct)
    {
        if (_lastResponse is null) { AppendSystem("まだ応答がありません。"); return; }
        var parsed = ResponseParser.Parse(_lastResponse.Segments);
        HandleProposals(_session is not null && _driver?.IsConnected == true ? await AddZipAsync(parsed, ct) : parsed);
    }

    // ================= zip =================

    private static string DownloadRoot => AppSettings.Expand(@"%LOCALAPPDATA%\cow1\downloads");

    /// <summary>最後の応答に zip のリンクがあれば受け取り、本文の提案と合わせる。失敗したら理由を示し、本文の提案だけを返す。</summary>
    private async Task<ParseResult> AddZipAsync(ParseResult parsed, CancellationToken ct)
    {
        try
        {
            int links = await _session!.FindZipLinksAsync(ct);
            if (links == 0) return parsed;
            if (links > 1) AppendSystem($"⚠ zip のリンクが {links} 個あります。最後のものを受け取ります。", Color.DarkOrange);

            SetStatus("zip を受け取っています…");
            using var temp = DownloadFolder.Create(DownloadRoot);
            var f = await _session.DownloadZipAsync(temp.FullPath, ct);
            var zip = ReadZip(f.Path, f.SuggestedName);
            SetStatus("zip を受け取りました");
            return ZipProposalReader.Merge(parsed, zip);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Error("zip の受け取りに失敗: " + ex);
            SetStatus("zip を受け取れませんでした");
            AppendSystem($"⚠ zip を受け取れませんでした: {ex.Message}\n"
                + "［診断］→［最後の応答を再解析］でもう一度試すか、ブラウザで zip をダウンロードして、［診断］→［zip ファイルから提案を読み込む…］で選んでください。", Color.Firebrick);
            return parsed;
        }
    }

    private ParseResult ReadZip(string path, string name)
    {
        using var s = File.OpenRead(path);
        var zip = ZipProposalReader.Read(s, name, _settings.Workspace.MaxFileBytes);
        AppendSystem($"zip を読み込みました: {name}（{zip.Files.Count} 件）");
        return zip;
    }

    private void OpenZip()
    {
        using var dlg = new OpenFileDialog { Title = "Copilot からダウンロードした zip を選んでください", Filter = "zip ファイル|*.zip" };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;
        try { HandleProposals(ReadZip(dlg.FileName, Path.GetFileName(dlg.FileName))); }
        catch (Exception ex) when (ex is InvalidDataException or IOException or UnauthorizedAccessException)
        {
            AppendSystem($"⚠ zip を読み込めません: {ex.Message}", Color.Firebrick);
        }
    }

    // ================= ファイル提案 =================

    private void HandleProposals(ParseResult parsed)
    {
        foreach (var w in parsed.Warnings) AppendSystem("⚠ " + w, Color.DarkOrange);
        if (parsed.IsEmpty) return;

        if (_workspace is null) return; // 作業フォルダを選ぶまでは操作できないので、ここには来ない
        ShowPlan(_workspace.Plan(parsed));
    }

    private void ShowPlan(List<PlannedChange> plan)
    {
        _plan = plan;
        _lvPlan.BeginUpdate();
        _lvPlan.Items.Clear();
        foreach (var c in plan)
        {
            var item = new ListViewItem([
                c.KindLabel, c.Path,
                c.Kind switch { ChangeKind.Create => $"+{c.Added}", ChangeKind.Modify => $"+{c.Added} -{c.Removed}", ChangeKind.Delete => $"-{c.Removed}", _ => "" },
                c.Error ?? (c.Warning is not null ? "⚠ " + c.Warning : c.Format is null ? "" : $"{c.Format.EncodingName} / {c.Format.NewLineName}"),
            ]) { Tag = c, Checked = c.CanApply && c.Warning is null };
            item.ForeColor = c.Kind switch
            {
                ChangeKind.Create => Color.DarkGreen,
                ChangeKind.Delete => Color.DarkRed,
                ChangeKind.Invalid => Color.Firebrick,
                ChangeKind.Unchanged => Color.Gray,
                _ => Color.Black,
            };
            _lvPlan.Items.Add(item);
        }
        _lvPlan.EndUpdate();
        _splitChatPlan.Panel2Collapsed = plan.Count == 0;

        string Count(ChangeKind k) => plan.Count(c => c.Kind == k).ToString();
        AppendSystem($"ファイル提案 {plan.Count} 件（新規 {Count(ChangeKind.Create)}・更新 {Count(ChangeKind.Modify)}・削除 {Count(ChangeKind.Delete)}・"
                   + $"変更なし {Count(ChangeKind.Unchanged)}・不可 {Count(ChangeKind.Invalid)}）。差分を確認して［適用］してください。", Color.DarkSlateBlue);
        int caution = plan.Count(c => c.CanApply && c.Warning is not null);
        if (caution > 0) AppendSystem($"⚠ 注意が必要な提案が {caution} 件あり、チェックを外してあります。一覧の「備考」を確認し、問題なければチェックを付けてください。", Color.DarkOrange);
        UpdateUi();
    }

    private void ClearPlan()
    {
        _plan = [];
        _lvPlan.Items.Clear();
        _splitChatPlan.Panel2Collapsed = true;
        UpdateUi();
    }

    private void ShowSelectedDiff()
    {
        var item = _lvPlan.SelectedItems.Cast<ListViewItem>().FirstOrDefault() ?? _lvPlan.Items.Cast<ListViewItem>().FirstOrDefault();
        if (item?.Tag is not PlannedChange c) return;
        using var f = new DiffForm(c);
        f.ShowDialog(this);
    }

    private void ApplyChecked()
    {
        if (_workspace is null) return;
        var selected = _lvPlan.CheckedItems.Cast<ListViewItem>().Select(i => (PlannedChange)i.Tag!).Where(c => c.CanApply).ToList();
        if (selected.Count == 0) { MessageBox.Show(this, "適用するファイルにチェックを付けてください。", Text); return; }

        if (!_chkSkipConfirm.Checked)
        {
            string list = string.Join("\n", selected.Take(15).Select(c => $"  {c.KindLabel}  {c.Path}")) + (selected.Count > 15 ? $"\n  …ほか {selected.Count - 15} 件" : "");
            if (MessageBox.Show(this, $"{_workspace.Root}\nに次の {selected.Count} 件を書き込みます。\n\n{list}\n\n元のファイルは .cow/backup に退避され、［元に戻す］で戻せます。",
                    "適用の確認", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        }

        try
        {
            var r = _workspace.Apply(selected);
            _log.Info($"適用: {r.BackupId} 新規 {r.Created} 更新 {r.Modified} 削除 {r.Deleted}");
            AppendSystem($"✔ 適用しました（新規 {r.Created}・更新 {r.Modified}・削除 {r.Deleted}）。バックアップ: .cow/backup/{r.BackupId}", Color.SeaGreen);
            ClearPlan();
            RefreshTree();
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            _log.Error("適用に失敗: " + ex);
            MessageBox.Show(this, ex.Message, "適用できませんでした", MessageBoxButtons.OK, MessageBoxIcon.Error);
            RefreshTree();
        }
    }

    private void SaveSkipConfirm()
    {
        if (_workspace is null) return;
        try { new FolderState { SkipApplyConfirm = _chkSkipConfirm.Checked }.Save(_workspace.Root); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppendSystem($"⚠ 「{_chkSkipConfirm.Text}」の設定を保存できません: {ex.Message}（この起動のあいだは有効です）", Color.DarkOrange);
        }
    }

    private void UndoLast()
    {
        if (_workspace is null) return;
        var last = _workspace.ListBackups().FirstOrDefault();
        if (last.Id is null) { MessageBox.Show(this, "元に戻せる適用はありません。", Text); return; }
        if (MessageBox.Show(this, $"{last.Time:yyyy/MM/dd HH:mm:ss} の適用（{last.Count} 件）を元に戻します。\n適用後に手で変更したファイルはそのまま残します。",
                "元に戻す", MessageBoxButtons.OKCancel, MessageBoxIcon.Question) != DialogResult.OK) return;
        try
        {
            var r = _workspace.Undo(last.Id);
            AppendSystem($"↩ 元に戻しました（復元 {r.Restored.Count}・削除 {r.Removed.Count}・スキップ {r.Skipped.Count}）。", Color.SteelBlue);
            foreach (var s in r.Skipped) AppendSystem("⚠ スキップ: " + s, Color.DarkOrange);
            _log.Info($"元に戻す: {r.BackupId}");
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
        {
            MessageBox.Show(this, ex.Message, "元に戻せませんでした", MessageBoxButtons.OK, MessageBoxIcon.Error);
        }
        RefreshTree();
    }

    // ================= 作業フォルダ =================

    private void ChooseWorkspace()
    {
        using var dlg = new FolderBrowserDialog
        {
            Description = "ファイルを読み書きする作業フォルダを選んでください",
            UseDescriptionForTitle = true,
            InitialDirectory = _workspace?.Root ?? _state.LastWorkspace ?? "",
        };
        if (dlg.ShowDialog(this) != DialogResult.OK) return;

        string path = dlg.SelectedPath;
        if (string.Equals(Path.GetPathRoot(path)?.TrimEnd('\\'), path.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase) &&
            MessageBox.Show(this, "ドライブ直下が選ばれています。本当にこのフォルダを作業フォルダにしますか？", Text,
                MessageBoxButtons.YesNo, MessageBoxIcon.Warning) != DialogResult.Yes) return;

        OpenWorkspace(path);
    }

    private void OpenWorkspace(string path)
    {
        bool first = _workspace is null;
        try
        {
            _workspace = new Workspace(path, _settings.Workspace);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            AppendSystem($"⚠ 作業フォルダを開けません: {ex.Message}", Color.Firebrick);
            return;
        }
        _recorder.Start(_workspace.Root);
        _chkSkipConfirm.Checked = FolderState.Load(_workspace.Root).SkipApplyConfirm;
        _state.LastWorkspace = _workspace.Root;
        try { _state.Save(UserState.DefaultPath); } catch (IOException) { }

        _attachments.Clear();
        _treeFiles = null;
        _refreshFailed = false;
        _tree.Nodes.Clear(); // 前のフォルダの開閉状態を引き継がない
        ClearPlan();
        RefreshTree();
        AppendSystem($"作業フォルダ: {_workspace.Root}\n会話とログは、この中の {Path.GetRelativePath(_workspace.Root, _recorder.CurrentDir!)} に保存します。");
        if (first) SetStatus("未接続");
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.F5) { RequestRefresh(manual: true); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    /// <summary>ツリーの更新を求める（画面に戻ったとき・F5・右クリックメニュー）。処理中なら終わった後に行う。</summary>
    private void RequestRefresh(bool manual)
    {
        if (_workspace is null) return;
        if (_cts is not null) { _refreshPending = true; return; }
        if (manual) _refreshFailed = false; // 手動のときは、同じ失敗でも改めて知らせる
        RefreshTree();
        if (manual && !_refreshFailed) SetStatus($"ファイル一覧を更新しました（{_treeFiles?.Count ?? 0:N0} 件）");
    }

    /// <summary>ファイルの増減をツリーに反映する。増減がなければツリーは作り直さない。</summary>
    private void RefreshTree()
    {
        _lblWorkspace.Text = _workspace is null ? "作業フォルダ: （未選択）" : "作業フォルダ:\n" + _workspace.Root;
        if (_workspace is null) return;

        List<string> files;
        try { files = _workspace.EnumerateFiles(); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            if (!_refreshFailed) AppendSystem("⚠ ファイル一覧を取得できません: " + ex.Message, Color.Firebrick);
            _refreshFailed = true;
            return;
        }
        _refreshFailed = false;

        // 消えたファイルは添付から外し、残っているものはサイズを取り直す（適用で変わるため）
        var existing = files.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var gone = new List<string>();
        foreach (var key in _attachments.Keys.ToList())
        {
            var size = existing.Contains(key) ? _workspace.GetFileSize(key) : null;
            if (size is null) { _attachments.Remove(key); gone.Add(key); }
            else _attachments[key] = size.Value;
        }
        if (gone.Count > 0)
            AppendSystem($"⚠ 一覧からなくなったため、添付から外しました: {string.Join(", ", gone.Take(15))}{(gone.Count > 15 ? $" …ほか {gone.Count - 15} 件" : "")}", Color.DarkOrange);

        if (_treeFiles is not null && _treeFiles.SequenceEqual(files, StringComparer.Ordinal))
        {
            UpdateCount();
            return;
        }
        _treeFiles = files;

        _treeUpdating = true;
        try { _tree.SetFiles(files, _attachments.ContainsKey); }
        finally { _treeUpdating = false; }
        if (files.Count >= _settings.Workspace.MaxTreeFiles)
            AppendSystem($"⚠ ファイルが多いため、先頭の {_settings.Workspace.MaxTreeFiles} 件だけ表示しています。", Color.DarkOrange);
        UpdateCount();
    }

    private void OnTreeAfterCheck(object? sender, TreeViewEventArgs e)
    {
        if (_treeUpdating || e.Node is null) return;
        _treeUpdating = true;
        try { SetChecked(e.Node, e.Node.Checked); }
        finally { _treeUpdating = false; }
        UpdateCount();
    }

    /// <summary>設定のビューア（既定はメモ帳）で開く。</summary>
    private void OpenInViewer(string rel)
    {
        if (_workspace is null) return;
        if (!_workspace.TryResolve(rel, out var full, out _, out var err) || !File.Exists(full))
        {
            AppendSystem($"⚠ 開けません: {rel}（{err ?? "ファイルがありません"}）", Color.DarkOrange);
            return;
        }
        string viewer = ViewerPath();
        try
        {
            var psi = new System.Diagnostics.ProcessStartInfo(viewer) { UseShellExecute = false };
            psi.ArgumentList.Add(full);
            System.Diagnostics.Process.Start(psi);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            AppendSystem($"⚠ {viewer} を起動できません: {ex.Message}（settings.json の viewer を確認してください）", Color.Firebrick);
        }
    }

    private string ViewerPath() =>
        AppSettings.Expand(string.IsNullOrWhiteSpace(_settings.Viewer) ? "notepad.exe" : _settings.Viewer);

    /// <summary>メニューに出すビューアの名前。</summary>
    private string ViewerName()
    {
        string name = Path.GetFileNameWithoutExtension(ViewerPath());
        return name.Equals("notepad", StringComparison.OrdinalIgnoreCase) ? "メモ帳" : $" {name} ".TrimStart();
    }

    private void UncheckFiles(IEnumerable<string> paths)
    {
        foreach (var p in paths) _attachments.Remove(p);
        _treeUpdating = true;
        try { _tree.SyncChecks(_attachments.ContainsKey); }
        finally { _treeUpdating = false; }
        UpdateCount();
    }

    private void SetChecked(TreeNode node, bool on)
    {
        node.Checked = on;
        if (node.Tag is string rel)
        {
            // 中身は読まない。読めるかどうかは送信の直前に確かめる
            if (on) _attachments[rel] = _workspace?.GetFileSize(rel) ?? 0;
            else _attachments.Remove(rel);
            return;
        }
        foreach (TreeNode child in node.Nodes) SetChecked(child, on);
    }

    // ================= 診断 =================

    private async Task DiagnoseAsync(CancellationToken ct)
    {
        await EnsureDriverAsync(ct);
        var session = _session ?? new CopilotSession(_driver!, CurrentSite!, _log);
        var checks = await session.DiagnoseAsync(ct);
        var sb = new System.Text.StringBuilder();
        foreach (var g in checks.GroupBy(c => c.Key))
        {
            bool ok = g.Any(c => c.Count > 0);
            sb.AppendLine($"{(ok ? "✔" : "✘")} {g.Key}");
            foreach (var c in g)
                sb.AppendLine(c.Error is not null
                    ? $"    ⚠ {c.Selector}  → セレクタ不正: {c.Error}"
                    : $"    {(c.Count > 0 ? "●" : "○")} {c.Selector}  → 一致 {c.Count}（表示 {c.Visible}）");
        }
        AppendCode("セレクタ診断（● = 一致あり。各キーは上から順に使われる）", sb.ToString());
    }

    private async Task SurveyAttachmentAsync(CancellationToken ct)
    {
        await EnsureConnectedAsync(ct);
        AppendSystem("60 秒間、画面の変化を記録します。ブラウザの入力欄に画像を貼り付けてください（送信はしないでください）。［中断］で早めに終えられます。");
        await _driver!.BringToFrontAsync(ct);
        var remaining = new Progress<TimeSpan>(t => { if (_cts is not null) SetStatus($"画像添付の調査: 記録中…（残り {t.TotalSeconds:F0} 秒）"); });
        string result = await AttachmentSurvey.RunAsync(_driver, CurrentSite!, TimeSpan.FromSeconds(60), remaining, ct);
        AppendCode("画像添付の調査", result);
        _log.Info("画像添付の調査:\n" + result);
        SetStatus("画像添付の調査が終わりました");
    }

    private async Task SurveyDownloadAsync(CancellationToken ct)
    {
        await EnsureConnectedAsync(ct);
        SetStatus("zip 受け取りの調査: リンクを調べて受け取っています…");
        string result = await DownloadSurvey.RunAsync(_driver!, CurrentSite!, DownloadRoot, TimeSpan.FromSeconds(30), ct);
        AppendCode("zip 受け取りの調査", result);
        _log.Info("zip 受け取りの調査:\n" + result);
        SetStatus("zip 受け取りの調査が終わりました");
    }

    private async Task SurveyAsync(CancellationToken ct)
    {
        await EnsureDriverAsync(ct);
        var session = _session ?? new CopilotSession(_driver!, CurrentSite!, _log);
        string json = await session.SurveyAsync(ct);
        AppendCode("画面調査（セレクタ決めの参考。応答が表示された状態で実行すると responseItem の候補が見つけやすい）", json);
    }

    // ================= 共通 =================

    /// <summary>非同期処理を 1 つずつ実行する。中断・エラー表示を共通化。</summary>
    private async Task RunAsync(string label, Func<CancellationToken, Task> action)
    {
        if (_cts is not null) return;
        _cts = new CancellationTokenSource();
        UpdateUi();
        SetStatus(label + "…");
        try
        {
            await action(_cts.Token);
            if (_status.Text == label + "…") SetStatus("待機中");
        }
        catch (OperationCanceledException)
        {
            SetStatus("中断しました");
            _log.Warn($"{label}: 中断");
        }
        catch (Exception ex)
        {
            SetStatus("エラー: " + ex.Message);
            AppendSystem($"⚠ {label} に失敗しました: {ex.Message}", Color.Firebrick);
            _log.Error($"{label}: {ex}");
        }
        finally
        {
            _cts.Dispose();
            _cts = null;
            UpdateUi();
            if (_refreshPending && !IsDisposed) { _refreshPending = false; RefreshTree(); }
        }
    }

    private void UpdateUi()
    {
        bool busy = _cts is not null;
        bool connected = _driver?.IsConnected == true;
        bool ready = _workspace is not null; // 作業フォルダを選ぶまでは、［作業フォルダ…］と［Help］だけを使える
        _btnWorkspace.Enabled = !busy;
        foreach (var b in new ToolStripItem[] { _btnConnect, _btnNewChat, _btnShowBrowser, _btnTools, _cmbSite, _btnUndo })
            b.Enabled = !busy && ready;
        _btnSend.Enabled = _btnPreview.Enabled = !busy && ready;
        _cmbTemplate.Enabled = !busy && ready && _cmbTemplate.Items.Count > 0;
        _tree.Enabled = _input.Enabled = _chkRules.Enabled = ready;
        _input.PlaceholderText = ready ? "Copilot への依頼（Ctrl+Enter で送信）" : "先に［作業フォルダ…］を選んでください";
        _btnApply.Enabled = _btnDiscard.Enabled = _btnDiff.Enabled = _chkSkipConfirm.Enabled = !busy && _plan.Count > 0;
        _btnCancel.Enabled = busy;
        _conn.ForeColor = connected ? Color.SeaGreen : Color.Gray;
        _conn.ToolTipText = connected ? "Edge に接続中" : "未接続";
    }

    private void UpdateCount()
    {
        // 添付の中身は読まないので、バイト数を文字数とみなす（日本語が多いと実際より大きく出る）。
        // 上限の判定は送信時に実際の文字数で行う。
        int typed = _prompt.Build(_input.Text, [], _chkRules.Checked).Length;
        long attached = _attachments.Values.Sum();
        long total = typed + attached;
        bool estimated = _attachments.Count > 0;
        int max = CurrentSite?.Limits.MaxPromptChars ?? 0;
        _lblCount.Text = $"{(estimated ? "約 " : "")}{total:N0} / {max:N0} 文字";
        _lblCount.ForeColor = max <= 0 || total <= max ? Color.DimGray
            : typed > max ? Color.Firebrick      // 添付なしでも確実に超えている
            : Color.DarkOrange;                  // 超えている可能性がある
        _lblAttach.Text = estimated ? $"添付: {_attachments.Count} 件 / 約 {attached:N0} 文字" : "添付: なし";
    }

    private void SetStatus(string s) => _status.Text = s;

    // 会話欄に出したものは、同じ内容を _recorder にも残す

    private void AppendSystem(string text, Color? color = null)
    {
        Append(_chat, $"{DateTime.Now:HH:mm:ss}  {text}\n\n", color ?? Color.DimGray, _chat.Font);
        _recorder.Notice(DateTime.Now, text);
    }

    private void AppendMessage(string who, Color color, string body, IReadOnlyList<ResponseSegment>? segments = null)
    {
        if (segments is { Count: > 0 }) _recorder.Message(DateTime.Now, who, segments);
        else _recorder.Message(DateTime.Now, who, body);
        Append(_chat, $"{who}  {DateTime.Now:HH:mm:ss}\n", color, new Font(_chat.Font, FontStyle.Bold));
        Append(_chat, body.TrimEnd() + "\n\n", Color.Black, _chat.Font);
    }

    private void AppendCode(string title, string code)
    {
        _recorder.Code(DateTime.Now, title, code);
        Append(_chat, title + "\n", Color.DarkSlateGray, new Font(_chat.Font, FontStyle.Bold));
        Append(_chat, code.TrimEnd('\n') + "\n", Color.Black, new Font("Consolas", 9.5f), Color.FromArgb(242, 242, 242));
        Append(_chat, "\n", Color.Black, _chat.Font);
    }

    private static void Append(RichTextBox box, string text, Color color, Font font, Color? back = null)
    {
        box.SelectionStart = box.TextLength;
        box.SelectionLength = 0;
        box.SelectionColor = color;
        box.SelectionFont = font;
        box.SelectionBackColor = back ?? box.BackColor;
        box.AppendText(text);
        box.ScrollToCaret();
    }

    private void OnRecordFailed(string reason)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(() => OnRecordFailed(reason)); return; }
        AppendSystem($"⚠ 会話とログを作業フォルダに保存できません: {reason}（会話はこのまま続けられます）", Color.DarkOrange);
    }

    private void OnLogWritten(DateTime t, LogLevel level, string message)
    {
        _recorder.Log(t, level, message);
        ShowLog(t, level, message);
    }

    private void ShowLog(DateTime t, LogLevel level, string message)
    {
        if (IsDisposed) return;
        if (InvokeRequired) { BeginInvoke(() => ShowLog(t, level, message)); return; }
        var color = level switch { LogLevel.Error => Color.Firebrick, LogLevel.Warn => Color.DarkOrange, LogLevel.Debug => Color.Gray, _ => Color.Black };
        Append(_logView, $"{t:HH:mm:ss.fff} [{level}] {message}\n", color, new Font("Consolas", 9f));
    }

    private sealed record SiteItem(SiteDefinition Site)
    {
        public override string ToString() => Site.DisplayName;
    }
}
