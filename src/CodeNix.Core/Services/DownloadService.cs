using System.Diagnostics;
using System.Net.Http.Headers;
using System.Text.RegularExpressions;
using CodeNix.Core.Models;

namespace CodeNix.Core.Services;

/// <summary>
/// High-performance download service:
/// 1) Uses aria2c (-x 16 -s 16 -k 1M --checksum=sha-256) whenever available.
/// 2) Automatically falls back to a multi-connection HttpClient Range downloader (8 chunks)
///    when aria2c is unavailable or user declined package installation.
/// </summary>
public sealed class DownloadService
{
    private string? _aria2Executable;

    public void SetAria2Executable(string? executablePath)
    {
        _aria2Executable = !string.IsNullOrWhiteSpace(executablePath) && File.Exists(executablePath)
            ? executablePath
            : null;
    }

    public async Task DownloadFileAsync(
        string url,
        string destinationPath,
        string componentName,
        IProgressReporter? reporter,
        CancellationToken cancellationToken,
        string? expectedSha256 = null,
        Action<int>? onPercent = null,
        bool preferAria2 = true)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(destinationPath)!);

        if (preferAria2 && !string.IsNullOrEmpty(_aria2Executable) && File.Exists(_aria2Executable))
        {
            try
            {
                await DownloadWithAria2Async(
                    _aria2Executable, url, destinationPath, componentName, cancellationToken, expectedSha256, onPercent)
                    .ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                reporter?.Log($"{componentName}: aria2c fallback to HttpClient ({ex.Message})");
            }
        }

        await DownloadWithParallelHttpAsync(url, destinationPath, cancellationToken, expectedSha256, onPercent, preferAria2 ? 8 : 1)
            .ConfigureAwait(false);
    }

    private static async Task DownloadWithAria2Async(
        string aria2Exe,
        string url,
        string destinationPath,
        string componentName,
        CancellationToken cancellationToken,
        string? expectedSha256,
        Action<int>? onPercent)
    {
        CommonHelper.TryDeleteFile(destinationPath);
        CommonHelper.TryDeleteFile(destinationPath + ".aria2");

        var psi = new ProcessStartInfo
        {
            FileName = aria2Exe,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        psi.ArgumentList.Add("-x"); psi.ArgumentList.Add("8");
        psi.ArgumentList.Add("-s"); psi.ArgumentList.Add("8");
        psi.ArgumentList.Add("-k"); psi.ArgumentList.Add("1M");
        psi.ArgumentList.Add("--min-split-size=1M");
        psi.ArgumentList.Add("--file-allocation=none");
        psi.ArgumentList.Add("--summary-interval=1");
        psi.ArgumentList.Add("--show-console-readout=true");
        psi.ArgumentList.Add("--console-log-level=notice");
        psi.ArgumentList.Add("--max-tries=3");
        psi.ArgumentList.Add("--retry-wait=2");
        psi.ArgumentList.Add("--timeout=30");
        psi.ArgumentList.Add("--connect-timeout=30");
        psi.ArgumentList.Add("--continue=true");
        psi.ArgumentList.Add("--allow-overwrite=true");
        psi.ArgumentList.Add("--auto-file-renaming=false");
        if (!string.IsNullOrWhiteSpace(expectedSha256))
        {
            string cleanHash = expectedSha256.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase)
                ? expectedSha256["sha256:".Length..]
                : expectedSha256;
            psi.ArgumentList.Add("--checksum=sha-256=" + cleanHash);
        }
        psi.ArgumentList.Add("--dir=" + Path.GetDirectoryName(destinationPath)!);
        psi.ArgumentList.Add("--out=" + Path.GetFileName(destinationPath));
        psi.ArgumentList.Add(url);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start aria2c.");
        using var reg = cancellationToken.Register(() => { try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { } });

        int lastPercent = 0;
        Task stdoutTask = ReadLinesAsync(proc.StandardOutput, line =>
        {
            var m = Regex.Match(line, @"\((\d{1,3})%\)");
            if (m.Success && int.TryParse(m.Groups[1].Value, out int pct))
            {
                pct = Math.Min(99, pct);
                if (pct > lastPercent)
                {
                    lastPercent = pct;
                    onPercent?.Invoke(pct);
                }
            }
        });
        Task<string> stderrTask = proc.StandardError.ReadToEndAsync(cancellationToken);

        await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        await stdoutTask.ConfigureAwait(false);
        string stderr = await stderrTask.ConfigureAwait(false);

        if (proc.ExitCode != 0 || !File.Exists(destinationPath) || new FileInfo(destinationPath).Length == 0)
            throw new InvalidOperationException($"{componentName}: aria2c exited with {proc.ExitCode}. {stderr.Trim()}");

        onPercent?.Invoke(100);
    }

    public static async Task DownloadWithParallelHttpAsync(
        string url,
        string destinationPath,
        CancellationToken cancellationToken,
        string? expectedSha256 = null,
        Action<int>? onPercent = null,
        int maxChunks = 8)
    {
        using var client = CommonHelper.CreateHttpClient(TimeSpan.FromMinutes(30));

        // Probe Content-Length & Accept-Ranges only when multi-chunk is requested
        long contentLength = -1;
        bool supportsRange = false;
        if (maxChunks > 1)
        {
            try
            {
                using var headReq = new HttpRequestMessage(HttpMethod.Head, url);
                using var headResp = await client.SendAsync(headReq, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                if (headResp.IsSuccessStatusCode)
                {
                    contentLength = headResp.Content.Headers.ContentLength ?? -1;
                    supportsRange = headResp.Headers.AcceptRanges.Contains("bytes");
                }
            }
            catch { /* fallback to single stream */ }
        }

        int chunkCount = Math.Clamp(maxChunks, 1, 8);
        if (chunkCount > 1 && supportsRange && contentLength >= 4 * 1024 * 1024)
        {
            string tempPath = destinationPath + "." + Guid.NewGuid().ToString("N") + ".part";
            try
            {
                using (var fs = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.ReadWrite))
                    fs.SetLength(contentLength);

                long chunkSize = contentLength / chunkCount;
                long totalDownloaded = 0;
                int lastPct = 0;

                var tasks = new Task[chunkCount];
                for (int i = 0; i < chunkCount; i++)
                {
                    long start = i * chunkSize;
                    long end = (i == chunkCount - 1) ? contentLength - 1 : (start + chunkSize - 1);
                    tasks[i] = Task.Run(async () =>
                    {
                        using var req = new HttpRequestMessage(HttpMethod.Get, url);
                        req.Headers.Range = new RangeHeaderValue(start, end);
                        using var resp = await client.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
                        resp.EnsureSuccessStatusCode();
                        await using var stream = await resp.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
                        await using var fs = new FileStream(tempPath, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 81920, useAsync: true);
                        fs.Seek(start, SeekOrigin.Begin);

                        byte[] buf = new byte[81920];
                        int read;
                        while ((read = await stream.ReadAsync(buf, cancellationToken).ConfigureAwait(false)) > 0)
                        {
                            await fs.WriteAsync(buf.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                            long current = Interlocked.Add(ref totalDownloaded, read);
                            int pct = (int)Math.Min(99, current * 100 / contentLength);
                            if (pct > Volatile.Read(ref lastPct))
                            {
                                Interlocked.Exchange(ref lastPct, pct);
                                onPercent?.Invoke(pct);
                            }
                        }
                    }, cancellationToken);
                }

                await Task.WhenAll(tasks).ConfigureAwait(false);
                File.Move(tempPath, destinationPath, overwrite: true);
            }
            catch
            {
                CommonHelper.TryDeleteFile(tempPath);
                throw;
            }
        }
        else
        {
            int lastPct = 0;
            await CommonHelper.DownloadFileSimpleAsync(client, url, destinationPath, cancellationToken, (done, total) =>
            {
                if (total > 0)
                {
                    int pct = (int)Math.Min(99, done * 100 / total);
                    if (pct > lastPct) { lastPct = pct; onPercent?.Invoke(pct); }
                }
            }).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(expectedSha256) && !CommonHelper.VerifySha256(destinationPath, expectedSha256))
        {
            CommonHelper.TryDeleteFile(destinationPath);
            throw new InvalidDataException("Downloaded file failed SHA256 verification.");
        }

        onPercent?.Invoke(100);
    }

    private static async Task ReadLinesAsync(StreamReader reader, Action<string> onLine)
    {
        while (await reader.ReadLineAsync().ConfigureAwait(false) is { } line)
        {
            if (!string.IsNullOrWhiteSpace(line))
                onLine(line);
        }
    }
}
