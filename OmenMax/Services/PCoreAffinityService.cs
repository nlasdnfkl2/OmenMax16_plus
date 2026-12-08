#nullable enable
using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Linq;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

namespace OmenMax16.Services;

public enum CoreAssignmentMode
{
    All,
    PCoreOnly,
    ECoreOnly
}

public sealed record ProcessRuleEntry(string ProcessName, CoreAssignmentMode Mode);

public sealed record RunningProcessSnapshot(
    string Name,
    int Pid,
    int Count,
    string CoreType,
    string Mode);

/// <summary>
/// Intel(EfficiencyClass 기반 P-코어 / E-코어) 및 AMD Ryzen에서
/// P-E-P-E-P 교차 배치를 포함한 코어 토폴로지를 분석하고,
/// 프로세스/스레드 Affinity + 우선순위 클래스 + 상시 감시 루프로 강제 적용합니다.
/// </summary>
public sealed class PCoreAffinityService : IDisposable
{
    private const int RelationProcessorCore = 0;

    private const uint ProcessSetInformation = 0x0200;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint ThreadSetInformation = 0x0020;
    private const uint ThreadQueryInformation = 0x0040;

    private const uint NormalPriorityClass = 0x0020;
    private const uint IdlePriorityClass = 0x0040;
    private const uint HighPriorityClass = 0x0080;
    private const uint BelowNormalPriorityClass = 0x4000;
    private const uint AboveNormalPriorityClass = 0x8000;

    private const int ThreadPriorityLowest = -2;
    private const int ThreadPriorityNormal = 0;
    private const int ThreadPriorityAboveNormal = 1;

    private readonly object _sync = new();
    private readonly ulong _pCoreMask;
    private readonly ulong _eCoreMask;
    private readonly ulong _allMask;
    private readonly int _pCoreLogicalCount;
    private readonly int _eCoreLogicalCount;
    private readonly int _totalLogicalCount;
    private readonly string _topologyLabel;

    private Dictionary<string, ProcessRuleEntry> _rules = new(StringComparer.OrdinalIgnoreCase);
    private int _activeAppliedPidCount;
    private CancellationTokenSource? _watchdogCts;
    private Thread? _watchdogThread;
    private bool _disposed;

    public int PCoreCount => _pCoreLogicalCount;
    public int ECoreCount => _eCoreLogicalCount;
    public int TotalLogicalCores => _totalLogicalCount;
    public string TopologyLabel => _topologyLabel;
    public ulong PCoreMask => _pCoreMask;
    public ulong ECoreMask => _eCoreMask;
    public ulong AllCoreMask => _allMask;

    public int ActiveAppliedPids
    {
        get { lock (_sync) return _activeAppliedPidCount; }
    }

    public PCoreAffinityService(bool isAmdPlatform, IEnumerable<string>? initialProcesses = null)
        : this(
            isAmdPlatform,
            initialProcesses?.Select(p => new ProcessRuleEntry(p, CoreAssignmentMode.PCoreOnly)))
    {
    }

    public PCoreAffinityService(bool isAmdPlatform, IEnumerable<ProcessRuleEntry>? initialRules)
    {
        (_pCoreMask, _eCoreMask, _allMask, _pCoreLogicalCount, _eCoreLogicalCount, _totalLogicalCount, _topologyLabel) =
            DetectCoreTopology(isAmdPlatform);

        if (initialRules != null)
        {
            SetProcessRules(initialRules);
        }
    }

    public static string NormalizeProcessName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string trimmed = raw.Trim().Trim('"');

        int slashIdx = trimmed.LastIndexOfAny(new[] { '\\', '/' });
        if (slashIdx >= 0 && slashIdx + 1 < trimmed.Length)
        {
            trimmed = trimmed[(slashIdx + 1)..];
        }

        while (trimmed.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            trimmed = trimmed[..^4];
        }

        return trimmed.Trim();
    }

    public static string ToWireMode(CoreAssignmentMode mode) => mode switch
    {
        CoreAssignmentMode.PCoreOnly => "p",
        CoreAssignmentMode.ECoreOnly => "e",
        _ => "all"
    };

    public static CoreAssignmentMode ParseWireMode(string? raw)
    {
        return (raw ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            "p" or "pcore" or "p-core" or "p_only" => CoreAssignmentMode.PCoreOnly,
            "e" or "ecore" or "e-core" or "e_only" => CoreAssignmentMode.ECoreOnly,
            _ => CoreAssignmentMode.All
        };
    }

    public IReadOnlyList<ProcessRuleEntry> GetConfiguredRules()
    {
        lock (_sync)
        {
            return _rules.Values
                .Where(x => x.Mode != CoreAssignmentMode.All)
                .OrderBy(x => x.ProcessName, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public IReadOnlyList<string> GetConfiguredProcesses()
    {
        lock (_sync)
        {
            return _rules.Values
                .Where(x => x.Mode != CoreAssignmentMode.All)
                .Select(x => x.ProcessName + ".exe")
                .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    public void SetTargetProcesses(IEnumerable<string> processNames)
    {
        var entries = processNames.Select(n => new ProcessRuleEntry(n, CoreAssignmentMode.PCoreOnly));
        SetProcessRules(entries);
    }

    public void SetProcessRules(IEnumerable<ProcessRuleEntry> rules)
    {
        var next = new Dictionary<string, ProcessRuleEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var rule in rules)
        {
            string norm = NormalizeProcessName(rule.ProcessName);
            if (string.IsNullOrEmpty(norm)) continue;

            if (rule.Mode == CoreAssignmentMode.All)
            {
                next.Remove(norm);
            }
            else
            {
                next[norm] = new ProcessRuleEntry(norm, rule.Mode);
            }
        }

        List<string> removedProcesses;
        lock (_sync)
        {
            removedProcesses = _rules.Keys
                .Where(existing => !next.ContainsKey(existing))
                .ToList();
            _rules = next;
        }

        foreach (string removed in removedProcesses)
        {
            ApplyRuleToProcessName(removed, CoreAssignmentMode.All);
        }
    }

    /// <summary>
    /// 단일 프로세스에 대해 'p' / 'e' / 'all' 할당 모드를 설정하고 즉시 강제 반영합니다.
    /// </summary>
    public bool SetProcessMode(string? processName, string? wireMode)
    {
        string norm = NormalizeProcessName(processName);
        if (string.IsNullOrEmpty(norm)) return false;

        CoreAssignmentMode mode = ParseWireMode(wireMode);

        lock (_sync)
        {
            if (mode == CoreAssignmentMode.All)
                _rules.Remove(norm);
            else
                _rules[norm] = new ProcessRuleEntry(norm, mode);
        }

        ApplyRuleToProcessName(norm, mode);
        EnforceNow();
        return true;
    }

    /// <summary>
    /// 등록된 모든 규칙을 현재 실행 중인 프로세스 및 스레드에 강제 적용합니다.
    /// </summary>
    public void EnforceNow()
    {
        List<ProcessRuleEntry> snapshot;
        lock (_sync)
        {
            if (_rules.Count == 0)
            {
                _activeAppliedPidCount = 0;
                return;
            }
            snapshot = _rules.Values
                .Where(r => r.Mode != CoreAssignmentMode.All)
                .ToList();
        }

        int appliedCount = 0;
        foreach (var rule in snapshot)
        {
            appliedCount += ApplyRuleToProcessName(rule.ProcessName, rule.Mode);
        }

        lock (_sync)
        {
            _activeAppliedPidCount = appliedCount;
        }
    }

    /// <summary>
    /// 주기적으로 프로세스/스레드 Affinity 및 우선순위를 재강제하는 워치독을 시작합니다.
    /// </summary>
    public void StartWatchdog(int intervalMs = 750)
    {
        lock (_sync)
        {
            if (_disposed || _watchdogThread != null) return;
            _watchdogCts = new CancellationTokenSource();
            var token = _watchdogCts.Token;
            int delay = Math.Clamp(intervalMs, 200, 5000);

            _watchdogThread = new Thread(() =>
            {
                while (!token.IsCancellationRequested)
                {
                    try
                    {
                        EnforceNow();
                    }
                    catch
                    {
                        // 감시 루프 예외 무시
                    }

                    try
                    {
                        token.WaitHandle.WaitOne(delay);
                    }
                    catch
                    {
                        break;
                    }
                }
            })
            {
                Name = "PCoreAffinityWatchdog",
                IsBackground = true
            };
            _watchdogThread.Start();
        }
    }

    public void StopWatchdog()
    {
        CancellationTokenSource? cts;
        Thread? th;
        lock (_sync)
        {
            cts = _watchdogCts;
            th = _watchdogThread;
            _watchdogCts = null;
            _watchdogThread = null;
        }

        try { cts?.Cancel(); } catch { }
        try { th?.Join(500); } catch { }
        try { cts?.Dispose(); } catch { }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopWatchdog();
    }

    /// <summary>
    /// WebView2 모달에 전달할 실행 중 프로세스 목록 및 현재 코어 사용 유형(P / E / All)을 수집합니다.
    /// </summary>
    public List<RunningProcessSnapshot> GetRunningProcessSnapshots(int maxItems = 120)
    {
        Dictionary<string, ProcessRuleEntry> rulesCopy;
        lock (_sync)
        {
            rulesCopy = new Dictionary<string, ProcessRuleEntry>(_rules, StringComparer.OrdinalIgnoreCase);
        }

        var grouped = new Dictionary<string, (int Pid, int Count, string CoreType)>(StringComparer.OrdinalIgnoreCase);

        Process[] allProcs;
        try
        {
            allProcs = Process.GetProcesses();
        }
        catch
        {
            return new List<RunningProcessSnapshot>();
        }

        foreach (Process p in allProcs)
        {
            using (p)
            {
                string name;
                try
                {
                    if (p.HasExited) continue;
                    name = NormalizeProcessName(p.ProcessName);
                }
                catch
                {
                    continue;
                }

                if (string.IsNullOrEmpty(name)) continue;

                ulong mask = ReadEffectiveProcessMask(p);
                string coreCode = ClassifyMaskCoreType(mask);

                if (grouped.TryGetValue(name, out var existing))
                {
                    string mergedCore = MergeCoreTypes(existing.CoreType, coreCode);
                    grouped[name] = (existing.Pid, existing.Count + 1, mergedCore);
                }
                else
                {
                    int pid = 0;
                    try { pid = p.Id; } catch { }
                    grouped[name] = (pid, 1, coreCode);
                }
            }
        }

        var result = new List<RunningProcessSnapshot>();
        foreach (var kv in grouped)
        {
            string baseName = kv.Key;
            var info = kv.Value;
            CoreAssignmentMode mode = rulesCopy.TryGetValue(baseName, out var r)
                ? r.Mode
                : CoreAssignmentMode.All;

            result.Add(new RunningProcessSnapshot(
                Name: baseName + ".exe",
                Pid: info.Pid,
                Count: info.Count,
                CoreType: info.CoreType,
                Mode: ToWireMode(mode)));
        }

        return result
            .OrderBy(x => x.Mode == "all" ? 1 : 0)
            .ThenBy(x => x.Name, StringComparer.OrdinalIgnoreCase)
            .Take(Math.Max(10, maxItems))
            .ToList();
    }

    private static string MergeCoreTypes(string a, string b)
    {
        if (a == b) return a;
        if (a == "All" || b == "All") return "All";
        return "All";
    }

    private ulong ReadEffectiveProcessMask(Process p)
    {
        try
        {
            return unchecked((ulong)p.ProcessorAffinity.ToInt64()) & _allMask;
        }
        catch
        {
            return _allMask;
        }
    }

    private ulong ResolveMask(CoreAssignmentMode mode) => mode switch
    {
        CoreAssignmentMode.PCoreOnly => _pCoreMask != 0 ? _pCoreMask : _allMask,
        CoreAssignmentMode.ECoreOnly => _eCoreMask != 0 ? _eCoreMask : _allMask,
        _ => _allMask
    };

    private string ClassifyMaskCoreType(ulong currentMask)
    {
        ulong masked = currentMask & _allMask;
        if (masked == 0 || masked == _allMask)
            return "All";

        bool hasP = _pCoreMask != 0 && (masked & _pCoreMask) != 0;
        bool hasE = _eCoreMask != 0 && (masked & _eCoreMask) != 0 && _eCoreMask != _pCoreMask;

        if (hasP && hasE) return "All";
        if (hasP) return "P";
        if (hasE) return "E";
        return "All";
    }

    private int ApplyRuleToProcessName(string procBaseName, CoreAssignmentMode mode)
    {
        ulong targetMask = ResolveMask(mode);
        if (targetMask == 0) return 0;

        Process[] procs;
        try
        {
            procs = Process.GetProcessesByName(procBaseName);
        }
        catch
        {
            return 0;
        }

        int applied = 0;
        UIntPtr maskPtr = new UIntPtr(targetMask);
        long targetMaskLong = unchecked((long)targetMask);

        foreach (Process p in procs)
        {
            using (p)
            {
                try
                {
                    if (p.HasExited) continue;

                    // 1) Win32 핸들로 프로세스 Affinity 강제 설정
                    IntPtr hProc = OpenProcess(ProcessSetInformation | ProcessQueryLimitedInformation, false, (uint)p.Id);
                    bool setOk = false;
                    if (hProc != IntPtr.Zero)
                    {
                        try
                        {
                            setOk = SetProcessAffinityMask(hProc, maskPtr);
                            ApplyProcessPriority(hProc, mode);
                        }
                        finally
                        {
                            CloseHandle(hProc);
                        }
                    }

                    // 2) 폴백/보완으로 Managed ProcessorAffinity 설정
                    if (!setOk)
                    {
                        long currentMaskLong = unchecked((long)p.ProcessorAffinity.ToInt64());
                        if (currentMaskLong != targetMaskLong)
                        {
                            p.ProcessorAffinity = new IntPtr(targetMaskLong);
                        }
                    }

                    // 3) 기존/실행 중 스레드에도 Thread Affinity 및 Thread Priority 강제 적용
                    ApplyToProcessThreads(p, maskPtr, mode);

                    applied++;
                }
                catch
                {
                    // 보호/시스템 프로세스 접근 거부 무시
                }
            }
        }

        return applied;
    }

    private static void ApplyProcessPriority(IntPtr hProc, CoreAssignmentMode mode)
    {
        uint priorityClass = mode switch
        {
            CoreAssignmentMode.PCoreOnly => AboveNormalPriorityClass,
            CoreAssignmentMode.ECoreOnly => BelowNormalPriorityClass,
            _ => NormalPriorityClass
        };

        try
        {
            SetPriorityClass(hProc, priorityClass);
        }
        catch
        {
            // 권한 부족 시 무시
        }
    }

    private static void ApplyToProcessThreads(Process p, UIntPtr maskPtr, CoreAssignmentMode mode)
    {
        ProcessThreadCollection threads;
        try
        {
            threads = p.Threads;
        }
        catch
        {
            return;
        }

        int threadPrio = mode switch
        {
            CoreAssignmentMode.PCoreOnly => ThreadPriorityAboveNormal,
            CoreAssignmentMode.ECoreOnly => ThreadPriorityLowest,
            _ => ThreadPriorityNormal
        };

        foreach (ProcessThread pt in threads)
        {
            using (pt)
            {
                try
                {
                    IntPtr hThread = OpenThread(ThreadSetInformation | ThreadQueryInformation, false, (uint)pt.Id);
                    if (hThread == IntPtr.Zero) continue;

                    try
                    {
                        SetThreadAffinityMask(hThread, maskPtr);
                        SetThreadPriority(hThread, threadPrio);
                    }
                    finally
                    {
                        CloseHandle(hThread);
                    }
                }
                catch
                {
                    // 종료된 스레드 또는 접근 거부 무시
                }
            }
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetLogicalProcessorInformationEx(
        int relationshipType,
        IntPtr buffer,
        ref uint returnedLength);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(
        uint desiredAccess,
        bool inheritHandle,
        uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessAffinityMask(
        IntPtr hProcess,
        UIntPtr dwProcessAffinityMask);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetPriorityClass(
        IntPtr hProcess,
        uint dwPriorityClass);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenThread(
        uint desiredAccess,
        bool inheritHandle,
        uint threadId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern UIntPtr SetThreadAffinityMask(
        IntPtr hThread,
        UIntPtr dwThreadAffinityMask);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetThreadPriority(
        IntPtr hThread,
        int nPriority);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    /// <summary>
    /// P-E-P-E-P처럼 물리 코어가 교차 배치되거나 여러 EfficiencyClass가 존재하더라도
    /// 각 논리 코어의 비트 마스크를 정확히 수집해 P 마스크와 E 마스크를 분리합니다.
    /// </summary>
    private static (
        ulong PCoreMask,
        ulong ECoreMask,
        ulong AllMask,
        int PCoreThreads,
        int ECoreThreads,
        int TotalThreads,
        string Label) DetectCoreTopology(bool isAmd)
    {
        int totalLogical = Math.Clamp(Environment.ProcessorCount, 1, 64);
        ulong allMask = totalLogical >= 64 ? ulong.MaxValue : ((1UL << totalLogical) - 1UL);

        try
        {
            uint len = 0;
            GetLogicalProcessorInformationEx(RelationProcessorCore, IntPtr.Zero, ref len);
            if (len == 0)
            {
                return (allMask, allMask, allMask, totalLogical, 0, totalLogical,
                    isAmd ? "AMD Ryzen 전체 고성능 코어" : "전체 논리 코어");
            }

            IntPtr buf = Marshal.AllocHGlobal((int)len);
            try
            {
                if (!GetLogicalProcessorInformationEx(RelationProcessorCore, buf, ref len))
                {
                    return (allMask, allMask, allMask, totalLogical, 0, totalLogical,
                        isAmd ? "AMD Ryzen 전체 고성능 코어" : "전체 논리 코어");
                }

                // SYSTEM_LOGICAL_PROCESSOR_INFORMATION_EX (Relationship = RelationProcessorCore):
                // +0: Relationship (4 bytes)
                // +4: Size (4 bytes)
                // +8: Flags (1 byte)
                // +9: EfficiencyClass (1 byte)
                // +10..+29: Reserved (20 bytes)
                // +30: GroupCount (2 bytes, WORD)
                // +32: GroupMask[0] -> Mask (8 bytes, KAFFINITY) at +32, Group (2 bytes) at +40
                var cores = new List<(byte EffClass, ulong Mask, ushort Group)>();
                int offset = 0;
                while (offset + 42 <= len)
                {
                    IntPtr ptr = IntPtr.Add(buf, offset);
                    int relationship = Marshal.ReadInt32(ptr, 0);
                    int size = Marshal.ReadInt32(ptr, 4);
                    if (size <= 0 || offset + size > len) break;

                    if (relationship == RelationProcessorCore && size >= 42)
                    {
                        byte effClass = Marshal.ReadByte(ptr, 9);
                        ushort groupCount = unchecked((ushort)Marshal.ReadInt16(ptr, 30));
                        for (int g = 0; g < groupCount; g++)
                        {
                            int entryOffset = 32 + g * 12; // KAFFINITY(8) + Group(2) + Reserved(2)
                            if (entryOffset + 10 <= size)
                            {
                                ulong mask = unchecked((ulong)Marshal.ReadInt64(ptr, entryOffset)) & allMask;
                                ushort group = unchecked((ushort)Marshal.ReadInt16(ptr, entryOffset + 8));
                                if (mask != 0)
                                {
                                    cores.Add((effClass, mask, group));
                                }
                            }
                        }
                    }
                    offset += size;
                }

                if (cores.Count == 0)
                {
                    return (allMask, allMask, allMask, totalLogical, 0, totalLogical,
                        isAmd ? "AMD Ryzen 전체 고성능 코어" : "전체 논리 코어");
                }

                var distinctClasses = cores
                    .Select(c => c.EffClass)
                    .Distinct()
                    .OrderByDescending(x => x)
                    .ToList();

                if (distinctClasses.Count >= 2)
                {
                    byte highestPerfClass = distinctClasses[0];
                    byte lowestPerfClass = distinctClasses[^1];

                    ulong pMask = 0;
                    ulong eMask = 0;

                    foreach (var c in cores)
                    {
                        // 교차 배치(P-E-P-E-P)에서도 각 코어의 비트 마스크를 비트 OR로 누적
                        if (c.EffClass == highestPerfClass)
                        {
                            pMask |= c.Mask;
                        }
                        else if (c.EffClass == lowestPerfClass)
                        {
                            eMask |= c.Mask;
                        }
                        else
                        {
                            // 중간 EfficiencyClass가 존재하는 경우 E-코어 풀에 포함해 P-코어와 분리
                            eMask |= c.Mask;
                        }
                    }

                    // 만일의 중복 비트 제거 (배타적 분리)
                    eMask &= ~pMask;

                    if (pMask != 0 && eMask != 0)
                    {
                        int pThreads = BitOperations.PopCount(pMask);
                        int eThreads = BitOperations.PopCount(eMask);
                        string label = isAmd
                            ? "AMD Zen 성능 코어(P) / 효율 코어(E) 교차 마스크"
                            : "Intel P/E 교차 배치 코어 마스크";
                        return (pMask, eMask, allMask, pThreads, eThreads, totalLogical, label);
                    }
                }

                return (
                    allMask,
                    allMask,
                    allMask,
                    totalLogical,
                    0,
                    totalLogical,
                    isAmd ? "AMD Ryzen 단일 코어 아키텍처 (전체 코어 활성)" : "균질 코어 아키텍처 (전체 코어 활성)"
                );
            }
            finally
            {
                Marshal.FreeHGlobal(buf);
            }
        }
        catch (Win32Exception)
        {
            return (allMask, allMask, allMask, totalLogical, 0, totalLogical, "전체 논리 코어 폴백");
        }
        catch
        {
            return (allMask, allMask, allMask, totalLogical, 0, totalLogical, "전체 논리 코어 폴백");
        }
    }
}