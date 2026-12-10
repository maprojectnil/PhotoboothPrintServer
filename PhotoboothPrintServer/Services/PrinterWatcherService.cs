using PhotoboothPrintServer.Configuration;
using PhotoboothPrintServer.Models;

namespace PhotoboothPrintServer.Services;

/// <summary>
/// Status printer aktif, TANPA polling berkala: tidak ada query WMI di latar belakang yang
/// bersaing dengan driver saat mencetak. Pengecekan hanya terjadi saat diminta
/// (CheckNow: startup, tombol refresh) atau dilaporkan oleh PrintManager saat ia mengecek
/// printer sebelum mengambil job (lihat ReportAvailability).
///
/// Tidak pernah throw ke caller.
/// </summary>
public class PrinterWatcherService : IDisposable
{
    private readonly PrinterService _printerService;
    private readonly AppSettingsService _settingsService;
    private readonly Dictionary<string, bool> _lastOnline = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _lock = new();

    /// <summary>Dipicu setiap printer selesai dicek (membawa nama printer lewat PrinterInfo.Name).</summary>
    public event Action<PrinterInfo?>? StatusPolled;

    /// <summary>Dipicu HANYA saat status online/offline sebuah printer BERUBAH - untuk log.</summary>
    public event Action<PrinterInfo>? StatusChanged;

    public PrinterWatcherService(PrinterService printerService, AppSettingsService settingsService)
    {
        _printerService = printerService;
        _settingsService = settingsService;
    }

    /// <summary>Cek awal sekali di latar belakang (bukan loop).</summary>
    public void Start() => _ = Task.Run(CheckNow);

    public void Stop() { }

    /// <summary>
    /// Cek status semua printer aktif sekarang juga (WMI, hanya saat dipanggil). Dipanggil dari
    /// startup dan tombol Refresh; tidak untuk dipanggil berulang di latar belakang.
    /// </summary>
    public void CheckNow()
    {
        try
        {
            AppSettings settings = _settingsService.Load();

            if (settings.ActivePrinters.Count == 0)
            {
                StatusPolled?.Invoke(null);
                return;
            }

            foreach (string name in settings.ActivePrinters)
            {
                PrinterInfo? info = _printerService.GetPrinterStatus(name, forceRefresh: true);
                Publish(name, info);
            }
        }
        catch
        {
            // Diabaikan; user bisa menekan Refresh lagi.
        }
    }

    /// <summary>
    /// Dilaporkan PrintManager saat cek ringan sebelum job menemukan printer siap/tidak siap,
    /// supaya UI/tray ikut diperbarui tanpa polling.
    /// </summary>
    public void ReportAvailability(string printerName, bool available, string statusText)
    {
        var info = new PrinterInfo
        {
            Name = printerName,
            IsOnline = available,
            IsReady = available,
            StatusText = statusText
        };
        Publish(printerName, info);
    }

    private void Publish(string name, PrinterInfo? info)
    {
        bool changed = false;

        if (info != null)
        {
            lock (_lock)
            {
                bool online = info.IsOnline;
                changed = _lastOnline.TryGetValue(name, out bool prev) && prev != online;
                _lastOnline[name] = online;
            }
        }

        StatusPolled?.Invoke(info);
        if (changed && info != null) StatusChanged?.Invoke(info);
    }

    public void Dispose() => Stop();
}
