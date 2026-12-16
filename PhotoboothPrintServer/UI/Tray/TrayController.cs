using System.Drawing;
using PhotoboothPrintServer.UI.ViewModels;
using PhotoboothPrintServer.Utilities;
using WF = System.Windows.Forms;

namespace PhotoboothPrintServer.UI.Tray;

/// <summary>
/// Ikon System Tray (WinForms NotifyIcon tetap dipakai lewat UseWindowsForms).
/// Menu: Open, Start/Stop Server, Refresh Printer, Exit. Tiga status ikon: hijau (siap),
/// oranye (printer offline / belum dipilih), abu-abu (server berhenti).
/// </summary>
public sealed class TrayController : IDisposable
{
    private readonly MainViewModel _vm;
    private readonly WF.NotifyIcon _icon;
    private readonly WF.ToolStripMenuItem _startItem;
    private readonly WF.ToolStripMenuItem _stopItem;
    private Color? _lastColor;

    public TrayController(MainViewModel vm, Action showWindow, Action exit)
    {
        _vm = vm;

        var menu = new WF.ContextMenuStrip();
        var open = new WF.ToolStripMenuItem("Open");
        _startItem = new WF.ToolStripMenuItem("Start Server");
        _stopItem = new WF.ToolStripMenuItem("Stop Server");
        var refresh = new WF.ToolStripMenuItem("Refresh Printer");
        var exitItem = new WF.ToolStripMenuItem("Exit");

        open.Click += (_, _) => showWindow();
        _startItem.Click += (_, _) => { if (!_vm.ServerRunning) _ = _vm.StartServerAsync(); };
        _stopItem.Click += (_, _) => { if (_vm.ServerRunning) _ = _vm.StopServerAsync(); };
        refresh.Click += (_, _) => _ = _vm.RefreshPrintersAsync();
        exitItem.Click += (_, _) => exit();

        menu.Items.AddRange(new WF.ToolStripItem[]
        {
            open, new WF.ToolStripSeparator(), _startItem, _stopItem, refresh, new WF.ToolStripSeparator(), exitItem
        });

        _icon = new WF.NotifyIcon
        {
            ContextMenuStrip = menu,
            Text = "Photobooth Print Server",
            Icon = TrayIconFactory.CreateStatusIcon(Color.Gray),
            Visible = true
        };
        _icon.DoubleClick += (_, _) => showWindow();

        _vm.StatusChanged += Refresh;
        Refresh();
    }

    /// <summary>Perbarui tooltip dan warna ikon sesuai status server dan printer aktif.</summary>
    public void Refresh()
    {
        bool serverRunning = _vm.ServerRunning;
        var active = _vm.Printers.Where(p => p.IsActive).ToList();
        int offline = active.Count(p => !p.Available);

        Color color;
        string text;

        if (!serverRunning)
        {
            color = Color.Gray;
            text = "Server: Stopped";
        }
        else if (active.Count == 0)
        {
            color = Color.Orange;
            text = "Server: Running | Printer: (belum dipilih)";
        }
        else if (offline > 0)
        {
            color = Color.Orange;
            text = $"Server: Running | Printer: {offline} offline";
        }
        else
        {
            color = Color.Green;
            text = "Server: Running | Printer: Ready";
        }

        string tooltip = $"{text} | Queue: {_vm.QueueLength}";
        if (tooltip.Length > 63) tooltip = tooltip[..60] + "..."; // batas NotifyIcon.Text

        _icon.Text = tooltip;

        if (_lastColor != color)
        {
            var old = _icon.Icon;
            _icon.Icon = TrayIconFactory.CreateStatusIcon(color);
            old?.Dispose();
            _lastColor = color;
        }

        _startItem.Enabled = !serverRunning;
        _stopItem.Enabled = serverRunning;
    }

    public void ShowBalloon(string title, string message) =>
        _icon.ShowBalloonTip(1500, title, message, WF.ToolTipIcon.Info);

    public void Dispose()
    {
        _vm.StatusChanged -= Refresh;
        _icon.Visible = false;
        _icon.Dispose();
    }
}
