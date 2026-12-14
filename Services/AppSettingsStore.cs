#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace OmenMax16.Services;

public sealed class ProcessAffinityRule
{
    public string ProcessName { get; set; } = string.Empty;

    /// <summary>
    /// "p" (P코어만 할당), "e" (E코어만 할당), "all" (전체 코어)
    /// </summary>
    public string Mode { get; set; } = "p";
}

/// <summary>
/// HP OMEN MAX 16 하드웨어 모델(Intel / AMD + RTX 50 시리즈)별 전력 제한 및 초기/코어 설정 저장소.
/// </summary>
public sealed class AppSettings
{
    // 하위 호환용 기본 상수
    public const int MinCpuWatts = 15;
    public const int MaxCpuWatts = 171;
    public const int DefaultPl1Watts = 85;
    public const int DefaultPl2Watts = 125;
    public const int DefaultTauSeconds = 32;
    public const int DefaultTppCpuWatts = 80;

    // AMD Ryzen (RyzenAdj) 기준 상수
    public const int MinAmdWatts = 5;
    public const int MaxAmdWatts = 100;
    public const int DefaultAmdStapmWatts = 45;
    public const int DefaultAmdFastWatts = 55;
    public const int DefaultAmdSlowWatts = 45;
    public const int MinAmdUvOffset = -40;
    public const int MaxAmdUvOffset = 0;

    // ── 통합 CPU 튜닝 설정 (Intel: PL1/PL2/Tau, AMD: STAPM·Slow/Fast) ──
    public int CpuPl1Watts { get; set; } = DefaultPl1Watts;
    public int CpuPl2Watts { get; set; } = DefaultPl2Watts;
    public int CpuTauSeconds { get; set; } = DefaultTauSeconds;

    public bool Tpp250AutoBalance { get; set; } = true;
    public int TppCpuSimultaneousWatts { get; set; } = DefaultTppCpuWatts;

    // ── AMD 전용 보조 설정 ───────────────────────────────────────────
    public int AmdUvOffset { get; set; } = 0;
    public int AmdStapmWatts { get; set; } = DefaultAmdStapmWatts;
    public int AmdFastWatts { get; set; } = DefaultAmdFastWatts;
    public int AmdSlowWatts { get; set; } = DefaultAmdSlowWatts;

    // ── 공통 GPU / P-코어 / 초기 설정 / 자동 실행 / 세션 설정 ────
    public int GpuClockCapMhz { get; set; } = 0;
    public bool GpuCtgpEnabled { get; set; } = true;
    public bool GpuDynamicBoostEnabled { get; set; } = true;

    public List<string> PcoreProcessNames { get; set; } = new();
    public List<ProcessAffinityRule> ProcessAffinityRules { get; set; } = new();
    public bool InitialSetupCompleted { get; set; }
    public string InitialPresetName { get; set; } = "균형 게임";
    public bool AutoStartTaskScheduler { get; set; }

    public bool SessionActive { get; set; }
    public DateTime LastActiveUtc { get; set; } = DateTime.MinValue;

    public AppSettings()
    {
        ResetTuning();
    }

    public bool HasCustomCpuTuning
    {
        get
        {
            var cpu = HardwarePlatformDetector.Current.CpuProfile;
            if (HardwarePlatformDetector.Current.IsAmd)
            {
                return AmdUvOffset != 0 ||
                       CpuPl1Watts != cpu.DefaultPl1Watts ||
                       CpuPl2Watts != cpu.DefaultPl2Watts;
            }

            return CpuPl1Watts != cpu.DefaultPl1Watts ||
                   CpuPl2Watts != cpu.DefaultPl2Watts ||
                   CpuTauSeconds != cpu.DefaultTauSeconds;
        }
    }

    public void ResetTuning()
    {
        var platform = HardwarePlatformDetector.Current;
        var cpu = platform.CpuProfile;

        CpuPl1Watts = cpu.DefaultPl1Watts;
        CpuPl2Watts = cpu.DefaultPl2Watts;
        CpuTauSeconds = cpu.DefaultTauSeconds;
        Tpp250AutoBalance = true;
        TppCpuSimultaneousWatts = cpu.DefaultTppCpuWatts;

        AmdUvOffset = 0;
        AmdStapmWatts = platform.IsAmd ? cpu.DefaultPl1Watts : DefaultAmdStapmWatts;
        AmdSlowWatts = platform.IsAmd ? cpu.DefaultPl1Watts : DefaultAmdSlowWatts;
        AmdFastWatts = platform.IsAmd ? cpu.DefaultPl2Watts : DefaultAmdFastWatts;

        GpuClockCapMhz = 0;
        GpuCtgpEnabled = true;
        GpuDynamicBoostEnabled = true;
    }

    public void Normalize()
    {
        var platform = HardwarePlatformDetector.Current;
        var cpu = platform.CpuProfile;

        CpuPl1Watts = Math.Clamp(CpuPl1Watts, cpu.MinWatts, cpu.MaxPl1Watts);
        CpuPl2Watts = Math.Clamp(CpuPl2Watts, cpu.MinWatts, cpu.MaxPl2Watts);
        if (CpuPl2Watts < CpuPl1Watts) CpuPl2Watts = CpuPl1Watts;

        CpuTauSeconds = Math.Clamp(CpuTauSeconds, 1, 56);
        TppCpuSimultaneousWatts = Math.Clamp(
            TppCpuSimultaneousWatts,
            cpu.TppCpuMinWatts,
            platform.EffectiveTppCpuMaxWatts);

        AmdUvOffset = Math.Clamp(AmdUvOffset, MinAmdUvOffset, MaxAmdUvOffset);

        if (platform.IsAmd)
        {
            AmdStapmWatts = CpuPl1Watts;
            AmdSlowWatts = CpuPl1Watts;
            AmdFastWatts = CpuPl2Watts;
        }
        else
        {
            AmdStapmWatts = Math.Clamp(AmdStapmWatts, MinAmdWatts, MaxAmdWatts);
            AmdFastWatts = Math.Clamp(AmdFastWatts, MinAmdWatts, MaxAmdWatts);
            AmdSlowWatts = Math.Clamp(AmdSlowWatts, MinAmdWatts, MaxAmdWatts);
        }

        if (GpuClockCapMhz != 0) GpuClockCapMhz = Math.Clamp(GpuClockCapMhz, 1200, 2800);

        SyncAffinityRulesAndLegacyList();

        if (string.IsNullOrWhiteSpace(InitialPresetName))
            InitialPresetName = "균형 게임";
    }

    /// <summary>
    /// ProcessAffinityRules와 레거시 PcoreProcessNames를 서로 동기화합니다.
    /// </summary>
    public void SyncAffinityRulesAndLegacyList()
    {
        PcoreProcessNames ??= new List<string>();
        ProcessAffinityRules ??= new List<ProcessAffinityRule>();

        var merged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

        foreach (var r in ProcessAffinityRules)
        {
            if (r is null) continue;
            string norm = NormalizeExeName(r.ProcessName);
            if (string.IsNullOrEmpty(norm)) continue;
            string mode = NormalizeMode(r.Mode);
            if (mode == "all")
                merged.Remove(norm);
            else
                merged[norm] = mode;
        }

        foreach (var legacy in PcoreProcessNames)
        {
            string norm = NormalizeExeName(legacy);
            if (string.IsNullOrEmpty(norm)) continue;
            if (!merged.ContainsKey(norm))
                merged[norm] = "p";
        }

        ProcessAffinityRules = merged
            .OrderBy(k => k.Key, StringComparer.OrdinalIgnoreCase)
            .Select(k => new ProcessAffinityRule { ProcessName = k.Key, Mode = k.Value })
            .ToList();

        PcoreProcessNames = merged
            .Where(k => k.Value == "p")
            .Select(k => k.Key)
            .OrderBy(x => x, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public void UpsertProcessAffinityRule(string? processName, string? mode)
    {
        string norm = NormalizeExeName(processName);
        if (string.IsNullOrEmpty(norm)) return;

        string normMode = NormalizeMode(mode);
        ProcessAffinityRules ??= new List<ProcessAffinityRule>();
        PcoreProcessNames ??= new List<string>();

        ProcessAffinityRules.RemoveAll(x => x is null || string.Equals(NormalizeExeName(x.ProcessName), norm, StringComparison.OrdinalIgnoreCase));
        PcoreProcessNames.RemoveAll(x => string.Equals(NormalizeExeName(x), norm, StringComparison.OrdinalIgnoreCase));

        if (normMode != "all")
        {
            ProcessAffinityRules.Add(new ProcessAffinityRule
            {
                ProcessName = norm,
                Mode = normMode
            });
        }

        SyncAffinityRulesAndLegacyList();
    }

    public List<ProcessRuleEntry> ToServiceRules()
    {
        SyncAffinityRulesAndLegacyList();
        return ProcessAffinityRules
            .Select(r => new ProcessRuleEntry(r.ProcessName, PCoreAffinityService.ParseWireMode(r.Mode)))
            .ToList();
    }

    public void ApplyFromServiceRules(IEnumerable<ProcessRuleEntry>? rules)
    {
        // 레거시 리스트가 삭제된 규칙을 다시 복원하지 않도록 먼저 비움
        PcoreProcessNames = new List<string>();

        ProcessAffinityRules = (rules ?? Enumerable.Empty<ProcessRuleEntry>())
            .Where(r => r is not null && r.Mode != CoreAssignmentMode.All)
            .Select(r => new ProcessAffinityRule
            {
                ProcessName = NormalizeExeName(r.ProcessName),
                Mode = PCoreAffinityService.ToWireMode(r.Mode)
            })
            .Where(r => !string.IsNullOrEmpty(r.ProcessName))
            .ToList();

        SyncAffinityRulesAndLegacyList();
    }

    public static string NormalizeExeName(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;
        string s = raw.Trim().Trim('"');
        while (s.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
            s = s[..^4];
        s = s.Trim();
        return string.IsNullOrEmpty(s) ? string.Empty : s + ".exe";
    }

    public static string NormalizeMode(string? mode) => (mode ?? string.Empty).Trim().ToLowerInvariant() switch
    {
        "p" or "pcore" or "p-core" or "p_only" => "p",
        "e" or "ecore" or "e-core" or "e_only" => "e",
        _ => "all"
    };
}

public static class AppSettingsStore
{
    private static readonly object Sync = new();
    private static readonly string Dir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OmenMax16");
    private static readonly string FilePath = Path.Combine(Dir, "settings.json");
    private static readonly string BackupPath = Path.Combine(Dir, "settings.bak.json");
    private static readonly string LogPath = Path.Combine(Dir, "settings.log");
    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true
    };

    public static AppSettings Load()
    {
        lock (Sync)
        {
            AppSettings? loaded = TryLoadFromFile(FilePath);
            if (loaded is not null)
            {
                loaded.Normalize();
                return loaded;
            }

            AppSettings? backup = TryLoadFromFile(BackupPath);
            if (backup is not null)
            {
                Log("기본 settings.json 읽기 실패로 백업(settings.bak.json)에서 복구합니다.");
                backup.Normalize();
                Save(backup);
                return backup;
            }

            var fresh = new AppSettings();
            fresh.Normalize();
            return fresh;
        }
    }

    private static AppSettings? TryLoadFromFile(string path)
    {
        try
        {
            if (!File.Exists(path)) return null;
            string json = File.ReadAllText(path);
            if (string.IsNullOrWhiteSpace(json)) return null;
            return JsonSerializer.Deserialize<AppSettings>(json, Options);
        }
        catch (Exception ex)
        {
            Log($"설정 읽기 실패 ({Path.GetFileName(path)}): {ex.Message}");
            return null;
        }
    }

    public static void Save(AppSettings s)
    {
        lock (Sync)
        {
            try
            {
                s.Normalize();
                Directory.CreateDirectory(Dir);
                string serialized = JsonSerializer.Serialize(s, Options);
                string temp = FilePath + ".tmp";
                File.WriteAllText(temp, serialized);
                File.Move(temp, FilePath, true);

                try
                {
                    File.WriteAllText(BackupPath, serialized);
                }
                catch { }
            }
            catch (Exception ex)
            {
                Log($"설정 저장 실패: {ex.Message}");
            }
        }
    }

    public static void Log(string msg)
    {
        Debug.WriteLine($"[Settings] {msg}");
        try
        {
            Directory.CreateDirectory(Dir);
            File.AppendAllText(LogPath, $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {msg}{Environment.NewLine}");
        }
        catch { }
    }
}