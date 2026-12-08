#nullable enable
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using OmenMax16.Models;
using OmenMax16.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Management;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

[assembly: SuppressMessage("", "WFO1000")]

namespace OmenMax16.Forms;

public sealed record CurvePoint(int TemperatureCelsius, int FanPercent);

public sealed record FanCurveDefinition(IReadOnlyList<CurvePoint> CpuPoints, IReadOnlyList<CurvePoint> GpuPoints)
{
    public IReadOnlyList<CurvePoint> Points => CpuPoints;
}

public sealed class FanCurveFile
{
    public CurvePoint[] Cpu { get; set; } = [];
    public CurvePoint[] Gpu { get; set; } = [];
}

public static class FanCurveLimits
{
    public const int CoolMaxPercent = 100;
    public const int QuietMaxPercent = 100;
}

internal sealed record HudSnapshot(
    float CpuUsage, float? CurrentFps, float CpuTemp, float CpuClockGhz, float CpuPower, float? CpuVoltage,
    bool GpuActive, float GpuUsage, float GpuTemp, float GpuClockGhz, float GpuPower,
    int? FanCpuRpm, int? FanGpuRpm, bool FanCpuEstimated, bool FanGpuEstimated,
    int? FanCpuPercent, int? FanGpuPercent,
    int BatteryPercent, float BatteryWatts, bool BatteryCharging,
    string PowerProfileLabel, uint RefreshRateHz,
    bool GpuPresent, bool GpuEnabled, string GpuModeStatus, int GpuRequestedWatts
);

public static class GpuPowerEnforcer
{
    private const string NvidiaQuery = "FROM Win32_PnPEntity WHERE PNPClass = 'Display' AND Name LIKE '%NVIDIA%'";

    public static bool IsGpuEnabled()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher($"SELECT ConfigManagerErrorCode {NvidiaQuery}");
            foreach (ManagementObject mo in searcher.Get())
                return (uint)(mo["ConfigManagerErrorCode"] ?? 0u) == 0;
        }
        catch { }
        return true;
    }

    public static bool IsGpuPresent()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher($"SELECT Name {NvidiaQuery}");
            foreach (ManagementObject _ in searcher.Get()) return true;
        }
        catch { }
        return false;
    }

    public static bool SetDiscreteGpuState(bool enable, out string message)
    {
        try
        {
            using var searcher = new ManagementObjectSearcher($"SELECT * {NvidiaQuery}");
            bool processed = false;
            foreach (ManagementObject mo in searcher.Get())
            {
                mo.InvokeMethod(enable ? "Enable" : "Disable", null);
                processed = true;
            }
            message = processed
                ? (enable ? "GPU 가 활성화되었습니다." : "GPU 가 강제로 차단되었습니다.")
                : "대상 GPU 를 찾을 수 없습니다.";
            return processed;
        }
        catch (Exception ex)
        {
            message = $"GPU 제어 실패: {ex.Message}";
            return false;
        }
    }
}

public partial class FormMain : Form
{
    private static readonly PropertyInfo? LegacyPCoreListProp = typeof(AppSettings).GetProperty("PCoreProcesses");

    private readonly HardwarePlatformInfo _platform = HardwarePlatformDetector.Current;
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

    private readonly PowerProfileService _powerProfile = new();
    private readonly HpOmenBiosTransport _biosTransport = new();
    private readonly HpOmenFanController _fanController;
    private readonly HpOmenGpuPowerController _gpuPower;
    private readonly PowerLimitService _powerLimitService = new();
    private readonly GitHubUpdateService _updateService = new("nlasdnfkl2", "OmenMax16_plus");
    private readonly OmenKeyService _omenKeyService = new();
    private readonly CancellationTokenSource _monitoringCts = new();

    private int _updateCheckBusy;
    private bool _startupUpdateChecked;

    private NotifyIcon? _tray;
    private WebView2 _webView = null!;
    private int _webViewRetryCount;
    private bool _isWebViewRebuilding;

    private FormGameHud? _hud;
    private FormMediaHud? _mediaHud;
    private bool _isDarkTheme;
    private bool _isPinnedOpen;

    private CpuStatus _lastCpu = new();
    private GpuStatus _lastGpu = new();
    private BatteryStatus _lastBattery = new();
    private HpOmenFanReadings? _lastFan;

    private FanCurveDefinition? _coolCurve;
    private FanCurveDefinition? _quietCurve;
    private DateTime _lastFanApplyUtc = DateTime.MinValue;
    private int? _lastCpuFanRequest;
    private int? _lastGpuFanRequest;
    private int _fanDecreaseHoldCount;

    private int? _gpuClockCapMhz;
    private int? _gpuClockCapAppliedMhz;
    private int _clockCapFailCount;
    private int _clockCapBusy;
    private bool _gpuCtgp = true;
    private byte _gpuDState = 1;
    private bool _gpuDynamicBoost = true;
    private int _gpuModeWatts;
    private string _gpuModeStatus = "GPU 대기 중";

    private AppSettings _settings = new();
    private System.Threading.Timer? _sessionTimer;

    private ToolStripMenuItem? _trayItemHud, _trayItemMediaHud, _trayItemFanAuto, _trayItemFanQuiet, _trayItemFanCool;
    private ToolStripMenuItem? _trayItemPowerEco, _trayItemPowerBalanced, _trayItemPowerMax;

    private string _fanError = "";
    private bool _fanCommandBusy;
    private readonly bool _fanSupported;
    private bool _coolMode, _quietMode, _fanOverrideApplied, _closing;
    private int _sensorReadFailCount;

    private PerformanceProfile _currentPowerProfile = PerformanceProfile.Balanced;
    private bool? _wasCharging;
    private PerformanceProfile _lastAcPowerProfile = PerformanceProfile.Balanced;
    private bool _isBatteryLimitActive;
    private string _lastCpuTuningStatus = "";

    private int _cpuPl1Watts, _cpuPl2Watts, _cpuTauSeconds, _amdUvOffset, _tppCpuSimultaneousWatts;
    private bool _tpp250AutoBalance = true;
    private PCoreAffinityService _pCoreAffinity = null!;
    private bool _isInitialSetupRequired;
    private int _uiRefreshBusy;

    [DllImport("user32.dll")] private static extern ushort ReleaseCapture();
    [DllImport("user32.dll")] private static extern uint SendMessage(IntPtr hWnd, uint msg, uint wp, uint lp);
    public static void DragWindow(IntPtr handle) { ReleaseCapture(); SendMessage(handle, 0x112, 0xF012, 0); }

    [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern bool EnumDisplaySettings(string? deviceName, int modeNum, ref DEVMODE devMode);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern int ChangeDisplaySettings(ref DEVMODE devMode, uint flags);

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

    private static class PassiveNvidiaGpuPowerState
    {
        private static readonly Guid DisplayClass = new("4d36e968-e325-11ce-bfc1-08002be10318");

        [StructLayout(LayoutKind.Sequential)]
        private struct DevInfo { public int cbSize; public Guid classGuid; public uint devInst; public IntPtr reserved; }

        [DllImport("setupapi.dll", EntryPoint = "SetupDiGetClassDevsW", SetLastError = true)]
        private static extern IntPtr GetClassDevs(ref Guid classGuid, IntPtr enumerator, IntPtr parent, uint flags);
        [DllImport("setupapi.dll", EntryPoint = "SetupDiEnumDeviceInfo", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool EnumDeviceInfo(IntPtr set, uint index, ref DevInfo data);
        [DllImport("setupapi.dll", EntryPoint = "SetupDiGetDeviceRegistryPropertyW", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetProperty(IntPtr set, ref DevInfo data, uint property, out uint propertyType, [Out] byte[] bytes, uint capacity, out uint required);
        [DllImport("setupapi.dll", EntryPoint = "SetupDiDestroyDeviceInfoList", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool DestroyDeviceInfoList(IntPtr set);

        private static byte[]? ReadProperty(IntPtr set, ref DevInfo info, uint property)
        {
            byte[] bytes = new byte[512];
            return GetProperty(set, ref info, property, out _, bytes, (uint)bytes.Length, out uint required) && required <= bytes.Length
                ? bytes[..(int)required] : null;
        }

        public static bool IsD0()
        {
            try
            {
                Guid display = DisplayClass;
                IntPtr set = GetClassDevs(ref display, IntPtr.Zero, IntPtr.Zero, 0x02);
                if (set == new IntPtr(-1)) return false;
                try
                {
                    for (uint index = 0; index < 64; index++)
                    {
                        DevInfo info = new() { cbSize = Marshal.SizeOf<DevInfo>() };
                        if (!EnumDeviceInfo(set, index, ref info)) break;
                        byte[]? nameBytes = ReadProperty(set, ref info, 0x0C) ?? ReadProperty(set, ref info, 0x00);
                        if (nameBytes == null) continue;
                        string name = Encoding.Unicode.GetString(nameBytes).TrimEnd('\0');
                        bool isDiscrete = (name.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) || name.Contains("GeForce", StringComparison.OrdinalIgnoreCase))
                            && (name.Contains("RTX", StringComparison.OrdinalIgnoreCase) || name.Contains("GTX", StringComparison.OrdinalIgnoreCase) || name.Contains("Laptop", StringComparison.OrdinalIgnoreCase));
                        if (!isDiscrete) continue;

                        byte[]? power = ReadProperty(set, ref info, 0x1E);
                        return power is { Length: >= 8 } && BitConverter.ToUInt32(power, 0) >= 8 && BitConverter.ToUInt32(power, 4) == 1;
                    }
                }
                finally { DestroyDeviceInfoList(set); }
            }
            catch { }
            return false;
        }
    }

    public FormMain()
    {
        InitializeComponent();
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
        ClientSize = MinimumSize = MaximumSize = new Size(720, 560);
        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.CenterScreen;
        ShowInTaskbar = KeyPreview = true;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Color.FromArgb(246, 247, 251);

        _webView = new WebView2 { Dock = DockStyle.Fill };
        Controls.Add(_webView);
        _isBatteryLimitActive = GetHpBatteryHealthManagerStatus();

        Load += async (_, _) =>
        {
            PositionAboveTaskbar();
            if (Environment.TickCount64 < 120_000) await Task.Delay(3000);
            await InitializeWebViewAsync();
            _ = Task.Run(HardwareMonitoringLoop);
        };
        Deactivate += (_, _) => { if (!_closing && !_isPinnedOpen) Hide(); };
        KeyDown += (_, e) => { if (e.KeyCode == Keys.Escape && !_isPinnedOpen) { Hide(); e.Handled = true; } };

        CreateTray();
        _omenKeyService.DiagnosticMessage += AppSettingsStore.Log;
        _omenKeyService.OmenKeyPressed += () => { if (!_closing && !IsDisposed) try { BeginInvoke(ToggleFromOmenKey); } catch { } };
        _omenKeyService.Start();
    }

    private void ToggleFromOmenKey()
    {
        if (Visible && ContainsFocus) { if (!_isPinnedOpen) Hide(); }
        else OpenFromTray();
    }

    private async Task InitializeWebViewAsync()
    {
        try
        {
            if (_webView.CoreWebView2 == null)
            {
                string userData = Path.Combine(CurveDir, "WebView2");
                Directory.CreateDirectory(userData);
                var env = await CoreWebView2Environment.CreateAsync(null, userData, new CoreWebView2EnvironmentOptions { AdditionalBrowserArguments = "--disable-gpu" });
                await _webView.EnsureCoreWebView2Async(env);
                if (IsDisposed || _webView.IsDisposed) return;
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
                .All(f => File.Exists(Path.Combine(webDir, f)));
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
        catch (Exception ex)
        {
            Debug.WriteLine($"WebView2 초기화 실패: {ex}");
            TriggerWebViewRecovery();
        }
    }

    private void OnWebViewProcessFailed(object? sender, CoreWebView2ProcessFailedEventArgs e) => TriggerWebViewRecovery();

    private void OnWebViewNavigationCompleted(object? sender, CoreWebView2NavigationCompletedEventArgs e)
    {
        if (!e.IsSuccess) { TriggerWebViewRecovery(); return; }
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

                BeginInvoke(() =>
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

    private async void TriggerWebViewRecovery()
    {
        if (_isWebViewRebuilding || _closing || IsDisposed) return;
        if (_webViewRetryCount >= 3) { Application.Restart(); Environment.Exit(0); return; }

        _isWebViewRebuilding = true;
        _webViewRetryCount++;
        try
        {
            await Task.Delay(2000);
            if (IsDisposed) return;
            Controls.Remove(_webView);
            _webView.Dispose();
            _webView = new WebView2 { Dock = DockStyle.Fill };
            Controls.Add(_webView);
            await InitializeWebViewAsync();
        }
        catch { }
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
        try { _webView?.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(payload)); } catch { }
    }

    private void RequestUiRefreshOnUiThread()
    {
        if (Visible && !_closing && !IsDisposed)
            try { BeginInvoke(SendUIRefresh); } catch { }
    }

    private bool TryWithWmiLock(int timeoutMs, Action action)
    {
        bool acquired = false;
        try
        {
            Monitor.TryEnter(_wmiLock, timeoutMs, ref acquired);
            if (!acquired) return false;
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
                break;
            case "CHECK_UPDATE": TriggerGitHubUpdateCheck(); break;
            case "OPEN_UPDATE_URL":
                string targetUrl = PayloadString(root);
                if (!targetUrl.StartsWith("https://github.com/nlasdnfkl2/OmenMax16_plus", StringComparison.OrdinalIgnoreCase))
                    targetUrl = "https://github.com/nlasdnfkl2/OmenMax16_plus/releases";
                GitHubUpdateService.OpenReleasePage(targetUrl);
                break;
            case "GET_PCORE_STATUS": PostPCoreModalState(); break;
            case "SET_PROCESS_AFFINITY":
            case "REMOVE_PCORE_PROCESS":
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
                if (string.IsNullOrEmpty(procName)) procName = GetStringProp(root, "processName", "name");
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

                    lock (_settingsLock)
                    {
                        _settings.InitialSetupCompleted = true;
                        _settings.InitialPresetName = presetName;
                    }
                    FirstRunSetupService.MarkSetupCompleted(presetName);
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
                    bool gpuHeavyNow;
                    lock (_stateLock)
                    {
                        float thresholdW = _platform.IsAmd ? 45f : 55f;
                        gpuHeavyNow = _gpuActive && ((_lastGpu.PowerWatts ?? 0f) >= thresholdW || (_lastGpu.UsagePercent ?? 0f) >= 40f);
                    }
                    PersistSettings();
                    SendUIRefresh();
                    ApplyCpuTuningAsync(gpuHeavyNow);
                }
                break;
            case "SET_POWER":
                switch (PayloadString(root))
                {
                    case "efficient": ManualSetPowerProfile(PerformanceProfile.BestPowerEfficiency); break;
                    case "balanced": ManualSetPowerProfile(PerformanceProfile.Balanced); break;
                    case "performance": ManualSetPowerProfile(PerformanceProfile.BestPerformance); break;
                }
                break;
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
        CpuStatus snapCpu; GpuStatus snapGpu; BatteryStatus snapBattery; bool snapGpuActive; HpOmenFanReadings? snapFan; PerformanceProfile snapPowerProfile;
        lock (_stateLock)
        {
            (snapCpu, snapGpu, snapBattery, snapGpuActive, snapFan, snapPowerProfile) =
                (_lastCpu, _lastGpu, _lastBattery, _gpuActive, _lastFan, _currentPowerProfile);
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

        string profileLabel = snapPowerProfile switch
        {
            PerformanceProfile.BestPowerEfficiency => "ECO",
            PerformanceProfile.BestPerformance => "MAX",
            _ => "BALANCED"
        };

        return new HudSnapshot(
            snapCpu.UsagePercent ?? 0, FpsMonitorService.CurrentFps, snapCpu.TemperatureCelsius ?? 0,
            (snapCpu.ClockMHz ?? 0) / 1000f, snapCpu.PowerWatts ?? 0, snapCpu.VoltageVolts,
            snapGpuActive, snapGpuActive ? snapGpu.UsagePercent ?? 0 : 0, snapGpuActive ? snapGpu.TemperatureCelsius ?? 0 : 0,
            snapGpuActive ? (snapGpu.CoreClockMHz ?? 0) / 1000f : 0, snapGpuActive ? snapGpu.PowerWatts ?? 0 : 0,
            cpuRpmOutput, gpuRpmOutput, !cpuMeasured && cpuRpmOutput.HasValue, !gpuMeasured && gpuRpmOutput.HasValue,
            cpuFanPct, gpuFanPct, Math.Clamp(snapBattery.ChargePercent ?? 0, 0, 100),
            ReadBatteryWatts(snapBattery) ?? 0f, snapBattery.IsCharging, profileLabel, GetCurrentDisplayRefreshRate(),
            _gpuPresent, _gpuEnabled, currentGpuStatus, currentGpuWatts);
    }

    private void HandleSetGpuMode(int watts)
    {
        _ = Task.Run(async () =>
        {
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
                await Task.Delay(1500);
            }

            lock (_gpuLimitLock) { _gpuModeWatts = watts; _gpuModeStatus = _gpuActive ? "명령 준비 중" : "GPU 대기 중 · 활성화 시 적용됨"; }
            QueueGpuLimitIfAwake();
            RequestUiRefreshOnUiThread();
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
        PersistSettings();
        AppSettingsStore.Log($"[GPU클럭] 적용 요청: {(mhz?.ToString() ?? "해제")}");
        RequestUiRefreshOnUiThread();

        _ = Task.Run(() =>
        {
            bool ok = _powerLimitService.SetGpuClockCap(mhz, out string msg);
            AppSettingsStore.Log($"[GPU클럭] 결과 ok={ok}: {msg}");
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

    private void InitPersistedSettings()
    {
        bool settingsFileExists = File.Exists(Path.Combine(CurveDir, "settings.json"));
        AppSettings s = AppSettingsStore.Load();
        var loadedRules = s.ToServiceRules().Where(r => r.Mode != CoreAssignmentMode.All).ToList();
        bool hasSavedState = settingsFileExists || s.InitialSetupCompleted || s.LastActiveUtc != DateTime.MinValue;
        _isInitialSetupRequired = !s.InitialSetupCompleted && FirstRunSetupService.IsSetupRequired();

        if (s.SessionActive)
        {
            bool systemForced = WasSystemForceShutdownSince(s.LastActiveUtc);
            AppSettingsStore.Log(systemForced
                ? $"이전 세션이 비정상 종료되었고 시스템 강제 종료가 감지되었습니다 (마지막 활동: {s.LastActiveUtc:u}) — 설정을 유지합니다."
                : $"이전 세션이 비정상 종료되었으나 설정을 유지합니다 (마지막 활동: {s.LastActiveUtc:u}).");
        }

        s.Normalize();
        if (hasSavedState) SyncAffinityRulesToSettings(s, loadedRules);
        s.SessionActive = true;
        s.LastActiveUtc = DateTime.UtcNow;
        AppSettingsStore.Save(s);
        _settings = s;

        _cpuPl1Watts = s.CpuPl1Watts;
        _cpuPl2Watts = s.CpuPl2Watts;
        _cpuTauSeconds = s.CpuTauSeconds;
        _amdUvOffset = s.AmdUvOffset;
        _tpp250AutoBalance = s.Tpp250AutoBalance;
        _tppCpuSimultaneousWatts = s.TppCpuSimultaneousWatts;
        _gpuClockCapMhz = s.GpuClockCapMhz > 0 ? s.GpuClockCapMhz : null;
        _gpuCtgp = s.GpuCtgpEnabled;
        _gpuDynamicBoost = s.GpuDynamicBoostEnabled;
        _gpuModeWatts = _platform.CalculateGpuTargetWatts(_gpuCtgp, _gpuDynamicBoost);

        ApplyCpuTuningSync(gpuHeavy: false);
        _sessionTimer = new System.Threading.Timer(_ => PersistSettings(), null, 30_000, 30_000);
    }

    private void PersistSettings(bool markCleanExit = false)
    {
        lock (_settingsLock)
        {
            _settings.CpuPl1Watts = _cpuPl1Watts;
            _settings.CpuPl2Watts = _cpuPl2Watts;
            _settings.CpuTauSeconds = _cpuTauSeconds;
            _settings.AmdUvOffset = _amdUvOffset;
            _settings.Tpp250AutoBalance = _tpp250AutoBalance;
            _settings.TppCpuSimultaneousWatts = _tppCpuSimultaneousWatts;
            _settings.GpuClockCapMhz = _gpuClockCapMhz ?? 0;
            _settings.GpuCtgpEnabled = _gpuCtgp;
            _settings.GpuDynamicBoostEnabled = _gpuDynamicBoost;
            _settings.LastActiveUtc = DateTime.UtcNow;
            _settings.SessionActive = !markCleanExit;
            _settings.Normalize();
            if (_pCoreAffinity != null) SyncAffinityRulesToSettings(_settings, _pCoreAffinity.GetConfiguredRules());
            AppSettingsStore.Save(_settings);
        }
    }

    private static bool WasSystemForceShutdownSince(DateTime sinceUtc)
    {
        if (sinceUtc == DateTime.MinValue) return false;
        try
        {
            string since = ManagementDateTimeConverter.ToDmtfDateTime(sinceUtc.ToLocalTime());
            string wql = $"SELECT EventCode FROM Win32_NTLogEvent WHERE Logfile='System' AND TimeGenerated >= '{since}' AND (EventCode=41 OR EventCode=6008)";
            bool found = false;
            var task = Task.Run(() => { using var s = new ManagementObjectSearcher(wql); foreach (ManagementBaseObject _ in s.Get()) { found = true; break; } });
            return task.Wait(4000) && found;
        }
        catch { return false; }
    }

    private void HandleSetGpuPower(bool ctgp, bool ppab, int dstate)
    {
        _ = Task.Run(async () =>
        {
            if (!_gpuEnabled && !GpuPowerEnforcer.IsGpuEnabled())
            {
                lock (_gpuLimitLock) { _gpuModeStatus = "GPU 재활성화 중..."; }
                if (GpuPowerEnforcer.SetDiscreteGpuState(true, out _)) _gpuEnabled = true;
                _lastGpuEnabledCheckUtc = DateTime.UtcNow;
                await Task.Delay(1500);
            }

            var requested = new GpuPowerMode(ctgp, ppab, (byte)Math.Clamp(dstate, 1, 4), 87);
            string status = "WMI 응답 지연 (GPU 전력 모드)";
            bool ok = false;
            try
            {
                TryWithWmiLock(4000, () => ok = _gpuPower.TrySet(requested, out _, out status));
            }
            catch (Exception ex) { status = $"GPU 전력 모드 오류: {ex.Message}"; }

            lock (_gpuLimitLock)
            {
                if (ok)
                {
                    _gpuCtgp = requested.Ctgp;
                    _gpuDynamicBoost = requested.Ppab;
                    _gpuDState = requested.DState;
                    _gpuModeWatts = _platform.CalculateGpuTargetWatts(_gpuCtgp, _gpuDynamicBoost);
                }
                else if (_gpuModeWatts < 0) _gpuModeWatts = _platform.GpuProfile.BaseNoCtgpWatts;
                _gpuModeStatus = status;
            }
            PersistSettings();
            RequestUiRefreshOnUiThread();
        });
    }

    private async Task HardwareMonitoringLoop()
    {
        try { _hwMonitor ??= new HardwareCombinedMonitoringService(); _battery ??= new BatteryMonitoringService(); }
        catch (Exception ex) { Debug.WriteLine($"센서 초기화 실패: {ex}"); }

        try
        {
            var desiredMode = new GpuPowerMode(_gpuCtgp, _gpuDynamicBoost, 1, 87);
            if (_gpuPower.TryGet(out GpuPowerMode cur, out _))
            {
                if (cur.Ctgp != desiredMode.Ctgp || cur.Ppab != desiredMode.Ppab)
                {
                    _ = _gpuPower.TrySet(desiredMode, out var rb, out _);
                    if (rb.HasValue) cur = rb.Value;
                }
                lock (_gpuLimitLock)
                {
                    _gpuCtgp = cur.Ctgp;
                    _gpuDynamicBoost = cur.Ppab;
                    _gpuDState = cur.DState;
                    _gpuModeWatts = _platform.CalculateGpuTargetWatts(_gpuCtgp, _gpuDynamicBoost);
                }
            }
        }
        catch { }

        while (!_monitoringCts.IsCancellationRequested)
        {
            try
            {
                PerformHardwarePolling();
                float cpuW, gpuW, gpuUsage; bool isGpuActive;
                lock (_stateLock)
                {
                    (cpuW, isGpuActive, gpuW, gpuUsage) = (_lastCpu.PowerWatts ?? 0f, _gpuActive, _lastGpu.PowerWatts ?? 0f, _lastGpu.UsagePercent ?? 0f);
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
                HandlePowerStateAutoTransition(_lastBattery.IsAcConnected);
                if (isGpuActive) QueueGpuLimitIfAwake();
                RequestUiRefreshOnUiThread();
            }
            catch (Exception ex) { Debug.WriteLine($"루프 오류: {ex}"); }

            try { await Task.Delay(1000, _monitoringCts.Token); } catch { break; }
        }
    }

    private void PerformHardwarePolling()
    {
        BatteryStatus newBattery = _lastBattery;
        try { if (_battery != null) newBattery = _battery.ReadStatus(); } catch { }

        bool d0 = PassiveNvidiaGpuPowerState.IsD0();
        _gpuD0Samples = d0 ? Math.Min(_gpuD0Samples + 1, 2) : 0;
        bool shouldMonitorGpu = _gpuD0Samples >= 2 && d0;

        CpuStatus newCpu = _lastCpu;
        GpuStatus newGpu = new();
        bool newGpuActive = false;

        if (_hwMonitor != null)
        {
            var (c, g) = _hwMonitor.ReadStatus(shouldMonitorGpu);
            if (string.IsNullOrWhiteSpace(c.Name) || c.Name == Environment.MachineName) c.Name = _platform.CpuFullName;
            (c.Pl1LimitWatts, c.Pl2LimitWatts) = _platform.IsAmd
                ? AmdCpuTuningService.ReadCurrentPowerLimits()
                : IntelCpuTuningService.ReadCurrentPowerLimits();
            newCpu = c;

            if (shouldMonitorGpu && g.IsHardwareAvailable && g.IsDiscrete)
            {
                if (string.IsNullOrWhiteSpace(g.Name)) g.Name = _platform.DiscreteGpuFullName;
                newGpu = g;
                newGpuActive = true;
            }
        }

        HpOmenFanReadings? newFan = null;
        string currentFanError = "";

        if (_fanSupported)
        {
            try
            {
                if (!TryWithWmiLock(500, () =>
                {
                    if (_fanController.TryReadState(out var reading, out var readError)) newFan = reading;
                    else currentFanError = $"팬 읽기 실패: {readError}";
                    ReapplyFanControlIfNeeded(newCpu, newGpu, ref currentFanError, ref newFan);
                }))
                {
                    currentFanError = "WMI 응답 지연 (팬)";
                }
            }
            catch (Exception ex) { currentFanError = $"WMI 오류: {ex.Message}"; }
        }

        lock (_stateLock)
        {
            _lastCpu = newCpu;
            _lastBattery = newBattery;
            _gpuActive = newGpuActive;
            _lastGpu = newGpu;
            if (newFan != null) _lastFan = newFan;

            if (!string.IsNullOrEmpty(currentFanError)) _fanError = currentFanError;
            else if (_fanError == "WMI 응답 지연 (팬)" || _fanError.StartsWith("팬 읽기 실패")) _fanError = "";
        }

        if (!newGpuActive)
        {
            lock (_gpuLimitLock)
            {
                _gpuClockCapAppliedMhz = null;
                _clockCapFailCount = 0;
                if (!_gpuModeStatus.Contains("적용 완료") && !_gpuModeStatus.Contains("비활성화됨") && !_gpuModeStatus.Contains("재활성화")
                    && !_gpuModeStatus.Contains("적용 중") && !_gpuModeStatus.Contains("실패"))
                    _gpuModeStatus = "GPU 대기 중 · 활성화 시 적용됨";
            }
        }
    }

    private void SendUIRefresh()
    {
        if (_closing || _webView?.CoreWebView2 == null || !Visible || Interlocked.CompareExchange(ref _uiRefreshBusy, 1, 0) != 0) return;

        _ = Task.Run(() =>
        {
            try
            {
                object payload = BuildUiPayload();
                if (!_closing && !IsDisposed)
                    BeginInvoke(() => { if (!_closing && !IsDisposed) PostToWeb(payload); });
            }
            catch (Exception ex) { AppSettingsStore.Log($"UI 갱신 페이로드 생성 실패: {ex.Message}"); }
            finally { Interlocked.Exchange(ref _uiRefreshBusy, 0); }
        });
    }

    private object BuildUiPayload()
    {
        HudSnapshot snap = BuildSnapshot();
        string snapFanError, cpuSensorName, gpuSensorName; bool snapCoolMode, snapQuietMode;
        lock (_stateLock)
        {
            (snapFanError, snapCoolMode, snapQuietMode, cpuSensorName, gpuSensorName) =
                (_fanError, _coolMode, _quietMode, _lastCpu.Name, _lastGpu.Name);
        }

        bool snapGpuBoost, snapGpuCtgp; byte snapGpuDState; int snapClockCap, snapClockCapApplied;
        lock (_gpuLimitLock)
        {
            (snapGpuBoost, snapGpuCtgp, snapGpuDState, snapClockCap, snapClockCapApplied) =
                (_gpuDynamicBoost, _gpuCtgp, _gpuDState, _gpuClockCapMhz ?? 0, _gpuClockCapAppliedMhz ?? 0);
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
                powerProfile = snap.PowerProfileLabel switch { "ECO" => "efficient", "MAX" => "performance", _ => "balanced" },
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

    private void HandlePowerStateAutoTransition(bool isAcOnline)
    {
        if (_wasCharging == isAcOnline) return;
        ApplyPowerProfileInternal(isAcOnline ? _lastAcPowerProfile : PerformanceProfile.BestPowerEfficiency);
        ApplyDisplayRefreshRate(isAcOnline ? 240u : 60u);
        _wasCharging = isAcOnline;
    }

    private void ManualSetPowerProfile(PerformanceProfile prof)
    {
        ApplyPowerProfileInternal(prof);
        if (_lastBattery.IsAcConnected) _lastAcPowerProfile = prof;
        ApplyDisplayRefreshRate(prof == PerformanceProfile.BestPowerEfficiency ? 60u : 240u);

        HpOmenPerformanceMode omenMode = prof switch
        {
            PerformanceProfile.BestPowerEfficiency => HpOmenPerformanceMode.Cool,
            PerformanceProfile.BestPerformance => HpOmenPerformanceMode.Performance,
            _ => HpOmenPerformanceMode.Default
        };
        _ = Task.Run(() => { try { TryWithWmiLock(2000, () => { byte[] p = new byte[128]; p[0] = (byte)omenMode; _ = _biosTransport.Invoke(0x00020008, 0x1A, 128, p); }); } catch { } });
        SendUIRefresh();
    }

    private void ApplyPowerProfileInternal(PerformanceProfile prof)
    {
        if (_powerProfile.TrySet(prof, out _)) lock (_stateLock) { _currentPowerProfile = prof; }
    }

    private static bool GetHpBatteryHealthManagerStatus()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\hp\InstrumentedBIOS", "SELECT * FROM HP_BIOSSetting WHERE Name LIKE '%Battery Health%'");
            foreach (ManagementObject obj in searcher.Get())
            {
                string target = obj["CurrentValue"]?.ToString() ?? obj["Value"]?.ToString() ?? "";
                if (target.Contains("On", StringComparison.OrdinalIgnoreCase) && !target.Contains("Off", StringComparison.OrdinalIgnoreCase)) return true;
                if (target.Contains("Off", StringComparison.OrdinalIgnoreCase)) return false;
            }
        }
        catch { }
        return BatteryHelpers.GetBatteryChargeLimitState() ?? false;
    }

    private void ToggleHpBatteryHealthManager()
    {
        _ = Task.Run(() =>
        {
            try
            {
                bool currentStatus = GetHpBatteryHealthManagerStatus();
                string targetValue = currentStatus ? "Maximize my battery health Off" : "Maximize my battery health On";
                bool success = false;
                try
                {
                    using var searcher = new ManagementObjectSearcher(@"root\hp\InstrumentedBIOS", "SELECT * FROM HP_BIOSSettingInterface");
                    foreach (ManagementObject obj in searcher.Get())
                    {
                        using var inParams = obj.GetMethodParameters("SetBIOSSetting");
                        inParams["Name"] = "Battery Health Manager";
                        inParams["Value"] = targetValue;
                        inParams["Password"] = "<utf-16/>";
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
        try
        {
            DEVMODE dm = new() { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            if (EnumDisplaySettings(null, -1, ref dm)) return dm.dmDisplayFrequency;
        }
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
        bool isCoolMode, isQuietMode, overrideApplied;
        FanCurveDefinition? coolCurve, quietCurve;
        lock (_stateLock)
        {
            (isCoolMode, isQuietMode, overrideApplied, coolCurve, quietCurve) =
                (_coolMode, _quietMode, _fanOverrideApplied, _coolCurve, _quietCurve);
        }

        // AUTO 모드: 수동 팬 제어를 중단하고 BIOS 기본 제어(프로그램 종료 시와 동일)로 복귀
        if (!isCoolMode && !isQuietMode)
        {
            if (overrideApplied)
            {
                if (_fanController.TrySetAuto(out _, out var autoError))
                {
                    lock (_stateLock)
                    {
                        _fanOverrideApplied = false;
                        _lastCpuFanRequest = null;
                        _lastGpuFanRequest = null;
                    }
                }
                else
                {
                    fanErrorMsg = $"AUTO 복귀 실패: {autoError}";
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

        int cpuPercent = Math.Clamp(InterpolateCurve(cpuPoints, cpuTemp ?? gpuTemp!.Value), 0, 100);
        int gpuPercent = Math.Clamp(InterpolateCurve(gpuPoints, gpuTemp ?? cpuTemp!.Value), 0, 100);
        cpuPercent = gpuPercent = Math.Max(cpuPercent, gpuPercent);

        int? prevCpu, prevGpu; bool prevApplied;
        lock (_stateLock) { (prevCpu, prevGpu, prevApplied) = (_lastCpuFanRequest, _lastGpuFanRequest, _fanOverrideApplied); }

        bool keepAliveDue = !prevApplied || (now - _lastFanApplyUtc >= TimeSpan.FromSeconds(25));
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
            lock (_stateLock) { _lastCpuFanRequest = cpuPercent; _lastGpuFanRequest = gpuPercent; _fanOverrideApplied = true; }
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
        if (_webView.CoreWebView2 == null) return;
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
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(new FanCurveFile { Cpu = validCpu, Gpu = validGpu }));
                File.Move(temp, path, true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }

            lock (_stateLock)
            {
                var def = new FanCurveDefinition(validCpu, validGpu);
                if (quiet) { _quietCurve = def; _quietMode = true; _coolMode = false; }
                else { _coolCurve = def; _coolMode = true; _quietMode = false; }
                _lastFanApplyUtc = DateTime.MinValue;
                _lastCpuFanRequest = _lastGpuFanRequest = null;
                _fanError = string.Empty;
            }
            PostToWeb(new { cmd = "CURVE_SAVE_RESULT", ok = true, error = "" });
            SendUIRefresh();
        }
        catch (Exception ex) { PostToWeb(new { cmd = "CURVE_SAVE_RESULT", ok = false, error = ex.Message }); }
    }

    private void SetFanModeState(bool cool, bool quiet)
    {
        lock (_stateLock)
        {
            _coolMode = cool;
            _quietMode = quiet;
            _lastCpuFanRequest = _lastGpuFanRequest = null;
            _fanDecreaseHoldCount = 0;
            _lastFanApplyUtc = DateTime.MinValue;
            _fanError = string.Empty;
        }
    }

    private async void ApplyPreset(HpOmenFanPreset preset)
    {
        if (!_fanSupported)
        {
            lock (_stateLock) { _fanError = "팬 인터페이스 미지원"; }
            SendUIRefresh();
            return;
        }

        if (preset == HpOmenFanPreset.Auto)
        {
            SetFanModeState(cool: false, quiet: false);
            SendUIRefresh();

            if (_fanCommandBusy) return;
            _fanCommandBusy = true;
            try
            {
                await Task.Run(() =>
                {
                    if (!TryWithWmiLock(4000, () =>
                    {
                        if (_fanController.TrySetAuto(out _, out var error))
                            lock (_stateLock) { _fanOverrideApplied = false; _fanError = string.Empty; }
                        else
                            lock (_stateLock) { _fanError = $"AUTO 실패: {error}"; }
                    }))
                    {
                        lock (_stateLock) { _fanError = "WMI AUTO 실패: 락 획득 시간 초과"; }
                    }
                });
            }
            finally
            {
                _fanCommandBusy = false;
                RequestUiRefreshOnUiThread();
            }
            return;
        }

        SetFanModeState(cool: preset == HpOmenFanPreset.Performance, quiet: preset == HpOmenFanPreset.Quiet);
        SendUIRefresh();
    }

    private void CreateTray()
    {
        ContextMenuStrip tm = new();
        tm.Items.Add("열기", null, (_, _) => OpenFromTray());

        _trayItemMediaHud = new ToolStripMenuItem("뮤직 / 영상 컨트롤", null, (_, _) => ToggleOverlay(ref _mediaHud, () => new FormMediaHud(_isDarkTheme)));
        _trayItemHud = new ToolStripMenuItem("게임 오버레이 HUD", null, (_, _) => ToggleOverlay(ref _hud, () => new FormGameHud(this, _isDarkTheme)));
        _trayItemFanAuto = new ToolStripMenuItem("팬: AUTO (BIOS 기본)", null, (_, _) => ApplyPreset(HpOmenFanPreset.Auto));
        _trayItemFanQuiet = new ToolStripMenuItem("팬: QUIET (동기화)", null, (_, _) => ApplyPreset(HpOmenFanPreset.Quiet));
        _trayItemFanCool = new ToolStripMenuItem("팬: COOL (동기화)", null, (_, _) => ApplyPreset(HpOmenFanPreset.Performance));
        _trayItemPowerEco = new ToolStripMenuItem("전원: ECO (저전력)", null, (_, _) => ManualSetPowerProfile(PerformanceProfile.BestPowerEfficiency));
        _trayItemPowerBalanced = new ToolStripMenuItem("전원: BALANCED (균형)", null, (_, _) => ManualSetPowerProfile(PerformanceProfile.Balanced));
        _trayItemPowerMax = new ToolStripMenuItem("전원: MAX (고성능)", null, (_, _) => ManualSetPowerProfile(PerformanceProfile.BestPerformance));

        tm.Items.AddRange([
            _trayItemMediaHud, _trayItemHud, new ToolStripSeparator(),
            _trayItemFanAuto, _trayItemFanQuiet, _trayItemFanCool, new ToolStripSeparator(),
            _trayItemPowerEco, _trayItemPowerBalanced, _trayItemPowerMax, new ToolStripSeparator()
        ]);
        tm.Items.Add("종료", null, (_, _) => { _closing = true; Application.Exit(); });
        tm.Opening += (_, _) => UpdateTrayChecks();

        _tray = new NotifyIcon { Icon = SystemIcons.Application, Text = _platform.PlatformFamily, ContextMenuStrip = tm, Visible = true };
        _tray.MouseClick += (_, ea) =>
        {
            if (ea.Button == MouseButtons.Left)
            {
                if (Visible && !_isPinnedOpen) Hide();
                else OpenFromTray();
            }
        };
    }

    private void UpdateTrayChecks()
    {
        bool cool, quiet; PerformanceProfile prof;
        lock (_stateLock) { (cool, quiet, prof) = (_coolMode, _quietMode, _currentPowerProfile); }
        if (_trayItemHud != null) _trayItemHud.Checked = _hud is { IsDisposed: false, Visible: true };
        if (_trayItemMediaHud != null) _trayItemMediaHud.Checked = _mediaHud is { IsDisposed: false, Visible: true };
        if (_trayItemFanAuto != null) _trayItemFanAuto.Checked = !cool && !quiet;
        if (_trayItemFanQuiet != null) _trayItemFanQuiet.Checked = quiet;
        if (_trayItemFanCool != null) _trayItemFanCool.Checked = cool;
        if (_trayItemPowerEco != null) _trayItemPowerEco.Checked = prof == PerformanceProfile.BestPowerEfficiency;
        if (_trayItemPowerBalanced != null) _trayItemPowerBalanced.Checked = prof == PerformanceProfile.Balanced;
        if (_trayItemPowerMax != null) _trayItemPowerMax.Checked = prof == PerformanceProfile.BestPerformance;
    }

    private void OpenFromTray() { PositionAboveTaskbar(); Show(); Activate(); BringToFront(); SendUIRefresh(); }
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
        _closing = true;
        _sessionTimer?.Dispose();
        PersistSettings(markCleanExit: true);
        FpsMonitorService.Shutdown();
        IntelCpuTuningService.Shutdown();
        AmdCpuTuningService.Shutdown();
        _monitoringCts.Cancel();
        _omenKeyService.Dispose();
        _updateService.Dispose();

        _hud?.Close(); _hud = null;
        _mediaHud?.Close(); _mediaHud = null;

        Task.Run(() => TryWithWmiLock(1500, () =>
        {
            bool overrideApplied;
            lock (_stateLock) { overrideApplied = _fanOverrideApplied; }
            if (overrideApplied) _fanController.TrySetAuto(out _);
        })).Wait(2000);

        _hwMonitor?.Dispose();
        _biosTransport.ResetConnection();
        _tray?.Dispose();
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