using System.Collections.ObjectModel;
using System.Windows;
using System.Windows.Media;
using System.Windows.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using PhotoboothPrintServer.Configuration;
using PhotoboothPrintServer.Models;
using PhotoboothPrintServer.Services;
using PhotoboothPrintServer.Utilities;

namespace PhotoboothPrintServer.UI.ViewModels;

/// <summary>
/// Pengganti logika MainForm: memegang semua service backend (tidak diubah) dan mengubah event
/// backend menjadi state yang di-binding View. Semua update dari thread non-UI lewat Dispatcher.
/// </summary>
public partial class MainViewModel : ObservableObject
{
    private const int MaxLogLines = 500;
    private const int MaxHistoryRows = 200;
    private const int MaxQueueRows = 200;

    private readonly PrinterService _printerService = new();
    private readonly TestPrintService _testPrintService = new();
    private readonly AppSettingsService _settingsService = new();
    private readonly PrinterProfileStore _profileStore = new();
    private readonly PrintHistoryStore _historyStore = new();
    private readonly PrintQueueService _printQueue = new();
    private readonly PrintManager _printManager;
    private readonly WebServerService _webServer;
    private readonly MdnsService _mdnsService = new();
    private readonly WebSocketBroadcastService _wsBroadcast = new();
    private readonly PrinterWatcherService _printerWatcher;
    private readonly NetworkWatcherService _networkWatcher = new();
    private readonly Dispatcher _ui = Application.Current.Dispatcher;

    private AppSettings _settings = new();
    private bool _initialized;

    public ObservableCollection<PrinterItemViewModel> Printers { get; } = new();
    public ObservableCollection<QueueItemViewModel> Queue { get; } = new();
    public ObservableCollection<HistoryItemViewModel> History { get; } = new();
    public ObservableCollection<LogLine> Log { get; } = new();

    public ProfileViewModel Profile { get; }

    /// <summary>True kalau user memilih Exit dari tray (tombol X hanya menyembunyikan ke tray).</summary>
    public bool IsExiting { get; set; }

    /// <summary>Dipicu saat status server / printer / antrean berubah (untuk ikon tray). Selalu di UI thread.</summary>
    public event Action? StatusChanged;

    // ---- Server ----
    [ObservableProperty] private bool _serverRunning;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanToggleServer))] private bool _serverBusy;
    [ObservableProperty] private string _serverStatusText = "Memulai...";
    [ObservableProperty] private Brush _serverStatusFg = UiRes.Get("QueuedFg");
    [ObservableProperty] private Brush _serverStatusBg = UiRes.Get("QueuedBg");
    [ObservableProperty] private string _ipAddress = "-";
    [ObservableProperty] private string _port = "-";
    [ObservableProperty] private string _apiUrl = "-";
    [ObservableProperty] private string _mdnsText = "-";
    [ObservableProperty] private Brush _mdnsBrush = UiRes.Get("Muted");
    [ObservableProperty] private bool _serverFailed;

    // ---- Statistik ----
    [ObservableProperty] private int _queueLength;
    [ObservableProperty] private int _totalPrinted;
    [ObservableProperty] private int _totalFailed;
    [ObservableProperty] private bool _hasHeldJobs;
    [ObservableProperty] private string _heldBanner = "";

    // ---- Navigasi ----
    [ObservableProperty, NotifyPropertyChangedFor(nameof(IsDashboardPage)), NotifyPropertyChangedFor(nameof(IsProfilePage)), NotifyPropertyChangedFor(nameof(IsHistoryPage))] private int _currentPage;
    [ObservableProperty] private PrinterItemViewModel? _selectedPrinter;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanRefreshPrinters))] private bool _isRefreshingPrinters;

    // Halaman: 0 = Dasbor, 1 = Printer (profil), 2 = Riwayat & Log
    public bool IsDashboardPage => CurrentPage == 0;
    public bool IsProfilePage => CurrentPage == 1;
    public bool IsHistoryPage => CurrentPage == 2;
    public bool CanToggleServer => !ServerBusy;
    public bool CanRefreshPrinters => !IsRefreshingPrinters;
    public bool HasNoPrinters => Printers.Count == 0;
    public int ActivePrinterCount => Printers.Count(p => p.IsActive);

    public MainViewModel()
    {
        _printManager = new PrintManager(_printQueue, _settingsService, _profileStore, _historyStore, _printerService);
        _webServer = new WebServerService(_printQueue, _settingsService, _wsBroadcast, _printManager);
        // Tanpa polling berkala: status diperbarui saat ada job, startup, atau tombol Refresh.
        _printerWatcher = new PrinterWatcherService(_printerService, _settingsService);

        Profile = new ProfileViewModel(_printerService, _profileStore, AppendLog, () => Printers);

        Printers.CollectionChanged += (_, _) =>
        {
            OnPropertyChanged(nameof(HasNoPrinters));
            OnPropertyChanged(nameof(ActivePrinterCount));
        };
    }

    // ===================== Startup / shutdown =====================

    public async Task InitializeAsync()
    {
        if (_initialized) return;
        _initialized = true;

        _settings = _settingsService.Load();

        IpAddress = NetworkUtils.GetLocalIPv4Address();
        Port = _settings.ApiPort.ToString();
        ApiUrl = $"http://{IpAddress}:{_settings.ApiPort}";
        SetServerStatus("Memulai...", "QueuedFg", "QueuedBg");

        _printQueue.LogMessage += AppendLog;
        _printManager.LogMessage += AppendLog;
        _printManager.StateChanged += () => OnUi(RefreshStats);
        _printManager.PrinterAvailabilityChanged += (name, available, text) =>
            _printerWatcher.ReportAvailability(name, available, text);
        _mdnsService.LogMessage += AppendLog;
        _wsBroadcast.LogMessage += AppendLog;
        _printQueue.JobStatusChanged += job =>
        {
            _ = _wsBroadcast.BroadcastJobStatusAsync(job);
            OnUi(() => UpsertJob(job));
        };
        _historyStore.EntryAdded += e => OnUi(() => AddHistory(e));
        _historyStore.HistoryCleared += () => OnUi(History.Clear);
        _printerWatcher.StatusPolled += info => OnUi(() => ApplyPolledStatus(info));
        _printerWatcher.StatusChanged += info => AppendLog(info.IsOnline
            ? $"Printer '{info.Name}' siap kembali."
            : $"Printer '{info.Name}' tidak siap ({info.StatusText}). Job menunggu printer lain / antrean.");
        _networkWatcher.NetworkChanged += ip => OnUi(() => OnNetworkChanged(ip));

        _printManager.Start();
        _networkWatcher.Start();

        LoadHistory();
        await RefreshPrintersAsync();
        await StartServerAsync();
    }

    /// <summary>Hentikan semua service. Dipanggil dari menu Exit tray.</summary>
    public void Shutdown()
    {
        try
        {
            _printManager.Stop();
            _printerWatcher.Stop();
            _networkWatcher.Stop();
            _mdnsService.Stop();
            _webServer.StopAsync().GetAwaiter().GetResult();
        }
        catch
        {
            // Diabaikan saat aplikasi ditutup.
        }
    }

    private void OnUi(Action action)
    {
        if (_ui.CheckAccess()) action();
        else _ui.BeginInvoke(action);
    }

    // ===================== Server (HTTP API) =====================

    private void SetServerStatus(string text, string fgKey, string bgKey)
    {
        ServerStatusText = text;
        ServerStatusFg = UiRes.Get(fgKey);
        ServerStatusBg = UiRes.Get(bgKey);
    }

    public async Task StartServerAsync()
    {
        ServerBusy = true;
        AppendLog($"Menjalankan HTTP API di port {_settings.ApiPort}...");

        bool ok = await _webServer.StartAsync(_settings.ApiPort);

        if (ok)
        {
            ServerRunning = true;
            ServerFailed = false;
            SetServerStatus("Berjalan", "OkText", "OkBg");
            AppendLog($"HTTP API berjalan di {ApiUrl}");

            _mdnsService.Start(_settings.ApiPort, $"PhotoboothPrintServer-{Environment.MachineName}");
            UpdateMdnsText();
        }
        else
        {
            ServerRunning = false;
            ServerFailed = true;
            SetServerStatus("Gagal dijalankan", "ErrText", "ErrBg");
            AppendLog($"Gagal menjalankan HTTP API: {_webServer.LastError}");
        }

        ServerBusy = false;
        RaiseStatusChanged();
    }

    public async Task StopServerAsync()
    {
        ServerBusy = true;
        AppendLog("Menghentikan HTTP API...");

        _mdnsService.Stop();
        MdnsText = "Stopped";
        MdnsBrush = UiRes.Get("Muted");

        await _webServer.StopAsync();

        ServerRunning = false;
        ServerFailed = false;
        SetServerStatus("Berhenti", "QueuedFg", "QueuedBg");
        AppendLog("HTTP API dihentikan.");

        ServerBusy = false;
        RaiseStatusChanged();
    }

    private void UpdateMdnsText()
    {
        if (_mdnsService.IsRunning)
        {
            MdnsText = $"Advertising ({_mdnsService.InstanceName})";
            MdnsBrush = UiRes.Get("OkText");
        }
        else
        {
            MdnsText = "Gagal - gunakan input IP manual";
            MdnsBrush = UiRes.Get("WarnText");
        }
    }

    private void OnNetworkChanged(string newIp)
    {
        AppendLog($"Alamat IP jaringan berubah menjadi {newIp}. Memperbarui mDNS...");

        IpAddress = newIp;
        ApiUrl = $"http://{newIp}:{_settings.ApiPort}";

        if (_webServer.IsRunning)
        {
            _mdnsService.Stop();
            _mdnsService.Start(_settings.ApiPort, $"PhotoboothPrintServer-{Environment.MachineName}");
            UpdateMdnsText();
        }

        RaiseStatusChanged();
    }

    [RelayCommand]
    private async Task ToggleServerAsync()
    {
        if (ServerBusy) return;
        if (_webServer.IsRunning) await StopServerAsync();
        else await StartServerAsync();
    }

    // ===================== Printer =====================

    [RelayCommand]
    public async Task RefreshPrintersAsync()
    {
        if (IsRefreshingPrinters) return;
        IsRefreshingPrinters = true;
        AppendLog("Scanning for installed printers...");

        try
        {
            // Query WMI di thread lain supaya UI tidak membeku; hanya saat startup / tombol Refresh.
            var list = await Task.Run(() => _printerService.GetInstalledPrinters());
            ApplyPrinterList(list);
            AppendLog($"Ditemukan {list.Count} printer.");
        }
        catch (Exception ex)
        {
            AppendLog($"Gagal mendeteksi printer: {ex.Message}");
        }
        finally
        {
            IsRefreshingPrinters = false;
        }
    }

    private void ApplyPrinterList(List<PrinterInfo> list)
    {
        _settings = _settingsService.Load();
        var active = new HashSet<string>(_settings.ActivePrinters, StringComparer.OrdinalIgnoreCase);

        // Belum ada printer aktif sama sekali: pilih default (bukan virtual) seperti perilaku lama.
        bool autoSelected = false;
        if (active.Count == 0)
        {
            var def = list.FirstOrDefault(p => p.IsDefault && !p.IsVirtual) ?? list.FirstOrDefault(p => !p.IsVirtual);
            if (def != null)
            {
                active.Add(def.Name);
                autoSelected = true;
            }
        }

        var existing = Printers.ToDictionary(p => p.Name, StringComparer.OrdinalIgnoreCase);
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var info in list)
        {
            seen.Add(info.Name);
            if (!existing.TryGetValue(info.Name, out var item))
            {
                item = new PrinterItemViewModel(info) { ActiveChanged = OnPrinterActiveChanged };
                Printers.Add(item);
            }
            else
            {
                item.SetStatus(info.IsOnline, info.StatusText);
            }

            item.SetActive(active.Contains(info.Name));
        }

        // Printer aktif yang tidak terdeteksi (dicabut / dihapus): tetap tampil supaya terlihat.
        foreach (string name in active.Where(n => !seen.Contains(n)))
        {
            if (!existing.TryGetValue(name, out var item))
            {
                item = new PrinterItemViewModel(name, false, false) { ActiveChanged = OnPrinterActiveChanged };
                Printers.Add(item);
            }

            item.SetStatus(false, "Tidak terdeteksi");
            item.SetActive(true);
        }

        // Buang printer yang sudah tidak ada dan tidak aktif.
        foreach (var gone in Printers.Where(p => !seen.Contains(p.Name) && !active.Contains(p.Name)).ToList())
            Printers.Remove(gone);

        OnPropertyChanged(nameof(ActivePrinterCount));

        if (autoSelected) PersistActivePrinters();

        if (SelectedPrinter == null || !Printers.Contains(SelectedPrinter))
            SelectedPrinter = Printers.FirstOrDefault(p => p.IsActive) ?? Printers.FirstOrDefault();

        RefreshStats();
    }

    private void OnPrinterActiveChanged(PrinterItemViewModel item)
    {
        PersistActivePrinters();
        AppendLog(item.IsActive
            ? $"Printer '{item.Name}' dipakai untuk mencetak."
            : $"Printer '{item.Name}' tidak dipakai lagi.");
        OnPropertyChanged(nameof(ActivePrinterCount));
        RefreshStats();
    }

    /// <summary>Simpan daftar printer aktif lalu mulai/hentikan worker sesuai centang.</summary>
    private void PersistActivePrinters()
    {
        _settings = _settingsService.Load();
        _settings.ActivePrinters = Printers.Where(p => p.IsActive).Select(p => p.Name).ToList();
        _settings.SelectedPrinter = _settings.ActivePrinters.FirstOrDefault() ?? string.Empty;
        _settingsService.Save(_settings);
        _printManager.SyncWorkers();
    }

    private void ApplyPolledStatus(PrinterInfo? info)
    {
        if (info != null)
        {
            var item = Printers.FirstOrDefault(p => string.Equals(p.Name, info.Name, StringComparison.OrdinalIgnoreCase));
            item?.SetStatus(info.IsOnline, info.StatusText);
        }

        RaiseStatusChanged();
    }

    [RelayCommand]
    private async Task TestPrintAsync()
    {
        var printer = SelectedPrinter;
        if (printer == null)
        {
            AppendLog("Pilih printer terlebih dahulu.");
            return;
        }

        AppendLog($"Mengirim test print ke '{printer.Name}'...");
        var result = await Task.Run(() => _testPrintService.PrintTestPage(printer.Name));
        AppendLog(result.Message);
    }

    // ===================== Navigasi =====================

    [RelayCommand]
    private void ShowDashboard() => CurrentPage = 0;

    [RelayCommand]
    private void ShowHistory() => CurrentPage = 2;

    [RelayCommand]
    private void ShowProfile(PrinterItemViewModel? printer)
    {
        if (printer != null) SelectedPrinter = printer;
        SelectedPrinter ??= Printers.FirstOrDefault();

        CurrentPage = 1;
        LoadSelectedProfile();
    }

    partial void OnSelectedPrinterChanged(PrinterItemViewModel? value)
    {
        if (IsProfilePage) LoadSelectedProfile();
    }

    private void LoadSelectedProfile()
    {
        if (SelectedPrinter == null) Profile.Clear();
        else Profile.Load(SelectedPrinter.Name);
    }

    // ===================== Queue & statistik =====================

    private void UpsertJob(PrintJob job)
    {
        var vm = Queue.FirstOrDefault(q => q.JobId == job.JobId);
        if (vm == null)
        {
            Queue.Insert(0, new QueueItemViewModel(job));
            while (Queue.Count > MaxQueueRows) Queue.RemoveAt(Queue.Count - 1);
        }
        else
        {
            vm.Update(job); // per item, jangan Clear() seluruh daftar
        }

        RefreshStats();
    }

    private void RefreshStats()
    {
        QueueLength = _printQueue.PendingCount;
        TotalPrinted = _printManager.TotalPrinted;
        TotalFailed = _printManager.TotalFailed;

        foreach (var printer in Printers)
        {
            var state = _printManager.GetPrinterState(printer.Name);
            if (state != null)
            {
                printer.SpoolerJobs = state.SpoolerJobs;
                printer.SetStatus(state.Available, state.StatusText);
            }

            var jobs = _printManager.GetActiveJobs(printer.Name);
            printer.CurrentJobText = jobs.Count == 0
                ? "-"
                : string.Join(", ", jobs.Select(j => $"{j.JobId} ({j.FileName})"));
        }

        int held = _printQueue.PendingCount;
        HasHeldJobs = held > 0;
        HeldBanner = held > 0
            ? $"{held} job ditahan di server. Diambil printer yang slot spooler-nya kosong (maks {PrintManager.MaxSpoolerJobsPerPrinter} job per printer)."
            : "";

        RaiseStatusChanged();
    }

    private void RaiseStatusChanged() => StatusChanged?.Invoke();

    // ===================== Riwayat =====================

    private void LoadHistory()
    {
        History.Clear();
        foreach (var entry in _historyStore.LoadAll().OrderByDescending(e => e.CreatedAt).Take(MaxHistoryRows))
            History.Add(new HistoryItemViewModel(entry));
    }

    private void AddHistory(PrintHistoryEntry entry)
    {
        History.Insert(0, new HistoryItemViewModel(entry));
        while (History.Count > MaxHistoryRows) History.RemoveAt(History.Count - 1);
    }

    [RelayCommand]
    private void ClearHistory()
    {
        var confirm = MessageBox.Show(
            "Hapus semua riwayat print? Tindakan ini tidak bisa dibatalkan.",
            "Konfirmasi Clear History", MessageBoxButton.YesNo, MessageBoxImage.Warning);

        if (confirm != MessageBoxResult.Yes) return;

        _historyStore.Clear();
        AppendLog("Print History dibersihkan oleh operator.");
    }

    // ===================== Log =====================

    public void AppendLog(string message)
    {
        var line = new LogLine(DateTime.Now, message);
        OnUi(() =>
        {
            Log.Insert(0, line); // terbaru di atas
            while (Log.Count > MaxLogLines) Log.RemoveAt(Log.Count - 1);
        });
    }
}
