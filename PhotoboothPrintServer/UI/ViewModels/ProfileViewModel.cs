using System.Collections.ObjectModel;
using System.Globalization;
using System.Text.Json;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhotoboothPrintServer.Configuration;
using PhotoboothPrintServer.Models;
using PhotoboothPrintServer.Services;

namespace PhotoboothPrintServer.UI.ViewModels;

/// <summary>Printer tujuan di popup "Salin profil ke printer lain".</summary>
public partial class CopyTargetViewModel : ObservableObject
{
    public string Name { get; }
    public string DisplayName { get; }
    public bool IsEnabled { get; }
    [ObservableProperty] private bool _isSelected;

    public CopyTargetViewModel(PrinterItemViewModel printer)
    {
        Name = printer.Name;
        DisplayName = printer.DisplayName;
        IsEnabled = !printer.IsVirtual; // printer virtual tidak jadi tujuan salin
    }
}

/// <summary>
/// Profil satu printer (port dari LoadPrinterProfileUi / ProfileControl_Changed di MainForm lama).
/// Isi dropdown selalu diambil dari driver printer. Setiap perubahan langsung disimpan.
/// </summary>
public partial class ProfileViewModel : ObservableObject
{
    private readonly PrinterService _printers;
    private readonly PrinterProfileStore _store;
    private readonly Action<string> _log;
    private readonly Func<IEnumerable<PrinterItemViewModel>> _allPrinters;
    private readonly DispatcherTimer _customDebounce;

    private PrinterCapabilities _caps = new();
    private bool _loading;

    public ObservableCollection<string> PaperSizes { get; } = new();
    public ObservableCollection<PrintQualityLevel> Qualities { get; } = new();
    public ObservableCollection<string> ColorModes { get; } = new();
    public IReadOnlyList<string> Orientations { get; } = new[] { "Portrait", "Landscape", "Auto" };
    public ObservableCollection<string> PrintSizes { get; } = new();
    public IReadOnlyList<ScalingMode> Scalings { get; } = Enum.GetValues<ScalingMode>();
    public IReadOnlyList<PrintPositionMode> Positions { get; } =
        new[] { PrintPositionMode.Center, PrintPositionMode.TopLeft };
    public ObservableCollection<string> PaperTypes { get; } = new();
    public ObservableCollection<CopyTargetViewModel> CopyTargets { get; } = new();

    [ObservableProperty] private string _printerName = "";
    [ObservableProperty] private bool _hasPrinter;
    [ObservableProperty] private string _infoText = "-";

    [ObservableProperty] private string? _selectedPaperSize;
    [ObservableProperty] private PrintQualityLevel _selectedQuality = PrintQualityLevel.High;
    [ObservableProperty] private string? _selectedColorMode;
    [ObservableProperty] private int _selectedOrientationIndex;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsCustomSize))] private string? _selectedPrintSize;
    [ObservableProperty] private ScalingMode _selectedScaling = ScalingMode.FitToPage;
    [ObservableProperty] private PrintPositionMode _selectedPosition = PrintPositionMode.Center;
    [ObservableProperty] private int _selectedPaperTypeIndex;
    [ObservableProperty] private bool _borderless;
    [ObservableProperty] private bool _exactMm;
    [ObservableProperty] private string _customWidthMm = "";
    [ObservableProperty] private string _customHeightMm = "";

    [ObservableProperty] private string _borderlessNote = "";
    [ObservableProperty] private bool _borderlessWarn;

    [ObservableProperty] private double _previewWidth = 100;
    [ObservableProperty] private double _previewHeight = 150;
    [ObservableProperty] private string _previewLabel = "";

    [ObservableProperty] private bool _isCopyOpen;
    [ObservableProperty] private string _copyResult = "";

    public bool IsCustomSize =>
        string.Equals(SelectedPrintSize, PrintSizeProfile.CustomName, StringComparison.OrdinalIgnoreCase);

    public ProfileViewModel(
        PrinterService printers,
        PrinterProfileStore store,
        Action<string> log,
        Func<IEnumerable<PrinterItemViewModel>> allPrinters)
    {
        _printers = printers;
        _store = store;
        _log = log;
        _allPrinters = allPrinters;

        // Input mm custom: simpan setelah berhenti mengetik ~400 ms, bukan tiap ketikan.
        _customDebounce = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) };
        _customDebounce.Tick += (_, _) =>
        {
            _customDebounce.Stop();
            Save();
        };
    }

    // ---- perubahan dari UI -> simpan ----
    partial void OnSelectedPaperSizeChanged(string? value) { UpdateBorderlessNote(); Changed(); }
    partial void OnSelectedQualityChanged(PrintQualityLevel value) => Changed();
    partial void OnSelectedColorModeChanged(string? value) => Changed();
    partial void OnSelectedOrientationIndexChanged(int value) { UpdatePreview(); Changed(); }
    partial void OnSelectedPrintSizeChanged(string? value) { UpdatePreview(); Changed(); }
    partial void OnSelectedScalingChanged(ScalingMode value) => Changed();
    partial void OnSelectedPositionChanged(PrintPositionMode value) => Changed();
    partial void OnSelectedPaperTypeIndexChanged(int value) => Changed();
    partial void OnBorderlessChanged(bool value) { UpdateBorderlessNote(); Changed(); }
    partial void OnExactMmChanged(bool value) => Changed();
    partial void OnCustomWidthMmChanged(string value) => ChangedDebounced();
    partial void OnCustomHeightMmChanged(string value) => ChangedDebounced();

    private void Changed()
    {
        if (_loading) return;
        Save();
    }

    private void ChangedDebounced()
    {
        if (_loading) return;
        UpdatePreview();
        _customDebounce.Stop();
        _customDebounce.Start();
    }

    // ---- muat profil ----

    public void Clear()
    {
        _loading = true;
        try
        {
            HasPrinter = false;
            PrinterName = "";
            PaperSizes.Clear();
            Qualities.Clear();
            ColorModes.Clear();
            PrintSizes.Clear();
            PaperTypes.Clear();
            InfoText = "-";
            BorderlessNote = "";
        }
        finally { _loading = false; }
    }

    /// <summary>Memuat kapabilitas asli printer (dari driver) dan profil tersimpan, lalu menampilkannya.</summary>
    public void Load(string printerName)
    {
        _customDebounce.Stop();
        _loading = true;
        try
        {
            PrinterName = printerName;
            HasPrinter = true;
            _caps = _printers.GetCapabilities(printerName);
            var profile = _store.GetOrCreate(printerName);
            profile.PrinterName = printerName;

            // Paper Size: hanya yang dilaporkan driver
            PaperSizes.Clear();
            foreach (var size in _caps.PaperSizes) PaperSizes.Add(size);
            SelectedPaperSize = PaperSizes.Contains(profile.PaperSizeName) ? profile.PaperSizeName : PaperSizes.FirstOrDefault();

            // Print Quality: level yang tersedia di driver (fallback High)
            Qualities.Clear();
            var levels = _caps.QualityOptions.Select(q => q.Level).Distinct().ToList();
            if (levels.Count == 0) levels.Add(PrintQualityLevel.High);
            foreach (var level in levels) Qualities.Add(level);
            SelectedQuality = Qualities.Contains(profile.PrintQuality) ? profile.PrintQuality : Qualities[0];

            // Color Mode: Monochrome hanya kalau printer mendukung warna
            ColorModes.Clear();
            ColorModes.Add("Color");
            if (_caps.SupportsColor) ColorModes.Add("Monochrome");
            SelectedColorMode = profile.ColorMode || !_caps.SupportsColor ? "Color" : "Monochrome";

            // Orientation: 0 Portrait, 1 Landscape, 2 Auto
            SelectedOrientationIndex = profile.OrientationAuto ? 2 : (profile.Landscape ? 1 : 0);

            // Print Size (preset + Custom), default 4R
            PrintSizes.Clear();
            foreach (var preset in PrintSizeProfile.Presets) PrintSizes.Add(preset.Name);
            PrintSizes.Add(PrintSizeProfile.CustomName);
            string sizeName = string.IsNullOrWhiteSpace(profile.PrintSizeName) ? "4R" : profile.PrintSizeName;
            SelectedPrintSize = PrintSizes.FirstOrDefault(n => string.Equals(n, sizeName, StringComparison.OrdinalIgnoreCase)) ?? "4R";
            CustomWidthMm = profile.PrintWidthMm > 0 ? profile.PrintWidthMm.ToString("0.#", CultureInfo.InvariantCulture) : "";
            CustomHeightMm = profile.PrintHeightMm > 0 ? profile.PrintHeightMm.ToString("0.#", CultureInfo.InvariantCulture) : "";

            SelectedScaling = profile.Scaling;
            SelectedPosition = profile.Position == PrintPositionMode.Custom ? PrintPositionMode.Center : profile.Position;
            Borderless = profile.Borderless;
            ExactMm = profile.UseExactPaperSizeMm;

            // Paper Type: "Driver Default" + tipe yang dilaporkan driver
            PaperTypes.Clear();
            PaperTypes.Add("Driver Default");
            foreach (var mt in _caps.MediaTypes) PaperTypes.Add(mt.Name);
            int mtIdx = 0;
            if (profile.MediaTypeId >= 0)
            {
                int found = _caps.MediaTypes.FindIndex(m => m.Id == profile.MediaTypeId);
                if (found >= 0) mtIdx = found + 1;
            }
            SelectedPaperTypeIndex = mtIdx;

            InfoText = $"{_caps.PaperSizes.Count} paper sizes detected  |  " +
                       (_caps.SupportsColor ? "Color printer" : "Monochrome printer");

            UpdateBorderlessNote();
            UpdatePreview();

            // Simpan nilai default yang baru terisi (seperti MainForm lama), tanpa log.
            var toSave = _store.GetOrCreate(printerName);
            toSave.PrinterName = printerName;
            ApplyTo(toSave);
            _store.Save(toSave);
        }
        finally
        {
            _loading = false;
        }
    }

    // ---- simpan ----

    private void ApplyTo(PrinterProfile profile)
    {
        profile.PaperSizeName = SelectedPaperSize ?? string.Empty;
        profile.PrintQuality = SelectedQuality;
        profile.ColorMode = SelectedColorMode != "Monochrome";

        // Auto: profile.Landscape sengaja tidak disentuh supaya preferensi manual terakhir tetap ada.
        if (SelectedOrientationIndex == 2)
        {
            profile.OrientationAuto = true;
        }
        else
        {
            profile.OrientationAuto = false;
            profile.Landscape = SelectedOrientationIndex == 1;
        }

        profile.Borderless = Borderless;
        profile.UseExactPaperSizeMm = ExactMm;

        int mediaIdx = SelectedPaperTypeIndex - 1;
        if (SelectedPaperTypeIndex <= 0 || mediaIdx < 0 || mediaIdx >= _caps.MediaTypes.Count)
        {
            profile.MediaTypeId = -1;
            profile.MediaTypeName = string.Empty;
        }
        else
        {
            profile.MediaTypeId = _caps.MediaTypes[mediaIdx].Id;
            profile.MediaTypeName = _caps.MediaTypes[mediaIdx].Name;
        }

        string sizeName = SelectedPrintSize ?? "4R";
        profile.PrintSizeName = sizeName;
        if (IsCustomSize)
        {
            profile.PrintWidthMm = ParseMm(CustomWidthMm);
            profile.PrintHeightMm = ParseMm(CustomHeightMm);
        }
        else
        {
            var preset = PrintSizeProfile.FindPreset(sizeName);
            profile.PrintWidthMm = preset?.WidthMm ?? 0;
            profile.PrintHeightMm = preset?.HeightMm ?? 0;
        }

        profile.Scaling = SelectedScaling;
        profile.Position = SelectedPosition;
    }

    private void Save()
    {
        if (!HasPrinter || string.IsNullOrWhiteSpace(PrinterName)) return;

        var profile = _store.GetOrCreate(PrinterName);
        profile.PrinterName = PrinterName;
        ApplyTo(profile);
        _store.Save(profile);

        _log($"Printer Profile '{PrinterName}' disimpan " +
             $"(Paper: {profile.PaperSizeName}, Quality: {profile.PrintQuality}, " +
             $"Color: {(profile.ColorMode ? "Color" : "Monochrome")}, " +
             $"Orientation: {(profile.OrientationAuto ? "Auto" : (profile.Landscape ? "Landscape" : "Portrait"))}, " +
             $"Borderless: {profile.Borderless}, " +
             $"Exact mm Paper Size: {profile.UseExactPaperSizeMm}, " +
             $"Paper Type: {(string.IsNullOrEmpty(profile.MediaTypeName) ? "Driver Default" : profile.MediaTypeName)}, " +
             $"Print Size: {profile.PrintSizeName} [{profile.PrintWidthMm:0.#} x {profile.PrintHeightMm:0.#} mm], " +
             $"Scaling: {profile.Scaling}, Position: {profile.Position}).");
    }

    private static double ParseMm(string? text) =>
        double.TryParse(text, NumberStyles.Float, CultureInfo.InvariantCulture, out double v) && v > 0 ? v : 0;

    // ---- info tambahan ----

    private void UpdateBorderlessNote()
    {
        if (!Borderless || string.IsNullOrWhiteSpace(PrinterName) || string.IsNullOrWhiteSpace(SelectedPaperSize))
        {
            BorderlessNote = "";
            BorderlessWarn = false;
            return;
        }

        try
        {
            var cap = _printers.CheckBorderlessCapability(PrinterName, SelectedPaperSize);
            if (cap.LikelyTrueBorderless)
            {
                BorderlessNote = "Supported for this paper size";
                BorderlessWarn = false;
            }
            else if (!cap.PaperSizeFound)
            {
                BorderlessNote = "Paper size not found in the driver; borderless may not apply.";
                BorderlessWarn = true;
            }
            else
            {
                BorderlessNote = $"Hardware margin {cap.HardMarginXMm:0.#} x {cap.HardMarginYMm:0.#} mm; prints may still have a border.";
                BorderlessWarn = true;
            }
        }
        catch
        {
            BorderlessNote = "";
            BorderlessWarn = false;
        }
    }

    /// <summary>Pratinjau kasar: kotak berukuran proporsional dengan Print Size (dibalik kalau Landscape).</summary>
    private void UpdatePreview()
    {
        double w, h;
        string label;

        if (IsCustomSize)
        {
            w = ParseMm(CustomWidthMm);
            h = ParseMm(CustomHeightMm);
            label = $"Custom {w:0.#} x {h:0.#} mm";
        }
        else
        {
            var preset = PrintSizeProfile.FindPreset(SelectedPrintSize ?? "4R");
            w = preset?.WidthMm ?? 0;
            h = preset?.HeightMm ?? 0;
            label = preset == null ? "-" : $"{preset.Name} ({w:0.#} x {h:0.#} mm)";
        }

        if (w <= 0 || h <= 0) { w = 102; h = 152; }
        if (SelectedOrientationIndex == 1) (w, h) = (h, w);

        double scale = 170.0 / Math.Max(w, h);
        PreviewWidth = Math.Max(24, w * scale);
        PreviewHeight = Math.Max(24, h * scale);
        PreviewLabel = label;
    }

    // ---- Salin profil ke printer lain ----

    [RelayCommand]
    private void OpenCopy()
    {
        CopyTargets.Clear();
        foreach (var p in _allPrinters().Where(p => !string.Equals(p.Name, PrinterName, StringComparison.OrdinalIgnoreCase)))
        {
            var target = new CopyTargetViewModel(p) { IsSelected = p.IsActive && !p.IsVirtual };
            CopyTargets.Add(target);
        }

        CopyResult = CopyTargets.Count == 0 ? "There are no other printers." : "";
        IsCopyOpen = true;
    }

    [RelayCommand]
    private void CancelCopy() => IsCopyOpen = false;

    [RelayCommand]
    private void ConfirmCopy()
    {
        var targets = CopyTargets.Where(t => t.IsEnabled && t.IsSelected).Select(t => t.Name).ToList();
        if (targets.Count == 0)
        {
            CopyResult = "Select at least one target printer.";
            return;
        }

        CopyProfile(PrinterName, targets);
        CopyResult = $"Profile copied to {targets.Count} printer(s).";
        IsCopyOpen = false;
    }

    /// <summary>
    /// Salin profil dari satu printer ke printer lain. Tidak disalin mentah: Paper Size dan Media Type
    /// belum tentu ada di printer tujuan, dan MediaTypeId bisa berbeda antar printer.
    /// </summary>
    public void CopyProfile(string sourcePrinter, IEnumerable<string> targets)
    {
        var src = _store.GetOrCreate(sourcePrinter);
        string json = JsonSerializer.Serialize(src);

        foreach (var target in targets)
        {
            var before = _store.GetOrCreate(target);
            var copy = JsonSerializer.Deserialize<PrinterProfile>(json)!;
            copy.PrinterName = target;
            var caps = _printers.GetCapabilities(target);

            if (!caps.PaperSizes.Contains(copy.PaperSizeName))
            {
                _log($"[{target}] Paper Size '{copy.PaperSizeName}' tidak ada, pakai '{caps.PaperSizes.FirstOrDefault()}'.");
                copy.PaperSizeName = caps.PaperSizes.FirstOrDefault() ?? string.Empty;
            }

            // Paper Type: cocokkan berdasarkan nama, lalu pakai Id milik printer tujuan
            var media = caps.MediaTypes.FirstOrDefault(m => m.Name == copy.MediaTypeName);
            copy.MediaTypeId = media?.Id ?? -1;
            copy.MediaTypeName = media?.Name ?? string.Empty;

            // Kalibrasi khusus printer fisik masing-masing: tidak ikut disalin.
            copy.CalibrationZoomPercent = before.CalibrationZoomPercent;
            copy.CalibrationOffsetXMm = before.CalibrationOffsetXMm;
            copy.CalibrationOffsetYMm = before.CalibrationOffsetYMm;

            var changed = typeof(PrinterProfile).GetProperties()
                .Where(p => p.Name != nameof(PrinterProfile.PrinterName))
                .Where(p => !Equals(p.GetValue(before), p.GetValue(copy)))
                .Select(p => p.Name)
                .ToList();

            _store.Save(copy);
            _log($"Profil '{sourcePrinter}' disalin ke '{target}'. Field diganti: " +
                 (changed.Count == 0 ? "(tidak ada, sudah sama)" : string.Join(", ", changed)) + ".");
        }
    }
}
