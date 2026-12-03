using System.Diagnostics;
using System.IO;
using System.Net.Http;
using System.Reflection;
using System.Windows;
using LanMirror.Core.Services;
using LanMirror.Core.Updates;
using LanMirror.Infrastructure;
using LanMirror.Localization;
using Microsoft.Win32;

namespace LanMirror.Services;

public enum UpdateState
{
    Idle,
    Checking,
    UpToDate,
    Available,
    Downloading,
    Downloaded,
    Failed,
}

/// <summary>
/// Checks LanMirror releases on GitHub and downloads the file matching this build:
/// the MSI for an installed copy, the standalone zip for a single-file exe, the plain zip otherwise.
/// Release files are produced by .github/workflows/release.yml.
/// </summary>
public sealed class UpdateService : ObservableObject
{
    public const string Owner = "alexsys87";
    public const string Repository = "LanMirror";

    /// <summary>A silent check at startup happens at most this often.</summary>
    private static readonly TimeSpan AutomaticCheckInterval = TimeSpan.FromHours(20);

    private static readonly HttpClient Http = CreateHttpClient();

    private readonly BuildVariant _variant = BuildVariant.Detect();
    private CancellationTokenSource? _cts;

    private UpdateState _state;
    private UpdateCheckResult? _lastCheck;
    private string _statusText = string.Empty;
    private double _progress;
    private bool _isProgressIndeterminate;
    private DownloadedUpdate? _download;

    /// <summary>Raised on the UI thread when a check (also a silent one) finds a newer release.</summary>
    public event EventHandler? UpdateFound;

    public static Version CurrentVersion => Assembly.GetExecutingAssembly().GetName().Version ?? new Version(0, 0);

    public UpdateState State
    {
        get => _state;
        private set
        {
            if (!Set(ref _state, value)) return;
            OnPropertyChanged(nameof(IsBusy));
            OnPropertyChanged(nameof(CanDownload));
            OnPropertyChanged(nameof(HasDownload));
            OnPropertyChanged(nameof(CanInstall));
            OnPropertyChanged(nameof(HasRelease));
        }
    }

    public UpdateCheckResult? LastCheck
    {
        get => _lastCheck;
        private set
        {
            if (!Set(ref _lastCheck, value)) return;
            OnPropertyChanged(nameof(CanDownload));
            OnPropertyChanged(nameof(HasRelease));
        }
    }

    public string StatusText { get => _statusText; private set => Set(ref _statusText, value); }

    public double Progress { get => _progress; private set => Set(ref _progress, value); }

    public bool IsProgressIndeterminate { get => _isProgressIndeterminate; private set => Set(ref _isProgressIndeterminate, value); }

    public DownloadedUpdate? Download
    {
        get => _download;
        private set
        {
            if (!Set(ref _download, value)) return;
            OnPropertyChanged(nameof(HasDownload));
            OnPropertyChanged(nameof(CanInstall));
            OnPropertyChanged(nameof(CanDownload));
        }
    }

    /// <summary>Name of the release file this copy of LanMirror updates from.</summary>
    public string AssetName => _variant.AssetName;

    /// <summary>This copy was installed by the MSI, so the update is installed by the MSI too.</summary>
    public bool IsInstaller => _variant.IsInstaller;

    public bool IsBusy => State is UpdateState.Checking or UpdateState.Downloading;

    /// <summary>A newer release has a file for this build and it is not downloaded yet.</summary>
    public bool CanDownload => LastCheck?.IsUpdateAvailable == true && State is (UpdateState.Available or UpdateState.Failed) && Download is null;

    public bool HasDownload => State == UpdateState.Downloaded && Download is not null;

    /// <summary>The downloaded file is an installer that can be started from the program.</summary>
    public bool CanInstall => HasDownload && IsInstaller;

    /// <summary>There is a newer release to show (release notes link, badge).</summary>
    public bool HasRelease => LastCheck?.IsNewerVersionAvailable == true;

    private static AppSettings A => App.Config.Config.App;

    public bool CheckAutomatically
    {
        get => A.CheckForUpdates;
        set
        {
            if (A.CheckForUpdates == value) return;
            A.CheckForUpdates = value;
            App.Config.SaveSoon();
            OnPropertyChanged();
        }
    }

    public bool IncludePrereleases
    {
        get => A.IncludePrereleaseUpdates;
        set
        {
            if (A.IncludePrereleaseUpdates == value) return;
            A.IncludePrereleaseUpdates = value;
            App.Config.SaveSoon();
            OnPropertyChanged();
        }
    }

    /// <summary>Startup check: silent on failure, skipped when turned off or done recently.</summary>
    public async Task CheckOnStartupAsync()
    {
        var last = A.LastUpdateCheck;
        var now = DateTimeOffset.UtcNow;
        if (!CheckAutomatically || (last is { } at && now - at < AutomaticCheckInterval && at <= now))
        {
            return;
        }

        await CheckAsync(silent: true);
    }

    public async Task CheckAsync(bool silent = false)
    {
        if (IsBusy) return;

        var cts = BeginOperation();
        State = UpdateState.Checking;
        StatusText = Loc.T("Update_Checking");
        IsProgressIndeterminate = true;
        Download = null;
        try
        {
            var check = await CreateUpdater().CheckForUpdateAsync(a => string.Equals(a.Name, _variant.AssetName, StringComparison.OrdinalIgnoreCase), cts.Token);
            A.LastUpdateCheck = DateTimeOffset.UtcNow;
            App.Config.SaveSoon();
            LastCheck = check;
            if (check.IsUpdateAvailable)
            {
                State = UpdateState.Available;
                StatusText = Loc.F("Update_Available", FormatVersion(check.Latest!), Format.Size(check.Asset!.Size, Loc.Language));
            }
            else if (check.IsNewerVersionAvailable)
            {
                // Newer, but without a file for this build: offer the release page only.
                State = UpdateState.Available;
                StatusText = Loc.F("Update_AvailableNoAsset", FormatVersion(check.Latest!), _variant.AssetName);
            }
            else
            {
                State = UpdateState.UpToDate;
                StatusText = Loc.F("Update_UpToDate", CurrentVersion.ToString(3));
            }

            if (check.IsNewerVersionAvailable)
            {
                App.Log.Add(LogLevel.Info, Loc.F("Update_Log_Found", FormatVersion(check.Latest!)));
                UpdateFound?.Invoke(this, EventArgs.Empty);
            }
        }
        catch (Exception ex) when (ex is GitHubUpdateException or HttpRequestException or IOException or OperationCanceledException)
        {
            State = silent ? UpdateState.Idle : UpdateState.Failed;
            StatusText = silent ? string.Empty : ex is OperationCanceledException ? Loc.T("Update_Cancelled") : Loc.F("Update_CheckFailed", ex.Message);
            if (ex is not OperationCanceledException) App.Log.Add(LogLevel.Warning, Loc.F("Update_CheckFailed", ex.Message));
        }
        finally
        {
            EndOperation(cts);
        }
    }

    public async Task DownloadAsync()
    {
        if (IsBusy || LastCheck is not { IsUpdateAvailable: true, Latest: { } release, Asset: { } asset }) return;

        var cts = BeginOperation();
        State = UpdateState.Downloading;
        Progress = 0;
        IsProgressIndeterminate = asset.Size <= 0;
        StatusText = Loc.F("Update_Downloading", asset.Name);
        var progress = new Progress<UpdateDownloadProgress>(p =>
        {
            // Reports are posted to the UI thread and may arrive after the download has finished.
            if (State == UpdateState.Downloading && p.Fraction is { } fraction)
            {
                IsProgressIndeterminate = false;
                Progress = fraction * 100;
                StatusText = Loc.F("Update_DownloadingProgress", asset.Name,
                    Format.Size(p.BytesReceived, Loc.Language), Format.Size(p.TotalBytes!.Value, Loc.Language));
            }
        });

        try
        {
            Download = await CreateUpdater().DownloadAsync(release, asset, DownloadFolder(), progress, cts.Token);
            State = UpdateState.Downloaded;
            StatusText = Loc.F(_variant.IsInstaller ? "Update_DownloadedInstaller" : "Update_DownloadedArchive", Download.FilePath);
            App.Log.Add(LogLevel.Info, Loc.F("Update_Log_Downloaded", Download.FilePath));
        }
        catch (Exception ex) when (ex is GitHubUpdateException or HttpRequestException or IOException or UnauthorizedAccessException or OperationCanceledException)
        {
            State = UpdateState.Failed;
            StatusText = ex is OperationCanceledException ? Loc.T("Update_Cancelled") : Loc.F("Update_DownloadFailed", ex.Message);
        }
        finally
        {
            EndOperation(cts);
        }
    }

    public void Cancel() => _cts?.Cancel();

    /// <summary>Starts the downloaded MSI; the caller closes the app so the installer can replace it.</summary>
    public bool StartInstaller()
    {
        if (Download is not { } file || !File.Exists(file.FilePath)) return false;

        try
        {
            Process.Start(new ProcessStartInfo("msiexec.exe", $"/i \"{file.FilePath}\"") { UseShellExecute = true });
            return true;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            App.ReportError(ex);
            return false;
        }
    }

    public void ShowDownloadInFolder()
    {
        if (Download is { } file && File.Exists(file.FilePath)) Shell.OpenWith("explorer.exe", $"/select,\"{file.FilePath}\"");
    }

    public void OpenReleasePage() =>
        Shell.Open(LastCheck?.Latest?.HtmlUrl.ToString() ?? $"https://github.com/{Owner}/{Repository}/releases");

    private GitHubUpdater CreateUpdater() => new(Http, new GitHubUpdaterOptions
    {
        Owner = Owner,
        Repository = Repository,
        CurrentVersion = CurrentVersion,
        IncludePrereleases = IncludePrereleases,
    });

    private CancellationTokenSource BeginOperation()
    {
        var cts = new CancellationTokenSource();
        _cts = cts;
        CommandManagerHelper.Invalidate();
        return cts;
    }

    private void EndOperation(CancellationTokenSource cts)
    {
        if (ReferenceEquals(_cts, cts)) _cts = null;
        cts.Dispose();
        IsProgressIndeterminate = false;
        CommandManagerHelper.Invalidate();
    }

    private static string FormatVersion(GitHubRelease release) =>
        release.IsPrerelease ? $"{release.TagName} ({Loc.T("Update_Prerelease")})" : release.TagName;

    private static HttpClient CreateHttpClient()
    {
        var http = new HttpClient { Timeout = TimeSpan.FromSeconds(60) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd($"LanMirror/{CurrentVersion.ToString(3)}");
        return http;
    }

    /// <summary>The user's Downloads folder, or %LOCALAPPDATA%\LanMirror\Updates when it is missing.</summary>
    private static string DownloadFolder()
    {
        var downloads = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        return Directory.Exists(downloads)
            ? downloads
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "LanMirror", "Updates");
    }

    /// <summary>Which of the published files this copy of LanMirror was made from.</summary>
    private sealed record BuildVariant(string AssetName, bool IsInstaller)
    {
        public static BuildVariant Detect()
        {
            var runtime = $"net{Environment.Version.Major}";

            // A single-file app has no assembly location on disk.
#pragma warning disable IL3000
            var singleFile = string.IsNullOrEmpty(typeof(UpdateService).Assembly.Location);
#pragma warning restore IL3000
            if (!singleFile)
            {
                return new BuildVariant($"LanMirror-{runtime}-win-x64.zip", false);
            }

            var folder = Path.GetDirectoryName(Environment.ProcessPath) ?? string.Empty;
            return IsInstalledByMsi(folder, runtime)
                ? new BuildVariant($"LanMirror-{runtime}-win-x64.msi", true)
                : new BuildVariant($"LanMirror-{runtime}-win-x64-standalone.zip", false);
        }

        /// <summary>
        /// The MSI writes its installation folder to HKLM\Software\LanMirror\Installer\netN (InstallFolder);
        /// the default folder "Program Files\LanMirror-netN" is accepted as well.
        /// </summary>
        private static bool IsInstalledByMsi(string folder, string runtime)
        {
            if (string.IsNullOrEmpty(folder)) return false;
            folder = folder.TrimEnd(Path.DirectorySeparatorChar);

            try
            {
                using var hklm = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Registry64);
                using var key = hklm.OpenSubKey($@"Software\LanMirror\Installer\{runtime}");
                if (key?.GetValue("InstallFolder") is string installed
                    && string.Equals(installed.TrimEnd(Path.DirectorySeparatorChar), folder, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException)
            {
                // Fall back to the default folder below.
            }

            var programFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            return !string.IsNullOrEmpty(programFiles)
                && string.Equals(folder, Path.Combine(programFiles, $"LanMirror-{runtime}"), StringComparison.OrdinalIgnoreCase);
        }
    }

    private static class CommandManagerHelper
    {
        public static void Invalidate() => Application.Current?.Dispatcher.BeginInvoke(System.Windows.Input.CommandManager.InvalidateRequerySuggested);
    }
}
