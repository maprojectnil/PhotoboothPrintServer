using System.ComponentModel;
using System.Windows;
using PhotoboothPrintServer.UI.ViewModels;

namespace PhotoboothPrintServer.UI.Views;

public partial class MainWindow : Window
{
    private readonly MainViewModel _vm;

    /// <summary>Dipicu saat jendela disembunyikan ke tray (untuk balon info).</summary>
    public event Action<string>? HiddenToTray;

    public MainWindow(MainViewModel vm)
    {
        InitializeComponent();

        // Ukuran awal menyesuaikan layar (maksimal 1180 x 760), bukan angka tetap.
        var area = SystemParameters.WorkArea;
        Width = Math.Min(1180, area.Width * 0.88);
        Height = Math.Min(760, area.Height * 0.88);

        _vm = vm;
        DataContext = vm;

        // Minimize juga disembunyikan ke tray, konsisten dengan tombol X.
        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
            {
                Hide();
                HiddenToTray?.Invoke("Aplikasi tetap berjalan di background.");
            }
        };
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        // Tombol X (atau Alt+F4) hanya menyembunyikan ke tray. Keluar sungguhan hanya lewat menu Exit di tray.
        if (!_vm.IsExiting)
        {
            e.Cancel = true;
            Hide();
            HiddenToTray?.Invoke("Aplikasi tetap berjalan di background. Klik kanan ikon tray untuk Exit.");
            return;
        }

        base.OnClosing(e);
    }
}
