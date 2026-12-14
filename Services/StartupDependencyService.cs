#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.ServiceProcess;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Win32;
using Microsoft.Web.WebView2.Core;

namespace OmenMax16.Services;

public sealed record DependencyCheckResult(
    bool WebView2Ready,
    bool WebAssetsReady,
    bool PlatformRuntimeReady,
    bool PawnIoReady,
    bool PresentMonReady,
    IReadOnlyList<string> MissingItems)
{
    public bool AllReady =>
        WebView2Ready &&
        WebAssetsReady &&
        PlatformRuntimeReady &&
        PawnIoReady &&
        PresentMonReady;
}

public sealed class StartupDependencyService
{
    private const string WebView2EvergreenInstallerUrl =
        "https://go.microsoft.com/fwlink/p/?LinkId=2124703";

    // 필요 시 실제 배포 릴리스 URL로 교체하세요.
    private const string PawnIoInstallerUrl =
        "https://github.com/namazso/PawnIO/releases/latest/download/PawnIO_setup.exe";

    // 직접 .exe 또는 .zip 배포 URL을 지정할 수 있습니다.
    private const string PresentMonDownloadUrl =
        "https://github.com/GameTechDev/PresentMon/releases/latest/download/PresentMon.zip";

    private static readonly IReadOnlyDictionary<string, string> WebAssetUrls =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["tailwind.js"] = "https://cdn.tailwindcss.com",
            ["react.production.min.js"] = "https://unpkg.com/react@18/umd/react.production.min.js",
            ["react-dom.production.min.js"] = "https://unpkg.com/react-dom@18/umd/react-dom.production.min.js"
        };

    private readonly HttpClient _httpClient;
    private readonly bool _isAmd;
    private readonly SemaphoreSlim _gate = new(1, 1);

    public StartupDependencyService(HttpClient httpClient, bool isAmd)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _isAmd = isAmd;
    }

    private string[] RequiredPlatformFiles => _isAmd
        ? ["ryzenadj.exe", "libryzenadj.dll", "inpoutx64.dll", "OmenMax16AmdBridge.dll"]
        : ["WinRing0x64.dll", "WinRing0x64.sys"];

    public static string GetPresentMonExePath(string baseDir) =>
        Path.Combine(baseDir, "Tools", "PresentMon", "PresentMon.exe");

    public async Task<DependencyCheckResult> CheckAsync(string baseDir, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        List<string> missing = [];

        // 1. WebView2 런타임 확인
        bool webView2Ready = false;
        try
        {
            string? version = await Task.Run(
                () => CoreWebView2Environment.GetAvailableBrowserVersionString(),
                ct);
            webView2Ready = !string.IsNullOrWhiteSpace(version);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            webView2Ready = false;
        }

        if (!webView2Ready)
            missing.Add("WebView2 런타임");

        // 2. 로컬 웹 에셋 확인
        string webDir = Path.Combine(baseDir, "Assets", "web");
        bool webAssetsReady = true;
        foreach (string fileName in WebAssetUrls.Keys)
        {
            string filePath = Path.Combine(webDir, fileName);
            if (!IsNonEmptyFile(filePath))
            {
                webAssetsReady = false;
                missing.Add($"웹 리소스({fileName})");
            }
        }

        // 3. 플랫폼 드라이버/런타임 확인
        bool runtimeReady = true;
        foreach (string fileName in RequiredPlatformFiles)
        {
            string filePath = Path.Combine(baseDir, fileName);
            if (!IsNonEmptyFile(filePath))
            {
                runtimeReady = false;
                missing.Add($"런타임({fileName})");
            }
        }

        // 4. PawnIO 확인
        bool pawnIoReady = IsPawnIoInstalled();
        if (!pawnIoReady)
            missing.Add("PawnIO");

        // 5. PresentMon 확인
        bool presentMonReady = IsNonEmptyFile(GetPresentMonExePath(baseDir))
            || IsNonEmptyFile(Path.Combine(baseDir, "PresentMon.exe"));
        if (!presentMonReady)
            missing.Add("PresentMon");

        return new DependencyCheckResult(
            webView2Ready,
            webAssetsReady,
            runtimeReady,
            pawnIoReady,
            presentMonReady,
            missing);
    }

    public async Task<DependencyCheckResult> EnsureAllReadyAsync(
        string baseDir,
        string? stagingDir,
        Action<string>? reportStatus,
        CancellationToken ct)
    {
        await _gate.WaitAsync(ct);
        try
        {
            void Notify(string message) => reportStatus?.Invoke(message);

            Notify("필수 구성요소(WebView2·웹 리소스·런타임·PawnIO·PresentMon)를 확인하는 중입니다...");
            var initial = await CheckAsync(baseDir, ct);
            if (initial.AllReady)
            {
                Notify("모든 필수 항목이 준비되었습니다. 앱을 시작합니다.");
                return initial;
            }

            Notify($"누락 항목 확인: {string.Join(", ", initial.MissingItems)} — 자동으로 준비를 진행합니다.");

            if (!initial.WebAssetsReady)
                await EnsureWebAssetsAsync(Path.Combine(baseDir, "Assets", "web"), Notify, ct);

            if (!initial.PlatformRuntimeReady && !string.IsNullOrWhiteSpace(stagingDir))
                EnsurePlatformRuntimeFiles(baseDir, stagingDir, Notify);

            if (!initial.PawnIoReady)
                await EnsurePawnIoInstalledAsync(stagingDir, Notify, ct);

            if (!initial.PresentMonReady)
                await EnsurePresentMonAsync(baseDir, stagingDir, Notify, ct);

            if (!initial.WebView2Ready)
                await InstallWebView2RuntimeAsync(Notify, ct);

            Notify("설치 및 준비 결과를 다시 확인하는 중입니다...");
            var verified = await CheckAsync(baseDir, ct);

            if (verified.AllReady)
            {
                Notify("모든 필수 항목 준비 완료 — 앱 구동을 시작합니다.");
            }
            else
            {
                Notify($"일부 항목 미확인({string.Join(", ", verified.MissingItems)}) — 현재 상태로 앱을 이어갑니다.");
            }

            return verified;
        }
        finally
        {
            _gate.Release();
        }
    }

    public static bool IsPawnIoInstalled()
    {
        try
        {
            using var sc = new ServiceController("PawnIO");
            _ = sc.Status;
            return true;
        }
        catch
        {
            // 서비스 미등록 시 레지스트리 및 파일 확인으로 진행
        }

        string[] uninstallRoots =
        [
            @"SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall",
            @"SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Uninstall"
        ];

        foreach (string root in uninstallRoots)
        {
            try
            {
                using RegistryKey? baseKey = Registry.LocalMachine.OpenSubKey(root);
                if (baseKey == null) continue;

                foreach (string subKeyName in baseKey.GetSubKeyNames())
                {
                    using RegistryKey? subKey = baseKey.OpenSubKey(subKeyName);
                    string? displayName = subKey?.GetValue("DisplayName") as string;
                    if (!string.IsNullOrWhiteSpace(displayName) &&
                        displayName.Contains("PawnIO", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
            catch
            {
                // 무시
            }
        }

        string[] fallbackPaths =
        [
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), "PawnIO", "PawnIO.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.System), "drivers", "PawnIO.sys")
        ];

        return fallbackPaths.Any(IsNonEmptyFile);
    }

    private async Task EnsurePawnIoInstalledAsync(string? stagingDir, Action<string> notify, CancellationToken ct)
    {
        string tempInstaller = Path.Combine(Path.GetTempPath(), "PawnIO_setup.exe");

        try
        {
            string? localCandidate = !string.IsNullOrWhiteSpace(stagingDir)
                ? FindCandidateFile(stagingDir, "PawnIO_setup.exe") ?? FindCandidateFile(stagingDir, "PawnIO.exe")
                : null;

            string installerToRun;
            if (localCandidate != null)
            {
                notify("로컬 파일에서 PawnIO 설치기를 찾았습니다. 자동 설치를 시작합니다...");
                installerToRun = localCandidate;
            }
            else
            {
                notify("PawnIO 설치기를 자동으로 내려받는 중입니다...");
                bool downloaded = await DownloadWithRetryAsync(PawnIoInstallerUrl, tempInstaller, notify, ct);
                if (!downloaded)
                {
                    notify("PawnIO 설치기 다운로드에 실패했습니다. 네트워크 연결을 확인해 주세요.");
                    return;
                }
                installerToRun = tempInstaller;
            }

            // 무인 설치 인자 순차 시도
            string[] silentArgs = ["/install /quiet /norestart", "/VERYSILENT /SUPPRESSMSGBOXES /NORESTART", "/S"];
            int exitCode = -1;

            foreach (string args in silentArgs)
            {
                ct.ThrowIfCancellationRequested();
                notify("PawnIO 드라이버를 설치하는 중입니다(관리자 승인 필요 시 허용해 주세요)...");

                var psi = new ProcessStartInfo
                {
                    FileName = installerToRun,
                    Arguments = args,
                    Verb = "runas",
                    UseShellExecute = true
                };

                try
                {
                    using var proc = Process.Start(psi);
                    if (proc != null)
                    {
                        await proc.WaitForExitAsync(ct);
                        exitCode = proc.ExitCode;
                        if (exitCode == 0 || exitCode == 3010)
                            break;
                    }
                }
                catch (System.ComponentModel.Win32Exception ex) when (ex.NativeErrorCode == 1223)
                {
                    notify("사용자 계정 컨트롤(UAC) 승인이 취소되어 PawnIO 설치를 건너뜁니다.");
                    return;
                }
            }

            if (exitCode == 3010)
                notify("PawnIO 설치가 완료되었습니다. 일부 기능은 PC 재부팅 후 완전히 적용될 수 있습니다.");
            else if (exitCode == 0)
                notify("PawnIO 설치가 완료되었습니다.");
            else
                notify($"PawnIO 설치 종료 코드: {exitCode}");
        }
        finally
        {
            TryDeleteFile(tempInstaller);
        }
    }

    private async Task EnsurePresentMonAsync(
        string baseDir,
        string? stagingDir,
        Action<string> notify,
        CancellationToken ct)
    {
        string targetDir = Path.Combine(baseDir, "Tools", "PresentMon");
        string targetExe = Path.Combine(targetDir, "PresentMon.exe");
        Directory.CreateDirectory(targetDir);

        // 1. stagingDir에 PresentMon.exe가 있으면 우선 복사
        if (!string.IsNullOrWhiteSpace(stagingDir))
        {
            string? localExe = FindCandidateFile(stagingDir, "PresentMon.exe");
            if (localExe != null)
            {
                notify("로컬에서 PresentMon을 찾아 자동으로 배치하는 중입니다...");
                CopyFileAtomically(localExe, targetExe);
                return;
            }
        }

        // 2. 다운로드(zip 또는 exe 자동 판별)
        string tempArchive = Path.Combine(Path.GetTempPath(), "PresentMon_package.download");
        string extractDir = Path.Combine(Path.GetTempPath(), "PresentMon_extract_" + Guid.NewGuid().ToString("N"));

        try
        {
            notify("PresentMon을 자동으로 내려받는 중입니다...");
            bool ok = await DownloadWithRetryAsync(PresentMonDownloadUrl, tempArchive, notify, ct);
            if (!ok)
            {
                notify("PresentMon 다운로드에 실패했습니다.");
                return;
            }

            if (IsZipFile(tempArchive))
            {
                notify("PresentMon 패키지를 압축 해제하고 배치하는 중입니다...");
                Directory.CreateDirectory(extractDir);
                ZipFile.ExtractToDirectory(tempArchive, extractDir, overwriteFiles: true);

                string? foundExe = FindCandidateFile(extractDir, "PresentMon.exe")
                    ?? Directory.EnumerateFiles(extractDir, "PresentMon*.exe", SearchOption.AllDirectories)
                        .FirstOrDefault(IsNonEmptyFile);

                if (foundExe != null)
                {
                    string? foundDir = Path.GetDirectoryName(foundExe);
                    if (!string.IsNullOrEmpty(foundDir))
                    {
                        foreach (string file in Directory.GetFiles(foundDir))
                        {
                            string dest = Path.Combine(targetDir, Path.GetFileName(file));
                            CopyFileAtomically(file, dest);
                        }
                    }
                    notify("PresentMon 자동 배치가 완료되었습니다.");
                }
                else
                {
                    notify("다운로드된 패키지에서 PresentMon 실행 파일을 찾지 못했습니다.");
                }
            }
            else
            {
                CopyFileAtomically(tempArchive, targetExe);
                notify("PresentMon 자동 배치가 완료되었습니다.");
            }
        }
        finally
        {
            TryDeleteFile(tempArchive);
            try
            {
                if (Directory.Exists(extractDir))
                    Directory.Delete(extractDir, recursive: true);
            }
            catch
            {
                // 무시
            }
        }
    }

    private async Task EnsureWebAssetsAsync(string webDir, Action<string> notify, CancellationToken ct)
    {
        Directory.CreateDirectory(webDir);

        foreach (var (fileName, url) in WebAssetUrls)
        {
            ct.ThrowIfCancellationRequested();
            string destPath = Path.Combine(webDir, fileName);
            if (IsNonEmptyFile(destPath))
                continue;

            notify($"웹 리소스 다운로드 중: {fileName}");
            bool downloaded = await DownloadWithRetryAsync(url, destPath, notify, ct);
            if (!downloaded)
                notify($"웹 리소스 준비 실패({fileName})");
        }
    }

    private void EnsurePlatformRuntimeFiles(string baseDir, string stagingDir, Action<string> notify)
    {
        foreach (string fileName in RequiredPlatformFiles)
        {
            string destPath = Path.Combine(baseDir, fileName);
            if (IsNonEmptyFile(destPath))
                continue;

            string? candidate = FindCandidateFile(stagingDir, fileName);
            if (candidate == null)
            {
                notify($"런타임 원본을 찾지 못했습니다: {fileName}");
                continue;
            }

            try
            {
                notify($"런타임 파일 복사 중: {fileName}");
                CopyFileAtomically(candidate, destPath);
            }
            catch (Exception ex)
            {
                notify($"런타임 파일 복사 실패({fileName}): {ex.Message}");
            }
        }
    }

    private async Task InstallWebView2RuntimeAsync(Action<string> notify, CancellationToken ct)
    {
        string tempInstaller = Path.Combine(Path.GetTempPath(), "MicrosoftEdgeWebview2Setup.exe");

        try
        {
            notify("WebView2 런타임 설치 파일을 내려받는 중입니다...");
            bool ok = await DownloadWithRetryAsync(WebView2EvergreenInstallerUrl, tempInstaller, notify, ct);
            if (!ok)
            {
                notify("WebView2 설치 파일 다운로드에 실패했습니다.");
                return;
            }

            notify("WebView2 런타임을 자동 설치하는 중입니다...");
            var psi = new ProcessStartInfo
            {
                FileName = tempInstaller,
                Arguments = "/silent /install",
                UseShellExecute = true
            };

            using var process = Process.Start(psi);
            if (process != null)
            {
                await process.WaitForExitAsync(ct);
                notify($"WebView2 설치 완료(코드: {process.ExitCode})");
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            notify($"WebView2 런타임 설치 중 오류: {ex.Message}");
        }
        finally
        {
            TryDeleteFile(tempInstaller);
        }
    }

    private async Task<bool> DownloadWithRetryAsync(
        string url,
        string destinationPath,
        Action<string> notify,
        CancellationToken ct,
        int maxAttempts = 2)
    {
        string? dir = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string tempPath = destinationPath + ".download";

        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            try
            {
                using var response = await _httpClient.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
                response.EnsureSuccessStatusCode();

                await using (var input = await response.Content.ReadAsStreamAsync(ct))
                await using (var output = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    await input.CopyToAsync(output, ct);
                }

                if (!IsNonEmptyFile(tempPath))
                    throw new InvalidDataException("내려받은 파일 크기가 0바이트입니다.");

                File.Move(tempPath, destinationPath, overwrite: true);
                return true;
            }
            catch (OperationCanceledException)
            {
                TryDeleteFile(tempPath);
                throw;
            }
            catch (Exception ex)
            {
                TryDeleteFile(tempPath);
                if (attempt < maxAttempts)
                {
                    notify($"다운로드 재시도 ({attempt}/{maxAttempts}): {ex.Message}");
                    await Task.Delay(1000 * attempt, ct);
                }
                else
                {
                    notify($"다운로드 실패: {ex.Message}");
                }
            }
        }

        return false;
    }

    private static void CopyFileAtomically(string sourcePath, string destPath)
    {
        string? dir = Path.GetDirectoryName(destPath);
        if (!string.IsNullOrEmpty(dir))
            Directory.CreateDirectory(dir);

        string tmpPath = destPath + ".tmp";
        File.Copy(sourcePath, tmpPath, overwrite: true);
        File.Move(tmpPath, destPath, overwrite: true);
    }

    private static bool IsZipFile(string path)
    {
        try
        {
            if (!IsNonEmptyFile(path)) return false;
            using var fs = File.OpenRead(path);
            return fs.ReadByte() == 'P' && fs.ReadByte() == 'K';
        }
        catch
        {
            return false;
        }
    }

    private static string? FindCandidateFile(string rootDir, string fileName)
    {
        if (!Directory.Exists(rootDir))
            return null;

        string directPath = Path.Combine(rootDir, fileName);
        if (IsNonEmptyFile(directPath))
            return directPath;

        try
        {
            return Directory.EnumerateFiles(rootDir, fileName, SearchOption.AllDirectories)
                .FirstOrDefault(IsNonEmptyFile);
        }
        catch
        {
            return null;
        }
    }

    private static bool IsNonEmptyFile(string path)
    {
        try
        {
            return File.Exists(path) && new FileInfo(path).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
        }
        catch
        {
            // 무시
        }
    }
}