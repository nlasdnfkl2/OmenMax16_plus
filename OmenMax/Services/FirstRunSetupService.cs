#nullable enable
using System;
using System.IO;

namespace OmenMax16.Services;

/// <summary>
/// 앱 최초 실행 시(설정 파일 미존재 또는 초기 마법사 미완료) 초기 하드웨어/전력 설정 모달 진입 여부를 판별합니다.
/// </summary>
public static class FirstRunSetupService
{
    private static string SettingsDirectory =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "OmenMax16");

    private static string SetupMarkerFile =>
        Path.Combine(SettingsDirectory, "initial-setup.done");

    public static bool IsSetupRequired()
    {
        try
        {
            return !File.Exists(SetupMarkerFile);
        }
        catch
        {
            return false;
        }
    }

    public static void MarkSetupCompleted(string presetName)
    {
        try
        {
            Directory.CreateDirectory(SettingsDirectory);
            File.WriteAllText(
                SetupMarkerFile,
                $"completed_utc={DateTime.UtcNow:O}{Environment.NewLine}preset={presetName}{Environment.NewLine}");
        }
        catch
        {
        }
    }
}