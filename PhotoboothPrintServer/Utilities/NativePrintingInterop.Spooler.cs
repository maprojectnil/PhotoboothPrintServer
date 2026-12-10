using System.Runtime.InteropServices;

namespace PhotoboothPrintServer.Utilities;

/// <summary>Satu job yang ada di spooler Windows (hasil EnumJobs level 1).</summary>
internal sealed class SpoolerJobInfo
{
    public int JobId { get; init; }
    public string Document { get; init; } = string.Empty;
    public uint Status { get; init; }

    /// <summary>Sedang dicetak (sudah mulai keluar ke printer).</summary>
    public bool IsPrinting => (Status & NativePrintingInterop.JOB_STATUS_PRINTING) != 0;

    /// <summary>Job bermasalah (error, offline, kertas habis, perlu intervensi).</summary>
    public bool HasProblem => (Status & NativePrintingInterop.JOB_STATUS_PROBLEM_MASK) != 0;
}

/// <summary>Status ringan satu printer dari winspool (tanpa WMI).</summary>
internal sealed class PrinterLightStatus
{
    public bool Exists { get; init; }
    public bool IsAvailable { get; init; }
    public string Text { get; init; } = "Tidak ditemukan";
}

/// <summary>
/// Bagian winspool untuk multi-printer: hitung/enumerasi job di spooler per printer, batalkan
/// job yang belum mulai dicetak, dan cek status printer yang ringan (tanpa query WMI) supaya
/// tidak bersaing dengan driver saat sedang mencetak. Semua fungsi defensif: gagal -> hasil
/// kosong / false, tidak pernah melempar exception ke caller.
/// </summary>
internal static partial class NativePrintingInterop
{
    // Status JOB_INFO
    internal const uint JOB_STATUS_PAUSED = 0x00000001;
    internal const uint JOB_STATUS_ERROR = 0x00000002;
    internal const uint JOB_STATUS_DELETING = 0x00000004;
    internal const uint JOB_STATUS_SPOOLING = 0x00000008;
    internal const uint JOB_STATUS_PRINTING = 0x00000010;
    internal const uint JOB_STATUS_OFFLINE = 0x00000020;
    internal const uint JOB_STATUS_PAPEROUT = 0x00000040;
    internal const uint JOB_STATUS_PRINTED = 0x00000080;
    internal const uint JOB_STATUS_DELETED = 0x00000100;
    internal const uint JOB_STATUS_USER_INTERVENTION = 0x00000400;
    internal const uint JOB_STATUS_COMPLETE = 0x00001000;
    internal const uint JOB_STATUS_RETAINED = 0x00002000;

    /// <summary>Job yang sudah selesai / sedang dihapus: tidak dihitung sebagai "masih di spooler".</summary>
    internal const uint JOB_STATUS_FINISHED_MASK =
        JOB_STATUS_DELETING | JOB_STATUS_DELETED | JOB_STATUS_PRINTED | JOB_STATUS_COMPLETE | JOB_STATUS_RETAINED;

    internal const uint JOB_STATUS_PROBLEM_MASK =
        JOB_STATUS_ERROR | JOB_STATUS_OFFLINE | JOB_STATUS_PAPEROUT | JOB_STATUS_USER_INTERVENTION;

    private const int JOB_CONTROL_DELETE = 5;

    // Status PRINTER_INFO_6
    private const uint PRINTER_STATUS_PAUSED = 0x00000001;
    private const uint PRINTER_STATUS_ERROR = 0x00000002;
    private const uint PRINTER_STATUS_PENDING_DELETION = 0x00000004;
    private const uint PRINTER_STATUS_OFFLINE = 0x00000080;
    private const uint PRINTER_STATUS_NOT_AVAILABLE = 0x00001000;
    private const uint PRINTER_ATTRIBUTE_WORK_OFFLINE = 0x00000400;

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEMTIME
    {
        public ushort wYear, wMonth, wDayOfWeek, wDay, wHour, wMinute, wSecond, wMilliseconds;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct JOB_INFO_1
    {
        public uint JobId;
        public IntPtr pPrinterName;
        public IntPtr pMachineName;
        public IntPtr pUserName;
        public IntPtr pDocument;
        public IntPtr pDatatype;
        public IntPtr pStatus;
        public uint Status;
        public uint Priority;
        public uint Position;
        public uint TotalPages;
        public uint PagesPrinted;
        public SYSTEMTIME Submitted;
    }

    [DllImport("winspool.drv", EntryPoint = "OpenPrinterW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool OpenPrinter(string pPrinterName, out IntPtr phPrinter, IntPtr pDefault);

    [DllImport("winspool.drv", SetLastError = true)]
    private static extern bool ClosePrinter(IntPtr hPrinter);

    [DllImport("winspool.drv", EntryPoint = "EnumJobsW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool EnumJobs(
        IntPtr hPrinter, uint firstJob, uint noJobs, uint level,
        IntPtr pJob, uint cbBuf, out uint pcbNeeded, out uint pcReturned);

    [DllImport("winspool.drv", EntryPoint = "SetJobW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetJob(IntPtr hPrinter, uint jobId, uint level, IntPtr pJob, uint command);

    [DllImport("winspool.drv", EntryPoint = "GetPrinterW", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool GetPrinter(IntPtr hPrinter, uint level, IntPtr pPrinter, uint cbBuf, out uint pcbNeeded);

    /// <summary>
    /// Semua job yang masih aktif di spooler printer ini (yang sudah selesai/dihapus tidak
    /// ikut). Mengembalikan list kosong kalau printer tidak bisa dibuka.
    /// </summary>
    public static List<SpoolerJobInfo> GetSpoolerJobs(string printerName)
    {
        var result = new List<SpoolerJobInfo>();
        if (string.IsNullOrWhiteSpace(printerName)) return result;

        IntPtr hPrinter = IntPtr.Zero;
        IntPtr buffer = IntPtr.Zero;

        try
        {
            if (!OpenPrinter(printerName, out hPrinter, IntPtr.Zero)) return result;

            EnumJobs(hPrinter, 0, 100, 1, IntPtr.Zero, 0, out uint needed, out _);
            if (needed == 0) return result;

            buffer = Marshal.AllocHGlobal((int)needed);
            if (!EnumJobs(hPrinter, 0, 100, 1, buffer, needed, out _, out uint returned)) return result;

            int stride = Marshal.SizeOf<JOB_INFO_1>();
            for (int i = 0; i < returned; i++)
            {
                var info = Marshal.PtrToStructure<JOB_INFO_1>(buffer + i * stride);
                if ((info.Status & JOB_STATUS_FINISHED_MASK) != 0) continue;

                result.Add(new SpoolerJobInfo
                {
                    JobId = (int)info.JobId,
                    Document = info.pDocument == IntPtr.Zero ? string.Empty : Marshal.PtrToStringUni(info.pDocument) ?? string.Empty,
                    Status = info.Status
                });
            }
        }
        catch
        {
            // Diabaikan: caller menganggap spooler kosong / tidak terbaca.
        }
        finally
        {
            if (buffer != IntPtr.Zero) Marshal.FreeHGlobal(buffer);
            if (hPrinter != IntPtr.Zero) ClosePrinter(hPrinter);
        }

        return result;
    }

    /// <summary>Jumlah job aktif di spooler printer ini.</summary>
    public static int GetSpoolerJobCount(string printerName) => GetSpoolerJobs(printerName).Count;

    /// <summary>Batalkan satu job di spooler (JOB_CONTROL_DELETE). True kalau perintah diterima.</summary>
    public static bool CancelSpoolerJob(string printerName, int jobId)
    {
        IntPtr hPrinter = IntPtr.Zero;
        try
        {
            if (!OpenPrinter(printerName, out hPrinter, IntPtr.Zero)) return false;
            return SetJob(hPrinter, (uint)jobId, 0, IntPtr.Zero, JOB_CONTROL_DELETE);
        }
        catch
        {
            return false;
        }
        finally
        {
            if (hPrinter != IntPtr.Zero) ClosePrinter(hPrinter);
        }
    }

    /// <summary>
    /// Cek ringan apakah printer ada dan bisa menerima job (tidak offline / error / paused /
    /// tidak tersedia), lewat GetPrinter level 6 (status) dan level 5 (atribut Work Offline).
    /// Tidak memakai WMI.
    /// </summary>
    public static PrinterLightStatus GetPrinterLightStatus(string printerName)
    {
        if (string.IsNullOrWhiteSpace(printerName))
            return new PrinterLightStatus { Exists = false, IsAvailable = false, Text = "Tidak ada nama printer" };

        IntPtr hPrinter = IntPtr.Zero;
        try
        {
            if (!OpenPrinter(printerName, out hPrinter, IntPtr.Zero))
                return new PrinterLightStatus { Exists = false, IsAvailable = false, Text = "Printer tidak ditemukan" };

            uint status = ReadPrinterDword(hPrinter, 6, 0);
            uint attributes = ReadPrinterDword(hPrinter, 5, 2 * IntPtr.Size);

            string? problem = null;
            if ((attributes & PRINTER_ATTRIBUTE_WORK_OFFLINE) != 0) problem = "Offline (Work Offline)";
            else if ((status & PRINTER_STATUS_OFFLINE) != 0) problem = "Offline";
            else if ((status & PRINTER_STATUS_NOT_AVAILABLE) != 0) problem = "Tidak tersedia";
            else if ((status & PRINTER_STATUS_ERROR) != 0) problem = "Error";
            else if ((status & PRINTER_STATUS_PAUSED) != 0) problem = "Dijeda (Paused)";
            else if ((status & PRINTER_STATUS_PENDING_DELETION) != 0) problem = "Sedang dihapus";

            return new PrinterLightStatus
            {
                Exists = true,
                IsAvailable = problem == null,
                Text = problem ?? "Ready"
            };
        }
        catch
        {
            return new PrinterLightStatus { Exists = false, IsAvailable = false, Text = "Gagal membaca status" };
        }
        finally
        {
            if (hPrinter != IntPtr.Zero) ClosePrinter(hPrinter);
        }
    }

    private static uint ReadPrinterDword(IntPtr hPrinter, uint level, int offset)
    {
        GetPrinter(hPrinter, level, IntPtr.Zero, 0, out uint needed);
        if (needed == 0) return 0;

        IntPtr buffer = Marshal.AllocHGlobal((int)needed);
        try
        {
            if (!GetPrinter(hPrinter, level, buffer, needed, out _)) return 0;
            return (uint)Marshal.ReadInt32(buffer, offset);
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }
}
