using PhotoboothPrintServer.Configuration;
using PhotoboothPrintServer.Models;
using PhotoboothPrintServer.Services;
using PhotoboothPrintServer.Utilities;

namespace PhotoboothPrintServer;

public partial class MainForm : Form
{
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

    private AppSettings _settings = new();
    private List<PrinterInfo> _printers = new();
    private PrinterCapabilities _currentCapabilities = new();
    private bool _suppressProfileEvents;
    private bool _isExiting;
    private Color? _lastTrayColor;

    // Undock/float panel (setiap GroupBox utama bisa dilepas ke jendela terpisah lewat
    // tombol "☰" - lihat UndockButton_Click). _dockedLayout menyimpan posisi/ukuran asli
    // panel di MainForm supaya bisa dikembalikan persis saat di-redock.
    private readonly Dictionary<GroupBox, (Point Location, Size Size)> _dockedLayout = new();
    private readonly Dictionary<GroupBox, Form> _floatingPanels = new();

    public MainForm()
    {
        InitializeComponent();

        _printManager = new PrintManager(_printQueue, _settingsService, _profileStore, _historyStore, _printerService);
        _webServer = new WebServerService(_printQueue, _settingsService, _wsBroadcast, _printManager);
        // Tanpa polling berkala: status diperbarui saat ada job, saat startup, atau tombol Refresh.
        _printerWatcher = new PrinterWatcherService(_printerService, _settingsService);

        Load += MainForm_Load;
        Resize += MainForm_Resize;
    }

    private async void MainForm_Load(object? sender, EventArgs e)
    {
        _settings = _settingsService.Load();

        lblIpValue.Text = NetworkUtils.GetLocalIPv4Address();
        lblPortValue.Text = _settings.ApiPort.ToString();
        lblApiUrlValue.Text = $"http://{lblIpValue.Text}:{_settings.ApiPort}";
        lblServerStatusValue.Text = "Starting...";
        lblServerStatusValue.ForeColor = Color.Gray;
        lblMdnsValue.Text = "-";
        lblMdnsValue.ForeColor = Color.Gray;

        _printQueue.LogMessage += AppendLog;
        _printManager.LogMessage += AppendLog;
        _printManager.StateChanged += PrintManager_StateChanged;
        _printManager.PrinterAvailabilityChanged += (name, available, text) =>
            _printerWatcher.ReportAvailability(name, available, text);
        _mdnsService.LogMessage += AppendLog;
        _wsBroadcast.LogMessage += AppendLog;
        _printQueue.JobStatusChanged += job => _ = _wsBroadcast.BroadcastJobStatusAsync(job);
        _historyStore.EntryAdded += HistoryStore_EntryAdded;
        _historyStore.HistoryCleared += HistoryStore_HistoryCleared;
        _printerWatcher.StatusPolled += PrinterWatcher_StatusPolled;
        _printerWatcher.StatusChanged += PrinterWatcher_StatusChanged;
        _networkWatcher.NetworkChanged += NetworkWatcher_NetworkChanged;

        _printManager.Start();
        _printerWatcher.Start();
        _networkWatcher.Start();

        RefreshPrinterList();
        RefreshQueueUi();
        LoadHistoryUi();
        UpdateTrayStatus();

        await StartServerAsync();
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        // Klik tombol X (atau Alt+F4) hanya menyembunyikan ke System Tray - Print Server,
        // HTTP API, dan Print Queue tetap berjalan di background. Shutdown sungguhan hanya
        // terjadi lewat menu "Exit" di tray (yang set _isExiting = true sebelum Close()),
        // atau alasan lain di luar kendali user (Windows shutdown/log off, Task Manager, dst).
        if (!_isExiting && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            Hide();
            trayIcon.ShowBalloonTip(
                1500,
                "Photobooth Print Server",
                "Aplikasi tetap berjalan di background. Klik kanan ikon tray untuk Exit.",
                ToolTipIcon.Info);
            return;
        }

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

        trayIcon.Visible = false;
        trayIcon.Dispose();

        base.OnFormClosing(e);
    }

    private void MainForm_Resize(object? sender, EventArgs e)
    {
        // Minimize juga disembunyikan ke tray (bukan cuma di-minimize di taskbar),
        // supaya konsisten dengan perilaku "tetap berjalan di background" saat X ditekan.
        if (WindowState == FormWindowState.Minimized)
        {
            Hide();
            trayIcon.ShowBalloonTip(
                1500,
                "Photobooth Print Server",
                "Aplikasi tetap berjalan di background.",
                ToolTipIcon.Info);
        }
    }

    // ===================== System Tray (Fase 3 - STEP 5) =====================

    private void ShowMainWindow()
    {
        Show();
        WindowState = FormWindowState.Normal;
        Activate();
    }

    private void trayIcon_DoubleClick(object? sender, EventArgs e) => ShowMainWindow();

    private void trayMenuOpen_Click(object? sender, EventArgs e) => ShowMainWindow();

    private async void trayMenuStartServer_Click(object? sender, EventArgs e)
    {
        if (!_webServer.IsRunning) await StartServerAsync();
    }

    private async void trayMenuStopServer_Click(object? sender, EventArgs e)
    {
        if (_webServer.IsRunning) await StopServerAsync();
    }

    private void trayMenuRefreshPrinter_Click(object? sender, EventArgs e) => RefreshPrinterList();

    private void trayMenuExit_Click(object? sender, EventArgs e)
    {
        var confirm = MessageBox.Show(
            "Keluar dari Photobooth Print Server? HTTP API dan Print Queue akan berhenti.",
            "Konfirmasi Exit",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning);

        if (confirm != DialogResult.Yes) return;

        _isExiting = true;
        Close();
    }

    /// <summary>
    /// Update tooltip dan warna ikon tray sesuai status server & printer saat ini.
    /// Dipanggil setiap ada perubahan status server, printer, atau antrean.
    /// </summary>
    private void UpdateTrayStatus()
    {
        bool serverRunning = _webServer.IsRunning;

        PrinterInfo? selectedPrinter =
            cmbPrinters.SelectedIndex >= 0 && cmbPrinters.SelectedIndex < _printers.Count
                ? _printers[cmbPrinters.SelectedIndex]
                : null;

        Color statusColor;
        string statusText;

        if (!serverRunning)
        {
            statusColor = Color.Gray;
            statusText = "Server: Stopped";
        }
        else if (selectedPrinter == null)
        {
            statusColor = Color.Orange;
            statusText = "Server: Running | Printer: (belum dipilih)";
        }
        else if (!selectedPrinter.IsReady)
        {
            statusColor = Color.Orange;
            statusText = "Server: Running | Printer: Offline";
        }
        else
        {
            statusColor = Color.Green;
            statusText = "Server: Running | Printer: Ready";
        }

        string tooltip = $"{statusText} | Queue: {_printQueue.PendingCount}";
        if (tooltip.Length > 63) tooltip = tooltip[..60] + "..."; // batas Windows untuk NotifyIcon.Text

        trayIcon.Text = tooltip;

        if (_lastTrayColor != statusColor)
        {
            trayIcon.Icon = TrayIconFactory.CreateStatusIcon(statusColor);
            _lastTrayColor = statusColor;
        }

        trayMenuStartServer.Enabled = !serverRunning;
        trayMenuStopServer.Enabled = serverRunning;
    }

    // ===================== Auto Reconnect & Auto Recovery (Fase 3 - STEP 6) =====================

    /// <summary>
    /// Dipanggil setiap siklus poll PrinterWatcherService (~5 detik sekali). Update label status
    /// printer + tray HANYA untuk printer yang sedang aktif dipilih, tanpa mengubah pilihan combo
    /// user maupun me-reset daftar printer (supaya tidak mengganggu interaksi user).
    /// </summary>
    private void PrinterWatcher_StatusPolled(PrinterInfo? info)
    {
        if (InvokeRequired)
        {
            Invoke(new Action(() => PrinterWatcher_StatusPolled(info)));
            return;
        }

        if (info == null)
        {
            UpdateTrayStatus();
            return;
        }

        // Update entri di _printers secara in-place supaya index/selection combo tidak berubah.
        var existing = _printers.FirstOrDefault(p => p.Name == info.Name);
        if (existing != null)
        {
            existing.IsOnline = info.IsOnline;
            existing.IsReady = info.IsReady;
            existing.StatusText = info.StatusText;

            bool isCurrentlySelected =
                cmbPrinters.SelectedIndex >= 0 &&
                cmbPrinters.SelectedIndex < _printers.Count &&
                _printers[cmbPrinters.SelectedIndex].Name == info.Name;

            if (isCurrentlySelected)
            {
                string kind = existing.IsVirtual ? "Virtual" : "Physical";
                lblPrinterStatusValue.Text =
                    $"{existing.StatusText}  |  {kind}  |  {(existing.IsOnline ? "Online" : "Offline")}";
                lblPrinterStatusValue.ForeColor = existing.IsReady ? Color.DarkGreen : Color.DarkOrange;
            }
        }

        UpdateTrayStatus();
    }

    /// <summary>Dipicu hanya saat status online/offline printer benar-benar berubah - dicatat ke log.</summary>
    private void PrinterWatcher_StatusChanged(PrinterInfo info)
    {
        string message = info.IsOnline
            ? $"Printer '{info.Name}' tersambung kembali (online)."
            : $"Printer '{info.Name}' terputus / offline. Print Job baru akan menunggu di antrean.";

        AppendLog(message);
    }

    /// <summary>
    /// Dipicu saat IP lokal berubah (mis. Wi-Fi sempat putus lalu reconnect dengan IP baru dari DHCP).
    /// mDNS di-restart dengan info terbaru supaya Android tetap bisa auto-discover, dan label IP
    /// di UI diperbarui - semua tanpa perlu restart aplikasi maupun HTTP API.
    /// </summary>
    private void NetworkWatcher_NetworkChanged(string newIp)
    {
        if (InvokeRequired)
        {
            Invoke(new Action(() => NetworkWatcher_NetworkChanged(newIp)));
            return;
        }

        AppendLog($"Alamat IP jaringan berubah menjadi {newIp}. Memperbarui mDNS...");

        lblIpValue.Text = newIp;
        lblApiUrlValue.Text = $"http://{newIp}:{_settings.ApiPort}";

        if (_webServer.IsRunning)
        {
            _mdnsService.Stop();
            _mdnsService.Start(_settings.ApiPort, $"PhotoboothPrintServer-{Environment.MachineName}");

            if (_mdnsService.IsRunning)
            {
                lblMdnsValue.Text = $"Advertising ({_mdnsService.InstanceName})";
                lblMdnsValue.ForeColor = Color.DarkGreen;
            }
            else
            {
                lblMdnsValue.Text = "Gagal - gunakan input IP manual";
                lblMdnsValue.ForeColor = Color.DarkOrange;
            }
        }

        UpdateTrayStatus();
    }

    // ===================== Server (HTTP API) =====================

    private async Task StartServerAsync()
    {
        btnToggleServer.Enabled = false;
        AppendLog($"Menjalankan HTTP API di port {_settings.ApiPort}...");

        bool ok = await _webServer.StartAsync(_settings.ApiPort);

        if (ok)
        {
            lblServerStatusValue.Text = "Running";
            lblServerStatusValue.ForeColor = Color.DarkGreen;
            btnToggleServer.Text = "Stop Server";
            AppendLog($"HTTP API berjalan di {lblApiUrlValue.Text}");

            string instanceName = $"PhotoboothPrintServer-{Environment.MachineName}";
            _mdnsService.Start(_settings.ApiPort, instanceName);

            if (_mdnsService.IsRunning)
            {
                lblMdnsValue.Text = $"Advertising ({_mdnsService.InstanceName})";
                lblMdnsValue.ForeColor = Color.DarkGreen;
            }
            else
            {
                lblMdnsValue.Text = "Gagal - gunakan input IP manual";
                lblMdnsValue.ForeColor = Color.DarkOrange;
            }
        }
        else
        {
            lblServerStatusValue.Text = "Failed to start";
            lblServerStatusValue.ForeColor = Color.Red;
            btnToggleServer.Text = "Start Server";
            AppendLog($"Gagal menjalankan HTTP API: {_webServer.LastError}");
        }

        btnToggleServer.Enabled = true;
        UpdateTrayStatus();
    }

    private async Task StopServerAsync()
    {
        btnToggleServer.Enabled = false;
        AppendLog("Menghentikan HTTP API...");

        _mdnsService.Stop();
        lblMdnsValue.Text = "Stopped";
        lblMdnsValue.ForeColor = Color.Gray;

        await _webServer.StopAsync();

        lblServerStatusValue.Text = "Stopped";
        lblServerStatusValue.ForeColor = Color.Gray;
        btnToggleServer.Text = "Start Server";
        AppendLog("HTTP API dihentikan.");

        btnToggleServer.Enabled = true;
        UpdateTrayStatus();
    }

    private async void btnToggleServer_Click(object? sender, EventArgs e)
    {
        if (_webServer.IsRunning)
            await StopServerAsync();
        else
            await StartServerAsync();
    }

    // ===================== Printer (Fase 1) =====================

    private void btnRefresh_Click(object? sender, EventArgs e)
    {
        RefreshPrinterList();
        _ = Task.Run(_printerWatcher.CheckNow);
    }

    private void RefreshPrinterList()
    {
        AppendLog("Scanning for installed printers...");
        btnRefresh.Enabled = false;

        try
        {
            _printers = _printerService.GetInstalledPrinters();

            cmbPrinters.Items.Clear();
            foreach (var printer in _printers)
            {
                string label = printer.Name;
                if (printer.IsVirtual) label += "  (virtual)";
                if (printer.IsDefault) label += "  [default]";
                cmbPrinters.Items.Add(label);
            }

            if (cmbPrinters.Items.Count == 0)
            {
                AppendLog("Tidak ada printer terdeteksi di sistem ini.");
                UpdatePrinterDetails(null);
                return;
            }

            int indexToSelect = 0;
            if (!string.IsNullOrEmpty(_settings.SelectedPrinter))
            {
                int savedIndex = _printers.FindIndex(p => p.Name == _settings.SelectedPrinter);
                if (savedIndex >= 0) indexToSelect = savedIndex;
            }
            else
            {
                int defaultIndex = _printers.FindIndex(p => p.IsDefault);
                if (defaultIndex >= 0) indexToSelect = defaultIndex;
            }

            cmbPrinters.SelectedIndex = indexToSelect;
            AppendLog($"Ditemukan {_printers.Count} printer.");
        }
        catch (Exception ex)
        {
            AppendLog($"Gagal mendeteksi printer: {ex.Message}");
        }
        finally
        {
            btnRefresh.Enabled = true;
        }
    }

    private void cmbPrinters_SelectedIndexChanged(object? sender, EventArgs e)
    {
        if (cmbPrinters.SelectedIndex < 0 || cmbPrinters.SelectedIndex >= _printers.Count)
        {
            UpdatePrinterDetails(null);
            return;
        }

        var selected = _printers[cmbPrinters.SelectedIndex];
        UpdatePrinterDetails(selected);

        _settings.SelectedPrinter = selected.Name;
        _settings.ActivePrinters = new List<string> { selected.Name };
        _settingsService.Save(_settings);
        _printManager.SyncWorkers();
    }

    private void UpdatePrinterDetails(PrinterInfo? printer)
    {
        if (printer == null)
        {
            lblPrinterStatusValue.Text = "No printer selected";
            lblPrinterStatusValue.ForeColor = Color.Gray;
            btnTestPrint.Enabled = false;

            ClearProfileUi();
            UpdateTrayStatus();
            return;
        }

        string kind = printer.IsVirtual ? "Virtual" : "Physical";
        lblPrinterStatusValue.Text = $"{printer.StatusText}  |  {kind}  |  {(printer.IsOnline ? "Online" : "Offline")}";
        lblPrinterStatusValue.ForeColor = printer.IsReady ? Color.DarkGreen : Color.DarkOrange;

        btnTestPrint.Enabled = true;

        LoadPrinterProfileUi(printer.Name);
        UpdateTrayStatus();
    }

    // ===================== Printer Profile (Fase 3 - STEP 1) =====================

    private void ClearProfileUi()
    {
        _suppressProfileEvents = true;
        try
        {
            cmbPaperSize.Items.Clear();
            cmbPaperSize.Enabled = false;

            cmbPrintQuality.Items.Clear();
            cmbPrintQuality.Enabled = false;

            cmbColorMode.Items.Clear();
            cmbColorMode.Enabled = false;

            cmbOrientation.SelectedIndex = -1;
            cmbOrientation.Enabled = false;

            cmbPrintSize.Items.Clear();
            cmbPrintSize.Enabled = false;

            cmbScaling.Items.Clear();
            cmbScaling.Enabled = false;

            cmbPosition.Items.Clear();
            cmbPosition.Enabled = false;

            cmbPaperType.Items.Clear();
            cmbPaperType.Enabled = false;

            txtCustomWidthMm.Text = string.Empty;
            txtCustomHeightMm.Text = string.Empty;
            SetCustomSizeFieldsVisible(false);

            chkBorderless.Checked = false;
            chkBorderless.Enabled = false;

            chkExactPaperSizeMm.Checked = false;
            chkExactPaperSizeMm.Enabled = false;

            lblProfileInfoValue.Text = "-";
        }
        finally
        {
            _suppressProfileEvents = false;
        }
    }

    /// <summary>
    /// Memuat kapabilitas asli printer (dari driver Windows) dan Printer Profile
    /// tersimpan untuk printer tersebut, lalu menampilkannya di panel Printer Profile.
    /// Dipanggil setiap kali printer aktif berganti - konfigurasi printer sebelumnya
    /// tidak hilang, hanya tidak sedang ditampilkan.
    /// </summary>
    private void LoadPrinterProfileUi(string printerName)
    {
        _suppressProfileEvents = true;
        try
        {
            _currentCapabilities = _printerService.GetCapabilities(printerName);
            var profile = _profileStore.GetOrCreate(printerName);
            profile.PrinterName = printerName;

            // --- Paper Size: hanya opsi yang benar-benar dilaporkan driver ---
            cmbPaperSize.Items.Clear();
            foreach (var size in _currentCapabilities.PaperSizes)
                cmbPaperSize.Items.Add(size);

            cmbPaperSize.Enabled = cmbPaperSize.Items.Count > 0;
            if (cmbPaperSize.Items.Count > 0)
            {
                int idx = string.IsNullOrEmpty(profile.PaperSizeName)
                    ? -1
                    : cmbPaperSize.Items.IndexOf(profile.PaperSizeName);
                cmbPaperSize.SelectedIndex = idx >= 0 ? idx : 0;
                profile.PaperSizeName = cmbPaperSize.SelectedItem?.ToString() ?? string.Empty;
            }

            // --- Print Quality: hanya level yang benar-benar tersedia di driver ---
            cmbPrintQuality.Items.Clear();
            var availableLevels = _currentCapabilities.QualityOptions
                .Select(q => q.Level)
                .Distinct()
                .ToList();

            if (availableLevels.Count == 0)
                availableLevels.Add(PrintQualityLevel.High); // fallback minimal, driver tidak melaporkan apa pun

            foreach (var level in availableLevels)
                cmbPrintQuality.Items.Add(level);

            cmbPrintQuality.Enabled = true;
            int qIdx = cmbPrintQuality.Items.IndexOf(profile.PrintQuality);
            cmbPrintQuality.SelectedIndex = qIdx >= 0 ? qIdx : 0;
            profile.PrintQuality = (PrintQualityLevel)cmbPrintQuality.SelectedItem!;

            // --- Color Mode: opsi Monochrome hanya muncul jika printer mendukung warna ---
            // (printer color bisa tetap dipakai mode Monochrome; printer B/W murni cuma punya 1 opsi)
            cmbColorMode.Items.Clear();
            cmbColorMode.Items.Add("Color");
            if (_currentCapabilities.SupportsColor)
                cmbColorMode.Items.Add("Monochrome");

            cmbColorMode.Enabled = _currentCapabilities.SupportsColor;
            int cIdx = profile.ColorMode ? 0 : cmbColorMode.Items.IndexOf("Monochrome");
            cmbColorMode.SelectedIndex = cIdx >= 0 ? cIdx : 0;
            profile.ColorMode = cmbColorMode.SelectedIndex == 0;

            // --- Orientation (Portrait/Landscape manual, atau Auto - lihat ProfileControl_Changed) ---
            cmbOrientation.Enabled = true;
            cmbOrientation.SelectedIndex = profile.OrientationAuto ? 2 : (profile.Landscape ? 1 : 0);

            // --- Print Size (fisik, terpisah dari Paper Size - lihat PrintSizeProfile) ---
            cmbPrintSize.Items.Clear();
            foreach (var preset in PrintSizeProfile.Presets)
                cmbPrintSize.Items.Add(preset.Name);
            cmbPrintSize.Items.Add(PrintSizeProfile.CustomName);
            cmbPrintSize.Enabled = true;

            // Default photobooth yang masuk akal untuk profil baru / belum pernah diset (Fase minimal
            // backward-compatible: mengisi Print Size default TIDAK mengubah hasil cetak profil lama,
            // karena Scaling default tetap FitToPage sampai user secara eksplisit mengubahnya).
            string printSizeName = string.IsNullOrWhiteSpace(profile.PrintSizeName) ? "4R" : profile.PrintSizeName;
            int psIdx = cmbPrintSize.Items.IndexOf(printSizeName);
            cmbPrintSize.SelectedIndex = psIdx >= 0 ? psIdx : cmbPrintSize.Items.IndexOf("4R");
            ApplySelectedPrintSizeToProfile(profile);

            // --- Scaling ---
            cmbScaling.Items.Clear();
            foreach (ScalingMode mode in Enum.GetValues<ScalingMode>())
                cmbScaling.Items.Add(mode);
            cmbScaling.Enabled = true;
            int scIdx = cmbScaling.Items.IndexOf(profile.Scaling);
            cmbScaling.SelectedIndex = scIdx >= 0 ? scIdx : cmbScaling.Items.IndexOf(ScalingMode.FitToPage);
            profile.Scaling = cmbScaling.SelectedItem is ScalingMode selectedScaling ? selectedScaling : ScalingMode.FitToPage;

            // --- Position (hanya Center & TopLeft yang diekspos di UI - lihat PrintPositionMode.Custom) ---
            cmbPosition.Items.Clear();
            cmbPosition.Items.Add(PrintPositionMode.Center);
            cmbPosition.Items.Add(PrintPositionMode.TopLeft);
            cmbPosition.Enabled = true;
            var savedPosition = profile.Position == PrintPositionMode.Custom ? PrintPositionMode.Center : profile.Position;
            int posIdx = cmbPosition.Items.IndexOf(savedPosition);
            cmbPosition.SelectedIndex = posIdx >= 0 ? posIdx : 0;
            profile.Position = cmbPosition.SelectedItem is PrintPositionMode selectedPosition ? selectedPosition : PrintPositionMode.Center;

            // --- Borderless ---
            chkBorderless.Enabled = true;
            chkBorderless.Checked = profile.Borderless;

            // --- Exact mm Paper Size (bypass pembulatan driver) ---
            chkExactPaperSizeMm.Enabled = true;
            chkExactPaperSizeMm.Checked = profile.UseExactPaperSizeMm;

            // --- Paper Type / Media Type: "Driver Default" + hanya tipe yang benar-benar
            // dilaporkan driver printer aktif (banyak printer non-foto tidak melaporkan apa
            // pun lewat DeviceCapabilities - itu normal, combo tetap enabled dengan 1 opsi).
            cmbPaperType.Items.Clear();
            cmbPaperType.Items.Add("Driver Default");
            foreach (var mediaType in _currentCapabilities.MediaTypes)
                cmbPaperType.Items.Add(mediaType.Name);

            cmbPaperType.Enabled = true;
            int mtIdx = 0;
            if (profile.MediaTypeId >= 0)
            {
                int found = _currentCapabilities.MediaTypes.FindIndex(m => m.Id == profile.MediaTypeId);
                if (found >= 0) mtIdx = found + 1; // +1 karena index 0 = "Driver Default"
            }
            cmbPaperType.SelectedIndex = mtIdx;
            ApplySelectedPaperTypeToProfile(profile);

            lblProfileInfoValue.Text =
                $"{_currentCapabilities.PaperSizes.Count} paper size terdeteksi  |  " +
                (_currentCapabilities.SupportsColor ? "Color printer" : "Monochrome printer");

            _profileStore.Save(profile);
        }
        finally
        {
            _suppressProfileEvents = false;
        }
    }

    private void ProfileControl_Changed(object? sender, EventArgs e)
    {
        if (_suppressProfileEvents) return;
        if (cmbPrinters.SelectedIndex < 0 || cmbPrinters.SelectedIndex >= _printers.Count) return;

        var printerName = _printers[cmbPrinters.SelectedIndex].Name;

        var profile = _profileStore.GetOrCreate(printerName);
        profile.PrinterName = printerName;
        profile.PaperSizeName = cmbPaperSize.SelectedItem?.ToString() ?? string.Empty;
        profile.PrintQuality = cmbPrintQuality.SelectedItem is PrintQualityLevel level ? level : PrintQualityLevel.High;
        profile.ColorMode = cmbColorMode.SelectedIndex <= 0; // index 0 = "Color"

        // Orientation: index 0 = Portrait, 1 = Landscape, 2 = Auto (per-foto berdasarkan
        // aspect ratio gambar saat dicetak - lihat ImagePrintService.ResolveLandscape).
        // Saat Auto dipilih, profile.Landscape SENGAJA tidak disentuh supaya preferensi
        // manual terakhir tetap ada kalau user beralih balik ke Portrait/Landscape.
        if (cmbOrientation.SelectedIndex == 2)
        {
            profile.OrientationAuto = true;
        }
        else
        {
            profile.OrientationAuto = false;
            profile.Landscape = cmbOrientation.SelectedIndex == 1;
        }

        profile.Borderless = chkBorderless.Checked;
        profile.UseExactPaperSizeMm = chkExactPaperSizeMm.Checked;
        ApplySelectedPaperTypeToProfile(profile);

        // --- Print Size / Scaling / Position (perbaikan physical-size printing) ---
        ApplySelectedPrintSizeToProfile(profile);
        profile.Scaling = cmbScaling.SelectedItem is ScalingMode scaling ? scaling : ScalingMode.FitToPage;
        profile.Position = cmbPosition.SelectedItem is PrintPositionMode position ? position : PrintPositionMode.Center;

        if (string.Equals(profile.PrintSizeName, PrintSizeProfile.CustomName, StringComparison.OrdinalIgnoreCase))
        {
            profile.PrintWidthMm = ParseMm(txtCustomWidthMm.Text);
            profile.PrintHeightMm = ParseMm(txtCustomHeightMm.Text);
        }

        _profileStore.Save(profile);

        AppendLog($"Printer Profile '{printerName}' disimpan " +
                   $"(Paper: {profile.PaperSizeName}, Quality: {profile.PrintQuality}, " +
                   $"Color: {(profile.ColorMode ? "Color" : "Monochrome")}, " +
                   $"Orientation: {(profile.OrientationAuto ? "Auto" : (profile.Landscape ? "Landscape" : "Portrait"))}, " +
                   $"Borderless: {profile.Borderless}, " +
                   $"Exact mm Paper Size: {profile.UseExactPaperSizeMm}, " +
                   $"Paper Type: {(string.IsNullOrEmpty(profile.MediaTypeName) ? "Driver Default" : profile.MediaTypeName)}, " +
                   $"Print Size: {profile.PrintSizeName} [{profile.PrintWidthMm:0.#} x {profile.PrintHeightMm:0.#} mm], " +
                   $"Scaling: {profile.Scaling}, Position: {profile.Position}).");
    }

    /// <summary>
    /// Menyinkronkan pilihan cmbPrintSize ke PrinterProfile: untuk preset, ambil ukuran
    /// fisik (mm) langsung dari PrintSizeProfile.Presets (bukan dari pixel gambar). Untuk
    /// "Custom", tampilkan/aktifkan input mm manual dan biarkan nilainya diisi oleh caller
    /// (lihat pemanggil txtCustomWidthMm/txtCustomHeightMm di ProfileControl_Changed).
    /// </summary>
    private void ApplySelectedPrintSizeToProfile(PrinterProfile profile)
    {
        string name = cmbPrintSize.SelectedItem?.ToString() ?? "4R";
        profile.PrintSizeName = name;

        bool isCustom = string.Equals(name, PrintSizeProfile.CustomName, StringComparison.OrdinalIgnoreCase);
        SetCustomSizeFieldsVisible(isCustom);

        if (isCustom)
        {
            // Jangan timpa nilai mm yang sudah tersimpan/diketik user; hanya isi textbox
            // saat pertama kali beralih ke Custom dan textbox masih kosong. Set nilai lewat
            // _suppressProfileEvents supaya assignment Text ini tidak memicu ProfileControl_Changed
            // lagi secara reentrant (yang akan menyebabkan Save/log ganda untuk satu aksi user).
            bool wasSuppressed = _suppressProfileEvents;
            _suppressProfileEvents = true;
            try
            {
                if (string.IsNullOrWhiteSpace(txtCustomWidthMm.Text) && profile.PrintWidthMm > 0)
                    txtCustomWidthMm.Text = profile.PrintWidthMm.ToString("0.#");
                if (string.IsNullOrWhiteSpace(txtCustomHeightMm.Text) && profile.PrintHeightMm > 0)
                    txtCustomHeightMm.Text = profile.PrintHeightMm.ToString("0.#");
            }
            finally
            {
                _suppressProfileEvents = wasSuppressed;
            }
        }
        else
        {
            var preset = PrintSizeProfile.FindPreset(name);
            profile.PrintWidthMm = preset?.WidthMm ?? 0;
            profile.PrintHeightMm = preset?.HeightMm ?? 0;
        }
    }

    private void SetCustomSizeFieldsVisible(bool visible)
    {
        lblCustomSizeCaption.Visible = visible;
        txtCustomWidthMm.Visible = visible;
        lblCustomSizeSeparator.Visible = visible;
        txtCustomHeightMm.Visible = visible;
    }

    private static double ParseMm(string text) =>
        double.TryParse(text, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out double v) && v > 0
            ? v
            : 0;

    /// <summary>
    /// Menyinkronkan pilihan cmbPaperType ke PrinterProfile. Index 0 selalu "Driver Default"
    /// (MediaTypeId = -1, tidak di-override). Index >= 1 memetakan ke
    /// _currentCapabilities.MediaTypes[index - 1] - lihat LoadPrinterProfileUi untuk cara
    /// combo ini diisi.
    /// </summary>
    private void ApplySelectedPaperTypeToProfile(PrinterProfile profile)
    {
        int idx = cmbPaperType.SelectedIndex;
        int mediaIdx = idx - 1;

        if (idx <= 0 || mediaIdx < 0 || mediaIdx >= _currentCapabilities.MediaTypes.Count)
        {
            profile.MediaTypeId = -1;
            profile.MediaTypeName = string.Empty;
            return;
        }

        var selected = _currentCapabilities.MediaTypes[mediaIdx];
        profile.MediaTypeId = selected.Id;
        profile.MediaTypeName = selected.Name;
    }

    // ===================== Undock/Float Panel =====================

    /// <summary>
    /// Handler tombol "☰" di pojok kanan-atas tiap panel (GroupBox). Klik pertama melepas
    /// panel ke jendela terpisah (float); klik lagi (atau tutup jendela float-nya) akan
    /// mengembalikannya persis ke posisi/ukuran semula di MainForm.
    /// </summary>
    private void UndockButton_Click(object? sender, EventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not GroupBox panel) return;
        ToggleDock(panel);
    }

    private void ToggleDock(GroupBox panel)
    {
        if (_floatingPanels.TryGetValue(panel, out var floatingForm) && !floatingForm.IsDisposed)
        {
            // Sudah mengambang -> menutup jendelanya akan memicu redock lewat FormClosed.
            floatingForm.Close();
            return;
        }

        Undock(panel);
    }

    private void Undock(GroupBox panel)
    {
        if (!_dockedLayout.ContainsKey(panel))
            _dockedLayout[panel] = (panel.Location, panel.Size);

        var dockedSize = _dockedLayout[panel].Size;

        var floatingForm = new Form
        {
            Text = string.IsNullOrWhiteSpace(panel.Text) ? "Panel" : panel.Text,
            StartPosition = FormStartPosition.Manual,
            FormBorderStyle = FormBorderStyle.Sizable,
            MinimizeBox = false,
            MaximizeBox = false,
            ShowInTaskbar = false,
            ClientSize = dockedSize,
            MinimumSize = new Size(Math.Min(260, dockedSize.Width), Math.Min(150, dockedSize.Height)),
        };

        // Muncul di dekat posisi panel di MainForm (bukan menumpuk persis di tengah layar).
        var screenPoint = PointToScreen(new Point(panel.Left, panel.Top));
        floatingForm.Location = new Point(screenPoint.X + 30, screenPoint.Y + 30);

        panel.Dock = DockStyle.Fill;
        panel.Parent = floatingForm;

        floatingForm.FormClosed += (_, _) =>
        {
            _floatingPanels.Remove(panel);
            Redock(panel);
        };

        _floatingPanels[panel] = floatingForm;
        floatingForm.Show(this);
    }

    private void Redock(GroupBox panel)
    {
        if (panel.IsDisposed) return;
        if (!_dockedLayout.TryGetValue(panel, out var original)) return;

        panel.Dock = DockStyle.None;
        panel.Parent = this;
        panel.Location = original.Location;
        panel.Size = original.Size;
    }

    private async void btnTestPrint_Click(object? sender, EventArgs e)
    {
        if (cmbPrinters.SelectedIndex < 0 || cmbPrinters.SelectedIndex >= _printers.Count)
        {
            AppendLog("Pilih printer terlebih dahulu.");
            return;
        }

        var selected = _printers[cmbPrinters.SelectedIndex];

        btnTestPrint.Enabled = false;
        AppendLog($"Mengirim test print ke '{selected.Name}'...");

        var result = await Task.Run(() => _testPrintService.PrintTestPage(selected.Name));

        AppendLog(result.Message);
        btnTestPrint.Enabled = true;
    }

    // ===================== Print Queue (Fase 2) =====================

    private void PrintManager_StateChanged()
    {
        if (InvokeRequired)
        {
            Invoke(new Action(RefreshQueueUi));
        }
        else
        {
            RefreshQueueUi();
        }
    }

    private void RefreshQueueUi()
    {
        lblQueueLengthValue.Text = _printQueue.PendingCount.ToString();
        var activeJobs = _printManager.GetActiveJobs();
        lblCurrentJobValue.Text = activeJobs.Count > 0
            ? string.Join("; ", activeJobs.Select(j =>
                string.IsNullOrEmpty(j.AssignedPrinter)
                    ? $"{j.JobId} ({j.FileName})"
                    : $"{j.JobId} ({j.FileName}) @ {j.AssignedPrinter}"))
            : "-";
        lblTotalPrintedValue.Text = _printManager.TotalPrinted.ToString();
        lblTotalFailedValue.Text = _printManager.TotalFailed.ToString();

        lvQueue.BeginUpdate();
        lvQueue.Items.Clear();

        foreach (var job in _printQueue.GetAllJobs())
        {
            var item = new ListViewItem(job.JobId);
            item.SubItems.Add(job.FileName);
            item.SubItems.Add(job.Copies.ToString());
            item.SubItems.Add(job.Status.ToString());
            item.SubItems.Add(job.ErrorMessage ?? string.Empty);
            lvQueue.Items.Add(item);
        }

        lvQueue.EndUpdate();

        UpdateTrayStatus();
    }

    // ===================== Print History (Fase 3 - STEP 4) =====================

    private void LoadHistoryUi()
    {
        var entries = _historyStore.LoadAll();

        lvHistory.BeginUpdate();
        lvHistory.Items.Clear();

        // Terbaru di atas supaya operator langsung melihat hasil print terakhir.
        foreach (var entry in entries.OrderByDescending(e => e.CreatedAt))
        {
            lvHistory.Items.Add(BuildHistoryRow(entry));
        }

        lvHistory.EndUpdate();
    }

    private void HistoryStore_EntryAdded(PrintHistoryEntry entry)
    {
        if (InvokeRequired)
        {
            Invoke(new Action(() => HistoryStore_EntryAdded(entry)));
            return;
        }

        // Entri baru selalu ditaruh paling atas (paling baru).
        lvHistory.Items.Insert(0, BuildHistoryRow(entry));
    }

    private void HistoryStore_HistoryCleared()
    {
        if (InvokeRequired)
        {
            Invoke(new Action(HistoryStore_HistoryCleared));
            return;
        }

        lvHistory.Items.Clear();
    }

    private static ListViewItem BuildHistoryRow(PrintHistoryEntry entry)
    {
        var item = new ListViewItem(entry.JobId);
        item.SubItems.Add(entry.FileName);
        item.SubItems.Add(entry.Copies.ToString());
        item.SubItems.Add(entry.PrinterName);
        item.SubItems.Add(entry.ProfileSummary);
        item.SubItems.Add(entry.Status.ToString());
        item.SubItems.Add(entry.CreatedAt.ToString("yyyy-MM-dd HH:mm:ss"));
        item.SubItems.Add(entry.CompletedAt?.ToString("yyyy-MM-dd HH:mm:ss") ?? "-");
        item.SubItems.Add(entry.ErrorMessage ?? string.Empty);

        item.ForeColor = entry.Status == PrintJobStatus.Failed ? Color.DarkRed : Color.Black;

        return item;
    }

    private void btnClearHistory_Click(object? sender, EventArgs e)
    {
        var confirm = MessageBox.Show(
            "Hapus semua riwayat print? Tindakan ini tidak bisa dibatalkan.",
            "Konfirmasi Clear History",
            MessageBoxButtons.YesNo,
            MessageBoxIcon.Warning);

        if (confirm != DialogResult.Yes) return;

        _historyStore.Clear();
        AppendLog("Print History dibersihkan oleh operator.");
    }

    // ===================== Logging =====================

    private void AppendLog(string message)
    {
        string line = $"[{DateTime.Now:HH:mm:ss}] {message}";

        if (txtLog.InvokeRequired)
        {
            txtLog.Invoke(new Action(() => AppendLogInternal(line)));
        }
        else
        {
            AppendLogInternal(line);
        }

        // Update queue UI juga saat ada log terkait job (mis. job baru diterima).
        if (InvokeRequired)
        {
            Invoke(new Action(RefreshQueueUi));
        }
        else
        {
            RefreshQueueUi();
        }
    }

    private void AppendLogInternal(string line)
    {
        txtLog.AppendText(line + Environment.NewLine);
    }
}