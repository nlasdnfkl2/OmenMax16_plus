using System;
using System.Diagnostics;
using System.IO;

namespace OmenMax16.Services;

public static class TaskSchedulerService
{
    public const string DefaultTaskName = "OmenMax16_Plus_AutoStart";

    public static bool IsRegistered(string taskName = DefaultTaskName)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = $"/Query /TN \"{taskName}\"",
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return false;
            proc.WaitForExit(3000);
            return proc.ExitCode == 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool SetEnabled(bool enabled, out string message, string taskName = DefaultTaskName)
    {
        message = string.Empty;
        try
        {
            if (!enabled)
            {
                if (!IsRegistered(taskName))
                {
                    message = "작업 스케줄러 항목이 이미 해제되어 있습니다.";
                    return true;
                }

                var delPsi = new ProcessStartInfo
                {
                    FileName = "schtasks.exe",
                    Arguments = $"/Delete /TN \"{taskName}\" /F",
                    UseShellExecute = false,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    CreateNoWindow = true
                };
                using var delProc = Process.Start(delPsi);
                string err = delProc?.StandardError.ReadToEnd() ?? "";
                delProc?.WaitForExit(4000);

                if (delProc?.ExitCode == 0)
                {
                    message = "작업 스케줄러 자동 실행이 해제되었습니다.";
                    return true;
                }
                message = string.IsNullOrWhiteSpace(err) ? "작업 스케줄러 삭제 실패" : err.Trim();
                return false;
            }

            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath))
            {
                message = "실행 파일 경로를 확인할 수 없습니다.";
                return false;
            }

            string workingDir = Path.GetDirectoryName(exePath) ?? AppContext.BaseDirectory;
            // /RL HIGHEST: 관리자 권한 실행, /F: 기존 항목 덮어쓰기, /IT 생략 시 백그라운드/로그온 실행
            string args = $"/Create /TN \"{taskName}\" /TR \"\\\"{exePath}\\\"\" /SC ONLOGON /RL HIGHEST /F";

            var createPsi = new ProcessStartInfo
            {
                FileName = "schtasks.exe",
                Arguments = args,
                WorkingDirectory = workingDir,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true
            };
            using var createProc = Process.Start(createPsi);
            string stdErr = createProc?.StandardError.ReadToEnd() ?? "";
            createProc?.WaitForExit(4000);

            if (createProc?.ExitCode == 0)
            {
                message = "작업 스케줄러 자동 실행이 등록되었습니다.";
                return true;
            }
            message = string.IsNullOrWhiteSpace(stdErr) ? "작업 스케줄러 등록 실패" : stdErr.Trim();
            return false;
        }
        catch (Exception ex)
        {
            message = $"작업 스케줄러 오류: {ex.Message}";
            return false;
        }
    }
}