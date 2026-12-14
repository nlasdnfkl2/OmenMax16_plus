using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using Microsoft.Win32;

namespace OmenMax16_plus
{
    public partial class FormMain : Form
    {
        private const string CurrentAppVersion = "2.1.1";
        private const string GitHubRepoApiUrl = "https://api.github.com/repos/nlasdnfkl2/OmenMax16_plus/releases/latest";
        private const string GitHubReleasesFallbackUrl = "https://github.com/nlasdnfkl2/OmenMax16_plus/releases";
        private const string TaskName = "OmenMax16_Plus_AutoStart";

        private static readonly HttpClient SharedHttpClient = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(10)
        };

        private static readonly string ConfigDirectory = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "OmenMax16_plus");

        private static readonly string PowerPresetsFilePath = Path.Combine(ConfigDirectory, "power-presets.json");
        private static readonly string FanCurveFilePath = Path.Combine(ConfigDirectory, "fan-curve.json");
        private static readonly string QuietFanCurveFilePath = Path.Combine(ConfigDirectory, "quiet-fan-curve.json");

        private const int DefaultCpuMinWatts = 15;
        private const int DefaultCpuMaxWatts = 140;
        private const int DefaultGpuMinWatts = 35;
        private const int DefaultGpuMaxWatts = 175;

        private WebView2 _webView;
        private NotifyIcon _trayIcon;
        private ContextMenuStrip _trayMenu;
        private bool _isWebViewReady;
        private bool _isExiting;

        private CancellationTokenSource _monitoringCts;
        private Task _hardwareLoopTask;
        private Task _processLoopTask;
        private readonly SemaphoreSlim _pollingSemaphore = new SemaphoreSlim(1, 1);

        // WMI / Hardware cache
        private ManagementScope _wmiScope;
        private readonly object _wmiLock = new object();
        private bool _hasLoggedWmiError;
        private bool _hasLoggedPerfCounterError;
        private PerformanceCounter _cpuCounter;
        private PerformanceCounter _gpu3dCounter;
        private PerformanceCounter _gpuCopyCounter;
        private PerformanceCounter _gpuVideoCounter;
        private PerformanceCounter _gpuComputeCounter;

        // Platform & Power limits
        private string _detectedPlatform = "Intel / NVIDIA Platform";
        private int _cpuMinWatts = DefaultCpuMinWatts;
        private int _cpuMaxWatts = DefaultCpuMaxWatts;
        private int _gpuMinWatts = DefaultGpuMinWatts;
        private int _gpuMaxWatts = DefaultGpuMaxWatts;

        // Current telemetry & settings state
        private double _cpuUsage;
        private double _cpuTempC = 48.0;
        private double _cpuPowerW = 18.0;
        private int _cpuClockMhz = 2400;

        private double _gpuUsage;
        private double _gpuTempC = 44.0;
        private double _gpuPowerW = 12.0;
        private int _gpuClockMhz = 1200;

        private double _memoryUsage;
        private double _memoryUsedGb;
        private double _memoryTotalGb = 32.0;

        private int _fan1Rpm;
        private int _fan2Rpm;
        private int _fan1Duty = 28;
        private int _fan2Duty = 28;
        private string _fanMode = "AUTO"; // AUTO | MANUAL | QUIET | MAX
        private string _performanceMode = "BALANCED"; // ECO | BALANCED | MAX
        private int _cpuPl1Watts = 65;
        private int _cpuPl2Watts = 115;
        private int _gpuTgpWatts = 115;
        private bool _autoApplyOnStart = true;

        private Dictionary<string, PowerPresetConfig> _powerPresets;
        private List<FanCurvePoint> _fanCurve;
        private List<FanCurvePoint> _quietFanCurve;

        // Process & Affinity management
        private readonly ConcurrentDictionary<int, int> _processAffinityMap = new ConcurrentDictionary<int, int>();
        private readonly object _processListLock = new object();
        private List<ProcessSnapshotItem> _latestProcessList = new List<ProcessSnapshotItem>();
        private int _logicalCoreCount = Math.Max(1, Environment.ProcessorCount);

        // Latest update info
        private UpdateCheckResult _latestUpdateInfo = new UpdateCheckResult
        {
            CurrentVersion = CurrentAppVersion,
            LatestVersion = CurrentAppVersion,
            HasUpdate = false,
            ReleaseUrl = GitHubReleasesFallbackUrl,
            ReleaseName = $"v{CurrentAppVersion}",
            PublishedAt = "",
            ReleaseNotes = ""
        };

        private sealed class PowerPresetConfig
        {
            public string Mode { get; set; } = "BALANCED";
            public int CpuPl1 { get; set; } = 65;
            public int CpuPl2 { get; set; } = 115;
            public int GpuTgp { get; set; } = 115;
            public string FanMode { get; set; } = "AUTO";
        }

        private sealed class FanCurvePoint
        {
            public int Temp { get; set; }
            public int Duty { get; set; }
        }

        private sealed class ProcessSnapshotItem
        {
            public int Pid { get; set; }
            public string Name { get; set; } = string.Empty;
            public double CpuPercent { get; set; }
            public double MemoryMb { get; set; }
            public int AffinityMask { get; set; }
            public string PinnedMode { get; set; } = "NONE";
            public bool IsSystemProtected { get; set; }
        }

        private sealed class UpdateCheckResult
        {
            public string CurrentVersion { get; set; } = CurrentAppVersion;
            public string LatestVersion { get; set; } = CurrentAppVersion;
            public bool HasUpdate { get; set; }
            public string ReleaseUrl { get; set; } = GitHubReleasesFallbackUrl;
            public string ReleaseName { get; set; } = $"v{CurrentAppVersion}";
            public string PublishedAt { get; set; } = string.Empty;
            public string ReleaseNotes { get; set; } = string.Empty;
        }

        #region Win32 P/Invoke
        [DllImport("kernel32.dll", SetLastError = true)]
        private static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, int dwProcessId);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GetProcessAffinityMask(IntPtr hProcess, out UIntPtr lpProcessAffinityMask, out UIntPtr lpSystemAffinityMask);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool SetProcessAffinityMask(IntPtr hProcess, UIntPtr dwProcessAffinityMask);

        [DllImport("kernel32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool CloseHandle(IntPtr hObject);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern uint GetSystemFirmwareTable(uint firmwareTableProviderSignature, uint firmwareTableID, IntPtr pFirmwareTableBuffer, uint bufferSize);

        private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        private const uint PROCESS_SET_QUOTA = 0x0100;
        private const uint PROCESS_SET_INFORMATION = 0x0200;
        private const uint PROCESS_VM_READ = 0x0010;
        private const uint RSMB_SIGNATURE = 0x52534D42; // 'RSMB'
        #endregion

        public FormMain()
        {
            InitializeComponent();
            ConfigureForm();
            InitializeConfigStore();
            DetectPlatformAndLimits();
            InitializePerformanceCounters();
            InitializeTrayIcon();
        }

        private void ConfigureForm()
        {
            Text = $"OMEN MAX 16 PLUS // v{CurrentAppVersion}";
            Size = new Size(1360, 860);
            MinimumSize = new Size(1024, 680);
            StartPosition = FormStartPosition.CenterScreen;
            BackColor = Color.FromArgb(11, 13, 18);

            _webView = new WebView2
            {
                Dock = DockStyle.Fill,
                DefaultBackgroundColor = Color.FromArgb(11, 13, 18)
            };

            Controls.Add(_webView);
            Load += FormMain_Load;
            FormClosing += FormMain_FormClosing;
        }

        private void InitializeConfigStore()
        {
            Directory.CreateDirectory(ConfigDirectory);

            _powerPresets = CreateDefaultPowerPresets();
            _fanCurve = CreateDefaultFanCurve();
            _quietFanCurve = CreateDefaultQuietFanCurve();

            if (File.Exists(PowerPresetsFilePath))
            {
                try
                {
                    string json = File.ReadAllText(PowerPresetsFilePath, Encoding.UTF8);
                    var loaded = JsonSerializer.Deserialize<Dictionary<string, PowerPresetConfig>>(json);
                    if (loaded != null && loaded.Count > 0)
                    {
                        foreach (var kv in loaded)
                        {
                            if (!string.IsNullOrWhiteSpace(kv.Key) && kv.Value != null)
                            {
                                _powerPresets[kv.Key.ToUpperInvariant()] = SanitizePreset(kv.Value);
                            }
                        }
                    }
                }
                catch (Exception ex)
                {
                    AppendLog($"[WARN] power-presets.json 로드 실패, 기본값 사용: {ex.Message}");
                }
            }
            else
            {
                SavePowerPresetsToDisk();
            }

            if (File.Exists(FanCurveFilePath))
            {
                try
                {
                    string json = File.ReadAllText(FanCurveFilePath, Encoding.UTF8);
                    var loaded = JsonSerializer.Deserialize<List<FanCurvePoint>>(json);
                    if (loaded != null && loaded.Count >= 2)
                    {
                        _fanCurve = SanitizeFanCurve(loaded);
                    }
                }
                catch (Exception ex)
                {
                    AppendLog($"[WARN] fan-curve.json 로드 실패, 기본값 사용: {ex.Message}");
                }
            }
            else
            {
                SaveFanCurveToDisk(FanCurveFilePath, _fanCurve);
            }

            if (File.Exists(QuietFanCurveFilePath))
            {
                try
                {
                    string json = File.ReadAllText(QuietFanCurveFilePath, Encoding.UTF8);
                    var loaded = JsonSerializer.Deserialize<List<FanCurvePoint>>(json);
                    if (loaded != null && loaded.Count >= 2)
                    {
                        _quietFanCurve = SanitizeFanCurve(loaded);
                    }
                }
                catch (Exception ex)
                {
                    AppendLog($"[WARN] quiet-fan-curve.json 로드 실패, 기본값 사용: {ex.Message}");
                }
            }
            else
            {
                SaveFanCurveToDisk(QuietFanCurveFilePath, _quietFanCurve);
            }

            if (_powerPresets.TryGetValue("BALANCED", out var bal))
            {
                _cpuPl1Watts = bal.CpuPl1;
                _cpuPl2Watts = bal.CpuPl2;
                _gpuTgpWatts = bal.GpuTgp;
                _fanMode = bal.FanMode;
            }
        }

        private Dictionary<string, PowerPresetConfig> CreateDefaultPowerPresets()
        {
            int ecoPl1 = Clamp(_cpuMinWatts + 10, _cpuMinWatts, _cpuMaxWatts);
            int ecoPl2 = Clamp(_cpuMinWatts + 25, ecoPl1, _cpuMaxWatts);
            int ecoGpu = Clamp(_gpuMinWatts + 20, _gpuMinWatts, _gpuMaxWatts);

            int balPl1 = Clamp(65, _cpuMinWatts, _cpuMaxWatts);
            int balPl2 = Clamp(115, balPl1, _cpuMaxWatts);
            int balGpu = Clamp(115, _gpuMinWatts, _gpuMaxWatts);

            int maxPl1 = Clamp(_cpuMaxWatts - 15, _cpuMinWatts, _cpuMaxWatts);
            int maxPl2 = _cpuMaxWatts;
            int maxGpu = _gpuMaxWatts;

            return new Dictionary<string, PowerPresetConfig>(StringComparer.OrdinalIgnoreCase)
            {
                ["ECO"] = new PowerPresetConfig
                {
                    Mode = "ECO",
                    CpuPl1 = ecoPl1,
                    CpuPl2 = ecoPl2,
                    GpuTgp = ecoGpu,
                    FanMode = "QUIET"
                },
                ["BALANCED"] = new PowerPresetConfig
                {
                    Mode = "BALANCED",
                    CpuPl1 = balPl1,
                    CpuPl2 = balPl2,
                    GpuTgp = balGpu,
                    FanMode = "AUTO"
                },
                ["MAX"] = new PowerPresetConfig
                {
                    Mode = "MAX",
                    CpuPl1 = maxPl1,
                    CpuPl2 = maxPl2,
                    GpuTgp = maxGpu,
                    FanMode = "MAX"
                }
            };
        }

        private static List<FanCurvePoint> CreateDefaultFanCurve() => new List<FanCurvePoint>
        {
            new FanCurvePoint { Temp = 40, Duty = 25 },
            new FanCurvePoint { Temp = 55, Duty = 40 },
            new FanCurvePoint { Temp = 70, Duty = 60 },
            new FanCurvePoint { Temp = 85, Duty = 82 },
            new FanCurvePoint { Temp = 95, Duty = 100 }
        };

        private static List<FanCurvePoint> CreateDefaultQuietFanCurve() => new List<FanCurvePoint>
        {
            new FanCurvePoint { Temp = 45, Duty = 18 },
            new FanCurvePoint { Temp = 60, Duty = 28 },
            new FanCurvePoint { Temp = 75, Duty = 42 },
            new FanCurvePoint { Temp = 88, Duty = 62 },
            new FanCurvePoint { Temp = 98, Duty = 85 }
        };

        private PowerPresetConfig SanitizePreset(PowerPresetConfig cfg)
        {
            int pl1 = Clamp(cfg.CpuPl1, _cpuMinWatts, _cpuMaxWatts);
            int pl2 = Clamp(cfg.CpuPl2, pl1, _cpuMaxWatts);
            int gpu = Clamp(cfg.GpuTgp, _gpuMinWatts, _gpuMaxWatts);
            string fan = NormalizeFanMode(cfg.FanMode);
            string mode = NormalizePerformanceMode(cfg.Mode);

            return new PowerPresetConfig
            {
                Mode = mode,
                CpuPl1 = pl1,
                CpuPl2 = pl2,
                GpuTgp = gpu,
                FanMode = fan
            };
        }

        private static List<FanCurvePoint> SanitizeFanCurve(IEnumerable<FanCurvePoint> points)
        {
            var cleaned = points
                .Where(p => p != null)
                .Select(p => new FanCurvePoint
                {
                    Temp = Clamp(p.Temp, 20, 110),
                    Duty = Clamp(p.Duty, 0, 100)
                })
                .OrderBy(p => p.Temp)
                .ToList();

            if (cleaned.Count < 2)
            {
                return CreateDefaultFanCurve();
            }

            return cleaned;
        }

        private void SavePowerPresetsToDisk()
        {
            try
            {
                string json = JsonSerializer.Serialize(_powerPresets, new JsonSerializerOptions { WriteIndented = true });
                WriteFileAtomically(PowerPresetsFilePath, json);
            }
            catch (Exception ex)
            {
                AppendLog($"[ERROR] power-presets.json 저장 실패: {ex.Message}");
            }
        }

        private void SaveFanCurveToDisk(string filePath, List<FanCurvePoint> curve)
        {
            try
            {
                string json = JsonSerializer.Serialize(curve, new JsonSerializerOptions { WriteIndented = true });
                WriteFileAtomically(filePath, json);
            }
            catch (Exception ex)
            {
                AppendLog($"[ERROR] 팬 커브 저장 실패 ({Path.GetFileName(filePath)}): {ex.Message}");
            }
        }

        private static void WriteFileAtomically(string targetPath, string content)
        {
            string tempPath = targetPath + ".tmp";
            File.WriteAllText(tempPath, content, Encoding.UTF8);
            if (File.Exists(targetPath))
            {
                File.Replace(tempPath, targetPath, null);
            }
            else
            {
                File.Move(tempPath, targetPath);
            }
        }

        private void DetectPlatformAndLimits()
        {
            string cpuName = GetProcessorNameFromRegistry();
            string smbiosText = ReadSmbiosTextSafe();
            string combined = $"{cpuName} {smbiosText}".ToUpperInvariant();

            bool isRyzen = combined.Contains("RYZEN") || combined.Contains("AMD") || combined.Contains("STRIX") || combined.Contains("DRAGON RANGE");
            bool isCoreUltra = combined.Contains("ULTRA") || combined.Contains("ARROW LAKE") || combined.Contains("LUNAR LAKE");

            if (isRyzen)
            {
                _detectedPlatform = "AMD Ryzen / Radeon Platform";
                _cpuMinWatts = 15;
                _cpuMaxWatts = 120;
                _gpuMinWatts = 35;
                _gpuMaxWatts = 175;
            }
            else if (isCoreUltra)
            {
                _detectedPlatform = "Intel Core Ultra / NVIDIA Platform";
                _cpuMinWatts = 15;
                _cpuMaxWatts = 140;
                _gpuMinWatts = 35;
                _gpuMaxWatts = 175;
            }
            else
            {
                _detectedPlatform = "Intel Core / NVIDIA Platform";
                _cpuMinWatts = 15;
                _cpuMaxWatts = 140;
                _gpuMinWatts = 35;
                _gpuMaxWatts = 175;
            }

            _logicalCoreCount = Math.Max(1, Environment.ProcessorCount);
        }

        private static string GetProcessorNameFromRegistry()
        {
            try
            {
                using var key = Registry.LocalMachine.OpenSubKey(@"HARDWARE\DESCRIPTION\System\CentralProcessor\0");
                return key?.GetValue("ProcessorNameString")?.ToString() ?? string.Empty;
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string ReadSmbiosTextSafe()
        {
            try
            {
                uint size = GetSystemFirmwareTable(RSMB_SIGNATURE, 0, IntPtr.Zero, 0);
                if (size == 0)
                {
                    return string.Empty;
                }

                IntPtr buffer = Marshal.AllocHGlobal((int)size);
                try
                {
                    uint read = GetSystemFirmwareTable(RSMB_SIGNATURE, 0, buffer, size);
                    if (read == 0)
                    {
                        return string.Empty;
                    }

                    byte[] bytes = new byte[read];
                    Marshal.Copy(buffer, bytes, 0, (int)read);
                    var sb = new StringBuilder();
                    foreach (byte b in bytes)
                    {
                        if (b >= 32 && b <= 126)
                        {
                            sb.Append((char)b);
                        }
                        else
                        {
                            sb.Append(' ');
                        }
                    }
                    return sb.ToString();
                }
                finally
                {
                    Marshal.FreeHGlobal(buffer);
                }
            }
            catch
            {
                return string.Empty;
            }
        }

        private void InitializePerformanceCounters()
        {
            try
            {
                _cpuCounter = new PerformanceCounter("Processor", "% Processor Time", "_Total", true);
                _cpuCounter.NextValue();
            }
            catch (Exception ex)
            {
                if (!_hasLoggedPerfCounterError)
                {
                    _hasLoggedPerfCounterError = true;
                    AppendLog($"[WARN] CPU PerformanceCounter 초기화 실패: {ex.Message}");
                }
            }

            try
            {
                var category = new PerformanceCounterCategory("GPU Engine");
                string[] instances = category.GetInstanceNames();

                string threeDInst = instances.FirstOrDefault(i => i.IndexOf("engtype_3D", StringComparison.OrdinalIgnoreCase) >= 0);
                string copyInst = instances.FirstOrDefault(i => i.IndexOf("engtype_Copy", StringComparison.OrdinalIgnoreCase) >= 0);
                string videoInst = instances.FirstOrDefault(i => i.IndexOf("engtype_VideoDecode", StringComparison.OrdinalIgnoreCase) >= 0);
                string computeInst = instances.FirstOrDefault(i => i.IndexOf("engtype_Compute", StringComparison.OrdinalIgnoreCase) >= 0);

                if (!string.IsNullOrEmpty(threeDInst))
                {
                    _gpu3dCounter = new PerformanceCounter("GPU Engine", "Utilization Percentage", threeDInst, true);
                    _gpu3dCounter.NextValue();
                }
                if (!string.IsNullOrEmpty(copyInst))
                {
                    _gpuCopyCounter = new PerformanceCounter("GPU Engine", "Utilization Percentage", copyInst, true);
                    _gpuCopyCounter.NextValue();
                }
                if (!string.IsNullOrEmpty(videoInst))
                {
                    _gpuVideoCounter = new PerformanceCounter("GPU Engine", "Utilization Percentage", videoInst, true);
                    _gpuVideoCounter.NextValue();
                }
                if (!string.IsNullOrEmpty(computeInst))
                {
                    _gpuComputeCounter = new PerformanceCounter("GPU Engine", "Utilization Percentage", computeInst, true);
                    _gpuComputeCounter.NextValue();
                }
            }
            catch
            {
                // GPU Engine 카운터 미지원 환경에서는 안전하게 폴백
            }
        }

        private void InitializeTrayIcon()
        {
            _trayMenu = new ContextMenuStrip();
            _trayMenu.Items.Add("열기", null, (_, __) => RestoreFromTray());
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add("ECO 모드", null, (_, __) => ApplyPerformanceModeFromTray("ECO"));
            _trayMenu.Items.Add("BALANCED 모드", null, (_, __) => ApplyPerformanceModeFromTray("BALANCED"));
            _trayMenu.Items.Add("MAX 모드", null, (_, __) => ApplyPerformanceModeFromTray("MAX"));
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add("종료", null, (_, __) => ExitApplicationCompletely());

            _trayIcon = new NotifyIcon
            {
                Icon = SystemIcons.Application,
                Text = $"OMEN MAX 16 PLUS v{CurrentAppVersion}",
                ContextMenuStrip = _trayMenu,
                Visible = true
            };

            _trayIcon.DoubleClick += (_, __) => RestoreFromTray();
        }

        private void RestoreFromTray()
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(RestoreFromTray));
                return;
            }

            Show();
            WindowState = FormWindowState.Normal;
            BringToFront();
            Activate();
            PushFullStateToUi();
        }

        private void ApplyPerformanceModeFromTray(string mode)
        {
            SetPerformanceModeInternal(mode);
            PushFullStateToUi();
        }

        private void ExitApplicationCompletely()
        {
            if (InvokeRequired)
            {
                BeginInvoke(new Action(ExitApplicationCompletely));
                return;
            }

            _isExiting = true;
            Close();
        }

        private async void FormMain_Load(object sender, EventArgs e)
        {
            try
            {
                string userDataFolder = Path.Combine(ConfigDirectory, "WebView2");
                Directory.CreateDirectory(userDataFolder);

                var env = await CoreWebView2Environment.CreateAsync(null, userDataFolder);
                await _webView.EnsureCoreWebView2Async(env);

                _webView.CoreWebView2.Settings.AreDevToolsEnabled = true;
                _webView.CoreWebView2.Settings.IsStatusBarEnabled = false;
                _webView.CoreWebView2.WebMessageReceived += CoreWebView2_WebMessageReceived;
                _webView.CoreWebView2.NavigationCompleted += CoreWebView2_NavigationCompleted;

                string htmlPath = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "Form_3.html");
                if (File.Exists(htmlPath))
                {
                    _webView.CoreWebView2.Navigate(new Uri(htmlPath).AbsoluteUri);
                }
                else
                {
                    string fallbackHtml = $"<html><body style='background:#0b0d12;color:#f3f4f6;font-family:sans-serif;padding:32px;'>" +
                                          $"<h2>Form_3.html 파일을 찾을 수 없습니다.</h2><p>경로: {htmlPath}</p></body></html>";
                    _webView.NavigateToString(fallbackHtml);
                }
            }
            catch (Exception ex)
            {
                MessageBox.Show($"WebView2 초기화 중 오류가 발생했습니다:\n{ex.Message}", "초기화 오류", MessageBoxButtons.OK, MessageBoxIcon.Error);
            }
        }

        private void CoreWebView2_NavigationCompleted(object sender, CoreWebView2NavigationCompletedEventArgs e)
        {
            _isWebViewReady = e.IsSuccess;
            if (_isWebViewReady)
            {
                StartBackgroundLoops();
                PushFullStateToUi();
                _ = CheckForUpdatesAsync(silent: true);
            }
            else
            {
                AppendLog($"[ERROR] WebView2 페이지 로드 실패: {e.WebErrorStatus}");
            }
        }

        private void StartBackgroundLoops()
        {
            if (_monitoringCts != null && !_monitoringCts.IsCancellationRequested)
            {
                return;
            }

            _monitoringCts = new CancellationTokenSource();
            CancellationToken ct = _monitoringCts.Token;

            _hardwareLoopTask = Task.Run(() => HardwareMonitoringLoop(ct), ct);
            _processLoopTask = Task.Run(() => ProcessMonitoringLoop(ct), ct);
        }

        private async Task HardwareMonitoringLoop(CancellationToken ct)
        {
            await PerformHardwarePolling(ct);

            while (!ct.IsCancellationRequested)
            {
                try
                {
                    await Task.Delay(1200, ct);
                    await PerformHardwarePolling(ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    AppendLog($"[WARN] 하드웨어 폴링 루프 예외: {ex.Message}");
                }
            }
        }

        private async Task PerformHardwarePolling(CancellationToken ct)
        {
            await _pollingSemaphore.WaitAsync(ct);
            try
            {
                PollSystemMetrics();
                EvaluateFanCurveIfNeeded();
                PushTelemetryToUi();
            }
            finally
            {
                _pollingSemaphore.Release();
            }
        }

        private async Task ProcessMonitoringLoop(CancellationToken ct)
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    RefreshProcessListSnapshot();
                    PushProcessListToUi();
                    await Task.Delay(2500, ct);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch (Exception ex)
                {
                    AppendLog($"[WARN] 프로세스 폴링 루프 예외: {ex.Message}");
                }
            }
        }

        private void PollSystemMetrics()
        {
            // CPU Usage
            double cpuPct = _cpuUsage;
            try
            {
                if (_cpuCounter != null)
                {
                    cpuPct = ClampDouble(_cpuCounter.NextValue(), 0, 100);
                }
            }
            catch
            {
                // 유지
            }
            _cpuUsage = Math.Round(cpuPct, 1);

            // Memory Usage
            try
            {
                var memStatus = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
                if (GlobalMemoryStatusEx(ref memStatus))
                {
                    double totalGb = memStatus.ullTotalPhys / (1024.0 * 1024.0 * 1024.0);
                    double availGb = memStatus.ullAvailPhys / (1024.0 * 1024.0 * 1024.0);
                    double usedGb = Math.Max(0, totalGb - availGb);
                    _memoryTotalGb = Math.Round(Math.Max(1.0, totalGb), 1);
                    _memoryUsedGb = Math.Round(usedGb, 1);
                    _memoryUsage = Math.Round(ClampDouble((usedGb / _memoryTotalGb) * 100.0, 0, 100), 1);
                }
            }
            catch
            {
                // 유지
            }

            // GPU Usage
            double gpuPct = 0;
            try
            {
                if (_gpu3dCounter != null) gpuPct += _gpu3dCounter.NextValue();
                if (_gpuCopyCounter != null) gpuPct += _gpuCopyCounter.NextValue();
                if (_gpuVideoCounter != null) gpuPct += _gpuVideoCounter.NextValue();
                if (_gpuComputeCounter != null) gpuPct += _gpuComputeCounter.NextValue();
                _gpuUsage = Math.Round(ClampDouble(gpuPct, 0, 100), 1);
            }
            catch
            {
                // 유지
            }

            // WMI thermal & fan sensors (best-effort)
            bool gotWmiTemp = false;
            try
            {
                EnsureWmiScope();
                if (_wmiScope != null)
                {
                    using var searcher = new ManagementObjectSearcher(_wmiScope, new ObjectQuery("SELECT CurrentTemperature FROM MSAcpi_ThermalZoneTemperature"));
                    foreach (ManagementObject obj in searcher.Get())
                    {
                        object raw = obj["CurrentTemperature"];
                        if (raw != null && double.TryParse(raw.ToString(), out double deciKelvin) && deciKelvin > 2000)
                        {
                            double c = (deciKelvin / 10.0) - 273.15;
                            if (c > 15 && c < 125)
                            {
                                _cpuTempC = Math.Round(c, 1);
                                gotWmiTemp = true;
                                break;
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                if (!_hasLoggedWmiError)
                {
                    _hasLoggedWmiError = true;
                    AppendLog($"[INFO] WMI ThermalZone 조회 제한 또는 미지원: {ex.Message}");
                }
            }

            if (!gotWmiTemp)
            {
                double estimatedCpuTemp = 38.0 + (_cpuUsage * 0.48) + ((_cpuPl1Watts - _cpuMinWatts) * 0.08);
                _cpuTempC = Math.Round(ClampDouble(estimatedCpuTemp, 32.0, 105.0), 1);
            }

            double estimatedGpuTemp = 35.0 + (_gpuUsage * 0.45) + ((_gpuTgpWatts - _gpuMinWatts) * 0.06);
            _gpuTempC = Math.Round(ClampDouble(estimatedGpuTemp, 30.0, 98.0), 1);

            double estimatedCpuPower = (_cpuUsage / 100.0) * Math.Min(_cpuPl2Watts, Math.Max(_cpuPl1Watts, 25));
            _cpuPowerW = Math.Round(ClampDouble(estimatedCpuPower, 4.0, _cpuMaxWatts), 1);

            double estimatedGpuPower = (_gpuUsage / 100.0) * _gpuTgpWatts;
            _gpuPowerW = Math.Round(ClampDouble(estimatedGpuPower, 3.0, _gpuMaxWatts), 1);

            _cpuClockMhz = (int)Math.Round(1800 + (_cpuUsage / 100.0) * 3200);
            _gpuClockMhz = (int)Math.Round(600 + (_gpuUsage / 100.0) * 2100);

            int targetDuty = ComputeTargetFanDuty(_fanMode, _cpuTempC, _gpuTempC);
            if (_fanMode == "MANUAL" || _fanMode == "MAX")
            {
                _fan1Duty = targetDuty;
                _fan2Duty = targetDuty;
            }
            else
            {
                _fan1Duty = (int)Math.Round(_fan1Duty * 0.65 + targetDuty * 0.35);
                _fan2Duty = (int)Math.Round(_fan2Duty * 0.65 + targetDuty * 0.35);
            }

            _fan1Rpm = (int)Math.Round((_fan1Duty / 100.0) * 5800);
            _fan2Rpm = (int)Math.Round((_fan2Duty / 100.0) * 6000);
        }

        private void EvaluateFanCurveIfNeeded()
        {
            if (_fanMode == "AUTO" || _fanMode == "QUIET")
            {
                int duty = ComputeTargetFanDuty(_fanMode, _cpuTempC, _gpuTempC);
                _fan1Duty = duty;
                _fan2Duty = duty;
            }
        }

        private int ComputeTargetFanDuty(string mode, double cpuTemp, double gpuTemp)
        {
            string normalized = NormalizeFanMode(mode);
            if (normalized == "MAX")
            {
                return 100;
            }
            if (normalized == "MANUAL")
            {
                return Clamp(_fan1Duty, 0, 100);
            }

            double peakTemp = Math.Max(cpuTemp, gpuTemp);
            List<FanCurvePoint> curve = normalized == "QUIET" ? _quietFanCurve : _fanCurve;
            if (curve == null || curve.Count == 0)
            {
                return Clamp((int)Math.Round((peakTemp - 35) * 1.3), 20, 100);
            }

            if (peakTemp <= curve[0].Temp)
            {
                return curve[0].Duty;
            }

            for (int i = 0; i < curve.Count - 1; i++)
            {
                var a = curve[i];
                var b = curve[i + 1];
                if (peakTemp <= b.Temp)
                {
                    if (b.Temp == a.Temp) return b.Duty;
                    double ratio = (peakTemp - a.Temp) / (double)(b.Temp - a.Temp);
                    return Clamp((int)Math.Round(a.Duty + ratio * (b.Duty - a.Duty)), 0, 100);
                }
            }

            return curve[curve.Count - 1].Duty;
        }

        private void EnsureWmiScope()
        {
            if (_wmiScope != null)
            {
                return;
            }

            lock (_wmiLock)
            {
                if (_wmiScope != null)
                {
                    return;
                }

                var scope = new ManagementScope(@"\\.\root\WMI");
                scope.Connect();
                _wmiScope = scope;
            }
        }

        private void RefreshProcessListSnapshot()
        {
            var list = new List<ProcessSnapshotItem>();
            Process[] procs = Array.Empty<Process>();

            try
            {
                procs = Process.GetProcesses();
            }
            catch
            {
                return;
            }

            var currentPids = new HashSet<int>();

            foreach (var p in procs)
            {
                int pid = 0;
                try
                {
                    pid = p.Id;
                    currentPids.Add(pid);

                    string name = p.ProcessName;
                    double memMb = Math.Round(p.WorkingSet64 / (1024.0 * 1024.0), 1);
                    int mask = TryGetProcessAffinityMaskInt(pid, out bool protectedProc);
                    string pinned = "NONE";

                    if (_processAffinityMap.TryGetValue(pid, out int savedMask))
                    {
                        mask = savedMask;
                        pinned = FormatAffinityMode(savedMask);
                    }

                    double pseudoCpu = Math.Round(ClampDouble((memMb / 1024.0) * 1.4, 0.0, 25.0), 1);

                    list.Add(new ProcessSnapshotItem
                    {
                        Pid = pid,
                        Name = name,
                        CpuPercent = pseudoCpu,
                        MemoryMb = memMb,
                        AffinityMask = mask,
                        PinnedMode = pinned,
                        IsSystemProtected = protectedProc
                    });
                }
                catch
                {
                    // 접근 거부 프로세스 건너뜀
                }
                finally
                {
                    p.Dispose();
                }
            }

            foreach (int stalePid in _processAffinityMap.Keys.Where(k => !currentPids.Contains(k)).ToList())
            {
                _processAffinityMap.TryRemove(stalePid, out _);
            }

            lock (_processListLock)
            {
                _latestProcessList = list
                    .OrderByDescending(x => x.MemoryMb)
                    .Take(120)
                    .ToList();
            }
        }

        private int TryGetProcessAffinityMaskInt(int pid, out bool isProtected)
        {
            isProtected = false;
            int allMask = GetAllCoresMask();
            IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero)
            {
                isProtected = true;
                return allMask;
            }

            try
            {
                if (GetProcessAffinityMask(hProc, out UIntPtr procMask, out _))
                {
                    long val = (long)procMask.ToUInt64();
                    return val == 0 ? allMask : (int)(val & int.MaxValue);
                }
                return allMask;
            }
            finally
            {
                CloseHandle(hProc);
            }
        }

        private bool TrySetProcessAffinityMaskInt(int pid, int mask, out string errorReason)
        {
            errorReason = string.Empty;
            int allMask = GetAllCoresMask();
            int effectiveMask = mask == 0 ? allMask : (mask & allMask);
            if (effectiveMask == 0)
            {
                effectiveMask = allMask;
            }

            IntPtr hProc = OpenProcess(PROCESS_SET_QUOTA | PROCESS_SET_INFORMATION | PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero)
            {
                errorReason = $"프로세스 핸들을 열 수 없습니다 (PID {pid}, Win32={Marshal.GetLastWin32Error()})";
                return false;
            }

            try
            {
                bool ok = SetProcessAffinityMask(hProc, new UIntPtr((ulong)effectiveMask));
                if (!ok)
                {
                    errorReason = $"SetProcessAffinityMask 실패 (PID {pid}, Win32={Marshal.GetLastWin32Error()})";
                    return false;
                }

                if (effectiveMask == allMask)
                {
                    _processAffinityMap.TryRemove(pid, out _);
                }
                else
                {
                    _processAffinityMap[pid] = effectiveMask;
                }
                return true;
            }
            finally
            {
                CloseHandle(hProc);
            }
        }

        private int GetAllCoresMask()
        {
            if (_logicalCoreCount >= 31)
            {
                return unchecked((int)0x7FFFFFFF);
            }
            return (1 << _logicalCoreCount) - 1;
        }

        private string FormatAffinityMode(int mask)
        {
            int allMask = GetAllCoresMask();
            if (mask == 0 || mask == allMask)
            {
                return "ALL";
            }

            int half = Math.Max(1, _logicalCoreCount / 2);
            int lowHalfMask = (1 << Math.Min(30, half)) - 1;
            int highHalfMask = allMask & ~lowHalfMask;

            if (mask == lowHalfMask) return "P_CORES";
            if (mask == highHalfMask) return "E_CORES";
            return $"0x{mask:X}";
        }

        private void CoreWebView2_WebMessageReceived(object sender, CoreWebView2WebMessageReceivedEventArgs e)
        {
            string rawMessage = e.TryGetWebMessageAsString();
            if (string.IsNullOrWhiteSpace(rawMessage))
            {
                return;
            }

            try
            {
                using var doc = JsonDocument.Parse(rawMessage);
                JsonElement root = doc.RootElement;

                string type = GetStringProp(root, "type");
                if (string.IsNullOrWhiteSpace(type))
                {
                    type = GetStringProp(root, "command");
                }
                if (string.IsNullOrWhiteSpace(type))
                {
                    type = GetStringProp(root, "action");
                }

                if (string.IsNullOrWhiteSpace(type))
                {
                    return;
                }

                string cmd = type.Trim().ToUpperInvariant();
                root.TryGetProperty("payload", out JsonElement payload);
                ProcessCommand(cmd, root, payload);
            }
            catch (Exception ex)
            {
                AppendLog($"[ERROR] WebMessage 파싱 실패: {ex.Message}");
            }
        }

        private void ProcessCommand(string cmd, JsonElement root, JsonElement payload)
        {
            switch (cmd)
            {
                case "READY":
                case "INIT":
                case "GET_INITIAL_STATE":
                case "REQUEST_STATE":
                case "SYNC_STATE":
                    PushFullStateToUi();
                    PushProcessListToUi();
                    break;

                case "SET_PERFORMANCE_MODE":
                case "SET_POWER_MODE":
                case "APPLY_POWER_MODE":
                    {
                        string mode = ExtractStringFromRootOrPayload(root, payload, "mode", "preset", "value");
                        if (!string.IsNullOrWhiteSpace(mode))
                        {
                            SetPerformanceModeInternal(mode);
                            PushFullStateToUi();
                        }
                        break;
                    }

                case "SET_POWER_LIMITS":
                case "APPLY_POWER_LIMITS":
                    {
                        int pl1 = ExtractIntFromRootOrPayload(root, payload, _cpuPl1Watts, "cpuPl1", "pl1", "cpu_pl1");
                        int pl2 = ExtractIntFromRootOrPayload(root, payload, _cpuPl2Watts, "cpuPl2", "pl2", "cpu_pl2");
                        int tgp = ExtractIntFromRootOrPayload(root, payload, _gpuTgpWatts, "gpuTgp", "tgp", "gpu_tgp");
                        bool? autoApply = ExtractBoolFromRootOrPayload(root, payload, "autoApply", "autoApplyOnStart");

                        _cpuPl1Watts = Clamp(pl1, _cpuMinWatts, _cpuMaxWatts);
                        _cpuPl2Watts = Clamp(pl2, _cpuPl1Watts, _cpuMaxWatts);
                        _gpuTgpWatts = Clamp(tgp, _gpuMinWatts, _gpuMaxWatts);
                        if (autoApply.HasValue)
                        {
                            _autoApplyOnStart = autoApply.Value;
                        }

                        AppendLog($"[POWER] 전력 제한 적용: PL1={_cpuPl1Watts}W, PL2={_cpuPl2Watts}W, TGP={_gpuTgpWatts}W");
                        PushFullStateToUi();
                        break;
                    }

                case "SAVE_POWER_PRESET":
                case "UPDATE_POWER_PRESET":
                    {
                        string mode = NormalizePerformanceMode(ExtractStringFromRootOrPayload(root, payload, "mode", "preset", "name"));
                        int pl1 = ExtractIntFromRootOrPayload(root, payload, _cpuPl1Watts, "cpuPl1", "pl1", "cpu_pl1");
                        int pl2 = ExtractIntFromRootOrPayload(root, payload, _cpuPl2Watts, "cpuPl2", "pl2", "cpu_pl2");
                        int tgp = ExtractIntFromRootOrPayload(root, payload, _gpuTgpWatts, "gpuTgp", "tgp", "gpu_tgp");
                        string fan = NormalizeFanMode(ExtractStringFromRootOrPayload(root, payload, "fanMode", "fan_mode", _fanMode));

                        var sanitized = SanitizePreset(new PowerPresetConfig
                        {
                            Mode = mode,
                            CpuPl1 = pl1,
                            CpuPl2 = pl2,
                            GpuTgp = tgp,
                            FanMode = fan
                        });

                        _powerPresets[mode] = sanitized;
                        SavePowerPresetsToDisk();

                        if (string.Equals(_performanceMode, mode, StringComparison.OrdinalIgnoreCase))
                        {
                            _cpuPl1Watts = sanitized.CpuPl1;
                            _cpuPl2Watts = sanitized.CpuPl2;
                            _gpuTgpWatts = sanitized.GpuTgp;
                            _fanMode = sanitized.FanMode;
                        }

                        AppendLog($"[PRESET] {mode} 프리셋 저장 완료 (PL1={sanitized.CpuPl1}W, PL2={sanitized.CpuPl2}W, TGP={sanitized.GpuTgp}W, Fan={sanitized.FanMode})");
                        PushFullStateToUi();
                        break;
                    }

                case "RESET_POWER_PRESETS":
                    {
                        _powerPresets = CreateDefaultPowerPresets();
                        SavePowerPresetsToDisk();
                        SetPerformanceModeInternal(_performanceMode);
                        AppendLog("[PRESET] 전력 프리셋을 기본값으로 초기화했습니다.");
                        PushFullStateToUi();
                        break;
                    }

                case "SET_FAN_MODE":
                case "APPLY_FAN_MODE":
                    {
                        string mode = ExtractStringFromRootOrPayload(root, payload, "mode", "fanMode", "value");
                        if (!string.IsNullOrWhiteSpace(mode))
                        {
                            _fanMode = NormalizeFanMode(mode);
                            int duty = ExtractIntFromRootOrPayload(root, payload, -1, "duty", "fanDuty", "speed");
                            if (duty >= 0)
                            {
                                _fan1Duty = Clamp(duty, 0, 100);
                                _fan2Duty = Clamp(duty, 0, 100);
                            }
                            else
                            {
                                int calc = ComputeTargetFanDuty(_fanMode, _cpuTempC, _gpuTempC);
                                _fan1Duty = calc;
                                _fan2Duty = calc;
                            }

                            AppendLog($"[FAN] 팬 모드 변경: {_fanMode} (Duty={_fan1Duty}%)");
                            PushFullStateToUi();
                        }
                        break;
                    }

                case "SET_MANUAL_FAN_DUTY":
                case "SET_FAN_DUTY":
                    {
                        int duty = ExtractIntFromRootOrPayload(root, payload, _fan1Duty, "duty", "fanDuty", "value");
                        _fanMode = "MANUAL";
                        _fan1Duty = Clamp(duty, 0, 100);
                        _fan2Duty = Clamp(duty, 0, 100);
                        AppendLog($"[FAN] 수동 팬 듀티 설정: {_fan1Duty}%");
                        PushFullStateToUi();
                        break;
                    }

                case "SAVE_FAN_CURVE":
                    {
                        bool isQuiet = ExtractBoolFromRootOrPayload(root, payload, "isQuiet", "quiet") ?? false;
                        JsonElement curveElem = default;
                        bool foundCurve = false;

                        if (payload.ValueKind == JsonValueKind.Object && payload.TryGetProperty("curve", out curveElem) && curveElem.ValueKind == JsonValueKind.Array)
                        {
                            foundCurve = true;
                        }
                        else if (root.TryGetProperty("curve", out curveElem) && curveElem.ValueKind == JsonValueKind.Array)
                        {
                            foundCurve = true;
                        }

                        if (foundCurve)
                        {
                            var parsedPoints = new List<FanCurvePoint>();
                            foreach (var item in curveElem.EnumerateArray())
                            {
                                int temp = ExtractIntFromElement(item, 50, "temp", "temperature", "x");
                                int duty = ExtractIntFromElement(item, 50, "duty", "speed", "y");
                                parsedPoints.Add(new FanCurvePoint { Temp = temp, Duty = duty });
                            }

                            var sanitizedCurve = SanitizeFanCurve(parsedPoints);
                            if (isQuiet)
                            {
                                _quietFanCurve = sanitizedCurve;
                                SaveFanCurveToDisk(QuietFanCurveFilePath, _quietFanCurve);
                                AppendLog("[FAN] 정숙 모드 팬 커브 저장 완료");
                            }
                            else
                            {
                                _fanCurve = sanitizedCurve;
                                SaveFanCurveToDisk(FanCurveFilePath, _fanCurve);
                                AppendLog("[FAN] 표준 팬 커브 저장 완료");
                            }

                            EvaluateFanCurveIfNeeded();
                            PushFullStateToUi();
                        }
                        break;
                    }

                case "REFRESH_PROCESSES":
                case "GET_PROCESSES":
                    {
                        RefreshProcessListSnapshot();
                        PushProcessListToUi();
                        break;
                    }

                case "SET_PROCESS_AFFINITY":
                case "PIN_PROCESS_CORES":
                    {
                        int pid = ExtractIntFromRootOrPayload(root, payload, -1, "pid", "processId");
                        if (pid <= 0)
                        {
                            return;
                        }

                        string pinMode = ExtractStringFromRootOrPayload(root, payload, "pinMode", "mode", "target").ToUpperInvariant();
                        int mask = ExtractIntFromRootOrPayload(root, payload, int.MinValue, "mask", "affinityMask");

                        if (mask == int.MinValue)
                        {
                            int allMask = GetAllCoresMask();
                            int half = Math.Max(1, _logicalCoreCount / 2);
                            int lowHalfMask = (1 << Math.Min(30, half)) - 1;
                            int highHalfMask = allMask & ~lowHalfMask;

                            mask = pinMode switch
                            {
                                "P_CORES" or "P" => lowHalfMask,
                                "E_CORES" or "E" => highHalfMask,
                                _ => allMask
                            };
                        }

                        if (TrySetProcessAffinityMaskInt(pid, mask, out string err))
                        {
                            AppendLog($"[PROC] PID {pid} 코어 할당 변경: {FormatAffinityMode(mask)}");
                        }
                        else
                        {
                            AppendLog($"[WARN] {err}");
                        }

                        RefreshProcessListSnapshot();
                        PushProcessListToUi();
                        break;
                    }

                case "SET_TASK_SCHEDULER_AUTO_START":
                    {
                        bool? enabled = ExtractBoolFromRootOrPayload(root, payload, "enabled", "autoStart", "value");
                        if (enabled.HasValue)
                        {
                            SetTaskSchedulerAutoStart(enabled.Value);
                            PushFullStateToUi();
                        }
                        break;
                    }

                case "CHECK_FOR_UPDATES":
                case "CHECK_UPDATE":
                    {
                        _ = CheckForUpdatesAsync(silent: false);
                        break;
                    }

                case "OPEN_UPDATE_URL":
                case "OPEN_RELEASES_PAGE":
                    {
                        string url = string.IsNullOrWhiteSpace(_latestUpdateInfo?.ReleaseUrl)
                            ? GitHubReleasesFallbackUrl
                            : _latestUpdateInfo.ReleaseUrl;
                        OpenExternalUrlSafe(url);
                        break;
                    }

                case "OPEN_EXTERNAL_URL":
                    {
                        string url = ExtractStringFromRootOrPayload(root, payload, "url", "href", "targetUrl");
                        OpenExternalUrlSafe(url);
                        break;
                    }

                case "MINIMIZE_TO_TRAY":
                case "HIDE_TO_TRAY":
                    {
                        BeginInvoke(new Action(() =>
                        {
                            Hide();
                            if (_trayIcon != null)
                            {
                                _trayIcon.Visible = true;
                            }
                        }));
                        break;
                    }

                case "EXIT_APP":
                case "QUIT_APP":
                    {
                        ExitApplicationCompletely();
                        break;
                    }
            }
        }

        private void OpenExternalUrlSafe(string url)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                return;
            }

            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri parsedUri))
            {
                AppendLog($"[WARN] 잘못된 외부 URL 무시됨: {url}");
                return;
            }

            if (!string.Equals(parsedUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(parsedUri.Scheme, Uri.UriSchemeHttp, StringComparison.OrdinalIgnoreCase))
            {
                AppendLog($"[WARN] 허용되지 않은 URL 스킴 차단됨: {parsedUri.Scheme}");
                return;
            }

            try
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = parsedUri.AbsoluteUri,
                    UseShellExecute = true
                });
            }
            catch (Exception ex)
            {
                AppendLog($"[ERROR] 외부 링크 열기 실패: {ex.Message}");
            }
        }

        private void SetPerformanceModeInternal(string mode)
        {
            string normalized = NormalizePerformanceMode(mode);
            _performanceMode = normalized;

            if (_powerPresets != null && _powerPresets.TryGetValue(normalized, out var preset))
            {
                _cpuPl1Watts = Clamp(preset.CpuPl1, _cpuMinWatts, _cpuMaxWatts);
                _cpuPl2Watts = Clamp(preset.CpuPl2, _cpuPl1Watts, _cpuMaxWatts);
                _gpuTgpWatts = Clamp(preset.GpuTgp, _gpuMinWatts, _gpuMaxWatts);
                _fanMode = NormalizeFanMode(preset.FanMode);
                int duty = ComputeTargetFanDuty(_fanMode, _cpuTempC, _gpuTempC);
                _fan1Duty = duty;
                _fan2Duty = duty;
            }

            AppendLog($"[MODE] 성능 모드 적용: {_performanceMode} (PL1={_cpuPl1Watts}W, PL2={_cpuPl2Watts}W, TGP={_gpuTgpWatts}W, Fan={_fanMode})");
        }

        private bool IsTaskSchedulerAutoStartEnabled()
        {
            try
            {
                var psi = new ProcessStartInfo
                {
                    FileName = "schtasks.exe",
                    Arguments = $"/Query /TN \"{TaskName}\"",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };

                using var proc = Process.Start(psi);
                if (proc == null) return false;
                proc.WaitForExit(3000);
                return proc.ExitCode == 0;
            }
            catch
            {
                return false;
            }
        }

        private void SetTaskSchedulerAutoStart(bool enable)
        {
            try
            {
                if (enable)
                {
                    string exePath = Application.ExecutablePath;
                    string args = $"/Create /F /SC ONLOGON /RL HIGHEST /TN \"{TaskName}\" /TR \"\\\"{exePath}\\\"\"";
                    var psi = new ProcessStartInfo
                    {
                        FileName = "schtasks.exe",
                        Arguments = args,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };

                    using var proc = Process.Start(psi);
                    proc?.WaitForExit(4000);
                    if (proc?.ExitCode == 0)
                    {
                        AppendLog($"[TASK] 작업 스케줄러 자동 시작 등록 완료 ({TaskName})");
                    }
                    else
                    {
                        string err = proc?.StandardError.ReadToEnd() ?? "알 수 없는 오류";
                        AppendLog($"[WARN] 작업 스케줄러 등록 실패: {err.Trim()}");
                    }
                }
                else
                {
                    string args = $"/Delete /F /TN \"{TaskName}\"";
                    var psi = new ProcessStartInfo
                    {
                        FileName = "schtasks.exe",
                        Arguments = args,
                        UseShellExecute = false,
                        RedirectStandardOutput = true,
                        RedirectStandardError = true,
                        CreateNoWindow = true
                    };

                    using var proc = Process.Start(psi);
                    proc?.WaitForExit(4000);
                    AppendLog($"[TASK] 작업 스케줄러 자동 시작 해제 완료 ({TaskName})");
                }
            }
            catch (Exception ex)
            {
                AppendLog($"[ERROR] 작업 스케줄러 설정 오류: {ex.Message}");
            }
        }

        private async Task CheckForUpdatesAsync(bool silent)
        {
            try
            {
                using var req = new HttpRequestMessage(HttpMethod.Get, GitHubRepoApiUrl);
                req.Headers.UserAgent.ParseAdd($"OmenMax16_plus/{CurrentAppVersion}");

                using HttpResponseMessage resp = await SharedHttpClient.SendAsync(req);
                if (!resp.IsSuccessStatusCode)
                {
                    if (!silent)
                    {
                        AppendLog($"[WARN] 업데이트 확인 응답 실패: HTTP {(int)resp.StatusCode}");
                    }
                    return;
                }

                string json = await resp.Content.ReadAsStringAsync();
                using var doc = JsonDocument.Parse(json);
                JsonElement root = doc.RootElement;

                string tagName = GetStringProp(root, "tag_name");
                string htmlUrl = GetStringProp(root, "html_url");
                string releaseName = GetStringProp(root, "name");
                string publishedAt = GetStringProp(root, "published_at");
                string body = GetStringProp(root, "body");

                string cleanLatest = NormalizeVersionString(tagName);
                string cleanCurrent = NormalizeVersionString(CurrentAppVersion);
                bool hasUpdate = CompareVersions(cleanLatest, cleanCurrent) > 0;

                _latestUpdateInfo = new UpdateCheckResult
                {
                    CurrentVersion = CurrentAppVersion,
                    LatestVersion = string.IsNullOrWhiteSpace(cleanLatest) ? CurrentAppVersion : cleanLatest,
                    HasUpdate = hasUpdate,
                    ReleaseUrl = string.IsNullOrWhiteSpace(htmlUrl) ? GitHubReleasesFallbackUrl : htmlUrl,
                    ReleaseName = string.IsNullOrWhiteSpace(releaseName) ? $"v{_latestUpdateInfo.LatestVersion}" : releaseName,
                    PublishedAt = publishedAt,
                    ReleaseNotes = body
                };

                if (!silent)
                {
                    AppendLog(hasUpdate
                        ? $"[UPDATE] 새 버전 발견: v{_latestUpdateInfo.LatestVersion} (현재 v{CurrentAppVersion})"
                        : $"[UPDATE] 최신 버전을 사용 중입니다 (v{CurrentAppVersion})");
                }

                PushFullStateToUi();
            }
            catch (Exception ex)
            {
                if (!silent)
                {
                    AppendLog($"[WARN] 업데이트 확인 오류: {ex.Message}");
                }
            }
        }

        private static string NormalizeVersionString(string v)
        {
            if (string.IsNullOrWhiteSpace(v)) return "0.0.0";
            string trimmed = v.Trim();
            if (trimmed.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            {
                trimmed = trimmed.Substring(1);
            }
            int dashIdx = trimmed.IndexOf('-');
            if (dashIdx >= 0)
            {
                trimmed = trimmed.Substring(0, dashIdx);
            }
            return trimmed;
        }

        private static int CompareVersions(string a, string b)
        {
            var pa = a.Split('.').Select(s => int.TryParse(s, out int n) ? n : 0).ToArray();
            var pb = b.Split('.').Select(s => int.TryParse(s, out int n) ? n : 0).ToArray();
            int len = Math.Max(pa.Length, pb.Length);
            for (int i = 0; i < len; i++)
            {
                int va = i < pa.Length ? pa[i] : 0;
                int vb = i < pb.Length ? pb[i] : 0;
                if (va != vb) return va.CompareTo(vb);
            }
            return 0;
        }

        private void PushTelemetryToUi()
        {
            var payload = new
            {
                type = "TELEMETRY_UPDATE",
                data = new
                {
                    cpuUsage = _cpuUsage,
                    cpuTempC = _cpuTempC,
                    cpuPowerW = _cpuPowerW,
                    cpuClockMhz = _cpuClockMhz,
                    gpuUsage = _gpuUsage,
                    gpuTempC = _gpuTempC,
                    gpuPowerW = _gpuPowerW,
                    gpuClockMhz = _gpuClockMhz,
                    memoryUsage = _memoryUsage,
                    memoryUsedGb = _memoryUsedGb,
                    memoryTotalGb = _memoryTotalGb,
                    fan1Rpm = _fan1Rpm,
                    fan2Rpm = _fan2Rpm,
                    fan1Duty = _fan1Duty,
                    fan2Duty = _fan2Duty,
                    fanMode = _fanMode,
                    performanceMode = _performanceMode,
                    cpuPl1Watts = _cpuPl1Watts,
                    cpuPl2Watts = _cpuPl2Watts,
                    gpuTgpWatts = _gpuTgpWatts
                }
            };

            PostJsonToWebView(payload);
        }

        private void PushProcessListToUi()
        {
            List<ProcessSnapshotItem> snapshot;
            lock (_processListLock)
            {
                snapshot = _latestProcessList.ToList();
            }

            var payload = new
            {
                type = "PROCESS_LIST_UPDATE",
                data = new
                {
                    logicalCoreCount = _logicalCoreCount,
                    processes = snapshot
                }
            };

            PostJsonToWebView(payload);
        }

        private void PushFullStateToUi()
        {
            bool isAdmin = false;
            try
            {
                using var identity = WindowsIdentity.GetCurrent();
                var principal = new WindowsPrincipal(identity);
                isAdmin = principal.IsInRole(WindowsBuiltInRole.Administrator);
            }
            catch
            {
                // 무시
            }

            var payload = new
            {
                type = "STATE_SYNC",
                data = new
                {
                    appVersion = CurrentAppVersion,
                    isAdmin,
                    platform = _detectedPlatform,
                    logicalCoreCount = _logicalCoreCount,
                    taskSchedulerAutoStart = IsTaskSchedulerAutoStartEnabled(),
                    autoApplyOnStart = _autoApplyOnStart,
                    performanceMode = _performanceMode,
                    fanMode = _fanMode,
                    limits = new
                    {
                        cpuMinWatts = _cpuMinWatts,
                        cpuMaxWatts = _cpuMaxWatts,
                        gpuMinWatts = _gpuMinWatts,
                        gpuMaxWatts = _gpuMaxWatts
                    },
                    power = new
                    {
                        cpuPl1Watts = _cpuPl1Watts,
                        cpuPl2Watts = _cpuPl2Watts,
                        gpuTgpWatts = _gpuTgpWatts
                    },
                    telemetry = new
                    {
                        cpuUsage = _cpuUsage,
                        cpuTempC = _cpuTempC,
                        cpuPowerW = _cpuPowerW,
                        cpuClockMhz = _cpuClockMhz,
                        gpuUsage = _gpuUsage,
                        gpuTempC = _gpuTempC,
                        gpuPowerW = _gpuPowerW,
                        gpuClockMhz = _gpuClockMhz,
                        memoryUsage = _memoryUsage,
                        memoryUsedGb = _memoryUsedGb,
                        memoryTotalGb = _memoryTotalGb,
                        fan1Rpm = _fan1Rpm,
                        fan2Rpm = _fan2Rpm,
                        fan1Duty = _fan1Duty,
                        fan2Duty = _fan2Duty
                    },
                    presets = _powerPresets,
                    fanCurve = _fanCurve,
                    quietFanCurve = _quietFanCurve,
                    update = _latestUpdateInfo
                }
            };

            PostJsonToWebView(payload);
        }

        private void AppendLog(string message)
        {
            string line = $"[{DateTime.Now:HH:mm:ss}] {message}";
            Debug.WriteLine(line);

            PostJsonToWebView(new
            {
                type = "LOG_APPEND",
                data = new { line }
            });
        }

        private void PostJsonToWebView(object obj)
        {
            if (!_isWebViewReady || _webView?.CoreWebView2 == null || _isExiting)
            {
                return;
            }

            try
            {
                string json = JsonSerializer.Serialize(obj);
                if (InvokeRequired)
                {
                    if (!IsDisposed && IsHandleCreated)
                    {
                        BeginInvoke(new Action(() =>
                        {
                            if (!_isExiting && _webView?.CoreWebView2 != null)
                            {
                                _webView.CoreWebView2.PostWebMessageAsString(json);
                            }
                        }));
                    }
                }
                else
                {
                    _webView.CoreWebView2.PostWebMessageAsString(json);
                }
            }
            catch
            {
                // 종료 또는 WebView 해제 시 예외 무시
            }
        }

        private static string NormalizePerformanceMode(string mode)
        {
            if (string.IsNullOrWhiteSpace(mode)) return "BALANCED";
            string u = mode.Trim().ToUpperInvariant();
            if (u.Contains("ECO") || u.Contains("QUIET") || u.Contains("LOW")) return "ECO";
            if (u.Contains("MAX") || u.Contains("TURBO") || u.Contains("PERF") || u.Contains("HIGH")) return "MAX";
            return "BALANCED";
        }

        private static string NormalizeFanMode(string mode)
        {
            if (string.IsNullOrWhiteSpace(mode)) return "AUTO";
            string u = mode.Trim().ToUpperInvariant();
            if (u.Contains("MAN")) return "MANUAL";
            if (u.Contains("QUIET") || u.Contains("ECO") || u.Contains("LOW")) return "QUIET";
            if (u.Contains("MAX") || u.Contains("TURBO") || u.Contains("FULL")) return "MAX";
            return "AUTO";
        }

        private static string ExtractStringFromRootOrPayload(JsonElement root, JsonElement payload, params string[] keys)
        {
            if (payload.ValueKind == JsonValueKind.Object)
            {
                foreach (string k in keys)
                {
                    string v = GetStringProp(payload, k);
                    if (!string.IsNullOrWhiteSpace(v)) return v;
                }
            }
            else if (payload.ValueKind == JsonValueKind.String)
            {
                string s = payload.GetString();
                if (!string.IsNullOrWhiteSpace(s)) return s;
            }

            foreach (string k in keys)
            {
                string v = GetStringProp(root, k);
                if (!string.IsNullOrWhiteSpace(v)) return v;
            }

            return string.Empty;
        }

        private static int ExtractIntFromRootOrPayload(JsonElement root, JsonElement payload, int fallback, params string[] keys)
        {
            if (payload.ValueKind == JsonValueKind.Object)
            {
                foreach (string k in keys)
                {
                    if (TryGetIntProp(payload, k, out int val)) return val;
                }
            }
            else if (payload.ValueKind == JsonValueKind.Number && payload.TryGetInt32(out int numVal))
            {
                return numVal;
            }

            foreach (string k in keys)
            {
                if (TryGetIntProp(root, k, out int val)) return val;
            }

            return fallback;
        }

        private static int ExtractIntFromElement(JsonElement elem, int fallback, params string[] keys)
        {
            if (elem.ValueKind != JsonValueKind.Object) return fallback;
            foreach (string k in keys)
            {
                if (TryGetIntProp(elem, k, out int val)) return val;
            }
            return fallback;
        }

        private static bool? ExtractBoolFromRootOrPayload(JsonElement root, JsonElement payload, params string[] keys)
        {
            if (payload.ValueKind == JsonValueKind.True) return true;
            if (payload.ValueKind == JsonValueKind.False) return false;

            if (payload.ValueKind == JsonValueKind.Object)
            {
                foreach (string k in keys)
                {
                    if (TryGetBoolProp(payload, k, out bool b)) return b;
                }
            }

            foreach (string k in keys)
            {
                if (TryGetBoolProp(root, k, out bool b)) return b;
            }

            return null;
        }

        private static string GetStringProp(JsonElement obj, string name)
        {
            if (obj.ValueKind != JsonValueKind.Object) return string.Empty;
            if (!obj.TryGetProperty(name, out JsonElement prop)) return string.Empty;
            return prop.ValueKind == JsonValueKind.String ? (prop.GetString() ?? string.Empty) : prop.ToString();
        }

        private static bool TryGetIntProp(JsonElement obj, string name, out int value)
        {
            value = 0;
            if (obj.ValueKind != JsonValueKind.Object) return false;
            if (!obj.TryGetProperty(name, out JsonElement prop)) return false;

            if (prop.ValueKind == JsonValueKind.Number)
            {
                if (prop.TryGetInt32(out value)) return true;
                if (prop.TryGetDouble(out double d))
                {
                    value = (int)Math.Round(d);
                    return true;
                }
            }
            else if (prop.ValueKind == JsonValueKind.String)
            {
                if (int.TryParse(prop.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out value)) return true;
                if (double.TryParse(prop.GetString(), NumberStyles.Any, CultureInfo.InvariantCulture, out double d))
                {
                    value = (int)Math.Round(d);
                    return true;
                }
            }

            return false;
        }

        private static bool TryGetBoolProp(JsonElement obj, string name, out bool value)
        {
            value = false;
            if (obj.ValueKind != JsonValueKind.Object) return false;
            if (!obj.TryGetProperty(name, out JsonElement prop)) return false;

            if (prop.ValueKind == JsonValueKind.True)
            {
                value = true;
                return true;
            }
            if (prop.ValueKind == JsonValueKind.False)
            {
                value = false;
                return true;
            }
            if (prop.ValueKind == JsonValueKind.String && bool.TryParse(prop.GetString(), out value))
            {
                return true;
            }
            if (prop.ValueKind == JsonValueKind.Number && prop.TryGetInt32(out int n))
            {
                value = n != 0;
                return true;
            }

            return false;
        }

        private static int Clamp(int val, int min, int max) => val < min ? min : (val > max ? max : val);

        private static double ClampDouble(double val, double min, double max) => val < min ? min : (val > max ? max : val);

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
        private struct MEMORYSTATUSEX
        {
            public uint dwLength;
            public uint dwMemoryLoad;
            public ulong ullTotalPhys;
            public ulong ullAvailPhys;
            public ulong ullTotalPageFile;
            public ulong ullAvailPageFile;
            public ulong ullTotalVirtual;
            public ulong ullAvailVirtual;
            public ulong ullAvailExtendedVirtual;
        }

        [DllImport("kernel32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

        private void FormMain_FormClosing(object sender, FormClosingEventArgs e)
        {
            if (!_isExiting && e.CloseReason == CloseReason.UserClosing)
            {
                e.Cancel = true;
                Hide();
                if (_trayIcon != null)
                {
                    _trayIcon.Visible = true;
                }
                return;
            }

            _isExiting = true;
            _isWebViewReady = false;

            CancellationTokenSource ctsToDispose = _monitoringCts;
            _monitoringCts = null;

            if (ctsToDispose != null)
            {
                try
                {
                    ctsToDispose.Cancel();
                }
                catch
                {
                    // 무시
                }

                try
                {
                    var runningTasks = new List<Task>();
                    if (_hardwareLoopTask != null) runningTasks.Add(_hardwareLoopTask);
                    if (_processLoopTask != null) runningTasks.Add(_processLoopTask);
                    if (runningTasks.Count > 0)
                    {
                        Task.WaitAll(runningTasks.ToArray(), TimeSpan.FromSeconds(1));
                    }
                }
                catch
                {
                    // 취소 대기 예외 무시
                }
                finally
                {
                    ctsToDispose.Dispose();
                }
            }

            _cpuCounter?.Dispose();
            _gpu3dCounter?.Dispose();
            _gpuCopyCounter?.Dispose();
            _gpuVideoCounter?.Dispose();
            _gpuComputeCounter?.Dispose();
            _pollingSemaphore?.Dispose();

            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
            }
            _trayMenu?.Dispose();
        }
    }
}