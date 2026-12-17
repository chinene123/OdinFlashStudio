using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace OdinFlashStudio.Core
{
    public sealed class OtaReleaseInfo
    {
        public string CurrentVersionText { get; set; } = "1.0.0";
        public string LatestVersionText { get; set; } = "1.0.0";
        public bool IsUpdateAvailable { get; set; }
        public string ReleaseTitle { get; set; } = "";
        public string Changelog { get; set; } = "";
        public string DownloadUrl { get; set; } = "";
        public string AssetFileName { get; set; } = "";
        public long AssetSizeBytes { get; set; }
        public string Sha256Expected { get; set; } = "";
        public string HtmlReleaseUrl { get; set; } = "";
        public string PublishedAtText { get; set; } = "";
        public string SourceChannel { get; set; } = "GitHub Releases";
    }

    public sealed class OtaDownloadProgress
    {
        public long DownloadedBytes { get; set; }
        public long TotalBytes { get; set; }
        public int Percent { get; set; }
        public string StatusText { get; set; } = "";
    }

    /// <summary>
    /// Dịch vụ kiểm tra và cập nhật OTA trực tiếp từ GitHub Releases (kèm fallback qua raw ota-manifest.json không giới hạn rate-limit).
    /// Hỗ trợ tải gói .zip bản mới, kiểm tra toàn vẹn SHA-256, giải nén staging và tự tráo file thực thi + khởi động lại tự động.
    /// </summary>
    public sealed class OtaUpdaterService
    {
        public const string DefaultOwner = "chinene123";
        public const string DefaultRepo = "OdinFlashStudio";

        private static readonly HttpClient SharedHttp = CreateHttpClient();

        public string RepoOwner { get; set; } = DefaultOwner;
        public string RepoName { get; set; } = DefaultRepo;

        public string RepoHtmlUrl => $"https://github.com/{RepoOwner}/{RepoName}";

        public OtaUpdaterService()
        {
            TryLoadCustomConfig();
        }

        public static string GetCurrentVersionString()
        {
            Version? v = Assembly.GetExecutingAssembly().GetName().Version;
            if (v == null) return "1.0.0";
            return $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
        }

        private void TryLoadCustomConfig()
        {
            try
            {
                string cfgPath = Path.Combine(AppContext.BaseDirectory, "ota-config.json");
                if (!File.Exists(cfgPath)) return;
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(cfgPath));
                if (doc.RootElement.TryGetProperty("owner", out var o) && !string.IsNullOrWhiteSpace(o.GetString()))
                    RepoOwner = o.GetString()!.Trim();
                if (doc.RootElement.TryGetProperty("repo", out var r) && !string.IsNullOrWhiteSpace(r.GetString()))
                    RepoName = r.GetString()!.Trim();
            }
            catch
            {
            }
        }

        public async Task<OtaReleaseInfo> CheckForUpdateAsync(CancellationToken ct = default)
        {
            string currentStr = GetCurrentVersionString();
            Version currentVer = ParseNormalizedVersion(currentStr);

            // 1. Primary channel: GitHub Releases REST API
            try
            {
                string apiUrl = $"https://api.github.com/repos/{RepoOwner}/{RepoName}/releases/latest";
                using var req = new HttpRequestMessage(HttpMethod.Get, apiUrl);
                req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

                using HttpResponseMessage resp = await SharedHttp.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct);
                if (resp.IsSuccessStatusCode)
                {
                    string json = await resp.Content.ReadAsStringAsync(ct);
                    var parsed = ParseGitHubReleaseJson(json, currentStr, currentVer);
                    if (parsed != null)
                        return parsed;
                }
            }
            catch
            {
                // Fall through to raw manifest fallback
            }

            // 2. Fallback channel: raw.githubusercontent.com ota-manifest.json (No 60 req/hr API rate limit)
            string rawManifestUrl = $"https://raw.githubusercontent.com/{RepoOwner}/{RepoName}/main/ota-manifest.json?t={DateTimeOffset.UtcNow.ToUnixTimeSeconds()}";
            using HttpResponseMessage rawResp = await SharedHttp.GetAsync(rawManifestUrl, ct);
            rawResp.EnsureSuccessStatusCode();

            string manifestJson = await rawResp.Content.ReadAsStringAsync(ct);
            using JsonDocument doc = JsonDocument.Parse(manifestJson);
            JsonElement root = doc.RootElement;

            string latestTag = GetJsonString(root, "version", currentStr).TrimStart('v', 'V');
            Version latestVer = ParseNormalizedVersion(latestTag);

            return new OtaReleaseInfo
            {
                CurrentVersionText = currentStr,
                LatestVersionText = latestTag,
                IsUpdateAvailable = latestVer > currentVer,
                ReleaseTitle = GetJsonString(root, "title", $"OdinFlashStudio v{latestTag}"),
                Changelog = GetJsonString(root, "changelog", "Bản cập nhật OTA mới từ GitHub."),
                DownloadUrl = GetJsonString(root, "downloadUrl", ""),
                AssetFileName = "OdinFlashStudio-win-x64.zip",
                AssetSizeBytes = root.TryGetProperty("sizeBytes", out var szEl) && szEl.TryGetInt64(out long sz) ? sz : 0,
                Sha256Expected = GetJsonString(root, "sha256", ""),
                HtmlReleaseUrl = GetJsonString(root, "releasePageUrl", $"{RepoHtmlUrl}/releases"),
                PublishedAtText = GetJsonString(root, "publishedAt", ""),
                SourceChannel = "GitHub Raw OTA Manifest"
            };
        }

        private OtaReleaseInfo? ParseGitHubReleaseJson(string json, string currentStr, Version currentVer)
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;

            string rawTag = GetJsonString(root, "tag_name", "");
            if (string.IsNullOrWhiteSpace(rawTag))
                return null;

            string cleanLatest = rawTag.Trim().TrimStart('v', 'V');
            Version latestVer = ParseNormalizedVersion(cleanLatest);

            string downloadUrl = "";
            string assetName = "";
            long assetSize = 0;
            string sha256 = "";

            if (root.TryGetProperty("assets", out JsonElement assets) && assets.ValueKind == JsonValueKind.Array)
            {
                // Prefer .zip Windows x64 package
                foreach (JsonElement asset in assets.EnumerateArray())
                {
                    string name = GetJsonString(asset, "name", "");
                    string url = GetJsonString(asset, "browser_download_url", "");
                    if (string.IsNullOrWhiteSpace(url)) continue;

                    if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) || string.IsNullOrEmpty(downloadUrl))
                    {
                        assetName = name;
                        downloadUrl = url;
                        if (asset.TryGetProperty("size", out var szEl) && szEl.TryGetInt64(out long sz))
                            assetSize = sz;

                        // GitHub Releases API includes "digest": "sha256:<hex>" on modern releases
                        string digest = GetJsonString(asset, "digest", "");
                        if (digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase))
                            sha256 = digest["sha256:".Length..].Trim();

                        if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
                            break;
                    }
                }
            }

            string publishedRaw = GetJsonString(root, "published_at", "");
            string publishedDisplay = DateTimeOffset.TryParse(publishedRaw, out var dto)
                ? dto.ToLocalTime().ToString("yyyy-MM-dd HH:mm")
                : publishedRaw;

            return new OtaReleaseInfo
            {
                CurrentVersionText = currentStr,
                LatestVersionText = cleanLatest,
                IsUpdateAvailable = latestVer > currentVer,
                ReleaseTitle = GetJsonString(root, "name", $"OdinFlashStudio v{cleanLatest}"),
                Changelog = GetJsonString(root, "body", "Không có ghi chú chi tiết."),
                DownloadUrl = downloadUrl,
                AssetFileName = assetName,
                AssetSizeBytes = assetSize,
                Sha256Expected = sha256,
                HtmlReleaseUrl = GetJsonString(root, "html_url", $"{RepoHtmlUrl}/releases"),
                PublishedAtText = publishedDisplay,
                SourceChannel = "GitHub Releases API"
            };
        }

        public async Task DownloadAndStageSelfUpdateAsync(
            OtaReleaseInfo release,
            IProgress<OtaDownloadProgress> progress,
            CancellationToken ct)
        {
            if (string.IsNullOrWhiteSpace(release.DownloadUrl))
                throw new InvalidOperationException("Bản phát hành trên GitHub chưa đính kèm file gói cập nhật (.zip)!");

            string stageRoot = Path.Combine(
                Path.GetTempPath(),
                $"OdinFlashStudio_OTA_{DateTime.Now:yyyyMMddHHmmss}_{Guid.NewGuid():N}"[..42]);
            Directory.CreateDirectory(stageRoot);

            string zipPath = Path.Combine(stageRoot, "update_pkg.zip");
            string extractDir = Path.Combine(stageRoot, "payload");

            // 1. Download ZIP with streaming progress
            progress.Report(new OtaDownloadProgress
            {
                Percent = 0,
                StatusText = $"Đang kết nối GitHub CDN tải {release.AssetFileName}..."
            });

            using (HttpResponseMessage resp = await SharedHttp.GetAsync(release.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct))
            {
                resp.EnsureSuccessStatusCode();
                long totalBytes = resp.Content.Headers.ContentLength ?? release.AssetSizeBytes;

                await using Stream netStream = await resp.Content.ReadAsStreamAsync(ct);
                await using var fileStream = new FileStream(zipPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true);

                byte[] buffer = new byte[65536];
                long downloaded = 0;
                var sw = Stopwatch.StartNew();
                long lastReportMs = 0;

                while (true)
                {
                    int read = await netStream.ReadAsync(buffer, ct);
                    if (read <= 0) break;

                    await fileStream.WriteAsync(buffer.AsMemory(0, read), ct);
                    downloaded += read;

                    if (sw.ElapsedMilliseconds - lastReportMs >= 80 || downloaded == totalBytes)
                    {
                        lastReportMs = sw.ElapsedMilliseconds;
                        int pct = totalBytes > 0
                            ? Math.Clamp((int)Math.Round(downloaded * 100.0 / totalBytes), 0, 95)
                            : 50;
                        double mbDone = downloaded / (1024.0 * 1024.0);
                        double mbTotal = totalBytes > 0 ? totalBytes / (1024.0 * 1024.0) : mbDone;
                        double speedMbps = sw.Elapsed.TotalSeconds > 0.1 ? mbDone / sw.Elapsed.TotalSeconds : 0;

                        progress.Report(new OtaDownloadProgress
                        {
                            DownloadedBytes = downloaded,
                            TotalBytes = totalBytes,
                            Percent = pct,
                            StatusText = $"Đang tải gói OTA: {mbDone:F2} / {mbTotal:F2} MB ({speedMbps:F1} MB/s)..."
                        });
                    }
                }
            }

            // 2. Verify SHA-256 if available
            if (!string.IsNullOrWhiteSpace(release.Sha256Expected))
            {
                progress.Report(new OtaDownloadProgress { Percent = 96, StatusText = "Đang kiểm tra chữ ký toàn vẹn SHA-256..." });
                string actualHash = ComputeFileSha256(zipPath);
                if (!actualHash.Equals(release.Sha256Expected.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidDataException(
                        $"Mã băm SHA-256 không khớp!\nMong đợi: {release.Sha256Expected}\nThực tế: {actualHash}");
                }
            }

            // 3. Extract & locate new root containing OdinFlashStudio.exe
            progress.Report(new OtaDownloadProgress { Percent = 98, StatusText = "Đang giải nén bản cập nhật..." });
            ZipFile.ExtractToDirectory(zipPath, extractDir, overwriteFiles: true);

            string? sourcePayloadDir = FindPayloadRootWithExe(extractDir, "OdinFlashStudio.exe");
            if (sourcePayloadDir == null)
                throw new FileNotFoundException("Gói ZIP cập nhật không chứa file OdinFlashStudio.exe hợp lệ!");

            // 4. Write PowerShell hot-swap trampoline script & launch it detached
            progress.Report(new OtaDownloadProgress { Percent = 100, StatusText = "Đang áp dụng bản cập nhật và tự khởi động lại..." });

            string targetAppDir = AppContext.BaseDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string targetExePath = Path.Combine(targetAppDir, "OdinFlashStudio.exe");
            int currentPid = Environment.ProcessId;

            string psScriptPath = Path.Combine(stageRoot, "apply_ota.ps1");
            string psContent =
                "$ErrorActionPreference = 'SilentlyContinue'\r\n" +
                $"$targetPid = {currentPid}\r\n" +
                $"$srcDir = '{EscapePsSingleQuoted(sourcePayloadDir)}'\r\n" +
                $"$dstDir = '{EscapePsSingleQuoted(targetAppDir)}'\r\n" +
                $"$exePath = '{EscapePsSingleQuoted(targetExePath)}'\r\n" +
                $"$stageRoot = '{EscapePsSingleQuoted(stageRoot)}'\r\n" +
                "for ($i = 0; $i -lt 40; $i++) {\r\n" +
                "    if (-not (Get-Process -Id $targetPid -ErrorAction SilentlyContinue)) { break }\r\n" +
                "    Start-Sleep -Milliseconds 250\r\n" +
                "}\r\n" +
                "Start-Sleep -Milliseconds 350\r\n" +
                "for ($retry = 0; $retry -lt 8; $retry++) {\r\n" +
                "    $Error.Clear()\r\n" +
                "    Copy-Item -Path (Join-Path $srcDir '*') -Destination $dstDir -Recurse -Force -ErrorAction Continue\r\n" +
                "    if ($Error.Count -eq 0) { break }\r\n" +
                "    Start-Sleep -Milliseconds 500\r\n" +
                "}\r\n" +
                "Start-Process -FilePath $exePath -WorkingDirectory $dstDir\r\n" +
                "Start-Sleep -Seconds 2\r\n" +
                "Remove-Item -Path $stageRoot -Recurse -Force -ErrorAction SilentlyContinue\r\n";

            await File.WriteAllTextAsync(psScriptPath, psContent, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true), ct);

            var psi = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                Arguments = $"-NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File \"{psScriptPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                WorkingDirectory = Path.GetTempPath()
            };

            Process.Start(psi);
        }

        private static string? FindPayloadRootWithExe(string extractDir, string exeName)
        {
            if (File.Exists(Path.Combine(extractDir, exeName)))
                return extractDir;

            foreach (string sub in Directory.GetDirectories(extractDir, "*", SearchOption.AllDirectories))
            {
                if (File.Exists(Path.Combine(sub, exeName)))
                    return sub;
            }
            return null;
        }

        private static string ComputeFileSha256(string filePath)
        {
            using var sha = SHA256.Create();
            using var fs = File.OpenRead(filePath);
            byte[] hash = sha.ComputeHash(fs);
            return Convert.ToHexString(hash).ToLowerInvariant();
        }

        public static Version ParseNormalizedVersion(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return new Version(0, 0, 0, 0);

            string clean = raw.Trim().TrimStart('v', 'V');
            int dash = clean.IndexOf('-');
            if (dash > 0) clean = clean[..dash];

            string[] parts = clean.Split('.', StringSplitOptions.RemoveEmptyEntries);
            int major = parts.Length > 0 && int.TryParse(parts[0], out int m0) ? m0 : 0;
            int minor = parts.Length > 1 && int.TryParse(parts[1], out int m1) ? m1 : 0;
            int build = parts.Length > 2 && int.TryParse(parts[2], out int m2) ? m2 : 0;
            int rev = parts.Length > 3 && int.TryParse(parts[3], out int m3) ? m3 : 0;
            return new Version(major, minor, build, rev);
        }

        private static string GetJsonString(JsonElement el, string prop, string fallback)
        {
            if (el.TryGetProperty(prop, out JsonElement val) && val.ValueKind == JsonValueKind.String)
                return val.GetString() ?? fallback;
            return fallback;
        }

        private static string EscapePsSingleQuoted(string s) => s.Replace("'", "''");

        private static HttpClient CreateHttpClient()
        {
            var client = new HttpClient
            {
                Timeout = TimeSpan.FromMinutes(10)
            };
            client.DefaultRequestHeaders.UserAgent.ParseAdd("OdinFlashStudio-OTA-Updater/1.0");
            return client;
        }
    }
}
