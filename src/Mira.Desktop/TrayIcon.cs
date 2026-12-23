using System.Drawing;
using WinForms = System.Windows.Forms;

namespace Mira.Desktop;

/// <summary>The icon next to the clock: opens the window, or exits MIRA for real.</summary>
internal sealed class TrayIcon : IDisposable
{
    private readonly WinForms.NotifyIcon _icon;
    private readonly WinForms.ContextMenuStrip _menu = new();
    private readonly Icon? _image = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);

    public TrayIcon(Action open, Action exit)
    {
        _menu.Items.Add("Open MIRA", null, (_, _) => open());
        _menu.Items.Add("Exit (stops backups)", null, (_, _) => exit());
        _icon = new WinForms.NotifyIcon { Icon = _image, Text = "MIRA", ContextMenuStrip = _menu, Visible = true };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left)
            {
                open();
            }
        };
        _icon.BalloonTipClicked += (_, _) => open();
    }

    public void SetText(string text) => _icon.Text = text.Length > 120 ? text[..120] : text;

    public void Tell(string title, string text) => _icon.ShowBalloonTip(8000, title, text, WinForms.ToolTipIcon.Info);

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
        _menu.Dispose();
        _image?.Dispose();
    }
}
