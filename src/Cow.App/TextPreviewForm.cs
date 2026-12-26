namespace Cow.App;

/// <summary>送信内容を見せ、必要なら書き換えてもらってから、送信 / キャンセルを選ばせる。</summary>
public sealed class TextPreviewForm : Form
{
    private readonly string _original;
    private readonly string _shown;
    private readonly int _max;
    private readonly TextBox _box;
    private readonly Button _ok;
    private readonly Label _info;

    /// <summary>送る内容（改行は \n）。書き換えていなければ、渡されたものをそのまま返す。</summary>
    public string Result => Edited ? Current : _original;

    public bool Edited => _box.Text != _shown;

    private string Current => _box.Text.Replace("\r\n", "\n");

    public TextPreviewForm(string title, string text, string okText, int max)
    {
        _original = text;
        _shown = text.Replace("\r\n", "\n").Replace("\n", "\r\n");
        _max = max;

        Text = title;
        Size = LogicalToDeviceUnits(new Size(900, 680));
        StartPosition = FormStartPosition.CenterParent;
        Font = new Font("Yu Gothic UI", 9.5f);

        _box = new TextBox
        {
            Dock = DockStyle.Fill, Multiline = true, AcceptsReturn = true, ScrollBars = ScrollBars.Both, WordWrap = false,
            MaxLength = int.MaxValue, // 既定の 32,767 文字では、長い内容に書き足せない
            Font = new Font("Consolas", 10f), Text = _shown,
        };
        _ok = new Button { Text = okText, DialogResult = DialogResult.OK, AutoSize = true };
        var cancel = new Button { Text = "キャンセル", DialogResult = DialogResult.Cancel, AutoSize = true };
        var bar = new FlowLayoutPanel
        {
            Dock = DockStyle.Bottom, Height = LogicalToDeviceUnits(42), FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(6),
        };
        bar.Controls.AddRange([cancel, _ok]);
        _info = new Label { Dock = DockStyle.Bottom, Height = LogicalToDeviceUnits(24), Padding = new Padding(6, 4, 0, 0) };

        Controls.Add(_box);
        Controls.Add(_info);
        Controls.Add(bar);
        CancelButton = cancel;

        _box.TextChanged += (_, _) => UpdateState();
        FormClosing += OnClosing;
        Shown += (_, _) => { _box.Focus(); _box.Select(0, 0); };
        UpdateState();
    }

    private void UpdateState()
    {
        string s = Current;
        int over = s.Length - _max;
        _ok.Enabled = over <= 0 && s.Trim().Length > 0;
        _info.ForeColor = over > 0 ? Color.Firebrick : Color.DimGray;
        _info.Text = $"{s.Length:N0}" + (_max == int.MaxValue ? "" : $" / {_max:N0}") + " 文字"
            + (over > 0 ? $"　上限を {over:N0} 文字超えています。削ると送信できます。" : "　ここで書き換えると、その内容で送信します。");
    }

    private void OnClosing(object? sender, FormClosingEventArgs e)
    {
        if (DialogResult == DialogResult.OK || !Edited) return;
        if (MessageBox.Show(this, "書き換えた内容を捨てて閉じますか？", Text, MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
            e.Cancel = true;
    }
}
