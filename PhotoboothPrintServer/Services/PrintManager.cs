using System.Collections.Concurrent;
using System.Diagnostics;
using PhotoboothPrintServer.Configuration;
using PhotoboothPrintServer.Models;
using PhotoboothPrintServer.Utilities;

namespace PhotoboothPrintServer.Services;

/// <summary>Status runtime satu printer aktif (diisi worker-nya, dibaca UI / API).</summary>
public sealed record PrinterRuntimeState(bool Available, string StatusText, int SpoolerJobs);

/// <summary>
/// Pull-based multi-printer: satu antrean bersama di server, satu worker per printer aktif.
/// Worker hanya mengambil job berikutnya kalau printernya siap dan job di spooler printer itu
/// &lt; MaxSpoolerJobsPerPrinter (1 sedang dicetak + 1 menunggu). Job dianggap Completed setelah
/// benar-benar hilang dari spooler (bukan sekadar terkirim). Printer yang sudah punya job
/// mengalah ke printer lain yang sedang kosong, supaya job bersamaan tersebar ke printer berbeda.
/// Tidak ada polling berkala: status printer dicek ringan (winspool) hanya saat ada job.
/// </summary>
public class PrintManager
{
    public const int MaxSpoolerJobsPerPrinter = 2;
    private const int MaxRetryPerJob = 1;

    private static readonly TimeSpan IdleWait = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan PrinterRecheck = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan SlotRecheck = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan YieldDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan TrackInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan CompletionTimeout = TimeSpan.FromMinutes(15);

    private readonly PrintQueueService _queue;
    private readonly AppSettingsService _settingsService;
    private readonly PrinterProfileStore _profileStore;
    private readonly PrintHistoryStore _historyStore;
    private readonly PrinterService _printerService;
    private readonly ImagePrintService _imagePrintService = new();
    private readonly SemaphoreSlim _signal = new(0);

    private readonly object _workersLock = new();
    private readonly Dictionary<string, PrinterWorker> _workers = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, PrintJob> _activeJobs = new();
    private readonly ConcurrentDictionary<string, PrinterRuntimeState> _states = new(StringComparer.OrdinalIgnoreCase);

    private CancellationTokenSource? _cts;
    private int _totalPrinted;
    private int _totalFailed;

    private sealed class PrinterWorker
    {
        public required string Name { get; init; }
        public required CancellationTokenSource Cts { get; init; }
        public volatile bool Busy; // sedang mengirim job ke spooler
    }

    public int TotalPrinted => Volatile.Read(ref _totalPrinted);
    public int TotalFailed => Volatile.Read(ref _totalFailed);

    /// <summary>Job pertama yang sedang diproses (kompatibilitas). Untuk multi-printer pakai GetActiveJobs().</summary>
    public PrintJob? CurrentJob => GetActiveJobs().FirstOrDefault();

    /// <summary>Semua job yang sedang diproses (sudah diambil printer, belum selesai dicetak).</summary>
    public IReadOnlyList<PrintJob> GetActiveJobs() =>
        _activeJobs.Values.OrderBy(j => j.StartedAt ?? j.CreatedAt).ToList();

    /// <summary>Job yang sedang diproses untuk satu printer.</summary>
    public IReadOnlyList<PrintJob> GetActiveJobs(string printerName) =>
        GetActiveJobs().Where(j => string.Equals(j.AssignedPrinter, printerName, StringComparison.OrdinalIgnoreCase)).ToList();

    /// <summary>Status runtime terakhir yang diketahui untuk printer ini (null kalau belum pernah dicek).</summary>
    public PrinterRuntimeState? GetPrinterState(string printerName) =>
        _states.TryGetValue(printerName, out var st) ? st : null;

    /// <summary>Dipicu setiap ada perubahan status job / counter (untuk update UI).</summary>
    public event Action? StateChanged;

    /// <summary>Dipicu untuk pesan log.</summary>
    public event Action<string>? LogMessage;

    /// <summary>Dipicu saat sebuah printer terdeteksi berubah siap/tidak siap oleh cek sebelum job. (nama, siap, teks status)</summary>
    public event Action<string, bool, string>? PrinterAvailabilityChanged;

    public PrintManager(
        PrintQueueService queue,
        AppSettingsService settingsService,
        PrinterProfileStore profileStore,
        PrintHistoryStore historyStore,
        PrinterService printerService)
    {
        _queue = queue;
        _settingsService = settingsService;
        _profileStore = profileStore;
        _historyStore = historyStore;
        _printerService = printerService;

        // Banyak worker menunggu: bangunkan semuanya. Permit sisa tidak masalah, worker
        // yang tidak kebagian job cukup kembali menunggu.
        _queue.QueueChanged += () =>
        {
            int n;
            lock (_workersLock) n = Math.Max(1, _workers.Count);
            _signal.Release(n);
        };
    }

    public void Start()
    {
        if (_cts != null) return; // sudah berjalan

        _cts = new CancellationTokenSource();
        SyncWorkers();
    }

    public void Stop()
    {
        _cts?.Cancel();
        _cts = null;

        lock (_workersLock)
        {
            foreach (var w in _workers.Values) w.Cts.Cancel();
            _workers.Clear();
        }
    }

    /// <summary>
    /// Samakan worker dengan AppSettings.ActivePrinters: worker baru untuk printer yang baru
    /// dicentang, worker dihentikan untuk printer yang dilepas. Aman dipanggil kapan saja.
    /// Job yang sudah ada di spooler printer yang dilepas tetap dilacak sampai selesai.
    /// </summary>
    public void SyncWorkers()
    {
        var root = _cts;
        if (root == null) return;

        AppSettings settings = _settingsService.Load();
        var desired = new HashSet<string>(settings.ActivePrinters, StringComparer.OrdinalIgnoreCase);

        lock (_workersLock)
        {
            foreach (var name in _workers.Keys.ToList())
            {
                if (desired.Contains(name)) continue;
                _workers[name].Cts.Cancel();
                _workers.Remove(name);
                LogMessage?.Invoke($"Printer '{name}' dinonaktifkan.");
            }

            foreach (var name in desired)
            {
                if (_workers.ContainsKey(name)) continue;

                var worker = new PrinterWorker
                {
                    Name = name,
                    Cts = CancellationTokenSource.CreateLinkedTokenSource(root.Token)
                };
                _workers[name] = worker;
                var token = worker.Cts.Token;
                _ = Task.Run(() => RunWorkerAsync(worker, token));
                LogMessage?.Invoke($"Printer '{name}' diaktifkan.");
            }
        }

        // Kalau sudah ada job menunggu, bangunkan worker yang baru.
        _signal.Release(Math.Max(1, desired.Count));
        StateChanged?.Invoke();
    }

    // ===================== Worker per printer =====================

    private async Task RunWorkerAsync(PrinterWorker worker, CancellationToken token)
    {
        string printer = worker.Name;

        while (!token.IsCancellationRequested)
        {
            try
            {
                // Tidak ada job: tunggu sinyal. Timeout hanya cek counter di memori (bukan query printer).
                if (_queue.PendingCount == 0)
                {
                    await _signal.WaitAsync(IdleWait, token);
                    continue;
                }

                // Cek ringan sebelum dequeue: printer harus siap, kalau tidak job tetap di antrean.
                if (!await WaitForPrinterOnlineAsync(printer, token)) break;

                int spoolerCount = NativePrintingInterop.GetSpoolerJobCount(printer);
                UpdateState(printer, true, "Ready", spoolerCount);

                if (spoolerCount >= MaxSpoolerJobsPerPrinter)
                {
                    await Task.Delay(SlotRecheck, token);
                    continue;
                }

                // Sudah ada job di printer ini sementara printer lain kosong: biarkan yang kosong mengambil.
                if (spoolerCount > 0 && AnotherPrinterIsIdle(printer))
                {
                    await Task.Delay(YieldDelay, token);
                    continue;
                }

                if (!_queue.TryDequeue(out var job) || job == null) continue; // keduluan worker lain

                await SubmitJobAsync(worker, job, token);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception ex)
            {
                LogMessage?.Invoke($"[{printer}] Error worker: {ex.Message}");
                try { await Task.Delay(PrinterRecheck, token); } catch (OperationCanceledException) { break; }
            }
        }
    }

    private bool AnotherPrinterIsIdle(string me)
    {
        List<PrinterWorker> peers;
        lock (_workersLock)
            peers = _workers.Values.Where(w => !string.Equals(w.Name, me, StringComparison.OrdinalIgnoreCase)).ToList();

        foreach (var peer in peers)
        {
            if (peer.Busy) continue;
            if (!NativePrintingInterop.GetPrinterLightStatus(peer.Name).IsAvailable) continue;
            if (NativePrintingInterop.GetSpoolerJobCount(peer.Name) == 0) return true;
        }

        return false;
    }

    /// <summary>
    /// Menunggu sampai printer ini siap (ada, tidak offline/error/paused), cek ulang tiap ~3 detik.
    /// Hanya dipanggil saat ada job menunggu. False hanya kalau dibatalkan.
    /// </summary>
    private async Task<bool> WaitForPrinterOnlineAsync(string printerName, CancellationToken token)
    {
        bool waitingLogged = false;

        while (!token.IsCancellationRequested)
        {
            var status = NativePrintingInterop.GetPrinterLightStatus(printerName);

            if (status.IsAvailable)
            {
                if (waitingLogged)
                    LogMessage?.Invoke($"Printer '{printerName}' sudah siap kembali. Melanjutkan.");

                SetAvailability(printerName, true, status.Text);
                return true;
            }

            SetAvailability(printerName, false, status.Text);

            if (!waitingLogged)
            {
                LogMessage?.Invoke(
                    $"Printer '{printerName}' tidak siap ({status.Text}). " +
                    "Job tidak diambil printer ini; menunggu printer siap kembali...");
                waitingLogged = true;
            }

            try
            {
                await Task.Delay(PrinterRecheck, token);
            }
            catch (OperationCanceledException)
            {
                return false;
            }
        }

        return false;
    }

    // ===================== Kirim job ke spooler & lacak sampai selesai =====================

    private async Task SubmitJobAsync(PrinterWorker worker, PrintJob job, CancellationToken token)
    {
        string printer = worker.Name;
        worker.Busy = true;

        job.AssignedPrinter = printer;
        job.Status = PrintJobStatus.Printing;
        job.StartedAt = DateTime.Now;
        job.ErrorMessage = null;
        _activeJobs[job.JobId] = job;

        LogMessage?.Invoke($"[{printer}] Mencetak {job.JobId} ({job.FileName}) x{job.Copies}...");
        StateChanged?.Invoke();
        _queue.NotifyStatusChanged(job);

        PrinterProfile profile = _profileStore.GetOrCreate(printer);

        try
        {
            var before = new HashSet<int>(NativePrintingInterop.GetSpoolerJobs(printer).Select(j => j.JobId));

            await Task.Run(() =>
                _imagePrintService.PrintImage(
                    printer, job.FilePath, job.Copies, profile,
                    log: msg => LogMessage?.Invoke($"[{printer}] {msg}")));

            // Job milik kita = ID baru yang muncul di spooler printer ini selama pengiriman
            // (hanya worker ini yang mengirim ke printer ini).
            var mine = NativePrintingInterop.GetSpoolerJobs(printer)
                .Where(j => !before.Contains(j.JobId))
                .Select(j => j.JobId)
                .ToHashSet();

            // Dilacak di latar belakang supaya worker bisa langsung mengisi slot berikutnya.
            // Pakai token manager (bukan token worker): job yang sudah di spooler tetap dilacak
            // walau printernya dinonaktifkan.
            RefreshSpoolerCount(printer);
            var managerToken = _cts?.Token ?? token;
            _ = Task.Run(() => TrackCompletionAsync(job, printer, profile, mine, managerToken));
        }
        catch (Exception ex)
        {
            FinishJob(job, printer, profile, success: false, ex.Message);
        }
        finally
        {
            worker.Busy = false;
        }
    }

    private async Task TrackCompletionAsync(
        PrintJob job, string printer, PrinterProfile profile, HashSet<int> spoolerIds, CancellationToken token)
    {
        if (spoolerIds.Count == 0)
        {
            // Tidak ada job tertinggal di spooler (printer virtual / sudah selesai): anggap selesai.
            FinishJob(job, printer, profile, success: true, null);
            return;
        }

        var watch = Stopwatch.StartNew();
        DateTime lastHealthCheck = DateTime.MinValue;
        bool problemLogged = false;

        try
        {
            while (!token.IsCancellationRequested)
            {
                await Task.Delay(TrackInterval, token);

                var remaining = NativePrintingInterop.GetSpoolerJobs(printer)
                    .Where(j => spoolerIds.Contains(j.JobId))
                    .ToList();

                if (remaining.Count == 0)
                {
                    FinishJob(job, printer, profile, success: true, null);
                    return;
                }

                if (DateTime.UtcNow - lastHealthCheck >= PrinterRecheck)
                {
                    lastHealthCheck = DateTime.UtcNow;
                    var status = NativePrintingInterop.GetPrinterLightStatus(printer);
                    SetAvailability(printer, status.IsAvailable, status.Text);

                    if (!status.IsAvailable)
                    {
                        bool notStarted = remaining.All(r => !r.IsPrinting);

                        if (notStarted && job.RetryCount < MaxRetryPerJob)
                        {
                            foreach (var r in remaining)
                                NativePrintingInterop.CancelSpoolerJob(printer, r.JobId);

                            job.RetryCount++;
                            LogMessage?.Invoke(
                                $"[{printer}] Printer bermasalah ({status.Text}); {job.JobId} belum mulai dicetak, " +
                                "dibatalkan dari spooler dan dikembalikan ke antrean untuk printer lain.");

                            _activeJobs.TryRemove(job.JobId, out _);
                            _queue.Requeue(job);
                            RefreshSpoolerCount(printer);
                            StateChanged?.Invoke();
                            return;
                        }

                        if (!problemLogged)
                        {
                            LogMessage?.Invoke(
                                $"[{printer}] Printer bermasalah ({status.Text}) saat {job.JobId} sudah/ sedang dicetak; " +
                                "job dibiarkan di spooler.");
                            problemLogged = true;
                        }
                    }
                }

                if (watch.Elapsed > CompletionTimeout)
                {
                    FinishJob(job, printer, profile, success: false,
                        "Timeout menunggu job selesai dicetak di spooler printer.");
                    return;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Aplikasi sedang shutdown.
        }
        catch (Exception ex)
        {
            FinishJob(job, printer, profile, success: false, ex.Message);
        }
    }

    private void FinishJob(PrintJob job, string printer, PrinterProfile profile, bool success, string? error)
    {
        // Cegah selesai dua kali (mis. timeout bersamaan dengan completion).
        if (!_activeJobs.TryRemove(job.JobId, out _)) return;

        job.CompletedAt = DateTime.Now;

        if (success)
        {
            job.Status = PrintJobStatus.Completed;
            Interlocked.Increment(ref _totalPrinted);
            LogMessage?.Invoke($"[{printer}] {job.JobId} selesai dicetak.");
            TryDeleteTempFile(job.FilePath);
        }
        else
        {
            job.Status = PrintJobStatus.Failed;
            job.ErrorMessage = error;
            Interlocked.Increment(ref _totalFailed);
            LogMessage?.Invoke($"[{printer}] {job.JobId} gagal: {error}");
        }

        _queue.NotifyStatusChanged(job);
        SaveHistoryEntry(job, job.AssignedPrinter ?? printer, profile);
        RefreshSpoolerCount(printer);
        StateChanged?.Invoke();
    }

    // ===================== Status printer =====================

    private void UpdateState(string printer, bool available, string text, int spoolerJobs)
    {
        _states[printer] = new PrinterRuntimeState(available, text, spoolerJobs);
    }

    /// <summary>Perbarui jumlah job di spooler printer ini (dipanggil saat job dikirim/selesai) supaya UI tidak menampilkan angka basi.</summary>
    private void RefreshSpoolerCount(string printer)
    {
        int count = NativePrintingInterop.GetSpoolerJobCount(printer);
        _states.TryGetValue(printer, out var old);
        UpdateState(printer, old?.Available ?? true, old?.StatusText ?? "Ready", count);
    }

    private void SetAvailability(string printer, bool available, string text)
    {
        bool? previous = _states.TryGetValue(printer, out var old) ? old.Available : null;
        int spooler = old?.SpoolerJobs ?? 0;
        _states[printer] = new PrinterRuntimeState(available, text, spooler);

        if (previous != available)
        {
            PrinterAvailabilityChanged?.Invoke(printer, available, text);
            StateChanged?.Invoke();
        }
    }

    private void SaveHistoryEntry(PrintJob job, string printerName, PrinterProfile profile)
    {
        try
        {
            var entry = new PrintHistoryEntry
            {
                JobId = job.JobId,
                FileName = job.FileName,
                Copies = job.Copies,
                PrinterName = string.IsNullOrWhiteSpace(printerName) ? "(tidak ada)" : printerName,
                ProfileSummary = BuildProfileSummary(profile),
                Status = job.Status,
                CreatedAt = job.CreatedAt,
                StartedAt = job.StartedAt,
                CompletedAt = job.CompletedAt,
                ErrorMessage = job.ErrorMessage
            };

            _historyStore.Add(entry);
        }
        catch
        {
            // Kegagalan mencatat history tidak boleh mengganggu proses print yang sudah selesai.
        }
    }

    private static string BuildProfileSummary(PrinterProfile profile)
    {
        string paper = string.IsNullOrWhiteSpace(profile.PaperSizeName) ? "-" : profile.PaperSizeName;
        string color = profile.ColorMode ? "Color" : "Monochrome";
        string orientation = profile.OrientationAuto ? "Auto" : (profile.Landscape ? "Landscape" : "Portrait");
        string borderless = profile.Borderless ? ", Borderless" : "";
        string printSize = string.IsNullOrWhiteSpace(profile.PrintSizeName)
            ? ""
            : $", Print Size: {profile.PrintSizeName} ({profile.PrintWidthMm:0.#}x{profile.PrintHeightMm:0.#}mm, {profile.Scaling})";

        return $"{paper} | {profile.PrintQuality} | {color} | {orientation}{borderless}{printSize}";
    }

    private static void TryDeleteTempFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // Kegagalan hapus file temporary tidak boleh membuat proses crash.
        }
    }
}