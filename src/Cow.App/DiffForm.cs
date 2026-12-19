using Cow.Core.Diff;
using Cow.Core.Files;

namespace Cow.App;

/// <summary>ファイル提案 1 件の差分と、提案された全文を表示する。</summary>
public sealed class DiffForm : Form
{
    public DiffForm(PlannedChange c)
    {
        Text = $"{c.KindLabel}: {c.Path}";
        Width = 1000; Height = 720;
        StartPosition = FormStartPosition.CenterParent;
        Font = new Font("Yu Gothic UI", 9.5f);
        KeyPreview = true;
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape) Close(); };

        string fmt = c.Format is null ? "" : $"　文字コード: {c.Format.EncodingName}　改行: {c.Format.NewLineName}";
        var header = new Label
        {
            Dock = DockStyle.Top, Height = 28, Padding = new Padding(6, 6, 6, 0),
            Text = c.Kind == ChangeKind.Invalid ? $"⚠ 適用できません: {c.Error}" : $"{c.KindLabel}　+{c.Added} / -{c.Removed}{fmt}",
            ForeColor = c.Kind == ChangeKind.Invalid ? Color.Firebrick : Color.Black,
        };

        var tabs = new TabControl { Dock = DockStyle.Fill };
        var diffBox = Viewer();
        var fullBox = Viewer();
        tabs.TabPages.Add(new TabPage("差分") { Controls = { diffBox } });
        tabs.TabPages.Add(new TabPage("提案された全文") { Controls = { fullBox } });

        Controls.Add(tabs);
        Controls.Add(header);

        Load += (_, _) =>
        {
            RenderDiff(diffBox, c);
            fullBox.Text = c.Kind == ChangeKind.Delete ? "（削除）" : c.NewText ?? "";
        };
    }

    private static RichTextBox Viewer() => new()
    {
        Dock = DockStyle.Fill, ReadOnly = true, WordWrap = false, BackColor = Color.White,
        Font = new Font("Consolas", 10f), BorderStyle = BorderStyle.None, DetectUrls = false,
    };

    private static void RenderDiff(RichTextBox box, PlannedChange c)
    {
        if (c.Kind == ChangeKind.Unchanged) { box.Text = "（既存ファイルと同じ内容です）"; return; }
        if (c.Kind == ChangeKind.Delete && c.OldText is null) { box.Text = "（バイナリファイルの削除）"; return; }

        var lines = LineDiff.Compute(c.OldText, c.Kind == ChangeKind.Delete ? null : c.NewText);
        string unified = c.Kind == ChangeKind.Modify ? LineDiff.ToUnified(lines) : string.Join("\n",
            lines.Select(l => (l.Op == DiffOp.Insert ? "+" : l.Op == DiffOp.Delete ? "-" : " ") + l.Text)) + "\n";

        box.SuspendLayout();
        foreach (var line in unified.Split('\n'))
        {
            if (line.Length == 0) continue;
            (Color fore, Color back) = line[0] switch
            {
                '+' => (Color.DarkGreen, Color.FromArgb(230, 255, 237)),
                '-' => (Color.DarkRed, Color.FromArgb(255, 235, 233)),
                '@' => (Color.SteelBlue, Color.FromArgb(240, 245, 255)),
                _ => (Color.Black, Color.White),
            };
            box.SelectionStart = box.TextLength;
            box.SelectionColor = fore;
            box.SelectionBackColor = back;
            box.AppendText(line.TrimEnd('\r') + "\n");
        }
        box.SelectionStart = 0;
        box.ScrollToCaret();
        box.ResumeLayout();
    }
}

/// <summary>送信内容の確認など、テキストを見せて OK / キャンセルを選ばせる。</summary>
public sealed class TextPreviewForm : Form
{
    public TextPreviewForm(string title, string text, string okText)
    {
        Text = title;
        Width = 900; Height = 700;
        StartPosition = FormStartPosition.CenterParent;
        Font = new Font("Yu Gothic UI", 9.5f);

        var box = new TextBox
        {
            Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false,
            Font = new Font("Consolas", 10f), Text = text.Replace("\r\n", "\n").Replace("\n", "\r\n"), BackColor = Color.White,
        };
        var ok = new Button { Text = okText, DialogResult = DialogResult.OK, AutoSize = true };
        var cancel = new Button { Text = "キャンセル", DialogResult = DialogResult.Cancel, AutoSize = true };
        var bar = new FlowLayoutPanel { Dock = DockStyle.Bottom, Height = 40, FlowDirection = FlowDirection.RightToLeft, Padding = new Padding(6) };
        bar.Controls.AddRange([cancel, ok]);
        var info = new Label { Dock = DockStyle.Bottom, Height = 22, Padding = new Padding(6, 4, 0, 0), Text = $"{text.Length:N0} 文字" };

        Controls.Add(box);
        Controls.Add(info);
        Controls.Add(bar);
        AcceptButton = ok;
        CancelButton = cancel;
    }
}
