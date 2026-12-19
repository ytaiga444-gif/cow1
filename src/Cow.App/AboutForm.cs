using System.Diagnostics;
using System.Reflection;

namespace Cow.App;

/// <summary>バージョン情報ダイアログ（英語表記）。</summary>
internal sealed class AboutForm : Form
{
    public const string LicenseFileName = "LICENSE.txt";

    private readonly string _viewer;

    public AboutForm(string viewer)
    {
        _viewer = viewer;

        Text = "About COW1";
        FormBorderStyle = FormBorderStyle.FixedDialog;
        MaximizeBox = false;
        MinimizeBox = false;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.CenterParent;
        AutoScaleMode = AutoScaleMode.Dpi;
        AutoSize = true;
        AutoSizeMode = AutoSizeMode.GrowAndShrink;
        Font = new Font("Segoe UI", 9.5f);
        Padding = new Padding(16);

        var layout = new TableLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, ColumnCount = 1, Dock = DockStyle.Fill,
        };

        layout.Controls.Add(NewLabel("COW1 (Copilot Wrapper 1)", new Font(Font.FontFamily, 14f, FontStyle.Bold)));
        layout.Controls.Add(NewLabel($"Version {GetVersion()} (PoC)", null, bottom: 12));
        layout.Controls.Add(NewLabel("Author : ytaiga444-gif"));
        layout.Controls.Add(NewLabel("Built with Claude Code (Anthropic)", null, bottom: 12));
        layout.Controls.Add(NewLabel("Copyright (c) 2026 ytaiga444-gif"));
        layout.Controls.Add(NewLabel("Released under the MIT License. Provided AS IS, without warranty.", null, bottom: 12));
        layout.Controls.Add(NewLabel(
            "Not affiliated with or endorsed by Microsoft.\r\n\"Copilot\" is a trademark of Microsoft Corporation.",
            null, bottom: 16, color: Color.DimGray));

        var btnLicense = new Button { Text = "View License...", AutoSize = true, Padding = new Padding(6, 2, 6, 2) };
        btnLicense.Click += (_, _) => OpenLicense();
        var btnOk = new Button { Text = "OK", AutoSize = true, DialogResult = DialogResult.OK, Padding = new Padding(6, 2, 6, 2) };
        var buttons = new FlowLayoutPanel
        {
            AutoSize = true, AutoSizeMode = AutoSizeMode.GrowAndShrink, FlowDirection = FlowDirection.RightToLeft,
            Dock = DockStyle.Fill, WrapContents = false, Margin = Padding.Empty,
        };
        buttons.Controls.Add(btnOk);
        buttons.Controls.Add(btnLicense);
        layout.Controls.Add(buttons);

        Controls.Add(layout);
        AcceptButton = btnOk;
        CancelButton = btnOk;
    }

    /// <summary>csproj の &lt;Version&gt; を表示用に返す（"+ビルド情報" は除く）。</summary>
    public static string GetVersion()
    {
        var asm = typeof(AboutForm).Assembly;
        string? info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (!string.IsNullOrWhiteSpace(info))
        {
            int plus = info.IndexOf('+');
            return plus >= 0 ? info[..plus] : info;
        }
        return asm.GetName().Version?.ToString(2) ?? "?";
    }

    private void OpenLicense()
    {
        string path = Path.Combine(AppContext.BaseDirectory, LicenseFileName);
        if (!File.Exists(path))
        {
            MessageBox.Show(this, $"License file not found:\r\n{path}", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
            return;
        }
        try
        {
            var psi = new ProcessStartInfo(_viewer) { UseShellExecute = false };
            psi.ArgumentList.Add(path);
            Process.Start(psi);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            MessageBox.Show(this, $"Cannot start {_viewer}:\r\n{ex.Message}", Text, MessageBoxButtons.OK, MessageBoxIcon.Warning);
        }
    }

    private static Label NewLabel(string text, Font? font = null, int bottom = 2, Color? color = null)
    {
        var l = new Label { Text = text, AutoSize = true, Margin = new Padding(0, 0, 0, bottom) };
        if (font is not null) l.Font = font;
        if (color is { } c) l.ForeColor = c;
        return l;
    }
}
