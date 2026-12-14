#nullable enable
using System;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace OmenMax16.Services;

/// <summary>
/// Intel RAPL MSR(0x610) 및 MCHBAR MMIO(0x59A0) 통합 전력 제어 서비스입니다.
/// </summary>
public static class IntelCpuTuningService
{
    private const uint MsrRaplPowerUnit = 0x606;
    private const uint MsrPkgPowerLimit = 0x610;
    private const uint PciHostBridgeAddress = 0x00000000; // Bus 0, Dev 0, Func 0
    private const uint PciMchbarLowOffset = 0x48;
    private const uint PciMchbarHighOffset = 0x4C;
    private const ulong MmioPkgPowerLimitOffset = 0x59A0;

    private static readonly object Sync = new();
    private static readonly object IoSync = new();

    private static int _targetPl1Watts = HardwarePlatformDetector.Current.CpuProfile.DefaultPl1Watts;
    private static int _targetPl2Watts = HardwarePlatformDetector.Current.CpuProfile.DefaultPl2Watts;
    private static int _targetTauSeconds = HardwarePlatformDetector.Current.CpuProfile.DefaultTauSeconds;

    private static int _effectivePl1Watts = HardwarePlatformDetector.Current.CpuProfile.DefaultPl1Watts;
    private static int _effectivePl2Watts = HardwarePlatformDetector.Current.CpuProfile.DefaultPl2Watts;
    private static bool _isTpp250Throttled;

    private static volatile bool _stopped;
    private static int _running;
    private static volatile bool _pendingApply;
    private static int _gpuHeavySamples;
    private static int _gpuIdleSamples;
    private static DateTime _lastApplyUtc = DateTime.MinValue;
    private static string _lastLoggedSummary = "";

    public static bool IsActive { get; private set; }
    public static bool IsTpp250Active { get { lock (Sync) { return _isTpp250Throttled; } } }
    public static int EffectivePl1Watts { get { lock (Sync) { return _effectivePl1Watts; } } }
    public static int EffectivePl2Watts { get { lock (Sync) { return _effectivePl2Watts; } } }

    private static string _statusMessage = $"{HardwarePlatformDetector.Current.CpuShortName} 전력 제어 대기 중";
    public static string StatusMessage { get { lock (Sync) { return _statusMessage; } } }

    private static bool _olsInitialized;
    private static int _olsRetryCount;
    private static DateTime _lastOlsAttemptUtc = DateTime.MinValue;
    private const int MaxOlsRetries = 15;

    private const int ReapplyCooldownSeconds = 5;

    private static readonly string LogPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "OmenMax16", "intel-cpu-tuning.log");

    #region WinRing0x64 P/Invoke

    [DllImport("WinRing0x64.dll", EntryPoint = "InitializeOls")]
    private static extern bool InitializeOls();

    [DllImport("WinRing0x64.dll", EntryPoint = "DeinitializeOls")]
    private static extern void DeinitializeOls();

    [DllImport("WinRing0x64.dll", EntryPoint = "GetDllStatus")]
    private static extern uint GetDllStatus();

    [DllImport("WinRing0x64.dll", EntryPoint = "Rdmsr")]
    private static extern bool Rdmsr(uint index, out uint eax, out uint edx);

    [DllImport("WinRing0x64.dll", EntryPoint = "Wrmsr")]
    private static extern bool Wrmsr(uint index, uint eax, uint edx);

    [DllImport("WinRing0x64.dll", EntryPoint = "ReadPciConfigDwordEx")]
    private static extern bool ReadPciConfigDwordEx(uint pciAddress, uint regAddress, out uint value);

    [DllImport("WinRing0x64.dll", EntryPoint = "ReadDword")]
    private static extern uint ReadDword(UIntPtr address);

    [DllImport("WinRing0x64.dll", EntryPoint = "WriteDword")]
    private static extern void WriteDword(UIntPtr address, uint value);

    #endregion

    private static bool EnsureOlsLocked()
    {
        if (_olsInitialized) return true;
        if (_olsRetryCount >= MaxOlsRetries) return false;
        if ((DateTime.UtcNow - _lastOlsAttemptUtc).TotalSeconds < 3) return false;

        _lastOlsAttemptUtc = DateTime.UtcNow;
        _olsRetryCount++;

        try
        {
            string dllPath = Path.Combine(AppContext.BaseDirectory, "WinRing0x64.dll");
            string sysPath = Path.Combine(AppContext.BaseDirectory, "WinRing0x64.sys");
            if (!File.Exists(dllPath) || !File.Exists(sysPath))
            {
                SetStatus("WinRing0x64.dll 또는 WinRing0x64.sys 누락");
                LogOnce($"WinRing0x64 파일 누락: dll={File.Exists(dllPath)}, sys={File.Exists(sysPath)}");
                _olsRetryCount = MaxOlsRetries;
                return false;
            }

            bool initOk = InitializeOls();
            uint status = 0;
            try { status = GetDllStatus(); } catch { }

            if (initOk && status == 0)
            {
                _olsInitialized = true;
                LogOnce($"WinRing0x64 초기화 성공 ({HardwarePlatformDetector.Current.CpuShortName})");
                return true;
            }

            SetStatus($"WinRing0x64 초기화 실패(상태코드 {status}) — 관리자 권한/HVCI 확인");
            LogOnce($"WinRing0x64 실패: initOk={initOk}, status={status}, 시도={_olsRetryCount}/{MaxOlsRetries}");
            return false;
        }
        catch (Exception ex)
        {
            SetStatus($"WinRing0x64 예외: {ex.Message}");
            LogOnce($"EnsureOlsLocked 예외: {ex.Message}");
            return false;
        }
    }

    public static void ApplyTuning(
        int pl1Watts,
        int pl2Watts,
        int tauSeconds = AppSettings.DefaultTauSeconds,
        bool isGpuHeavy = false,
        bool tpp250AutoBalance = true,
        int tppCpuWatts = AppSettings.DefaultTppCpuWatts)
    {
        var cpu = HardwarePlatformDetector.Current.CpuProfile;
        lock (Sync)
        {
            _targetPl1Watts = Math.Clamp(pl1Watts, cpu.MinWatts, cpu.MaxPl1Watts);
            _targetPl2Watts = Math.Clamp(Math.Max(pl2Watts, _targetPl1Watts), cpu.MinWatts, cpu.MaxPl2Watts);
            _targetTauSeconds = Math.Clamp(tauSeconds, 1, 56);
            _lastApplyUtc = DateTime.MinValue;

            ComputeEffectiveLimitsLocked(isGpuHeavy, tpp250AutoBalance, tppCpuWatts);
        }

        _stopped = false;
        IsActive = true;
        LogOnce($"ApplyTuning: PL1={pl1Watts}W, PL2={pl2Watts}W, Tau={tauSeconds}s, GpuHeavy={isGpuHeavy}, TppAuto={tpp250AutoBalance}, TppCpu={tppCpuWatts}W");
        TriggerApplyAsync(force: true);
    }

    public static void CheckAndMaintain(
        float measuredCpuWatts,
        bool gpuActive,
        float gpuPowerWatts,
        float gpuUsagePercent,
        bool tpp250AutoBalance,
        int tppCpuWatts)
    {
        if (_stopped || !IsActive) return;

        bool rawGpuHeavy = gpuActive && gpuPowerWatts >= 90f && gpuUsagePercent >= 70f;
        if (rawGpuHeavy)
        {
            _gpuHeavySamples = Math.Min(_gpuHeavySamples + 1, 10);
            _gpuIdleSamples = 0;
        }
        else
        {
            _gpuIdleSamples = Math.Min(_gpuIdleSamples + 1, 10);
            if (_gpuIdleSamples >= 6) _gpuHeavySamples = 0;
        }

        bool stableGpuHeavy = _gpuHeavySamples >= 4;
        bool needApply = false;

        lock (Sync)
        {
            int prevPl1 = _effectivePl1Watts;
            int prevPl2 = _effectivePl2Watts;
            bool prevTpp = _isTpp250Throttled;

            ComputeEffectiveLimitsLocked(stableGpuHeavy, tpp250AutoBalance, tppCpuWatts);

            if (_effectivePl1Watts != prevPl1 || _effectivePl2Watts != prevPl2 || _isTpp250Throttled != prevTpp)
            {
                needApply = true;
                LogOnce($"TPP 상태 변경: Heavy={stableGpuHeavy} -> PL1={_effectivePl1Watts}W, PL2={_effectivePl2Watts}W");
            }
        }

        // TPP 상태 변경 시 즉시 적용, 평상시에는 ReapplyCooldownSeconds 주기로 EC/DPTF 덮어쓰기 방어
        TriggerApplyAsync(force: needApply);
    }

    public static (float? Pl1Watts, float? Pl2Watts) ReadCurrentPowerLimits()
    {
        if (_stopped) return (null, null);
        lock (IoSync)
        {
            if (!_olsInitialized && !EnsureOlsLocked()) return (null, null);
            try
            {
                if (!Rdmsr(MsrRaplPowerUnit, out uint unitEax, out _)) return (null, null);
                int puExp = (int)(unitEax & 0x0F);
                if (puExp < 0 || puExp > 20) return (null, null);
                double powerUnit = 1.0 / (1UL << puExp);

                if (!Rdmsr(MsrPkgPowerLimit, out uint eax, out uint edx)) return (null, null);
                float pl1 = (float)((eax & 0x7FFF) * powerUnit);
                float pl2 = (float)((edx & 0x7FFF) * powerUnit);

                // MMIO(MCHBAR+0x59A0)의 Enable 비트(Bit 15)가 켜져 있고 더 낮은 값으로 클램핑 중이면 낮은 쪽을 반환
                if (TryReadMmioPowerLimit(out uint mmioEax, out uint mmioEdx))
                {
                    if ((mmioEax & (1u << 15)) != 0)
                    {
                        float mmioPl1 = (float)((mmioEax & 0x7FFF) * powerUnit);
                        if (mmioPl1 > 0f) pl1 = Math.Min(pl1, mmioPl1);
                    }
                    if ((mmioEdx & (1u << 15)) != 0)
                    {
                        float mmioPl2 = (float)((mmioEdx & 0x7FFF) * powerUnit);
                        if (mmioPl2 > 0f) pl2 = Math.Min(pl2, mmioPl2);
                    }
                }

                return (pl1, pl2);
            }
            catch
            {
                return (null, null);
            }
        }
    }

    public static void Shutdown()
    {
        _stopped = true;
        IsActive = false;
        lock (IoSync)
        {
            if (_olsInitialized)
            {
                try { DeinitializeOls(); } catch { }
                _olsInitialized = false;
            }
        }
    }

    private static void ComputeEffectiveLimitsLocked(bool isGpuHeavy, bool tpp250AutoBalance, int tppCpuWatts)
    {
        var platform = HardwarePlatformDetector.Current;
        var cpu = platform.CpuProfile;
        int cappedCpu = Math.Clamp(tppCpuWatts, cpu.TppCpuMinWatts, platform.EffectiveTppCpuMaxWatts);

        if (tpp250AutoBalance && isGpuHeavy && (_targetPl1Watts > cappedCpu || _targetPl2Watts > cappedCpu))
        {
            _effectivePl1Watts = Math.Min(_targetPl1Watts, cappedCpu);
            _effectivePl2Watts = Math.Min(_targetPl2Watts, cappedCpu);
            _isTpp250Throttled = true;
        }
        else
        {
            _effectivePl1Watts = _targetPl1Watts;
            _effectivePl2Watts = _targetPl2Watts;
            _isTpp250Throttled = false;
        }
    }

    private static void TriggerApplyAsync(bool force)
    {
        if (_stopped) return;
        if (!force && (DateTime.UtcNow - _lastApplyUtc).TotalSeconds < ReapplyCooldownSeconds) return;

        if (Interlocked.CompareExchange(ref _running, 1, 0) != 0)
        {
            if (force) _pendingApply = true;
            return;
        }

        Task.Run(() =>
        {
            try
            {
                do
                {
                    _pendingApply = false;
                    if (_stopped) break;
                    ApplyPowerLimitValues();
                }
                while (_pendingApply && !_stopped);
            }
            finally
            {
                Interlocked.Exchange(ref _running, 0);
            }
        });
    }

    private static bool TryGetMchbarBase(out ulong mchbarBase)
    {
        mchbarBase = 0;
        try
        {
            if (!ReadPciConfigDwordEx(PciHostBridgeAddress, PciMchbarLowOffset, out uint lo)) return false;
            if (!ReadPciConfigDwordEx(PciHostBridgeAddress, PciMchbarHighOffset, out uint hi)) return false;
            if ((lo & 1u) == 0) return false;

            ulong baseAddr = (((ulong)hi) << 32) | (lo & 0xFFFF8000u);
            if (baseAddr < 0x100000UL) return false;

            mchbarBase = baseAddr;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryReadMmioPowerLimit(out uint eax, out uint edx)
    {
        eax = 0;
        edx = 0;
        if (!TryGetMchbarBase(out ulong mchbar)) return false;
        try
        {
            UIntPtr addrLo = (UIntPtr)(mchbar + MmioPkgPowerLimitOffset);
            UIntPtr addrHi = (UIntPtr)(mchbar + MmioPkgPowerLimitOffset + 4UL);
            uint rLo = ReadDword(addrLo);
            uint rHi = ReadDword(addrHi);
            if (rLo == 0u || rLo == 0xFFFFFFFFu || rHi == 0xFFFFFFFFu) return false;

            eax = rLo;
            edx = rHi;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryWriteMmioPowerLimit(uint pl1Raw, uint pl2Raw, uint tauEncoded)
    {
        if (!TryGetMchbarBase(out ulong mchbar)) return false;
        try
        {
            UIntPtr addrLo = (UIntPtr)(mchbar + MmioPkgPowerLimitOffset);
            UIntPtr addrHi = (UIntPtr)(mchbar + MmioPkgPowerLimitOffset + 4UL);
            uint curLo = ReadDword(addrLo);
            uint curHi = ReadDword(addrHi);
            if (curLo == 0u || curLo == 0xFFFFFFFFu || curHi == 0xFFFFFFFFu) return false;
            if ((curHi & 0x80000000u) != 0) return false; // MMIO Lock bit

            uint nextLo = (curLo & 0xFF000000u) | pl1Raw | (1u << 15) | (1u << 16) | (tauEncoded << 17);
            uint nextHi = (curHi & 0xFFFE0000u) | pl2Raw | (1u << 15) | (1u << 16);

            WriteDword(addrLo, nextLo);
            WriteDword(addrHi, nextHi);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static void ApplyPowerLimitValues()
    {
        int pl1, pl2, tau;
        bool tppActive;
        int maxTpp = HardwarePlatformDetector.Current.MaxTppWatts;

        lock (Sync)
        {
            pl1 = _effectivePl1Watts;
            pl2 = _effectivePl2Watts;
            tau = _targetTauSeconds;
            tppActive = _isTpp250Throttled;
        }

        lock (IoSync)
        {
            if (_stopped) return;
            if (!EnsureOlsLocked()) return;

            try
            {
                if (!Rdmsr(MsrRaplPowerUnit, out uint unitEax, out _))
                {
                    SetStatus("MSR 0x606 읽기 실패");
                    return;
                }

                int puExp = (int)(unitEax & 0x0F);
                int tuExp = (int)((unitEax >> 16) & 0x0F);
                if (puExp < 0 || puExp > 20 || tuExp < 0 || tuExp > 20)
                {
                    SetStatus($"RAPL 단위 비정상(pu={puExp}, tu={tuExp})");
                    return;
                }

                double powerUnit = 1.0 / (1UL << puExp);
                double timeUnit = 1.0 / (1UL << tuExp);

                if (!Rdmsr(MsrPkgPowerLimit, out uint curEax, out uint curEdx))
                {
                    SetStatus("MSR 0x610 읽기 실패");
                    return;
                }

                if ((curEdx & 0x80000000u) != 0)
                {
                    SetStatus($"BIOS MSR 잠금(Locked) — 목표 PL1 {pl1}W / PL2 {pl2}W");
                    LogOnce($"MSR 0x610 잠금 상태: EDX=0x{curEdx:X8}");
                    return;
                }

                uint pl1Raw = (uint)Math.Clamp(Math.Round(pl1 / powerUnit), 1, 0x7FFF);
                uint pl2Raw = (uint)Math.Clamp(Math.Round(pl2 / powerUnit), 1, 0x7FFF);
                uint tauEncoded = EncodeRaplTimeWindow(tau, timeUnit) & 0x7Fu;

                uint newEax = (curEax & 0xFF000000u) | pl1Raw | (1u << 15) | (1u << 16) | (tauEncoded << 17);
                uint newEdx = (curEdx & 0xFFFE0000u) | pl2Raw | (1u << 15) | (1u << 16);

                bool wroteMsr = Wrmsr(MsrPkgPowerLimit, newEax, newEdx);
                bool wroteMmio = TryWriteMmioPowerLimit(pl1Raw, pl2Raw, tauEncoded);
                bool readBack = Rdmsr(MsrPkgPowerLimit, out uint verEax, out uint verEdx);
                _lastApplyUtc = DateTime.UtcNow;

                double readPl1 = (verEax & 0x7FFF) * powerUnit;
                double readPl2 = (verEdx & 0x7FFF) * powerUnit;

                if (TryReadMmioPowerLimit(out uint mmioVerEax, out uint mmioVerEdx))
                {
                    if ((mmioVerEax & (1u << 15)) != 0)
                    {
                        double mmioPl1 = (mmioVerEax & 0x7FFF) * powerUnit;
                        if (mmioPl1 > 0) readPl1 = Math.Min(readPl1, mmioPl1);
                    }
                    if ((mmioVerEdx & (1u << 15)) != 0)
                    {
                        double mmioPl2 = (mmioVerEdx & 0x7FFF) * powerUnit;
                        if (mmioPl2 > 0) readPl2 = Math.Min(readPl2, mmioPl2);
                    }
                }

                string tppTag = tppActive ? $" [TPP {maxTpp}W]" : "";

                if (wroteMsr && readBack)
                {
                    SetStatus($"PL1 {readPl1:0}W / PL2 {readPl2:0}W / {tau}s{tppTag}");
                    LogOnce($"RAPL 적용 완료: 목표={pl1}W/{pl2}W, 읽힘={readPl1:F1}W/{readPl2:F1}W, MMIO={wroteMmio}");
                }
                else
                {
                    SetStatus($"MSR 쓰기 실패(wrote={wroteMsr}, readBack={readBack})");
                    LogOnce($"MSR 실패: wrote={wroteMsr}, readBack={readBack}");
                }
            }
            catch (Exception ex)
            {
                SetStatus($"제어 예외: {ex.Message}");
                LogOnce($"ApplyPowerLimitValues 예외: {ex.Message}");
            }
        }
    }

    private static uint EncodeRaplTimeWindow(int targetSeconds, double timeUnitSeconds)
    {
        uint bestCode = 0;
        double bestDiff = double.MaxValue;

        for (uint y = 0; y < 32; y++)
        {
            for (uint z = 0; z < 4; z++)
            {
                double seconds = (1UL << (int)y) * (1.0 + z / 4.0) * timeUnitSeconds;
                double diff = Math.Abs(seconds - targetSeconds);
                if (diff < bestDiff)
                {
                    bestDiff = diff;
                    bestCode = (z << 5) | y;
                }
            }
        }

        return bestCode;
    }

    private static void SetStatus(string msg)
    {
        lock (Sync) { _statusMessage = msg; }
    }

    private static void LogOnce(string msg)
    {
        if (_lastLoggedSummary == msg) return;
        _lastLoggedSummary = msg;
        Debug.WriteLine($"[IntelCpuTuning] {msg}");
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
            File.AppendAllText(LogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {msg}{Environment.NewLine}");
        }
        catch { }
    }
}