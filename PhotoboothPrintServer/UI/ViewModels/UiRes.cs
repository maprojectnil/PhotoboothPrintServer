using System.Windows;
using System.Windows.Media;

namespace PhotoboothPrintServer.UI.ViewModels;

/// <summary>Ambil brush dari Theme.xaml (token desain) untuk ViewModel yang membawa warna chip.</summary>
internal static class UiRes
{
    public static Brush Get(string key) =>
        Application.Current?.TryFindResource(key) as Brush ?? Brushes.Gray;
}

/// <summary>Satu baris log (terbaru di atas, dibatasi 500 baris).</summary>
public sealed record LogLine(DateTime Time, string Message)
{
    public string TimeText => Time.ToString("HH:mm:ss");
}
