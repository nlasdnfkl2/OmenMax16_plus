using System;
using System.Diagnostics;
using System.Management;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace OmenMax16.Services
{
    public sealed class OmenKeyService : IDisposable
    {
        // HP OMEN 키 BIOS WMI 이벤트 코드 (0x21A5 = 8613)
        private const uint OmenKeyBiosEventData = 0x21A5;

        // HP Fn+P 성능 프리셋 전환 BIOS WMI 이벤트 (EventID=27, EventData=7)
        private const uint FnPresetEventId = 27;
        private const uint FnPresetEventData = 7;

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
        private DateTime _lastFnPresetTriggeredUtc = DateTime.MinValue;
        private readonly object _sync = new();
        private bool _disposed;

        public bool IsEnabled { get; set; } = true;
        public bool SuppressSystemKey { get; set; } = true;

        /// <summary>
        /// OMEN 키가 감지되었을 때 발생 (UI 스레드 또는 워커 스레드에서 호출될 수 있음)
        /// </summary>
        public event Action? OmenKeyPressed;

        /// <summary>
        /// Fn+P 프리셋 전환 키가 감지되었을 때 발생
        /// </summary>
        public event Action? FnPresetKeyPressed;

        /// <summary>
        /// 실기 디버깅용: 감지된 키/WMI 코드를 로그로 확인할 때 연결
        /// </summary>
        public event Action<string>? DiagnosticMessage;

        public void Start()
        {
            if (_disposed) return;
            StartKeyboardHook();
            StartWmiBiosWatcher();
        }

        private void EmitDiagnostic(string message)
        {
            Debug.WriteLine(message);
            DiagnosticMessage?.Invoke(message);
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
                    EmitDiagnostic($"[OmenKey] 전역 키 훅 초기화 실패 (Win32={err})");
                }
            }
            catch (Exception ex)
            {
                EmitDiagnostic($"[OmenKey] 전역 키 훅 초기화 실패: {ex.Message}");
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
                EmitDiagnostic("[OmenKey] WMI hpqBEvnt 감시 시작됨");
            }
            catch (Exception ex)
            {
                EmitDiagnostic($"[OmenKey] WMI hpqBEvnt 구독 실패: {ex.Message}");
            }
        }

        private IntPtr LowLevelKeyboardProc(int nCode, IntPtr wParam, IntPtr lParam)
        {
            if (nCode >= 0 && !_disposed && IsEnabled)
            {
                int msg = wParam.ToInt32();
                if (msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN)
                {
                    var info = Marshal.PtrToStructure<KBDLLHOOKSTRUCT>(lParam);
                    var keyCode = (Keys)info.vkCode;
                    int scanCode = (int)info.scanCode;
                    bool isExtended = (info.flags & LLKHF_EXTENDED) != 0;

                    // Keys.LaunchApplication2 (0xB7)는 표준 계산기 키이므로 제외하고,
                    // LaunchApplication1 또는 확장 스캔코드(0x21 / 0x16)만 OMEN 키로 처리
                    bool isOmenKey =
                        keyCode == Keys.LaunchApplication1 ||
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

        private static uint ReadUIntProperty(PropertyDataCollection props, string name)
        {
            try
            {
                object? val = props[name]?.Value;
                return val != null ? Convert.ToUInt32(val) : 0u;
            }
            catch
            {
                return 0u;
            }
        }

       private void OnWmiBiosEventArrived(object sender, EventArrivedEventArgs e)
        {
            if (_disposed || !IsEnabled) return;

            try
            {
                var props = e.NewEvent?.Properties;
                if (props == null) return;

                uint eventId = ReadUIntProperty(props, "eventId");
                uint eventData = ReadUIntProperty(props, "eventData");

                // 실기에서 Fn+P를 눌렀을 때 실제 들어오는 eventId / eventData 확인용
                EmitDiagnostic($"[WMI hpqBEvnt] eventId={eventId} (0x{eventId:X}), eventData={eventData} (0x{eventData:X})");

                if (eventData == OmenKeyBiosEventData || (eventId == 4 && eventData == OmenKeyBiosEventData))
                {
                    TriggerDebounced($"WMI(eventId={eventId}, eventData=0x{eventData:X4})");
                    return;
                }

                if (eventId == FnPresetEventId && eventData == FnPresetEventData)
                {
                    TriggerFnPresetDebounced($"WMI(EventID={eventId}, EventData={eventData} / 0x{eventData:X})");
                }
            }
            catch (Exception ex)
            {
                EmitDiagnostic($"[OmenKey] WMI 이벤트 처리 오류: {ex.Message}");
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

            EmitDiagnostic($"[OmenKey] 감지됨 via {source}");
            OmenKeyPressed?.Invoke();
        }

        private void TriggerFnPresetDebounced(string source)
        {
            lock (_sync)
            {
                var now = DateTime.UtcNow;
                if ((now - _lastFnPresetTriggeredUtc).TotalMilliseconds < 350)
                    return;
                _lastFnPresetTriggeredUtc = now;
            }

            EmitDiagnostic($"[Fn+P] 감지됨 via {source}");
            FnPresetKeyPressed?.Invoke();
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
            }

            if (_hookHandle != IntPtr.Zero)
            {
                try { UnhookWindowsHookEx(_hookHandle); } catch { }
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