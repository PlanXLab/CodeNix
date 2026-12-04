using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;

namespace CodeNix.Core.Services;

public static class CommonHelper
{
    public const string RuntimeInfoFileName = "codenix.info";
    public const string RuntimeLogFileName = "codenix.log";
    public const string UpgradeLogFileName = "upgrade.log";
    public const string UtilsRawBaseUrl = "https://raw.githubusercontent.com/PlanXLab/utils/main/";

    public static readonly string[] RequiredVSCodeExtensions =
    [
        "teabyii.ayu",
        "ms-python.python",
        "ms-python.vscode-pylance",
        "ms-python.vscode-python-envs",
        "ms-python.debugpy",
        "KevinRose.vsc-python-indent",
        "usernamehw.errorlens"
    ];

    public static readonly string[] PlatformSensitiveVSCodeExtensions =
    [
        "ms-python.python",
        "ms-python.vscode-python-envs",
        "ms-python.debugpy"
    ];

    private static readonly SocketsHttpHandler SharedHttpHandler = new()
    {
        AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate | DecompressionMethods.Brotli,
        PooledConnectionLifetime = TimeSpan.FromMinutes(5),
        MaxConnectionsPerServer = 16,
        EnableMultipleHttp2Connections = true
    };

    public static HttpClient CreateHttpClient(TimeSpan? timeout = null)
    {
        var client = new HttpClient(SharedHttpHandler, disposeHandler: false)
        {
            Timeout = timeout ?? TimeSpan.FromMinutes(10)
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("CodeNix/1.0");
        return client;
    }

    public static string GetStagingTempRoot(string installRoot)
    {
        // Always stage inside <installRoot>/data/.tmp to guarantee same-filesystem atomic moves (prevents EXDEV on Linux/macOS)
        string dir = Path.Combine(installRoot, "data", ".tmp");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static async Task<string> GetStringWithRetryAsync(
        HttpClient client, string url, CancellationToken cancellationToken, int maxAttempts = 3)
    {
        Exception? lastError = null;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var response = await client.GetAsync(url, cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                lastError = ex;
                await Task.Delay(TimeSpan.FromSeconds(attempt * 2), cancellationToken).ConfigureAwait(false);
            }
        }
        throw lastError ?? new HttpRequestException("Request failed: " + url);
    }

    public static async Task<string> ResolveRedirectUrlAsync(
        HttpClient client, string url, CancellationToken cancellationToken, int maxAttempts = 3)
    {
        Exception? lastError = null;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                using var request = new HttpRequestMessage(HttpMethod.Head, url);
                using var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                return response.RequestMessage?.RequestUri?.ToString() ?? url;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                lastError = ex;
                await Task.Delay(TimeSpan.FromSeconds(attempt * 2), cancellationToken).ConfigureAwait(false);
            }
        }
        throw lastError ?? new HttpRequestException("Redirect resolution failed: " + url);
    }

    /// <summary>
    /// Resolves the latest GitHub release tag via HEAD redirect (consumes zero GitHub API rate limit).
    /// </summary>
    public static async Task<string> GetLatestGitHubRawTagViaRedirectAsync(
        HttpClient client, string repoSlug, CancellationToken cancellationToken)
    {
        string latestUrl = RemoteUrlRegistry.Format("GITHUB_RELEASE_LATEST_URL_TEMPLATE", ("repo", repoSlug));
        string redirectUrl = await ResolveRedirectUrlAsync(client, latestUrl, cancellationToken).ConfigureAwait(false);
        var match = Regex.Match(redirectUrl, @"/releases/tag/([^/?#]+)$", RegexOptions.IgnoreCase);
        if (!match.Success)
            throw new InvalidDataException($"Could not parse release tag from {redirectUrl}");
        return match.Groups[1].Value;
    }

    public static async Task<string> GetLatestGitHubTagViaRedirectAsync(
        HttpClient client, string repoSlug, CancellationToken cancellationToken)
    {
        string raw = await GetLatestGitHubRawTagViaRedirectAsync(client, repoSlug, cancellationToken).ConfigureAwait(false);
        return raw.TrimStart('v', 'V');
    }

    public static async Task DownloadFileSimpleAsync(
        HttpClient client, string url, string destinationPath, CancellationToken cancellationToken,
        Action<long, long>? reportProgress = null, int maxAttempts = 3)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        Exception? lastError = null;
        for (int attempt = 1; attempt <= maxAttempts; attempt++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            string tempPath = destinationPath + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                using var response = await client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                long totalBytes = response.Content.Headers.ContentLength ?? -1;
                await using var input = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                await using (var output = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true))
                {
                    byte[] buffer = new byte[81920];
                    long downloaded = 0;
                    int read;
                    while ((read = await input.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
                    {
                        await output.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                        downloaded += read;
                        reportProgress?.Invoke(downloaded, totalBytes);
                    }
                }
                File.Move(tempPath, destinationPath, overwrite: true);
                return;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                TryDeleteFile(tempPath);
                throw;
            }
            catch (Exception ex) when (attempt < maxAttempts)
            {
                TryDeleteFile(tempPath);
                lastError = ex;
                await Task.Delay(TimeSpan.FromSeconds(attempt * 2), cancellationToken).ConfigureAwait(false);
            }
            catch
            {
                TryDeleteFile(tempPath);
                throw;
            }
        }
        throw lastError ?? new HttpRequestException("Download failed: " + url);
    }

    public static async Task DownloadUtilsFileAsync(
        string fileName, string destinationPath, CancellationToken cancellationToken)
    {
        using var client = CreateHttpClient(TimeSpan.FromMinutes(2));
        string baseUrl = RemoteUrlRegistry.Get("UTILS_RAW_BASE_URL").TrimEnd('/') + "/";
        await DownloadFileSimpleAsync(client, baseUrl + fileName, destinationPath, cancellationToken).ConfigureAwait(false);
    }

    public static string ComputeSha256(string filePath)
    {
        using var stream = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash).ToLowerInvariant();
    }

    public static bool VerifySha256(string filePath, string? expectedHex)
    {
        if (!File.Exists(filePath) || string.IsNullOrWhiteSpace(expectedHex))
            return false;
        string normalized = expectedHex.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
            ? expectedHex["sha256:".Length..]
            : expectedHex;
        if (!Regex.IsMatch(normalized, "^[0-9a-fA-F]{64}$"))
            return false;
        return string.Equals(ComputeSha256(filePath), normalized, StringComparison.OrdinalIgnoreCase);
    }

    public static void RemoveUtf8BomFromFile(string filePath)
    {
        if (!File.Exists(filePath)) return;
        byte[] bytes = File.ReadAllBytes(filePath);
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
        {
            string tempPath = filePath + "." + Guid.NewGuid().ToString("N") + ".nobom";
            try
            {
                File.WriteAllBytes(tempPath, bytes[3..]);
                File.Move(tempPath, filePath, overwrite: true);
            }
            finally
            {
                TryDeleteFile(tempPath);
            }
        }
    }

    public static void ReplaceDirectoryAtomically(
        string stagingDir, string targetDir, string backupDir, Action<string>? log = null)
    {
        RecoverDirectoryReplacement(targetDir, backupDir);
        bool targetExisted = Directory.Exists(targetDir);
        if (targetExisted)
        {
            if (Directory.Exists(backupDir))
                Directory.Delete(backupDir, recursive: true);
            Directory.Move(targetDir, backupDir);
        }

        try
        {
            Directory.Move(stagingDir, targetDir);
        }
        catch
        {
            if (targetExisted && !Directory.Exists(targetDir) && Directory.Exists(backupDir))
                Directory.Move(backupDir, targetDir);
            throw;
        }

        if (Directory.Exists(backupDir))
        {
            try { Directory.Delete(backupDir, recursive: true); }
            catch (Exception ex) { log?.Invoke("Backup cleanup warning: " + ex.Message); }
        }
    }

    public static void RecoverDirectoryReplacement(string targetDir, string backupDir)
    {
        if (!Directory.Exists(backupDir)) return;
        if (!Directory.Exists(targetDir))
        {
            Directory.Move(backupDir, targetDir);
        }
        else
        {
            try { Directory.Delete(backupDir, recursive: true); }
            catch { /* best effort */ }
        }
    }

    public static void CopyDirectoryRecursive(string sourceDir, string destDir)
    {
        Directory.CreateDirectory(destDir);
        foreach (string file in Directory.GetFiles(sourceDir))
        {
            File.Copy(file, Path.Combine(destDir, Path.GetFileName(file)), overwrite: true);
        }
        foreach (string subDir in Directory.GetDirectories(sourceDir))
        {
            CopyDirectoryRecursive(subDir, Path.Combine(destDir, Path.GetFileName(subDir)));
        }
    }

    public static Dictionary<string, string> ReadInfoFile(string infoPath)
    {
        var result = new Dictionary<string, string>(StringComparer.Ordinal);
        if (!File.Exists(infoPath)) return result;
        foreach (string line in File.ReadAllLines(infoPath))
        {
            int idx = line.IndexOf('=');
            if (idx > 0)
                result[line[..idx].Trim()] = line[(idx + 1)..].Trim();
        }
        return result;
    }

    public static void WriteInfoFileAtomic(string infoPath, IDictionary<string, string> values)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(infoPath)!);
        string tempPath = infoPath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var lines = values.Select(kv => $"{kv.Key}={kv.Value}");
            File.WriteAllLines(tempPath, lines, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            File.Move(tempPath, infoPath, overwrite: true);
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    public static bool IsVersionNewer(string candidate, string current)
    {
        string c = (candidate ?? string.Empty).Trim().TrimStart('v', 'V');
        string cur = (current ?? string.Empty).Trim().TrimStart('v', 'V');
        if (string.Equals(c, cur, StringComparison.OrdinalIgnoreCase))
            return false;

        string[] cParts = c.Split('-');
        string[] curParts = cur.Split('-');
        if (!Regex.IsMatch(cParts[0], @"^\d+(?:\.\d+)*$"))
            return false;
        if (!Regex.IsMatch(curParts[0], @"^\d+(?:\.\d+)*$"))
            return true;

        int cmp = CompareNumericParts(cParts[0], curParts[0]);
        if (cmp != 0) return cmp > 0;

        bool cPre = cParts.Length > 1;
        bool curPre = curParts.Length > 1;
        if (cPre != curPre) return !cPre;
        return cPre && string.Compare(cParts[1], curParts[1], StringComparison.OrdinalIgnoreCase) > 0;
    }

    private static int CompareNumericParts(string left, string right)
    {
        string[] l = left.Split('.');
        string[] r = right.Split('.');
        int max = Math.Max(l.Length, r.Length);
        for (int i = 0; i < max; i++)
        {
            int lv = i < l.Length && int.TryParse(l[i], out int li) ? li : 0;
            int rv = i < r.Length && int.TryParse(r[i], out int ri) ? ri : 0;
            if (lv != rv) return lv.CompareTo(rv);
        }
        return 0;
    }

    public static void AppendLog(string installRoot, string fileName, string message)
    {
        try
        {
            string logPath = Path.Combine(installRoot, fileName);
            string line = $"{DateTime.Now:yyyy-MM-dd HH:mm:ss} {message}{Environment.NewLine}";
            File.AppendAllText(logPath, line, new UTF8Encoding(false));
        }
        catch { /* ignore logging failure */ }
    }

    public static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return;
        try { File.Delete(path); } catch { }
    }

    public static void TryDeleteDirectory(string? path)
    {
        if (string.IsNullOrEmpty(path) || !Directory.Exists(path)) return;
        try { Directory.Delete(path, recursive: true); } catch { }
    }

    public static void ExtractEmbeddedResource(string logicalName, string destinationPath)
    {
        var assembly = typeof(CommonHelper).Assembly;
        using Stream? stream = assembly.GetManifestResourceStream(logicalName);
        if (stream == null)
            throw new FileNotFoundException($"Embedded resource not found: {logicalName}");
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);
        using var output = File.Create(destinationPath);
        stream.CopyTo(output);
    }
}
