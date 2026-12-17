using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net.Http;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace WpfApp1
{
    internal sealed class OnlineUpdateManifest
    {
        public string Version { get; set; } = "";
        public string DownloadUrl { get; set; } = "";
        public string Sha256 { get; set; } = "";
        public long Size { get; set; }
        public string Notes { get; set; } = "";
        public string PublishedAt { get; set; } = "";
    }

    internal sealed class OnlineUpdateCheckResult
    {
        public bool Succeeded { get; init; }
        public bool HasUpdate { get; init; }
        public string? ErrorMessage { get; init; }
        public string? SourceUrl { get; init; }
        public OnlineUpdateManifest? Manifest { get; init; }
        public Version? LatestVersion { get; init; }
    }

    internal sealed class OnlineUpdateDownloadProgress
    {
        public double Percent { get; init; }
        public long ReceivedBytes { get; init; }
        public long? TotalBytes { get; init; }
        public int SourceIndex { get; init; }
        public int SourceCount { get; init; }
    }

    internal sealed class OnlineUpdateDownloadResult
    {
        public string FilePath { get; init; } = "";
        public string SourceUrl { get; init; } = "";
    }

    internal sealed class PreparedOnlineUpdate
    {
        public string StageRoot { get; init; } = "";
        public string ScriptPath { get; init; } = "";
        public string BackupDir { get; init; } = "";
        public string LogPath { get; init; } = "";
    }

    /// <summary>
    /// 绿色版在线更新：通过 GitHub Releases 的 latest.json 和发布包更新。
    /// 清单与下载都优先尝试免费 GitHub 镜像前缀，最后回退到 GitHub 直连。
    /// </summary>
    internal static class OnlineUpdateService
    {
        public const string RepositoryOwner = "luanmuc";
        public const string RepositoryName = "VioletToolBox";
        public const string ExecutableFileName = "紫罗兰工具箱.exe";

        private const string ExpectedReleasePrefix =
            "https://github.com/" + RepositoryOwner + "/" + RepositoryName + "/releases/download/";

        public const string LatestManifestUrl =
            "https://github.com/" + RepositoryOwner + "/" + RepositoryName + "/releases/latest/download/latest.json";

        private static readonly string[] DefaultMirrorPrefixes =
        {
            "https://gh-proxy.org/",
            "https://ghproxy.net/",
            "https://ghfast.top/",
            "https://gh.llkk.cc/",
            "https://hub.gitmirror.com/",
            "https://github.moeyy.xyz/"
        };

        private static readonly JsonSerializerOptions ManifestJsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true
        };

        private const string UserAgentValue = "VioletToolBox-Updater";

        public static Version CurrentVersion
        {
            get
            {
                Version? version = Assembly.GetExecutingAssembly().GetName().Version;
                return NormalizeVersion(version ?? new Version(0, 0, 0, 0));
            }
        }

        public static string CurrentVersionDisplay => FormatVersion(CurrentVersion);

        public static string UpdateMirrorsConfigPath =>
            Path.Combine(PortablePaths.DataRoot, "update-mirrors.txt");

        public static async Task<OnlineUpdateCheckResult> CheckForUpdatesAsync(CancellationToken cancellationToken = default)
        {
            using HttpClient client = CreateHttpClient(TimeSpan.FromSeconds(20));
            using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            List<string> candidates = BuildCandidateUrls(LatestManifestUrl);

            var tasks = candidates
                .Select(async url =>
                {
                    OnlineUpdateManifest? manifest = await TryFetchManifestAsync(client, url, linkedCts.Token).ConfigureAwait(false);
                    return (Url: url, Manifest: manifest);
                })
                .ToList();

            OnlineUpdateManifest? foundManifest = null;
            string? foundUrl = null;

            while (tasks.Count > 0)
            {
                Task<(string Url, OnlineUpdateManifest? Manifest)> completed = await Task.WhenAny(tasks).ConfigureAwait(false);
                tasks.Remove(completed);
                (string url, OnlineUpdateManifest? manifest) = await completed.ConfigureAwait(false);
                if (manifest != null)
                {
                    foundManifest = manifest;
                    foundUrl = url;
                    linkedCts.Cancel();
                    break;
                }
            }

            cancellationToken.ThrowIfCancellationRequested();

            if (foundManifest == null)
            {
                return new OnlineUpdateCheckResult
                {
                    Succeeded = false,
                    ErrorMessage = "无法获取更新清单，请检查网络或稍后重试"
                };
            }

            if (!TryParseVersion(foundManifest.Version, out Version? latestVersion) || latestVersion == null)
            {
                return new OnlineUpdateCheckResult
                {
                    Succeeded = false,
                    ErrorMessage = "更新清单中的版本号格式无效"
                };
            }

            if (!IsValidReleaseUrl(foundManifest.DownloadUrl))
            {
                return new OnlineUpdateCheckResult
                {
                    Succeeded = false,
                    ErrorMessage = "更新清单中的下载地址不是本仓库的 Release 资源"
                };
            }

            if (!IsValidSha256(foundManifest.Sha256))
            {
                return new OnlineUpdateCheckResult
                {
                    Succeeded = false,
                    ErrorMessage = "更新清单缺少有效的 SHA256 校验值"
                };
            }

            bool hasUpdate = latestVersion > CurrentVersion;
            return new OnlineUpdateCheckResult
            {
                Succeeded = true,
                HasUpdate = hasUpdate,
                Manifest = foundManifest,
                LatestVersion = latestVersion,
                SourceUrl = foundUrl
            };
        }

        public static async Task<OnlineUpdateDownloadResult> DownloadUpdateAsync(
            OnlineUpdateManifest manifest,
            IProgress<OnlineUpdateDownloadProgress>? progress = null,
            CancellationToken cancellationToken = default)
        {
            if (!TryParseVersion(manifest.Version, out Version? latestVersion) || latestVersion == null)
            {
                throw new InvalidDataException("更新版本号无效");
            }

            if (!IsValidReleaseUrl(manifest.DownloadUrl))
            {
                throw new InvalidDataException("更新下载地址无效");
            }

            if (!IsValidSha256(manifest.Sha256))
            {
                throw new InvalidDataException("更新 SHA256 校验值无效");
            }

            string updatesDir = PortablePaths.EnsureDirectory(Path.Combine(PortablePaths.DataRoot, "updates"));
            string versionText = $"{latestVersion.Major}.{latestVersion.Minor}.{latestVersion.Build}.{latestVersion.Revision}";
            string finalPath = Path.Combine(updatesDir, $"VioletToolBox-update-v{versionText}.zip");
            string partPath = finalPath + ".part";

            if (File.Exists(finalPath) && await VerifyDownloadedPackageAsync(finalPath, manifest, cancellationToken).ConfigureAwait(false))
            {
                return new OnlineUpdateDownloadResult
                {
                    FilePath = finalPath,
                    SourceUrl = "cache"
                };
            }

            CleanupOldUpdateFiles(updatesDir, finalPath);
            if (File.Exists(partPath))
            {
                File.Delete(partPath);
            }

            List<string> candidates = BuildCandidateUrls(manifest.DownloadUrl);
            Exception? lastError = null;

            using HttpClient client = CreateHttpClient(Timeout.InfiniteTimeSpan);

            for (int index = 0; index < candidates.Count; index++)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string url = candidates[index];

                try
                {
                    if (File.Exists(partPath))
                    {
                        File.Delete(partPath);
                    }

                    using var headerCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                    headerCts.CancelAfter(TimeSpan.FromSeconds(20));

                    using var request = new HttpRequestMessage(HttpMethod.Get, url);
                    request.Headers.TryAddWithoutValidation("User-Agent", UserAgentValue);

                    using HttpResponseMessage response = await client
                        .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, headerCts.Token)
                        .ConfigureAwait(false);

                    if (!response.IsSuccessStatusCode)
                    {
                        throw new HttpRequestException($"HTTP {(int)response.StatusCode}");
                    }

                    long? contentLength = response.Content.Headers.ContentLength;
                    if (contentLength.HasValue && manifest.Size > 0 && contentLength.Value != manifest.Size)
                    {
                        throw new InvalidDataException("服务器返回的文件大小与更新清单不一致");
                    }

                    long totalBytes = manifest.Size > 0 ? manifest.Size : (contentLength ?? 0);
                    long receivedBytes = 0;
                    long lastReportTick = Environment.TickCount64;

                    progress?.Report(new OnlineUpdateDownloadProgress
                    {
                        Percent = 0,
                        ReceivedBytes = 0,
                        TotalBytes = totalBytes > 0 ? totalBytes : null,
                        SourceIndex = index + 1,
                        SourceCount = candidates.Count
                    });

                    await using (Stream httpStream = await response.Content.ReadAsStreamAsync(headerCts.Token).ConfigureAwait(false))
                    await using (var fileStream = new FileStream(partPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                    {
                        byte[] buffer = new byte[81920];

                        while (true)
                        {
                            int read = await httpStream.ReadAsync(buffer.AsMemory(0, buffer.Length), cancellationToken).ConfigureAwait(false);
                            if (read <= 0)
                            {
                                break;
                            }

                            await fileStream.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                            receivedBytes += read;

                            if (Environment.TickCount64 - lastReportTick >= 200)
                            {
                                lastReportTick = Environment.TickCount64;
                                double percent = totalBytes > 0
                                    ? Math.Clamp(receivedBytes * 100.0 / totalBytes, 0, 100)
                                    : 0;
                                progress?.Report(new OnlineUpdateDownloadProgress
                                {
                                    Percent = percent,
                                    ReceivedBytes = receivedBytes,
                                    TotalBytes = totalBytes > 0 ? totalBytes : null,
                                    SourceIndex = index + 1,
                                    SourceCount = candidates.Count
                                });
                            }
                        }
                    }

                    if (manifest.Size > 0 && receivedBytes != manifest.Size)
                    {
                        throw new InvalidDataException("下载文件大小与更新清单不一致");
                    }

                    if (!await VerifyDownloadedPackageAsync(partPath, manifest, cancellationToken).ConfigureAwait(false))
                    {
                        throw new InvalidDataException("下载文件 SHA256 或压缩包结构校验失败");
                    }

                    progress?.Report(new OnlineUpdateDownloadProgress
                    {
                        Percent = 100,
                        ReceivedBytes = receivedBytes,
                        TotalBytes = totalBytes > 0 ? totalBytes : null,
                        SourceIndex = index + 1,
                        SourceCount = candidates.Count
                    });

                    File.Move(partPath, finalPath, true);
                    return new OnlineUpdateDownloadResult
                    {
                        FilePath = finalPath,
                        SourceUrl = url
                    };
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !cancellationToken.IsCancellationRequested)
                {
                    lastError = ex;
                    try
                    {
                        if (File.Exists(partPath))
                        {
                            File.Delete(partPath);
                        }
                    }
                    catch
                    {
                    }
                }
            }

            throw new InvalidOperationException(
                "所有下载线路均失败，请稍后重试，或在 Data\\update-mirrors.txt 中填写可用的镜像前缀。",
                lastError);
        }

        public static PreparedOnlineUpdate PrepareUpdateInstall(OnlineUpdateManifest manifest, string zipPath)
        {
            if (!TryParseVersion(manifest.Version, out _))
            {
                throw new InvalidDataException("更新版本号无效");
            }

            if (!File.Exists(zipPath))
            {
                throw new FileNotFoundException("找不到已下载的更新包", zipPath);
            }

            string updatesDir = PortablePaths.EnsureDirectory(Path.Combine(PortablePaths.DataRoot, "updates"));
            string stagingDir = Path.Combine(updatesDir, "staging");

            if (Directory.Exists(stagingDir))
            {
                Directory.Delete(stagingDir, true);
            }

            Directory.CreateDirectory(stagingDir);
            ZipFile.ExtractToDirectory(zipPath, stagingDir, true);

            string? stageRoot = FindStagedRoot(stagingDir);
            if (string.IsNullOrWhiteSpace(stageRoot))
            {
                throw new InvalidDataException($"更新包中找不到 {ExecutableFileName}，无法安装");
            }

            string installRoot = Path.TrimEndingDirectorySeparator(PortablePaths.Root);
            if (!File.Exists(Path.Combine(installRoot, ExecutableFileName)))
            {
                throw new InvalidOperationException("当前程序目录结构不完整，无法自动更新");
            }

            string backupDir = Path.Combine(PortablePaths.BackupRoot, "update", "previous");
            if (Directory.Exists(backupDir))
            {
                Directory.Delete(backupDir, true);
            }
            Directory.CreateDirectory(backupDir);

            string scriptPath = Path.Combine(updatesDir, "apply-update.ps1");
            string logPath = Path.Combine(updatesDir, "update.log");

            try
            {
                File.WriteAllText(scriptPath, ApplyUpdateScript, Encoding.ASCII);
                return new PreparedOnlineUpdate
                {
                    StageRoot = stageRoot,
                    ScriptPath = scriptPath,
                    BackupDir = backupDir,
                    LogPath = logPath
                };
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new InvalidOperationException("当前程序目录不可写，请把绿色版放到可写目录后再更新。", ex);
            }
            catch (IOException ex)
            {
                throw new InvalidOperationException("写入更新脚本失败：" + ex.Message, ex);
            }
        }

        public static void StartUpdateInstaller(PreparedOnlineUpdate prepared)
        {
            string installRoot = Path.TrimEndingDirectorySeparator(PortablePaths.Root);
            string exePath = Path.Combine(installRoot, ExecutableFileName);

            var startInfo = new ProcessStartInfo
            {
                FileName = "powershell.exe",
                UseShellExecute = false,
                CreateNoWindow = true,
                WindowStyle = ProcessWindowStyle.Hidden,
                WorkingDirectory = Path.GetDirectoryName(prepared.ScriptPath) ?? PortablePaths.DataRoot
            };

            startInfo.ArgumentList.Add("-NoProfile");
            startInfo.ArgumentList.Add("-ExecutionPolicy");
            startInfo.ArgumentList.Add("Bypass");
            startInfo.ArgumentList.Add("-File");
            startInfo.ArgumentList.Add(prepared.ScriptPath);
            startInfo.ArgumentList.Add("-ParentPid");
            startInfo.ArgumentList.Add(Environment.ProcessId.ToString());
            startInfo.ArgumentList.Add("-InstallDir");
            startInfo.ArgumentList.Add(installRoot);
            startInfo.ArgumentList.Add("-StageDir");
            startInfo.ArgumentList.Add(prepared.StageRoot);
            startInfo.ArgumentList.Add("-BackupDir");
            startInfo.ArgumentList.Add(prepared.BackupDir);
            startInfo.ArgumentList.Add("-ExePath");
            startInfo.ArgumentList.Add(exePath);
            startInfo.ArgumentList.Add("-LogPath");
            startInfo.ArgumentList.Add(prepared.LogPath);

            Process.Start(startInfo);
        }

        public static string FormatVersion(Version version)
        {
            Version normalized = NormalizeVersion(version);
            if (normalized.Revision > 0)
            {
                return $"{normalized.Major}.{normalized.Minor}.{normalized.Build}.{normalized.Revision}";
            }

            return $"{normalized.Major}.{normalized.Minor}.{normalized.Build}";
        }

        private static HttpClient CreateHttpClient(TimeSpan timeout)
        {
            return new HttpClient
            {
                Timeout = timeout
            };
        }

        private static List<string> BuildCandidateUrls(string directUrl)
        {
            var candidates = new List<string>();

            foreach (string rawPrefix in GetMirrorPrefixes())
            {
                string prefix = rawPrefix.Trim();
                if (string.IsNullOrWhiteSpace(prefix))
                {
                    continue;
                }

                if (!prefix.StartsWith("http://", StringComparison.OrdinalIgnoreCase) &&
                    !prefix.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!prefix.EndsWith("/", StringComparison.Ordinal))
                {
                    prefix += "/";
                }

                candidates.Add(prefix + directUrl);
            }

            candidates.Add(directUrl);
            return candidates.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        }

        private static IEnumerable<string> GetMirrorPrefixes()
        {
            var prefixes = new List<string>();
            try
            {
                string configPath = UpdateMirrorsConfigPath;
                if (File.Exists(configPath))
                {
                    foreach (string line in File.ReadAllLines(configPath))
                    {
                        string trimmed = line.Trim();
                        if (trimmed.Length > 0 && !trimmed.StartsWith("#", StringComparison.Ordinal))
                        {
                            prefixes.Add(trimmed);
                        }
                    }
                }
            }
            catch
            {
            }

            prefixes.AddRange(DefaultMirrorPrefixes);
            return prefixes;
        }

        private static async Task<OnlineUpdateManifest?> TryFetchManifestAsync(
            HttpClient client,
            string url,
            CancellationToken cancellationToken)
        {
            try
            {
                using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeoutCts.CancelAfter(TimeSpan.FromSeconds(10));

                using var request = new HttpRequestMessage(HttpMethod.Get, url);
                request.Headers.TryAddWithoutValidation("User-Agent", UserAgentValue);
                request.Headers.TryAddWithoutValidation("Accept", "application/json");

                using HttpResponseMessage response = await client
                    .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                    .ConfigureAwait(false);

                if (!response.IsSuccessStatusCode)
                {
                    return null;
                }

                string text = await response.Content.ReadAsStringAsync(timeoutCts.Token).ConfigureAwait(false);
                if (string.IsNullOrWhiteSpace(text) || text.Length > 262144)
                {
                    return null;
                }

                OnlineUpdateManifest? manifest = JsonSerializer.Deserialize<OnlineUpdateManifest>(text, ManifestJsonOptions);
                if (manifest == null)
                {
                    return null;
                }

                if (string.IsNullOrWhiteSpace(manifest.Version) ||
                    string.IsNullOrWhiteSpace(manifest.DownloadUrl) ||
                    string.IsNullOrWhiteSpace(manifest.Sha256))
                {
                    return null;
                }

                return manifest;
            }
            catch
            {
                return null;
            }
        }

        private static async Task<bool> VerifyDownloadedPackageAsync(
            string path,
            OnlineUpdateManifest manifest,
            CancellationToken cancellationToken)
        {
            try
            {
                var fileInfo = new FileInfo(path);
                if (!fileInfo.Exists)
                {
                    return false;
                }

                if (manifest.Size > 0 && fileInfo.Length != manifest.Size)
                {
                    return false;
                }

                await using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true))
                {
                    using SHA256 sha256 = SHA256.Create();
                    byte[] hash = await sha256.ComputeHashAsync(stream, cancellationToken).ConfigureAwait(false);
                    string actualHash = Convert.ToHexString(hash);
                    if (!actualHash.Equals(manifest.Sha256.Trim(), StringComparison.OrdinalIgnoreCase))
                    {
                        return false;
                    }
                }

                using ZipArchive archive = ZipFile.OpenRead(path);
                return archive.Entries.Any(entry =>
                    entry.FullName.Equals(ExecutableFileName, StringComparison.OrdinalIgnoreCase) ||
                    entry.FullName.EndsWith("/" + ExecutableFileName, StringComparison.OrdinalIgnoreCase));
            }
            catch
            {
                return false;
            }
        }

        private static void CleanupOldUpdateFiles(string updatesDir, string keepPath)
        {
            try
            {
                foreach (string file in Directory.EnumerateFiles(updatesDir))
                {
                    string fileName = Path.GetFileName(file);
                    if (fileName.Equals(Path.GetFileName(keepPath), StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    if ((fileName.StartsWith("VioletToolBox-update-", StringComparison.OrdinalIgnoreCase) &&
                         fileName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) ||
                        fileName.EndsWith(".part", StringComparison.OrdinalIgnoreCase))
                    {
                        File.Delete(file);
                    }
                }
            }
            catch
            {
            }
        }

        private static string? FindStagedRoot(string stagingDir)
        {
            string directExe = Path.Combine(stagingDir, ExecutableFileName);
            if (File.Exists(directExe))
            {
                return stagingDir;
            }

            string[] exeFiles = Directory.GetFiles(stagingDir, ExecutableFileName, SearchOption.AllDirectories);
            if (exeFiles.Length == 0)
            {
                return null;
            }

            return Path.GetDirectoryName(exeFiles
                .OrderBy(path => path.Length)
                .First()) ?? null;
        }

        private static bool IsValidReleaseUrl(string? url)
        {
            if (string.IsNullOrWhiteSpace(url))
            {
                return false;
            }

            if (!Uri.TryCreate(url.Trim(), UriKind.Absolute, out Uri? uri))
            {
                return false;
            }

            return uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
                   uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase) &&
                   url.Trim().StartsWith(ExpectedReleasePrefix, StringComparison.OrdinalIgnoreCase);
        }

        private static bool IsValidSha256(string? value)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                return false;
            }

            string trimmed = value.Trim();
            if (trimmed.Length != 64)
            {
                return false;
            }

            foreach (char c in trimmed)
            {
                bool isHex = (c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F');
                if (!isHex)
                {
                    return false;
                }
            }

            return true;
        }

        private static bool TryParseVersion(string? text, out Version? version)
        {
            version = null;
            if (string.IsNullOrWhiteSpace(text))
            {
                return false;
            }

            string cleaned = text.Trim();
            if (cleaned.StartsWith("v", StringComparison.OrdinalIgnoreCase))
            {
                cleaned = cleaned.Substring(1);
            }

            int suffixIndex = cleaned.IndexOfAny(new[] { '-', '+', ' ' });
            if (suffixIndex >= 0)
            {
                cleaned = cleaned.Substring(0, suffixIndex);
            }

            string[] parts = cleaned.Split('.', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || parts.Length > 4)
            {
                return false;
            }

            int[] numbers = new int[4];
            for (int i = 0; i < parts.Length; i++)
            {
                if (!int.TryParse(parts[i], out int value) || value < 0)
                {
                    return false;
                }
                numbers[i] = value;
            }

            version = new Version(numbers[0], numbers[1], numbers[2], numbers[3]);
            return true;
        }

        private static Version NormalizeVersion(Version version)
        {
            int build = version.Build >= 0 ? version.Build : 0;
            int revision = version.Revision >= 0 ? version.Revision : 0;
            return new Version(version.Major, version.Minor, build, revision);
        }

        // 英文日志与脚本内容避免 Windows PowerShell 5.1 的编码问题。
        private const string ApplyUpdateScript = """
param(
    [Parameter(Mandatory=$true)][int]$ParentPid,
    [Parameter(Mandatory=$true)][string]$InstallDir,
    [Parameter(Mandatory=$true)][string]$StageDir,
    [Parameter(Mandatory=$true)][string]$BackupDir,
    [Parameter(Mandatory=$true)][string]$ExePath,
    [Parameter(Mandatory=$true)][string]$LogPath
)

$ErrorActionPreference = 'Stop'
$ExcludeNames = @('Data', 'tmp', 'bak', 'output', 'qc_cache', 'port_trace.txt')

function Write-UpdateLog([string]$Message) {
    try {
        $logDir = Split-Path -Parent $LogPath
        if (-not (Test-Path -LiteralPath $logDir)) {
            New-Item -ItemType Directory -Force -Path $logDir | Out-Null
        }
        Add-Content -LiteralPath $LogPath -Value ("[{0}] {1}" -f (Get-Date -Format 'yyyy-MM-dd HH:mm:ss'), $Message) -Encoding UTF8
    } catch {
    }
}

function Copy-Tree([string]$Source, [string]$Destination) {
    if (Test-Path -LiteralPath $Source -PathType Container) {
        if (-not (Test-Path -LiteralPath $Destination)) {
            New-Item -ItemType Directory -Force -Path $Destination | Out-Null
        }
        Get-ChildItem -LiteralPath $Source -Force | ForEach-Object {
            Copy-Tree -Source $_.FullName -Destination (Join-Path $Destination $_.Name)
        }
    } else {
        Copy-Item -LiteralPath $Source -Destination $Destination -Force
    }
}

try {
    Write-UpdateLog "Waiting for parent process $ParentPid to exit"
    $deadline = (Get-Date).AddSeconds(90)
    while (Get-Process -Id $ParentPid -ErrorAction SilentlyContinue) {
        if ((Get-Date) -gt $deadline) {
            throw "Timed out waiting for parent process to exit"
        }
        Start-Sleep -Milliseconds 300
    }
    Start-Sleep -Milliseconds 800

    if (-not (Test-Path -LiteralPath $StageDir -PathType Container)) {
        throw "Staging directory not found: $StageDir"
    }

    if (Test-Path -LiteralPath $BackupDir) {
        Remove-Item -LiteralPath $BackupDir -Recurse -Force
    }
    New-Item -ItemType Directory -Force -Path $BackupDir | Out-Null

    Write-UpdateLog "Backing up current program files"
    Get-ChildItem -LiteralPath $InstallDir -Force | Where-Object { $ExcludeNames -notcontains $_.Name } | ForEach-Object {
        Copy-Tree -Source $_.FullName -Destination (Join-Path $BackupDir $_.Name)
    }

    Write-UpdateLog "Applying new version files"
    Get-ChildItem -LiteralPath $StageDir -Force | Where-Object { $ExcludeNames -notcontains $_.Name } | ForEach-Object {
        Copy-Tree -Source $_.FullName -Destination (Join-Path $InstallDir $_.Name)
    }

    if (-not (Test-Path -LiteralPath $ExePath -PathType Leaf)) {
        throw "Executable not found after applying update: $ExePath"
    }

    Write-UpdateLog "Update applied successfully; starting new version"
    Start-Process -FilePath $ExePath -WorkingDirectory $InstallDir
    Write-UpdateLog "Success"
} catch {
    Write-UpdateLog ("Update failed: " + $_.Exception.Message)
    try {
        if (Test-Path -LiteralPath $BackupDir) {
            Write-UpdateLog "Rolling back from backup"
            Get-ChildItem -LiteralPath $BackupDir -Force | ForEach-Object {
                Copy-Tree -Source $_.FullName -Destination (Join-Path $InstallDir $_.Name)
            }
            Write-UpdateLog "Rollback completed"
        }
    } catch {
        Write-UpdateLog ("Rollback failed: " + $_.Exception.Message)
    }
    try {
        if (Test-Path -LiteralPath $ExePath -PathType Leaf) {
            Start-Process -FilePath $ExePath -WorkingDirectory $InstallDir
        }
    } catch {
    }
    exit 1
}
""";
    }
}