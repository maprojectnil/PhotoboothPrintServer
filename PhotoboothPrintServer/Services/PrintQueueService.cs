using System.Collections.Concurrent;
using PhotoboothPrintServer.Models;

namespace PhotoboothPrintServer.Services;

/// <summary>
/// Menyimpan antrean print job secara thread-safe.
/// Dipanggil dari thread HTTP (Kestrel) saat menerima job baru,
/// dan dari PrintManager saat memproses job.
/// </summary>
public class PrintQueueService
{
    private readonly ConcurrentQueue<PrintJob> _pending = new();
    // Job yang dikembalikan karena printer error/offline: diambil lebih dulu dari antrean biasa.
    private readonly ConcurrentQueue<PrintJob> _retry = new();
    private readonly ConcurrentDictionary<string, PrintJob> _allJobs = new();
    private int _counter = 0;

    /// <summary>Dipicu setiap ada job baru masuk antrean.</summary>
    public event Action? QueueChanged;

    /// <summary>Dipicu setiap status sebuah job berubah (Queued/Printing/Completed/Failed) - untuk WebSocket real-time.</summary>
    public event Action<PrintJob>? JobStatusChanged;

    /// <summary>Dipicu untuk pesan log (mis. "Job JOB-001 diterima").</summary>
    public event Action<string>? LogMessage;

    public PrintJob Enqueue(string fileName, string filePath, int copies)
    {
        int number = Interlocked.Increment(ref _counter);
        string jobId = $"JOB-{number:D3}";

        var job = new PrintJob
        {
            JobId = jobId,
            FileName = fileName,
            FilePath = filePath,
            Copies = copies,
            Status = PrintJobStatus.Queued,
            CreatedAt = DateTime.Now
        };

        _allJobs[jobId] = job;
        _pending.Enqueue(job);

        LogMessage?.Invoke($"Job {jobId} diterima: {fileName} ({copies}x copy).");
        QueueChanged?.Invoke();
        JobStatusChanged?.Invoke(job);

        return job;
    }

    /// <summary>
    /// Dipanggil (mis. oleh PrintManager) setiap kali status sebuah job berubah,
    /// agar client WebSocket yang terhubung menerima update real-time.
    /// </summary>
    public void NotifyStatusChanged(PrintJob job) => JobStatusChanged?.Invoke(job);

    public bool TryDequeue(out PrintJob? job)
    {
        if (_retry.TryDequeue(out job)) return true;
        return _pending.TryDequeue(out job);
    }

    /// <summary>
    /// Mengembalikan job ke antrean server (mis. printer-nya error sebelum job mulai dicetak)
    /// supaya diambil printer lain. Diprioritaskan di depan job baru.
    /// </summary>
    public void Requeue(PrintJob job)
    {
        job.Status = PrintJobStatus.Queued;
        job.AssignedPrinter = null;
        job.StartedAt = null;
        _retry.Enqueue(job);

        LogMessage?.Invoke($"Job {job.JobId} dikembalikan ke antrean server.");
        QueueChanged?.Invoke();
        JobStatusChanged?.Invoke(job);
    }

    public PrintJob? GetJob(string jobId) =>
        _allJobs.TryGetValue(jobId, out var job) ? job : null;

    public int PendingCount => _pending.Count + _retry.Count;

    public List<PrintJob> GetAllJobs() =>
        _allJobs.Values.OrderBy(j => j.CreatedAt).ToList();
}