using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OmenMax16.Services
{
    public sealed record UpdateCheckResult(
        bool Success,
        bool HasUpdate,
        string CurrentVersion,
        string LatestVersion,
        string ReleaseTitle,
        string ReleaseNotes,
        string ReleasePageUrl,
        string? AssetDownloadUrl,
        string? AssetFileName,
        string? ErrorMessage = null
    );

    public sealed class GitHubUpdateService : IDisposable
    {
        private readonly HttpClient _httpClient;
        private readonly string _owner;
        private readonly string _repo;

        public GitHubUpdateService(string owner = "nlasdnfkl2", string repo = "OmenMax16_plus")
        {
            _owner = owner;
            _repo = repo;

            _httpClient = new HttpClient
            {
                Timeout = TimeSpan.FromSeconds(12)
            };

            var currentVer = GetCurrentVersionString();
            _httpClient.DefaultRequestHeaders.UserAgent.Add(
                new ProductInfoHeaderValue(_repo, currentVer));
            _httpClient.DefaultRequestHeaders.Accept.Add(
                new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        }

        public static string GetCurrentVersionString()
        {
            var asm = Assembly.GetExecutingAssembly();
            var infoVer = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(infoVer))
            {
                var plusIdx = infoVer.IndexOf('+');
                return (plusIdx >= 0 ? infoVer[..plusIdx] : infoVer).TrimStart('v', 'V');
            }

            var ver = asm.GetName().Version;
            return ver != null ? $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}" : "0.6.0";
        }

        public async Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken ct = default)
        {
            var currentStr = GetCurrentVersionString();
            var currentVer = ParseSemVer(currentStr);
            var apiUrl = $"https://api.github.com/repos/{_owner}/{_repo}/releases/latest";

            try
            {
                using var response = await _httpClient.GetAsync(apiUrl, ct).ConfigureAwait(false);
                if (!response.IsSuccessStatusCode)
                {
                    return new UpdateCheckResult(
                        Success: false,
                        HasUpdate: false,
                        CurrentVersion: currentStr,
                        LatestVersion: currentStr,
                        ReleaseTitle: string.Empty,
                        ReleaseNotes: string.Empty,
                        ReleasePageUrl: $"https://github.com/{_owner}/{_repo}/releases",
                        AssetDownloadUrl: null,
                        AssetFileName: null,
                        ErrorMessage: $"GitHub API 응답 오류 ({(int)response.StatusCode})"
                    );
                }

                await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var doc = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
                var root = doc.RootElement;

                var tagName = root.TryGetProperty("tag_name", out var tagEl) ? tagEl.GetString() ?? "" : "";
                var releaseName = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? tagName : tagName;
                var body = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? "" : "";
                var htmlUrl = root.TryGetProperty("html_url", out var urlEl)
                    ? urlEl.GetString() ?? $"https://github.com/{_owner}/{_repo}/releases"
                    : $"https://github.com/{_owner}/{_repo}/releases";

                string? assetUrl = null;
                string? assetName = null;

                if (root.TryGetProperty("assets", out var assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var asset in assetsEl.EnumerateArray())
                    {
                        var name = asset.TryGetProperty("name", out var aName) ? aName.GetString() : null;
                        var dl = asset.TryGetProperty("browser_download_url", out var aUrl) ? aUrl.GetString() : null;
                        if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(dl))
                            continue;

                        // 향후 자동 업데이트 시 .zip 또는 설치 파일(.exe/.msix)을 우선 선택
                        if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                            name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                        {
                            assetName = name;
                            assetUrl = dl;
                            break;
                        }
                    }
                }

                var latestClean = tagName.Trim().TrimStart('v', 'V');
                var latestVer = ParseSemVer(latestClean);
                var hasUpdate = latestVer > currentVer;

                return new UpdateCheckResult(
                    Success: true,
                    HasUpdate: hasUpdate,
                    CurrentVersion: currentStr,
                    LatestVersion: string.IsNullOrWhiteSpace(latestClean) ? currentStr : latestClean,
                    ReleaseTitle: releaseName,
                    ReleaseNotes: body,
                    ReleasePageUrl: htmlUrl,
                    AssetDownloadUrl: assetUrl,
                    AssetFileName: assetName
                );
            }
            catch (Exception ex)
            {
                return new UpdateCheckResult(
                    Success: false,
                    HasUpdate: false,
                    CurrentVersion: currentStr,
                    LatestVersion: currentStr,
                    ReleaseTitle: string.Empty,
                    ReleaseNotes: string.Empty,
                    ReleasePageUrl: $"https://github.com/{_owner}/{_repo}/releases",
                    AssetDownloadUrl: null,
                    AssetFileName: null,
                    ErrorMessage: ex.Message
                );
            }
        }

        public static void OpenReleasePage(string? url)
        {
            if (string.IsNullOrWhiteSpace(url)) return;
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }

        /// <summary>
        /// 향후 자동 업데이트 전환 시 사용할 에셋 다운로드 스테이징 메서드
        /// </summary>
        public async Task<string?> DownloadUpdatePackageAsync(
            UpdateCheckResult info,
            IProgress<double>? progress = null,
            CancellationToken ct = default)
        {
            if (string.IsNullOrWhiteSpace(info.AssetDownloadUrl))
                return null;

            var stagingDir = Path.Combine(Path.GetTempPath(), "OmenMax16_Update");
            Directory.CreateDirectory(stagingDir);

            var fileName = string.IsNullOrWhiteSpace(info.AssetFileName)
                ? $"OmenMax16_{info.LatestVersion}.zip"
                : info.AssetFileName;
            var destPath = Path.Combine(stagingDir, fileName);

            using var resp = await _httpClient.GetAsync(
                info.AssetDownloadUrl,
                HttpCompletionOption.ResponseHeadersRead,
                ct).ConfigureAwait(false);
            resp.EnsureSuccessStatusCode();

            var totalBytes = resp.Content.Headers.ContentLength ?? -1L;
            await using var src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using var dst = new FileStream(destPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, true);

            var buffer = new byte[81920];
            long totalRead = 0;
            int read;
            while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                totalRead += read;
                if (totalBytes > 0)
                    progress?.Report((double)totalRead / totalBytes);
            }

            return destPath;
        }

        private static Version ParseSemVer(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return new Version(0, 0, 0);

            var s = raw.Trim().TrimStart('v', 'V');
            var suffixIdx = s.IndexOfAny(new[] { '-', '+' });
            if (suffixIdx >= 0)
                s = s[..suffixIdx];

            // "0.6A" 같은 알파벳 접미사 제거 (예: "0.6A" -> "0.6")
            var numericPart = new string(s.TakeWhile(c => char.IsDigit(c) || c == '.').ToArray()).TrimEnd('.');
            var parts = numericPart.Split('.', StringSplitOptions.RemoveEmptyEntries);

            int major = parts.Length > 0 && int.TryParse(parts[0], out var m) ? m : 0;
            int minor = parts.Length > 1 && int.TryParse(parts[1], out var n) ? n : 0;
            int build = parts.Length > 2 && int.TryParse(parts[2], out var b) ? b : 0;
            return new Version(major, minor, build);
        }

        public void Dispose() => _httpClient.Dispose();
    }
}