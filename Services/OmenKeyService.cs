using System;
using System.Management;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace OmenMax16.Services
{
    public sealed class OmenKeyService : IDisposable
    {
        // HP OMEN 키 BIOS WMI 이벤트 코드 (0x21A5 = 8613)
        private const uint OmenKeyBiosEventData = 0x21A5;

        // Win32 Low-Level Keyboard Hook 상수
        private const int WH_KEYBOARD_LL = 13;
        private const int WM_KEYDOWN = 0x0100;
        private const int WM_SYSKEYDOWN = 0x0104;
        private const uint LLKHF_EXTENDED = 0x01;

        private delegate IntPtr LowLevelKeyboardDelegate(int nCode, IntPtr wParam, IntPtr lParam);

        [StructLayout(LayoutKind.Sequential)]
        private struct KBDLLHOOKSTRUCT
        {
            public uint vkCode;
            public uint scanCode;
            public uint flags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr SetWindowsHookEx(int idHook, LowLevelKeyboardDelegate lpfn, IntPtr hMod, uint dwThreadId);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool UnhookWindowsHookEx(IntPtr hhk);

        [DllImport("user32.dll", CharSet = CharSet.Auto, SetLastError = true)]
        private static extern IntPtr CallNextHookEx(IntPtr hhk, int nCode, IntPtr wParam, IntPtr lParam);

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        private static extern IntPtr GetModuleHandle(string? lpModuleName);

        private IntPtr _hookHandle = IntPtr.Zero;
        private LowLevelKeyboardDelegate? _hookProc;
        private ManagementEventWatcher? _wmiWatcher;
        private DateTime _lastTriggeredUtc = DateTime.MinValue;
        private readonly object _sync = new();

        public bool IsEnabled { get; set; } = true;
        public bool SuppressSystemKey { get; set; } = true;

        /// <summary>
        /// OMEN 키가 감지되었을 때 발생 (UI 스레드 또는 워커 스레드에서 호출될 수 있음)
        /// </summary>
        public event Action? OmenKeyPressed;

        /// <summary>
        /// 실기 디버깅용: 감지된 키/WMI 코드를 로그로 확인할 때 연결
        /// </summary>
        public event Action<string>? DiagnosticMessage;

        public void Start()
        {
            StartKeyboardHook();
            StartWmiBiosWatcher();
        }

        private void StartKeyboardHook()
        {
            if (_hookHandle != IntPtr.Zero) return;
            try
            {
                _hookProc = LowLevelKeyboardProc;
                _hookHandle = SetWindowsHookEx(WH_KEYBOARD_LL, _hookProc, GetModuleHandle(null), 0);
                if (_hookHandle == IntPtr.Zero)
                {
                    int err = Marshal.GetLastWin32Error();
                    DiagnosticMessage?.Invoke($"[OmenKey] 전역 키 훅 초기화 실패 (Win32={err})");
                }
            }
            catch (Exception ex)
            {
                DiagnosticMessage?.Invoke($"[OmenKey] 전역 키 훅 초기화 실패: {ex.Message}");
            }
        }

        private void StartWmiBiosWatcher()
        {
            if (_wmiWatcher != null) return;
            try
            {
                var query = new WqlEventQuery("SELECT * FROM hpqBEvnt");
                _wmiWatcher = new ManagementEventWatcher(new ManagementScope(@"root\wmi"), query);
                _wmiWatcher.EventArrived += OnWmiBiosEventArrived;
                _wmiWatcher.Start();
            }
            catch (Exception ex)
            {
                DiagnosticMessage?.Invoke($"[OmenKey] WMI hpqBEvnt 구독 생략: {ex.Message}");
            }
        }

        private IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && IsEnabled)
            {
                int msg = wParam.ToInt32();
                if (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN)
                {
                    var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                    var keyCode = (Keys)info.vkCode;
                    int scanCode = (int)info.scanCode;
                    bool isExtended = (info.flags & LLKHF_EXTENDED) != 0;

                    // HP OMEN / Victus 계열에서 보고되는 OMEN 키 매핑
                    // 1) LaunchApplication1 / LaunchApplication2 (일부 모델 매핑)
                    // 2) 확장 스캔코드 0x21 (33) 또는 0x16 (22) + Extended 플래그
                    bool isOmenKey =
                        keyCode == Keys.LaunchApplication1 ||
                        keyCode == Keys.LaunchApplication2 ||
                        (isExtended && (scanCode == 0x21 || scanCode == 0x16) && Control.ModifierKeys == Keys.None);

                    if (isOmenKey)
                    {
                        TriggerDebounced($"KeyHook(VK={keyCode}, Scan=0x{scanCode:X2}, Ext={isExtended})");
                        if (SuppressSystemKey)
                            return (IntPtr)1;
                    }
                }
            }

            return CallNextHookEx(_hookHandle, nCode, wParam, lParam);
        }

        private void OnWmiBiosEventArrived(object sender, EventArrivedEventArgs e)
        {
            if (!IsEnabled) return;

            try
            {
                var props = e.NewEvent.Properties;
                uint eventId = props["eventId"]?.Value != null ? Convert.ToUInt32(props["eventId"].Value) : 0;
                uint eventData = props["eventData"]?.Value != null ? Convert.ToUInt32(props["eventData"].Value) : 0;

                // HP OMEN 전용 키 이벤트 (eventData == 0x21A5)
                if (eventData == OmenKeyBiosEventData || (eventId == 4 && eventData == 0x21A5))
                {
                    TriggerDebounced($"WMI(eventId={eventId}, eventData=0x{eventData:X4})");
                }
            }
            catch
            {
                // WMI 이벤트 속성 파싱 예외 무시
            }
        }

        private void TriggerDebounced(string source)
        {
            lock (_sync)
            {
                var now = DateTime.UtcNow;
                if ((now - _lastTriggeredUtc).TotalMilliseconds < 450)
                    return;
                _lastTriggeredUtc = now;
            }

            DiagnosticMessage?.Invoke($"[OmenKey] 감지됨 via {source}");
            OmenKeyPressed?.Invoke();
        }

        public void Dispose()
        {
            if (_hookHandle != IntPtr.Zero)
            {
                UnhookWindowsHookEx(_hookHandle);
                _hookHandle = IntPtr.Zero;
                _hookProc = null;
            }

            if (_wmiWatcher != null)
            {
                try
                {
                    _wmiWatcher.Stop();
                    _wmiWatcher.EventArrived -= OnWmiBiosEventArrived;
                    _wmiWatcher.Dispose();
                }
                catch { }
                _wmiWatcher = null;
            }
        }
    }
}