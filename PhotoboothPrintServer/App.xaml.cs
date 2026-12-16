using System.Windows;
using PhotoboothPrintServer.UI.Tray;
using PhotoboothPrintServer.UI.ViewModels;
using PhotoboothPrintServer.UI.Views;

namespace PhotoboothPrintServer;

public partial class App : Application
{
    private MainViewModel? _vm;
    private MainWindow? _window;
    private TrayController? _tray;
    private bool _exiting;

    protected override void OnStartup(StartupEventArgs e)
    {
        // Tanpa handler ini exception yang tidak tertangkap mematikan seluruh aplikasi tanpa pesan.
        // Dengan handler ini, error ditampilkan dan aplikasi tetap berjalan (perilaku Program.cs lama).
        DispatcherUnhandledException += (_, ev) =>
        {
            MessageBox.Show(
                $"Terjadi error yang tidak terduga:\n\n{ev.Exception.Message}\n\n" +
                "Aplikasi akan mencoba tetap berjalan. Kalau error ini terus muncul, " +
                "laporkan pesan ini beserta langkah yang dilakukan sebelumnya.",
                "Error Tidak Terduga", MessageBoxButton.OK, MessageBoxImage.Error);
            ev.Handled = true;
        };
        AppDomain.CurrentDomain.UnhandledException += (_, ev) =>
        {
            var ex = ev.ExceptionObject as Exception;
            MessageBox.Show(
                $"Terjadi error fatal:\n\n{ex?.Message}\n\n" +
                (ev.IsTerminating ? "Aplikasi harus ditutup." : "Aplikasi akan mencoba tetap berjalan."),
                "Error Fatal", MessageBoxButton.OK, MessageBoxImage.Error);
        };

        base.OnStartup(e);

        _vm = new MainViewModel();
        _window = new MainWindow(_vm);
        _tray = new TrayController(_vm, ShowMainWindow, () => ExitApp(confirm: true));

        _window.HiddenToTray += message =>
            _tray.ShowBalloon("Photobooth Print Server", message);

        // Windows shutdown / log off: tutup tanpa konfirmasi.
        SessionEnding += (_, _) => ExitApp(confirm: false);

        _window.Show();
        _ = _vm.InitializeAsync();
    }

    private void ShowMainWindow()
    {
        if (_window == null) return;
        _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
    }

    private void ExitApp(bool confirm)
    {
        if (_exiting) return;

        if (confirm)
        {
            var answer = MessageBox.Show(
                "Keluar dari Photobooth Print Server? HTTP API dan Print Queue akan berhenti.",
                "Konfirmasi Exit", MessageBoxButton.YesNo, MessageBoxImage.Warning);
            if (answer != MessageBoxResult.Yes) return;
        }

        _exiting = true;
        if (_vm != null) _vm.IsExiting = true;

        try { _vm?.Shutdown(); } catch { /* diabaikan saat keluar */ }
        _tray?.Dispose();
        _window?.Close();
        Shutdown();
    }
}
