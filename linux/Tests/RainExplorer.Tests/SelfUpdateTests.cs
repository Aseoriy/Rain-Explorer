using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using RainExplorer.Services;
using Xunit;

namespace RainExplorer.Tests;

/// <summary>
/// Self-update for install.sh (tarball) installs: unpacking a release next to the install, and the helper
/// script that swaps it in after Rain exits. Everything runs in temporary folders; nothing touches the real
/// ~/.local/share/rain-explorer.
/// </summary>
public sealed class SelfUpdateTests
{
    private const string Top = "rain-explorer-9.9.9-linux-x64";

    /// <summary>A tarball shaped like build.sh's output, with an optional extra entry.</summary>
    private static string MakeTarball(string folder, string version = "new", bool includeApp = true,
        Action<TarWriter>? extra = null)
    {
        string path = Path.Combine(folder, $"{Top}.tar.gz");
        using var file = File.Create(path);
        using var gzip = new GZipStream(file, CompressionLevel.Fastest);
        using var tar = new TarWriter(gzip, TarEntryFormat.Pax);
        void Dir(string name) => tar.WriteEntry(new PaxTarEntry(TarEntryType.Directory, name)
            { Mode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute });
        void FileEntry(string name, string text, UnixFileMode mode)
        {
            var e = new PaxTarEntry(TarEntryType.RegularFile, name)
                { Mode = mode, DataStream = new MemoryStream(System.Text.Encoding.UTF8.GetBytes(text)) };
            tar.WriteEntry(e);
        }
        const UnixFileMode rw = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        Dir($"{Top}/");
        if (includeApp)
        {
            Dir($"{Top}/app/");
            FileEntry($"{Top}/app/RainExplorer", "#!/bin/sh\n", rw);   // no exec bit: staging must add it
            FileEntry($"{Top}/app/version.txt", version, rw);
        }
        Dir($"{Top}/packaging/");
        Dir($"{Top}/packaging/icons/");
        FileEntry($"{Top}/packaging/icons/rain-explorer-48.png", "png48", rw);
        FileEntry($"{Top}/packaging/rain-explorer.desktop", "[Desktop Entry]\nName=Rain Explorer\nExec=rain-explorer %U\n", rw);
        FileEntry($"{Top}/install.sh", "#!/bin/sh\n", rw | UnixFileMode.UserExecute);
        extra?.Invoke(tar);
        return path;
    }

    [Fact]
    public async Task TarballIsUnpackedNextToTheInstall()
    {
        string root = TestEnvironment.NewFolder("stage-ok");
        string data = Path.Combine(root, "share");
        string tarball = MakeTarball(root);

        var (staged, error) = await UpdateService.StageUserInstallAsync(tarball, data);

        Assert.Null(error);
        Assert.NotNull(staged);
        Assert.Equal(data, Path.GetDirectoryName(staged.StageDirectory));   // same file system as the install
        Assert.StartsWith(".rain-explorer-update-", Path.GetFileName(staged.StageDirectory));
        string exe = Path.Combine(staged.ReleaseDirectory, "app", "RainExplorer");
        Assert.True(File.Exists(exe));
        Assert.True(File.GetUnixFileMode(exe).HasFlag(UnixFileMode.UserExecute));
        Assert.False(File.Exists(tarball));   // the download is removed once unpacked
    }

    [Fact]
    public async Task TarballWithoutRainIsRejectedAndCleanedUp()
    {
        string root = TestEnvironment.NewFolder("stage-bad");
        string data = Path.Combine(root, "share");
        string tarball = MakeTarball(root, includeApp: false);

        var (staged, error) = await UpdateService.StageUserInstallAsync(tarball, data);

        Assert.Null(staged);
        Assert.NotNull(error);
        Assert.Empty(Directory.EnumerateFileSystemEntries(data));
    }

    [Fact]
    public async Task TarballEntriesCannotEscapeTheStagingFolder()
    {
        string root = TestEnvironment.NewFolder("stage-escape");
        string data = Path.Combine(root, "share");
        string tarball = MakeTarball(root, extra: tar =>
            tar.WriteEntry(new PaxTarEntry(TarEntryType.SymbolicLink, $"{Top}/evil") { LinkName = "/etc/passwd" }));

        var (staged, error) = await UpdateService.StageUserInstallAsync(tarball, data);

        Assert.Null(staged);
        Assert.NotNull(error);
        Assert.Empty(Directory.EnumerateFileSystemEntries(data));
    }

    [Fact]
    public async Task HelperSwapsTheBuildInAndRestartsRain()
    {
        string root = TestEnvironment.NewFolder("finish-ok");
        string data = Path.Combine(root, "share");
        string bin = Path.Combine(root, "bin");
        string appDir = Path.Combine(data, "rain-explorer");
        Directory.CreateDirectory(appDir);
        File.WriteAllText(Path.Combine(appDir, "version.txt"), "old");
        File.WriteAllText(Path.Combine(appDir, "stale-file.dll"), "old only");

        var (staged, _) = await UpdateService.StageUserInstallAsync(MakeTarball(root), data);
        Assert.NotNull(staged);
        string marker = Path.Combine(root, "relaunched");
        string relaunch = Path.Combine(root, "relaunch.sh");
        File.WriteAllText(relaunch, $"#!/bin/sh\ntouch '{marker}'\n");
        File.SetUnixFileMode(relaunch, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        string log = Path.Combine(root, "log", "update.log");

        int pid = await ExitedPid();
        UpdateService.StartUserInstall(staged, pid, appDir, data, bin, log, relaunch);

        Assert.True(await WaitFor(() => File.Exists(marker)), File.Exists(log) ? File.ReadAllText(log) : "no log");
        Assert.Equal("new", File.ReadAllText(Path.Combine(appDir, "version.txt")));
        Assert.False(File.Exists(Path.Combine(appDir, "stale-file.dll")));   // a clean swap, not a merge
        Assert.True(File.GetUnixFileMode(Path.Combine(appDir, "RainExplorer")).HasFlag(UnixFileMode.UserExecute));
        Assert.False(Directory.Exists(staged.StageDirectory));
        Assert.Empty(Directory.EnumerateDirectories(data, ".rain-explorer-*"));
        Assert.Equal(Path.Combine(appDir, "RainExplorer"), new FileInfo(Path.Combine(bin, "rain-explorer")).LinkTarget);
        Assert.Equal("png48", File.ReadAllText(Path.Combine(data, "icons", "hicolor", "48x48", "apps", "rain-explorer.png")));
        Assert.Contains($"Exec={appDir}/RainExplorer %U",
            File.ReadAllText(Path.Combine(data, "applications", "rain-explorer.desktop")));
        Assert.Contains("Installed.", File.ReadAllText(log));
    }

    [Fact]
    public async Task HelperPutsTheOldBuildBackWhenTheSwapFails()
    {
        string root = TestEnvironment.NewFolder("finish-fail");
        string data = Path.Combine(root, "share");
        string appDir = Path.Combine(data, "rain-explorer");
        Directory.CreateDirectory(appDir);
        File.WriteAllText(Path.Combine(appDir, "version.txt"), "old");

        var (staged, _) = await UpdateService.StageUserInstallAsync(MakeTarball(root), data);
        Assert.NotNull(staged);
        Directory.Delete(Path.Combine(staged.ReleaseDirectory, "app"), recursive: true);   // the move in will fail
        string log = Path.Combine(root, "update.log");
        string marker = Path.Combine(root, "relaunched");
        string relaunch = Path.Combine(root, "relaunch.sh");
        File.WriteAllText(relaunch, $"#!/bin/sh\ntouch '{marker}'\n");
        File.SetUnixFileMode(relaunch, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);

        UpdateService.StartUserInstall(staged, await ExitedPid(), appDir, data, Path.Combine(root, "bin"), log, relaunch);

        Assert.True(await WaitFor(() => File.Exists(marker)), File.Exists(log) ? File.ReadAllText(log) : "no log");
        Assert.Equal("old", File.ReadAllText(Path.Combine(appDir, "version.txt")));
        Assert.False(Directory.Exists(staged.StageDirectory));
        Assert.Contains("putting the old one back", File.ReadAllText(log));
    }

    [Fact]
    public void OldUpdateFoldersAreCleanedUp()
    {
        string data = TestEnvironment.NewFolder("cleanup");
        string stale = Directory.CreateDirectory(Path.Combine(data, ".rain-explorer-update-old")).FullName;
        string fresh = Directory.CreateDirectory(Path.Combine(data, ".rain-explorer-update-new")).FullName;
        string install = Directory.CreateDirectory(Path.Combine(data, "rain-explorer")).FullName;
        Directory.SetLastWriteTimeUtc(stale, DateTime.UtcNow.AddHours(-3));
        Directory.SetLastWriteTimeUtc(install, DateTime.UtcNow.AddHours(-3));

        UpdateService.CleanupStaleUpdates(data);

        Assert.False(Directory.Exists(stale));
        Assert.True(Directory.Exists(fresh));     // might be an update finishing right now
        Assert.True(Directory.Exists(install));   // never the install itself
    }

    [Fact]
    public void HelperScriptIsValidBash()
    {
        string script = Path.Combine(TestEnvironment.NewFolder("bash-n"), "finish-update.sh");
        File.WriteAllText(script, UpdateService.FinishUpdateScript);
        using var bash = Process.Start(new ProcessStartInfo("/bin/bash", ["-n", script]) { RedirectStandardError = true })!;
        string err = bash.StandardError.ReadToEnd();
        bash.WaitForExit();
        Assert.True(bash.ExitCode == 0, err);
        Assert.StartsWith("#!/bin/bash", UpdateService.FinishUpdateScript);
    }

    /// <summary>The pid of a process that has already exited, standing in for Rain after shutdown.</summary>
    private static async Task<int> ExitedPid()
    {
        using var p = Process.Start(new ProcessStartInfo("/bin/true"))!;
        await p.WaitForExitAsync();
        return p.Id;
    }

    private static async Task<bool> WaitFor(Func<bool> condition, int seconds = 15)
    {
        var until = DateTime.UtcNow.AddSeconds(seconds);
        while (DateTime.UtcNow < until)
        {
            if (condition()) return true;
            await Task.Delay(50);
        }
        return condition();
    }
}
