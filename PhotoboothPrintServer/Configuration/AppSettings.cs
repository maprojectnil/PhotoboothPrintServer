namespace PhotoboothPrintServer.Configuration;

public class AppSettings
{
    /// <summary>Dipertahankan untuk kompatibilitas (printer tunggal versi lama).</summary>
    public string SelectedPrinter { get; set; } = string.Empty;

    /// <summary>Daftar printer aktif. Satu worker print berjalan untuk tiap printer di sini.</summary>
    public List<string> ActivePrinters { get; set; } = new();

    public int ApiPort { get; set; } = 8080;

    /// <summary>
    /// Migrasi: kalau ActivePrinters kosong dan SelectedPrinter terisi (setting versi lama),
    /// isi list dari SelectedPrinter. Juga membersihkan entri kosong/duplikat.
    /// </summary>
    public void Normalize()
    {
        ActivePrinters ??= new List<string>();
        ActivePrinters = ActivePrinters
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (ActivePrinters.Count == 0 && !string.IsNullOrWhiteSpace(SelectedPrinter))
            ActivePrinters.Add(SelectedPrinter);

        if (ActivePrinters.Count > 0 && string.IsNullOrWhiteSpace(SelectedPrinter))
            SelectedPrinter = ActivePrinters[0];
    }
}
