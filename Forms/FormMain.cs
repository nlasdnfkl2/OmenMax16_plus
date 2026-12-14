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
using System.Drawing.Drawing2D;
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
            {
                object? raw = mo["ConfigManagerErrorCode"];
                if (raw == null) return true;
                return Convert.ToUInt32(raw) == 0u;
            }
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

public partial class FormMain : Form, IMessageFilter
{
    private sealed class PowerPresetConfig
    {
        public int CpuPl1Watts { get; set; }
        public int CpuPl2Watts { get; set; }
        public int CpuTauSeconds { get; set; }
        public int AmdUvOffset { get; set; }
        public bool Tpp250AutoBalance { get; set; }
        public int TppCpuWatts { get; set; }
        public bool GpuCtgp { get; set; }
        public bool GpuDynamicBoost { get; set; }
        public int GpuClockCapMhz { get; set; }
        public uint RefreshRateHz { get; set; }
        public int BrightnessPercent { get; set; }
    }

    private sealed class PowerPresetStoreData
    {
        public string ActivePreset { get; set; } = "balanced";
        public PowerPresetConfig? Eco { get; set; }
        public PowerPresetConfig? Balanced { get; set; }
        public PowerPresetConfig? Max { get; set; }
    }

    private sealed class ResizeBorderOverlay : Form
    {
        private const int WS_EX_TRANSPARENT = 0x00000020;
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int SWP_NOACTIVATE = 0x0010;
        private const int SW_SHOWNOACTIVATE = 4;
        private static readonly Color TransparentKeyColor = Color.Magenta;

        private bool _isDark;

        public ResizeBorderOverlay()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            StartPosition = FormStartPosition.Manual;
            DoubleBuffered = true;
            BackColor = TransparentKeyColor;
            TransparencyKey = TransparentKeyColor;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation => true;

        public void SetDarkTheme(bool isDark)
        {
            if (_isDark == isDark) return;
            _isDark = isDark;
            if (IsHandleCreated && Visible) Invalidate();
        }

        public void SyncToOwner(Form owner, bool visible)
        {
            if (IsDisposed || owner.IsDisposed) return;

            if (!visible || !owner.Visible || owner.WindowState == FormWindowState.Minimized)
            {
                if (Visible) Hide();
                return;
            }

            Rectangle b = owner.Bounds;
            if (!Visible)
                ShowWindow(Handle, SW_SHOWNOACTIVATE);

            SetWindowPos(Handle, owner.Handle, b.X, b.Y, b.Width, b.Height, SWP_NOACTIVATE);
            Invalidate();
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            if (ClientSize.Width <= 8 || ClientSize.Height <= 8) return;

            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.None;
            g.PixelOffsetMode = PixelOffsetMode.None;

            const int strokeWidth = 2;
            const int margin = 4;
            int x = margin;
            int y = margin;
            int w = Math.Max(1, ClientSize.Width - margin * 2 - strokeWidth);
            int h = Math.Max(1, ClientSize.Height - margin * 2 - strokeWidth);

            Color lineColor = _isDark ? Color.FromArgb(245, 248, 255) : Color.FromArgb(24, 28, 36);
            using Pen dashPen = new(lineColor, strokeWidth)
            {
                DashStyle = DashStyle.Custom,
                DashPattern = [3f, 3f],
                DashCap = DashCap.Flat,
                LineJoin = LineJoin.Miter
            };

            g.DrawRectangle(dashPen, x, y, w, h);
        }

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    }

    private sealed class PowerPresetToastOverlay : Form
    {
        private const int WS_EX_TOOLWINDOW = 0x00000080;
        private const int WS_EX_NOACTIVATE = 0x08000000;
        private const int SWP_NOACTIVATE = 0x0010;
        private const int SW_SHOWNOACTIVATE = 4;
        private static GraphicsPath CreateRoundedRectPath(Rectangle bounds, int radius)
        {
            int diameter = radius * 2;
            GraphicsPath path = new();
            path.AddArc(bounds.X, bounds.Y, diameter, diameter, 180, 90);
            path.AddArc(bounds.Right - diameter, bounds.Y, diameter, diameter, 270, 90);
            path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
            path.AddArc(bounds.X, bounds.Bottom - diameter, diameter, diameter, 90, 90);
            path.CloseFigure();
            return path;
        }
        private readonly System.Windows.Forms.Timer _hideTimer;
        private string _title = "BALANCED";
        private bool _isDark;
        private IntPtr _currentRegionRgn = IntPtr.Zero;

        public PowerPresetToastOverlay()
        {
            FormBorderStyle = FormBorderStyle.None;
            ShowInTaskbar = false;
            TopMost = true;
            StartPosition = FormStartPosition.Manual;
            DoubleBuffered = true;
            Opacity = 0.92;
            SetStyle(ControlStyles.OptimizedDoubleBuffer | ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint, true);

            _hideTimer = new System.Windows.Forms.Timer { Interval = 1600 };
            _hideTimer.Tick += (_, _) =>
            {
                _hideTimer.Stop();
                if (!IsDisposed && Visible) Hide();
            };
        }

        protected override CreateParams CreateParams
        {
            get
            {
                CreateParams cp = base.CreateParams;
                cp.ExStyle |= WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
                return cp;
            }
        }

        protected override bool ShowWithoutActivation => true;

        public void ShowPreset(PerformanceProfile profile, string detailText, bool isDark)
        {
            if (IsDisposed) return;
            _isDark = isDark;
            _title = profile switch
            {
                PerformanceProfile.BestPowerEfficiency => "ECO",
                PerformanceProfile.BestPerformance => "MAX",
                _ => "BALANCED"
            };

            Rectangle workArea = Screen.PrimaryScreen?.WorkingArea ?? Screen.AllScreens[0].WorkingArea;
            int w = 154;
            int h = 116;
            int x = workArea.Left + (workArea.Width - w) / 2;
            int y = workArea.Bottom - h - 56;

            if (!IsHandleCreated) _ = Handle;
            ApplyRoundedRegion(w, h, 22);

            if (!Visible)
                ShowWindow(Handle, SW_SHOWNOACTIVATE);

            SetWindowPos(Handle, new IntPtr(-1), x, y, w, h, SWP_NOACTIVATE);
            Invalidate();

            _hideTimer.Stop();
            _hideTimer.Start();
        }

        private void ApplyRoundedRegion(int width, int height, int radius)
        {
            IntPtr hRgn = CreateRoundRectRgn(0, 0, width + 1, height + 1, radius * 2, radius * 2);
            if (hRgn == IntPtr.Zero) return;
            Region = Region.FromHrgn(hRgn);
            if (_currentRegionRgn != IntPtr.Zero)
                DeleteObject(_currentRegionRgn);
            _currentRegionRgn = hRgn;
        }

        private void DrawPresetIcon(Graphics g, int centerX, int centerY, Color inkColor)
        {
            using Pen strokePen = new(inkColor, 1.85f)
            {
                StartCap = LineCap.Round,
                EndCap = LineCap.Round,
                LineJoin = LineJoin.Round
            };

            if (_title == "ECO")
            {
                using GraphicsPath leafPath = new();
                leafPath.AddBezier(
                    centerX - 11, centerY + 8,
                    centerX - 13, centerY - 7,
                    centerX + 3, centerY - 13,
                    centerX + 12, centerY - 10
                );
                leafPath.AddBezier(
                    centerX + 12, centerY - 10,
                    centerX + 11, centerY + 6,
                    centerX - 3, centerY + 12,
                    centerX - 11, centerY + 8
                );
                g.DrawPath(strokePen, leafPath);
                g.DrawLine(strokePen, centerX - 9, centerY + 7, centerX + 5, centerY - 4);
            }
            else if (_title == "MAX")
            {
                PointF[] bolt =
                [
                    new(centerX + 2, centerY - 13),
                    new(centerX - 9, centerY + 1),
                    new(centerX - 1, centerY + 1),
                    new(centerX - 2, centerY + 13),
                    new(centerX + 9, centerY - 1),
                    new(centerX + 1, centerY - 1)
                ];
                g.DrawPolygon(strokePen, bolt);
            }
            else
            {
                int[] ys = [centerY - 8, centerY, centerY + 8];
                int[] knobXs = [centerX + 5, centerX - 5, centerX + 3];
                for (int i = 0; i < 3; i++)
                {
                    int y = ys[i];
                    int kx = knobXs[i];
                    g.DrawLine(strokePen, centerX - 12, y, kx - 3, y);
                    g.DrawLine(strokePen, kx + 3, y, centerX + 12, y);
                    g.DrawEllipse(strokePen, kx - 3, y - 3, 6, 6);
                }
            }
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = System.Drawing.Text.TextRenderingHint.ClearTypeGridFit;

            Rectangle bounds = new(0, 0, ClientSize.Width, ClientSize.Height);

            // 1. 리퀴드 글래스 바디: 맑은 유리 틴트 + 부드러운 상하 수직 그라데이션
            using LinearGradientBrush glassBody = new(
                bounds,
                Color.FromArgb(244, 248, 252),
                Color.FromArgb(214, 222, 232),
                LinearGradientMode.Vertical
            );
            ColorBlend glassBlend = new()
            {
                Positions = [0.0f, 0.45f, 1.0f],
                Colors =
                [
                    Color.FromArgb(248, 250, 254),
                    Color.FromArgb(228, 234, 242),
                    Color.FromArgb(208, 217, 228)
                ]
            };
            glassBody.InterpolationColors = glassBlend;
            g.FillRectangle(glassBody, bounds);

            // 2. 유리 상단 볼록 굴절 하이라이트
            using GraphicsPath topLens = new();
            topLens.AddBezier(
                -8, 0,
                bounds.Width * 0.28f, bounds.Height * 0.36f,
                bounds.Width * 0.72f, bounds.Height * 0.36f,
                bounds.Width + 8, 0
            );
            topLens.CloseFigure();
            using LinearGradientBrush topLensBrush = new(
                new Rectangle(0, 0, bounds.Width, (int)(bounds.Height * 0.42f)),
                Color.FromArgb(190, 255, 255, 255),
                Color.FromArgb(35, 255, 255, 255),
                LinearGradientMode.Vertical
            );
            g.FillPath(topLensBrush, topLens);

            // 3. 유리 내부 굴절 캐스틱(빛의 굴절선)
            using Pen causticPen = new(Color.FromArgb(150, 255, 255, 255), 1.2f);
            g.DrawBezier(
                causticPen,
                14, (int)(bounds.Height * 0.58),
                bounds.Width * 0.38f, (int)(bounds.Height * 0.46),
                bounds.Width * 0.65f, (int)(bounds.Height * 0.68),
                bounds.Width - 14, (int)(bounds.Height * 0.52)
            );

            // 4. 유리 가장자리 얇은 빛 반사 림(테두리 선 없이 내측 반사광만 표현)
            using GraphicsPath innerRimPath = CreateRoundedRectPath(
                new Rectangle(2, 2, bounds.Width - 4, bounds.Height - 4),
                20
            );
            using LinearGradientBrush rimBrush = new(
                bounds,
                Color.FromArgb(220, 255, 255, 255),
                Color.FromArgb(65, 255, 255, 255),
                LinearGradientMode.ForwardDiagonal
            );
            using Pen rimPen = new(rimBrush, 1.3f);
            g.DrawPath(rimPen, innerRimPath);

            Color inkColor = Color.FromArgb(28, 32, 38);
            DrawPresetIcon(g, bounds.Width / 2, 42, inkColor);

            using Font titleFont = new("Segoe UI", 10.5f, FontStyle.Bold);
            using SolidBrush titleBrush = new(inkColor);
            using StringFormat sf = new()
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center,
                FormatFlags = StringFormatFlags.NoWrap
            };

            g.DrawString(
                _title,
                titleFont,
                titleBrush,
                new RectangleF(8, 68, bounds.Width - 16, 28),
                sf
            );
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _hideTimer.Dispose();
                if (_currentRegionRgn != IntPtr.Zero)
                {
                    DeleteObject(_currentRegionRgn);
                    _currentRegionRgn = IntPtr.Zero;
                }
            }
            base.Dispose(disposing);
        }

        [DllImport("gdi32.dll")]
        private static extern IntPtr CreateRoundRectRgn(int nLeftRect, int nTopRect, int nRightRect, int nBottomRect, int nWidthEllipse, int nHeightEllipse);

        [DllImport("gdi32.dll")]
        private static extern bool DeleteObject(IntPtr hObject);

        [DllImport("user32.dll")]
        private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);
    }

    private sealed class WindowBoundsState
    {
        public bool ResizeUnlocked { get; set; }
        public bool HasCustomSize { get; set; }
        public int Width { get; set; }
        public int Height { get; set; }
        public int? Left { get; set; }
        public int? Top { get; set; }
        public double UiScale { get; set; } = 1.0;
    }

    private static readonly PropertyInfo? LegacyPCoreListProp = typeof(AppSettings).GetProperty("PCoreProcesses");

    private const int WM_NCHITTEST = 0x0084;
    private const int WM_HOTKEY = 0x0312;

    private const int HTLEFT = 10;
    private const int HTRIGHT = 11;
    private const int HTTOP = 12;
    private const int HTTOPLEFT = 13;
    private const int HTTOPRIGHT = 14;
    private const int HTBOTTOM = 15;
    private const int HTBOTTOMLEFT = 16;
    private const int HTBOTTOMRIGHT = 17;
    private const int ResizeGripThickness = 8;

    private const uint MOD_ALT = 0x0001;
    private const uint MOD_NOREPEAT = 0x4000;
    private const int HOTKEY_GAME_HUD = 0xA001;  // Alt + X
    private const int HOTKEY_MEDIA_HUD = 0xA002; // Alt + V
    private const uint VK_X = 0x58;
    private const uint VK_V = 0x56;

    private const int BaseLogicalWidth = 492;
    private const int BaseLogicalHeight = 456;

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
    private readonly object _presetLock = new();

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
    private ResizeBorderOverlay? _resizeOverlay;
    private PowerPresetToastOverlay? _presetToast;
    private long _lastFnPresetTick;
    private long _ignoreDeactivateUntilTick;
    private void ArmDeactivateGrace(int milliseconds = 1000)
    {
        _ignoreDeactivateUntilTick = Environment.TickCount64 + milliseconds;
    }
    private bool _isDarkTheme;
    private bool _isPinnedOpen;
    private bool _isResizeUnlocked;
    private bool _hasCustomSize;
    private int? _savedWidth;
    private int? _savedHeight;
    private bool _hotkeysRegistered;
    private bool _messageFilterInstalled;
    private double _uiScale = 1.0;
    private bool _hasSavedLocation;
    private bool _startupShownOnce;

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
    private PowerPresetStoreData _presets = new();
    private int _currentBrightnessPercent = 80;
    private DateTime _lastBrightnessPollUtc = DateTime.MinValue;
    private System.Threading.Timer? _sessionTimer;

    private ToolStripMenuItem? _trayItemHud, _trayItemMediaHud, _trayItemFanQuiet, _trayItemFanAuto, _trayItemFanCool;
    private ToolStripMenuItem? _trayItemPowerEco, _trayItemPowerBalanced, _trayItemPowerMax;

    private string _fanError = "";
    private bool _fanCommandBusy;
    private readonly bool _fanSupported;
    private bool _coolMode, _quietMode, _manualFanMode, _fanOverrideApplied, _closing;
    private int _manualFanDutyPercent = 50;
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

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    // [1] 기존 EnumDisplaySettings 선언과 DEVMODE 구조체 자리에 그대로 교체
    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool EnumDisplayDevices(string? lpDevice, uint iDevNum, ref DISPLAY_DEVICE lpDisplayDevice, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern bool EnumDisplaySettings(string? deviceName, int modeNum, ref DEVMODE devMode);

    [DllImport("user32.dll", CharSet = CharSet.Auto)]
    private static extern int ChangeDisplaySettingsEx(string? lpszDeviceName, ref DEVMODE lpDevMode, IntPtr hwnd, uint dwflags, IntPtr lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Auto)]
    private struct DISPLAY_DEVICE
    {
        public int cb;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceString;
        public uint StateFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceID;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DeviceKey;
    }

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
        InitPresets();

        _pCoreAffinity = new PCoreAffinityService(_platform.IsAmd, _settings.ToServiceRules());
        _pCoreAffinity.EnforceNow();

        Text = _platform.PlatformFamily;
        FormBorderStyle = FormBorderStyle.None;
        MaximizeBox = false;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = KeyPreview = true;
        AutoScaleMode = AutoScaleMode.None;
        BackColor = Color.FromArgb(246, 247, 251);

        LoadSavedWindowBounds();
        ApplyDynamicWindowBounds(null, null, _uiScale, persist: false);
        PositionAboveTaskbar();

        _webView = new WebView2 { Dock = DockStyle.Fill };
        Controls.Add(_webView);
        ApplyResizePadding();
        _isBatteryLimitActive = GetHpBatteryHealthManagerStatus();

        Load += async (_, _) =>
        {
            ApplyDynamicWindowBounds(null, null, _uiScale, persist: false);
            PositionAboveTaskbar();
            SyncResizeBorderOverlay();
            if (Environment.TickCount64 < 120_000) await Task.Delay(3000);
            await InitializeWebViewAsync();
            _ = Task.Run(HardwareMonitoringLoop);
            _ = Task.Run(PrewarmHudForms);
        };
        Move += (_, _) =>
        {
            SyncResizeBorderOverlay();
            if (_startupShownOnce)
            {
                _hasSavedLocation = true;
                SaveWindowBounds();
            }
        };
        Resize += (_, _) =>
        {
            if (!IsDisposed && !_closing && IsHandleCreated && _isResizeUnlocked && WindowState == FormWindowState.Normal)
            {
                _hasCustomSize = true;
                _hasSavedLocation = true;
                _savedWidth = Width;
                _savedHeight = Height;
                SaveWindowBounds();
                SendUIRefresh();
            }
            SyncResizeBorderOverlay();
        };
        VisibleChanged += (_, _) =>
        {
            if (Visible)
            {
                ArmDeactivateGrace(1200);
                if (!_startupShownOnce)
                    _startupShownOnce = true;
                if (!_hasSavedLocation)
                    PositionAboveTaskbar();
            }
            SyncResizeBorderOverlay();
        };
        ResizeEnd += (_, _) =>
        {
            if (!IsDisposed)
            {
                _hasSavedLocation = true;
                _hasCustomSize = true;
                _savedWidth = Width;
                _savedHeight = Height;
                ApplyDynamicWindowBounds(Width, Height, _uiScale, persist: true);
                SyncResizeBorderOverlay();
                SendUIRefresh();
            }
        };
        Deactivate += (_, _) =>
        {
            if (_closing || IsDisposed || _isPinnedOpen || _isResizeUnlocked)
                return;

            if (!_startupShownOnce || Environment.TickCount64 < _ignoreDeactivateUntilTick)
                return;

            if (Bounds.Contains(Cursor.Position))
                return;

            Hide();
        };
        KeyDown += (_, e) =>
        {
            if (e.KeyCode == Keys.Escape && !_isPinnedOpen && !_isResizeUnlocked)
            {
                Hide();
                e.Handled = true;
            }
        };

        CreateTray();
        _omenKeyService.DiagnosticMessage += AppSettingsStore.Log;
        _omenKeyService.OmenKeyPressed += () => { if (!_closing && !IsDisposed) try { BeginInvoke(new Action(ToggleFromOmenKey)); } catch { } };
        _omenKeyService.FnPresetKeyPressed += OnFnPresetKeyReceived;
        _omenKeyService.Start();
    }

    private static string PresetsFilePath => Path.Combine(CurveDir, "presets.json");

    private static string PresetKeyFromProfile(PerformanceProfile profile) => profile switch
    {
        PerformanceProfile.BestPowerEfficiency => "eco",
        PerformanceProfile.BestPerformance => "max",
        _ => "balanced"
    };

    private static PerformanceProfile ProfileFromPresetKey(string? key) => key?.Trim().ToLowerInvariant() switch
    {
        "eco" or "efficient" => PerformanceProfile.BestPowerEfficiency,
        "max" or "performance" => PerformanceProfile.BestPerformance,
        _ => PerformanceProfile.Balanced
    };

    private PowerPresetConfig CaptureCurrentAsPresetConfig()
    {
        uint hz = GetCurrentDisplayRefreshRate();
        int brightness = Math.Clamp(_currentBrightnessPercent, 0, 100);
        return new PowerPresetConfig
        {
            CpuPl1Watts = _cpuPl1Watts,
            CpuPl2Watts = _cpuPl2Watts,
            CpuTauSeconds = _cpuTauSeconds,
            AmdUvOffset = _amdUvOffset,
            Tpp250AutoBalance = _tpp250AutoBalance,
            TppCpuWatts = _tppCpuSimultaneousWatts,
            GpuCtgp = _gpuCtgp,
            GpuDynamicBoost = _gpuDynamicBoost,
            GpuClockCapMhz = _gpuClockCapMhz ?? 0,
            RefreshRateHz = hz,
            BrightnessPercent = brightness
        };
    }

    private void InitPresets()
    {
        int? sysBrightness = ReadCurrentBrightnessPercent();
        if (sysBrightness.HasValue)
            _currentBrightnessPercent = sysBrightness.Value;

        PowerPresetConfig seed = CaptureCurrentAsPresetConfig();
        var loaded = TryLoadPresetsFile();

        lock (_presetLock)
        {
            if (loaded != null)
            {
                _presets = new PowerPresetStoreData
                {
                    ActivePreset = string.IsNullOrWhiteSpace(loaded.ActivePreset) ? PresetKeyFromProfile(_currentPowerProfile) : loaded.ActivePreset,
                    Eco = loaded.Eco ?? seed,
                    Balanced = loaded.Balanced ?? seed,
                    Max = loaded.Max ?? seed
                };
                _currentPowerProfile = ProfileFromPresetKey(_presets.ActivePreset);
                var activeCfg = GetPresetConfigLocked(_currentPowerProfile);
                if (activeCfg.BrightnessPercent is >= 0 and <= 100)
                    _currentBrightnessPercent = activeCfg.BrightnessPercent;
            }
            else
            {
                _presets = new PowerPresetStoreData
                {
                    ActivePreset = PresetKeyFromProfile(_currentPowerProfile),
                    Eco = seed,
                    Balanced = seed,
                    Max = seed
                };
            }
        }
        SavePresetsToDisk();
    }

    private static PowerPresetStoreData? TryLoadPresetsFile()
    {
        try
        {
            if (!File.Exists(PresetsFilePath)) return null;
            return JsonSerializer.Deserialize<PowerPresetStoreData>(File.ReadAllText(PresetsFilePath));
        }
        catch { return null; }
    }

    private PowerPresetConfig GetPresetConfigLocked(PerformanceProfile profile)
    {
        PowerPresetConfig fallback = CaptureCurrentAsPresetConfig();
        return profile switch
        {
            PerformanceProfile.BestPowerEfficiency => _presets.Eco ??= fallback,
            PerformanceProfile.BestPerformance => _presets.Max ??= fallback,
            _ => _presets.Balanced ??= fallback
        };
    }

    private void SavePresetsToDisk()
    {
        try
        {
            Directory.CreateDirectory(CurveDir);
            string json;
            lock (_presetLock)
            {
                json = JsonSerializer.Serialize(_presets, new JsonSerializerOptions { WriteIndented = true });
            }
            string temp = PresetsFilePath + ".tmp";
            try
            {
                File.WriteAllText(temp, json);
                File.Move(temp, PresetsFilePath, true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        catch (Exception ex)
        {
            AppSettingsStore.Log($"[Preset] 프리셋 파일 저장 실패: {ex.Message}");
        }
    }

    private void SaveCurrentSettingsToPreset(PerformanceProfile profile)
    {
        PowerPresetConfig snapshot = CaptureCurrentAsPresetConfig();
        lock (_presetLock)
        {
            switch (profile)
            {
                case PerformanceProfile.BestPowerEfficiency:
                    _presets.Eco = snapshot;
                    break;
                case PerformanceProfile.BestPerformance:
                    _presets.Max = snapshot;
                    break;
                default:
                    _presets.Balanced = snapshot;
                    break;
            }
            _presets.ActivePreset = PresetKeyFromProfile(_currentPowerProfile);
        }
        SavePresetsToDisk();
    }

    private void SyncCurrentSettingsIntoActivePreset()
    {
        PerformanceProfile active;
        lock (_stateLock) { active = _currentPowerProfile; }
        SaveCurrentSettingsToPreset(active);
    }

    private static int? ReadCurrentBrightnessPercent()
    {
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\wmi", "SELECT CurrentBrightness FROM WmiMonitorBrightness");
            foreach (ManagementObject obj in searcher.Get())
            {
                object? raw = obj["CurrentBrightness"];
                if (raw == null) continue;
                int v = Convert.ToInt32(raw);
                return Math.Clamp(v, 0, 100);
            }
        }
        catch { }
        return null;
    }

    private static bool TrySetBrightnessPercent(int percent)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        try
        {
            using var searcher = new ManagementObjectSearcher(@"root\wmi", "SELECT * FROM WmiMonitorBrightnessMethods");
            foreach (ManagementObject obj in searcher.Get())
            {
                using var inParams = obj.GetMethodParameters("WmiSetBrightness");
                inParams["Brightness"] = (byte)clamped;
                inParams["Timeout"] = (uint)1;
                obj.InvokeMethod("WmiSetBrightness", inParams, null);
                return true;
            }
        }
        catch { }
        return false;
    }

    internal void OnFnPresetKeyReceived()
    {
        if (_closing || IsDisposed) return;
        long now = Environment.TickCount64;
        if (now - _lastFnPresetTick < 250) return;
        _lastFnPresetTick = now;

        Action runOnUi = () =>
        {
            if (_closing || IsDisposed) return;
            try
            {
                PerformanceProfile current;
                lock (_stateLock) { current = _currentPowerProfile; }

                PerformanceProfile next = current switch
                {
                    PerformanceProfile.BestPowerEfficiency => PerformanceProfile.Balanced,
                    PerformanceProfile.Balanced => PerformanceProfile.BestPerformance,
                    _ => PerformanceProfile.BestPowerEfficiency
                };

                AppSettingsStore.Log($"[Fn+P] 프리셋 전환 실행: {current} -> {next}");
                ManualSetPowerProfile(next, forceWebRefresh: true);

                bool mainWindowActive = Visible && (ContainsFocus || ActiveForm == this);
                if (!mainWindowActive)
                {
                    if (_presetToast is null || _presetToast.IsDisposed)
                        _presetToast = new PowerPresetToastOverlay();
                    _presetToast.ShowPreset(next, "", _isDarkTheme);
                }
            }
            catch (Exception ex)
            {
                AppSettingsStore.Log($"[Fn+P] 프리셋 전환 중 예외: {ex}");
            }
        };

        if (!IsHandleCreated)
        {
            runOnUi();
            return;
        }

        if (InvokeRequired)
        {
            try { BeginInvoke(runOnUi); }
            catch (Exception ex)
            {
                AppSettingsStore.Log($"[Fn+P] BeginInvoke 실패, 직접 실행 시도: {ex.Message}");
                runOnUi();
            }
            return;
        }

        runOnUi();
    }

    private void ApplyResizePadding()
    {
        if (IsDisposed) return;
        Padding desired = _isResizeUnlocked ? new Padding(ResizeGripThickness) : Padding.Empty;
        if (Padding != desired)
            Padding = desired;
    }

    private ResizeBorderOverlay EnsureResizeOverlayCreated()
    {
        if (_resizeOverlay is null || _resizeOverlay.IsDisposed)
        {
            _resizeOverlay = new ResizeBorderOverlay();
            _resizeOverlay.SetDarkTheme(_isDarkTheme);
            _ = _resizeOverlay.Handle;
        }
        return _resizeOverlay;
    }

    private void SyncResizeBorderOverlay()
    {
        if (IsDisposed || _closing) return;
        if (InvokeRequired)
        {
            try { BeginInvoke(new Action(SyncResizeBorderOverlay)); } catch { }
            return;
        }

        ApplyResizePadding();

        bool showOverlay = _isResizeUnlocked && Visible && WindowState != FormWindowState.Minimized;
        if (!showOverlay)
        {
            if (_resizeOverlay is { IsDisposed: false, Visible: true })
                _resizeOverlay.Hide();
            return;
        }

        var overlay = EnsureResizeOverlayCreated();
        overlay.SetDarkTheme(_isDarkTheme);
        overlay.SyncToOwner(this, visible: true);
    }

    public bool PreFilterMessage(ref Message m) => false;

    private static string WindowBoundsFilePath => Path.Combine(CurveDir, "window-bounds.json");

    private void LoadSavedWindowBounds()
    {
        try
        {
            if (!File.Exists(WindowBoundsFilePath)) return;
            var state = JsonSerializer.Deserialize<WindowBoundsState>(File.ReadAllText(WindowBoundsFilePath));
            if (state == null) return;

            _isResizeUnlocked = state.ResizeUnlocked;
            if (double.IsFinite(state.UiScale) && state.UiScale > 0)
                _uiScale = Math.Clamp(state.UiScale, 0.75, 2.5);

            if (state.HasCustomSize && state.Width >= 380 && state.Height >= 280)
            {
                _hasCustomSize = true;
                _savedWidth = state.Width;
                _savedHeight = state.Height;
                Size = new Size(state.Width, state.Height);
            }

            if (state.Left.HasValue && state.Top.HasValue)
            {
                Location = new Point(state.Left.Value, state.Top.Value);
                _hasSavedLocation = true;
            }
        }
        catch { }
    }

    private void SaveWindowBounds()
    {
        try
        {
            if (IsDisposed || _closing) return;
            Directory.CreateDirectory(CurveDir);
            int w = _hasCustomSize && _savedWidth is >= 380 ? _savedWidth.Value : Width;
            int h = _hasCustomSize && _savedHeight is >= 280 ? _savedHeight.Value : Height;
            var state = new WindowBoundsState
            {
                ResizeUnlocked = _isResizeUnlocked,
                HasCustomSize = _hasCustomSize,
                Width = w,
                Height = h,
                Left = _hasSavedLocation ? Location.X : null,
                Top = _hasSavedLocation ? Location.Y : null,
                UiScale = _uiScale
            };
            string temp = WindowBoundsFilePath + ".tmp";
            try
            {
                File.WriteAllText(temp, JsonSerializer.Serialize(state));
                File.Move(temp, WindowBoundsFilePath, true);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }
        catch { }
    }

    private void ApplyDynamicWindowBounds(int? requestedWidth, int? requestedHeight, double? requestedScale, bool persist = true)
    {
        if (IsDisposed) return;

        if (requestedScale.HasValue && double.IsFinite(requestedScale.Value))
            _uiScale = Math.Clamp(requestedScale.Value, 0.75, 2.5);

        Rectangle workArea = Screen.FromControl(this).WorkingArea;
        double dpiScale = Math.Max(1.0, DeviceDpi / 96.0);

        int maxAllowedW = Math.Max(420, (int)(workArea.Width * 0.90));
        int maxAllowedH = Math.Max(320, (int)(workArea.Height * 0.90));

        int defaultW = (int)Math.Round(BaseLogicalWidth * dpiScale * _uiScale);
        int defaultH = (int)Math.Round(BaseLogicalHeight * dpiScale * _uiScale);

        int? explicitW = requestedWidth.HasValue && requestedWidth.Value > 120
            ? requestedWidth.Value
            : (_hasCustomSize && _savedWidth is > 120 ? _savedWidth.Value : null);
        int? explicitH = requestedHeight.HasValue && requestedHeight.Value > 120
            ? requestedHeight.Value
            : (_hasCustomSize && _savedHeight is > 120 ? _savedHeight.Value : null);

        int targetW = Math.Clamp(explicitW ?? defaultW, 380, maxAllowedW);
        int targetH = Math.Clamp(explicitH ?? defaultH, 280, maxAllowedH);

        if (explicitW.HasValue || explicitH.HasValue)
        {
            _hasCustomSize = true;
            _savedWidth = targetW;
            _savedHeight = targetH;
        }

        if (!_isResizeUnlocked)
        {
            MinimumSize = MaximumSize = Size.Empty;
            if (Size != new Size(targetW, targetH))
                Size = new Size(targetW, targetH);
            MinimumSize = MaximumSize = new Size(targetW, targetH);
        }
        else
        {
            MinimumSize = new Size(380, 280);
            MaximumSize = new Size(maxAllowedW, maxAllowedH);
            if (Size != new Size(targetW, targetH))
                Size = new Size(targetW, targetH);
        }

        if (_hasSavedLocation)
        {
            int clampedX = Math.Clamp(Location.X, workArea.Left + 4, Math.Max(workArea.Left + 4, workArea.Right - Width - 4));
            int clampedY = Math.Clamp(Location.Y, workArea.Top + 4, Math.Max(workArea.Top + 4, workArea.Bottom - Height - 4));
            if (Location.X != clampedX || Location.Y != clampedY)
                Location = new Point(clampedX, clampedY);
        }
        else
        {
            PositionAboveTaskbar();
        }

        SyncResizeBorderOverlay();
        if (persist) SaveWindowBounds();
    }

    private int HitTestResizeBorder(IntPtr lParam)
    {
        long raw = lParam.ToInt64();
        int xScreen = unchecked((short)(raw & 0xFFFF));
        int yScreen = unchecked((short)((raw >> 16) & 0xFFFF));
        Point clientPt = PointToClient(new Point(xScreen, yScreen));
        int grip = ResizeGripThickness;

        bool left = clientPt.X >= 0 && clientPt.X < grip;
        bool right = clientPt.X <= ClientSize.Width && clientPt.X > ClientSize.Width - grip;
        bool top = clientPt.Y >= 0 && clientPt.Y < grip;
        bool bottom = clientPt.Y <= ClientSize.Height && clientPt.Y > ClientSize.Height - grip;

        if (top && left) return HTTOPLEFT;
        if (top && right) return HTTOPRIGHT;
        if (bottom && left) return HTBOTTOMLEFT;
        if (bottom && right) return HTBOTTOMRIGHT;
        if (left) return HTLEFT;
        if (right) return HTRIGHT;
        if (top) return HTTOP;
        if (bottom) return HTBOTTOM;
        return 0;
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        RegisterHudHotkeys();
        SetResizeUnlocked(_isResizeUnlocked, persist: false);
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        UnregisterHudHotkeys();
        base.OnHandleDestroyed(e);
    }

    private void RegisterHudHotkeys()
    {
        if (_hotkeysRegistered || !IsHandleCreated) return;
        bool okGame = RegisterHotKey(Handle, HOTKEY_GAME_HUD, MOD_ALT | MOD_NOREPEAT, VK_X);
        bool okMedia = RegisterHotKey(Handle, HOTKEY_MEDIA_HUD, MOD_ALT | MOD_NOREPEAT, VK_V);
        _hotkeysRegistered = okGame || okMedia;
        if (!okGame) AppSettingsStore.Log("Alt+X (게임 HUD) 단축키 등록 실패");
        if (!okMedia) AppSettingsStore.Log("Alt+V (미디어 HUD) 단축키 등록 실패");
    }

    private void UnregisterHudHotkeys()
    {
        if (!_hotkeysRegistered || !IsHandleCreated) return;
        UnregisterHotKey(Handle, HOTKEY_GAME_HUD);
        UnregisterHotKey(Handle, HOTKEY_MEDIA_HUD);
        _hotkeysRegistered = false;
    }

    protected override void WndProc(ref Message m)
    {
        if (m.Msg == WM_NCHITTEST && _isResizeUnlocked && WindowState == FormWindowState.Normal)
        {
            int hit = HitTestResizeBorder(m.LParam);
            if (hit != 0)
            {
                m.Result = new IntPtr(hit);
                return;
            }
        }

        if (m.Msg == WM_HOTKEY)
        {
            int id = m.WParam.ToInt32();
            if (id == HOTKEY_GAME_HUD)
            {
                ToggleGameHud();
                return;
            }
            if (id == HOTKEY_MEDIA_HUD)
            {
                ToggleMediaHud();
                return;
            }
        }

        base.WndProc(ref m);
    }

    private void PrewarmHudForms()
    {
        try
        {
            Thread.Sleep(600);
            if (_closing || IsDisposed) return;
            BeginInvoke(() =>
            {
                if (_closing || IsDisposed) return;
                EnsureGameHudCreated();
                EnsureMediaHudCreated();
            });
        }
        catch { }
    }

    private FormGameHud EnsureGameHudCreated()
    {
        if (_hud is null || _hud.IsDisposed)
        {
            _hud = new FormGameHud(this, _isDarkTheme);
            _hud.ShowInTaskbar = false;
            _hud.TopMost = true;
            _hud.FormClosing += (_, e) =>
            {
                if (!_closing && !IsDisposed)
                {
                    e.Cancel = true;
                    _hud?.Hide();
                    RequestUiRefreshOnUiThread();
                }
            };
            _ = _hud.Handle;
        }
        _hud.SetDarkTheme(_isDarkTheme);
        return _hud;
    }

    private FormMediaHud EnsureMediaHudCreated()
    {
        if (_mediaHud is null || _mediaHud.IsDisposed)
        {
            _mediaHud = new FormMediaHud(_isDarkTheme);
            _mediaHud.ShowInTaskbar = false;
            _mediaHud.TopMost = true;
            _mediaHud.FormClosing += (_, e) =>
            {
                if (!_closing && !IsDisposed)
                {
                    e.Cancel = true;
                    _mediaHud?.Hide();
                    RequestUiRefreshOnUiThread();
                }
            };
            _ = _mediaHud.Handle;
        }
        _mediaHud.SetDarkTheme(_isDarkTheme);
        return _mediaHud;
    }

    private void ToggleGameHud()
    {
        if (_closing || IsDisposed) return;
        if (!InvokeRequired)
        {
            var hud = EnsureGameHudCreated();
            if (hud.Visible)
            {
                hud.Hide();
            }
            else
            {
                hud.RefreshContent(forceBackdropCapture: true);
                hud.Show();
                hud.BringToFront();
                hud.RefreshContent(forceBackdropCapture: true);
            }
            SendUIRefresh();
            return;
        }
        try { BeginInvoke(new Action(ToggleGameHud)); } catch { }
    }

    private void ToggleMediaHud()
    {
        if (_closing || IsDisposed) return;
        if (!InvokeRequired)
        {
            var mediaHud = EnsureMediaHudCreated();
            if (mediaHud.Visible)
            {
                mediaHud.Hide();
            }
            else
            {
                mediaHud.Show();
                mediaHud.BringToFront();
                _ = mediaHud.RefreshMediaWindowTitleAsync();
            }
            SendUIRefresh();
            return;
        }
        try { BeginInvoke(new Action(ToggleMediaHud)); } catch { }
    }

    private void SetResizeUnlocked(bool unlocked, bool persist = true)
    {
        if (IsDisposed) return;

        Rectangle workArea = Screen.FromControl(this).WorkingArea;
        double dpiScale = Math.Max(1.0, DeviceDpi / 96.0);
        int maxW = Math.Max(420, (int)(workArea.Width * 0.90));
        int maxH = Math.Max(320, (int)(workArea.Height * 0.90));

        int defaultW = Math.Clamp((int)Math.Round(BaseLogicalWidth * dpiScale * _uiScale), 380, maxW);
        int defaultH = (int)Math.Round(BaseLogicalHeight * dpiScale * _uiScale);

        int currentW = Width > 120 ? Width : defaultW;
        int currentH = Height > 120 ? Height : defaultH;

        if (!_hasCustomSize && (currentW != defaultW || currentH != defaultH))
        {
            _hasCustomSize = true;
            _savedWidth = currentW;
            _savedHeight = currentH;
        }

        int targetW = _hasCustomSize
            ? Math.Clamp(_savedWidth ?? currentW, 380, maxW)
            : defaultW;
        int targetH = _hasCustomSize
            ? Math.Clamp(_savedHeight ?? currentH, 280, maxH)
            : defaultH;

        if (!unlocked && Width >= 380 && Height >= 280)
        {
            _hasCustomSize = true;
            _savedWidth = Width;
            _savedHeight = Height;
            targetW = Math.Clamp(Width, 380, maxW);
            targetH = Math.Clamp(Height, 280, maxH);
        }

        _isResizeUnlocked = unlocked;
        FormBorderStyle = FormBorderStyle.None;
        MaximizeBox = false;
        ApplyResizePadding();

        if (unlocked)
        {
            MinimumSize = new Size(380, 280);
            MaximumSize = new Size(maxW, maxH);
            if (Size != new Size(targetW, targetH))
                Size = new Size(targetW, targetH);
        }
        else
        {
            MinimumSize = MaximumSize = Size.Empty;
            if (Size != new Size(targetW, targetH))
                Size = new Size(targetW, targetH);
            MinimumSize = MaximumSize = new Size(targetW, targetH);
        }

        if (!_hasSavedLocation) PositionAboveTaskbar();
        SyncResizeBorderOverlay();
        if (persist) SaveWindowBounds();
    }

    private void ToggleFromOmenKey()
    {
        if (Visible && ContainsFocus) { if (!_isPinnedOpen && !_isResizeUnlocked) Hide(); }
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
            if (core == null) return;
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
        SendUIRefresh(ignoreVisibility: true);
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
            ApplyResizePadding();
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
        try
        {
            if (_webView?.CoreWebView2 == null || _webView.IsDisposed) return;
            string json = JsonSerializer.Serialize(payload);
            if (_webView.InvokeRequired)
            {
                _webView.BeginInvoke(() => { try { _webView.CoreWebView2?.PostWebMessageAsJson(json); } catch { } });
            }
            else
            {
                _webView.CoreWebView2.PostWebMessageAsJson(json);
            }
        }
        catch { }
    }

    private void RequestUiRefreshOnUiThread()
    {
        if (_closing || IsDisposed) return;
        try
        {
            BeginInvoke(() =>
            {
                if (_closing || IsDisposed) return;
                if (_hud is { IsDisposed: false, Visible: true })
                    _hud.RefreshContent(forceBackdropCapture: false);
                if (Visible)
                    SendUIRefresh();
            });
        }
        catch { }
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

    private static double GetDoubleProp(JsonElement el, string key, double fallback)
    {
        if (el.ValueKind != JsonValueKind.Object || !el.TryGetProperty(key, out var p)) return fallback;
        if (p.ValueKind == JsonValueKind.Number && p.TryGetDouble(out double d) && double.IsFinite(d)) return d;
        return fallback;
    }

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
        string cmd = GetStringProp(root, "cmd", "type", "command", "action").Trim().ToUpperInvariant();
        switch (cmd)
        {
            case "READY":
            case "INIT":
            case "REQUEST_STATE":
            case "SYNC_STATE":
                SendUIRefresh(ignoreVisibility: true);
                break;
            case "DRAG_WINDOW": DragWindow(Handle); break;
            case "RESIZE_WINDOW":
                {
                    if (!_isResizeUnlocked) break;
                    int? w = null, h = null;
                    double? sc = null;
                    JsonElement src = (root.TryGetProperty("payload", out var rp) && rp.ValueKind == JsonValueKind.Object) ? rp : root;
                    if (src.TryGetProperty("width", out var wp) && wp.TryGetInt32(out int wv) && wv >= 380) w = wv;
                    if (src.TryGetProperty("height", out var hp) && hp.TryGetInt32(out int hv) && hv >= 280) h = hv;
                    if (src.TryGetProperty("scale", out var sp) && sp.TryGetDouble(out double sv)) sc = sv;
                    if (w.HasValue || h.HasValue)
                    {
                        try
                        {
                            BeginInvoke(() =>
                            {
                                _hasCustomSize = true;
                                if (w.HasValue) _savedWidth = w.Value;
                                if (h.HasValue) _savedHeight = h.Value;
                                ApplyDynamicWindowBounds(_savedWidth, _savedHeight, sc, persist: true);
                            });
                        }
                        catch { }
                    }
                    break;
                }
            case "SET_WINDOW_SCALE":
                {
                    double nextScale = _uiScale;
                    if (root.TryGetProperty("payload", out var sp) && sp.ValueKind == JsonValueKind.Object)
                        nextScale = GetDoubleProp(sp, "scale", nextScale);
                    else
                        nextScale = GetDoubleProp(root, "scale", nextScale);
                    try { BeginInvoke(() => { ApplyDynamicWindowBounds(null, null, nextScale, persist: true); SendUIRefresh(); }); } catch { }
                    break;
                }
            case "OPEN_CALC":
            case "TOGGLE_CALC":
            case "LAUNCH_CALC":
            case "OPEN_CALCULATOR":
                break;
            case "CLOSE_WINDOW":
            case "MINIMIZE_TO_TRAY":
            case "HIDE_TO_TRAY":
                if (!_isPinnedOpen && !_isResizeUnlocked) Hide();
                break;
            case "EXIT_APP":
            case "QUIT_APP":
                _closing = true;
                Application.Exit();
                break;
            case "TOGGLE_HUD":
            case "TOGGLE_GAME_HUD":
                ToggleGameHud();
                break;
            case "SET_GAME_HUD":
                {
                    bool want = root.TryGetProperty("payload", out var hp) && hp.ValueKind is JsonValueKind.True or JsonValueKind.False
                        ? hp.GetBoolean() : GetBoolProp(root, "enabled", _hud is null || _hud.IsDisposed);
                    bool currentlyOpen = _hud is { IsDisposed: false, Visible: true };
                    if (want != currentlyOpen) ToggleGameHud();
                    break;
                }
            case "TOGGLE_MEDIA_HUD":
                ToggleMediaHud();
                break;
            case "SET_MEDIA_HUD":
                {
                    bool want = root.TryGetProperty("payload", out var mp) && mp.ValueKind is JsonValueKind.True or JsonValueKind.False
                        ? mp.GetBoolean() : GetBoolProp(root, "enabled", _mediaHud is null || _mediaHud.IsDisposed);
                    bool currentlyOpen = _mediaHud is { IsDisposed: false, Visible: true };
                    if (want != currentlyOpen) ToggleMediaHud();
                    break;
                }
            case "TOGGLE_RESIZE_LOCK":
            case "TOGGLE_WINDOW_RESIZE":
                try
                {
                    BeginInvoke(() =>
                    {
                        bool nextUnlocked = !_isResizeUnlocked;
                        if (!nextUnlocked && Width >= 380 && Height >= 280)
                        {
                            _hasCustomSize = true;
                            _hasSavedLocation = true;
                            _savedWidth = Width;
                            _savedHeight = Height;
                        }
                        SetResizeUnlocked(nextUnlocked, persist: true);
                        SendUIRefresh();
                    });
                }
                catch { }
                break;

            case "SET_RESIZE_LOCK":
            case "SET_WINDOW_RESIZE_LOCK":
                {
                    bool unlocked = root.TryGetProperty("payload", out var rp) && rp.ValueKind is JsonValueKind.True or JsonValueKind.False
                        ? rp.GetBoolean()
                        : GetBoolProp(root, "unlocked", !GetBoolProp(root, "locked", _isResizeUnlocked));
                    try
                    {
                        BeginInvoke(() =>
                        {
                            if (!unlocked && Width >= 380 && Height >= 280)
                            {
                                _hasCustomSize = true;
                                _hasSavedLocation = true;
                                _savedWidth = Width;
                                _savedHeight = Height;
                            }
                            SetResizeUnlocked(unlocked, persist: true);
                            SendUIRefresh();
                        });
                    }
                    catch { }
                    break;
                }
            case "SET_PIN_STATE":
                _isPinnedOpen = root.TryGetProperty("payload", out var pinPayload) && pinPayload.ValueKind is JsonValueKind.True or JsonValueKind.False
                    ? pinPayload.GetBoolean() : GetBoolProp(root, "pinned", !_isPinnedOpen);
                TopMost = _isPinnedOpen;
                SendUIRefresh();
                break;
            case "SET_THEME":
            case "SET_DARK_MODE":
                _isDarkTheme = GetBoolProp(root, "isDark", GetBoolProp(root, "dark", false));
                if (_webView is { IsDisposed: false })
                    _webView.DefaultBackgroundColor = _isDarkTheme ? Color.FromArgb(18, 20, 28) : Color.FromArgb(246, 247, 251);
                _hud?.SetDarkTheme(_isDarkTheme);
                _mediaHud?.SetDarkTheme(_isDarkTheme);
                _resizeOverlay?.SetDarkTheme(_isDarkTheme);
                break;
            case "CHECK_UPDATE":
            case "CHECK_FOR_UPDATES":
                TriggerGitHubUpdateCheck();
                break;
            case "OPEN_UPDATE_URL":
            case "OPEN_RELEASES_PAGE":
                string targetUrl = PayloadString(root);
                if (!targetUrl.StartsWith("https://github.com/nlasdnfkl2/OmenMax16_plus", StringComparison.OrdinalIgnoreCase))
                    targetUrl = "https://github.com/nlasdnfkl2/OmenMax16_plus/releases";
                GitHubUpdateService.OpenReleasePage(targetUrl);
                break;
            case "OPEN_EXTERNAL_URL":
                {
                    string extUrl = PayloadString(root);
                    if (string.IsNullOrWhiteSpace(extUrl)) extUrl = GetStringProp(root, "url", "href");
                    if (Uri.TryCreate(extUrl.Trim(), UriKind.Absolute, out Uri? parsed)
                        && (parsed.Scheme == Uri.UriSchemeHttps || parsed.Scheme == Uri.UriSchemeHttp))
                    {
                        try { Process.Start(new ProcessStartInfo { FileName = parsed.AbsoluteUri, UseShellExecute = true }); } catch { }
                    }
                    break;
                }
            case "GET_PCORE_STATUS": PostPCoreModalState(); break;
            case "SET_PROCESS_AFFINITY":
            case "REMOVE_PCORE_PROCESS":
            case "PIN_PROCESS_CORES":
                string procName = "", wireMode = "all";
                if (root.TryGetProperty("payload", out var affProp))
                {
                    if (affProp.ValueKind == JsonValueKind.Object)
                    {
                        procName = GetStringProp(affProp, "processName", "name", "process");
                        string m = GetStringProp(affProp, "mode", "pinMode");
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
                    SyncCurrentSettingsIntoActivePreset();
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
                    SyncCurrentSettingsIntoActivePreset();
                    SendUIRefresh();
                    ApplyCpuTuningAsync(gpuHeavyNow);
                }
                break;
            case "SET_POWER":
            case "SET_PERFORMANCE_MODE":
            case "SET_POWER_MODE":
                switch (PayloadString(root).ToLowerInvariant())
                {
                    case "efficient":
                    case "eco":
                        ManualSetPowerProfile(PerformanceProfile.BestPowerEfficiency, forceWebRefresh: true);
                        break;
                    case "balanced":
                        ManualSetPowerProfile(PerformanceProfile.Balanced, forceWebRefresh: true);
                        break;
                    case "performance":
                    case "max":
                        ManualSetPowerProfile(PerformanceProfile.BestPerformance, forceWebRefresh: true);
                        break;
                }
                break;
            case "SET_FAN_MODE":
            case "APPLY_FAN_MODE":
                switch (PayloadString(root).ToLowerInvariant())
                {
                    case "auto": ApplyPreset(HpOmenFanPreset.Auto); break;
                    case "quiet": ApplyPreset(HpOmenFanPreset.Quiet); break;
                    case "cool":
                    case "custom": ApplyPreset(HpOmenFanPreset.Performance); break;
                    case "manual":
                        {
                            int duty = root.TryGetProperty("payload", out var fp) && fp.ValueKind == JsonValueKind.Object
                                ? GetIntProp(fp, "duty", _manualFanDutyPercent)
                                : GetIntProp(root, "duty", _manualFanDutyPercent);
                            ApplyManualFanDuty(duty);
                            break;
                        }
                }
                break;
            case "SET_MANUAL_FAN_DUTY":
            case "SET_FAN_DUTY":
                {
                    int duty = _manualFanDutyPercent;
                    if (root.TryGetProperty("payload", out var mdp))
                    {
                        if (mdp.ValueKind == JsonValueKind.Number && mdp.TryGetInt32(out int numDuty)) duty = numDuty;
                        else if (mdp.ValueKind == JsonValueKind.Object) duty = GetIntProp(mdp, "duty", GetIntProp(mdp, "value", duty));
                    }
                    else
                    {
                        duty = GetIntProp(root, "duty", GetIntProp(root, "value", duty));
                    }
                    ApplyManualFanDuty(duty);
                    break;
                }
            case "OPEN_FAN_CURVE": OpenFanCurve(NormalizeCurveKind(PayloadString(root)), false); break;
            case "GET_DEFAULT_CURVE": OpenFanCurve(NormalizeCurveKind(PayloadString(root)), true); break;
            case "OPEN_QUIET_CURVE": OpenFanCurve("quiet", false); break;
            case "OPEN_COOL_CURVE":
            case "OPEN_CUSTOM_CURVE": OpenFanCurve("cool", false); break;
            case "SAVE_FAN_CURVE": SaveFanCurve(root, null); break;
            case "SAVE_QUIET_CURVE": SaveFanCurve(root, "quiet"); break;
            case "SAVE_COOL_CURVE":
            case "SAVE_CUSTOM_CURVE": SaveFanCurve(root, "cool"); break;
            case "SET_REFRESH_RATE":
                {
                    uint[] available = GetAvailableDisplayRefreshRates();
                    uint currentHz = GetCurrentDisplayRefreshRate();
                    uint requestedHz = currentHz;

                    if (root.TryGetProperty("payload", out var rp))
                    {
                        if (rp.ValueKind == JsonValueKind.Number && rp.TryGetUInt32(out uint numHz))
                            requestedHz = numHz;
                        else if (rp.ValueKind == JsonValueKind.String && uint.TryParse(rp.GetString(), out uint strHz))
                            requestedHz = strHz;
                        else if (rp.ValueKind == JsonValueKind.Object)
                        {
                            int intHz = GetIntProp(rp, "hz", GetIntProp(rp, "refreshRate", GetIntProp(rp, "value", (int)currentHz)));
                            if (intHz > 0) requestedHz = (uint)intHz;
                        }
                    }
                    else
                    {
                        int intHz = GetIntProp(root, "hz", GetIntProp(root, "refreshRate", GetIntProp(root, "value", (int)currentHz)));
                        if (intHz > 0) requestedHz = (uint)intHz;
                    }

                    if (requestedHz == 0 || (available.Length > 0 && !available.Contains(requestedHz)))
                    {
                        AppSettingsStore.Log($"[RefreshRate] 지원 목록 외 요청 무시: requested={requestedHz}Hz, available=[{string.Join(",", available)}]");
                        SendUIRefresh(ignoreVisibility: true);
                        break;
                    }

                    ApplyDisplayRefreshRate(requestedHz);
                    SyncCurrentSettingsIntoActivePreset();
                    SendUIRefresh(ignoreVisibility: true);
                    break;
                }
            case "TOGGLE_REFRESH_RATE":
                {
                    uint[] available = GetAvailableDisplayRefreshRates();
                    uint currentHz = GetCurrentDisplayRefreshRate();
                    uint nextHz;
                    if (available.Length >= 2)
                    {
                        int idx = Array.IndexOf(available, currentHz);
                        nextHz = available[(idx + 1) % available.Length];
                    }
                    else
                    {
                        nextHz = currentHz == 60 ? 240u : 60u;
                    }

                    ApplyDisplayRefreshRate(nextHz);
                    SyncCurrentSettingsIntoActivePreset();
                    SendUIRefresh(ignoreVisibility: true);
                    break;
                }
            case "SET_BRIGHTNESS":
                {
                    int targetPct = _currentBrightnessPercent;
                    if (root.TryGetProperty("payload", out var bp))
                    {
                        if (bp.ValueKind == JsonValueKind.Number && bp.TryGetInt32(out int numB)) targetPct = numB;
                        else if (bp.ValueKind == JsonValueKind.Object) targetPct = GetIntProp(bp, "brightness", GetIntProp(bp, "value", targetPct));
                    }
                    else
                    {
                        targetPct = GetIntProp(root, "brightness", GetIntProp(root, "value", targetPct));
                    }
                    _currentBrightnessPercent = Math.Clamp(targetPct, 0, 100);
                    _lastBrightnessPollUtc = DateTime.UtcNow;
                    TrySetBrightnessPercent(_currentBrightnessPercent);
                    SyncCurrentSettingsIntoActivePreset();
                    SendUIRefresh(ignoreVisibility: true);
                    break;
                }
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

    private void ApplyManualFanDuty(int duty)
    {
        if (!_fanSupported)
        {
            lock (_stateLock) { _fanError = "팬 인터페이스 미지원"; }
            SendUIRefresh(ignoreVisibility: true);
            return;
        }

        int clamped = Math.Clamp(duty, 0, 100);
        lock (_stateLock)
        {
            _manualFanDutyPercent = clamped;
            _manualFanMode = true;
            _coolMode = false;
            _quietMode = false;
            _lastCpuFanRequest = null;
            _lastGpuFanRequest = null;
            _fanDecreaseHoldCount = 0;
            _lastFanApplyUtc = DateTime.MinValue;
            _fanError = string.Empty;
        }
        SendUIRefresh(ignoreVisibility: true);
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
        SyncCurrentSettingsIntoActivePreset();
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
        try { BeginInvoke(new Action(SaveWindowBounds)); } catch { }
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
            SyncCurrentSettingsIntoActivePreset();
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

        if ((DateTime.UtcNow - _lastBrightnessPollUtc).TotalSeconds >= 3)
        {
            _lastBrightnessPollUtc = DateTime.UtcNow;
            int? sysB = ReadCurrentBrightnessPercent();
            if (sysB.HasValue && sysB.Value != _currentBrightnessPercent)
            {
                _currentBrightnessPercent = sysB.Value;
                SyncCurrentSettingsIntoActivePreset();
            }
        }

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

    private (int windowWidth, int windowHeight, double fontScale) ComputeWindowScaleMetrics()
    {
        if (IsDisposed)
            return (BaseLogicalWidth, BaseLogicalHeight, 1.0);

        double dpiScale = Math.Max(1.0, DeviceDpi / 96.0);
        double logicalW = Width / dpiScale;
        double logicalH = Height / dpiScale;
        double wRatio = logicalW / BaseLogicalWidth;
        double hRatio = logicalH / BaseLogicalHeight;
        double computedFontScale = Math.Clamp(Math.Min(wRatio, wRatio * 0.7 + hRatio * 0.3), 0.9, 1.45);
        return ((int)Math.Round(logicalW), (int)Math.Round(logicalH), Math.Round(computedFontScale, 3));
    }

    private void SendUIRefresh(bool ignoreVisibility = false)
    {
        if (_closing || IsDisposed || _webView?.CoreWebView2 == null || (!ignoreVisibility && !Visible)) return;

        if (InvokeRequired)
        {
            try { BeginInvoke(() => SendUIRefresh(ignoreVisibility)); } catch { }
            return;
        }

        if (Interlocked.CompareExchange(ref _uiRefreshBusy, 1, 0) != 0) return;

        var (windowWidth, windowHeight, fontScale) = ComputeWindowScaleMetrics();

        _ = Task.Run(() =>
        {
            try
            {
                object payload = BuildUiPayload(windowWidth, windowHeight, fontScale);
                if (!_closing && !IsDisposed)
                    BeginInvoke(() => { if (!_closing && !IsDisposed) PostToWeb(payload); });
            }
            catch (Exception ex) { AppSettingsStore.Log($"UI 갱신 페이로드 생성 실패: {ex.Message}"); }
            finally { Interlocked.Exchange(ref _uiRefreshBusy, 0); }
        });
    }

    private object BuildUiPayload(int windowWidth, int windowHeight, double fontScale)
    {
        HudSnapshot snap = BuildSnapshot();
        string snapFanError, cpuSensorName, gpuSensorName; bool snapCoolMode, snapQuietMode, snapManualFanMode; int snapManualDuty;
        lock (_stateLock)
        {
            (snapFanError, snapCoolMode, snapQuietMode, snapManualFanMode, snapManualDuty, cpuSensorName, gpuSensorName) =
                (_fanError, _coolMode, _quietMode, _manualFanMode, _manualFanDutyPercent, _lastCpu.Name, _lastGpu.Name);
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
                resizeUnlocked = _isResizeUnlocked,
                windowScale = _uiScale,
                windowWidth,
                windowHeight,
                fontScale,
                gameHudActive = _hud is { IsDisposed: false, Visible: true },
                mediaHudActive = _mediaHud is { IsDisposed: false, Visible: true },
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
                fanMode = snapManualFanMode ? "manual" : (snapCoolMode ? "custom" : (snapQuietMode ? "quiet" : "auto")),
                manualFanDuty = snapManualDuty,
                refreshRate = snap.RefreshRateHz,
                availableRefreshRates = GetAvailableDisplayRefreshRates(),
                brightness = _currentBrightnessPercent,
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
        ManualSetPowerProfile(isAcOnline ? _lastAcPowerProfile : PerformanceProfile.BestPowerEfficiency, forceWebRefresh: true);
        _wasCharging = isAcOnline;
    }

    private void ManualSetPowerProfile(PerformanceProfile prof, bool forceWebRefresh = false)
    {
        try
        {
            PerformanceProfile previous;
            lock (_stateLock) { previous = _currentPowerProfile; }
            if (previous != prof)
                SaveCurrentSettingsToPreset(previous);

            _ = _powerProfile.TrySet(prof, out _);

            PowerPresetConfig cfg;
            lock (_presetLock)
            {
                cfg = GetPresetConfigLocked(prof);
                _presets.ActivePreset = PresetKeyFromProfile(prof);
            }
            SavePresetsToDisk();

            lock (_stateLock) { _currentPowerProfile = prof; }
            if (_lastBattery.IsAcConnected) _lastAcPowerProfile = prof;

            var cpuProf = _platform.CpuProfile;
            if (cfg.CpuPl1Watts > 0)
                _cpuPl1Watts = Math.Clamp(cfg.CpuPl1Watts, cpuProf.MinWatts, cpuProf.MaxPl1Watts);
            if (cfg.CpuPl2Watts > 0)
                _cpuPl2Watts = Math.Clamp(Math.Max(cfg.CpuPl2Watts, _cpuPl1Watts), cpuProf.MinWatts, cpuProf.MaxPl2Watts);
            if (cfg.CpuTauSeconds > 0)
                _cpuTauSeconds = Math.Clamp(cfg.CpuTauSeconds, 1, 56);
            _amdUvOffset = Math.Clamp(cfg.AmdUvOffset, AppSettings.MinAmdUvOffset, AppSettings.MaxAmdUvOffset);
            _tpp250AutoBalance = cfg.Tpp250AutoBalance;
            if (cfg.TppCpuWatts > 0)
                _tppCpuSimultaneousWatts = Math.Clamp(cfg.TppCpuWatts, cpuProf.TppCpuMinWatts, _platform.EffectiveTppCpuMaxWatts);

            int? targetCap = cfg.GpuClockCapMhz > 0 ? Math.Clamp(cfg.GpuClockCapMhz, 1200, 2800) : null;
            lock (_gpuLimitLock)
            {
                _gpuCtgp = cfg.GpuCtgp;
                _gpuDynamicBoost = cfg.GpuDynamicBoost;
                _gpuClockCapMhz = targetCap;
                _gpuClockCapAppliedMhz = null;
                _clockCapFailCount = 0;
                if (_gpuModeWatts >= 0)
                    _gpuModeWatts = _platform.CalculateGpuTargetWatts(_gpuCtgp, _gpuDynamicBoost);
                _gpuModeStatus = "프리셋 로드 중...";
            }

            if (cfg.RefreshRateHz > 0)
                ApplyDisplayRefreshRate(cfg.RefreshRateHz);

            if (cfg.BrightnessPercent is >= 0 and <= 100)
            {
                int brightness = cfg.BrightnessPercent;
                _currentBrightnessPercent = brightness;
                _lastBrightnessPollUtc = DateTime.UtcNow;
                TrySetBrightnessPercent(brightness);
            }

            PersistSettings();

            bool gpuHeavyNow;
            lock (_stateLock)
            {
                float thresholdW = _platform.IsAmd ? 45f : 55f;
                gpuHeavyNow = _gpuActive && ((_lastGpu.PowerWatts ?? 0f) >= thresholdW || (_lastGpu.UsagePercent ?? 0f) >= 40f);
            }

            _ = Task.Run(() =>
            {
                try
                {
                    ApplyCpuTuningSync(gpuHeavyNow);

                    if (_gpuPresent)
                    {
                        var requested = new GpuPowerMode(cfg.GpuCtgp, cfg.GpuDynamicBoost, _gpuDState, 87);
                        bool ok = false;
                        string status = _gpuModeStatus;
                        TryWithWmiLock(3000, () => ok = _gpuPower.TrySet(requested, out _, out status));
                        lock (_gpuLimitLock)
                        {
                            if (ok)
                            {
                                _gpuCtgp = requested.Ctgp;
                                _gpuDynamicBoost = requested.Ppab;
                                _gpuModeWatts = _platform.CalculateGpuTargetWatts(_gpuCtgp, _gpuDynamicBoost);
                            }
                            _gpuModeStatus = status;
                        }
                    }

                    if (targetCap.HasValue)
                    {
                        bool capOk = _powerLimitService.SetGpuClockCap(targetCap, out string capMsg);
                        lock (_gpuLimitLock)
                        {
                            if (capOk) _gpuClockCapAppliedMhz = targetCap;
                            _gpuModeStatus = capMsg;
                        }
                    }
                    else if (_gpuActive)
                    {
                        _ = _powerLimitService.SetGpuClockCap(null, out _);
                    }
                }
                catch (Exception ex)
                {
                    AppSettingsStore.Log($"[Preset] 설정 적용 오류: {ex.Message}");
                }
                finally
                {
                    RequestUiRefreshOnUiThread();
                }
            });

            SendUIRefresh(ignoreVisibility: forceWebRefresh || true);
        }
        catch (Exception ex)
        {
            AppSettingsStore.Log($"[Preset] ManualSetPowerProfile 오류: {ex}");
        }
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
                        if (outParams != null && Convert.ToUInt32(outParams["Return"] ?? 9999u) == 0) success = true;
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
    // [2] 기존 GetAvailableDisplayRefreshRates / GetCurrentDisplayRefreshRate / ApplyDisplayRefreshRate 자리에 교체
    private const uint DISPLAY_DEVICE_ACTIVE = 0x00000001;
    private const uint DISPLAY_DEVICE_PRIMARY_DEVICE = 0x00000004;
    private const uint DM_PELSWIDTH = 0x00080000;
    private const uint DM_PELSHEIGHT = 0x00100000;
    private const uint DM_BITSPERPEL = 0x00040000;
    private const uint DM_DISPLAYFREQUENCY = 0x00400000;
    private const uint DM_DISPLAYORIENTATION = 0x00000080;

    private static string? GetPrimaryActiveDeviceName()
    {
        try
        {
            string? fallbackActive = null;
            for (uint i = 0; ; i++)
            {
                DISPLAY_DEVICE dd = new() { cb = Marshal.SizeOf<DISPLAY_DEVICE>() };
                if (!EnumDisplayDevices(null, i, ref dd, 0))
                    break;

                bool isActive = (dd.StateFlags & DISPLAY_DEVICE_ACTIVE) != 0;
                bool isPrimary = (dd.StateFlags & DISPLAY_DEVICE_PRIMARY_DEVICE) != 0;

                if (isActive && isPrimary && !string.IsNullOrWhiteSpace(dd.DeviceName))
                    return dd.DeviceName;

                if (isActive && fallbackActive == null && !string.IsNullOrWhiteSpace(dd.DeviceName))
                    fallbackActive = dd.DeviceName;
            }
            return fallbackActive;
        }
        catch
        {
            return null;
        }
    }
    private const uint QDC_ONLY_ACTIVE_PATHS = 0x00000002;
    private const int ERROR_SUCCESS = 0;

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_RATIONAL
    {
        public uint Numerator;
        public uint Denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_SOURCE_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_TARGET_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint outputTechnology;
        public uint rotation;
        public uint scaling;
        public DISPLAYCONFIG_RATIONAL refreshRate;
        public uint scanLineOrdering;
        public bool targetAvailable;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_INFO
    {
        public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
        public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
        public uint flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_MODE_INFO
    {
        public uint infoType;
        public uint id;
        public LUID adapterId;
        public DISPLAYCONFIG_MODE_UNION data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct DISPLAYCONFIG_MODE_UNION
    {
        [FieldOffset(0)] public DISPLAYCONFIG_TARGET_MODE targetMode;
        [FieldOffset(0)] public DISPLAYCONFIG_SOURCE_MODE sourceMode;
        [FieldOffset(0)] public DISPLAYCONFIG_DESKTOP_IMAGE_INFO desktopImageInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_TARGET_MODE
    {
        public DISPLAYCONFIG_VIDEO_SIGNAL_INFO targetVideoSignalInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_VIDEO_SIGNAL_INFO
    {
        public ulong pixelRate;
        public DISPLAYCONFIG_RATIONAL hSyncFreq;
        public DISPLAYCONFIG_RATIONAL vSyncFreq;
        public DISPLAYCONFIG_2DREGION activeSize;
        public DISPLAYCONFIG_2DREGION totalSize;
        public uint videoStandard;
        public uint scanLineOrdering;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_2DREGION
    {
        public uint cx;
        public uint cy;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_SOURCE_MODE
    {
        public uint width;
        public uint height;
        public uint pixelFormat;
        public POINTL position;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINTL
    {
        public int x;
        public int y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_DESKTOP_IMAGE_INFO
    {
        public POINTL PathSourceSize;
        public RECT DesktopImageRegion;
        public RECT DesktopImageClip;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT
    {
        public int left;
        public int top;
        public int right;
        public int bottom;
    }

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(
        uint flags,
        out uint numPathArrayElements,
        out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(
        uint flags,
        ref uint numPathArrayElements,
        [Out] DISPLAYCONFIG_PATH_INFO[] pathArray,
        ref uint numModeInfoArrayElements,
        [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray,
        IntPtr currentTopologyId);

    private static HashSet<uint> GetActivePathRefreshRates()
    {
        var result = new HashSet<uint>();
        try
        {
            if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount) != ERROR_SUCCESS
                || pathCount == 0 || modeCount == 0)
            {
                return result;
            }

            var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
            var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
            if (QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != ERROR_SUCCESS)
            {
                return result;
            }

            for (int i = 0; i < pathCount; i++)
            {
                var tr = paths[i].targetInfo.refreshRate;
                if (tr.Denominator > 0)
                {
                    uint hz = (uint)Math.Round((double)tr.Numerator / tr.Denominator);
                    if (hz is >= 30 and <= 600)
                        result.Add(hz);
                }

                uint targetIdx = paths[i].targetInfo.modeInfoIdx;
                if (targetIdx < modeCount && modes[targetIdx].infoType == 2 /* DISPLAYCONFIG_MODE_INFO_TYPE_TARGET */)
                {
                    var vs = modes[targetIdx].data.targetMode.targetVideoSignalInfo.vSyncFreq;
                    if (vs.Denominator > 0)
                    {
                        uint vsHz = (uint)Math.Round((double)vs.Numerator / vs.Denominator);
                        if (vsHz is >= 30 and <= 600)
                            result.Add(vsHz);
                    }
                }
            }
        }
        catch { }

        return result;
    }
    private static uint[] GetAvailableDisplayRefreshRates()
    {
        try
        {
            string? devName = GetPrimaryActiveDeviceName();
            DEVMODE current = new() { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            if (!EnumDisplaySettings(devName, -1, ref current))
                return [GetCurrentDisplayRefreshRate()];

            var rates = new HashSet<uint>();
            if (current.dmDisplayFrequency > 0)
                rates.Add(current.dmDisplayFrequency);

            DEVMODE mode = new() { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            for (int idx = 0; EnumDisplaySettings(devName, idx, ref mode); idx++)
            {
                bool sameMode = mode.dmPelsWidth == current.dmPelsWidth
                    && mode.dmPelsHeight == current.dmPelsHeight
                    && mode.dmBitsPerPel == current.dmBitsPerPel
                    && mode.dmDisplayOrientation == current.dmDisplayOrientation;

                if (sameMode && mode.dmDisplayFrequency >= 30 && mode.dmDisplayFrequency <= 600)
                    rates.Add(mode.dmDisplayFrequency);
            }

            foreach (uint ccdHz in GetActivePathRefreshRates())
                rates.Add(ccdHz);

            return rates.Count > 0
                ? rates.OrderByDescending(r => r).ToArray()
                : [current.dmDisplayFrequency > 0 ? current.dmDisplayFrequency : 60u];
        }
        catch
        {
            return [GetCurrentDisplayRefreshRate()];
        }
    }
    private static uint GetCurrentDisplayRefreshRate()
    {
        try
        {
            string? devName = GetPrimaryActiveDeviceName();
            DEVMODE dm = new() { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            if (EnumDisplaySettings(devName, -1, ref dm) && dm.dmDisplayFrequency > 0)
                return dm.dmDisplayFrequency;
        }
        catch { }
        return 60;
    }
    private const int DISP_CHANGE_SUCCESSFUL = 0;
    private const int DISP_CHANGE_RESTART = 1;
    private const int DISP_CHANGE_FAILED = -1;
    private const int DISP_CHANGE_BADMODE = -2;
    private const int DISP_CHANGE_NOTUPDATED = -3;
    private const int DISP_CHANGE_BADFLAGS = -4;
    private const int DISP_CHANGE_BADPARAM = -5;

    private static bool ApplyDisplayRefreshRate(uint targetHz)
    {
        try
        {
            string? devName = GetPrimaryActiveDeviceName();
            DEVMODE current = new() { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            if (!EnumDisplaySettings(devName, -1, ref current))
            {
                AppSettingsStore.Log($"[RefreshRate] 현재 모드 조회 실패 (dev={devName ?? "null"})");
                return false;
            }

            if (current.dmDisplayFrequency == targetHz)
                return true;

            DEVMODE targetMode = new() { dmSize = (ushort)Marshal.SizeOf<DEVMODE>() };
            bool matched = false;
            for (int idx = 0; EnumDisplaySettings(devName, idx, ref targetMode); idx++)
            {
                if (targetMode.dmPelsWidth == current.dmPelsWidth
                    && targetMode.dmPelsHeight == current.dmPelsHeight
                    && targetMode.dmBitsPerPel == current.dmBitsPerPel
                    && targetMode.dmDisplayOrientation == current.dmDisplayOrientation
                    && targetMode.dmDisplayFrequency == targetHz)
                {
                    matched = true;
                    break;
                }
            }

            if (!matched)
            {
                AppSettingsStore.Log($"[RefreshRate] 일치 모드 없음: {targetHz}Hz (dev={devName ?? "null"}, {current.dmPelsWidth}x{current.dmPelsHeight}@{current.dmDisplayFrequency}Hz)");
                return false;
            }

            targetMode.dmFields = DM_PELSWIDTH | DM_PELSHEIGHT | DM_BITSPERPEL | DM_DISPLAYFREQUENCY | DM_DISPLAYORIENTATION;
            int res = ChangeDisplaySettingsEx(devName, ref targetMode, IntPtr.Zero, 0x01 /* CDS_UPDATEREGISTRY */, IntPtr.Zero);
            if (res < 0)
            {
                int fallbackRes = ChangeDisplaySettingsEx(devName, ref targetMode, IntPtr.Zero, 0x00, IntPtr.Zero);
                AppSettingsStore.Log($"[RefreshRate] {targetHz}Hz 변경 결과: registry={res}, nonPersistent={fallbackRes} (dev={devName ?? "null"})");
                res = fallbackRes;
            }
            else
            {
                AppSettingsStore.Log($"[RefreshRate] {targetHz}Hz 변경 성공: code={res} (dev={devName ?? "null"})");
            }

            bool accepted = res is DISP_CHANGE_SUCCESSFUL or DISP_CHANGE_RESTART;
            if (!accepted)
                return false;

            uint actualHz = GetCurrentDisplayRefreshRate();
            AppSettingsStore.Log($"[RefreshRate] 검증: requested={targetHz}Hz, actual={actualHz}Hz");
            return actualHz == targetHz;
        }
        catch (Exception ex)
        {
            AppSettingsStore.Log($"[RefreshRate] 예외 발생 ({targetHz}Hz): {ex.Message}");
            return false;
        }
    }
    private static int CalculateWeightedAutoDuty(int quietPct, int coolPct, int tempCelsius)
    {
        double tempBoost = Math.Clamp((tempCelsius - 65) / 20.0, 0.0, 1.0) * 0.20;
        double coolWeight = Math.Clamp(0.35 + tempBoost, 0.25, 0.60);
        double weighted = quietPct * (1.0 - coolWeight) + coolPct * coolWeight;
        return Math.Clamp((int)Math.Round(weighted), 0, 100);
    }

    private void ReapplyFanControlIfNeeded(CpuStatus cpu, GpuStatus gpu, ref string fanErrorMsg, ref HpOmenFanReadings? newFan)
    {
        bool isCoolMode, isQuietMode, isManualMode, overrideApplied;
        int manualDuty;
        FanCurveDefinition? coolCurve, quietCurve;
        lock (_stateLock)
        {
            (isCoolMode, isQuietMode, isManualMode, manualDuty, overrideApplied, coolCurve, quietCurve) =
                (_coolMode, _quietMode, _manualFanMode, _manualFanDutyPercent, _fanOverrideApplied, _coolCurve, _quietCurve);
        }

        bool isAutoMode = !isCoolMode && !isQuietMode && !isManualMode;

        DateTime now = DateTime.UtcNow;
        if (now - _lastFanApplyUtc < TimeSpan.FromSeconds(2)) return;

        int cpuPercent, gpuPercent;
        if (isManualMode)
        {
            cpuPercent = gpuPercent = Math.Clamp(manualDuty, 0, 100);
        }
        else
        {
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
            int effectiveCpuTemp = cpuTemp ?? gpuTemp!.Value;
            int effectiveGpuTemp = gpuTemp ?? cpuTemp!.Value;

            var qCpu = quietCurve?.CpuPoints ?? QuietCurvePoints();
            var qGpu = quietCurve?.GpuPoints ?? QuietCurvePoints();
            var cCpu = coolCurve?.CpuPoints ?? CoolCurvePoints();
            var cGpu = coolCurve?.GpuPoints ?? CoolCurvePoints();

            if (isQuietMode)
            {
                cpuPercent = Math.Clamp(InterpolateCurve(qCpu, effectiveCpuTemp), 0, 100);
                gpuPercent = Math.Clamp(InterpolateCurve(qGpu, effectiveGpuTemp), 0, 100);
            }
            else if (isCoolMode)
            {
                cpuPercent = Math.Clamp(InterpolateCurve(cCpu, effectiveCpuTemp), 0, 100);
                gpuPercent = Math.Clamp(InterpolateCurve(cGpu, effectiveGpuTemp), 0, 100);
            }
            else
            {
                int qCpuPct = InterpolateCurve(qCpu, effectiveCpuTemp);
                int cCpuPct = InterpolateCurve(cCpu, effectiveCpuTemp);
                int qGpuPct = InterpolateCurve(qGpu, effectiveGpuTemp);
                int cGpuPct = InterpolateCurve(cGpu, effectiveGpuTemp);

                cpuPercent = CalculateWeightedAutoDuty(qCpuPct, cCpuPct, effectiveCpuTemp);
                gpuPercent = CalculateWeightedAutoDuty(qGpuPct, cGpuPct, effectiveGpuTemp);
            }
        }

        int? prevCpu, prevGpu; bool prevApplied;
        lock (_stateLock) { (prevCpu, prevGpu, prevApplied) = (_lastCpuFanRequest, _lastGpuFanRequest, _fanOverrideApplied); }

        bool keepAliveDue = !prevApplied || (now - _lastFanApplyUtc >= TimeSpan.FromSeconds(25));
        if (prevApplied && prevCpu.HasValue && prevGpu.HasValue)
        {
            if (!isManualMode)
            {
                bool anyIncrease = cpuPercent > prevCpu.Value || gpuPercent > prevGpu.Value;
                bool anyDecrease = cpuPercent < prevCpu.Value || gpuPercent < prevGpu.Value;

                if (anyDecrease && !anyIncrease && Math.Max(prevCpu.Value - cpuPercent, prevGpu.Value - gpuPercent) < 4 && ++_fanDecreaseHoldCount < 3)
                {
                    cpuPercent = prevCpu.Value;
                    gpuPercent = prevGpu.Value;
                }
                else _fanDecreaseHoldCount = 0;
            }

            if (cpuPercent == prevCpu.Value && gpuPercent == prevGpu.Value && !keepAliveDue) return;
        }

        _lastFanApplyUtc = now;
        if (isAutoMode)
        {
            _ = _fanController.TrySetAuto(out _);
        }

        if (_fanController.TrySetCustomLevels(cpuPercent, gpuPercent, out var readings, out var setError, isQuietCurve: isQuietMode))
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
                _manualFanMode = false;
                _lastFanApplyUtc = DateTime.MinValue;
                _lastCpuFanRequest = _lastGpuFanRequest = null;
                _fanError = string.Empty;
            }
            PostToWeb(new { cmd = "CURVE_SAVE_RESULT", ok = true, error = "" });
            SendUIRefresh(ignoreVisibility: true);
        }
        catch (Exception ex) { PostToWeb(new { cmd = "CURVE_SAVE_RESULT", ok = false, error = ex.Message }); }
    }

    private void SetFanModeState(bool cool, bool quiet)
    {
        lock (_stateLock)
        {
            _coolMode = cool;
            _quietMode = quiet;
            _manualFanMode = false;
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
            SendUIRefresh(ignoreVisibility: true);
            return;
        }

        if (preset == HpOmenFanPreset.Auto)
        {
            SetFanModeState(cool: false, quiet: false);
            SendUIRefresh(ignoreVisibility: true);

            if (_fanCommandBusy) return;
            _fanCommandBusy = true;
            try
            {
                await Task.Run(() =>
                {
                    if (!TryWithWmiLock(4000, () =>
                    {
                        _ = _fanController.TrySetAuto(out _);
                        CpuStatus c; GpuStatus g;
                        lock (_stateLock) { (c, g) = (_lastCpu, _lastGpu); }
                        string err = "";
                        HpOmenFanReadings? r = null;
                        ReapplyFanControlIfNeeded(c, g, ref err, ref r);
                        if (!string.IsNullOrEmpty(err))
                            lock (_stateLock) { _fanError = err; }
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
        SendUIRefresh(ignoreVisibility: true);
    }

    private void CreateTray()
    {
        ContextMenuStrip tm = new();
        tm.Items.Add("열기", null, (_, _) => OpenFromTray());

        _trayItemMediaHud = new ToolStripMenuItem("뮤직 / 영상 컨트롤 (Alt+V)", null, (_, _) => ToggleMediaHud());
        _trayItemHud = new ToolStripMenuItem("게임 오버레이 HUD (Alt+X)", null, (_, _) => ToggleGameHud());
        _trayItemFanQuiet = new ToolStripMenuItem("팬: QUIET (동기화)", null, (_, _) => ApplyPreset(HpOmenFanPreset.Quiet));
        _trayItemFanAuto = new ToolStripMenuItem("팬: AUTO (가중치 별도 제어)", null, (_, _) => ApplyPreset(HpOmenFanPreset.Auto));
        _trayItemFanCool = new ToolStripMenuItem("팬: COOL (동기화)", null, (_, _) => ApplyPreset(HpOmenFanPreset.Performance));
        _trayItemPowerEco = new ToolStripMenuItem("전원: ECO", null, (_, _) => ManualSetPowerProfile(PerformanceProfile.BestPowerEfficiency, forceWebRefresh: true));
        _trayItemPowerBalanced = new ToolStripMenuItem("전원: BALANCED", null, (_, _) => ManualSetPowerProfile(PerformanceProfile.Balanced, forceWebRefresh: true));
        _trayItemPowerMax = new ToolStripMenuItem("전원: MAX", null, (_, _) => ManualSetPowerProfile(PerformanceProfile.BestPerformance, forceWebRefresh: true));

        tm.Items.AddRange([
            _trayItemMediaHud, _trayItemHud, new ToolStripSeparator(),
            _trayItemFanQuiet, _trayItemFanAuto, _trayItemFanCool, new ToolStripSeparator(),
            _trayItemPowerEco, _trayItemPowerBalanced, _trayItemPowerMax, new ToolStripSeparator()
        ]);
        tm.Items.Add("종료", null, (_, _) => { _closing = true; Application.Exit(); });
        tm.Opening += (_, _) => UpdateTrayChecks();

        _tray = new NotifyIcon { Icon = SystemIcons.Application, Text = _platform.PlatformFamily, ContextMenuStrip = tm, Visible = true };
        _tray.MouseClick += (_, ea) =>
        {
            if (ea.Button == MouseButtons.Left)
            {
                if (Visible && !_isPinnedOpen && !_isResizeUnlocked) Hide();
                else OpenFromTray();
            }
        };
    }

    private void UpdateTrayChecks()
    {
        bool cool, quiet, manual; PerformanceProfile prof;
        lock (_stateLock) { (cool, quiet, manual, prof) = (_coolMode, _quietMode, _manualFanMode, _currentPowerProfile); }
        if (_trayItemHud != null) _trayItemHud.Checked = _hud is { IsDisposed: false, Visible: true };
        if (_trayItemMediaHud != null) _trayItemMediaHud.Checked = _mediaHud is { IsDisposed: false, Visible: true };
        if (_trayItemFanQuiet != null) _trayItemFanQuiet.Checked = quiet;
        if (_trayItemFanAuto != null) _trayItemFanAuto.Checked = !cool && !quiet && !manual;
        if (_trayItemFanCool != null) _trayItemFanCool.Checked = cool;
        if (_trayItemPowerEco != null) _trayItemPowerEco.Checked = prof == PerformanceProfile.BestPowerEfficiency;
        if (_trayItemPowerBalanced != null) _trayItemPowerBalanced.Checked = prof == PerformanceProfile.Balanced;
        if (_trayItemPowerMax != null) _trayItemPowerMax.Checked = prof == PerformanceProfile.BestPerformance;
    }

    private void OpenFromTray()
    {
        ApplyDynamicWindowBounds(null, null, _uiScale, persist: false);
        if (!_hasSavedLocation) PositionAboveTaskbar();
        _startupShownOnce = true;
        ArmDeactivateGrace(800);
        Show();
        Activate();
        BringToFront();
        SyncResizeBorderOverlay();
        SendUIRefresh(ignoreVisibility: true);
    }

    private void PositionAboveTaskbar()
    {
        Rectangle a = Screen.FromControl(this).WorkingArea;
        int x = Math.Clamp(a.Left + (a.Width - Width) / 2, a.Left + 4, Math.Max(a.Left + 4, a.Right - Width - 4));
        int y = Math.Clamp(a.Bottom - Height - 8, a.Top + 4, Math.Max(a.Top + 4, a.Bottom - Height - 4));
        Location = new Point(x, y);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (!_closing && e.CloseReason == CloseReason.UserClosing)
        {
            e.Cancel = true;
            SaveWindowBounds();
            if (!_isPinnedOpen && !_isResizeUnlocked) Hide();
            SyncResizeBorderOverlay();
            return;
        }
        _closing = true;
        if (_messageFilterInstalled)
        {
            Application.RemoveMessageFilter(this);
            _messageFilterInstalled = false;
        }
        SaveWindowBounds();
        SyncCurrentSettingsIntoActivePreset();
        UnregisterHudHotkeys();
        _sessionTimer?.Dispose();
        PersistSettings(markCleanExit: true);
        FpsMonitorService.Shutdown();
        IntelCpuTuningService.Shutdown();
        AmdCpuTuningService.Shutdown();
        _monitoringCts.Cancel();
        _omenKeyService.Dispose();
        _updateService.Dispose();

        if (_presetToast is { IsDisposed: false }) { _presetToast.Dispose(); }
        _presetToast = null;
        if (_resizeOverlay is { IsDisposed: false }) { _resizeOverlay.Dispose(); }
        _resizeOverlay = null;
        if (_hud is { IsDisposed: false }) { _hud.Dispose(); }
        _hud = null;
        if (_mediaHud is { IsDisposed: false }) { _mediaHud.Dispose(); }
        _mediaHud = null;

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
        string curDir = Directory.GetCurrentDirectory();
        string[] candidates =
        [
            Path.Combine(curDir, "Forms", "Form.html"),
            Path.Combine(baseDir, "Forms", "Form.html"),
            Path.GetFullPath(Path.Combine(baseDir, @"..\Forms\Form.html")),
            Path.GetFullPath(Path.Combine(baseDir, @"..\..\Forms\Form.html")),
            Path.GetFullPath(Path.Combine(baseDir, @"..\..\..\Forms\Form.html")),
            Path.GetFullPath(Path.Combine(baseDir, @"..\..\..\..\Forms\Form.html"))
        ];
        return candidates.FirstOrDefault(File.Exists) is string path
            ? File.ReadAllText(path, Encoding.UTF8)
            : throw new FileNotFoundException($"HTML UI 파일을 찾을 수 없습니다: {candidates[1]}");
    }
}