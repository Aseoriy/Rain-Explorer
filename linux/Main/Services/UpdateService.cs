using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Net.Http;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;

namespace RainExplorer.Services;

/// <summary>How this copy of Rain was installed, which decides what "update" means.</summary>
public enum InstallKind
{
    /// <summary>An AppImage: the file is replaced in place and Rain restarts.</summary>
    AppImage,
    /// <summary>The .deb in /opt/rain-explorer: the new package is installed through polkit (pkexec apt-get).</summary>
    Deb,
    /// <summary>
    /// The tarball's install.sh install in ~/.local/share/rain-explorer: the new build is unpacked next to it,
    /// swapped in once Rain has exited, and started again.
    /// </summary>
    UserInstall,
    /// <summary>A development run or a copy somewhere else: the release page is opened.</summary>
    Manual,
}

/// <summary>A tarball update unpacked into a hidden folder next to the install, ready to be swapped in.</summary>
public sealed record StagedUpdate(string StageDirectory, string ReleaseDirectory);

/// <summary>Details of a release that's newer than the running build.</summary>
public sealed record UpdateInfo(
    string Version, string Tag, bool IsPrerelease, string Notes, string HtmlUrl,
    string? DownloadUrl, string? AssetName, string? ChecksumUrl);

/// <summary>
/// Checks GitHub Releases for a newer Rain Explorer, ported from the Windows build's UpdateService (same tag
/// rules: plain releases outrank pre-releases, only "-beta" pre-releases are offered and only with the beta
/// toggle on). Windows and Linux share release tags from 2.0.0 on, so a release is only offered here when it
/// carries a Linux package for this architecture and install kind. Downloads are verified against the
/// release's .sha256 file when there is one.
/// </summary>
public static class UpdateService
{
    private const string Owner = "Aseoriy";
    private const string Repo = "Rain-Explorer";
    private static readonly string ReleasesApi = $"https://api.github.com/repos/{Owner}/{Repo}/releases?per_page=30";
    private static readonly HttpClient Http = CreateClient();

    private static HttpClient CreateClient()
    {
        var client = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        // GitHub requires a User-Agent; without one the API returns 403.
        client.DefaultRequestHeaders.UserAgent.ParseAdd("RainExplorer-Updater/1.0");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    /// <summary>The running build's version (e.g. "2.0.0-beta-2"), without "+hash" metadata.</summary>
    public static string CurrentVersionString
    {
        get
        {
            string? info = Assembly.GetExecutingAssembly()
                .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                int plus = info.IndexOf('+');
                return plus >= 0 ? info[..plus] : info;
            }
            var v = Assembly.GetExecutingAssembly().GetName().Version;
            return v is null ? "0.0.0" : $"{v.Major}.{v.Minor}.{v.Build}";
        }
    }

    public static InstallKind CurrentInstallKind =>
        DetectInstallKind(Environment.GetEnvironmentVariable("APPIMAGE"), AppContext.BaseDirectory, XdgDirs.DataHome);

    /// <summary>Where install.sh puts Rain: $XDG_DATA_HOME/rain-explorer (~/.local/share/rain-explorer).</summary>
    public static string UserInstallDirectory => Path.Combine(XdgDirs.DataHome, "rain-explorer");

    internal static InstallKind DetectInstallKind(string? appImage, string baseDirectory, string? dataHome = null)
    {
        if (!string.IsNullOrWhiteSpace(appImage) && File.Exists(appImage)) return InstallKind.AppImage;
        string dir = baseDirectory.TrimEnd('/') + "/";
        if (dir.StartsWith("/opt/rain-explorer/", StringComparison.Ordinal)) return InstallKind.Deb;
        if (!string.IsNullOrWhiteSpace(dataHome)
            && string.Equals(dir, dataHome.TrimEnd('/') + "/rain-explorer/", StringComparison.Ordinal))
            return InstallKind.UserInstall;
        return InstallKind.Manual;
    }

    private static string ArchSuffix => RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "x64";
    private static string DebArch => RuntimeInformation.OSArchitecture == Architecture.Arm64 ? "arm64" : "amd64";

    /// <summary>
    /// The newest release strictly newer than this build that has a Linux package, or null when up to date,
    /// offline or the API answer is unusable.
    /// </summary>
    public static async Task<UpdateInfo?> CheckAsync(bool includeBeta, CancellationToken ct = default)
    {
        string json;
        try { json = await Http.GetStringAsync(ReleasesApi, ct).ConfigureAwait(false); }
        catch { return null; }
        return PickUpdate(json, CurrentVersionString, includeBeta, CurrentInstallKind, ArchSuffix, DebArch);
    }

    internal static UpdateInfo? PickUpdate(string json, string currentVersion, bool includeBeta, InstallKind kind,
        string archSuffix, string debArch)
    {
        UpdateInfo? best = null;
        Ver bestVer = Parse(currentVersion);
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            foreach (var rel in doc.RootElement.EnumerateArray())
            {
                if (rel.TryGetProperty("draft", out var d) && d.ValueKind == JsonValueKind.True) continue;
                bool githubPrerelease = rel.TryGetProperty("prerelease", out var p) && p.ValueKind == JsonValueKind.True;
                string tag = Str(rel, "tag_name");
                if (string.IsNullOrWhiteSpace(tag)) continue;

                Ver ver = Parse(tag);
                bool hasBetaTag = ver.HasPre && ver.PreLabel.Equals("beta", StringComparison.OrdinalIgnoreCase);
                bool isPrerelease = githubPrerelease || ver.HasPre;
                // Only the "-beta" channel is ever offered; other suffixes ("-Pre", "-linux-alpha") are not.
                if (ver.HasPre && !hasBetaTag) continue;
                if (isPrerelease && !includeBeta) continue;
                if (Compare(ver, bestVer) <= 0) continue;

                var (url, name, checksum) = PickLinuxAsset(rel, kind, archSuffix, debArch);
                if (url is null) continue;   // a Windows-only release: nothing to install here
                best = new UpdateInfo(Normalize(tag), tag, isPrerelease, Str(rel, "body"), Str(rel, "html_url"),
                    kind == InstallKind.Manual ? null : url, name, checksum);
                bestVer = ver;
            }
        }
        catch { return null; }
        return best;
    }

    private static (string? Url, string? Name, string? Checksum) PickLinuxAsset(
        JsonElement rel, InstallKind kind, string archSuffix, string debArch)
    {
        if (!rel.TryGetProperty("assets", out var assets) || assets.ValueKind != JsonValueKind.Array)
            return (null, null, null);
        string? appImage = null, appImageName = null, deb = null, debName = null, tar = null, tarName = null, sums = null;
        foreach (var a in assets.EnumerateArray())
        {
            string name = Str(a, "name");
            string url = Str(a, "browser_download_url");
            if (url.Length == 0) continue;
            if (name.EndsWith($"-linux-{archSuffix}.AppImage", StringComparison.Ordinal)) (appImage, appImageName) = (url, name);
            else if (name.EndsWith($"_{debArch}.deb", StringComparison.Ordinal)) (deb, debName) = (url, name);
            else if (name.EndsWith($"-linux-{archSuffix}.tar.gz", StringComparison.Ordinal)) (tar, tarName) = (url, name);
            else if (name.EndsWith($"-linux-{archSuffix}.sha256", StringComparison.Ordinal)) sums = url;
        }
        return kind switch
        {
            InstallKind.AppImage => (appImage, appImageName, sums),
            InstallKind.Deb => (deb, debName, sums),
            InstallKind.UserInstall => (tar, tarName, sums),
            // Manual installs just need to know a Linux build exists; the release page is opened.
            _ => (appImage ?? deb ?? tar, appImageName ?? debName ?? tarName, sums),
        };
    }

    /// <summary>
    /// Download the update next to <paramref name="directory"/> (staged, then renamed), verify its checksum
    /// and return the final path. Null on failure, cancellation or checksum mismatch.
    /// </summary>
    public static async Task<string?> DownloadAsync(UpdateInfo info, string directory, IProgress<double>? progress,
        CancellationToken ct = default)
    {
        if (!Uri.TryCreate(info.DownloadUrl, UriKind.Absolute, out Uri? uri) || !IsTrustedReleaseUrl(uri, allowAssetHost: false))
            return null;
        string? name = SafeAssetName(info.AssetName);
        if (name is null) return null;

        string dest = Path.Combine(directory, name);
        string partial = Path.Combine(directory, $".{name}.{Guid.NewGuid():N}.download");
        try
        {
            Directory.CreateDirectory(directory);
            using (HttpResponseMessage resp = await Http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false))
            {
                if (resp.RequestMessage?.RequestUri is not Uri final || !IsTrustedReleaseUrl(final, allowAssetHost: true))
                    return null;
                resp.EnsureSuccessStatusCode();
                long? total = resp.Content.Headers.ContentLength;
                await using Stream src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                await using var fs = new FileStream(partial, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                byte[] buffer = new byte[81920];
                long read = 0;
                int n;
                while ((n = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                {
                    await fs.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                    read += n;
                    if (total is > 0) progress?.Report((double)read / total.Value);
                }
            }

            if (!await ChecksumMatchesAsync(info, partial, name, ct).ConfigureAwait(false))
            {
                File.Delete(partial);
                return null;
            }
            File.Move(partial, dest, overwrite: true);
            progress?.Report(1.0);
            return dest;
        }
        catch
        {
            // Never leave a truncated package behind.
            try { File.Delete(partial); } catch { }
            return null;
        }
    }

    /// <summary>True when the release has no checksum file, or the file lists this asset with a matching hash.</summary>
    private static async Task<bool> ChecksumMatchesAsync(UpdateInfo info, string file, string assetName, CancellationToken ct)
    {
        if (!Uri.TryCreate(info.ChecksumUrl, UriKind.Absolute, out Uri? uri) || !IsTrustedReleaseUrl(uri, allowAssetHost: false))
            return true;
        string sums = await Http.GetStringAsync(uri, ct).ConfigureAwait(false);
        string? expected = ExpectedHash(sums, assetName);
        if (expected is null) return true;
        await using var stream = File.OpenRead(file);
        string actual = Convert.ToHexStringLower(await SHA256.HashDataAsync(stream, ct).ConfigureAwait(false));
        return string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// The hash for <paramref name="assetName"/> in sha256sum output. GitHub renames "~" in uploaded file
    /// names to ".", so both spellings match.
    /// </summary>
    internal static string? ExpectedHash(string sums, string assetName)
    {
        static string Canon(string s) => s.Replace('~', '.');
        foreach (string raw in sums.Split('\n'))
        {
            string line = raw.Trim();
            int space = line.IndexOf(' ');
            if (space != 64) continue;
            string fileName = line[space..].TrimStart(' ', '*');
            if (Canon(fileName) == Canon(assetName)) return line[..64].ToLowerInvariant();
        }
        return null;
    }

    /// <summary>
    /// Replace the running AppImage with the downloaded one (same folder, atomic rename) and keep the
    /// executable bit. Returns an error message, or null on success.
    /// </summary>
    public static string? ReplaceAppImage(string downloaded, string appImage)
    {
        try
        {
            File.SetUnixFileMode(downloaded, File.GetUnixFileMode(appImage) | UnixFileMode.UserExecute);
            File.Move(downloaded, appImage, overwrite: true);
            return null;
        }
        catch (Exception ex)
        {
            return ex.Message;
        }
    }

    /// <summary>Start the (replaced) AppImage; the caller then shuts this instance down.</summary>
    public static void Relaunch(string appImage)
    {
        var start = new ProcessStartInfo(appImage) { UseShellExecute = false, WorkingDirectory = XdgDirs.Home };
        ProcessLauncher.StartDetached(start);
    }

    // ===================== tarball (install.sh) installs =====================

    /// <summary>
    /// Unpack a downloaded release tarball into a hidden folder inside <paramref name="dataHome"/> (the same
    /// file system as the install, so the swap is a rename) and check it holds a Rain build. Returns the staged
    /// update, or an error message. The tarball is deleted either way.
    /// </summary>
    public static async Task<(StagedUpdate? Staged, string? Error)> StageUserInstallAsync(
        string tarball, string dataHome, CancellationToken ct = default)
    {
        string stage = Path.Combine(dataHome, $".rain-explorer-update-{Guid.NewGuid():N}");
        try
        {
            Directory.CreateDirectory(stage);
            string extract = Path.Combine(stage, "release");
            Directory.CreateDirectory(extract);
            await using (var file = File.OpenRead(tarball))
            await using (var gzip = new GZipStream(file, CompressionMode.Decompress))
            {
                // TarFile refuses entries and link targets that would land outside the destination.
                await TarFile.ExtractToDirectoryAsync(gzip, extract, overwriteFiles: false, ct).ConfigureAwait(false);
            }

            // build.sh packs one folder: rain-explorer-<version>-linux-<arch>/{app/, packaging/, install.sh}.
            string[] top = Directory.GetFileSystemEntries(extract);
            if (top.Length != 1 || !Directory.Exists(top[0]) || new DirectoryInfo(top[0]).LinkTarget is not null)
                return (Cleanup(stage), "The update package has an unexpected layout.");
            string release = top[0];
            string app = Path.Combine(release, "app");
            string exe = Path.Combine(app, "RainExplorer");
            if (!Directory.Exists(app) || new DirectoryInfo(app).LinkTarget is not null
                || !File.Exists(exe) || new FileInfo(exe).LinkTarget is not null)
                return (Cleanup(stage), "The update package doesn't contain Rain Explorer.");
            File.SetUnixFileMode(exe, File.GetUnixFileMode(exe) | UnixFileMode.UserRead | UnixFileMode.UserExecute);
            return (new StagedUpdate(stage, release), null);
        }
        catch (OperationCanceledException)
        {
            Cleanup(stage);
            throw;
        }
        catch (Exception ex)
        {
            return (Cleanup(stage), $"Couldn't unpack the update: {ex.Message}");
        }
        finally
        {
            try { File.Delete(tarball); } catch { }
        }

        static StagedUpdate? Cleanup(string dir)
        {
            try { Directory.Delete(dir, recursive: true); } catch { }
            return null;
        }
    }

    /// <summary>
    /// Remove update folders left behind when Rain was killed between unpacking and restarting (or a swap was
    /// interrupted). Only folders older than an hour, so an update that's finishing right now is left alone.
    /// </summary>
    public static void CleanupStaleUpdates(string dataHome)
    {
        try
        {
            if (!Directory.Exists(dataHome)) return;
            DateTime cutoff = DateTime.UtcNow.AddHours(-1);
            foreach (string pattern in new[] { ".rain-explorer-update-*", ".rain-explorer-old-*" })
                foreach (string dir in Directory.EnumerateDirectories(dataHome, pattern))
                {
                    var info = new DirectoryInfo(dir);
                    if (info.LinkTarget is null && info.LastWriteTimeUtc < cutoff)
                        try { info.Delete(recursive: true); } catch { }
                }
        }
        catch { }
    }

    /// <summary>
    /// Start the detached helper that waits for process <paramref name="pid"/> (this Rain) to exit, swaps the
    /// staged build into <paramref name="appDirectory"/>, refreshes the menu entry and icons the way install.sh
    /// does, and starts Rain again. Called from the app's Exit handler, once shutting down can't be cancelled.
    /// </summary>
    public static void StartUserInstall(StagedUpdate staged, int pid, string appDirectory, string dataHome,
        string binDirectory, string logFile, string? relaunch = null)
    {
        string script = Path.Combine(staged.StageDirectory, "finish-update.sh");
        File.WriteAllText(script, FinishUpdateScript);
        File.SetUnixFileMode(script, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        try { Directory.CreateDirectory(Path.GetDirectoryName(logFile)!); } catch { }

        // setsid puts the helper in its own session, so nothing that tears down Rain's session takes it along.
        string? setsid = ProcessLauncher.FindExecutable("setsid");
        var start = new ProcessStartInfo(setsid ?? "/bin/bash")
        {
            UseShellExecute = false,
            WorkingDirectory = XdgDirs.Home,
        };
        if (setsid is not null) start.ArgumentList.Add("/bin/bash");
        start.ArgumentList.Add(script);
        foreach (string arg in new[]
                 {
                     pid.ToString(System.Globalization.CultureInfo.InvariantCulture), staged.StageDirectory,
                     staged.ReleaseDirectory, appDirectory, dataHome, binDirectory, logFile,
                     relaunch ?? Path.Combine(appDirectory, "RainExplorer"),
                 })
            start.ArgumentList.Add(arg);
        ProcessLauncher.StartDetached(start);
    }

    /// <summary>
    /// The swap, as a shell script so it runs after Rain's process (and every file it has open) is gone.
    /// Mirrors packaging/install.sh; keep the menu entry and icon steps in sync with it.
    /// </summary>
    internal const string FinishUpdateScript = """
        #!/bin/bash
        # Written by Rain Explorer's updater: finish installing an update once Rain has exited.
        set -u
        pid="$1" stage="$2" release="$3" app_dir="$4" data="$5" bin_dir="$6" log="$7" relaunch="$8"
        exec >>"$log" 2>&1 </dev/null
        echo "== $(date '+%F %T') updating Rain Explorer in $app_dir"

        start_rain() {
            cd "$HOME" 2>/dev/null || cd /
            if [[ -x "$relaunch" ]]; then setsid "$relaunch" >/dev/null 2>&1 & fi
        }

        # Wait up to a minute for Rain to close. If it's still open, leave everything as it was.
        for _ in $(seq 600); do kill -0 "$pid" 2>/dev/null || break; sleep 0.1; done
        if kill -0 "$pid" 2>/dev/null; then
            echo "Rain (pid $pid) didn't exit; update not installed."
            rm -rf "$stage"; exit 1
        fi

        old="$data/.rain-explorer-old-$$"
        if [[ -e "$app_dir" ]] && ! mv -T "$app_dir" "$old"; then
            echo "Couldn't move the old build aside; update not installed."
            rm -rf "$stage"; start_rain; exit 1
        fi
        if ! mv -T "$release/app" "$app_dir"; then
            echo "Couldn't move the new build in; putting the old one back."
            [[ -e "$old" ]] && mv -T "$old" "$app_dir"
            rm -rf "$stage"; start_rain; exit 1
        fi
        chmod +x "$app_dir/RainExplorer"

        # Same desktop integration as install.sh.
        mkdir -p "$bin_dir" "$data/applications"
        ln -sfn "$app_dir/RainExplorer" "$bin_dir/rain-explorer"
        icon_root="$data/icons/hicolor"
        for icon in "$release"/packaging/icons/rain-explorer-*.png; do
            [[ -f "$icon" ]] || continue
            size="$(basename "$icon" .png)"; size="${size##*-}"
            mkdir -p "$icon_root/${size}x${size}/apps"
            cp "$icon" "$icon_root/${size}x${size}/apps/rain-explorer.png"
        done
        if [[ -f "$release/packaging/rain-explorer.desktop" ]]; then
            sed "s#^Exec=rain-explorer#Exec=$app_dir/RainExplorer#" "$release/packaging/rain-explorer.desktop" \
                > "$data/applications/rain-explorer.desktop"
        fi
        command -v update-desktop-database >/dev/null && update-desktop-database "$data/applications" 2>/dev/null
        command -v gtk-update-icon-cache >/dev/null && gtk-update-icon-cache -q -t "$icon_root" 2>/dev/null
        command -v kbuildsycoca6 >/dev/null && kbuildsycoca6 >/dev/null 2>&1

        rm -rf "$old" "$stage"
        echo "Installed. Starting Rain."
        start_rain
        exit 0
        """;

    // ===================== .deb installs =====================

    /// <summary>
    /// Install a downloaded .deb with <c>pkexec apt-get install</c>; the desktop's polkit agent asks for the
    /// password. Returns (true, null) on success, (false, null) when there's no pkexec/apt-get or the user
    /// closed the password prompt (the caller falls back to the software installer), or (false, error).
    /// </summary>
    public static async Task<(bool Installed, string? Error)> InstallDebAsync(string debPath, CancellationToken ct = default)
    {
        string? pkexec = ProcessLauncher.FindExecutable("pkexec");
        string? apt = ProcessLauncher.FindExecutable("apt-get");
        if (pkexec is null || apt is null || !Path.IsPathFullyQualified(debPath)) return (false, null);

        var start = new ProcessStartInfo(pkexec)
        {
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(debPath) ?? "/",
        };
        foreach (string arg in new[] { apt, "install", "-y", debPath })
            start.ArgumentList.Add(arg);
        start.Environment["DEBIAN_FRONTEND"] = "noninteractive";
        try
        {
            using var process = Process.Start(start);
            if (process is null) return (false, null);
            Task<string> stdout = process.StandardOutput.ReadToEndAsync(CancellationToken.None);
            Task<string> stderr = process.StandardError.ReadToEndAsync(CancellationToken.None);
            // Not cancellable once started: stopping apt halfway would leave dpkg locked or half-configured.
            await process.WaitForExitAsync(CancellationToken.None).ConfigureAwait(false);
            await Task.WhenAll(stdout, stderr).ConfigureAwait(false);
            // 126: the password prompt was dismissed. 127: no polkit agent could ask.
            if (process.ExitCode is 126 or 127) return (false, null);
            if (process.ExitCode == 0) return (true, null);
            string detail = LastLine(stderr.Result) ?? LastLine(stdout.Result) ?? $"exit code {process.ExitCode}";
            return (false, detail);
        }
        catch (Exception ex)
        {
            return (false, ex.Message);
        }

        static string? LastLine(string text) =>
            text.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .LastOrDefault(l => !l.StartsWith("W:", StringComparison.Ordinal) && !l.StartsWith("N:", StringComparison.Ordinal));
    }

    public static void OpenUrl(string url)
    {
        try { ProcessLauncher.OpenDefault(url); } catch { }
    }

    // ===================== helpers (shared with the Windows build) =====================

    private static string Str(JsonElement e, string prop) =>
        e.TryGetProperty(prop, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() ?? "" : "";

    private static string? SafeAssetName(string? assetName)
    {
        if (string.IsNullOrWhiteSpace(assetName)) return null;
        string name = assetName.Trim();
        if (name is "." or ".." || name.StartsWith('.') || Path.GetFileName(name) != name || name.Contains('\0'))
            return null;
        return name;
    }

    private static bool IsTrustedReleaseUrl(Uri uri, bool allowAssetHost)
    {
        if (!uri.IsAbsoluteUri || uri.Scheme != Uri.UriSchemeHttps) return false;
        if (uri.Host.Equals("github.com", StringComparison.OrdinalIgnoreCase))
            return uri.AbsolutePath.StartsWith($"/{Owner}/{Repo}/releases/download/", StringComparison.OrdinalIgnoreCase);
        if (!allowAssetHost) return false;
        return uri.Host.Equals("release-assets.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
               || uri.Host.Equals("github-releases.githubusercontent.com", StringComparison.OrdinalIgnoreCase)
               || uri.Host.Equals("objects.githubusercontent.com", StringComparison.OrdinalIgnoreCase);
    }

    private readonly record struct Ver(int Major, int Minor, int Patch, string PreLabel, int PreNum, bool HasPre, bool HasPreNum);

    private static string Normalize(string tag) => tag.TrimStart('v', 'V').Trim();

    private static Ver Parse(string tag)
    {
        string s = Normalize(tag);
        string core = s, pre = "";
        int dash = s.IndexOf('-');
        if (dash >= 0) { core = s[..dash]; pre = s[(dash + 1)..]; }
        var parts = core.Split('.');
        int major = PartInt(parts, 0), minor = PartInt(parts, 1), patch = PartInt(parts, 2);
        bool hasPre = pre.Length > 0;
        string label = pre;
        int num = 0;
        bool hasNum = false;
        if (hasPre)
        {
            // "beta-2", "beta.2" and "beta2" all mean label "beta", number 2.
            int i = pre.Length;
            while (i > 0 && char.IsDigit(pre[i - 1])) i--;
            if (i < pre.Length && int.TryParse(pre.AsSpan(i), out num)) hasNum = true;
            label = pre[..i].TrimEnd('-', '.', '_');
        }
        return new Ver(major, minor, patch, label, num, hasPre, hasNum);
    }

    private static int PartInt(string[] parts, int i) => i < parts.Length && int.TryParse(parts[i], out int v) ? v : 0;

    /// <summary>&gt;0 if a is newer than b, &lt;0 if older, 0 if equal.</summary>
    private static int Compare(Ver a, Ver b)
    {
        int c = a.Major.CompareTo(b.Major); if (c != 0) return c;
        c = a.Minor.CompareTo(b.Minor); if (c != 0) return c;
        c = a.Patch.CompareTo(b.Patch); if (c != 0) return c;
        if (a.HasPre != b.HasPre) return a.HasPre ? -1 : 1;   // a release outranks its pre-releases
        if (!a.HasPre) return 0;
        c = string.Compare(a.PreLabel, b.PreLabel, StringComparison.OrdinalIgnoreCase);
        if (c != 0) return c;
        if (a.HasPreNum != b.HasPreNum) return a.HasPreNum ? 1 : -1;
        return a.PreNum.CompareTo(b.PreNum);
    }
}
