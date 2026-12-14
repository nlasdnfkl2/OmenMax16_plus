#nullable enable
using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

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

public sealed class HardwarePresetConfig
{
    public int CpuPl1Watts { get; set; }
    public int CpuPl2Watts { get; set; }
    public int CpuTauSeconds { get; set; }
    public int AmdUvOffset { get; set; }
    public bool TppAutoBalance { get; set; }
    public int TppCpuWatts { get; set; }
    public bool GpuCtgp { get; set; } = true;
    public bool GpuDynamicBoost { get; set; } = true;
    public int GpuClockCapMhz { get; set; }
    public bool GpuEnabled { get; set; } = true;
}

public sealed class PowerPresetsFile
{
    public string ActivePreset { get; set; } = "balanced";
    public HardwarePresetConfig Eco { get; set; } = new();
    public HardwarePresetConfig Balanced { get; set; } = new();
    public HardwarePresetConfig Max { get; set; } = new();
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
                using (mo) return (uint)(mo["ConfigManagerErrorCode"] ?? 0u) == 0;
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
            foreach (ManagementObject mo in searcher.Get())
            {
                using (mo) return true;
            }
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
                using (mo)
                {
                    mo.InvokeMethod(enable ? "Enable" : "Disable", null);
                    processed = true;
                }
            }
            message = processed
                ? (enable ? "GPU 가 활성화되었습니다." : "GPU 가 강제로 차단되었습니다.")
                : "대상 GPU 를 찾을 수 없습니다.";
            return processed;
        }
        catch (Exception ex) { message = $"GPU 제어 실패: {ex.Message}"; return false; }
    }
}

internal static class PassiveNvidiaGpuPowerState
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

internal sealed class FormPresetToastOsd : Form
{
    private const int WsExLayered = 0x00080000, WsExTransparent = 0x00000020, WsExTopmost = 0x00000008, WsExToolWindow = 0x00000080, WsExNoActivate = 0x08000000;
    private const byte AcSrcOver = 0x00, AcSrcAlpha = 0x01;
    private const int UlwAlpha = 0x00000002, FadeInMs = 140, HoldMs = 1100, FadeOutMs = 720;

    private readonly System.Windows.Forms.Timer _animTimer;
    private string _presetKey = "balanced";
    private bool _isDarkTheme;
    private long _animStartTick;
    private float _currentAlpha;
    private int _currentYOffset;

    [StructLayout(LayoutKind.Sequential)] private struct PointNative { public int X; public int Y; }
    [StructLayout(LayoutKind.Sequential)] private struct SizeNative { public int Cx; public int Cy; }
    [StructLayout(LayoutKind.Sequential, Pack = 1)] private struct BlendFunction { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool UpdateLayeredWindow(IntPtr hwnd, IntPtr hdcDst, ref PointNative pptDst, ref SizeNative psize, IntPtr hdcSrc, ref PointNative pptSrc, int crKey, ref BlendFunction pblend, int dwFlags);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern IntPtr GetDC(IntPtr hWnd);
    [DllImport("user32.dll", ExactSpelling = true)] private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);
    [DllImport("gdi32.dll", ExactSpelling = true)] private static extern IntPtr CreateCompatibleDC(IntPtr hDC);
    [DllImport("gdi32.dll", ExactSpelling = true)] private static extern bool DeleteDC(IntPtr hdc);
    [DllImport("gdi32.dll", ExactSpelling = true)] private static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);
    [DllImport("gdi32.dll", ExactSpelling = true)] private static extern bool DeleteObject(IntPtr hObject);

    public FormPresetToastOsd()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        _animTimer = new System.Windows.Forms.Timer { Interval = 16 };
        _animTimer.Tick += OnAnimationTick;
    }

    protected override bool ShowWithoutActivation => true;
    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= WsExLayered | WsExTransparent | WsExTopmost | WsExToolWindow | WsExNoActivate;
            return cp;
        }
    }

    public void SetDarkTheme(bool isDark)
    {
        if (_isDarkTheme == isDark) return;
        _isDarkTheme = isDark;
        if (Visible && _currentAlpha > 0.01f) RenderLayeredFrame();
    }

    public void ShowPreset(string presetKey, bool isDarkTheme)
    {
        _presetKey = presetKey;
        _isDarkTheme = isDarkTheme;
        _animStartTick = Environment.TickCount64;
        _currentAlpha = 0.05f;
        _currentYOffset = 6;
        if (!IsHandleCreated) CreateHandle();
        if (!Visible) Show();
        RenderLayeredFrame();
        _animTimer.Start();
    }

    private void OnAnimationTick(object? sender, EventArgs e)
    {
        long elapsed = Environment.TickCount64 - _animStartTick;
        if (elapsed <= FadeInMs)
        {
            float t = Math.Clamp(elapsed / (float)FadeInMs, 0f, 1f);
            float eased = 1f - (1f - t) * (1f - t);
            _currentAlpha = eased;
            _currentYOffset = (int)Math.Round(6f * (1f - eased));
        }
        else if (elapsed <= FadeInMs + HoldMs) { _currentAlpha = 1f; _currentYOffset = 0; }
        else if (elapsed <= FadeInMs + HoldMs + FadeOutMs)
        {
            float t = Math.Clamp((elapsed - FadeInMs - HoldMs) / (float)FadeOutMs, 0f, 1f);
            _currentAlpha = (1f - t) * (1f - t);
            _currentYOffset = 0;
        }
        else { _animTimer.Stop(); _currentAlpha = 0f; Hide(); return; }
        RenderLayeredFrame();
    }

    private static (string Label, Color AccentLight, Color AccentDark) GetPresetVisualSpec(string key) => key switch
    {
        "efficient" => ("ECO", Color.FromArgb(5, 150, 105), Color.FromArgb(52, 211, 153)),
        "performance" => ("MAX", Color.FromArgb(217, 119, 6), Color.FromArgb(251, 191, 36)),
        _ => ("BALANCED", Color.FromArgb(2, 132, 199), Color.FromArgb(56, 189, 248))
    };

    private void RenderLayeredFrame()
    {
        if (IsDisposed || !IsHandleCreated) return;
        float scale = Math.Max(1f, (DeviceDpi > 0 ? DeviceDpi : 96) / 96f);
        var (label, accentLight, accentDark) = GetPresetVisualSpec(_presetKey);
        Color accent = _isDarkTheme ? accentDark : accentLight;

        int shadowPad = (int)Math.Round(12 * scale), pillHeight = (int)Math.Round(46 * scale), iconSize = (int)Math.Round(20 * scale);
        int padLeft = (int)Math.Round(18 * scale), iconTextGap = (int)Math.Round(10 * scale), padRight = (int)Math.Round(20 * scale);

        using var font = new Font("Segoe UI", 11.5f, FontStyle.Bold, GraphicsUnit.Point);
        Size textSize = TextRenderer.MeasureText(label, font, new Size(int.MaxValue, int.MaxValue), TextFormatFlags.NoPadding);
        int pillWidth = Math.Max((int)Math.Round(132 * scale), padLeft + iconSize + iconTextGap + textSize.Width + padRight);
        int bmpWidth = pillWidth + shadowPad * 2, bmpHeight = pillHeight + shadowPad * 2;

        using var bmp = new Bitmap(bmpWidth, bmpHeight, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);

            RectangleF pillRect = new(shadowPad, shadowPad, pillWidth, pillHeight);
            float radius = pillHeight / 2f;

            for (int i = 4; i >= 1; i--)
            {
                float spread = i * 1.6f * scale;
                RectangleF shRect = new(pillRect.X - spread * 0.45f, pillRect.Y + i * 1.1f * scale, pillRect.Width + spread * 0.9f, pillRect.Height + spread * 0.5f);
                using var shPath = CreateRoundedRectPath(shRect, radius + spread * 0.4f);
                using var shBrush = new SolidBrush(Color.FromArgb(Math.Max(2, _isDarkTheme ? (18 - i * 3) : (14 - i * 2)), 0, 0, 0));
                g.FillPath(shBrush, shPath);
            }

            using var pillPath = CreateRoundedRectPath(pillRect, radius);
            using (var fillBrush = new SolidBrush(_isDarkTheme ? Color.FromArgb(224, 16, 18, 24) : Color.FromArgb(232, 252, 253, 255)))
                g.FillPath(fillBrush, pillPath);

            using (var borderPen = new Pen(_isDarkTheme ? Color.FromArgb(54, 255, 255, 255) : Color.FromArgb(46, 15, 23, 42), Math.Max(1f, 1.1f * scale)))
                g.DrawPath(borderPen, pillPath);

            float iconX = pillRect.X + padLeft, iconY = pillRect.Y + (pillHeight - iconSize) / 2f;
            DrawPresetVectorIcon(g, _presetKey, new RectangleF(iconX, iconY, iconSize, iconSize), accent, scale);

            using (var textBrush = new SolidBrush(_isDarkTheme ? Color.FromArgb(245, 247, 252) : Color.FromArgb(18, 23, 34)))
                g.DrawString(label, font, textBrush, iconX + iconSize + iconTextGap, pillRect.Y + (pillHeight - textSize.Height) / 2f);
        }

        Rectangle workArea = Screen.PrimaryScreen?.WorkingArea ?? Screen.FromPoint(Cursor.Position).WorkingArea;
        int dstX = workArea.Left + (workArea.Width - bmpWidth) / 2;
        int dstY = workArea.Bottom - bmpHeight - (int)Math.Round(28 * scale) + _currentYOffset;

        IntPtr screenDc = GetDC(IntPtr.Zero), memDc = CreateCompatibleDC(screenDc), hBitmap = IntPtr.Zero, oldBitmap = IntPtr.Zero;
        try
        {
            hBitmap = bmp.GetHbitmap(Color.FromArgb(0));
            oldBitmap = SelectObject(memDc, hBitmap);
            SizeNative size = new() { Cx = bmpWidth, Cy = bmpHeight };
            PointNative srcPt = new() { X = 0, Y = 0 }, dstPt = new() { X = dstX, Y = dstY };
            BlendFunction blend = new() { BlendOp = AcSrcOver, SourceConstantAlpha = (byte)Math.Clamp((int)Math.Round(_currentAlpha * 255f), 0, 255), AlphaFormat = AcSrcAlpha };
            UpdateLayeredWindow(Handle, screenDc, ref dstPt, ref size, memDc, ref srcPt, 0, ref blend, UlwAlpha);
        }
        finally
        {
            if (oldBitmap != IntPtr.Zero) SelectObject(memDc, oldBitmap);
            if (hBitmap != IntPtr.Zero) DeleteObject(hBitmap);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }

    private static GraphicsPath CreateRoundedRectPath(RectangleF rect, float radius)
    {
        float d = Math.Min(radius * 2f, Math.Min(rect.Width, rect.Height));
        GraphicsPath path = new();
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    private static void DrawPresetVectorIcon(Graphics g, string key, RectangleF box, Color color, float scale)
    {
        using var pen = new Pen(color, Math.Max(1.6f, 1.85f * scale)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        using var fill = new SolidBrush(Color.FromArgb(42, color));

        if (key == "efficient")
        {
            using var leaf = new GraphicsPath();
            leaf.AddBezier(new PointF(box.Left + box.Width * 0.22f, box.Bottom - box.Height * 0.22f), new PointF(box.Left + box.Width * 0.16f, box.Top + box.Height * 0.25f), new PointF(box.Left + box.Width * 0.58f, box.Top + box.Height * 0.14f), new PointF(box.Right - box.Width * 0.16f, box.Top + box.Height * 0.18f));
            leaf.AddBezier(new PointF(box.Right - box.Width * 0.16f, box.Top + box.Height * 0.18f), new PointF(box.Right - box.Width * 0.12f, box.Top + box.Height * 0.62f), new PointF(box.Left + box.Width * 0.62f, box.Bottom - box.Height * 0.16f), new PointF(box.Left + box.Width * 0.22f, box.Bottom - box.Height * 0.22f));
            g.FillPath(fill, leaf); g.DrawPath(pen, leaf);
            g.DrawLine(pen, box.Left + box.Width * 0.18f, box.Bottom - box.Height * 0.18f, box.Left + box.Width * 0.64f, box.Top + box.Height * 0.36f);
        }
        else if (key == "performance")
        {
            using var flame = new GraphicsPath();
            PointF top = new(box.Left + box.Width * 0.52f, box.Top + box.Height * 0.10f), rightMid = new(box.Right - box.Width * 0.16f, box.Top + box.Height * 0.56f);
            PointF bottom = new(box.Left + box.Width * 0.50f, box.Bottom - box.Height * 0.10f), leftMid = new(box.Left + box.Width * 0.18f, box.Top + box.Height * 0.58f);
            flame.AddBezier(top, new PointF(box.Right - box.Width * 0.18f, box.Top + box.Height * 0.28f), new PointF(box.Right - box.Width * 0.12f, box.Top + box.Height * 0.44f), rightMid);
            flame.AddBezier(rightMid, new PointF(box.Right - box.Width * 0.20f, box.Bottom - box.Height * 0.16f), new PointF(box.Left + box.Width * 0.68f, box.Bottom - box.Height * 0.10f), bottom);
            flame.AddBezier(bottom, new PointF(box.Left + box.Width * 0.30f, box.Bottom - box.Height * 0.10f), new PointF(box.Left + box.Width * 0.16f, box.Bottom - box.Height * 0.22f), leftMid);
            flame.AddBezier(leftMid, new PointF(box.Left + box.Width * 0.20f, box.Top + box.Height * 0.36f), new PointF(box.Left + box.Width * 0.42f, box.Top + box.Height * 0.26f), top);
            g.FillPath(fill, flame); g.DrawPath(pen, flame);
        }
        else
        {
            g.DrawArc(pen, new RectangleF(box.X + box.Width * 0.12f, box.Y + box.Height * 0.18f, box.Width * 0.76f, box.Height * 0.76f), 155, 230);
            PointF center = new(box.Left + box.Width * 0.50f, box.Top + box.Height * 0.58f);
            g.DrawLine(pen, center, new PointF(box.Left + box.Width * 0.68f, box.Top + box.Height * 0.34f));
            using var dotBrush = new SolidBrush(color);
            float dotR = 2.2f * scale;
            g.FillEllipse(dotBrush, center.X - dotR, center.Y - dotR, dotR * 2f, dotR * 2f);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _animTimer.Stop(); _animTimer.Dispose(); }
        base.Dispose(disposing);
    }
}