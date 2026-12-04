using System.Collections.Concurrent;

namespace CodeNix.Core.Services;

/// <summary>
/// Loads package download URLs and repository slugs from the remote KEY=VALUE manifest:
///   https://raw.githubusercontent.com/PlanXLab/utils/refs/heads/main/codenix-urls.env
/// Automatically falls back to built-in defaults if offline or if a key is omitted.
/// Enforces HTTPS for all URL values.
/// </summary>
public static class RemoteUrlRegistry
{
    public const string ManifestUrl =
        "https://raw.githubusercontent.com/PlanXLab/utils/refs/heads/main/codenix-urls.env";

    private static readonly Dictionary<string, string> Defaults = new(StringComparer.OrdinalIgnoreCase)
    {
        ["UTILS_RAW_BASE_URL"] = "https://raw.githubusercontent.com/PlanXLab/utils/main/",
        ["FONTS_ZIP_URL"] = "https://github.com/PlanXLab/tOS/raw/refs/heads/main/res/fonts.zip",

        ["VSCODE_UPDATE_API_URL_TEMPLATE"] = "https://update.code.visualstudio.com/api/update/{platform}/stable/latest",
        ["VSCODE_DOWNLOAD_URL_TEMPLATE"] = "https://update.code.visualstudio.com/{version}/{platform}/stable",
        ["VSCODE_MARKETPLACE_VSIX_URL_TEMPLATE"] = "https://marketplace.visualstudio.com/_apis/public/gallery/publishers/{publisher}/vsextensions/{name}/latest/vspackage",

        ["UV_PYTHON_METADATA_URL"] = "https://raw.githubusercontent.com/astral-sh/uv/main/crates/uv-python-managed/download-metadata.json",
        ["UV_RELEASES_API_BASE_URL"] = "https://api.github.com/repos/astral-sh/uv/releases/",
        ["UV_GITHUB_REPO"] = "astral-sh/uv",

        ["ARIA2_LATEST_API_URL"] = "https://api.github.com/repos/aria2/aria2/releases/latest",

        ["GITHUB_RELEASE_LATEST_URL_TEMPLATE"] = "https://github.com/{repo}/releases/latest",
        ["GITHUB_RELEASE_DOWNLOAD_URL_TEMPLATE"] = "https://github.com/{repo}/releases/download/{tag}/{asset}",

        ["PWSH_GITHUB_REPO"] = "PowerShell/PowerShell",
        ["PWSH_WIN_DOWNLOAD_URL_TEMPLATE"] = "https://github.com/PowerShell/PowerShell/releases/download/v{version}/PowerShell-{version}-win-x64.zip",
        ["OHMYPOSH_GITHUB_REPO"] = "JanDeDobbeleer/oh-my-posh",
        ["OHMYPOSH_DOWNLOAD_URL_TEMPLATE"] = "https://github.com/JanDeDobbeleer/oh-my-posh/releases/download/v{version}/{asset}",
        ["PSGALLERY_PACKAGE_BASE_URL"] = "https://www.powershellgallery.com/api/v2/package/",
        ["LSD_WIN_PATCH_URL"] = "https://github.com/lsd-rs/lsd/releases/download/v1.2.0/lsd-v1.2.0-x86_64-pc-windows-msvc.zip",
        ["LSD_WIN_PATCH_SHA256"] = "a65b9f457153934a7ce1f7e0fe1c4922a95bb2822222126e4fbaa6ee9c0d78e5",

        ["TOOL_REPO_FZF"] = "junegunn/fzf",
        ["TOOL_REPO_ZOXIDE"] = "ajeetdsouza/zoxide",
        ["TOOL_REPO_LSD"] = "lsd-rs/lsd",
        ["TOOL_REPO_BAT"] = "sharkdp/bat",
        ["TOOL_REPO_FD"] = "sharkdp/fd",
        ["TOOL_REPO_RG"] = "BurntSushi/ripgrep",
        ["TOOL_REPO_JQ"] = "jqlang/jq",
        ["TOOL_REPO_DELTA"] = "dandavison/delta",
        ["TOOL_REPO_SD"] = "chmln/sd",
        ["TOOL_REPO_DUF"] = "muesli/duf",
        ["TOOL_REPO_DUST"] = "bootandy/dust",
        ["TOOL_REPO_BTM"] = "ClementTsang/bottom",
        ["TOOL_REPO_XH"] = "ducaale/xh"
    };

    private static readonly ConcurrentDictionary<string, string> Overrides = new(StringComparer.OrdinalIgnoreCase);
    private static readonly SemaphoreSlim LoadLock = new(1, 1);
    private static volatile bool _loaded;

    public static async Task EnsureLoadedAsync(CancellationToken cancellationToken = default)
    {
        if (_loaded) return;
        await LoadLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (_loaded) return;
            using var client = CommonHelper.CreateHttpClient(TimeSpan.FromSeconds(10));
            string text = await CommonHelper.GetStringWithRetryAsync(client, ManifestUrl, cancellationToken, maxAttempts: 2)
                .ConfigureAwait(false);

            foreach (string rawLine in text.Split('\n'))
            {
                string line = rawLine.Trim();
                if (string.IsNullOrEmpty(line) || line.StartsWith('#'))
                    continue;
                int eq = line.IndexOf('=');
                if (eq <= 0) continue;

                string key = line[..eq].Trim();
                string value = line[(eq + 1)..].Trim();
                if (string.IsNullOrEmpty(value)) continue;

                // Enforce HTTPS for any URL key
                if (key.Contains("URL", StringComparison.OrdinalIgnoreCase) &&
                    !value.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
                    continue;

                Overrides[key] = value;
            }
            _loaded = true;
        }
        catch
        {
            // Keep built-in defaults if remote manifest is temporarily unreachable
            _loaded = true;
        }
        finally
        {
            LoadLock.Release();
        }
    }

    public static string Get(string key)
    {
        if (Overrides.TryGetValue(key, out string? value) && !string.IsNullOrWhiteSpace(value))
            return value;
        if (Defaults.TryGetValue(key, out string? def))
            return def;
        throw new KeyNotFoundException($"Unknown URL manifest key: {key}");
    }

    public static string Format(string key, params (string Name, string Value)[] tokens)
    {
        string template = Get(key);
        foreach (var (name, val) in tokens)
            template = template.Replace("{" + name + "}", val, StringComparison.Ordinal);
        return template;
    }
}
