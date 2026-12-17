using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using PhotoboothPrintServer.Models;
using PhotoboothPrintServer.Services;

namespace PhotoboothPrintServer.UI.ViewModels;

/// <summary>Satu printer di daftar (kotak centang = printer aktif, satu worker print per printer aktif).</summary>
public partial class PrinterItemViewModel : ObservableObject
{
    private bool _silent;

    public string Name { get; }
    public bool IsVirtual { get; }
    public bool IsDefault { get; }
    public string DisplayName => IsVirtual ? $"{Name} (virtual)" : Name;

    /// <summary>Dipanggil saat user mencentang / melepas centang (tidak dipanggil oleh SetActive).</summary>
    public Action<PrinterItemViewModel>? ActiveChanged { get; set; }

    [ObservableProperty] private bool _isActive;
    [ObservableProperty] private bool _available = true;
    [ObservableProperty] private string _statusText = "Not checked";
    [ObservableProperty] private Brush _statusBrush = UiRes.Get("QueuedFg");
    [ObservableProperty] private Brush _statusBg = UiRes.Get("QueuedBg");
    [ObservableProperty] private string _subText = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(SpoolerText))] private int _spoolerJobs;
    [ObservableProperty] private string _currentJobText = "-";

    public string SpoolerText => $"Spooler {SpoolerJobs}/{PrintManager.MaxSpoolerJobsPerPrinter}";

    public PrinterItemViewModel(string name, bool isVirtual, bool isDefault)
    {
        Name = name;
        IsVirtual = isVirtual;
        IsDefault = isDefault;
    }

    public PrinterItemViewModel(PrinterInfo info) : this(info.Name, info.IsVirtual, info.IsDefault)
    {
        SetStatus(info.IsOnline, info.StatusText);
    }

    partial void OnIsActiveChanged(bool value)
    {
        if (!_silent) ActiveChanged?.Invoke(this);
    }

    /// <summary>Ubah status centang tanpa memicu ActiveChanged (saat memuat dari setting).</summary>
    public void SetActive(bool value)
    {
        _silent = true;
        try { IsActive = value; }
        finally { _silent = false; }
    }

    public void SetStatus(bool available, string text)
    {
        Available = available;
        if (available)
        {
            StatusText = "Ready";
            StatusBrush = UiRes.Get("OkText");
            StatusBg = UiRes.Get("OkBg");
            SubText = string.IsNullOrWhiteSpace(text) || text == "Ready" ? "" : text;
        }
        else
        {
            StatusText = "Offline";
            StatusBrush = UiRes.Get("ErrText");
            StatusBg = UiRes.Get("ErrBg");
            SubText = string.IsNullOrWhiteSpace(text) ? "" : text;
        }
    }
}
