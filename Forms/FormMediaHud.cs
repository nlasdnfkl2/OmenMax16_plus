#nullable enable
using System;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace OmenMax16.Forms;

public sealed class FormMediaHud : Form
{
    private enum ScrollPhase
    {
        Idle,
        PauseStart,
        Scrolling,
        PauseEnd
    }

    private enum MediaButtonId
    {
        None,
        Prev,
        PlayPause,
        Next
    }

    private const int WsExLayered = 0x00080000;
    private const int WsExTopmost = 0x00000008;
    private const int WsExToolWindow = 0x00000080;
    private const int WsExNoActivate = 0x08000000;

    private const int WmLButtonDown = 0x0201;
    private const int WmLButtonUp = 0x0202;
    private const int WmMouseMove = 0x0200;
    private const int WmMouseLeave = 0x02A3;
    private const uint TmeLeave = 0x00000002;

    private const byte AcSrcOver = 0x00;
    private const byte AcSrcAlpha = 0x01;
    private const int UlwAlpha = 0x00000002;
    private const int Srccopy = 0x00CC0020;

    private const byte VK_MEDIA_NEXT_TRACK = 0xB0;
    private const byte VK_MEDIA_PREV_TRACK = 0xB1;
    private const byte VK_MEDIA_PLAY_PAUSE = 0xB3;
    private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    private const int HoverRevealDelayMs = 1000;

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(4)
    };

    private readonly System.Windows.Forms.Timer _pollTimer;
    private readonly System.Windows.Forms.Timer _marqueeTimer;
    private readonly System.Windows.Forms.Timer _hoverRevealTimer;

    private GlobalSystemMediaTransportControlsSessionManager? _smtcManager;
    private GlobalSystemMediaTransportControlsSession? _smtcSession;
    private bool _smtcCheckedOnce;
    private bool _smtcAvailable;

    private bool _isDark;
    private bool _isPolling;
    private string _lastLookupKey = "";
    private bool _isFetchingMeta;
    private bool _manualPlayingState;
    private bool _isPlaying;
    private string _titleText = "미디어 대기 중";
    private string _artistText = "-";
    private Bitmap? _thumbBitmap;
    private Bitmap? _cachedBackdrop;
    private string _cachedBackdropKey = "";

    private ScrollPhase _titlePhase = ScrollPhase.Idle;
    private int _titleElapsedMs;
    private float _titleOffsetPx;
    private int _titleTextWidthPx;
    private int _titleMaxScrollPx;

    private ScrollPhase _artistPhase = ScrollPhase.Idle;
    private int _artistElapsedMs;
    private float _artistOffsetPx;
    private int _artistTextWidthPx;
    private int _artistMaxScrollPx;

    private RectangleF _cardRect;
    private RectangleF _btnPrevRect;
    private RectangleF _btnPlayPauseRect;
    private RectangleF _btnNextRect;

    private bool _isPointerInsideCard;
    private bool _controlsVisible;
    private MediaButtonId _hoveredButton = MediaButtonId.None;
    private MediaButtonId _pressedButton = MediaButtonId.None;
    private bool _trackingMouseLeave;

    [StructLayout(LayoutKind.Sequential)]
    private struct PointNative { public int X; public int Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct SizeNative { public int Cx; public int Cy; }

    [StructLayout(LayoutKind.Sequential, Pack = 1)]
    private struct BlendFunction
    {
        public byte BlendOp;
        public byte BlendFlags;
        public byte SourceConstantAlpha;
        public byte AlphaFormat;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrackMouseEventNativeStruct
    {
        public uint cbSize;
        public uint dwFlags;
        public IntPtr hwndTrack;
        public uint dwHoverTime;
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
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, UIntPtr dwExtraInfo);

    [DllImport("user32.dll", EntryPoint = "TrackMouseEvent", SetLastError = true)]
    private static extern bool TrackMouseEventApi(ref TrackMouseEventNativeStruct lpEventTrack);

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

    #region Core Audio Session

    private enum EDataFlow { eRender = 0, eCapture = 1, eAll = 2 }
    private enum ERole { eConsole = 0, eMultimedia = 1, eCommunications = 2 }
    private enum AudioSessionState { AudioSessionStateInactive = 0, AudioSessionStateActive = 1, AudioSessionStateExpired = 2 }

    [DllImport("ole32.dll")]
    private static extern int CoCreateInstance(
        ref Guid rclsid,
        IntPtr punkOuter,
        uint dwClsContext,
        ref Guid riid,
        out IntPtr ppv);

    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(EDataFlow dataFlow, uint dwStateMask, out IntPtr ppDevices);
        int GetDefaultAudioEndpoint(EDataFlow dataFlow, ERole role, out IMMDevice ppEndpoint);
    }

    [Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        int Activate(ref Guid iid, uint dwClsCtx, IntPtr pActivationParams, [MarshalAs(UnmanagedType.IUnknown)] out object ppInterface);
    }

    [Guid("77AA99A0-1BD6-484F-8BC0-2C6566038437"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        int GetAudioSessionControl(IntPtr audioSessionGuid, uint streamFlags, out IAudioSessionControl sessionControl);
        int RegisterAudioSessionNotification(IntPtr notification);
        int UnregisterAudioSessionNotification(IntPtr notification);
        int GetSessionEnumerator(out IAudioSessionEnumerator SessionEnum);
    }

    [Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        int GetCount(out int SessionCount);
        int GetSession(int SessionCount, out IAudioSessionControl Session);
    }

    [Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl
    {
        int GetState(out AudioSessionState pRetVal);
    }

    [Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        int GetState(out AudioSessionState pRetVal);
        int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);
        int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);
        int GetGroupingParam(out Guid pRetVal);
        int SetGroupingParam(ref Guid Override, ref Guid EventContext);
        int RegisterAudioSessionNotification(IntPtr NewNotifications);
        int UnregisterAudioSessionNotification(IntPtr NewNotifications);
        int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        int GetProcessId(out uint pRetVal);
        int IsSystemSoundsSession();
        int SetDuckingPreference(bool optOut);
    }

    private static bool? IsAnyActiveAudioSession(string targetProcName)
    {
        IMMDeviceEnumerator? enumerator = null;
        IMMDevice? device = null;
        IAudioSessionManager2? mgr = null;
        IAudioSessionEnumerator? sessionEnum = null;

        try
        {
            Guid clsidEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
            Guid iidEnumerator = typeof(IMMDeviceEnumerator).GUID;
            int hr = CoCreateInstance(ref clsidEnumerator, IntPtr.Zero, 23, ref iidEnumerator, out IntPtr enumeratorPtr);
            if (hr != 0 || enumeratorPtr == IntPtr.Zero)
                return null;

            try
            {
                enumerator = (IMMDeviceEnumerator)Marshal.GetObjectForIUnknown(enumeratorPtr);
            }
            finally
            {
                Marshal.Release(enumeratorPtr);
            }

            if (enumerator.GetDefaultAudioEndpoint(EDataFlow.eRender, ERole.eMultimedia, out device) != 0 || device == null)
                return null;

            Guid iidMgr = typeof(IAudioSessionManager2).GUID;
            if (device.Activate(ref iidMgr, 23, IntPtr.Zero, out object objMgr) != 0 || objMgr is not IAudioSessionManager2 m)
                return null;
            mgr = m;

            if (mgr.GetSessionEnumerator(out sessionEnum) != 0 || sessionEnum == null)
                return null;

            sessionEnum.GetCount(out int count);
            for (int i = 0; i < count; i++)
            {
                IAudioSessionControl? ctrl = null;
                try
                {
                    if (sessionEnum.GetSession(i, out ctrl) != 0 || ctrl == null) continue;
                    ctrl.GetState(out AudioSessionState state);
                    if (state != AudioSessionState.AudioSessionStateActive) continue;

                    if (string.IsNullOrWhiteSpace(targetProcName))
                        return true;

                    if (ctrl is IAudioSessionControl2 ctrl2)
                    {
                        ctrl2.GetProcessId(out uint pid);
                        if (pid > 0)
                        {
                            try
                            {
                                using Process proc = Process.GetProcessById((int)pid);
                                if (string.Equals(proc.ProcessName, targetProcName, StringComparison.OrdinalIgnoreCase))
                                    return true;
                            }
                            catch { }
                        }
                    }
                }
                catch { }
                finally
                {
                    if (ctrl != null) Marshal.ReleaseComObject(ctrl);
                }
            }

            return false;
        }
        catch
        {
            return null;
        }
        finally
        {
            if (sessionEnum != null) try { Marshal.ReleaseComObject(sessionEnum); } catch { }
            if (mgr != null) try { Marshal.ReleaseComObject(mgr); } catch { }
            if (device != null) try { Marshal.ReleaseComObject(device); } catch { }
            if (enumerator != null) try { Marshal.ReleaseComObject(enumerator); } catch { }
        }
    }

    #endregion

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            CreateParams cp = base.CreateParams;
            cp.ExStyle |= WsExLayered | WsExTopmost | WsExToolWindow | WsExNoActivate;
            return cp;
        }
    }

    public FormMediaHud(bool isDark)
    {
        _isDark = isDark;

        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        TopMost = true;
        StartPosition = FormStartPosition.Manual;

        _hoverRevealTimer = new System.Windows.Forms.Timer { Interval = HoverRevealDelayMs };
        _hoverRevealTimer.Tick += (_, _) =>
        {
            try
            {
                _hoverRevealTimer.Stop();
                if (IsDisposed) return;
                if (_isPointerInsideCard && !_controlsVisible)
                {
                    _controlsVisible = true;
                    if (Visible) RenderHud(forceBackdropCapture: false);
                }
            }
            catch { }
        };

        Load += async (_, _) =>
        {
            try
            {
                if (IsDisposed) return;
                if (!IsHandleCreated) CreateHandle();
                RenderHud(forceBackdropCapture: true);
                await TryInitSmtcOnceAsync();
                await RefreshMediaWindowTitleAsync();
            }
            catch { }
        };

        _pollTimer = new System.Windows.Forms.Timer { Interval = 1000 };
        _pollTimer.Tick += async (_, _) =>
        {
            try
            {
                if (IsDisposed) return;
                await RefreshMediaWindowTitleAsync();
            }
            catch { }
        };
        _pollTimer.Start();

        _marqueeTimer = new System.Windows.Forms.Timer { Interval = 30 };
        _marqueeTimer.Tick += (_, _) =>
        {
            try
            {
                if (IsDisposed || !Visible) return;
                bool changed = StepMarquee(ref _titlePhase, ref _titleElapsedMs, ref _titleOffsetPx, _titleMaxScrollPx, _marqueeTimer.Interval);
                changed |= StepMarquee(ref _artistPhase, ref _artistElapsedMs, ref _artistOffsetPx, _artistMaxScrollPx, _marqueeTimer.Interval);
                if (changed) RenderHud(forceBackdropCapture: false);
            }
            catch { }
        };
        _marqueeTimer.Start();
    }

    public void SetDarkTheme(bool isDark)
    {
        try
        {
            if (_isDark == isDark) return;
            _isDark = isDark;
            if (!IsDisposed && IsHandleCreated && Visible) RenderHud(forceBackdropCapture: false);
        }
        catch { }
    }

    protected override void OnShown(EventArgs e)
    {
        try
        {
            base.OnShown(e);
            if (IsDisposed) return;
            if (!IsHandleCreated) CreateHandle();
            RenderHud(forceBackdropCapture: true);
            _ = SafeRunAsync(RefreshMediaWindowTitleAsync);
        }
        catch { }
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        try
        {
            base.OnVisibleChanged(e);
            if (IsDisposed) return;
            if (Visible)
            {
                if (!IsHandleCreated) CreateHandle();
                RenderHud(forceBackdropCapture: true);
            }
            else
            {
                ResetHoverState();
                if (IsHandleCreated) SetWindowAlpha(0);
            }
        }
        catch { }
    }

    private static async Task SafeRunAsync(Func<Task> action)
    {
        try { await action(); } catch { }
    }

    private void SetWindowAlpha(byte alpha)
    {
        if (IsDisposed || !IsHandleCreated) return;

        IntPtr screenDc = IntPtr.Zero;
        IntPtr memDc = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldBitmap = IntPtr.Zero;
        try
        {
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

            screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return;
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero) return;

            using var dummy = new Bitmap(1, 1, PixelFormat.Format32bppPArgb);
            hBitmap = dummy.GetHbitmap(Color.FromArgb(0));
            if (hBitmap == IntPtr.Zero) return;

            oldBitmap = SelectObject(memDc, hBitmap);
            UpdateLayeredWindow(Handle, screenDc, ref dstPt, ref size, memDc, ref srcPt, 0, ref blend, UlwAlpha);
        }
        catch { }
        finally
        {
            if (memDc != IntPtr.Zero && oldBitmap != IntPtr.Zero) try { SelectObject(memDc, oldBitmap); } catch { }
            if (hBitmap != IntPtr.Zero) try { DeleteObject(hBitmap); } catch { }
            if (memDc != IntPtr.Zero) try { DeleteDC(memDc); } catch { }
            if (screenDc != IntPtr.Zero) try { ReleaseDC(IntPtr.Zero, screenDc); } catch { }
        }
    }

    private void SetTitleText(string text)
    {
        string next = string.IsNullOrWhiteSpace(text) ? "-" : text.Trim();
        if (_titleText == next) return;
        _titleText = next;
        _titleTextWidthPx = 0;
        _titleMaxScrollPx = 0;
        _titlePhase = ScrollPhase.Idle;
        _titleElapsedMs = 0;
        _titleOffsetPx = 0f;
    }

    private void SetArtistText(string text)
    {
        string next = string.IsNullOrWhiteSpace(text) ? "-" : text.Trim();
        if (_artistText == next) return;
        _artistText = next;
        _artistTextWidthPx = 0;
        _artistMaxScrollPx = 0;
        _artistPhase = ScrollPhase.Idle;
        _artistElapsedMs = 0;
        _artistOffsetPx = 0f;
    }

    private void SetPlayingState(bool playing)
    {
        if (_isPlaying == playing) return;
        _isPlaying = playing;
    }

    private void ReplaceThumbnail(Bitmap? nextBmp)
    {
        var old = _thumbBitmap;
        _thumbBitmap = nextBmp;
        try { old?.Dispose(); } catch { }
    }

    private static void RecalculateMarquee(
        Graphics g, Font font, int boxWidth, string text,
        ref int textWidthPx, ref int maxScrollPx, ref ScrollPhase phase, ref int elapsedMs, ref float offsetPx)
    {
        try
        {
            if (textWidthPx > 0 || string.IsNullOrEmpty(text) || boxWidth <= 0) return;

            Size measured = TextRenderer.MeasureText(
                g, text, font, new Size(int.MaxValue, Math.Max(1, font.Height + 6)),
                TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);

            textWidthPx = measured.Width;
            int overflow = textWidthPx - boxWidth;
            if (overflow > 2)
            {
                maxScrollPx = overflow + 18;
                phase = ScrollPhase.PauseStart;
                elapsedMs = 0;
                offsetPx = 0f;
            }
            else
            {
                maxScrollPx = 0;
                phase = ScrollPhase.Idle;
                elapsedMs = 0;
                offsetPx = 0f;
            }
        }
        catch { }
    }

    private static bool StepMarquee(
        ref ScrollPhase phase, ref int elapsedMs, ref float offsetPx, int maxScrollPx, int deltaMs)
    {
        if (phase == ScrollPhase.Idle || maxScrollPx <= 0) return false;
        elapsedMs += Math.Max(0, deltaMs);

        switch (phase)
        {
            case ScrollPhase.PauseStart:
                if (elapsedMs >= 1300)
                {
                    phase = ScrollPhase.Scrolling;
                    elapsedMs = 0;
                }
                return false;

            case ScrollPhase.Scrolling:
                offsetPx += 38f * (Math.Max(0, deltaMs) / 1000f);
                if (offsetPx >= maxScrollPx)
                {
                    offsetPx = maxScrollPx;
                    phase = ScrollPhase.PauseEnd;
                    elapsedMs = 0;
                }
                return true;

            case ScrollPhase.PauseEnd:
                if (elapsedMs >= 1100)
                {
                    offsetPx = 0f;
                    phase = ScrollPhase.PauseStart;
                    elapsedMs = 0;
                    return true;
                }
                return false;
        }

        return false;
    }

    private async Task TryInitSmtcOnceAsync()
    {
        if (_smtcCheckedOnce) return;
        _smtcCheckedOnce = true;

        try
        {
            var reqTask = GlobalSystemMediaTransportControlsSessionManager.RequestAsync().AsTask();
            var done = await Task.WhenAny(reqTask, Task.Delay(700));
            if (done == reqTask)
            {
                _smtcManager = await reqTask;
                _smtcAvailable = _smtcManager != null;
            }
        }
        catch
        {
            _smtcAvailable = false;
        }
    }

    private static void PressMediaKeyFallback(byte vk)
    {
        try
        {
            keybd_event(vk, 0, KEYEVENTF_EXTENDEDKEY, UIntPtr.Zero);
            keybd_event(vk, 0, KEYEVENTF_EXTENDEDKEY | KEYEVENTF_KEYUP, UIntPtr.Zero);
        }
        catch { }
    }

    private async Task SendPrevAsync()
    {
        try
        {
            if (_smtcAvailable && _smtcManager != null)
            {
                var session = _smtcSession ?? _smtcManager.GetCurrentSession();
                if (session != null)
                {
                    var t = session.TrySkipPreviousAsync().AsTask();
                    if (await Task.WhenAny(t, Task.Delay(500)) == t && await t)
                        return;
                }
            }
        }
        catch { }

        PressMediaKeyFallback(VK_MEDIA_PREV_TRACK);
    }

    private async Task SendPlayPauseAsync()
    {
        try
        {
            if (_smtcAvailable && _smtcManager != null)
            {
                var session = _smtcSession ?? _smtcManager.GetCurrentSession();
                if (session != null)
                {
                    var t = session.TryTogglePlayPauseAsync().AsTask();
                    if (await Task.WhenAny(t, Task.Delay(500)) == t && await t)
                    {
                        await Task.Delay(150);
                        await RefreshMediaWindowTitleAsync();
                        return;
                    }
                }
            }
        }
        catch { }

        PressMediaKeyFallback(VK_MEDIA_PLAY_PAUSE);
        _manualPlayingState = !_manualPlayingState;
        SetPlayingState(_manualPlayingState);
        if (!IsDisposed && Visible) RenderHud(forceBackdropCapture: false);
    }

    private async Task SendNextAsync()
    {
        try
        {
            if (_smtcAvailable && _smtcManager != null)
            {
                var session = _smtcSession ?? _smtcManager.GetCurrentSession();
                if (session != null)
                {
                    var t = session.TrySkipNextAsync().AsTask();
                    if (await Task.WhenAny(t, Task.Delay(500)) == t && await t)
                        return;
                }
            }
        }
        catch { }

        PressMediaKeyFallback(VK_MEDIA_NEXT_TRACK);
    }

    private static string CleanMediaTitle(string rawTitle)
    {
        if (string.IsNullOrWhiteSpace(rawTitle)) return "";
        try
        {
            string cleaned = Regex.Replace(rawTitle, @"^\(\d+\)\s*", "");
            cleaned = Regex.Replace(cleaned, @"\s*-\s*(YouTube|NAVER Whale|웨일|Google Chrome|Microsoft Edge).*$", "", RegexOptions.IgnoreCase);
            return cleaned.Trim();
        }
        catch
        {
            return rawTitle.Trim();
        }
    }

    public async Task RefreshMediaWindowTitleAsync()
    {
        if (IsDisposed || _isPolling) return;
        _isPolling = true;
        try
        {
            if (IsDisposed) return;

            bool handledBySmtc = false;
            if (_smtcAvailable && _smtcManager != null)
            {
                try
                {
                    _smtcSession = _smtcManager.GetCurrentSession();
                    if (_smtcSession != null)
                    {
                        var info = _smtcSession.GetPlaybackInfo();
                        if (info != null)
                        {
                            bool playing = info.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                            SetPlayingState(playing);
                            _manualPlayingState = playing;
                        }

                        var propTask = _smtcSession.TryGetMediaPropertiesAsync().AsTask();
                        if (await Task.WhenAny(propTask, Task.Delay(500)) == propTask)
                        {
                            var props = await propTask;
                            if (props != null && !string.IsNullOrWhiteSpace(props.Title))
                            {
                                string title = props.Title.Trim();
                                string artist = !string.IsNullOrWhiteSpace(props.Artist) ? props.Artist.Trim() : (props.AlbumTitle ?? "-");
                                string key = $"smtc|{title}|{artist}";
                                if (key != _lastLookupKey)
                                {
                                    _lastLookupKey = key;
                                    SetTitleText(title);
                                    SetArtistText(string.IsNullOrWhiteSpace(artist) ? "-" : artist);
                                    if (props.Thumbnail != null)
                                        _ = SafeRunAsync(() => LoadSmtcThumbnailAsync(props.Thumbnail, key));
                                }
                                handledBySmtc = true;
                            }
                        }
                    }
                }
                catch { }
            }

            if (handledBySmtc)
            {
                if (!IsDisposed && Visible) RenderHud(forceBackdropCapture: false);
                return;
            }

            string? detectedTitle = null;
            string detectedProc = "";
            bool isYouTube = false;

            try
            {
                EnumWindows((hWnd, _) =>
                {
                    try
                    {
                        if (!IsWindowVisible(hWnd)) return true;

                        var sb = new StringBuilder(256);
                        if (GetWindowText(hWnd, sb, sb.Capacity) <= 0) return true;
                        string title = sb.ToString().Trim();
                        if (string.IsNullOrWhiteSpace(title)) return true;

                        GetWindowThreadProcessId(hWnd, out uint pid);
                        string procName = "";
                        if (pid > 0)
                        {
                            try
                            {
                                using Process p = Process.GetProcessById((int)pid);
                                procName = p.ProcessName.ToLowerInvariant();
                            }
                            catch { }
                        }

                        bool hasYouTube = title.Contains("YouTube", StringComparison.OrdinalIgnoreCase);
                        bool isDedicatedPlayer = procName is "spotify" or "foobar2000" or "musicbee" or "aimp" or "vlc" or "wmplayer";
                        bool isMusicService =
                            hasYouTube ||
                            title.Contains("Spotify", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("멜론", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("벅스", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("지니", StringComparison.OrdinalIgnoreCase) ||
                            title.Contains("SoundCloud", StringComparison.OrdinalIgnoreCase);

                        if (isDedicatedPlayer || isMusicService)
                        {
                            detectedTitle = CleanMediaTitle(title);
                            detectedProc = procName;
                            isYouTube = hasYouTube;
                            return false;
                        }
                    }
                    catch { }

                    return true;
                }, IntPtr.Zero);
            }
            catch { }

            bool? procAudioPlaying = IsAnyActiveAudioSession(detectedProc);
            bool? anyAudioPlaying = IsAnyActiveAudioSession("");

            if (procAudioPlaying == true || anyAudioPlaying == true)
            {
                SetPlayingState(true);
                _manualPlayingState = true;
            }
            else if (procAudioPlaying == false && anyAudioPlaying == false)
            {
                SetPlayingState(_manualPlayingState);
            }

            if (!string.IsNullOrWhiteSpace(detectedTitle))
            {
                string lookupKey = $"{detectedTitle}|{(isYouTube ? "yt" : "other")}";
                if (lookupKey != _lastLookupKey)
                {
                    _lastLookupKey = lookupKey;
                    SetTitleText(detectedTitle);
                    SetArtistText(isYouTube ? "채널 확인 중..." : "미디어 플레이어");

                    if (isYouTube && !_isFetchingMeta)
                    {
                        _ = SafeRunAsync(() => UpdateYouTubeMetaAsync(detectedTitle, lookupKey));
                    }
                    else if (!isYouTube)
                    {
                        ReplaceThumbnail(null);
                    }
                }
            }
            else if (_lastLookupKey != "")
            {
                _lastLookupKey = "";
                SetTitleText("재생 중인 미디어 없음");
                SetArtistText("-");
                SetPlayingState(false);
                _manualPlayingState = false;
                ReplaceThumbnail(null);
            }

            if (!IsDisposed && Visible) RenderHud(forceBackdropCapture: false);
        }
        catch { }
        finally
        {
            _isPolling = false;
        }
    }

    private async Task LoadSmtcThumbnailAsync(IRandomAccessStreamReference thumbRef, string key)
    {
        try
        {
            using IRandomAccessStreamWithContentType stream = await thumbRef.OpenReadAsync();
            using Stream netStream = stream.AsStreamForRead();
            using var ms = new MemoryStream();
            await netStream.CopyToAsync(ms);
            ms.Position = 0;
            using Image loaded = Image.FromStream(ms);
            var bmp = new Bitmap(loaded);

            if (key != _lastLookupKey || IsDisposed)
            {
                bmp.Dispose();
                return;
            }

            if (IsHandleCreated && !IsDisposed)
            {
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        if (key != _lastLookupKey || IsDisposed)
                        {
                            bmp.Dispose();
                            return;
                        }
                        ReplaceThumbnail(bmp);
                        if (Visible) RenderHud(forceBackdropCapture: false);
                    }));
                }
                catch { bmp.Dispose(); }
            }
            else
            {
                bmp.Dispose();
            }
        }
        catch { }
    }

    private async Task UpdateYouTubeMetaAsync(string queryTitle, string lookupKey)
    {
        if (_isFetchingMeta || IsDisposed) return;
        _isFetchingMeta = true;

        try
        {
            string? videoId = await TryFindYouTubeVideoIdAsync(queryTitle);
            if (string.IsNullOrWhiteSpace(videoId) || lookupKey != _lastLookupKey) return;

            string? channelName = null;
            string? oembedTitle = null;

            try
            {
                string watchUrl = Uri.EscapeDataString($"https://www.youtube.com/watch?v={videoId}");
                string json = await Http.GetStringAsync($"https://www.youtube.com/oembed?url={watchUrl}&format=json");
                using var doc = JsonDocument.Parse(json);
                if (doc.RootElement.TryGetProperty("author_name", out var authorProp))
                    channelName = authorProp.GetString();
                if (doc.RootElement.TryGetProperty("title", out var titleProp))
                    oembedTitle = titleProp.GetString();
            }
            catch { }

            string thumbUrl = $"https://i.ytimg.com/vi/{videoId}/hqdefault.jpg";
            byte[] bytes = await Http.GetByteArrayAsync(thumbUrl);
            if (lookupKey != _lastLookupKey || IsDisposed || bytes.Length == 0) return;

            using var ms = new MemoryStream(bytes);
            using Image loaded = Image.FromStream(ms);
            var bmp = new Bitmap(loaded);

            if (IsHandleCreated && !IsDisposed)
            {
                try
                {
                    BeginInvoke(new Action(() =>
                    {
                        if (lookupKey != _lastLookupKey || IsDisposed)
                        {
                            bmp.Dispose();
                            return;
                        }

                        if (!string.IsNullOrWhiteSpace(oembedTitle))
                            SetTitleText(oembedTitle!);

                        SetArtistText(!string.IsNullOrWhiteSpace(channelName)
                            ? channelName!
                            : "YouTube");

                        ReplaceThumbnail(bmp);
                        if (Visible) RenderHud(forceBackdropCapture: false);
                    }));
                }
                catch { bmp.Dispose(); }
            }
            else
            {
                bmp.Dispose();
            }
        }
        catch { }
        finally
        {
            _isFetchingMeta = false;
        }
    }

    private static async Task<string?> TryFindYouTubeVideoIdAsync(string title)
    {
        try
        {
            string encoded = Uri.EscapeDataString(title);
            string html = await Http.GetStringAsync($"https://www.youtube.com/results?search_query={encoded}");
            var match = Regex.Match(html, @"""videoId"":""([a-zA-Z0-9_-]{11})""");
            return match.Success ? match.Groups[1].Value : null;
        }
        catch
        {
            return null;
        }
    }

    private MediaButtonId HitTestButton(Point clientPt)
    {
        if (!_controlsVisible) return MediaButtonId.None;
        if (_btnPrevRect.Contains(clientPt)) return MediaButtonId.Prev;
        if (_btnPlayPauseRect.Contains(clientPt)) return MediaButtonId.PlayPause;
        if (_btnNextRect.Contains(clientPt)) return MediaButtonId.Next;
        return MediaButtonId.None;
    }

    private void UpdateHoverState(Point clientPt)
    {
        try
        {
            bool inside = _cardRect.Contains(clientPt);
            if (inside && !_isPointerInsideCard)
            {
                _isPointerInsideCard = true;
                _hoverRevealTimer.Stop();
                _hoverRevealTimer.Start();
            }
            else if (!inside && _isPointerInsideCard)
            {
                ResetHoverState();
            }

            MediaButtonId nextHover = HitTestButton(clientPt);
            if (nextHover != _hoveredButton)
            {
                _hoveredButton = nextHover;
                Cursor = _hoveredButton != MediaButtonId.None ? Cursors.Hand : Cursors.Default;
                if (_controlsVisible && Visible) RenderHud(forceBackdropCapture: false);
            }
        }
        catch { }
    }

    private void ResetHoverState()
    {
        try
        {
            _hoverRevealTimer.Stop();
            bool wasVisible = _controlsVisible;
            bool hadHover = _hoveredButton != MediaButtonId.None || _pressedButton != MediaButtonId.None;

            _isPointerInsideCard = false;
            _controlsVisible = false;
            _hoveredButton = MediaButtonId.None;
            _pressedButton = MediaButtonId.None;
            Cursor = Cursors.Default;

            if ((wasVisible || hadHover) && !IsDisposed && Visible) RenderHud(forceBackdropCapture: false);
        }
        catch { }
    }

    private void EnsureMouseLeaveTracked()
    {
        if (_trackingMouseLeave || IsDisposed || !IsHandleCreated) return;
        try
        {
            var tme = new TrackMouseEventNativeStruct
            {
                cbSize = (uint)Marshal.SizeOf<TrackMouseEventNativeStruct>(),
                dwFlags = TmeLeave,
                hwndTrack = Handle
            };
            if (TrackMouseEventApi(ref tme))
                _trackingMouseLeave = true;
        }
        catch { }
    }

    protected override void WndProc(ref Message m)
    {
        try
        {
            if (m.Msg == WmMouseMove)
            {
                EnsureMouseLeaveTracked();
                short x = (short)(m.LParam.ToInt64() & 0xFFFF);
                short y = (short)((m.LParam.ToInt64() >> 16) & 0xFFFF);
                UpdateHoverState(new Point(x, y));
            }
            else if (m.Msg == WmMouseLeave)
            {
                _trackingMouseLeave = false;
                ResetHoverState();
            }
            else if (m.Msg == WmLButtonDown)
            {
                short x = (short)(m.LParam.ToInt64() & 0xFFFF);
                short y = (short)((m.LParam.ToInt64() >> 16) & 0xFFFF);
                MediaButtonId hit = HitTestButton(new Point(x, y));
                if (hit != MediaButtonId.None)
                {
                    _pressedButton = hit;
                    if (Visible) RenderHud(forceBackdropCapture: false);
                    return;
                }
            }
            else if (m.Msg == WmLButtonUp)
            {
                short x = (short)(m.LParam.ToInt64() & 0xFFFF);
                short y = (short)((m.LParam.ToInt64() >> 16) & 0xFFFF);
                MediaButtonId hit = HitTestButton(new Point(x, y));
                MediaButtonId pressed = _pressedButton;
                _pressedButton = MediaButtonId.None;

                if (pressed != MediaButtonId.None)
                {
                    if (Visible) RenderHud(forceBackdropCapture: false);
                    if (hit == pressed)
                    {
                        _ = SafeRunAsync(() => pressed switch
                        {
                            MediaButtonId.Prev => SendPrevAsync(),
                            MediaButtonId.PlayPause => SendPlayPauseAsync(),
                            MediaButtonId.Next => SendNextAsync(),
                            _ => Task.CompletedTask
                        });
                    }
                    return;
                }
            }
        }
        catch { }

        base.WndProc(ref m);
    }

    private static Bitmap CaptureBlurredBackdrop(int screenX, int screenY, int width, int height)
    {
        int w = Math.Max(1, width);
        int h = Math.Max(1, height);
        var full = new Bitmap(w, h, PixelFormat.Format32bppArgb);
        IntPtr screenDc = IntPtr.Zero;
        try
        {
            screenDc = GetDC(IntPtr.Zero);
            if (screenDc != IntPtr.Zero)
            {
                using var gFull = Graphics.FromImage(full);
                IntPtr dstDc = gFull.GetHdc();
                try
                {
                    BitBlt(dstDc, 0, 0, w, h, screenDc, screenX, screenY, Srccopy);
                }
                finally
                {
                    gFull.ReleaseHdc(dstDc);
                }
            }

            int downW = Math.Max(8, w / 10);
            int downH = Math.Max(8, h / 10);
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

            var blurred = new Bitmap(w, h, PixelFormat.Format32bppPArgb);
            using (var gOut = Graphics.FromImage(blurred))
            {
                gOut.InterpolationMode = InterpolationMode.HighQualityBicubic;
                gOut.PixelOffsetMode = PixelOffsetMode.HighQuality;
                gOut.DrawImage(tinyB, new Rectangle(0, 0, blurred.Width, blurred.Height));
            }

            return blurred;
        }
        catch
        {
            return new Bitmap(w, h, PixelFormat.Format32bppPArgb);
        }
        finally
        {
            if (screenDc != IntPtr.Zero) try { ReleaseDC(IntPtr.Zero, screenDc); } catch { }
            try { full.Dispose(); } catch { }
        }
    }

    private void RenderHud(bool forceBackdropCapture)
    {
        if (IsDisposed || !IsHandleCreated) return;

        IntPtr screenDc = IntPtr.Zero;
        IntPtr memDc = IntPtr.Zero;
        IntPtr hBitmap = IntPtr.Zero;
        IntPtr oldBitmap = IntPtr.Zero;

        try
        {
            float scale = Math.Max(1f, (DeviceDpi > 0 ? DeviceDpi : 96) / 96f);

            int shadowPad = Math.Max(1, (int)Math.Round(8 * scale));
            int cardWidth = Math.Max(40, (int)Math.Round(276 * scale));
            int cardHeight = Math.Max(30, _controlsVisible ? (int)Math.Round(100 * scale) : (int)Math.Round(76 * scale));
            int bmpWidth = cardWidth + shadowPad * 2;
            int bmpHeight = cardHeight + shadowPad * 2;
            float radius = 18f * scale;

            Rectangle wa = Screen.PrimaryScreen?.WorkingArea ?? Screen.FromPoint(Cursor.Position).WorkingArea;
            int dstX = wa.Right - bmpWidth - (int)Math.Round(18 * scale);
            int dstY = wa.Top + (int)Math.Round(210 * scale);

            string backdropKey = $"{dstX},{dstY},{bmpWidth},{bmpHeight}";
            if (forceBackdropCapture || _cachedBackdrop == null || _cachedBackdropKey != backdropKey)
            {
                var nextBackdrop = CaptureBlurredBackdrop(dstX, dstY, bmpWidth, bmpHeight);
                try { _cachedBackdrop?.Dispose(); } catch { }
                _cachedBackdrop = nextBackdrop;
                _cachedBackdropKey = backdropKey;
            }

            Bitmap backdrop = _cachedBackdrop;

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
            Color primaryInk = _isDark
                ? Color.FromArgb(255, 255, 255)
                : Color.FromArgb(15, 23, 42);
            Color secondaryInk = _isDark
                ? Color.FromArgb(225, 232, 240)
                : Color.FromArgb(51, 65, 85);
            Color thumbBg = _isDark
                ? Color.FromArgb(75, 255, 255, 255)
                : Color.FromArgb(95, 255, 255, 255);
            Color btnFill = _isDark
                ? Color.FromArgb(68, 255, 255, 255)
                : Color.FromArgb(85, 255, 255, 255);
            Color btnHoverFill = _isDark
                ? Color.FromArgb(120, 255, 255, 255)
                : Color.FromArgb(145, 255, 255, 255);
            Color btnActiveFill = _isDark
                ? Color.FromArgb(165, 255, 255, 255)
                : Color.FromArgb(190, 255, 255, 255);

            using var titleFont = new Font("Segoe UI", 9.0f, FontStyle.Bold, GraphicsUnit.Point);
            using var artistFont = new Font("Segoe UI", 8.0f, FontStyle.Bold, GraphicsUnit.Point);
            using var ctrlFont = new Font("Segoe UI Symbol", 8.5f, FontStyle.Bold, GraphicsUnit.Point);
            using var placeholderFont = new Font("Segoe UI", 8.0f, FontStyle.Bold, GraphicsUnit.Point);

            using var bmp = new Bitmap(bmpWidth, bmpHeight, PixelFormat.Format32bppPArgb);
            using (var g = Graphics.FromImage(bmp))
            {
                g.SmoothingMode = SmoothingMode.AntiAlias;
                g.PixelOffsetMode = PixelOffsetMode.HighQuality;
                g.CompositingMode = CompositingMode.SourceOver;
                g.CompositingQuality = CompositingQuality.HighQuality;
                g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
                g.Clear(Color.Transparent);

                _cardRect = new RectangleF(shadowPad, shadowPad, cardWidth, cardHeight);

                using (var shPath = CreateRoundedPath(new RectangleF(_cardRect.X, _cardRect.Y + 3f * scale, _cardRect.Width, _cardRect.Height), radius))
                using (var shBrush = new SolidBrush(Color.FromArgb(_isDark ? 48 : 26, 0, 0, 0)))
                    g.FillPath(shBrush, shPath);

                using var cardPath = CreateRoundedPath(_cardRect, radius);

                var cardState = g.Save();
                try
                {
                    g.SetClip(cardPath);
                    if (backdrop is { Width: > 0, Height: > 0 })
                        g.DrawImage(backdrop, 0, 0, bmpWidth, bmpHeight);

                    using (var tintBrush = new SolidBrush(glassTint))
                        g.FillPath(tintBrush, cardPath);

                    float glossH = Math.Max(1f, _cardRect.Height * 0.45f);
                    RectangleF topGlossRect = new(_cardRect.X, _cardRect.Y, _cardRect.Width, glossH);
                    using (var glossBrush = new LinearGradientBrush(
                        topGlossRect, sheenTop, Color.FromArgb(0, 255, 255, 255), LinearGradientMode.Vertical))
                        g.FillRectangle(glossBrush, topGlossRect);

                    using (var rimPen = new Pen(rimHighlight, Math.Max(1f, 1.2f * scale)))
                        g.DrawLine(rimPen, _cardRect.X + radius * 0.6f, _cardRect.Y + 0.8f * scale, _cardRect.Right - radius * 0.6f, _cardRect.Y + 0.8f * scale);
                }
                finally
                {
                    g.Restore(cardState);
                }

                using (var borderPen = new Pen(outerStroke, Math.Max(1f, 0.9f * scale)))
                    g.DrawPath(borderPen, cardPath);

                int thumbSize = Math.Max(16, (int)Math.Round(50 * scale));
                float thumbX = _cardRect.X + (int)Math.Round(13 * scale);
                float thumbY = _cardRect.Y + (int)Math.Round(13 * scale);
                float thumbRadius = 11f * scale;
                RectangleF thumbRect = new(thumbX, thumbY, thumbSize, thumbSize);

                using (var thumbPath = CreateRoundedPath(thumbRect, thumbRadius))
                {
                    using (var tBgBrush = new SolidBrush(thumbBg))
                        g.FillPath(tBgBrush, thumbPath);

                    if (_thumbBitmap is { Width: > 0, Height: > 0 })
                    {
                        var thumbState = g.Save();
                        try
                        {
                            g.SetClip(thumbPath);

                            float imgW = _thumbBitmap.Width;
                            float imgH = _thumbBitmap.Height;
                            float ratio = Math.Max(thumbRect.Width / imgW, thumbRect.Height / imgH);
                            float drawW = imgW * ratio;
                            float drawH = imgH * ratio;
                            float drawX = thumbRect.X + (thumbRect.Width - drawW) / 2f;
                            float drawY = thumbRect.Y + (thumbRect.Height - drawH) / 2f;
                            g.DrawImage(_thumbBitmap, drawX, drawY, drawW, drawH);
                        }
                        finally
                        {
                            g.Restore(thumbState);
                        }
                    }
                    else
                    {
                        using var noteBrush = new SolidBrush(primaryInk);
                        string mark = _isPlaying ? "♪" : "—";
                        Size markSz = TextRenderer.MeasureText(g, mark, placeholderFont, Size.Empty, TextFormatFlags.NoPadding);
                        g.DrawString(mark, placeholderFont, noteBrush,
                            thumbRect.X + (thumbRect.Width - markSz.Width) / 2f,
                            thumbRect.Y + (thumbRect.Height - markSz.Height) / 2f);
                    }

                    using var tBorderPen = new Pen(rimHighlight, Math.Max(0.8f, 0.8f * scale));
                    g.DrawPath(tBorderPen, thumbPath);
                }

                float textLeft = thumbRect.Right + (int)Math.Round(11 * scale);
                float textWidth = Math.Max(20f, _cardRect.Right - (int)Math.Round(13 * scale) - textLeft);
                int titleBoxH = Math.Max(12, (int)Math.Round(20 * scale));
                int artistBoxH = Math.Max(12, (int)Math.Round(17 * scale));
                float titleTop = thumbRect.Y + (int)Math.Round(6 * scale);
                float artistTop = titleTop + titleBoxH + (int)Math.Round(2 * scale);

                int textBoxW = Math.Max(20, (int)Math.Floor(textWidth));
                RecalculateMarquee(g, titleFont, textBoxW, _titleText,
                    ref _titleTextWidthPx, ref _titleMaxScrollPx, ref _titlePhase, ref _titleElapsedMs, ref _titleOffsetPx);
                RecalculateMarquee(g, artistFont, textBoxW, _artistText,
                    ref _artistTextWidthPx, ref _artistMaxScrollPx, ref _artistPhase, ref _artistElapsedMs, ref _artistOffsetPx);

                DrawMarqueeLine(g, new RectangleF(textLeft, titleTop, textWidth, titleBoxH),
                    _titleText, titleFont, primaryInk, _titleOffsetPx, _titleTextWidthPx, _titleMaxScrollPx);
                DrawMarqueeLine(g, new RectangleF(textLeft, artistTop, textWidth, artistBoxH),
                    _artistText, artistFont, secondaryInk, _artistOffsetPx, _artistTextWidthPx, _artistMaxScrollPx);

                if (_controlsVisible)
                {
                    int btnH = Math.Max(14, (int)Math.Round(22 * scale));
                    float btnY = thumbRect.Bottom + (int)Math.Round(8 * scale);
                    float rowLeft = _cardRect.X + (int)Math.Round(13 * scale);
                    float rowWidth = Math.Max(60f, _cardRect.Width - (int)Math.Round(26 * scale));
                    int gap = (int)Math.Round(6 * scale);

                    float playW = Math.Max(44f * scale, rowWidth * 0.28f);
                    float sideW = Math.Max(16f, (rowWidth - playW - gap * 2f) / 2f);

                    _btnPrevRect = new RectangleF(rowLeft, btnY, sideW, btnH);
                    _btnPlayPauseRect = new RectangleF(_btnPrevRect.Right + gap, btnY, playW, btnH);
                    _btnNextRect = new RectangleF(_btnPlayPauseRect.Right + gap, btnY, sideW, btnH);

                    DrawMediaButton(g, _btnPrevRect, "⏮", MediaButtonId.Prev, ctrlFont, primaryInk,
                        btnFill, btnHoverFill, btnActiveFill, rimHighlight, scale);
                    DrawMediaButton(g, _btnPlayPauseRect, _isPlaying ? "⏸" : "▶", MediaButtonId.PlayPause, ctrlFont,
                        primaryInk, btnFill, btnHoverFill, btnActiveFill, rimHighlight, scale);
                    DrawMediaButton(g, _btnNextRect, "⏭", MediaButtonId.Next, ctrlFont, primaryInk,
                        btnFill, btnHoverFill, btnActiveFill, rimHighlight, scale);
                }
                else
                {
                    _btnPrevRect = RectangleF.Empty;
                    _btnPlayPauseRect = RectangleF.Empty;
                    _btnNextRect = RectangleF.Empty;
                }
            }

            screenDc = GetDC(IntPtr.Zero);
            if (screenDc == IntPtr.Zero) return;
            memDc = CreateCompatibleDC(screenDc);
            if (memDc == IntPtr.Zero) return;

            hBitmap = bmp.GetHbitmap(Color.FromArgb(0));
            if (hBitmap == IntPtr.Zero) return;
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
        catch { }
        finally
        {
            if (memDc != IntPtr.Zero && oldBitmap != IntPtr.Zero) try { SelectObject(memDc, oldBitmap); } catch { }
            if (hBitmap != IntPtr.Zero) try { DeleteObject(hBitmap); } catch { }
            if (memDc != IntPtr.Zero) try { DeleteDC(memDc); } catch { }
            if (screenDc != IntPtr.Zero) try { ReleaseDC(IntPtr.Zero, screenDc); } catch { }
        }
    }

    private static void DrawMarqueeLine(
        Graphics g, RectangleF box, string text, Font font, Color color,
        float offsetPx, int textWidthPx, int maxScrollPx)
    {
        if (string.IsNullOrEmpty(text) || box.Width <= 1f || box.Height <= 1f) return;

        var state = g.Save();
        try
        {
            g.SetClip(box);

            int x = (int)Math.Round(box.X - offsetPx);
            int w = Math.Max(1, Math.Max((int)Math.Ceiling(box.Width), textWidthPx) + Math.Max(0, maxScrollPx) + 16);
            var drawRect = new Rectangle(x, (int)Math.Floor(box.Y), w, Math.Max(1, (int)Math.Ceiling(box.Height)));

            TextRenderer.DrawText(
                g, text, font, drawRect, color,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
        }
        catch { }
        finally
        {
            try { g.Restore(state); } catch { }
        }
    }

    private void DrawMediaButton(
        Graphics g, RectangleF rect, string glyph, MediaButtonId id,
        Font font, Color inkColor, Color normalFill, Color hoverFill, Color activeFill,
        Color rimColor, float scale)
    {
        try
        {
            if (rect.Width <= 1f || rect.Height <= 1f) return;

            bool isPressed = _pressedButton == id;
            bool isHovered = _hoveredButton == id;

            Color fill = isPressed ? activeFill : (isHovered ? hoverFill : normalFill);
            Color border = (isPressed || isHovered) ? inkColor : rimColor;

            float r = 8f * scale;
            using var path = CreateRoundedPath(rect, r);
            using (var bgBrush = new SolidBrush(fill))
                g.FillPath(bgBrush, path);
            using (var pen = new Pen(border, Math.Max(0.8f, 0.85f * scale)))
                g.DrawPath(pen, path);

            Size sz = TextRenderer.MeasureText(g, glyph, font, Size.Empty, TextFormatFlags.NoPadding);
            using var textBrush = new SolidBrush(inkColor);
            g.DrawString(glyph, font, textBrush,
                rect.X + (rect.Width - sz.Width) / 2f,
                rect.Y + (rect.Height - sz.Height) / 2f);
        }
        catch { }
    }

    private static GraphicsPath CreateRoundedPath(RectangleF rect, float radius)
    {
        float w = Math.Max(2f, rect.Width);
        float h = Math.Max(2f, rect.Height);
        RectangleF safeRect = new(rect.X, rect.Y, w, h);
        float d = Math.Max(2f, Math.Min(radius * 2f, Math.Min(w, h)));
        GraphicsPath path = new();
        path.AddArc(safeRect.X, safeRect.Y, d, d, 180, 90);
        path.AddArc(safeRect.Right - d, safeRect.Y, d, d, 270, 90);
        path.AddArc(safeRect.Right - d, safeRect.Bottom - d, d, d, 0, 90);
        path.AddArc(safeRect.X, safeRect.Bottom - d, d, d, 90, 90);
        path.CloseFigure();
        return path;
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        try
        {
            _pollTimer.Stop();
            _pollTimer.Dispose();
        }
        catch { }
        try
        {
            _marqueeTimer.Stop();
            _marqueeTimer.Dispose();
        }
        catch { }
        try
        {
            _hoverRevealTimer.Stop();
            _hoverRevealTimer.Dispose();
        }
        catch { }
        try { _thumbBitmap?.Dispose(); } catch { }
        try { _cachedBackdrop?.Dispose(); } catch { }
        try { base.OnFormClosed(e); } catch { }
    }
}