using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using CodeNix.Core.Models;

namespace CodeNix.Core.Services;

/// <summary>
/// High-performance cross-platform archive extraction:
/// - Multi-core parallel ZIP extraction (up to 8 workers, each with its own read-only ZipArchive handle)
/// - Linux: System.Formats.Tar (.tar.gz / .tgz) + system tar (.tar.xz)
/// - macOS: /usr/bin/ditto -x -k for .zip (preserves .app symlinks) + System.Formats.Tar for .tar.gz
/// </summary>
public static class ArchiveService
{
    public static async Task ExtractAsync(
        string archivePath,
        string destinationDir,
        string componentName,
        IProgressReporter? reporter,
        CancellationToken cancellationToken,
        Action<int>? onPercent = null)
    {
        Directory.CreateDirectory(destinationDir);
        string lower = archivePath.ToLowerInvariant();

        if (lower.EndsWith(".tar.gz") || lower.EndsWith(".tgz"))
        {
            await ExtractTarGzAsync(archivePath, destinationDir, cancellationToken).ConfigureAwait(false);
            onPercent?.Invoke(100);
            return;
        }

        if (lower.EndsWith(".tar.xz"))
        {
            await RunSystemTarAsync(archivePath, destinationDir, cancellationToken).ConfigureAwait(false);
            onPercent?.Invoke(100);
            return;
        }

        if (OperatingSystem.IsMacOS() && lower.EndsWith(".zip"))
        {
            await RunMacDittoExtractAsync(archivePath, destinationDir, cancellationToken).ConfigureAwait(false);
            onPercent?.Invoke(100);
            return;
        }

        await ExtractZipParallelAsync(archivePath, destinationDir, componentName, reporter, cancellationToken, onPercent).ConfigureAwait(false);
    }

    private static async Task ExtractTarGzAsync(string archivePath, string destinationDir, CancellationToken cancellationToken)
    {
        if (!OperatingSystem.IsWindows())
        {
            try
            {
                await RunSystemTarAsync(archivePath, destinationDir, cancellationToken, gzip: true).ConfigureAwait(false);
                return;
            }
            catch (OperationCanceledException) { throw; }
            catch { /* fallback to managed System.Formats.Tar */ }
        }

        await using var fileStream = File.OpenRead(archivePath);
        await using var gzipStream = new GZipStream(fileStream, CompressionMode.Decompress);
        await TarFile.ExtractToDirectoryAsync(gzipStream, destinationDir, overwriteFiles: true, cancellationToken).ConfigureAwait(false);
    }

    private static async Task RunMacDittoExtractAsync(string zipPath, string destinationDir, CancellationToken cancellationToken)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "/usr/bin/ditto",
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add("-x");
        psi.ArgumentList.Add("-k");
        psi.ArgumentList.Add(zipPath);
        psi.ArgumentList.Add(destinationDir);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start /usr/bin/ditto.");
        string stderr = await proc.StandardError.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"ditto extraction failed (exit {proc.ExitCode}): {stderr.Trim()}");
    }

    private static async Task RunSystemTarAsync(string tarPath, string destinationDir, CancellationToken cancellationToken, bool gzip = false)
    {
        var psi = new ProcessStartInfo
        {
            FileName = "tar",
            UseShellExecute = false,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.ArgumentList.Add(gzip ? "-xzf" : "-xf");
        psi.ArgumentList.Add(tarPath);
        psi.ArgumentList.Add("-C");
        psi.ArgumentList.Add(destinationDir);

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start tar.");
        string stderr = await proc.StandardError.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
        await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"tar extraction failed (exit {proc.ExitCode}): {stderr.Trim()}");
    }

    private static async Task ExtractZipParallelAsync(
        string zipPath,
        string destinationDir,
        string componentName,
        IProgressReporter? reporter,
        CancellationToken cancellationToken,
        Action<int>? onPercent)
    {
        string fullDest = Path.GetFullPath(destinationDir).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;

        // Pass 1: validate paths and pre-create all directories once (eliminates directory creation races)
        var fileIndices = new List<int>();
        var dirsToCreate = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        using (var probe = ZipFile.OpenRead(zipPath))
        {
            for (int i = 0; i < probe.Entries.Count; i++)
            {
                var entry = probe.Entries[i];
                string targetPath = Path.GetFullPath(Path.Combine(fullDest, entry.FullName));
                if (!targetPath.StartsWith(fullDest, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException($"Zip entry escapes destination directory: {entry.FullName}");

                if (string.IsNullOrEmpty(entry.Name))
                {
                    dirsToCreate.Add(targetPath);
                }
                else
                {
                    string? parent = Path.GetDirectoryName(targetPath);
                    if (!string.IsNullOrEmpty(parent))
                        dirsToCreate.Add(parent);
                    fileIndices.Add(i);
                }
            }
        }

        foreach (string d in dirsToCreate)
            Directory.CreateDirectory(d);

        int total = Math.Max(1, fileIndices.Count);
        int workerCount = fileIndices.Count >= 64
            ? Math.Clamp(Environment.ProcessorCount, 2, 8)
            : 1;

        int completed = 0;
        int lastPct = 0;

        var workerTasks = new Task[workerCount];
        for (int w = 0; w < workerCount; w++)
        {
            int workerId = w;
            workerTasks[w] = Task.Run(() =>
            {
                using var archive = ZipFile.OpenRead(zipPath);
                for (int idx = workerId; idx < fileIndices.Count; idx += workerCount)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    var entry = archive.Entries[fileIndices[idx]];
                    string targetPath = Path.GetFullPath(Path.Combine(fullDest, entry.FullName));
                    entry.ExtractToFile(targetPath, overwrite: true);

                    if (!OperatingSystem.IsWindows())
                    {
                        int unixMode = (entry.ExternalAttributes >> 16) & 0xFFFF;
                        if ((unixMode & 0x49) != 0)
                        {
                            try { File.SetUnixFileMode(targetPath, (UnixFileMode)(unixMode & 0x1FF)); }
                            catch { }
                        }
                    }

                    int done = Interlocked.Increment(ref completed);
                    int pct = Math.Min(99, (int)(done * 100L / total));
                    if (pct > Volatile.Read(ref lastPct))
                    {
                        Interlocked.Exchange(ref lastPct, pct);
                        onPercent?.Invoke(pct);
                        reporter?.ReportComponent(componentName, "Extracting...", pct);
                    }
                }
            }, cancellationToken);
        }

        await Task.WhenAll(workerTasks).ConfigureAwait(false);
        onPercent?.Invoke(100);
    }
}
