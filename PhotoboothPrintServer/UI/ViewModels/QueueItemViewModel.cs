using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using PhotoboothPrintServer.Models;

namespace PhotoboothPrintServer.UI.ViewModels;

/// <summary>Satu baris Print Queue. Update per item (Update), jangan membuat ulang seluruh daftar.</summary>
public partial class QueueItemViewModel : ObservableObject
{
    public string JobId { get; }
    public string FileName { get; private set; } = "";
    public int Copies { get; private set; }
    public string CreatedText { get; private set; } = "";
    public PrintJobStatus Status { get; private set; }

    [ObservableProperty] private string _statusLabel = "";
    [ObservableProperty] private Brush _chipFg = Brushes.White;
    [ObservableProperty] private Brush _chipBg = Brushes.Gray;
    [ObservableProperty] private string _printerText = "Ditahan di server";
    [ObservableProperty] private string _errorText = "";

    public QueueItemViewModel(PrintJob job)
    {
        JobId = job.JobId;
        Update(job);
    }

    public void Update(PrintJob job)
    {
        FileName = job.FileName;
        Copies = job.Copies;
        CreatedText = job.CreatedAt.ToString("HH:mm:ss");
        Status = job.Status;
        OnPropertyChanged(nameof(FileName));
        OnPropertyChanged(nameof(Copies));
        OnPropertyChanged(nameof(CreatedText));
        OnPropertyChanged(nameof(Status));

        switch (job.Status)
        {
            case PrintJobStatus.Printing:
                StatusLabel = "● Mencetak"; ChipFg = UiRes.Get("AccentHi"); ChipBg = UiRes.Get("PrintingBg"); break;
            case PrintJobStatus.Completed:
                StatusLabel = "✓ Selesai"; ChipFg = UiRes.Get("OkText"); ChipBg = UiRes.Get("OkBg"); break;
            case PrintJobStatus.Failed:
                StatusLabel = "✕ Gagal"; ChipFg = UiRes.Get("ErrText"); ChipBg = UiRes.Get("ErrBg"); break;
            default:
                StatusLabel = "○ Menunggu"; ChipFg = UiRes.Get("QueuedFg"); ChipBg = UiRes.Get("QueuedBg"); break;
        }

        PrinterText = string.IsNullOrWhiteSpace(job.AssignedPrinter) ? "Ditahan di server" : job.AssignedPrinter!;
        ErrorText = job.ErrorMessage ?? "";
    }
}
