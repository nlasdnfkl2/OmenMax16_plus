#nullable enable
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace OmenMax16.Forms;

public sealed class FormGameHud : Form
{
    private const int WsExLayered = 0x00080000;
    private const int WsExTransparent = 0x00000020;
    private const int WsExTopmost = 0x00000008;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;

    private const byte AcSrcOver = 0x00;
    private const byte AcSrcAlpha = 0x01;
    private const int UlwAlpha = 0x00000002;
    private const int Srccopy = 0x00CC0020;

    private readonly FormMain _owner;
    private readonly System.Windows.Forms.Timer _refreshTimer;
    private bool _isDark;
    private bool _isGameActive;
    private HudSnapshot? _snapshot;

    [StructLayout(LayoutKind.Sequential)]
    private struct PointNative { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SizeNative { public int Cx; public int Cy; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RectNative { public int Left; public int Top; public int Right; public int Bottom; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BlendFunction
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [DllImport("user32.dll", ExactSpelling = true, SetLastError = true)]
    private static extern bool UpdateLayeredWindow(
        IntPtr hwnd, IntPtr hdcDst, ref PointNative pptDst, ref SizeNative psize,
        IntPtr hdcSrc, ref PointNative pptSrc, int crKey, ref BlendFunction pblend, int dwFlags);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll", ExactSpelling = true)]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern IntPtr CreateCompatibleDC(IntPtr hDC);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern IntPtr SelectObject(IntPtr hDC, IntPtr hObject);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern bool DeleteObject(IntPtr hObject);

    [DllImport("gdi32.dll", ExactSpelling = true)]
    private static extern bool BitBlt(
        IntPtr hdcDest, int nXDest, int nYDest, int nWidth, int nHeight,
        IntPtr hdcSrc, int nXSrc, int nYSrc, int dwRop);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern bool GetWindowRect(IntPtr hWnd, out RectNative lpRect);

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

    public FormGameHud(FormMain owner, bool isDark)
    {
        _owner = owner;
        _isDark = isDark;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;

        _refreshTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _refreshTimer.Tick += (_, _) => RefreshContent();
        _refreshTimer.Start();

        RefreshContent();
    }

    public void SetDarkTheme(bool isDark)
    {
        if (_isDark == isDark) return;
        _isDark = isDark;
        if (IsHandleCreated && Visible && _isGameActive) RenderHud();
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        RefreshContent();
    }

    private static bool IsGameWindowActive()
    {
        IntPtr hwnd = GetForegroundWindow();
        if (hwnd == IntPtr.Zero || !IsWindowVisible(hwnd))
            return false;

        uint currentPid = (uint)Environment.ProcessId;
        GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == 0 || pid == currentPid)
            return false;

        var clsSb = new StringBuilder(128);
        GetClassName(hwnd, clsSb, clsSb.Capacity);
        string cls = clsSb.ToString();
        if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "ApplicationManager_WindowsShellContainerWindow")
            return false;

        string procName = "";
        try { procName = Process.GetProcessById((int)pid).ProcessName.ToLowerInvariant(); }
        catch { return false; }

        if (procName is "explorer" or "dwm" or "searchhost" or "startmenuexperiencehost" or
            "textinputhost" or "applicationframehost" or "shellexperiencehost" or
            "chrome" or "msedge" or "whale" or "firefox" or "brave" or "opera" or
            "code" or "devenv" or "windowsterminal" or "cmd" or "powershell" or "pwsh" or
            "discord" or "slack" or "kakaotalk" or "spotify" or "steam" or "steamwebhelper" or
            "epicgameslauncher" or "riotclientservices" or "taskmgr" or "notepad")
        {
            return false;
        }

        if (!GetWindowRect(hwnd, out RectNative rect))
            return false;

        int w = rect.Right - rect.Left;
        int h = rect.Bottom - rect.Top;
        if (w < 640 || h < 480)
            return false;

        Screen scr = Screen.FromHandle(hwnd);
        Rectangle bounds = scr.Bounds;

        bool coversScreen =
            Math.Abs(rect.Left - bounds.Left) <= 4 &&
            Math.Abs(rect.Top - bounds.Top) <= 4 &&
            Math.Abs(rect.Right - bounds.Right) <= 4 &&
            Math.Abs(rect.Bottom - bounds.Bottom) <= 4;

        bool largeGameWindow = w >= (int)(bounds.Width * 0.75) && h >= (int)(bounds.Height * 0.75);
        return coversScreen || largeGameWindow;
    }

    private void HideHudOverlay()
    {
        if (IsHandleCreated)
            SetWindowAlpha(0);

        if (Visible)
            Hide();
    }

    private void SetWindowAlpha(byte alpha)
    {
        if (IsDisposed || !IsHandleCreated) return;

        SizeNative size = new() { Cx = Math.Max(1, Width), Cy = Math.Max(1, Height) };
        PointNative srcPt = new() { X = 0, Y = 0 };
        PointNative dstPt = new() { X = Left, Y = Top };
        BlendFunction blend = new()
        {
            BlendOp = AcSrcOver,
            BlendFlags = 0,
            SourceConstantAlpha = alpha,
            AlphaFormat = AcSrcAlpha
        };

        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);
        using var dummy = new Bitmap(1, 1, PixelFormat.Format32bppPArgb);
        IntPtr hBitmap = dummy.GetHbitmap(Color.FromArgb(0));
        IntPtr oldBitmap = SelectObject(memDc, hBitmap);
        try
        {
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

    private void RefreshContent()
    {
        if (IsDisposed) return;
        try
        {
            bool gameActive = IsGameWindowActive();
            if (!gameActive)
            {
                _isGameActive = false;
                HideHudOverlay();
                return;
            }

            _isGameActive = true;
            _snapshot = _owner.GetHudSnapshot();
            if (!IsHandleCreated) CreateHandle();
            if (!Visible) Show();
            RenderHud();
        }
        catch { }
    }

    private static Bitmap CaptureBlurredBackdrop(int screenX, int screenY, int width, int height)
    {
        var full = new Bitmap(Math.Max(1, width), Math.Max(1, height), PixelFormat.Format32bppArgb);
        IntPtr screenDc = GetDC(IntPtr.Zero);
        using (var gFull = Graphics.FromImage(full))
        {
            IntPtr dstDc = gFull.GetHdc();
            BitBlt(dstDc, 0, 0, full.Width, full.Height, screenDc, screenX, screenY, Srccopy);
            gFull.ReleaseHdc(dstDc);
        }
        ReleaseDC(IntPtr.Zero, screenDc);

        int downW = Math.Max(8, full.Width / 10);
        int downH = Math.Max(8, full.Height / 10);
        using var tinyA = new Bitmap(downW, downH, PixelFormat.Format32bppArgb);
        using (var gA = Graphics.FromImage(tinyA))
        {
            gA.InterpolationMode = InterpolationMode.HighQualityBilinear;
            gA.DrawImage(full, 0, 0, downW, downH);
        }

        using var tinyB = new Bitmap(downW, downH, PixelFormat.Format32bppArgb);
        using (var gB = Graphics.FromImage(tinyB))
        {
            gB.InterpolationMode = InterpolationMode.HighQualityBilinear;
            gB.DrawImage(tinyA, new Rectangle(0, 0, downW, downH));
        }

        var blurred = new Bitmap(full.Width, full.Height, PixelFormat.Format32bppPArgb);
        using (var gOut = Graphics.FromImage(blurred))
        {
            gOut.InterpolationMode = InterpolationMode.HighQualityBicubic;
            gOut.PixelOffsetMode = PixelOffsetMode.HighQuality;
            gOut.DrawImage(tinyB, new Rectangle(0, 0, blurred.Width, blurred.Height));
        }

        full.Dispose();
        return blurred;
    }

    private void RenderHud()
    {
        if (IsDisposed || !IsHandleCreated || !_isGameActive) return;

        float scale = Math.Max(1f, (DeviceDpi > 0 ? DeviceDpi : 96) / 96f);
        HudSnapshot s = _snapshot ?? _owner.GetHudSnapshot();

        int shadowPad = (int)Math.Round(8 * scale);
        int cardWidth = (int)Math.Round(276 * scale);
        int cardHeight = (int)Math.Round(152 * scale);
        int bmpWidth = cardWidth + shadowPad * 2;
        int bmpHeight = cardHeight + shadowPad * 2;
        float radius = 18f * scale;
        int padX = (int)Math.Round(14 * scale);

        Rectangle wa = Screen.PrimaryScreen?.WorkingArea ?? Screen.FromPoint(Cursor.Position).WorkingArea;
        int dstX = wa.Right - bmpWidth - (int)Math.Round(18 * scale);
        int dstY = wa.Top + (int)Math.Round(48 * scale);

        SetWindowAlpha(0);
        using Bitmap backdrop = CaptureBlurredBackdrop(dstX, dstY, bmpWidth, bmpHeight);

        Color glassTint = _isDark
            ? Color.FromArgb(56, 18, 22, 34)
            : Color.FromArgb(64, 255, 255, 255);
        Color sheenTop = _isDark
            ? Color.FromArgb(42, 255, 255, 255)
            : Color.FromArgb(115, 255, 255, 255);
        Color rimHighlight = _isDark
            ? Color.FromArgb(135, 255, 255, 255)
            : Color.FromArgb(215, 255, 255, 255);
        Color outerStroke = _isDark
            ? Color.FromArgb(85, 255, 255, 255)
            : Color.FromArgb(75, 15, 23, 42);
        Color dividerColor = _isDark
            ? Color.FromArgb(48, 255, 255, 255)
            : Color.FromArgb(38, 15, 23, 42);
        Color primaryInk = _isDark
            ? Color.FromArgb(255, 255, 255)
            : Color.FromArgb(15, 23, 42);
        Color secondaryInk = _isDark
            ? Color.FromArgb(225, 232, 240)
            : Color.FromArgb(51, 65, 85);
        Color pillFill = _isDark
            ? Color.FromArgb(70, 255, 255, 255)
            : Color.FromArgb(85, 255, 255, 255);

        using var labelFont = new Font("Segoe UI", 8.5f, FontStyle.Bold, GraphicsUnit.Point);
        using var tempFont = new Font("Segoe UI", 11.5f, FontStyle.Bold, GraphicsUnit.Point);
        using var detailFont = new Font("Segoe UI", 8.5f, FontStyle.Bold, GraphicsUnit.Point);
        using var metaFont = new Font("Cascadia Mono", 7.8f, FontStyle.Bold, GraphicsUnit.Point);

        using var bmp = new Bitmap(bmpWidth, bmpHeight, PixelFormat.Format32bppPArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.CompositingMode = CompositingMode.SourceOver;
            g.CompositingQuality = CompositingQuality.HighQuality;
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            g.Clear(Color.Transparent);

            RectangleF card = new(shadowPad, shadowPad, cardWidth, cardHeight);

            using (var shPath = CreateRoundedPath(new RectangleF(card.X, card.Y + 3f * scale, card.Width, card.Height), radius))
            using (var shBrush = new SolidBrush(Color.FromArgb(_isDark ? 48 : 26, 0, 0, 0)))
                g.FillPath(shBrush, shPath);

            using var cardPath = CreateRoundedPath(card, radius);

            var prevClip = g.Clip;
            g.SetClip(cardPath);
            g.DrawImage(backdrop, 0, 0, bmpWidth, bmpHeight);

            using (var tintBrush = new SolidBrush(glassTint))
                g.FillPath(tintBrush, cardPath);

            RectangleF topGlossRect = new(card.X, card.Y, card.Width, card.Height * 0.45f);
            using (var glossBrush = new LinearGradientBrush(
                topGlossRect, sheenTop, Color.FromArgb(0, 255, 255, 255), LinearGradientMode.Vertical))
                g.FillRectangle(glossBrush, topGlossRect);

            using (var rimPen = new Pen(rimHighlight, Math.Max(1f, 1.2f * scale)))
                g.DrawLine(rimPen, card.X + radius * 0.6f, card.Y + 0.8f * scale, card.Right - radius * 0.6f, card.Y + 0.8f * scale);

            g.Clip = prevClip;

            using (var borderPen = new Pen(outerStroke, Math.Max(1f, 0.9f * scale)))
                g.DrawPath(borderPen, cardPath);

            int headerTop = (int)Math.Round(card.Y + 10 * scale);
            using var primaryBrush = new SolidBrush(primaryInk);
            using var secondaryBrush = new SolidBrush(secondaryInk);

            g.DrawString("HUD", labelFont, primaryBrush, card.X + padX, headerTop);

            string profileTag = string.IsNullOrWhiteSpace(s.PowerProfileLabel) ? "BALANCED" : s.PowerProfileLabel;
            Size tagSz = TextRenderer.MeasureText(profileTag, metaFont, Size.Empty, TextFormatFlags.NoPadding);
            int badgeW = tagSz.Width + (int)Math.Round(10 * scale);
            int badgeH = tagSz.Height + (int)Math.Round(4 * scale);
            RectangleF badgeRect = new(card.Right - padX - badgeW, headerTop - 1f * scale, badgeW, badgeH);
            using var badgePath = CreateRoundedPath(badgeRect, badgeH / 2f);
            using (var badgeBrush = new SolidBrush(pillFill))
                g.FillPath(badgeBrush, badgePath);
            using (var badgeStroke = new Pen(rimHighlight, Math.Max(0.8f, 0.75f * scale)))
                g.DrawPath(badgeStroke, badgePath);
            g.DrawString(profileTag, metaFont, primaryBrush,
                badgeRect.X + (badgeRect.Width - tagSz.Width) / 2f,
                badgeRect.Y + (badgeRect.Height - tagSz.Height) / 2f);

            float row1Y = headerTop + labelFont.Height + (int)Math.Round(8 * scale);
            string cpuDetail = $"{s.CpuUsage:0}% · {s.CpuClockGhz:0.0}GHz · {s.CpuPower:0}W";
            DrawRow(g, card.X + padX, row1Y, card.Width - padX * 2,
                "CPU", $"{s.CpuTemp:0}°C", cpuDetail,
                labelFont, tempFont, detailFont, primaryBrush, secondaryBrush);

            float row2Y = row1Y + Math.Max(labelFont.Height, tempFont.Height) + detailFont.Height + (int)Math.Round(7 * scale);
            string gpuTempText = !s.GpuPresent ? "N/A" : (s.GpuActive ? $"{s.GpuTemp:0}°C" : "OFF");
            string gpuDetail = !s.GpuPresent
                ? "외장 GPU 없음"
                : (s.GpuActive
                    ? $"{s.GpuUsage:0}% · {s.GpuClockGhz:0.0}GHz · {s.GpuPower:0}W"
                    : "대기 중");
            DrawRow(g, card.X + padX, row2Y, card.Width - padX * 2,
                "GPU", gpuTempText, gpuDetail,
                labelFont, tempFont, detailFont, primaryBrush, secondaryBrush);

            float lineY = row2Y + Math.Max(labelFont.Height, tempFont.Height) + detailFont.Height + (int)Math.Round(7 * scale);
            using var divPen = new Pen(dividerColor, Math.Max(1f, scale));
            g.DrawLine(divPen, card.X + padX, lineY, card.Right - padX, lineY);

            float footY = lineY + (int)Math.Round(6 * scale);
            string fpsOrHz = s.CurrentFps.HasValue ? $"{s.CurrentFps.Value:0}FPS" : $"{s.RefreshRateHz}Hz";
            string sign = s.BatteryCharging && s.BatteryWatts > 0 ? "+" : "";
            string footerText = $"FAN {s.FanCpuPercent ?? 0}/{s.FanGpuPercent ?? 0}% · BAT {s.BatteryPercent}%({sign}{s.BatteryWatts:0}W) · {fpsOrHz}";
            g.DrawString(footerText, metaFont, primaryBrush, card.X + padX, footY);
        }

        IntPtr screenDc = GetDC(IntPtr.Zero);
        IntPtr memDc = CreateCompatibleDC(screenDc);
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldBitmap = IntPtr.Zero;
        try
        {
            hBitmap = bmp.GetHbitmap(Color.FromArgb(0));
            oldBitmap = SelectObject(memDc, hBitmap);

            SizeNative size = new() { Cx = bmpWidth, Cy = bmpHeight };
            PointNative srcPt = new() { X = 0, Y = 0 };
            PointNative dstPt = new() { X = dstX, Y = dstY };
            BlendFunction blend = new()
            {
                BlendOp = AcSrcOver,
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = AcSrcAlpha
            };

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

    private static void DrawRow(
        Graphics g, float x, float y, float width,
        string label, string tempText, string detailText,
        Font labelFont, Font tempFont, Font detailFont,
        Brush primaryBrush, Brush secondaryBrush)
    {
        g.DrawString(label, labelFont, primaryBrush, x, y);

        Size tempSz = TextRenderer.MeasureText(tempText, tempFont, Size.Empty, TextFormatFlags.NoPadding);
        g.DrawString(tempText, tempFont, primaryBrush, x + width - tempSz.Width, y - 1f);

        float detailY = y + Math.Max(labelFont.Height, tempFont.Height) + 1f;
        g.DrawString(detailText, detailFont, secondaryBrush, x, detailY);
    }

    private static GraphicsPath CreateRoundedPath(RectangleF rect, float radius)
    {
        float d = Math.Max(2f, Math.Min(radius * 2f, Math.Min(rect.Width, rect.Height)));
        GraphicsPath path = new();
        path.AddArc(rect.X, rect.Y, d, d, 180, 90);
        path.AddArc(rect.Right - d, rect.Y, d, d, 270, 90);
        path.AddArc(rect.Right - d, rect.Bottom - d, d, d, 0, 90);
        path.AddArc(rect.X, rect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        _refreshTimer.Stop();
        _refreshTimer.Dispose();
        base.OnFormClosed(e);
    }
}