using System.Diagnostics;
using System.Text.Json;
using System.Text.RegularExpressions;
using CodeNix.Core.Models;
using CodeNix.Core.Platform;

namespace CodeNix.Core.Services;

public sealed class PortablePythonService
{
    private const string PythonDownloadMetadataUrl =
        "https://raw.githubusercontent.com/astral-sh/uv/main/crates/uv-python-managed/download-metadata.json";

    private readonly IPlatformAdapter _platform;
    private readonly DownloadService _downloader;

    private static readonly object CacheLock = new();
    private static List<PythonReleaseMetadata>? _cachedReleases;
    private static string? _cachedRid;
    private static DateTime _cachedTime;

    public sealed record PythonReleaseMetadata(Version Version, string Key, string DownloadUrl, string Sha256);

    public PortablePythonService(IPlatformAdapter platform, DownloadService downloader)
    {
        _platform = platform;
        _downloader = downloader;
    }

    public string UvPath(string baseDir) =>
        Path.Combine(baseDir, "data", "lib", "uv", "uv" + _platform.ExecutableSuffix);

    public static string RuntimeDirectory(string baseDir) =>
        Path.Combine(baseDir, "data", "lib", "python");

    public static string GlobalEnvironmentDirectory(string baseDir) =>
        Path.Combine(baseDir, "data", "venvs", "global");

    public string GlobalPythonExecutable(string baseDir) =>
        Path.Combine(GlobalEnvironmentDirectory(baseDir), _platform.VenvBinFolderName, "python" + _platform.ExecutableSuffix);

    public static bool IsValidPythonVersionRequest(string? requestedVersion)
    {
        if (string.IsNullOrWhiteSpace(requestedVersion)) return true;
        string normalized = requestedVersion.Trim();
        return Regex.IsMatch(normalized, @"^[0-9]+\.[0-9]+(?:\.[0-9]+)?$") && Version.TryParse(normalized, out _);
    }

    public async Task<string> ResolveAvailablePythonVersionAsync(string? requestedVersion, CancellationToken cancellationToken)
    {
        if (!IsValidPythonVersionRequest(requestedVersion))
            throw new ArgumentException("Enter a Python version in x.y or x.y.z format.", nameof(requestedVersion));
        var releases = await GetStablePythonReleasesAsync(cancellationToken).ConfigureAwait(false);
        return SelectPythonRelease(releases, requestedVersion).Version.ToString();
    }

    public async Task<List<PythonReleaseMetadata>> GetStablePythonReleasesAsync(CancellationToken cancellationToken)
    {
        lock (CacheLock)
        {
            if (_cachedReleases != null &&
                _cachedRid == _platform.Descriptor.Rid &&
                DateTime.UtcNow - _cachedTime < TimeSpan.FromMinutes(5))
            {
                return [.. _cachedReleases];
            }
        }

        using var client = CommonHelper.CreateHttpClient(TimeSpan.FromMinutes(3));
        await RemoteUrlRegistry.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        string json = await CommonHelper.GetStringWithRetryAsync(client, RemoteUrlRegistry.Get("UV_PYTHON_METADATA_URL"), cancellationToken).ConfigureAwait(false);

        var releases = new List<PythonReleaseMetadata>();
        var d = _platform.Descriptor;
        string expectedKeyPattern = $@"^cpython-(3\.\d+\.\d+)-{Regex.Escape(d.PythonOs)}-{Regex.Escape(d.PythonArch)}-{Regex.Escape(d.PythonLibc)}$";

        using var doc = JsonDocument.Parse(json);
        foreach (JsonProperty item in doc.RootElement.EnumerateObject())
        {
            if (item.Value.ValueKind != JsonValueKind.Object) continue;
            var obj = item.Value;

            if (obj.TryGetProperty("prerelease", out var pre) &&
                pre.ValueKind == JsonValueKind.String &&
                !string.IsNullOrWhiteSpace(pre.GetString()))
                continue;

            string? name = GetJsonString(obj, "name");
            string? os = GetJsonString(obj, "os");
            string? libc = GetJsonString(obj, "libc");
            string? url = GetJsonString(obj, "url");
            string? sha256 = GetJsonString(obj, "sha256");
            string? archFamily = obj.TryGetProperty("arch", out var archObj) && archObj.ValueKind == JsonValueKind.Object
                ? GetJsonString(archObj, "family")
                : null;

            if (!string.Equals(name, "cpython", StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(os, d.PythonOs, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(archFamily, d.PythonArch, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(libc, d.PythonLibc, StringComparison.OrdinalIgnoreCase))
                continue;

            var match = Regex.Match(item.Name, expectedKeyPattern, RegexOptions.IgnoreCase);
            if (!match.Success ||
                !Version.TryParse(match.Groups[1].Value, out var version) ||
                string.IsNullOrWhiteSpace(url) ||
                string.IsNullOrWhiteSpace(sha256) ||
                !Regex.IsMatch(sha256, "^[0-9a-fA-F]{64}$"))
                continue;

            if (!Uri.TryCreate(url, UriKind.Absolute, out var uri) ||
                !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(uri.Host, "github.com", StringComparison.OrdinalIgnoreCase))
                continue;

            releases.Add(new PythonReleaseMetadata(version, item.Name, url, sha256));
        }

        if (releases.Count == 0)
            throw new InvalidDataException($"uv metadata contains no stable CPython releases for {d.Rid}.");

        lock (CacheLock)
        {
            _cachedReleases = releases;
            _cachedRid = d.Rid;
            _cachedTime = DateTime.UtcNow;
        }
        return [.. releases];
    }

    private static PythonReleaseMetadata SelectPythonRelease(List<PythonReleaseMetadata> releases, string? requestedVersion)
    {
        string? norm = string.IsNullOrWhiteSpace(requestedVersion) ? null : requestedVersion.Trim();
        if (norm == null)
            return releases.OrderByDescending(r => r.Version).First();

        Version req = Version.Parse(norm);
        if (norm.Split('.').Length == 2)
        {
            return releases
                .Where(r => r.Version.Major == req.Major && r.Version.Minor == req.Minor)
                .OrderByDescending(r => r.Version)
                .FirstOrDefault()
                ?? throw new InvalidOperationException($"No stable CPython release is available for Python {norm}.");
        }

        return releases.FirstOrDefault(r => r.Version.Equals(req))
            ?? throw new InvalidOperationException($"Python {norm} is not available as a stable CPython release.");
    }

    public async Task<string> GetLatestUvVersionAsync(CancellationToken cancellationToken = default)
    {
        using var client = CommonHelper.CreateHttpClient(TimeSpan.FromSeconds(20));
        await RemoteUrlRegistry.EnsureLoadedAsync(cancellationToken).ConfigureAwait(false);
        return (await CommonHelper.GetLatestGitHubTagViaRedirectAsync(client, RemoteUrlRegistry.Get("UV_GITHUB_REPO"), cancellationToken).ConfigureAwait(false))
            .TrimStart('v', 'V');
    }

    public async Task<string> InstallUvAsync(
        string baseDir, string? targetVersion, IProgressReporter? reporter, CancellationToken cancellationToken)
    {
        string libDir = Path.Combine(baseDir, "data", "lib");
        string tmpRoot = CommonHelper.GetStagingTempRoot(baseDir);
        Directory.CreateDirectory(libDir);

        string staging = Path.Combine(libDir, ".uv-stage-" + Guid.NewGuid().ToString("N"));
        string assetName = _platform.Descriptor.UvAssetName;
        string archive = Path.Combine(tmpRoot, "uv-" + Guid.NewGuid().ToString("N") + (assetName.EndsWith(".zip") ? ".zip" : ".tar.gz"));

        try
        {
            using var client = CommonHelper.CreateHttpClient(TimeSpan.FromMinutes(3));
            string releaseUrl = RemoteUrlRegistry.Get("UV_RELEASES_API_BASE_URL").TrimEnd('/') + "/" +
                (string.IsNullOrEmpty(targetVersion) ? "latest" : "tags/" + targetVersion);

            reporter?.Log("uv: Resolving release metadata...");
            string json = await CommonHelper.GetStringWithRetryAsync(client, releaseUrl, cancellationToken).ConfigureAwait(false);
            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;

            string version = (GetJsonString(root, "tag_name") ?? string.Empty).TrimStart('v', 'V');
            if (!Regex.IsMatch(version, @"^\d+\.\d+\.\d+$"))
                throw new InvalidDataException("A stable uv release is required.");

            string? downloadUrl = null;
            string? expectedDigest = null;
            if (root.TryGetProperty("assets", out var assets) && assets.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in assets.EnumerateArray())
                {
                    if (string.Equals(GetJsonString(item, "name"), assetName, StringComparison.Ordinal))
                    {
                        downloadUrl = GetJsonString(item, "browser_download_url");
                        expectedDigest = GetJsonString(item, "digest");
                        break;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(downloadUrl))
                throw new InvalidDataException($"uv release asset '{assetName}' was not found.");

            reporter?.Log($"uv: Downloading {version} ({_platform.Descriptor.Rid})...");
            await _downloader.DownloadFileAsync(downloadUrl, archive, "uv", reporter, cancellationToken, expectedDigest,
                pct => reporter?.ReportComponent("uv", "Downloading...", Math.Min(70, pct * 70 / 100))).ConfigureAwait(false);

            string extractDir = Path.Combine(tmpRoot, "uv-extract-" + Guid.NewGuid().ToString("N"));
            try
            {
                await _platform.ExtractArchiveAsync(archive, extractDir, "uv", reporter, cancellationToken).ConfigureAwait(false);
                string uvBinName = "uv" + _platform.ExecutableSuffix;
                string? foundUv = Directory.GetFiles(extractDir, uvBinName, SearchOption.AllDirectories).FirstOrDefault();
                if (foundUv == null)
                    throw new InvalidDataException($"Extracted uv archive does not contain {uvBinName}.");

                Directory.CreateDirectory(staging);
                CommonHelper.CopyDirectoryRecursive(Path.GetDirectoryName(foundUv)!, staging);
                _platform.SetExecutablePermissions(Path.Combine(staging, uvBinName));
                string uvxPath = Path.Combine(staging, "uvx" + _platform.ExecutableSuffix);
                if (File.Exists(uvxPath)) _platform.SetExecutablePermissions(uvxPath);

                CommonHelper.ReplaceDirectoryAtomically(
                    staging,
                    Path.GetDirectoryName(UvPath(baseDir))!,
                    Path.Combine(libDir, ".uv-backup"),
                    m => reporter?.Log("uv: " + m));
            }
            finally
            {
                CommonHelper.TryDeleteDirectory(extractDir);
            }

            string installed = await RunUvAsync(baseDir, ["--version"], cancellationToken).ConfigureAwait(false);
            if (!installed.StartsWith("uv " + version, StringComparison.Ordinal))
                throw new InvalidDataException("Installed uv version verification failed: " + installed);

            reporter?.ReportComponent("uv", "Completed", 100);
            return version;
        }
        finally
        {
            CommonHelper.TryDeleteFile(archive);
            CommonHelper.TryDeleteDirectory(staging);
        }
    }

    public sealed record PreparedPythonDownload(PythonReleaseMetadata Release, string MirrorRoot, string ArchivePath);

    public async Task<PreparedPythonDownload> PreparePythonArchiveAsync(
        string baseDir, string? requestedVersion, IProgressReporter? reporter, CancellationToken cancellationToken)
    {
        var releases = await GetStablePythonReleasesAsync(cancellationToken).ConfigureAwait(false);
        var selected = SelectPythonRelease(releases, requestedVersion);
        string version = selected.Version.ToString();

        string mirrorRoot = Path.Combine(baseDir, "data", "cache", "python-mirror");
        Uri uri = new(selected.DownloadUrl);
        const string prefix = "/astral-sh/python-build-standalone/releases/download/";
        string relPath = Uri.UnescapeDataString(uri.AbsolutePath[prefix.Length..]).Replace('/', Path.DirectorySeparatorChar);
        string archivePath = Path.Combine(mirrorRoot, relPath);
        Directory.CreateDirectory(Path.GetDirectoryName(archivePath)!);

        if (!File.Exists(archivePath) || !CommonHelper.VerifySha256(archivePath, selected.Sha256))
        {
            reporter?.Log($"Python: Downloading CPython {version} ({_platform.Descriptor.Rid})...");
            await _downloader.DownloadFileAsync(
                selected.DownloadUrl, archivePath, "Python", reporter, cancellationToken, selected.Sha256,
                pct => reporter?.ReportComponent("Python", "Downloading...", Math.Min(75, pct * 75 / 100))).ConfigureAwait(false);
        }
        else
        {
            reporter?.Log("Python: Using verified cached CPython archive.");
        }

        return new PreparedPythonDownload(selected, mirrorRoot, archivePath);
    }

    public async Task<string> InstallPreparedPythonAsync(
        string baseDir, PreparedPythonDownload prepared, IProgressReporter? reporter, CancellationToken cancellationToken)
    {
        string version = prepared.Release.Version.ToString();
        reporter?.ReportComponent("Python", "Installing runtime...", 80);
        string mirrorUri = new Uri(Path.GetFullPath(prepared.MirrorRoot).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar).AbsoluteUri;
        var overrides = new Dictionary<string, string> { ["UV_PYTHON_INSTALL_MIRROR"] = mirrorUri };

        await RunUvAsync(
            baseDir,
            ["python", "install", prepared.Release.Key, "--no-config", "--no-bin", "--no-registry"],
            cancellationToken,
            overrides).ConfigureAwait(false);

        await EnsureGlobalEnvironmentAsync(baseDir, version, reporter, cancellationToken).ConfigureAwait(false);
        reporter?.ReportComponent("Python", "Completed", 100);
        return version;
    }

    public async Task<string> InstallPythonAsync(
        string baseDir, string? requestedVersion, IProgressReporter? reporter, CancellationToken cancellationToken)
    {
        var prepared = await PreparePythonArchiveAsync(baseDir, requestedVersion, reporter, cancellationToken).ConfigureAwait(false);
        return await InstallPreparedPythonAsync(baseDir, prepared, reporter, cancellationToken).ConfigureAwait(false);
    }

    public async Task<string> EnsureGlobalEnvironmentAsync(
        string baseDir, string pythonVersion, IProgressReporter? reporter, CancellationToken cancellationToken)
    {
        string envDir = GlobalEnvironmentDirectory(baseDir);
        string pyExe = GlobalPythonExecutable(baseDir);
        string cfgPath = Path.Combine(envDir, "pyvenv.cfg");
        if (Directory.Exists(envDir) && File.Exists(pyExe) && File.Exists(cfgPath))
            return envDir;

        Directory.CreateDirectory(Path.GetDirectoryName(envDir)!);
        reporter?.Log($"Python: Creating global virtual environment (Python {pythonVersion})...");
        await RunUvAsync(
            baseDir,
            ["venv", "--python", pythonVersion, "--relocatable", "--allow-existing", "--no-python-downloads", "--no-config", "--no-project", envDir],
            cancellationToken).ConfigureAwait(false);

        if (!File.Exists(pyExe) || !File.Exists(cfgPath))
            throw new InvalidDataException("uv did not create a complete global Python environment.");

        return envDir;
    }

    public async Task RebaseProjectsAsync(string baseDir, Action<string>? log, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(UvPath(baseDir))) return;

        string globalEnv = GlobalEnvironmentDirectory(baseDir);
        if (Directory.Exists(globalEnv))
        {
            try
            {
                if (await RebaseEnvironmentAsync(baseDir, globalEnv, cancellationToken).ConfigureAwait(false))
                    log?.Invoke("Rebased global Python environment: " + globalEnv);
            }
            catch (Exception ex) { log?.Invoke($"Global venv rebase warning: {ex.Message}"); }
        }

        string projects = Path.Combine(baseDir, "projects");
        if (!Directory.Exists(projects)) return;

        var pending = new Stack<string>();
        pending.Push(projects);
        while (pending.Count > 0)
        {
            string dir = pending.Pop();
            string[] children;
            try { children = Directory.GetDirectories(dir); }
            catch { continue; }

            foreach (string child in children)
            {
                string name = Path.GetFileName(child);
                if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0 ||
                    name is ".git" or "node_modules" or "__pycache__" or ".cache")
                    continue;

                if (name == ".venv")
                {
                    try
                    {
                        if (await RebaseEnvironmentAsync(baseDir, child, cancellationToken).ConfigureAwait(false))
                            log?.Invoke("Rebased project environment: " + child);
                    }
                    catch (Exception ex) { log?.Invoke($"Project venv rebase warning ({child}): {ex.Message}"); }
                }
                else
                {
                    pending.Push(child);
                }
            }
        }
    }

    public async Task<bool> RebaseEnvironmentAsync(string baseDir, string envDir, CancellationToken cancellationToken)
    {
        string cfg = Path.Combine(envDir, "pyvenv.cfg");
        if (!File.Exists(cfg)) return false;

        var values = CommonHelper.ReadInfoFile(cfg);
        if (!values.TryGetValue("home", out string? home) ||
            !values.TryGetValue("version_info", out string? version) ||
            home.Replace('\\', '/').IndexOf("/data/lib/python/", StringComparison.OrdinalIgnoreCase) < 0 ||
            !Regex.IsMatch(version, @"^3\.\d+\.\d+"))
            return false;

        var versionMatch = Regex.Match(version, @"^(3\.\d+\.\d+)");
        if (!versionMatch.Success) return false;
        string cleanVer = versionMatch.Groups[1].Value;

        string runtimeStore = Path.GetFullPath(RuntimeDirectory(baseDir)).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar;
        if (Path.GetFullPath(home).StartsWith(runtimeStore, StringComparison.OrdinalIgnoreCase))
            return false;

        var d = _platform.Descriptor;
        string runtimeDirName = $"cpython-{cleanVer}-{d.PythonOs}-{d.PythonArch}-{d.PythonLibc}";
        string expectedPy = _platform.IsWindows
            ? Path.Combine(runtimeStore, runtimeDirName, "python.exe")
            : Path.Combine(runtimeStore, runtimeDirName, "bin", "python3");
        if (!File.Exists(expectedPy)) return false;

        await RunUvAsync(
            baseDir,
            ["venv", "--python", cleanVer, "--relocatable", "--allow-existing", "--no-python-downloads", "--no-config", "--no-project", envDir],
            cancellationToken).ConfigureAwait(false);
        return true;
    }

    public void ApplyEnvironment(ProcessStartInfo startInfo, string baseDir)
    {
        string root = Path.GetFullPath(baseDir);
        string dataDir = Path.Combine(root, "data");

        startInfo.Environment["VSCODE_PORTABLE"] = dataDir;
        startInfo.Environment["UV_PYTHON_INSTALL_DIR"] = RuntimeDirectory(root);
        startInfo.Environment["UV_CACHE_DIR"] = Path.Combine(dataDir, "cache", "uv");
        startInfo.Environment["UV_PYTHON_CACHE_DIR"] = Path.Combine(dataDir, "cache", "python");
        startInfo.Environment["UV_TOOL_DIR"] = Path.Combine(dataDir, "lib", "uv-tools");
        startInfo.Environment["UV_TOOL_BIN_DIR"] = Path.Combine(dataDir, "bin");
        startInfo.Environment["UV_CREDENTIALS_DIR"] = Path.Combine(dataDir, "uv", "credentials");
        startInfo.Environment["UV_PYTHON_BIN_DIR"] = Path.Combine(dataDir, "bin");
        startInfo.Environment["UV_PYTHON_INSTALL_BIN"] = "0";
        startInfo.Environment["UV_PYTHON_INSTALL_REGISTRY"] = "0";
        startInfo.Environment["UV_PYTHON_NO_REGISTRY"] = "1";
        startInfo.Environment["UV_PYTHON_PREFERENCE"] = "only-managed";
        startInfo.Environment["UV_LINK_MODE"] = "hardlink";
        startInfo.Environment["UV_NO_PROGRESS"] = "1";

        string[] conflictingVars =
        [
            "UV_PYTHON", "UV_PROJECT_ENVIRONMENT", "PYTHONHOME", "PYTHONPATH",
            "VIRTUAL_ENV", "CONDA_PREFIX", "CONDA_DEFAULT_ENV", "ELECTRON_RUN_AS_NODE",
            "PYENV", "PYENV_ROOT", "PYENV_HOME", "PYENV_DIR", "PYENV_VERSION", "PYENV_SHELL", "PYENV_HOOK_PATH"
        ];

        var pyenvRoots = new List<string>();
        foreach (string key in new[] { "PYENV", "PYENV_ROOT", "PYENV_HOME" })
        {
            if (startInfo.Environment.TryGetValue(key, out string? v) && !string.IsNullOrWhiteSpace(v))
                pyenvRoots.Add(v);
        }

        foreach (string name in conflictingVars)
            startInfo.Environment.Remove(name);

        char sep = _platform.PathListSeparator;
        string inheritedPath = startInfo.Environment.TryGetValue("PATH", out string? existing) && existing != null
            ? existing
            : Environment.GetEnvironmentVariable("PATH") ?? string.Empty;

        var entries = inheritedPath
            .Split(sep, StringSplitOptions.RemoveEmptyEntries)
            .Where(e => !IsPyenvPath(e, pyenvRoots))
            .ToList();

        string uvDir = Path.GetDirectoryName(UvPath(root))!;
        PrependPath(entries, uvDir);
        startInfo.Environment["PATH"] = string.Join(sep, entries);
    }

    public static void PrependPath(List<string> entries, string candidate)
    {
        string norm = candidate.TrimEnd('\\', '/');
        bool exists = entries.Any(e => string.Equals(e.TrimEnd('\\', '/'), norm, StringComparison.OrdinalIgnoreCase));
        if (!exists)
            entries.Insert(0, candidate);
    }

    private static bool IsPyenvPath(string entry, List<string> pyenvRoots)
    {
        string norm = entry.Trim().Replace('\\', '/').TrimEnd('/');
        foreach (string root in pyenvRoots)
        {
            string nr = root.Trim().Replace('\\', '/').TrimEnd('/');
            if (!string.IsNullOrEmpty(nr) && norm.StartsWith(nr, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return norm.Contains("/.pyenv/", StringComparison.OrdinalIgnoreCase) ||
               norm.Contains("/pyenv-win/", StringComparison.OrdinalIgnoreCase);
    }

    public async Task<string> RunUvAsync(
        string baseDir,
        IEnumerable<string> arguments,
        CancellationToken cancellationToken,
        IDictionary<string, string>? environmentOverrides = null)
    {
        var psi = new ProcessStartInfo
        {
            FileName = UvPath(baseDir),
            WorkingDirectory = baseDir,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string arg in arguments)
            psi.ArgumentList.Add(arg);

        ApplyEnvironment(psi, baseDir);
        psi.Environment["UV_HTTP_TIMEOUT"] = "30";
        psi.Environment["UV_HTTP_RETRIES"] = "1";
        if (environmentOverrides != null)
        {
            foreach (var kv in environmentOverrides)
                psi.Environment[kv.Key] = kv.Value;
        }

        using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to start uv.");
        using var reg = cancellationToken.Register(() => { try { if (!proc.HasExited) proc.Kill(entireProcessTree: true); } catch { } });

        Task<string> stdout = proc.StandardOutput.ReadToEndAsync(cancellationToken);
        Task<string> stderr = proc.StandardError.ReadToEndAsync(cancellationToken);
        await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);

        string outText = await stdout.ConfigureAwait(false);
        string errText = await stderr.ConfigureAwait(false);
        if (proc.ExitCode != 0)
            throw new InvalidOperationException($"uv failed (exit {proc.ExitCode}): {errText.Trim()}");

        return outText.Trim();
    }

    private static string? GetJsonString(JsonElement obj, string property)
    {
        return obj.TryGetProperty(property, out var val) && val.ValueKind == JsonValueKind.String
            ? val.GetString()
            : null;
    }
}
