namespace PhotoboothPrintServer;

internal static class Program
{
    [STAThread]
    static void Main()
    {
        var app = new App();
        app.InitializeComponent(); // memuat App.xaml (tema)
        app.Run();                 // MainWindow dibuat di App.OnStartup
    }
}
