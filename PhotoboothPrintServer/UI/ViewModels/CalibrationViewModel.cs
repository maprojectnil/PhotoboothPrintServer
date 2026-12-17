using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhotoboothPrintServer.Configuration;
using PhotoboothPrintServer.Models;
using PhotoboothPrintServer.Services;

namespace PhotoboothPrintServer.UI.ViewModels;

/// <summary>
/// Kalibrasi printer (zoom, geser kiri/kanan, atas/bawah) per printer. Nilai disimpan di PrinterProfile
/// dan dipakai ImagePrintService pada setiap cetak. Setiap perubahan langsung tersimpan.
/// </summary>
public partial class CalibrationViewModel : ObservableObject
{
    public const double MinZoom = 80, MaxZoom = 120, MaxOffsetMm = 20;
    private const double PreviewMaxPx = 230;

    private readonly PrinterProfileStore _store;
    private readonly Action<string> _log;
    private bool _loading;

    [ObservableProperty] private string _printerName = "";
    [ObservableProperty] private bool _hasPrinter;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _message = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ZoomText))] private double _zoomPercent = 100;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(OffsetXText))] private double _offsetXMm;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(OffsetYText))] private double _offsetYMm;

    // Pratinjau (px)
    [ObservableProperty] private double _paperWidthPx = 100;
    [ObservableProperty] private double _paperHeightPx = 150;
    [ObservableProperty] private double _imageLeftPx;
    [ObservableProperty] private double _imageTopPx;
    [ObservableProperty] private double _imageWidthPx = 100;
    [ObservableProperty] private double _imageHeightPx = 150;

    public string ZoomText => $"{ZoomPercent.ToString("0.0", CultureInfo.InvariantCulture)} %";
    public string OffsetXText => FormatOffset(OffsetXMm, "right", "left");
    public string OffsetYText => FormatOffset(OffsetYMm, "down", "up");

    public CalibrationViewModel(PrinterProfileStore store, Action<string> log)
    {
        _store = store;
        _log = log;
    }

    private static string FormatOffset(double mm, string positive, string negative)
    {
        if (Math.Abs(mm) < 0.05) return "0.0 mm";
        return $"{Math.Abs(mm).ToString("0.0", CultureInfo.InvariantCulture)} mm {(mm > 0 ? positive : negative)}";
    }

    public void Clear()
    {
        HasPrinter = false;
        PrinterName = "";
        Message = "";
    }

    public void Load(string printerName)
    {
        _loading = true;
        try
        {
            PrinterName = printerName;
            HasPrinter = true;
            Message = "";

            var profile = _store.GetOrCreate(printerName);
            ZoomPercent = profile.CalibrationZoomPercent > 0 ? profile.CalibrationZoomPercent : 100;
            OffsetXMm = profile.CalibrationOffsetXMm;
            OffsetYMm = profile.CalibrationOffsetYMm;
            UpdatePreview(profile);
        }
        finally
        {
            _loading = false;
        }
    }

    // ---- penyesuaian (CommandParameter = selisih, mis. "-1", "0.1") ----

    [RelayCommand]
    private void AdjustZoom(string? delta) => SetValues(zoom: ZoomPercent + Parse(delta));

    [RelayCommand]
    private void AdjustX(string? delta) => SetValues(x: OffsetXMm + Parse(delta));

    [RelayCommand]
    private void AdjustY(string? delta) => SetValues(y: OffsetYMm + Parse(delta));

    [RelayCommand] private void ResetZoom() => SetValues(zoom: 100);
    [RelayCommand] private void ResetX() => SetValues(x: 0);
    [RelayCommand] private void ResetY() => SetValues(y: 0);
    [RelayCommand] private void ResetAll() => SetValues(100, 0, 0);

    private static double Parse(string? text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) ? v : 0;

    private void SetValues(double? zoom = null, double? x = null, double? y = null)
    {
        if (!HasPrinter) return;

        if (zoom.HasValue) ZoomPercent = Math.Round(Math.Clamp(zoom.Value, MinZoom, MaxZoom), 1);
        if (x.HasValue) OffsetXMm = Math.Round(Math.Clamp(x.Value, -MaxOffsetMm, MaxOffsetMm), 1);
        if (y.HasValue) OffsetYMm = Math.Round(Math.Clamp(y.Value, -MaxOffsetMm, MaxOffsetMm), 1);

        Save();
    }

    private void Save()
    {
        if (_loading || !HasPrinter) return;

        var profile = _store.GetOrCreate(PrinterName);
        profile.PrinterName = PrinterName;
        profile.CalibrationZoomPercent = ZoomPercent;
        profile.CalibrationOffsetXMm = OffsetXMm;
        profile.CalibrationOffsetYMm = OffsetYMm;
        _store.Save(profile);

        UpdatePreview(profile);
        Message = "Saved. Print the calibration sheet to check the result.";
        _log($"Kalibrasi '{PrinterName}' disimpan (zoom {ZoomText}, X {OffsetXText}, Y {OffsetYText}).");
    }

    /// <summary>Pratinjau: kertas (kotak) dan area gambar yang sudah di-zoom dan digeser.</summary>
    private void UpdatePreview(PrinterProfile profile)
    {
        double w = profile.PrintWidthMm > 0 ? profile.PrintWidthMm : 102;
        double h = profile.PrintHeightMm > 0 ? profile.PrintHeightMm : 152;

        double k = PreviewMaxPx / Math.Max(w, h);
        double paperW = w * k, paperH = h * k;
        double imgW = paperW * ZoomPercent / 100.0;
        double imgH = paperH * ZoomPercent / 100.0;

        PaperWidthPx = paperW;
        PaperHeightPx = paperH;
        ImageWidthPx = imgW;
        ImageHeightPx = imgH;
        ImageLeftPx = (paperW - imgW) / 2.0 + OffsetXMm * k;
        ImageTopPx = (paperH - imgH) / 2.0 + OffsetYMm * k;
    }

    // ---- lembar uji ----

    [RelayCommand]
    private async Task PrintSheetAsync()
    {
        if (!HasPrinter || IsBusy) return;

        IsBusy = true;
        string? path = null;
        string printer = PrinterName;

        try
        {
            var profile = _store.GetOrCreate(printer);
            profile.PrinterName = printer;

            Message = "Sending the calibration sheet...";
            _log($"Mencetak lembar kalibrasi ke '{printer}'...");

            await Task.Run(() =>
            {
                path = CalibrationSheetService.CreateSheet(printer, profile.PrintWidthMm, profile.PrintHeightMm);
                new ImagePrintService().PrintImage(printer, path, 1, profile, msg => _log($"[{printer}] {msg}"));
            });

            Message = "Calibration sheet sent to the printer.";
        }
        catch (Exception ex)
        {
            Message = $"Could not print: {ex.Message}";
            _log($"Gagal mencetak lembar kalibrasi: {ex.Message}");
        }
        finally
        {
            if (path != null)
            {
                try { File.Delete(path); } catch { /* file sementara, boleh gagal */ }
            }
            IsBusy = false;
        }
    }
}
