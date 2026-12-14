#nullable enable
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;
using OmenMax16.Models;
using OmenMax16.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using static OmenMax16.Services.SettingsStore;

[assembly: SuppressMessage("", "WFO1000")]

namespace OmenMax16.Forms;

public partial class FormMain : Form
{
    private const int LogicalWidth = 468;
    private const int DefaultLogicalHeight = 418;
    private const int MinLogicalHeight = 260;
    private const int MaxLogicalHeight = 760;
    private const int VkLaunchApp2 = 0xB7; // 계산기 키 (Start App 2)

    private const int WmHotKey = 0x0312;
    private const uint ModAlt = 0x0001;
    private const uint ModNoRepeat = 0x4000;
    private const int HotkeyIdGameHud = 9001;
    private const int HotkeyIdMediaHud = 9002;
    private const uint VkX = 0x58; // X 키
    private const uint VkV = 0x56; // V 키

    private static readonly PropertyInfo? LegacyPCoreListProp = typeof(AppSettings).GetProperty("PCoreProcesses");
    private static readonly HttpClient SharedBootstrapHttpClient = new() { Timeout = TimeSpan.FromSeconds(25) };

    private readonly HardwarePlatformInfo _platform = HardwarePlatformDetector.Current;
    private readonly StartupDependencyService _dependencyService;
    private HardwareCombinedMonitoringService? _hwMonitor;
    private BatteryMonitoringService? _battery;

    private bool _gpuActive;
    private int _gpuD0Samples;
    private readonly bool _gpuPresent;
    private volatile bool _gpuEnabled;
    private DateTime _lastGpuEnabledCheckUtc = DateTime.MinValue;

    private readonly object _wmiLock = new();
    private readonly object _stateLock = new();
    private readonly object _gpuLimitLock = new();
    private readonly object _settingsLock = new();
    private readonly object _presetLock = new();

    private readonly HpOmenBiosTransport _biosTransport = new();
    private readonly HpOmenFanController _fanController;
    private readonly HpOmenGpuPowerController _gpuPower;
    private readonly PowerLimitService _powerLimitService = new();
    private readonly GitHubUpdateService _updateService = new("nlasdnfkl2", "OmenMax16_plus");
    private readonly OmenKeyService _omenKeyService = new();
    private readonly CancellationTokenSource _monitoringCts = new();
    private ManagementEventWatcher? _fnPEventWatcher;
    private long _lastFnPTriggerTick;
    private long _lastCalcKeyTick;

    private int _updateCheckBusy;
    private bool _startupUpdateChecked;
    private volatile string _bootstrapStatus = "필수 항목 확인 대기 중...";

    private Icon? _appIcon;
    private Icon? _trayIcon;
    private NotifyIcon? _tray;
    private WebView2 _webView = null!;
    private volatile bool _isWebViewReady;
    private volatile bool _isFormVisible;
    private int _webViewRetryCount;
    private bool _isWebViewRebuilding;

    private FormGameHud? _hud;
    private FormMediaHud? _mediaHud;
    private FormPresetToastOsd? _presetToast;
    private bool _isDarkTheme;
    private bool _isPinnedOpen;

    private CpuStatus _lastCpu = new();
    private GpuStatus _lastGpu = new();
    private BatteryStatus _lastBattery = new();
    private HpOmenFanReadings? _lastFan;

    private FanCurveDefinition? _coolCurve;
    private FanCurveDefinition? _quietCurve;
    private DateTime _lastFanApplyUtc = DateTime.MinValue;
    private DateTime _lastFanKeepAliveUtc = DateTime.MinValue;
    private DateTime _lastBiosThermalKeepAliveUtc = DateTime.MinValue;
    private DateTime _lastEcUnlockPulseUtc = DateTime.MinValue;
    private DateTime _lastCpuTuneReapplyUtc = DateTime.MinValue;
    private int? _lastCpuFanRequest;
    private int? _lastGpuFanRequest;
    private int _fanDecreaseHoldCount;
    private int _autoModeLowPowerSamples;

    private int? _gpuClockCapMhz;
    private int? _gpuClockCapAppliedMhz;
    private int _clockCapFailCount;
    private int _clockCapBusy;
    private bool _gpuCtgp = true;
    private byte _gpuDState = 1;
    private bool _gpuDynamicBoost = true;
    private int _gpuModeWatts;
    private string _gpuModeStatus = "GPU 대기 중";

    private int _targetLogicalHeight = DefaultLogicalHeight;
    private AppSettings _settings = new();
    private PowerPresetsFile _powerPresets = new();
    private string _activePresetKey = "balanced"; // "efficient" (ECO) | "balanced" (BALANCED) | "performance" (MAX)
    private System.Threading.Timer? _sessionTimer;

    private ToolStripMenuItem? _trayItemHud, _trayItemMediaHud, _trayItemFanAuto, _trayItemFanQuiet, _trayItemFanCool;
    private ToolStripMenuItem? _trayItemPowerEco, _trayItemPowerBalanced, _trayItemPowerMax;

    private string _fanError = "";
    private bool _fanCommandBusy;
    private readonly bool _fanSupported;
    private bool _coolMode, _quietMode, _fanOverrideApplied;
    private bool _initialEcFanSynced;
    private volatile bool _closing;
    private int _sensorReadFailCount;

    private bool _isBatteryLimitActive;
    private string _lastCpuTuningStatus = "";

    private int _cpuPl1Watts, _cpuPl2Watts, _cpuTauSeconds, _amdUvOffset, _tppCpuSimultaneousWatts;
    private bool _tpp250AutoBalance = true;
    private PCoreAffinityService _pCoreAffinity = null!;
    private bool _isInitialSetupRequired;
    private int _uiRefreshBusy;

    [DllImport("user32.dll")] private static extern ushort ReleaseCapture();
    [DllImport("user32.dll")] private static extern uint SendMessage(IntPtr hWnd, uint msg, uint wp, uint lp);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool DestroyIcon(IntPtr hIcon);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool UnregisterHotKey(IntPtr hWnd, int id);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern bool EnumDisplaySettings(string? deviceName, int modeNum, ref DEVMODE devMode);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern int ChangeDisplaySettings(ref DEVMODE devMode, uint flags);

    public static void DragWindow(IntPtr handle) { ReleaseCapture(); SendMessage(handle, 0x112, 0xF012, 0); }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct DEVMODE
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmDeviceName;
        public ushort dmSpecVersion, dmDriverVersion, dmSize, dmDriverExtra;
        public uint dmFields;
        public int dmPositionX, dmPositionY, dmDisplayOrientation, dmDisplayFixedOutput;
        public short dmColor, dmDuplex, dmYResolution, dmTTOption, dmCollate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string dmFormName;
        public ushort dmLogPixels;
        public uint dmBitsPerPel, dmPelsWidth, dmPelsHeight, dmDisplayFlags, dmDisplayFrequency;
        public uint dmICMMethod, dmICMIntent, dmMediaType, dmDitherType, dmReserved1, dmReserved2, dmPanningWidth, dmPanningHeight;
    }

    public FormMain()
    {
        InitializeComponent();
        _dependencyService = new StartupDependencyService(SharedBootstrapHttpClient, _platform.IsAmd);
        _isDarkTheme = DetectSystemDarkTheme();
        _cpuPl1Watts = _platform.CpuProfile.DefaultPl1Watts;
        _cpuPl2Watts = _platform.CpuProfile.DefaultPl2Watts;
        _cpuTauSeconds = _platform.CpuProfile.DefaultTauSeconds;
        _tppCpuSimultaneousWatts = _platform.CpuProfile.DefaultTppCpuWatts;
        _gpuModeWatts = _platform.GpuProfile.MaxWatts;
        _lastCpuTuningStatus = $"{_platform.CpuShortName} 전력 제어 준비됨";

        _gpuPresent = _platform.HasDiscreteGpu || GpuPowerEnforcer.IsGpuPresent();
        _gpuEnabled = _gpuPresent && GpuPowerEnforcer.IsGpuEnabled();
        _lastGpuEnabledCheckUtc = DateTime.UtcNow;

        _fanController = new HpOmenFanController(_biosTransport);
        _gpuPower = new HpOmenGpuPowerController(_biosTransport);
        _fanSupported = _fanController.IsAvailable(out string fanMsg);
        if (!_fanSupported) _fanError = $"팬 인터페이스 미지원: {fanMsg}";

        LoadSavedCurves();
        InitPersistedSettings();

        _pCoreAffinity = new PCoreAffinityService(_platform.IsAmd, _settings.ToServiceRules());
        _pCoreAffinity.EnforceNow();

        Text = _platform.PlatformFamily;
        AutoScaleMode = AutoScaleMode.None;
        ApplyWindowSize();
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = KeyPreview = true;
        BackColor = _isDarkTheme ? Color.FromArgb(18, 20, 28) : Color.FromArgb(246, 247, 251);

        string logoPath = Path.Combine(AppContext.BaseDirectory, "logo.png");
        _appIcon = LoadPngAsIcon(logoPath, 64);
        _trayIcon = LoadPngAsIcon(logoPath, 32);
        if (_appIcon != null) Icon = _appIcon;

        _webView = new WebView2 { Dock = DockStyle.Fill };
        Controls.Add(_webView);
        _isBatteryLimitActive = GetHpBatteryHealthManagerStatus();

        HandleCreated += (_, _) => RegisterGlobalOverlayHotkeys();
        Shown += (_, _) => _isFormVisible = true;
        VisibleChanged += (_, _) => { if (!IsDisposed) _isFormVisible = Visible; };
        DpiChanged += (_, _) => { ApplyWindowSize(); PositionAboveTaskbar(); };
        Load += async (_, _) =>
        {
            ApplyWindowSize();
            PositionAboveTaskbar();
            if (Environment.TickCount64 < 120_000)
            {
                try { await Task.Delay(3000, _monitoringCts.Token); }
                catch (OperationCanceledException) { return; }
            }
            if (_closing || IsDisposed) return;

            await RunStartupGateAsync(_monitoringCts.Token);
            if (_closing || IsDisposed || _monitoringCts.IsCancellationRequested) return;

            await InitializeWebViewAsync();
            if (_closing || IsDisposed || _monitoringCts.IsCancellationRequested) return;

            _ = Task.Run(() => HardwareMonitoringLoop(_monitoringCts.Token), _monitoringCts.Token);
        };
        Deactivate += (_, _) => { if (!_closing && !_isPinnedOpen) Hide(); };
        KeyDown += OnFormKeyDown;

        CreateTray();
        _omenKeyService.DiagnosticMessage += AppSettingsStore.Log;
        _omenKeyService.OmenKeyPressed += OnOmenKeySignalReceived;
        _omenKeyService.Start();
        StartFnPWatcher();
    }

    private async Task RunStartupGateAsync(CancellationToken ct)
    {
        string stagingDir = Path.Combine(AppContext.BaseDirectory, "Assets", "deps");
        DependencyCheckResult result = await _dependencyService.EnsureAllReadyAsync(
            AppContext.BaseDirectory,
            stagingDir,
            message =>
            {
                _bootstrapStatus = message;
                AppSettingsStore.Log(message);
                SafeBeginInvoke(() =>
                {
                    if (_closing || IsDisposed) return;
                    if (_tray != null)
                        _tray.Text = TruncateTrayText($"{_platform.PlatformFamily} - {message}");
                    if (_isWebViewReady)
                        PostToWeb(new { cmd = "BOOTSTRAP_STATUS", status = message });
                });
            },
            ct);

        if (_closing || IsDisposed || ct.IsCancellationRequested) return;

        if (result.PlatformRuntimeReady)
        {
            ApplyCpuTuningSync(IsGpuHeavyNow());
        }
        else if (result.MissingItems.Count > 0)
        {
            AppSettingsStore.Log($"부트스트랩 미완료 항목 안내: {string.Join(", ", result.MissingItems)}");
        }
    }

    private static string TruncateTrayText(string text) =>
        text.Length <= 120 ? text : text[..117] + "...";

    private void RegisterGlobalOverlayHotkeys()
    {
        if (!IsHandleCreated || _closing || IsDisposed) return;

        bool okX = RegisterHotKey(Handle, HotkeyIdGameHud, ModAlt | ModNoRepeat, VkX);
        bool okV = RegisterHotKey(Handle, HotkeyIdMediaHud, ModAlt | ModNoRepeat, VkV);

        if (!okX) AppSettingsStore.Log("전역 단축키 등록 실패: Alt+X (게임 오버레이)");
        if (!okV) AppSettingsStore.Log("전역 단축키 등록 실패: Alt+V (미디어 오버레이)");
    }

    private void UnregisterGlobalOverlayHotkeys()
    {
        if (!IsHandleCreated) return;
        try { UnregisterHotKey(Handle, HotkeyIdGameHud); } catch { }
        try { UnregisterHotKey(Handle, HotkeyIdMediaHud); } catch { }
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WmHotKey)
        {
            int hotkeyId = m.WParam.ToInt32();
            if (hotkeyId == HotkeyIdGameHud)
            {
                ToggleOverlay(ref _hud, () => new FormGameHud(this, _isDarkTheme));
                return;
            }
            if (hotkeyId == HotkeyIdMediaHud)
            {
                ToggleOverlay(ref _mediaHud, () => new FormMediaHud(_isDarkTheme));
                return;
            }
        }

        base.WndProc(ref m);
    }

    private void OnFormKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.KeyCode == Keys.LaunchApplication2 || (int)e.KeyCode == VkLaunchApp2)
        {
            Interlocked.Exchange(ref _lastCalcKeyTick, Environment.TickCount64);
            return;
        }
        if (e.KeyCode == Keys.Escape && !_isPinnedOpen)
        {
            Hide();
            e.Handled = true;
        }
    }

    private bool IsCalculatorKeyRecentlyPressed()
    {
        long now = Environment.TickCount64;
        short state = GetAsyncKeyState(VkLaunchApp2);
        if ((state & 0x8001) != 0)
        {
            Interlocked.Exchange(ref _lastCalcKeyTick, now);
            return true;
        }
        long last = Interlocked.Read(ref _lastCalcKeyTick);
        return last > 0 && (now - last) < 350;
    }

    private void OnOmenKeySignalReceived()
    {
        if (_closing || IsDisposed) return;
        // 오멘 키 옆 계산기 키(VK_LAUNCH_APP2 / Start App 2) 입력 시 오작동 차단
        if (IsCalculatorKeyRecentlyPressed()) return;
        SafeBeginInvoke(ToggleFromOmenKey);
    }

    private void ToggleFromOmenKey()
    {
        if (IsCalculatorKeyRecentlyPressed()) return;
        if (Visible && ContainsFocus) { if (!_isPinnedOpen) Hide(); }
        else OpenFromTray();
    }

    private static bool DetectSystemDarkTheme()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            if (key?.GetValue("AppsUseLightTheme") is int val) return val == 0;
        }
        catch { }
        return false;
    }

    private void StartFnPWatcher()
    {
        try
        {
            var scope = new ManagementScope(@"\\.\root\wmi");
            scope.Connect();
            _fnPEventWatcher = new ManagementEventWatcher(scope, new WqlEventQuery("SELECT * FROM hpqBEvnt"));
            _fnPEventWatcher.EventArrived += OnHpBiosEventArrived;
            _fnPEventWatcher.Start();
        }
        catch (Exception ex) { AppSettingsStore.Log($"Fn+P WMI 이벤트 감시 초기화 실패: {ex.Message}"); }
    }

    private void StopFnPWatcher()
    {
        var watcher = Interlocked.Exchange(ref _fnPEventWatcher, null);
        if (watcher == null) return;
        try { watcher.EventArrived -= OnHpBiosEventArrived; watcher.Stop(); watcher.Dispose(); } catch { }
    }

    private static uint ExtractUInt32FromWmiValue(object? val)
    {
        if (val is null) return 0u;
        if (val is byte[] bytes)
        {
            if (bytes.Length >= 4) return BitConverter.ToUInt32(bytes, 0);
            if (bytes.Length == 2) return BitConverter.ToUInt16(bytes, 0);
            return bytes.Length == 1 ? bytes[0] : 0u;
        }
        return val switch
        {
            uint u => u,
            int i => unchecked((uint)i),
            ushort us => us,
            short s => unchecked((uint)s),
            ulong ul => unchecked((uint)ul),
            long l => unchecked((uint)l),
            byte b => b,
            _ => TryConvertUInt32(val)
        };
        static uint TryConvertUInt32(object v) { try { return Convert.ToUInt32(v); } catch { return 0u; } }
    }

    private void OnHpBiosEventArrived(object sender, EventArrivedEventArgs e)
    {
        if (_closing || IsDisposed) return;
        try
        {
            uint eventId = ExtractUInt32FromWmiValue(e.NewEvent.Properties["EventID"]?.Value);
            uint eventData = ExtractUInt32FromWmiValue(e.NewEvent.Properties["EventData"]?.Value);

            // HP OMEN Max 16 Fn+P 성능 모드 전환 키: EventID=27, EventData=7 (0x7)
            bool isFnPEvent = (eventId == 27 && eventData == 7u) || (eventId == 29 && eventData is 8615u or 8616u);
            if (!isFnPEvent) return;

            long nowTick = Environment.TickCount64;
            if (nowTick - Interlocked.Read(ref _lastFnPTriggerTick) < 450) return;
            Interlocked.Exchange(ref _lastFnPTriggerTick, nowTick);
            SafeBeginInvoke(CyclePresetFromFnP);
        }
        catch { }
    }

    private void CyclePresetFromFnP()
    {
        if (_closing || IsDisposed) return;
        string currentKey;
        lock (_presetLock) { currentKey = _activePresetKey; }

        string nextKey = NormalizePresetKey(currentKey) switch
        {
            "efficient" => "balanced",
            "balanced" => "performance",
            _ => "efficient"
        };

        SelectHardwarePreset(nextKey);
        ShowPresetOsd(nextKey);
    }

    private void ShowPresetOsd(string presetKey)
    {
        if (_closing || IsDisposed) return;
        try
        {
            if (_presetToast == null || _presetToast.IsDisposed)
                _presetToast = new FormPresetToastOsd();
            _presetToast.ShowPreset(NormalizePresetKey(presetKey), _isDarkTheme);
        }
        catch (Exception ex) { AppSettingsStore.Log($"프리셋 OSD 표시 실패: {ex.Message}"); }
    }

    private static Icon? LoadPngAsIcon(string path, int size)
    {
        try
        {
            if (!File.Exists(path)) return null;
            using var src = new Bitmap(path);
            using var resized = new Bitmap(size, size, PixelFormat.Format32bppArgb);
            using (var g = Graphics.FromImage(resized))
            {
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                g.SmoothingMode = SmoothingMode.HighQuality;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.Clear(Color.Transparent);
                g.DrawImage(src, 0, 0, size, size);
            }
            IntPtr hIcon = resized.GetHicon();
            try { using var temp = Icon.FromHandle(hIcon); return (Icon)temp.Clone(); }
            finally { DestroyIcon(hIcon); }
        }
        catch { return null; }
    }

    private void SafeBeginInvoke(Action action)
    {
        if (_closing || IsDisposed || !IsHandleCreated) return;
        try { BeginInvoke(action); } catch { }
    }

    private void ApplyWindowSize()
    {
        int dpi = IsHandleCreated ? DeviceDpi : 96;
        double scale = Math.Max(1.0, dpi / 96.0);
        Rectangle workArea = Screen.FromPoint(Location.IsEmpty ? Cursor.Position : Location).WorkingArea;
        int logicalH = Math.Clamp(_targetLogicalHeight, MinLogicalHeight, MaxLogicalHeight);
        Size scaled = new(
            Math.Min((int)Math.Round(LogicalWidth * scale), Math.Max(360, workArea.Width - 24)),
            Math.Min((int)Math.Round(logicalH * scale), Math.Max(240, workArea.Height - 24)));
        MinimumSize = MaximumSize = ClientSize = scaled;
    }

    private void HandleResizeWindowRequest(JsonElement root)
    {
        if (_closing || IsDisposed) return;
        JsonElement target = root.TryGetProperty("payload", out var p) && p.ValueKind == JsonValueKind.Object ? p : root;
        if (!target.TryGetProperty("height", out var hProp) || !hProp.TryGetInt32(out int requestedHeight)) return;

        int clampedLogicalH = Math.Clamp(requestedHeight, MinLogicalHeight, MaxLogicalHeight);
        if (Math.Abs(clampedLogicalH - _targetLogicalHeight) < 2) return;

        _targetLogicalHeight = clampedLogicalH;
        SafeBeginInvoke(() => { if (!_closing && !IsDisposed) { ApplyWindowSize(); PositionAboveTaskbar(); } });
    }

    private async Task InitializeWebViewAsync()
    {
        try
        {
            if (_closing || IsDisposed) return;
            _isWebViewReady = false;

            if (_webView.CoreWebView2 == null)
            {
                string userData = Path.Combine(CurveDir, "WebView2");
                Directory.CreateDirectory(userData);
                var env = await CoreWebView2Environment.CreateAsync(null, userData, new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = "--disable-gpu" });
                if (_closing || IsDisposed || _webView.IsDisposed) return;
                await _webView.EnsureCoreWebView2Async(env);
                if (_closing || IsDisposed || _webView.IsDisposed) return;
            }

            _webView.DefaultBackgroundColor = _isDarkTheme ? Color.FromArgb(18, 20, 28) : Color.FromArgb(246, 247, 251);
            var core = _webView.CoreWebView2;
            core.Settings.AreDefaultContextMenusEnabled = core.Settings.IsZoomControlEnabled = false;

            core.ProcessFailed -= OnWebViewProcessFailed;
            core.ProcessFailed += OnWebViewProcessFailed;
            core.NavigationCompleted -= OnWebViewNavigationCompleted;
            core.NavigationCompleted += OnWebViewNavigationCompleted;
            core.WebMessageReceived -= OnWebViewMessageReceived;
            core.WebMessageReceived += OnWebViewMessageReceived;

            string webDir = Path.Combine(AppContext.BaseDirectory, "Assets", "web");
            bool localOk = new[] { "tailwind.js", "react.production.min.js", "react-dom.production.min.js" }
                .All(f => File.Exists(Path.Combine(webDir, f)) && new FileInfo(Path.Combine(webDir, f)).Length > 0);
            if (localOk)
                core.SetVirtualHostNameToFolderMapping("omenmax.local", webDir, CoreWebView2HostResourceAccessKind.Allow);

            string html = GetHtmlContent();
            if (localOk)
            {
                html = html
                    .Replace("https://cdn.tailwindcss.com", "https://omenmax.local/tailwind.js")
                    .Replace("https://unpkg.com/react@18/umd/react.production.min.js", "https://omenmax.local/react.production.min.js")
                    .Replace("https://unpkg.com/react-dom@18/umd/react-dom.production.min.js", "https://omenmax.local/react-dom.production.min.js");
            }
            core.NavigateToString(html);
            _webViewRetryCount = 0;
        }
        catch (Exception ex) { Debug.WriteLine($"WebView2 초기화 실패: {ex}"); _ = RecoverWebViewAsync(); }
    }

    private void OnWebViewProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e) { _isWebViewReady = false; _ = RecoverWebViewAsync(); }

    private void OnWebViewNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (!e.IsSuccess) { _isWebViewReady = false; _ = RecoverWebViewAsync(); return; }
        _isWebViewReady = true;
        SendUIRefresh();
        if (!_startupUpdateChecked) { _startupUpdateChecked = true; TriggerGitHubUpdateCheck(2500); }
    }

    private void TriggerGitHubUpdateCheck(int initialDelayMs = 0)
    {
        if (_closing || IsDisposed || Interlocked.CompareExchange(ref _updateCheckBusy, 1, 0) != 0) return;

        _ = Task.Run(async () =>
        {
            try
            {
                if (initialDelayMs > 0) await Task.Delay(initialDelayMs, _monitoringCts.Token);
                var res = await _updateService.CheckForUpdateAsync(_monitoringCts.Token);
                if (_closing || IsDisposed) return;

                string releaseUrl = string.IsNullOrWhiteSpace(res.ReleasePageUrl)
                    ? "https://github.com/nlasdnfkl2/OmenMax16_plus/releases" : res.ReleasePageUrl;

                SafeBeginInvoke(() =>
                {
                    if (!_closing && !IsDisposed)
                        PostToWeb(new
                        {
                            cmd = "UPDATE_STATUS",
                            success = res.Success,
                            hasUpdate = res.HasUpdate,
                            currentVersion = res.CurrentVersion,
                            latestVersion = res.LatestVersion,
                            releaseTitle = res.ReleaseTitle,
                            releaseNotes = res.ReleaseNotes,
                            releasePageUrl = releaseUrl,
                            error = res.ErrorMessage ?? ""
                        });
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { AppSettingsStore.Log($"업데이트 확인 실패: {ex.Message}"); }
            finally { Interlocked.Exchange(ref _updateCheckBusy, 0); }
        });
    }

    private async Task RecoverWebViewAsync()
    {
        if (_isWebViewRebuilding || _closing || IsDisposed) return;
        if (_webViewRetryCount >= 3)
        {
            AppSettingsStore.Log("WebView2 복구 한도(3회) 초과 — 안전 종료 후 재시작합니다.");
            _closing = true;
            SafeBeginInvoke(() => { Application.ExitThread(); Application.Restart(); });
            return;
        }

        _isWebViewRebuilding = true;
        _isWebViewReady = false;
        _webViewRetryCount++;
        try
        {
            await Task.Delay(2000, _monitoringCts.Token);
            if (_closing || IsDisposed) return;

            await RunStartupGateAsync(_monitoringCts.Token);
            if (_closing || IsDisposed || _monitoringCts.IsCancellationRequested) return;

            Controls.Remove(_webView);
            _webView.Dispose();
            _webView = new WebView2 { Dock = DockStyle.Fill };
            Controls.Add(_webView);
            await InitializeWebViewAsync();
        }
        catch (OperationCanceledException) { }
        catch (Exception ex) { AppSettingsStore.Log($"WebView2 복구 중 오류: {ex.Message}"); }
        finally { _isWebViewRebuilding = false; }
    }

    private void OnWebViewMessageReceived(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            if (root.ValueKind == JsonValueKind.String)
            {
                using var inner = JsonDocument.Parse(root.GetString() ?? "{}");
                ProcessCommand(inner.RootElement);
            }
            else ProcessCommand(root);
        }
        catch { }
    }

    private void PostToWeb(object payload)
    {
        if (_closing || IsDisposed || !_isWebViewReady) return;
        try { _webView?.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(payload)); } catch { }
    }

    private void RequestUiRefreshOnUiThread()
    {
        if (_isFormVisible && !_closing && !IsDisposed) SafeBeginInvoke(SendUIRefresh);
    }

    private bool TryWithWmiLock(int timeoutMs, Action action, CancellationToken ct = default)
    {
        bool acquired = false;
        try
        {
            if (ct.IsCancellationRequested) return false;
            if (ct.CanBeCanceled)
            {
                int remaining = Math.Max(0, timeoutMs);
                while (!acquired && remaining > 0 && !ct.IsCancellationRequested)
                {
                    int waitSlice = Math.Min(50, remaining);
                    Monitor.TryEnter(_wmiLock, waitSlice, ref acquired);
                    remaining -= waitSlice;
                }
            }
            else Monitor.TryEnter(_wmiLock, timeoutMs, ref acquired);

            if (!acquired || ct.IsCancellationRequested) return false;
            action();
            return true;
        }
        finally { if (acquired) Monitor.Exit(_wmiLock); }
    }

    private static string GetStringProp(JsonElement el, params string[] keys)
    {
        if (el.ValueKind != JsonValueKind.Object) return string.Empty;
        foreach (string k in keys)
            if (el.TryGetProperty(k, out var p) && p.ValueKind == JsonValueKind.String)
                return p.GetString() ?? string.Empty;
        return string.Empty;
    }

    private static int GetIntProp(JsonElement el, string key, int fallback) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(key, out var p) && p.TryGetInt32(out int v) ? v : fallback;

    private static bool GetBoolProp(JsonElement el, string key, bool fallback) =>
        el.ValueKind == JsonValueKind.Object && el.TryGetProperty(key, out var p) && p.ValueKind is JsonValueKind.True or JsonValueKind.False
            ? p.GetBoolean() : fallback;

    private static string PayloadString(JsonElement root) => GetStringProp(root, "payload");
    private static string NormalizeCurveKind(string? kind) => string.Equals(kind, "quiet", StringComparison.OrdinalIgnoreCase) ? "quiet" : "cool";

    private static string NormalizePresetKey(string? raw) => (raw ?? "").Trim().ToLowerInvariant() switch
    {
        "efficient" or "eco" => "efficient",
        "performance" or "max" => "performance",
        _ => "balanced"
    };

    private static string GetPresetDisplayLabel(string key) => NormalizePresetKey(key) switch
    {
        "efficient" => "ECO",
        "performance" => "MAX",
        _ => "BALANCED"
    };

    private object[] BuildRunningProcessPayloadArray() =>
        _pCoreAffinity.GetRunningProcessSnapshots()
            .Select(s => (object)new { name = s.Name, pid = s.Pid, count = s.Count, running = true, coreType = string.IsNullOrWhiteSpace(s.CoreType) ? "All" : s.CoreType, mode = s.Mode })
            .ToArray();

    private object[] BuildConfiguredRulesPayloadArray() =>
        _pCoreAffinity.GetConfiguredRules()
            .Where(r => r.Mode != CoreAssignmentMode.All)
            .Select(r => (object)new { processName = r.ProcessName + ".exe", mode = PCoreAffinityService.ToWireMode(r.Mode) })
            .ToArray();

    private void PostPCoreModalState()
    {
        _pCoreAffinity.EnforceNow();
        var runningProcesses = BuildRunningProcessPayloadArray();
        var rules = BuildConfiguredRulesPayloadArray();
        PostToWeb(new
        {
            cmd = "OPEN_PCORE_MODAL",
            runningProcesses,
            processes = runningProcesses,
            rules,
            pCoreCount = _pCoreAffinity.PCoreCount,
            eCoreCount = _pCoreAffinity.ECoreCount,
            totalLogicalCores = _pCoreAffinity.TotalLogicalCores,
            topologyLabel = _pCoreAffinity.TopologyLabel,
            activePids = _pCoreAffinity.ActiveAppliedPids
        });
    }

    private void ProcessCommand(JsonElement root)
    {
        switch (GetStringProp(root, "cmd"))
        {
            case "RESIZE_WINDOW": HandleResizeWindowRequest(root); break;
            case "DRAG_WINDOW": DragWindow(Handle); break;
            case "CLOSE_WINDOW": if (!_isPinnedOpen) Hide(); break;
            case "TOGGLE_HUD": ToggleOverlay(ref _hud, () => new FormGameHud(this, _isDarkTheme)); break;
            case "TOGGLE_MEDIA_HUD": ToggleOverlay(ref _mediaHud, () => new FormMediaHud(_isDarkTheme)); break;
            case "SET_PIN_STATE":
                _isPinnedOpen = root.TryGetProperty("payload", out var pinPayload) && pinPayload.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? pinPayload.GetBoolean() : GetBoolProp(root, "pinned", !_isPinnedOpen);
                TopMost = _isPinnedOpen;
                SendUIRefresh();
                break;
            case "SET_THEME":
                _isDarkTheme = GetBoolProp(root, "isDark", false);
                if (_webView is { IsDisposed: false })
                    _webView.DefaultBackgroundColor = _isDarkTheme ? Color.FromArgb(18, 20, 28) : Color.FromArgb(246, 247, 251);
                _hud?.SetDarkTheme(_isDarkTheme);
                _mediaHud?.SetDarkTheme(_isDarkTheme);
                _presetToast?.SetDarkTheme(_isDarkTheme);
                break;
            case "CHECK_UPDATE": TriggerGitHubUpdateCheck(); break;
            case "OPEN_UPDATE_URL":
                string targetUrl = PayloadString(root);
                if (!targetUrl.StartsWith("https://github.com/nlasdnfkl2/OmenMax16_plus", StringComparison.OrdinalIgnoreCase))
                    targetUrl = "https://github.com/nlasdnfkl2/OmenMax16_plus/releases";
                GitHubUpdateService.OpenReleasePage(targetUrl);
                break;
            case "GET_PCORE_STATUS": PostPCoreModalState(); break;
            case "REMOVE_PCORE_PROCESS":
            case "DELETE_PCORE_PROCESS":
                string removeProcName = "";
                if (root.TryGetProperty("payload", out var remProp))
                {
                    removeProcName = remProp.ValueKind == JsonValueKind.Object
                        ? GetStringProp(remProp, "processName", "name", "process")
                        : (remProp.GetString() ?? "");
                }
                if (string.IsNullOrEmpty(removeProcName)) removeProcName = GetStringProp(root, "processName", "name", "process");
                if (!string.IsNullOrWhiteSpace(PCoreAffinityService.NormalizeProcessName(removeProcName)))
                {
                    _pCoreAffinity.RemoveProcessRule(removeProcName);
                    PersistSettings();
                    PostPCoreModalState();
                    SendUIRefresh();
                }
                break;
            case "SET_PROCESS_AFFINITY":
                string procName = "", wireMode = "all";
                if (root.TryGetProperty("payload", out var affProp))
                {
                    if (affProp.ValueKind == JsonValueKind.Object)
                    {
                        procName = GetStringProp(affProp, "processName", "name", "process");
                        string m = GetStringProp(affProp, "mode");
                        if (!string.IsNullOrEmpty(m)) wireMode = m;
                    }
                    else if (affProp.ValueKind == JsonValueKind.String) procName = affProp.GetString() ?? "";
                }
                if (string.IsNullOrEmpty(procName)) procName = GetStringProp(root, "processName", "name", "process");
                if (_pCoreAffinity.SetProcessMode(procName, wireMode))
                {
                    PersistSettings();
                    PostPCoreModalState();
                    SendUIRefresh();
                }
                break;
            case "SET_PCORE_PROCESSES":
                if (root.TryGetProperty("payload", out var pcProp) && pcProp.ValueKind == JsonValueKind.Object
                    && pcProp.TryGetProperty("processes", out var arrProp) && arrProp.ValueKind == JsonValueKind.Array)
                {
                    var nextRules = new List<ProcessRuleEntry>();
                    foreach (var item in arrProp.EnumerateArray())
                    {
                        string rawName = item.ValueKind == JsonValueKind.String ? (item.GetString() ?? "") : GetStringProp(item, "processName", "name");
                        string rawMode = item.ValueKind == JsonValueKind.String ? "p" : GetStringProp(item, "mode");
                        string norm = PCoreAffinityService.NormalizeProcessName(rawName);
                        var parsedMode = PCoreAffinityService.ParseWireMode(string.IsNullOrEmpty(rawMode) ? "p" : rawMode);
                        if (!string.IsNullOrEmpty(norm) && parsedMode != CoreAssignmentMode.All)
                            nextRules.Add(new ProcessRuleEntry(norm, parsedMode));
                    }
                    _pCoreAffinity.SetProcessRules(nextRules);
                    _pCoreAffinity.EnforceNow();
                    PersistSettings();
                    PostPCoreModalState();
                    SendUIRefresh();
                }
                break;
            case "SAVE_INITIAL_SETUP":
                if (root.TryGetProperty("payload", out var setupProp) && setupProp.ValueKind == JsonValueKind.Object)
                {
                    ApplyCpuInputs(setupProp, "tppAutoBalance");
                    _tpp250AutoBalance = GetBoolProp(setupProp, "tppAutoBalance", GetBoolProp(setupProp, "tpp250AutoBalance", _tpp250AutoBalance));
                    string presetName = GetStringProp(setupProp, "presetName");
                    if (string.IsNullOrEmpty(presetName)) presetName = "균형 게임";
                    bool gpuCtgp = GetBoolProp(setupProp, "gpuCtgp", _gpuCtgp);
                    bool gpuDb = GetBoolProp(setupProp, "gpuDynamicBoost", _gpuDynamicBoost);
                    _isInitialSetupRequired = false;

                    lock (_settingsLock) { _settings.InitialSetupCompleted = true; _settings.InitialPresetName = presetName; }
                    FirstRunSetupService.MarkSetupCompleted(presetName);
                    UpdateActivePresetSlot(gpuCtgpOverride: gpuCtgp, gpuDbOverride: gpuDb);
                    PersistSettings();
                    ApplyCpuTuningAsync(gpuHeavy: false);
                    if (_gpuPresent) HandleSetGpuPower(gpuCtgp, gpuDb, _gpuDState);
                    SendUIRefresh();
                }
                break;
            case "OPEN_CPU_POWER":
            case "OPEN_CPU_UV":
                PostToWeb(new
                {
                    cmd = "OPEN_CPU_POWER_MODAL",
                    cpuVendor = _platform.PlatformKey,
                    activePreset = _activePresetKey,
                    activePresetLabel = GetPresetDisplayLabel(_activePresetKey),
                    pl1 = _cpuPl1Watts,
                    pl2 = _cpuPl2Watts,
                    tau = _cpuTauSeconds,
                    amdUvOffset = _amdUvOffset,
                    tpp250AutoBalance = _tpp250AutoBalance,
                    tppCpuWatts = _tppCpuSimultaneousWatts,
                    cpuMinWatts = _platform.CpuProfile.MinWatts,
                    cpuMaxPl1Watts = _platform.CpuProfile.MaxPl1Watts,
                    cpuMaxPl2Watts = _platform.CpuProfile.MaxPl2Watts,
                    tppCpuMinWatts = _platform.CpuProfile.TppCpuMinWatts,
                    tppCpuMaxWatts = _platform.EffectiveTppCpuMaxWatts,
                    maxTppWatts = _platform.MaxTppWatts,
                    status = _lastCpuTuningStatus
                });
                break;
            case "SAVE_CPU_POWER":
            case "SAVE_CPU_UV":
                if (root.TryGetProperty("payload", out var cpuProp) && cpuProp.ValueKind == JsonValueKind.Object)
                {
                    ApplyCpuInputs(cpuProp, "tpp250AutoBalance");
                    UpdateActivePresetSlot();
                    PersistSettings();
                    SendUIRefresh();
                    ApplyCpuTuningAsync(IsGpuHeavyNow());
                }
                break;
            case "SET_POWER": SelectHardwarePreset(PayloadString(root)); break;
            case "SET_FAN_MODE":
                switch (PayloadString(root).ToLowerInvariant())
                {
                    case "auto": ApplyPreset(HpOmenFanPreset.Auto); break;
                    case "quiet": ApplyPreset(HpOmenFanPreset.Quiet); break;
                    case "cool":
                    case "custom": ApplyPreset(HpOmenFanPreset.Performance); break;
                }
                break;
            case "OPEN_FAN_CURVE": OpenFanCurve(NormalizeCurveKind(PayloadString(root)), false); break;
            case "GET_DEFAULT_CURVE": OpenFanCurve(NormalizeCurveKind(PayloadString(root)), true); break;
            case "OPEN_QUIET_CURVE": OpenFanCurve("quiet", false); break;
            case "OPEN_COOL_CURVE":
            case "OPEN_CUSTOM_CURVE": OpenFanCurve("cool", false); break;
            case "SAVE_FAN_CURVE": SaveFanCurve(root, null); break;
            case "SAVE_QUIET_CURVE": SaveFanCurve(root, "quiet"); break;
            case "SAVE_COOL_CURVE":
            case "SAVE_CUSTOM_CURVE": SaveFanCurve(root, "cool"); break;
            case "TOGGLE_REFRESH_RATE": ApplyDisplayRefreshRate(GetCurrentDisplayRefreshRate() == 60 ? 240u : 60u); SendUIRefresh(); break;
            case "TOGGLE_BATTERY_LOCK": ToggleHpBatteryHealthManager(); break;
            case "SET_GPU_POWER":
                if (root.TryGetProperty("payload", out var gpProp) && gpProp.ValueKind == JsonValueKind.Object)
                    HandleSetGpuPower(GetBoolProp(gpProp, "ctgp", false), GetBoolProp(gpProp, "ppab", false), GetIntProp(gpProp, "dstate", 1));
                break;
            case "SET_GPU_CLOCK_CAP":
                if (root.TryGetProperty("payload", out var capProp) && capProp.ValueKind == JsonValueKind.Number && capProp.TryGetInt32(out int cap))
                    HandleSetGpuClockCap(cap > 0 ? Math.Clamp(cap, 1200, 2800) : null);
                break;
            case "SET_GPU_MODE":
                if (root.TryGetProperty("payload", out var gpuProp) && gpuProp.TryGetInt32(out int watts)) HandleSetGpuMode(watts);
                break;
            case "SET_GPU_DYNAMIC_BOOST":
                if (root.TryGetProperty("payload", out var boostProp) && boostProp.ValueKind is JsonValueKind.True or JsonValueKind.False)
                    HandleSetGpuPower(_gpuCtgp, boostProp.GetBoolean(), _gpuDState);
                break;
        }
    }

    private bool IsGpuHeavyNow()
    {
        lock (_stateLock)
        {
            float thresholdW = _platform.IsAmd ? 45f : 55f;
            return _gpuActive && ((_lastGpu.PowerWatts ?? 0f) >= thresholdW || (_lastGpu.UsagePercent ?? 0f) >= 40f);
        }
    }

    private void ApplyCpuInputs(JsonElement prop, string tppBoolKey)
    {
        var prof = _platform.CpuProfile;
        _cpuPl1Watts = Math.Clamp(GetIntProp(prop, "pl1", _cpuPl1Watts), prof.MinWatts, prof.MaxPl1Watts);
        _cpuPl2Watts = Math.Clamp(Math.Max(GetIntProp(prop, "pl2", _cpuPl2Watts), _cpuPl1Watts), prof.MinWatts, prof.MaxPl2Watts);
        _cpuTauSeconds = Math.Clamp(GetIntProp(prop, "tau", _cpuTauSeconds), 1, 56);
        _amdUvOffset = Math.Clamp(GetIntProp(prop, "amdUvOffset", _amdUvOffset), AppSettings.MinAmdUvOffset, AppSettings.MaxAmdUvOffset);
        _tpp250AutoBalance = GetBoolProp(prop, tppBoolKey, _tpp250AutoBalance);
        _tppCpuSimultaneousWatts = Math.Clamp(GetIntProp(prop, "tppCpuWatts", _tppCpuSimultaneousWatts), prof.TppCpuMinWatts, _platform.EffectiveTppCpuMaxWatts);
    }

    private void ApplyCpuTuningSync(bool gpuHeavy)
    {
        if (_platform.IsAmd)
        {
            AmdCpuTuningService.ApplyPowerLimits(_cpuPl1Watts, _cpuPl2Watts, gpuHeavy, _tpp250AutoBalance, _tppCpuSimultaneousWatts, _amdUvOffset);
            _lastCpuTuningStatus = AmdCpuTuningService.StatusMessage;
        }
        else
        {
            IntelCpuTuningService.ApplyTuning(_cpuPl1Watts, _cpuPl2Watts, _cpuTauSeconds, gpuHeavy, _tpp250AutoBalance, _tppCpuSimultaneousWatts);
            _lastCpuTuningStatus = IntelCpuTuningService.StatusMessage;
        }
        _lastCpuTuneReapplyUtc = DateTime.UtcNow;
    }

    private void ApplyCpuTuningAsync(bool gpuHeavy) => _ = Task.Run(() => { ApplyCpuTuningSync(gpuHeavy); RequestUiRefreshOnUiThread(); });

    private static void ToggleOverlay<T>(ref T? form, Func<T> factory) where T : Form
    {
        if (form is null || form.IsDisposed) { form = factory(); form.Show(); }
        else { form.Close(); form = null; }
    }

    internal HudSnapshot GetHudSnapshot() => BuildSnapshot();

    private HudSnapshot BuildSnapshot()
    {
        CpuStatus snapCpu; GpuStatus snapGpu; BatteryStatus snapBattery; bool snapGpuActive; HpOmenFanReadings? snapFan; string snapPresetKey;
        lock (_stateLock)
        {
            (snapCpu, snapGpu, snapBattery, snapGpuActive, snapFan, snapPresetKey) =
                (_lastCpu, _lastGpu, _lastBattery, _gpuActive, _lastFan, _activePresetKey);
        }

        int? cpuFanPct = snapFan?.CpuLevel, gpuFanPct = snapFan?.GpuLevel;
        bool cpuMeasured = snapFan?.CpuRpm is >= 0 and <= 20000;
        bool gpuMeasured = snapFan?.GpuRpm is >= 0 and <= 20000;
        int? cpuRpmOutput = cpuMeasured ? snapFan!.CpuRpm : (FanRpmEstimator.CalculateRpmFromRawLevel(snapFan?.RawNotebookFanLevel) ?? FanRpmEstimator.CalculateRpm(cpuFanPct));
        int? gpuRpmOutput = gpuMeasured ? snapFan!.GpuRpm : (FanRpmEstimator.CalculateRpmFromRawLevel(snapFan?.RawNotebookFanLevelGpu) ?? FanRpmEstimator.CalculateRpm(gpuFanPct));

        int currentGpuWatts; string currentGpuStatus;
        lock (_gpuLimitLock) { currentGpuWatts = _gpuModeWatts; currentGpuStatus = _gpuModeStatus; }

        if (_gpuPresent && !snapGpuActive && (DateTime.UtcNow - _lastGpuEnabledCheckUtc).TotalSeconds >= 10)
        {
            _lastGpuEnabledCheckUtc = DateTime.UtcNow;
            _gpuEnabled = GpuPowerEnforcer.IsGpuEnabled();
        }
        else if (snapGpuActive) _gpuEnabled = true;

        return new HudSnapshot(
            snapCpu.UsagePercent ?? 0, FpsMonitorService.CurrentFps, snapCpu.TemperatureCelsius ?? 0,
            (snapCpu.ClockMHz ?? 0) / 1000f, snapCpu.PowerWatts ?? 0, snapCpu.VoltageVolts,
            snapGpuActive, snapGpuActive ? snapGpu.UsagePercent ?? 0 : 0, snapGpuActive ? snapGpu.TemperatureCelsius ?? 0 : 0,
            snapGpuActive ? (snapGpu.CoreClockMHz ?? 0) / 1000f : 0, snapGpuActive ? snapGpu.PowerWatts ?? 0 : 0,
            cpuRpmOutput, gpuRpmOutput, !cpuMeasured && cpuRpmOutput.HasValue, !gpuMeasured && gpuRpmOutput.HasValue,
            cpuFanPct, gpuFanPct, Math.Clamp(snapBattery.ChargePercent ?? 0, 0, 100),
            ReadBatteryWatts(snapBattery) ?? 0f, snapBattery.IsCharging, GetPresetDisplayLabel(snapPresetKey), GetCurrentDisplayRefreshRate(),
            _gpuPresent, _gpuEnabled, currentGpuStatus, currentGpuWatts);
    }

    private void HandleSetGpuMode(int watts)
    {
        UpdateActivePresetSlot(gpuEnabledOverride: watts >= 0);
        PersistSettings();

        _ = Task.Run(async () =>
        {
            try
            {
                if (_closing || _monitoringCts.IsCancellationRequested) return;
                if (watts < 0)
                {
                    if (GpuPowerEnforcer.SetDiscreteGpuState(false, out _)) _gpuEnabled = false;
                    _lastGpuEnabledCheckUtc = DateTime.UtcNow;
                    lock (_gpuLimitLock) { _gpuModeWatts = -1; _gpuModeStatus = "GPU 비활성화됨 (OFF)"; }
                    RequestUiRefreshOnUiThread();
                    return;
                }

                if (!_gpuEnabled && !GpuPowerEnforcer.IsGpuEnabled())
                {
                    lock (_gpuLimitLock) { _gpuModeStatus = "GPU 재활성화 중..."; }
                    RequestUiRefreshOnUiThread();
                    if (GpuPowerEnforcer.SetDiscreteGpuState(true, out _)) _gpuEnabled = true;
                    _lastGpuEnabledCheckUtc = DateTime.UtcNow;
                    await Task.Delay(1500, _monitoringCts.Token);
                }

                lock (_gpuLimitLock) { _gpuModeWatts = watts; _gpuModeStatus = _gpuActive ? "명령 준비 중" : "GPU 대기 중 · 활성화 시 적용됨"; }
                QueueGpuLimitIfAwake();
                RequestUiRefreshOnUiThread();
            }
            catch (OperationCanceledException) { }
        });
    }

    private void HandleSetGpuClockCap(int? mhz)
    {
        lock (_gpuLimitLock)
        {
            _gpuClockCapMhz = mhz;
            if (mhz is null) _gpuClockCapAppliedMhz = null;
            if (_gpuModeWatts < 0) _gpuModeWatts = _platform.CalculateGpuTargetWatts(_gpuCtgp, _gpuDynamicBoost);
            _clockCapFailCount = 0;
            _gpuModeStatus = "적용 중...";
        }
        UpdateActivePresetSlot(gpuClockCapOverride: mhz ?? 0);
        PersistSettings();
        RequestUiRefreshOnUiThread();

        _ = Task.Run(() =>
        {
            if (_closing || _monitoringCts.IsCancellationRequested) return;
            bool ok = _powerLimitService.SetGpuClockCap(mhz, out string msg);
            lock (_gpuLimitLock)
            {
                if (ok) { _gpuClockCapAppliedMhz = mhz; _gpuModeStatus = $"{msg} (적용 완료)"; }
                else { _gpuModeStatus = $"적용 실패: {msg}"; }
            }
            RequestUiRefreshOnUiThread();
        });
    }

    private static void SyncAffinityRulesToSettings(AppSettings target, IReadOnlyList<ProcessRuleEntry> rules)
    {
        target.ApplyFromServiceRules(rules.Where(r => r.Mode != CoreAssignmentMode.All && !string.IsNullOrWhiteSpace(r.ProcessName)).ToList());
        if (LegacyPCoreListProp?.GetValue(target) is IList<string> legacyList) legacyList.Clear();
    }

    private static string PowerPresetsFilePath => Path.Combine(CurveDir, "power-presets.json");

    private HardwarePresetConfig CreateDefaultPresetConfig(string key, AppSettings? legacySeed = null)
    {
        var prof = _platform.CpuProfile;
        string norm = NormalizePresetKey(key);

        if (norm == "efficient")
        {
            int ecoPl1 = Math.Clamp(_platform.IsAmd ? 25 : 45, prof.MinWatts, prof.MaxPl1Watts);
            int ecoPl2 = Math.Clamp(_platform.IsAmd ? 35 : 65, ecoPl1, prof.MaxPl2Watts);
            int ecoTpp = Math.Clamp(_platform.IsAmd ? 40 : 75, prof.TppCpuMinWatts, _platform.EffectiveTppCpuMaxWatts);
            return new HardwarePresetConfig
            {
                CpuPl1Watts = ecoPl1,
                CpuPl2Watts = ecoPl2,
                CpuTauSeconds = 16,
                AmdUvOffset = legacySeed?.AmdUvOffset ?? 0,
                TppAutoBalance = false,
                TppCpuWatts = ecoTpp,
                GpuCtgp = false,
                GpuDynamicBoost = false,
                GpuClockCapMhz = 1850,
                GpuEnabled = true
            };
        }

        if (norm == "performance")
        {
            int maxPl1 = Math.Clamp(_platform.IsAmd ? prof.MaxPl1Watts : Math.Min(135, prof.MaxPl1Watts), prof.MinWatts, prof.MaxPl1Watts);
            int maxPl2 = Math.Clamp(prof.MaxPl2Watts, maxPl1, prof.MaxPl2Watts);
            return new HardwarePresetConfig
            {
                CpuPl1Watts = maxPl1,
                CpuPl2Watts = maxPl2,
                CpuTauSeconds = 56,
                AmdUvOffset = legacySeed?.AmdUvOffset ?? 0,
                TppAutoBalance = true,
                TppCpuWatts = _platform.EffectiveTppCpuMaxWatts,
                GpuCtgp = true,
                GpuDynamicBoost = true,
                GpuClockCapMhz = 0,
                GpuEnabled = true
            };
        }

        int balPl1 = Math.Clamp(legacySeed?.CpuPl1Watts ?? prof.DefaultPl1Watts, prof.MinWatts, prof.MaxPl1Watts);
        int balPl2 = Math.Clamp(legacySeed?.CpuPl2Watts ?? prof.DefaultPl2Watts, balPl1, prof.MaxPl2Watts);
        int balTpp = Math.Clamp(legacySeed?.TppCpuSimultaneousWatts ?? prof.DefaultTppCpuWatts, prof.TppCpuMinWatts, _platform.EffectiveTppCpuMaxWatts);
        return new HardwarePresetConfig
        {
            CpuPl1Watts = balPl1,
            CpuPl2Watts = balPl2,
            CpuTauSeconds = Math.Clamp(legacySeed?.CpuTauSeconds ?? prof.DefaultTauSeconds, 1, 56),
            AmdUvOffset = Math.Clamp(legacySeed?.AmdUvOffset ?? 0, AppSettings.MinAmdUvOffset, AppSettings.MaxAmdUvOffset),
            TppAutoBalance = legacySeed?.Tpp250AutoBalance ?? true,
            TppCpuWatts = balTpp,
            GpuCtgp = legacySeed?.GpuCtgpEnabled ?? true,
            GpuDynamicBoost = legacySeed?.GpuDynamicBoostEnabled ?? true,
            GpuClockCapMhz = Math.Max(0, legacySeed?.GpuClockCapMhz ?? 0),
            GpuEnabled = true
        };
    }

    private void NormalizePresetConfig(HardwarePresetConfig cfg, string fallbackKey)
    {
        var def = CreateDefaultPresetConfig(fallbackKey);
        var prof = _platform.CpuProfile;
        if (cfg.CpuPl1Watts <= 0 && cfg.CpuPl2Watts <= 0)
        {
            cfg.CpuPl1Watts = def.CpuPl1Watts; cfg.CpuPl2Watts = def.CpuPl2Watts; cfg.CpuTauSeconds = def.CpuTauSeconds;
            cfg.AmdUvOffset = def.AmdUvOffset; cfg.TppAutoBalance = def.TppAutoBalance; cfg.TppCpuWatts = def.TppCpuWatts;
            cfg.GpuCtgp = def.GpuCtgp; cfg.GpuDynamicBoost = def.GpuDynamicBoost; cfg.GpuClockCapMhz = def.GpuClockCapMhz;
            cfg.GpuEnabled = def.GpuEnabled;
            return;
        }
        cfg.CpuPl1Watts = Math.Clamp(cfg.CpuPl1Watts, prof.MinWatts, prof.MaxPl1Watts);
        cfg.CpuPl2Watts = Math.Clamp(Math.Max(cfg.CpuPl2Watts, cfg.CpuPl1Watts), cfg.CpuPl1Watts, prof.MaxPl2Watts);
        cfg.CpuTauSeconds = Math.Clamp(cfg.CpuTauSeconds > 0 ? cfg.CpuTauSeconds : def.CpuTauSeconds, 1, 56);
        cfg.AmdUvOffset = Math.Clamp(cfg.AmdUvOffset, AppSettings.MinAmdUvOffset, AppSettings.MaxAmdUvOffset);
        cfg.TppCpuWatts = Math.Clamp(cfg.TppCpuWatts > 0 ? cfg.TppCpuWatts : def.TppCpuWatts, prof.TppCpuMinWatts, _platform.EffectiveTppCpuMaxWatts);
        cfg.GpuClockCapMhz = cfg.GpuClockCapMhz > 0 ? Math.Clamp(cfg.GpuClockCapMhz, 1200, 2800) : 0;
    }

    private HardwarePresetConfig GetPresetSlotUnsafe(string key) => NormalizePresetKey(key) switch
    {
        "efficient" => _powerPresets.Eco,
        "performance" => _powerPresets.Max,
        _ => _powerPresets.Balanced
    };

    private void LoadOrInitPowerPresets(AppSettings legacySeed)
    {
        PowerPresetsFile? loaded = null;
        try { if (File.Exists(PowerPresetsFilePath)) loaded = JsonSerializer.Deserialize<PowerPresetsFile>(File.ReadAllText(PowerPresetsFilePath, Encoding.UTF8)); }
        catch (Exception ex) { AppSettingsStore.Log($"power-presets.json 로드 실패: {ex.Message}"); }

        lock (_presetLock)
        {
            if (loaded == null)
            {
                _powerPresets = new PowerPresetsFile
                {
                    ActivePreset = "balanced",
                    Eco = CreateDefaultPresetConfig("efficient", legacySeed),
                    Balanced = CreateDefaultPresetConfig("balanced", legacySeed),
                    Max = CreateDefaultPresetConfig("performance", legacySeed)
                };
            }
            else
            {
                _powerPresets = loaded;
                _powerPresets.ActivePreset = NormalizePresetKey(_powerPresets.ActivePreset);
                _powerPresets.Eco ??= CreateDefaultPresetConfig("efficient", legacySeed);
                _powerPresets.Balanced ??= CreateDefaultPresetConfig("balanced", legacySeed);
                _powerPresets.Max ??= CreateDefaultPresetConfig("performance", legacySeed);
                NormalizePresetConfig(_powerPresets.Eco, "efficient");
                NormalizePresetConfig(_powerPresets.Balanced, "balanced");
                NormalizePresetConfig(_powerPresets.Max, "performance");
            }
            _activePresetKey = _powerPresets.ActivePreset;
        }
        SavePowerPresets();
    }

    private void SavePowerPresets()
    {
        try
        {
            string json;
            lock (_presetLock) { _powerPresets.ActivePreset = _activePresetKey; json = JsonSerializer.Serialize(_powerPresets, new JsonSerializerOptions { WriteIndented = true }); }
            Directory.CreateDirectory(CurveDir);
            string temp = PowerPresetsFilePath + ".tmp";
            try { File.WriteAllText(temp, json, Encoding.UTF8); File.Move(temp, PowerPresetsFilePath, true); }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        catch (Exception ex) { AppSettingsStore.Log($"power-presets.json 저장 실패: {ex.Message}"); }
    }

    private void UpdateActivePresetSlot(bool? gpuCtgpOverride = null, bool? gpuDbOverride = null, int? gpuClockCapOverride = null, bool? gpuEnabledOverride = null)
    {
        lock (_presetLock)
        {
            var slot = GetPresetSlotUnsafe(_activePresetKey);
            slot.CpuPl1Watts = _cpuPl1Watts; slot.CpuPl2Watts = _cpuPl2Watts; slot.CpuTauSeconds = _cpuTauSeconds;
            slot.AmdUvOffset = _amdUvOffset; slot.TppAutoBalance = _tpp250AutoBalance; slot.TppCpuWatts = _tppCpuSimultaneousWatts;
            slot.GpuCtgp = gpuCtgpOverride ?? _gpuCtgp; slot.GpuDynamicBoost = gpuDbOverride ?? _gpuDynamicBoost;
            slot.GpuClockCapMhz = gpuClockCapOverride ?? (_gpuClockCapMhz ?? 0);
            slot.GpuEnabled = gpuEnabledOverride ?? (_gpuModeWatts >= 0);
        }
        SavePowerPresets();
    }

    private void SelectHardwarePreset(string rawKey)
    {
        string targetKey = NormalizePresetKey(rawKey);
        HardwarePresetConfig target;
        lock (_presetLock)
        {
            _activePresetKey = targetKey;
            _powerPresets.ActivePreset = targetKey;
            var src = GetPresetSlotUnsafe(targetKey);
            target = new HardwarePresetConfig
            {
                CpuPl1Watts = src.CpuPl1Watts,
                CpuPl2Watts = src.CpuPl2Watts,
                CpuTauSeconds = src.CpuTauSeconds,
                AmdUvOffset = src.AmdUvOffset,
                TppAutoBalance = src.TppAutoBalance,
                TppCpuWatts = src.TppCpuWatts,
                GpuCtgp = src.GpuCtgp,
                GpuDynamicBoost = src.GpuDynamicBoost,
                GpuClockCapMhz = src.GpuClockCapMhz,
                GpuEnabled = src.GpuEnabled
            };
        }

        lock (_stateLock)
        {
            _cpuPl1Watts = target.CpuPl1Watts; _cpuPl2Watts = target.CpuPl2Watts; _cpuTauSeconds = target.CpuTauSeconds;
            _amdUvOffset = target.AmdUvOffset; _tpp250AutoBalance = target.TppAutoBalance; _tppCpuSimultaneousWatts = target.TppCpuWatts;
        }

        int? nextCap = target.GpuClockCapMhz > 0 ? Math.Clamp(target.GpuClockCapMhz, 1200, 2800) : null;
        lock (_gpuLimitLock)
        {
            _gpuCtgp = target.GpuCtgp; _gpuDynamicBoost = target.GpuDynamicBoost; _gpuClockCapMhz = nextCap;
            if (nextCap is null) _gpuClockCapAppliedMhz = null;
            _clockCapFailCount = 0;
            _gpuModeWatts = target.GpuEnabled ? _platform.CalculateGpuTargetWatts(target.GpuCtgp, target.GpuDynamicBoost) : -1;
        }

        SavePowerPresets();
        PersistSettings();
        SendUIRefresh();

        ApplyCpuTuningAsync(IsGpuHeavyNow());
        SyncHpOmenPerformanceMode(targetKey);

        if (_gpuPresent)
        {
            if (!target.GpuEnabled) HandleSetGpuMode(-1);
            else { HandleSetGpuPower(target.GpuCtgp, target.GpuDynamicBoost, _gpuDState); HandleSetGpuClockCap(nextCap); }
        }
    }

    private void InitPersistedSettings()
    {
        bool settingsFileExists = File.Exists(Path.Combine(CurveDir, "settings.json"));
        AppSettings s = AppSettingsStore.Load();
        var loadedRules = s.ToServiceRules().Where(r => r.Mode != CoreAssignmentMode.All).ToList();
        bool hasSavedState = settingsFileExists || s.InitialSetupCompleted || s.LastActiveUtc != DateTime.MinValue;
        _isInitialSetupRequired = !s.InitialSetupCompleted && FirstRunSetupService.IsSetupRequired();

        s.Normalize();
        if (hasSavedState) SyncAffinityRulesToSettings(s, loadedRules);
        s.SessionActive = true;
        s.LastActiveUtc = DateTime.UtcNow;
        AppSettingsStore.Save(s);
        _settings = s;

        LoadOrInitPowerPresets(s);
        HardwarePresetConfig activeCfg;
        lock (_presetLock) { activeCfg = GetPresetSlotUnsafe(_activePresetKey); }

        _cpuPl1Watts = activeCfg.CpuPl1Watts; _cpuPl2Watts = activeCfg.CpuPl2Watts; _cpuTauSeconds = activeCfg.CpuTauSeconds;
        _amdUvOffset = activeCfg.AmdUvOffset; _tpp250AutoBalance = activeCfg.TppAutoBalance; _tppCpuSimultaneousWatts = activeCfg.TppCpuWatts;
        _gpuClockCapMhz = activeCfg.GpuClockCapMhz > 0 ? activeCfg.GpuClockCapMhz : null;
        _gpuCtgp = activeCfg.GpuCtgp; _gpuDynamicBoost = activeCfg.GpuDynamicBoost;
        _gpuModeWatts = activeCfg.GpuEnabled ? _platform.CalculateGpuTargetWatts(_gpuCtgp, _gpuDynamicBoost) : -1;

        ApplyCpuTuningSync(gpuHeavy: false);
        _sessionTimer = new System.Threading.Timer(_ => { if (!_closing) PersistSettings(); }, null, 30_000, 30_000);
    }

    private void PersistSettings(bool markCleanExit = false)
    {
        lock (_settingsLock)
        {
            _settings.CpuPl1Watts = _cpuPl1Watts; _settings.CpuPl2Watts = _cpuPl2Watts; _settings.CpuTauSeconds = _cpuTauSeconds;
            _settings.AmdUvOffset = _amdUvOffset; _settings.Tpp250AutoBalance = _tpp250AutoBalance; _settings.TppCpuSimultaneousWatts = _tppCpuSimultaneousWatts;
            _settings.GpuClockCapMhz = _gpuClockCapMhz ?? 0; _settings.GpuCtgpEnabled = _gpuCtgp; _settings.GpuDynamicBoostEnabled = _gpuDynamicBoost;
            _settings.LastActiveUtc = DateTime.UtcNow; _settings.SessionActive = !markCleanExit;
            _settings.Normalize();
            if (_pCoreAffinity != null) SyncAffinityRulesToSettings(_settings, _pCoreAffinity.GetConfiguredRules());
            AppSettingsStore.Save(_settings);
        }
        SavePowerPresets();
    }

    private void HandleSetGpuPower(bool ctgp, bool ppab, int dstate)
    {
        UpdateActivePresetSlot(gpuCtgpOverride: ctgp, gpuDbOverride: ppab);
        PersistSettings();

        _ = Task.Run(async () =>
        {
            try
            {
                if (_closing || _monitoringCts.IsCancellationRequested) return;
                if (!_gpuEnabled && !GpuPowerEnforcer.IsGpuEnabled())
                {
                    lock (_gpuLimitLock) { _gpuModeStatus = "GPU 재활성화 중..."; }
                    if (GpuPowerEnforcer.SetDiscreteGpuState(true, out _)) _gpuEnabled = true;
                    _lastGpuEnabledCheckUtc = DateTime.UtcNow;
                    await Task.Delay(1500, _monitoringCts.Token);
                }

                var requested = new GpuPowerMode(ctgp, ppab, (byte)Math.Clamp(dstate, 1, 4), 87);
                string status = "WMI 응답 지연 (GPU 전력 모드)";
                bool ok = false;
                try { TryWithWmiLock(4000, () => ok = _gpuPower.TrySet(requested, out _, out status), _monitoringCts.Token); }
                catch (Exception ex) { status = $"GPU 전력 모드 오류: {ex.Message}"; }

                lock (_gpuLimitLock)
                {
                    if (ok)
                    {
                        _gpuCtgp = requested.Ctgp; _gpuDynamicBoost = requested.Ppab; _gpuDState = requested.DState;
                        _gpuModeWatts = _platform.CalculateGpuTargetWatts(_gpuCtgp, _gpuDynamicBoost);
                    }
                    else if (_gpuModeWatts < 0) _gpuModeWatts = _platform.GpuProfile.BaseNoCtgpWatts;
                    _gpuModeStatus = status;
                }
                UpdateActivePresetSlot(gpuCtgpOverride: _gpuCtgp, gpuDbOverride: _gpuDynamicBoost);
                PersistSettings();
                RequestUiRefreshOnUiThread();
            }
            catch (OperationCanceledException) { }
        });
    }

    private void SyncEcFanStateCore()
    {
        if (!_fanSupported || _closing) return;

        bool isAutoMode;
        lock (_stateLock)
        {
            _lastFanApplyUtc = DateTime.MinValue;
            _lastFanKeepAliveUtc = DateTime.MinValue;
            isAutoMode = !_coolMode && !_quietMode;
        }

        if (isAutoMode)
        {
            if (_fanController.TrySetAuto(out string autoErr))
            {
                lock (_stateLock)
                {
                    _lastCpuFanRequest = null;
                    _lastGpuFanRequest = null;
                    _fanOverrideApplied = false;
                    if (_fanError.StartsWith("팬 ") || _fanError.StartsWith("AUTO") || _fanError.StartsWith("WMI AUTO"))
                        _fanError = "";
                }
            }
            else if (!string.IsNullOrEmpty(autoErr))
            {
                lock (_stateLock) { _fanError = $"AUTO 팬 전환 실패: {autoErr}"; }
            }

            _lastEcUnlockPulseUtc = DateTime.UtcNow;
            ApplyBiosThermalPolicyCore();
            return;
        }

        CpuStatus snapCpu; GpuStatus snapGpu;
        lock (_stateLock) { (snapCpu, snapGpu) = (_lastCpu, _lastGpu); }
        if (!snapCpu.TemperatureCelsius.HasValue && !snapGpu.TemperatureCelsius.HasValue) snapCpu = new CpuStatus { TemperatureCelsius = 45f };

        string err = ""; HpOmenFanReadings? readings = null;
        ReapplyFanControlIfNeeded(snapCpu, snapGpu, ref err, ref readings);
        lock (_stateLock)
        {
            if (readings != null) _lastFan = readings;
            if (!string.IsNullOrEmpty(err)) _fanError = err;
            else if (_fanError.StartsWith("AUTO") || _fanError.StartsWith("WMI AUTO")) _fanError = "";
        }
        _lastEcUnlockPulseUtc = DateTime.UtcNow;
        ApplyBiosThermalPolicyCore();
    }

    private async Task HardwareMonitoringLoop(CancellationToken ct)
    {
        try { _hwMonitor ??= new HardwareCombinedMonitoringService(); _battery ??= new BatteryMonitoringService(); }
        catch (Exception ex) { Debug.WriteLine($"센서 초기화 실패: {ex}"); }

        try { if (_battery != null) { var initBat = _battery.ReadStatus(); lock (_stateLock) { _lastBattery = initBat; } } } catch { }

        try
        {
            if (ct.IsCancellationRequested) return;
            if (_gpuModeWatts < 0 && _gpuPresent && _gpuEnabled)
            {
                if (GpuPowerEnforcer.SetDiscreteGpuState(false, out _)) _gpuEnabled = false;
                _lastGpuEnabledCheckUtc = DateTime.UtcNow;
                lock (_gpuLimitLock) { _gpuModeStatus = "GPU 비활성화됨 (OFF)"; }
            }
            else if (_gpuPower.TryGet(out GpuPowerMode cur, out _))
            {
                var desiredMode = new GpuPowerMode(_gpuCtgp, _gpuDynamicBoost, 1, 87);
                if (cur.Ctgp != desiredMode.Ctgp || cur.Ppab != desiredMode.Ppab)
                {
                    _ = _gpuPower.TrySet(desiredMode, out var rb, out _);
                    if (rb.HasValue) cur = rb.Value;
                }
                lock (_gpuLimitLock)
                {
                    _gpuCtgp = cur.Ctgp; _gpuDynamicBoost = cur.Ppab; _gpuDState = cur.DState;
                    _gpuModeWatts = _platform.CalculateGpuTargetWatts(_gpuCtgp, _gpuDynamicBoost);
                }
            }
        }
        catch { }

        PerformHardwarePolling(ct);
        if (!_initialEcFanSynced && _fanSupported && !ct.IsCancellationRequested && !_closing && TryWithWmiLock(3000, SyncEcFanStateCore, ct))
            _initialEcFanSynced = true;

        while (!ct.IsCancellationRequested && !_closing)
        {
            try
            {
                PerformHardwarePolling(ct);
                if (ct.IsCancellationRequested || _closing) break;

                float cpuW, cpuUsage, cpuTemp, gpuW, gpuUsage; bool isGpuActive, isAcOnline; int? measuredPl1; string curPresetKey;
                lock (_stateLock)
                {
                    (cpuW, cpuUsage, cpuTemp, isGpuActive, gpuW, gpuUsage, measuredPl1, isAcOnline, curPresetKey) =
                        (_lastCpu.PowerWatts ?? 0f, _lastCpu.UsagePercent ?? 0f, _lastCpu.TemperatureCelsius ?? 0f,
                         _gpuActive, _lastGpu.PowerWatts ?? 0f, _lastGpu.UsagePercent ?? 0f,
                         (int?)_lastCpu.Pl1LimitWatts, _lastBattery.IsAcConnected, _activePresetKey);
                }

                bool peciClamped = isAcOnline && curPresetKey != "efficient" && _cpuPl1Watts >= 55
                    && cpuUsage >= 65f && cpuW is >= 15f and <= 42f && cpuTemp < 85f && (!isGpuActive || gpuW < 25f);
                _autoModeLowPowerSamples = peciClamped ? _autoModeLowPowerSamples + 1 : 0;

                bool pl1ResetByEc = (measuredPl1 is > 0 and < 45 && _cpuPl1Watts >= 45)
                    || (_autoModeLowPowerSamples >= 3 && (DateTime.UtcNow - _lastEcUnlockPulseUtc).TotalSeconds >= 10);

                if (pl1ResetByEc)
                {
                    bool isAutoNow;
                    lock (_stateLock) { isAutoNow = !_coolMode && !_quietMode; }
                    if (!isAutoNow && _fanSupported)
                        TryWithWmiLock(1200, SyncEcFanStateCore, ct);
                    else
                        TryWithWmiLock(500, () => ApplyBiosThermalPolicyCore(), ct);

                    // 팬은 시스템에 맡기되 CPU/전력 제한은 즉시 재적용
                    ApplyCpuTuningSync(IsGpuHeavyNow());
                }
                else
                {
                    if ((DateTime.UtcNow - _lastBiosThermalKeepAliveUtc).TotalSeconds >= 25)
                        TryWithWmiLock(500, () => ApplyBiosThermalPolicyCore(), ct);
                    if ((DateTime.UtcNow - _lastCpuTuneReapplyUtc).TotalSeconds >= 5)
                        ApplyCpuTuningSync(IsGpuHeavyNow());
                }

                if (_platform.IsAmd)
                {
                    AmdCpuTuningService.CheckAndMaintain(cpuW, isGpuActive, gpuW, gpuUsage, _tpp250AutoBalance, _tppCpuSimultaneousWatts);
                    _lastCpuTuningStatus = AmdCpuTuningService.StatusMessage;
                }
                else
                {
                    IntelCpuTuningService.CheckAndMaintain(cpuW, isGpuActive, gpuW, gpuUsage, _tpp250AutoBalance, _tppCpuSimultaneousWatts);
                    _lastCpuTuningStatus = IntelCpuTuningService.StatusMessage;
                }

                FpsMonitorService.Tick();
                _pCoreAffinity?.EnforceNow();
                if (isGpuActive) QueueGpuLimitIfAwake();
                RequestUiRefreshOnUiThread();
            }
            catch (OperationCanceledException) { break; }
            catch (Exception ex) { Debug.WriteLine($"루프 오류: {ex}"); }

            try { await Task.Delay(1000, ct); } catch (OperationCanceledException) { break; }
        }
    }

    private void PerformHardwarePolling(CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested || _closing) return;
        BatteryStatus newBattery = _lastBattery;
        try { if (_battery != null) newBattery = _battery.ReadStatus(); } catch { }

        bool d0 = PassiveNvidiaGpuPowerState.IsD0();
        _gpuD0Samples = d0 ? Math.Min(_gpuD0Samples + 1, 2) : 0;
        bool shouldMonitorGpu = _gpuD0Samples >= 2 && d0;

        CpuStatus newCpu = _lastCpu; GpuStatus newGpu = new(); bool newGpuActive = false;
        if (_hwMonitor != null)
        {
            var (c, g) = _hwMonitor.ReadStatus(shouldMonitorGpu);
            if (string.IsNullOrWhiteSpace(c.Name) || c.Name == Environment.MachineName) c.Name = _platform.CpuFullName;
            (c.Pl1LimitWatts, c.Pl2LimitWatts) = _platform.IsAmd ? AmdCpuTuningService.ReadCurrentPowerLimits() : IntelCpuTuningService.ReadCurrentPowerLimits();
            newCpu = c;
            if (shouldMonitorGpu && g.IsHardwareAvailable && g.IsDiscrete)
            {
                if (string.IsNullOrWhiteSpace(g.Name)) g.Name = _platform.DiscreteGpuFullName;
                newGpu = g;
                newGpuActive = true;
            }
        }

        HpOmenFanReadings? newFan = null; string currentFanError = "";
        if (_fanSupported && !ct.IsCancellationRequested && !_closing)
        {
            try
            {
                if (!TryWithWmiLock(500, () =>
                {
                    if (_fanController.TryReadState(out var reading, out var readError)) newFan = reading;
                    else currentFanError = $"팬 읽기 실패: {readError}";
                    ReapplyFanControlIfNeeded(newCpu, newGpu, ref currentFanError, ref newFan);
                }, ct) && !ct.IsCancellationRequested && !_closing)
                    currentFanError = "WMI 응답 지연 (팬)";
            }
            catch (Exception ex) { currentFanError = $"WMI 오류: {ex.Message}"; }
        }

        lock (_stateLock)
        {
            _lastCpu = newCpu; _lastBattery = newBattery; _gpuActive = newGpuActive; _lastGpu = newGpu;
            if (newFan != null) _lastFan = newFan;
            if (!string.IsNullOrEmpty(currentFanError)) _fanError = currentFanError;
            else if (_fanError == "WMI 응답 지연 (팬)" || _fanError.StartsWith("팬 읽기 실패")) _fanError = "";
        }

        if (!newGpuActive)
        {
            lock (_gpuLimitLock)
            {
                _gpuClockCapAppliedMhz = null; _clockCapFailCount = 0;
                if (!_gpuModeStatus.Contains("적용 완료") && !_gpuModeStatus.Contains("비활성화됨") && !_gpuModeStatus.Contains("재활성화")
                    && !_gpuModeStatus.Contains("적용 중") && !_gpuModeStatus.Contains("실패"))
                    _gpuModeStatus = "GPU 대기 중 · 활성화 시 적용됨";
            }
        }
    }

    private void SendUIRefresh()
    {
        if (_closing || IsDisposed || !_isWebViewReady || !_isFormVisible || Interlocked.CompareExchange(ref _uiRefreshBusy, 1, 0) != 0) return;
        _ = Task.Run(() =>
        {
            try
            {
                if (_closing || _monitoringCts.IsCancellationRequested) return;
                object payload = BuildUiPayload();
                SafeBeginInvoke(() => { if (!_closing && !IsDisposed) PostToWeb(payload); });
            }
            catch (Exception ex) { AppSettingsStore.Log($"UI 갱신 페이로드 생성 실패: {ex.Message}"); }
            finally { Interlocked.Exchange(ref _uiRefreshBusy, 0); }
        });
    }

    private string FormatPresetSummary(HardwarePresetConfig cfg)
    {
        string gpuPart = !cfg.GpuEnabled ? "GPU OFF"
            : (cfg.GpuClockCapMhz > 0 ? $"GPU ≤{cfg.GpuClockCapMhz}MHz" : $"GPU {(_platform.CalculateGpuTargetWatts(cfg.GpuCtgp, cfg.GpuDynamicBoost))}W");
        return $"CPU {cfg.CpuPl1Watts}/{cfg.CpuPl2Watts}W · {gpuPart}";
    }

    private object BuildUiPayload()
    {
        HudSnapshot snap = BuildSnapshot();
        string snapFanError, cpuSensorName, gpuSensorName; bool snapCoolMode, snapQuietMode;
        lock (_stateLock) { (snapFanError, snapCoolMode, snapQuietMode, cpuSensorName, gpuSensorName) = (_fanError, _coolMode, _quietMode, _lastCpu.Name, _lastGpu.Name); }

        bool snapGpuBoost, snapGpuCtgp; byte snapGpuDState; int snapClockCap, snapClockCapApplied;
        lock (_gpuLimitLock) { (snapGpuBoost, snapGpuCtgp, snapGpuDState, snapClockCap, snapClockCapApplied) = (_gpuDynamicBoost, _gpuCtgp, _gpuDState, _gpuClockCapMhz ?? 0, _gpuClockCapAppliedMhz ?? 0); }

        string activePresetKey, ecoSummary, balSummary, maxSummary;
        lock (_presetLock)
        {
            activePresetKey = _activePresetKey;
            ecoSummary = FormatPresetSummary(_powerPresets.Eco);
            balSummary = FormatPresetSummary(_powerPresets.Balanced);
            maxSummary = FormatPresetSummary(_powerPresets.Max);
        }

        var runningProcesses = _pCoreAffinity != null ? BuildRunningProcessPayloadArray() : Array.Empty<object>();
        var configuredRules = _pCoreAffinity != null ? BuildConfiguredRulesPayloadArray() : Array.Empty<object>();

        return new
        {
            cpu = new
            {
                name = (!string.IsNullOrWhiteSpace(cpuSensorName) && cpuSensorName != Environment.MachineName) ? cpuSensorName : _platform.CpuFullName,
                shortName = _platform.CpuShortName,
                usage = snap.CpuUsage,
                fps = snap.CurrentFps,
                temp = snap.CpuTemp,
                clock = snap.CpuClockGhz,
                power = snap.CpuPower,
                voltage = snap.CpuVoltage
            },
            gpu = new
            {
                name = !string.IsNullOrWhiteSpace(gpuSensorName) ? gpuSensorName : _platform.DiscreteGpuFullName,
                shortName = _platform.DiscreteGpuShortName,
                active = snap.GpuActive,
                usage = snap.GpuUsage,
                temp = snap.GpuTemp,
                clock = snap.GpuClockGhz,
                power = snap.GpuPower
            },
            fan = new { cpuPercent = snap.FanCpuPercent, gpuPercent = snap.FanGpuPercent, cpuRpm = snap.FanCpuRpm, gpuRpm = snap.FanGpuRpm, cpuEstimated = snap.FanCpuEstimated, gpuEstimated = snap.FanGpuEstimated, error = snapFanError },
            battery = new { percent = snap.BatteryPercent, watts = snap.BatteryWatts, charging = snap.BatteryCharging },
            ui = new
            {
                isPinned = _isPinnedOpen,
                cpuVendor = _platform.PlatformKey,
                platformFamily = FormatHeaderTitle(_platform.PlatformFamily),
                bootstrapStatus = _bootstrapStatus,
                maxTppWatts = _platform.MaxTppWatts,
                maxGpuWatts = _platform.GpuProfile.MaxWatts,
                gpuMinWatts = _platform.GpuProfile.MinWatts,
                gpuBaseNoCtgpWatts = _platform.GpuProfile.BaseNoCtgpWatts,
                gpuBaseWatts = _platform.GpuProfile.BaseWatts,
                gpuDynamicBoostWatts = _platform.GpuProfile.DynamicBoostWatts,
                cpuMinWatts = _platform.CpuProfile.MinWatts,
                cpuMaxPl1Watts = _platform.CpuProfile.MaxPl1Watts,
                cpuMaxPl2Watts = _platform.CpuProfile.MaxPl2Watts,
                tppCpuMinWatts = _platform.CpuProfile.TppCpuMinWatts,
                tppCpuMaxWatts = _platform.EffectiveTppCpuMaxWatts,
                powerProfile = activePresetKey,
                activePresetLabel = GetPresetDisplayLabel(activePresetKey),
                presetSummaries = new { efficient = ecoSummary, balanced = balSummary, performance = maxSummary },
                fanMode = snapCoolMode ? "custom" : (snapQuietMode ? "quiet" : "auto"),
                refreshRate = snap.RefreshRateHz,
                gpuClockCap = snapClockCap,
                gpuClockCapApplied = snapClockCapApplied,
                isLocked = _isBatteryLimitActive,
                gpuModeStatus = snap.GpuModeStatus,
                gpuRequestedWatts = snap.GpuRequestedWatts,
                gpuDynamicBoost = snapGpuBoost,
                gpuCtgp = snapGpuCtgp,
                gpuDState = (int)snapGpuDState,
                isGpuEnabled = snap.GpuEnabled,
                isGpuPresent = snap.GpuPresent,
                cpuPl1Watts = _cpuPl1Watts,
                cpuPl2Watts = _cpuPl2Watts,
                cpuTauSeconds = _cpuTauSeconds,
                amdUvOffset = _amdUvOffset,
                cpuEffectivePl1Watts = _platform.IsAmd ? AmdCpuTuningService.EffectivePl1Watts : IntelCpuTuningService.EffectivePl1Watts,
                cpuEffectivePl2Watts = _platform.IsAmd ? AmdCpuTuningService.EffectivePl2Watts : IntelCpuTuningService.EffectivePl2Watts,
                tpp250AutoBalance = _tpp250AutoBalance,
                tppCpuWatts = _tppCpuSimultaneousWatts,
                tpp250Active = _platform.IsAmd ? AmdCpuTuningService.IsTppActive : IntelCpuTuningService.IsTpp250Active,
                cpuTuningStatus = _platform.IsAmd ? AmdCpuTuningService.StatusMessage : IntelCpuTuningService.StatusMessage,
                pCoreCount = _pCoreAffinity?.PCoreCount ?? 0,
                eCoreCount = _pCoreAffinity?.ECoreCount ?? 0,
                totalLogicalCores = _pCoreAffinity?.TotalLogicalCores ?? Environment.ProcessorCount,
                pCoreTopologyLabel = _pCoreAffinity?.TopologyLabel ?? "",
                runningProcesses,
                pCoreProcesses = configuredRules,
                pCoreRules = configuredRules,
                pCoreActivePids = _pCoreAffinity?.ActiveAppliedPids ?? 0,
                isInitialSetupRequired = _isInitialSetupRequired
            }
        };
    }

    private void QueueGpuLimitIfAwake()
    {
        int? want;
        lock (_gpuLimitLock)
        {
            want = _gpuClockCapMhz;
            if (want == _gpuClockCapAppliedMhz || _clockCapFailCount >= 3) return;
        }
        if (Interlocked.CompareExchange(ref _clockCapBusy, 1, 0) != 0) return;

        _ = Task.Run(() =>
        {
            try
            {
                if (_closing || _monitoringCts.IsCancellationRequested) return;
                bool ok = _powerLimitService.SetGpuClockCap(want, out string msg);
                lock (_gpuLimitLock)
                {
                    if (ok) { _gpuClockCapAppliedMhz = want; _clockCapFailCount = 0; _gpuModeStatus = $"{msg} (적용 완료)"; }
                    else { _clockCapFailCount++; _gpuModeStatus = msg; }
                }
            }
            finally { Interlocked.Exchange(ref _clockCapBusy, 0); }
            RequestUiRefreshOnUiThread();
        });
    }

    private void ApplyBiosThermalPolicyCore(string? overridePresetKey = null)
    {
        string key;
        if (!string.IsNullOrEmpty(overridePresetKey)) key = overridePresetKey;
        else lock (_presetLock) { key = _activePresetKey; }

        HpOmenPerformanceMode omenMode = NormalizePresetKey(key) == "efficient" ? HpOmenPerformanceMode.Cool : HpOmenPerformanceMode.Performance;
        byte[] p = new byte[128];
        p[0] = (byte)omenMode;
        _ = _biosTransport.Invoke(0x00020008, 0x1A, 128, p);
        _lastBiosThermalKeepAliveUtc = DateTime.UtcNow;
    }

    private void SyncHpOmenPerformanceMode(string presetKey)
    {
        _ = Task.Run(() =>
        {
            if (_closing || _monitoringCts.IsCancellationRequested) return;
            try { TryWithWmiLock(2000, () => { SyncEcFanStateCore(); ApplyBiosThermalPolicyCore(presetKey); }, _monitoringCts.Token); }
            catch { }
        });
    }

    private static bool GetHpBatteryHealthManagerStatus()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\hp\InstrumentedBIOS", "SELECT * FROM HP_BIOSSetting WHERE Name LIKE '%Battery Health%'");
            foreach (ManagementObject obj in searcher.Get())
            {
                using (obj)
                {
                    string target = obj["CurrentValue"]?.ToString() ?? obj["Value"]?.ToString() ?? "";
                    if (target.Contains("On", StringComparison.OrdinalIgnoreCase) && !target.Contains("Off", StringComparison.OrdinalIgnoreCase)) return true;
                    if (target.Contains("Off", StringComparison.OrdinalIgnoreCase)) return false;
                }
            }
        }
        catch { }
        return BatteryHelpers.GetBatteryChargeLimitState() ?? false;
    }

    private void ToggleHpBatteryHealthManager()
    {
        _ = Task.Run(() =>
        {
            if (_closing || _monitoringCts.IsCancellationRequested) return;
            try
            {
                bool currentStatus = GetHpBatteryHealthManagerStatus();
                string targetValue = currentStatus ? "Maximize my battery health Off" : "Maximize my battery health On";
                bool success = false;
                try
                {
                    using var searcher = new ManagementObjectSearcher(@"root\hp\InstrumentedBIOS", "SELECT * FROM HP_BIOSSettingInterface");
                    foreach (ManagementObject rawObj in searcher.Get())
                    {
                        using var obj = rawObj;
                        using var inParams = obj.GetMethodParameters("SetBIOSSetting");
                        if (inParams == null) break;
                        inParams["Name"] = "Battery Health Manager"; inParams["Value"] = targetValue; inParams["Password"] = "<utf-16/>";
                        using var outParams = obj.InvokeMethod("SetBIOSSetting", inParams, null);
                        if (outParams != null && (uint)(outParams["Return"] ?? 9999u) == 0) success = true;
                        break;
                    }
                }
                catch { }
                try { BatteryHelpers.SetBatteryChargeLimit(!currentStatus); success = true; } catch { }
                if (success) { _isBatteryLimitActive = !currentStatus; RequestUiRefreshOnUiThread(); }
            }
            catch { }
        });
    }

    private static uint GetCurrentDisplayRefreshRate()
    {
        try { DEVMODE dm = new() { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() }; if (EnumDisplaySettings(null, -1, ref dm)) return dm.dmDisplayFrequency; }
        catch { }
        return 60;
    }

    private static void ApplyDisplayRefreshRate(uint targetHz)
    {
        try
        {
            DEVMODE dm = new() { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            if (EnumDisplaySettings(null, -1, ref dm) && dm.dmDisplayFrequency != targetHz)
            {
                dm.dmDisplayFrequency = targetHz;
                dm.dmFields = 0x00400000;
                ChangeDisplaySettings(ref dm, 0x01);
            }
        }
        catch { }
    }

    private void ReapplyFanControlIfNeeded(CpuStatus cpu, GpuStatus gpu, ref string fanErrorMsg, ref HpOmenFanReadings? newFan)
    {
        bool isCoolMode, isQuietMode, prevApplied;
        FanCurveDefinition? coolCurve, quietCurve;
        lock (_stateLock)
        {
            (isCoolMode, isQuietMode, coolCurve, quietCurve, prevApplied) =
                (_coolMode, _quietMode, _coolCurve, _quietCurve, _fanOverrideApplied);
        }

        // AUTO 모드: 커스텀 팬 곡선 개입 없이 시스템 팬 제어로 반환
        if (!isCoolMode && !isQuietMode)
        {
            if (prevApplied)
            {
                if (_fanController.TrySetAuto(out string autoErr))
                {
                    lock (_stateLock)
                    {
                        _lastCpuFanRequest = null;
                        _lastGpuFanRequest = null;
                        _fanOverrideApplied = false;
                    }
                    fanErrorMsg = "";
                }
                else if (!string.IsNullOrEmpty(autoErr))
                {
                    fanErrorMsg = $"AUTO 팬 전환 실패: {autoErr}";
                }
            }
            return;
        }

        DateTime now = DateTime.UtcNow;
        if (now - _lastFanApplyUtc < TimeSpan.FromSeconds(2)) return;

        static int? Valid(float? v) => v is >= 1f and <= 115f && float.IsFinite(v.Value) ? (int)Math.Round(v.Value) : null;
        int? cpuTemp = Valid(cpu.TemperatureCelsius);
        int? gpuTemp = gpu.UsagePercent.HasValue ? Valid(gpu.TemperatureCelsius) : null;

        if (!cpuTemp.HasValue && !gpuTemp.HasValue)
        {
            _sensorReadFailCount++;
            fanErrorMsg = _sensorReadFailCount < 3 ? $"온도 센서 읽기 재시도 중 ({_sensorReadFailCount}/3)..." : "온도 센서 읽기 실패 (유지 중)";
            if (_sensorReadFailCount >= 3) _sensorReadFailCount = 0;
            _lastFanApplyUtc = now;
            return;
        }
        _sensorReadFailCount = 0;

        var (cpuPoints, gpuPoints) = isQuietMode
            ? (quietCurve?.CpuPoints ?? QuietCurvePoints(), quietCurve?.GpuPoints ?? QuietCurvePoints())
            : (coolCurve?.CpuPoints ?? CoolCurvePoints(), coolCurve?.GpuPoints ?? CoolCurvePoints());

        int syncedPercent = Math.Max(
            Math.Clamp(InterpolateCurve(cpuPoints, cpuTemp ?? gpuTemp!.Value), 0, 100),
            Math.Clamp(InterpolateCurve(gpuPoints, gpuTemp ?? cpuTemp!.Value), 0, 100));
        int cpuPercent = syncedPercent, gpuPercent = syncedPercent;

        int? prevCpu, prevGpu;
        lock (_stateLock) { (prevCpu, prevGpu, prevApplied) = (_lastCpuFanRequest, _lastGpuFanRequest, _fanOverrideApplied); }

        bool keepAliveDue = !prevApplied || (now - _lastFanKeepAliveUtc >= TimeSpan.FromSeconds(25));
        if (prevApplied && prevCpu.HasValue && prevGpu.HasValue)
        {
            bool anyIncrease = cpuPercent > prevCpu.Value || gpuPercent > prevGpu.Value;
            bool anyDecrease = cpuPercent < prevCpu.Value || gpuPercent < prevGpu.Value;
            if (anyDecrease && !anyIncrease && Math.Max(prevCpu.Value - cpuPercent, prevGpu.Value - gpuPercent) < 4 && ++_fanDecreaseHoldCount < 3)
            {
                cpuPercent = prevCpu.Value;
                gpuPercent = prevGpu.Value;
            }
            else _fanDecreaseHoldCount = 0;

            if (cpuPercent == prevCpu.Value && gpuPercent == prevGpu.Value && !keepAliveDue) return;
        }

        _lastFanApplyUtc = now;
        if (_fanController.TrySetCustomLevels(cpuPercent, gpuPercent, out var readings, out var setError, isQuietCurve: false))
        {
            newFan = readings;
            lock (_stateLock) { _lastCpuFanRequest = cpuPercent; _lastGpuFanRequest = gpuPercent; _fanOverrideApplied = true; _lastFanKeepAliveUtc = now; }
            fanErrorMsg = readings is null ? $"팬 CPU={cpuPercent}% GPU={gpuPercent}% 요청됨 · 재확인 실패: {setError}" : "";
        }
        else fanErrorMsg = $"팬 CPU={cpuPercent}% GPU={gpuPercent}% 적용 실패: {setError}";
    }

    private static int InterpolateCurve(IReadOnlyList<CurvePoint> points, int temp)
    {
        var sorted = points.OrderBy(p => p.TemperatureCelsius).ToList();
        if (temp <= sorted[0].TemperatureCelsius) return sorted[0].FanPercent;
        if (temp >= sorted[^1].TemperatureCelsius) return sorted[^1].FanPercent;
        for (int i = 0; i < sorted.Count - 1; i++)
        {
            if (temp >= sorted[i].TemperatureCelsius && temp <= sorted[i + 1].TemperatureCelsius)
            {
                double ratio = (temp - sorted[i].TemperatureCelsius) / (double)(sorted[i + 1].TemperatureCelsius - sorted[i].TemperatureCelsius);
                return (int)Math.Round(sorted[i].FanPercent + (sorted[i + 1].FanPercent - sorted[i].FanPercent) * ratio);
            }
        }
        return 25;
    }

    private static float? ReadBatteryWatts(BatteryStatus bat) =>
        bat.ChargeWatts > 0.01f ? bat.ChargeWatts : (bat.DischargeWatts > 0.01f ? -bat.DischargeWatts : null);

    private static CurvePoint[] AutoCurvePoints() => [new(40, 24), new(50, 30), new(60, 42), new(70, 56), new(80, 74), new(90, 92), new(100, 100)];
    private static CurvePoint[] QuietCurvePoints() => [new(40, 0), new(60, 8), new(80, 20), new(100, 28)];
    private static CurvePoint[] CoolCurvePoints() => [new(40, 20), new(50, 32), new(60, 45), new(70, 62), new(80, 82), new(90, 100), new(100, 100)];

    private static string CurveDir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OmenMax16");
    private static string CoolCurveFilePath => Path.Combine(CurveDir, "fan-curve.json");
    private static string QuietCurveFilePath => Path.Combine(CurveDir, "quiet-fan-curve.json");

    private static CurvePoint[] ValidateCurve(IEnumerable<CurvePoint> input, int maxPercent)
    {
        CurvePoint[] points = input.OrderBy(p => p.TemperatureCelsius).ToArray();
        if (points.Length is < 2 or > 20) throw new InvalidOperationException("포인트는 2~20개 사이여야 합니다.");
        for (int i = 0; i < points.Length; i++)
        {
            points[i] = points[i] with { FanPercent = Math.Clamp(points[i].FanPercent, 0, maxPercent) };
            if (i > 0 && points[i].TemperatureCelsius - points[i - 1].TemperatureCelsius < 1)
                throw new InvalidOperationException("같은 온도에 포인트를 둘 이상 둘 수 없습니다.");
        }
        return points;
    }

    private static FanCurveDefinition? TryLoadCurveFile(string path, int maxPercent)
    {
        try
        {
            if (!File.Exists(path)) return null;
            var file = JsonSerializer.Deserialize<FanCurveFile>(File.ReadAllText(path));
            if (file is { Cpu.Length: >= 2, Gpu.Length: >= 2 })
                return new FanCurveDefinition(ValidateCurve(file.Cpu, maxPercent), ValidateCurve(file.Gpu, maxPercent));
        }
        catch { }
        return null;
    }

    private void LoadSavedCurves()
    {
        _coolCurve = TryLoadCurveFile(CoolCurveFilePath, FanCurveLimits.CoolMaxPercent);
        _quietCurve = TryLoadCurveFile(QuietCurveFilePath, FanCurveLimits.QuietMaxPercent);
    }

    private void OpenFanCurve(string target, bool useDefaults)
    {
        if (!_isWebViewReady || _webView.CoreWebView2 == null) return;
        bool quiet = NormalizeCurveKind(target) == "quiet";
        FanCurveDefinition? saved = useDefaults ? null : (quiet ? _quietCurve : _coolCurve);
        CurvePoint[] fallback = quiet ? QuietCurvePoints() : CoolCurvePoints();
        string mode = quiet ? "quiet" : "cool";
        PostToWeb(new { cmd = "OPEN_CURVE", kind = mode, target = mode, isDefault = useDefaults, points = new { cpu = saved?.CpuPoints ?? fallback, gpu = saved?.GpuPoints ?? fallback } });
    }

    private void SaveFanCurve(JsonElement root, string? kind)
    {
        bool quiet = NormalizeCurveKind(kind ?? GetStringProp(root, "kind", "target")) == "quiet";
        try
        {
            if (!root.TryGetProperty("points", out JsonElement pointsEl)) throw new InvalidOperationException("저장할 커브가 없습니다.");
            if (!pointsEl.TryGetProperty("cpu", out JsonElement cpuEl) || cpuEl.ValueKind != JsonValueKind.Array) throw new InvalidOperationException("CPU 커브 데이터가 없습니다.");
            if (!pointsEl.TryGetProperty("gpu", out JsonElement gpuEl) || gpuEl.ValueKind != JsonValueKind.Array) throw new InvalidOperationException("GPU 커브 데이터가 없습니다.");

            var incomingCpu = JsonSerializer.Deserialize<CurvePoint[]>(cpuEl.GetRawText()) ?? throw new InvalidOperationException("커브를 읽지 못했습니다.");
            var incomingGpu = JsonSerializer.Deserialize<CurvePoint[]>(gpuEl.GetRawText()) ?? throw new InvalidOperationException("커브를 읽지 못했습니다.");

            int maxPercent = quiet ? FanCurveLimits.QuietMaxPercent : FanCurveLimits.CoolMaxPercent;
            CurvePoint[] validCpu = ValidateCurve(incomingCpu, maxPercent);
            CurvePoint[] validGpu = ValidateCurve(incomingGpu, maxPercent);

            string path = quiet ? QuietCurveFilePath : CoolCurveFilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            string temp = path + ".tmp";
            try { File.WriteAllText(temp, JsonSerializer.Serialize(new FanCurveFile { Cpu = validCpu, Gpu = validGpu })); File.Move(temp, path, true); }
            finally { if (File.Exists(temp)) File.Delete(temp); }

            lock (_stateLock)
            {
                var def = new FanCurveDefinition(validCpu, validGpu);
                if (quiet) { _quietCurve = def; _quietMode = true; _coolMode = false; }
                else { _coolCurve = def; _coolMode = true; _quietMode = false; }
                _lastFanApplyUtc = DateTime.MinValue; _lastFanKeepAliveUtc = DateTime.MinValue;
                _lastCpuFanRequest = _lastGpuFanRequest = null; _fanError = string.Empty;
            }
            PostToWeb(new { cmd = "CURVE_SAVE_RESULT", ok = true, error = "" });
            SendUIRefresh();
        }
        catch (Exception ex) { PostToWeb(new { cmd = "CURVE_SAVE_RESULT", ok = false, error = ex.Message }); }
    }

    private async void ApplyPreset(HpOmenFanPreset preset)
    {
        if (!_fanSupported) { lock (_stateLock) { _fanError = "팬 인터페이스 미지원"; } SendUIRefresh(); return; }

        lock (_stateLock)
        {
            _coolMode = preset == HpOmenFanPreset.Performance;
            _quietMode = preset == HpOmenFanPreset.Quiet;
            _lastCpuFanRequest = _lastGpuFanRequest = null;
            _fanDecreaseHoldCount = 0;
            _lastFanApplyUtc = DateTime.MinValue; _lastFanKeepAliveUtc = DateTime.MinValue;
            _fanError = string.Empty;
        }
        SendUIRefresh();

        if (_fanCommandBusy) return;
        _fanCommandBusy = true;
        try
        {
            await Task.Run(() =>
            {
                if (_closing || _monitoringCts.IsCancellationRequested) return;
                if (!TryWithWmiLock(4000, SyncEcFanStateCore, _monitoringCts.Token) && !_closing && !_monitoringCts.IsCancellationRequested)
                    lock (_stateLock) { _fanError = "WMI 팬 동기화 실패: 락 획득 시간 초과"; }
            });
        }
        finally { _fanCommandBusy = false; RequestUiRefreshOnUiThread(); }
    }

    private void CreateTray()
    {
        ContextMenuStrip tm = new();
        tm.Items.Add("열기", null, (_, _) => OpenFromTray());
        tm.Items.Add("프리셋 전환 + OSD (Fn+P)", null, (_, _) => CyclePresetFromFnP());

        _trayItemMediaHud = new ToolStripMenuItem("뮤직 / 영상 컨트롤 (Alt+V)", null, (_, _) => ToggleOverlay(ref _mediaHud, () => new FormMediaHud(_isDarkTheme)));
        _trayItemHud = new ToolStripMenuItem("게임 오버레이 HUD (Alt+X)", null, (_, _) => ToggleOverlay(ref _hud, () => new FormGameHud(this, _isDarkTheme)));
        _trayItemFanAuto = new ToolStripMenuItem("팬: AUTO (균형 커브)", null, (_, _) => ApplyPreset(HpOmenFanPreset.Auto));
        _trayItemFanQuiet = new ToolStripMenuItem("팬: QUIET (동기화)", null, (_, _) => ApplyPreset(HpOmenFanPreset.Quiet));
        _trayItemFanCool = new ToolStripMenuItem("팬: COOL (동기화)", null, (_, _) => ApplyPreset(HpOmenFanPreset.Performance));
        _trayItemPowerEco = new ToolStripMenuItem("프리셋: ECO", null, (_, _) => SelectHardwarePreset("efficient"));
        _trayItemPowerBalanced = new ToolStripMenuItem("프리셋: BALANCED", null, (_, _) => SelectHardwarePreset("balanced"));
        _trayItemPowerMax = new ToolStripMenuItem("프리셋: MAX", null, (_, _) => SelectHardwarePreset("performance"));

        tm.Items.AddRange([
            _trayItemMediaHud, _trayItemHud, new ToolStripSeparator(),
            _trayItemFanAuto, _trayItemFanQuiet, _trayItemFanCool, new ToolStripSeparator(),
            _trayItemPowerEco, _trayItemPowerBalanced, _trayItemPowerMax, new ToolStripSeparator()
        ]);
        tm.Items.Add("종료", null, (_, _) => { _closing = true; _monitoringCts.Cancel(); Application.Exit(); });
        tm.Opening += (_, _) => UpdateTrayChecks();

        _tray = new NotifyIcon { Icon = _trayIcon ?? _appIcon ?? SystemIcons.Application, Text = _platform.PlatformFamily, ContextMenuStrip = tm, Visible = true };
        _tray.MouseClick += (_, ea) =>
        {
            if (ea.Button == MouseButtons.Left) { if (Visible && !_isPinnedOpen) Hide(); else OpenFromTray(); }
        };
    }

    private void UpdateTrayChecks()
    {
        bool cool, quiet; string presetKey;
        lock (_stateLock) { (cool, quiet) = (_coolMode, _quietMode); }
        lock (_presetLock) { presetKey = _activePresetKey; }
        if (_trayItemHud != null) _trayItemHud.Checked = _hud is { IsDisposed: false, Visible: true };
        if (_trayItemMediaHud != null) _trayItemMediaHud.Checked = _mediaHud is { IsDisposed: false, Visible: true };
        if (_trayItemFanAuto != null) _trayItemFanAuto.Checked = !cool && !quiet;
        if (_trayItemFanQuiet != null) _trayItemFanQuiet.Checked = quiet;
        if (_trayItemFanCool != null) _trayItemFanCool.Checked = cool;
        if (_trayItemPowerEco != null) _trayItemPowerEco.Checked = presetKey == "efficient";
        if (_trayItemPowerBalanced != null) _trayItemPowerBalanced.Checked = presetKey == "balanced";
        if (_trayItemPowerMax != null) _trayItemPowerMax.Checked = presetKey == "performance";
    }

    private void OpenFromTray() { ApplyWindowSize(); PositionAboveTaskbar(); Show(); Activate(); BringToFront(); SendUIRefresh(); }
    private void PositionAboveTaskbar()
    {
        Rectangle a = Screen.PrimaryScreen?.WorkingArea ?? Screen.FromControl(this).WorkingArea;
        Location = new Point(a.Left + (a.Width - Width) / 2, a.Bottom - Height - 8);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_closing && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            if (!_isPinnedOpen) Hide();
            return;
        }

        _closing = true; _isFormVisible = false; _isWebViewReady = false;
        _monitoringCts.Cancel();
        UnregisterGlobalOverlayHotkeys();
        StopFnPWatcher();
        _sessionTimer?.Dispose();
        _omenKeyService.Dispose();
        _updateService.Dispose();

        PersistSettings(markCleanExit: true);
        FpsMonitorService.Shutdown();
        IntelCpuTuningService.Shutdown();
        AmdCpuTuningService.Shutdown();

        _hud?.Close(); _hud = null;
        _mediaHud?.Close(); _mediaHud = null;
        _presetToast?.Close(); _presetToast?.Dispose(); _presetToast = null;

        try
        {
            Task.Run(() => TryWithWmiLock(1500, () =>
            {
                bool overrideApplied;
                lock (_stateLock) { overrideApplied = _fanOverrideApplied; }
                if (overrideApplied) _fanController.TrySetAuto(out _);
            })).Wait(2000);
        }
        catch { }

        _hwMonitor?.Dispose();
        _biosTransport.ResetConnection();
        _tray?.Dispose(); _trayIcon?.Dispose(); _appIcon?.Dispose();
        _monitoringCts.Dispose();
        base.OnFormClosing(e);
    }

    private static string FormatHeaderTitle(string? rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle)) return "OMEN MAX 16";
        string trimmed = rawTitle.Trim();
        const string anchor = "OMEN MAX 16";
        int idx = trimmed.IndexOf(anchor, StringComparison.OrdinalIgnoreCase);
        if (idx >= 0) return trimmed.Substring(idx, anchor.Length).ToUpperInvariant();
        int sepIdx = trimmed.IndexOfAny(['-', '|', '/', '(']);
        return (sepIdx > 0 ? trimmed[..sepIdx] : trimmed).Trim().ToUpperInvariant();
    }

    private static string GetHtmlContent()
    {
        string baseDir = AppContext.BaseDirectory;
        string[] candidates =
        [
            Path.Combine(baseDir, "Forms", "Form.html"),
            Path.GetFullPath(Path.Combine(baseDir, @"..\..\Forms\Form.html")),
            Path.GetFullPath(Path.Combine(baseDir, @"..\..\..\Forms\Form.html"))
        ];
        return candidates.FirstOrDefault(File.Exists) is string path
            ? File.ReadAllText(path, Encoding.UTF8)
            : throw new FileNotFoundException($"Form.html 파일을 찾을 수 없습니다: {candidates[0]}");
    }
}