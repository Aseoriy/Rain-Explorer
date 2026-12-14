using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Layout;
using Avalonia.Media;
using RainExplorer.Services;

namespace RainExplorer.Views;

/// <summary>
/// "Update available" dialog, ported from the Windows build. What the main button does depends on how Rain
/// was installed: an AppImage is replaced in place and restarted; an install.sh (tarball) install is unpacked,
/// swapped in after Rain exits and restarted; a .deb is installed through polkit (or, without it, opened with
/// the system's package installer); other copies open the release page.
/// </summary>
public sealed class UpdateDialog : DialogWindow
{
    private readonly UpdateInfo _info;
    private readonly InstallKind _kind = UpdateService.CurrentInstallKind;
    private readonly TextBlock _status;
    private readonly ProgressBar _progress;
    private readonly Button _primary;
    private readonly Button _skip;
    private readonly Button _later;
    private CancellationTokenSource? _cts;
    private bool _installing;   // apt is running: the dialog can't be closed or cancelled

    private UpdateDialog(UpdateInfo info) : base("Update available", "download", width: 500)
    {
        _info = info;
        var body = new StackPanel();
        body.Children.Add(Message(
            $"Rain Explorer {info.Version}{(info.IsPrerelease ? " (beta)" : "")} is available. "
            + $"You have {UpdateService.CurrentVersionString}.", "Text"));

        if (!string.IsNullOrWhiteSpace(info.Notes))
        {
            var notes = new SelectableTextBlock
            {
                Text = info.Notes.Trim(),
                TextWrapping = TextWrapping.Wrap,
                FontSize = 12,
            };
            notes.Bind(SelectableTextBlock.ForegroundProperty, notes.GetResourceObservable("TextDim"));
            var scroller = new ScrollViewer { Content = notes, MaxHeight = 260, Padding = new Thickness(12, 10) };
            var frame = new Border
            {
                Child = scroller,
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(8),
                Margin = new Thickness(0, 8, 0, 0),
            };
            frame.Bind(Border.BackgroundProperty, frame.GetResourceObservable("Glass2"));
            frame.Bind(Border.BorderBrushProperty, frame.GetResourceObservable("Line1"));
            body.Children.Add(frame);
        }

        _progress = new ProgressBar
        {
            Minimum = 0, Maximum = 1, Height = 6, IsVisible = false,
            Margin = new Thickness(0, 12, 0, 0), HorizontalAlignment = HorizontalAlignment.Stretch,
        };
        _status = Message(_kind switch
        {
            InstallKind.AppImage => "Rain will replace this AppImage and restart.",
            InstallKind.UserInstall => "Rain will download the update, install it and restart.",
            InstallKind.Deb => "Rain will download the update and ask for your password to install it, then restart.",
            _ => "This copy of Rain can't update itself. The release page will open so you can download it.",
        }, "TextMuted", top: 12);
        body.Children.Add(_progress);
        body.Children.Add(_status);
        Body = body;

        _skip = AddButton("Skip this version", () =>
        {
            SettingsStore.Instance.Settings.SkippedUpdateVersion = _info.Version;
            SettingsStore.Instance.Flush();
            Finish(null);
        }, DialogButtonKind.Ghost);
        _later = AddButton("Later", () =>
        {
            _cts?.Cancel();
            Finish(null);
        });
        _primary = AddButton(_kind switch
        {
            InstallKind.AppImage or InstallKind.UserInstall => "Update and restart",
            InstallKind.Deb => "Install and restart",
            _ => "Open release page",
        }, () => _ = Run(), DialogButtonKind.Primary, isDefault: true);
        Closing += (_, e) =>
        {
            if (_installing) e.Cancel = true;
            else _cts?.Cancel();
        };
    }

    public static Task ShowFor(UpdateInfo info, Window? owner) => new UpdateDialog(info).ShowFor<object>(owner);

    private async Task Run()
    {
        if (_kind == InstallKind.Manual || _info.DownloadUrl is null)
        {
            UpdateService.OpenUrl(_info.HtmlUrl);
            Finish(null);
            return;
        }

        string? appImage = Environment.GetEnvironmentVariable("APPIMAGE");
        string directory = _kind switch
        {
            InstallKind.AppImage when appImage is not null => Path.GetDirectoryName(appImage) ?? XdgDirs.Downloads,
            InstallKind.UserInstall => Path.Combine(XdgDirs.CacheHome, "rain-explorer", "updates"),
            _ => XdgDirs.Downloads,
        };

        _cts = new CancellationTokenSource();
        _primary.IsEnabled = false;
        _skip.IsEnabled = false;
        _later.Content = "Cancel";
        _progress.IsVisible = true;
        _progress.IsIndeterminate = false;
        _progress.Value = 0;
        _status.Text = "Downloading…";
        var progress = new Progress<double>(v => _progress.Value = v);

        string? file = await UpdateService.DownloadAsync(_info, directory, progress, _cts.Token);
        if (_cts.IsCancellationRequested) return;
        if (file is null)
        {
            Failed("The download failed or didn't match its checksum. Nothing was changed.");
            return;
        }

        switch (_kind)
        {
            case InstallKind.AppImage when appImage is not null:
                if (UpdateService.ReplaceAppImage(file, appImage) is { } error)
                {
                    try { File.Delete(file); } catch { }
                    Failed($"Couldn't replace the AppImage: {error}");
                    return;
                }
                Restart(relaunch: appImage);
                return;

            case InstallKind.UserInstall:
                await InstallTarball(file);
                return;

            case InstallKind.Deb:
                await InstallDeb(file);
                return;

            default:
                Failed("This copy of Rain can't install updates itself.");
                return;
        }
    }

    private async Task InstallTarball(string file)
    {
        _status.Text = "Unpacking…";
        _progress.IsIndeterminate = true;
        StagedUpdate? staged;
        string? error;
        try
        {
            (staged, error) = await UpdateService.StageUserInstallAsync(file, XdgDirs.DataHome, _cts!.Token);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        if (staged is null)
        {
            Failed(error ?? "Couldn't unpack the update. Nothing was changed.");
            return;
        }
        // The swap itself happens after exit, so no file of this running copy is replaced under it.
        App.PendingUserInstall = staged;
        Restart(relaunch: null);
    }

    private async Task InstallDeb(string file)
    {
        _installing = true;
        _later.IsEnabled = false;
        _progress.IsIndeterminate = true;
        _status.Text = "Waiting for your password, then installing…";
        var (installed, error) = await UpdateService.InstallDebAsync(file);
        _installing = false;
        _later.IsEnabled = true;

        if (installed)
        {
            try { File.Delete(file); } catch { }
            Restart(relaunch: Path.Combine(AppContext.BaseDirectory, "RainExplorer"));
            return;
        }
        if (error is not null)
        {
            Failed($"The install didn't finish: {error}. You can also run: sudo apt install \"{file}\"");
            return;
        }

        // No pkexec/apt-get, or the password prompt was closed: hand the package to the software installer.
        try
        {
            ProcessLauncher.OpenDefault(file);
            _status.Text = $"Downloaded to {file}. Finish the install in your software installer "
                           + $"(or run: sudo apt install \"{file}\"), then restart Rain.";
        }
        catch (Exception ex)
        {
            _status.Text = $"Downloaded to {file}, but no installer could open it ({ex.Message}). "
                           + $"Install it with: sudo apt install \"{file}\"";
        }
        _progress.IsVisible = false;
        _later.Content = "Close";
    }

    private void Restart(string? relaunch)
    {
        _status.Text = "Updated. Restarting…";
        if (relaunch is not null) App.RelaunchOnExit = relaunch;
        if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
            desktop.Shutdown();
    }

    private void Failed(string message)
    {
        _status.Text = $"⚠️ {message}";
        _progress.IsVisible = false;
        _progress.IsIndeterminate = false;
        _primary.IsEnabled = true;
        _skip.IsEnabled = true;
        _later.Content = "Later";
    }
}
