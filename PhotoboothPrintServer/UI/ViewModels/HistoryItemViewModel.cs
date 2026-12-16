using System.Windows.Media;
using PhotoboothPrintServer.Models;

namespace PhotoboothPrintServer.UI.ViewModels;

public class HistoryItemViewModel
{
    public string JobId { get; }
    public string FileName { get; }
    public int Copies { get; }
    public string PrinterName { get; }
    public string ProfileSummary { get; }
    public string StatusLabel { get; }
    public Brush ChipFg { get; }
    public Brush ChipBg { get; }
    public string CreatedText { get; }
    public string CompletedText { get; }
    public string ErrorText { get; }

    public HistoryItemViewModel(PrintHistoryEntry e)
    {
        JobId = e.JobId;
        FileName = e.FileName;
        Copies = e.Copies;
        PrinterName = e.PrinterName;
        ProfileSummary = e.ProfileSummary;
        CreatedText = e.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss");
        CompletedText = e.CompletedAt?.ToString("yyyy-MM-dd HH:mm:ss") ?? "-";
        ErrorText = e.ErrorMessage ?? "";

        if (e.Status == PrintJobStatus.Failed)
        {
            StatusLabel = "✕ Gagal"; ChipFg = UiRes.Get("ErrText"); ChipBg = UiRes.Get("ErrBg");
        }
        else
        {
            StatusLabel = "✓ Selesai"; ChipFg = UiRes.Get("OkText"); ChipBg = UiRes.Get("OkBg");
        }
    }
}
