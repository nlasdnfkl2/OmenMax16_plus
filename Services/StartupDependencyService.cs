#nullable enable
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.Web.WebView2.Core;

namespace OmenMax16.Services;

public sealed record DependencyCheckResult(
    bool WebView2Ready,
    bool WebAssetsReady,
    bool PlatformRuntimeReady,
    IReadOnlyList<string> MissingItems)
{
    public bool AllReady => WebView2Ready && WebAssetsReady && PlatformRuntimeReady;
}

public sealed class StartupDependencyService
{
    private const string WebView2EvergreenInstallerUrl = "https://go.microsoft.com/fwlink/p/?LinkId=2124703";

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

        return new DependencyCheckResult(webView2Ready, webAssetsReady, runtimeReady, missing);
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

            Notify("필수 항목(WebView2·웹 리소스·런타임)을 확인하는 중입니다...");
            var initial = await CheckAsync(baseDir, ct);
            if (initial.AllReady)
            {
                Notify("모든 필수 항목이 이미 준비되었습니다. 앱을 시작합니다.");
                return initial;
            }

            Notify($"누락 항목 확인됨: {string.Join(", ", initial.MissingItems)} — 자동 설치/준비를 시작합니다.");

            if (!initial.WebAssetsReady)
                await EnsureWebAssetsAsync(Path.Combine(baseDir, "Assets", "web"), Notify, ct);

            if (!initial.PlatformRuntimeReady && !string.IsNullOrWhiteSpace(stagingDir))
                EnsurePlatformRuntimeFiles(baseDir, stagingDir, Notify);

            if (!initial.WebView2Ready)
                await InstallWebView2RuntimeAsync(Notify, ct);

            Notify("설치 및 반입 결과를 재확인하는 중입니다...");
            var verified = await CheckAsync(baseDir, ct);

            if (verified.AllReady)
            {
                Notify("모든 항목 확인 및 준비 완료 — 앱 구동을 시작합니다.");
            }
            else
            {
                Notify($"일부 항목 미확인({string.Join(", ", verified.MissingItems)}) — 현재 상태로 앱 구동을 이어갑니다.");
            }

            return verified;
        }
        finally
        {
            _gate.Release();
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
                notify($"웹 리소스 준비 실패({fileName}) — 온라인 연결 또는 로컬 파일 배치를 확인해 주세요.");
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
                notify($"런타임 원본을 찾지 못했습니다: {fileName} (경로: {stagingDir})");
                continue;
            }

            try
            {
                notify($"런타임 파일 복사 중: {fileName}");
                string tmpPath = destPath + ".tmp";
                File.Copy(candidate, tmpPath, overwrite: true);
                File.Move(tmpPath, destPath, overwrite: true);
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
            notify("Microsoft Edge WebView2 런타임 설치 파일을 내려받는 중입니다...");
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
                notify($"WebView2 설치 프로세스 종료(코드: {process.ExitCode})");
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
            try
            {
                if (File.Exists(tempInstaller))
                    File.Delete(tempInstaller);
            }
            catch
            {
                // 임시 파일 정리 실패는 무시
            }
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