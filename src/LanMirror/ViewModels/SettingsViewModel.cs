using System.Collections.ObjectModel;
using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Input;
using LanMirror.Core.Models;
using LanMirror.Core.Services;
using LanMirror.Infrastructure;
using LanMirror.Localization;
using LanMirror.Services;
using Wpf.Ui.Controls;

namespace LanMirror.ViewModels;

public sealed record BindOption(string Value, string Display);

public sealed class SettingsViewModel : ObservableObject
{
    public SettingsViewModel()
    {
        RestartServersCommand = new AsyncRelayCommand(async () =>
        {
            await App.Host.RestartAsync();
            OnPropertyChanged(nameof(RestartRequired));
        });
        FirewallCommand = new RelayCommand(AddFirewallRule);
        OpenDataFolderCommand = new RelayCommand(() =>
        {
            System.IO.Directory.CreateDirectory(App.Config.DataDirectory);
            Shell.Open(App.Config.DataDirectory);
        });
        ResetCommand = new AsyncRelayCommand(ResetAsync);
        OpenProjectCommand = new RelayCommand(() => Shell.Open("https://github.com/lepoco/wpfui"));

        CheckForUpdatesCommand = new AsyncRelayCommand(() => Updates.CheckAsync(), () => !Updates.IsBusy);
        DownloadUpdateCommand = new AsyncRelayCommand(Updates.DownloadAsync, () => Updates.CanDownload);
        InstallUpdateCommand = new AsyncRelayCommand(InstallUpdateAsync, () => Updates.CanInstall);
        CancelUpdateCommand = new RelayCommand(Updates.Cancel, () => Updates.IsBusy);
        ShowUpdateInFolderCommand = new RelayCommand(Updates.ShowDownloadInFolder, () => Updates.HasDownload);
        OpenReleasePageCommand = new RelayCommand(Updates.OpenReleasePage);

        BuildBindOptions();
        Loc.LanguageChanged += (_, _) =>
        {
            BuildBindOptions();
            OnAllPropertiesChanged();
        };
        App.Host.StateChanged += (_, _) => Application.Current?.Dispatcher.BeginInvoke(() => OnPropertyChanged(nameof(RestartRequired)));
    }

    private static AppSettings A => App.Config.Config.App;
    private static ServerSettings S => App.Config.Config.Server;

    public ICommand RestartServersCommand { get; }
    public ICommand FirewallCommand { get; }
    public ICommand OpenDataFolderCommand { get; }
    public ICommand ResetCommand { get; }
    public ICommand OpenProjectCommand { get; }
    public ICommand CheckForUpdatesCommand { get; }
    public ICommand DownloadUpdateCommand { get; }
    public ICommand InstallUpdateCommand { get; }
    public ICommand CancelUpdateCommand { get; }
    public ICommand ShowUpdateInFolderCommand { get; }
    public ICommand OpenReleasePageCommand { get; }

    /// <summary>Update check and download state (Settings → Updates).</summary>
    public UpdateService Updates => App.Updates;

    public bool RestartRequired => App.Host.RestartRequired;

    // ---- Appearance -------------------------------------------------------------

    /// <summary>0 = system, 1 = light, 2 = dark.</summary>
    public int ThemeIndex
    {
        get => (int)A.Theme;
        set
        {
            var theme = (AppTheme)Math.Clamp(value, 0, 2);
            if (A.Theme == theme) return;
            A.Theme = theme;
            ThemeService.Apply(theme);
            App.Config.SaveSoon();
            OnPropertyChanged();
        }
    }

    /// <summary>Index in <see cref="Loc.Supported"/>: 0 = English, 1 = Русский.</summary>
    public int LanguageIndex
    {
        get => Math.Max(0, Array.IndexOf(Loc.Supported, A.Language));
        set
        {
            string lang = Loc.Supported[Math.Clamp(value, 0, Loc.Supported.Length - 1)];
            if (A.Language == lang) return;
            A.Language = lang;
            App.Config.SaveSoon();
            Loc.Apply(lang);
        }
    }

    // ---- Startup & tray -----------------------------------------------------------

    public bool StartWithWindows
    {
        get => A.StartWithWindows;
        set
        {
            if (A.StartWithWindows == value) return;
            A.StartWithWindows = value;
            AutostartService.Set(value);
            App.Config.SaveSoon();
            OnPropertyChanged();
        }
    }

    public bool StartMinimized { get => A.StartMinimized; set => SetApp(A.StartMinimized, value, (a, v) => a.StartMinimized = v); }
    public bool MinimizeToTray { get => A.MinimizeToTray; set => SetApp(A.MinimizeToTray, value, (a, v) => a.MinimizeToTray = v); }
    public bool CloseToTray { get => A.CloseToTray; set => SetApp(A.CloseToTray, value, (a, v) => a.CloseToTray = v); }
    public bool StartServersOnLaunch { get => A.StartServersOnLaunch; set => SetApp(A.StartServersOnLaunch, value, (a, v) => a.StartServersOnLaunch = v); }
    public bool ShowNotifications { get => A.ShowNotifications; set => SetApp(A.ShowNotifications, value, (a, v) => a.ShowNotifications = v); }
    public bool LogToFile { get => A.LogToFile; set => SetApp(A.LogToFile, value, (a, v) => a.LogToFile = v); }

    public double? MaxLogEntries
    {
        get => A.MaxLogEntries;
        set => SetApp(A.MaxLogEntries, Clamp(value, 100, 100_000, 2000), (a, v) => a.MaxLogEntries = v);
    }

    // ---- Common server settings ---------------------------------------------------

    public ObservableCollection<BindOption> BindOptions { get; } = [];

    public string BindAddress
    {
        get => S.BindAddress;
        set => SetServer(S.BindAddress, string.IsNullOrWhiteSpace(value) ? "*" : value.Trim(), (s, v) => s.BindAddress = v);
    }

    public string ServerName
    {
        get => S.ServerName;
        set => SetServer(S.ServerName, string.IsNullOrWhiteSpace(value) ? "LanMirror" : value.Trim(), (s, v) => s.ServerName = v);
    }

    public bool ShowHiddenFiles { get => S.ShowHiddenFiles; set => SetServer(S.ShowHiddenFiles, value, (s, v) => s.ShowHiddenFiles = v); }

    /// <summary>0 = anyone, 1 = local network, 2 = only the list (the order of <see cref="AccessMode"/>).</summary>
    public int AccessIndex
    {
        get => (int)S.Access;
        set
        {
            SetServer(S.Access, (AccessMode)Math.Clamp(value, 0, 2), (s, v) => s.Access = v);
            OnPropertyChanged(nameof(AccessListVisible));
            OnPropertyChanged(nameof(AccessWarning));
        }
    }

    public bool AccessListVisible => S.Access != AccessMode.Anyone;

    public string AllowedAddresses
    {
        get => S.AllowedAddresses;
        set
        {
            SetServer(S.AllowedAddresses, value?.Trim() ?? "", (s, v) => s.AllowedAddresses = v);
            OnPropertyChanged(nameof(AccessWarning));
        }
    }

    /// <summary>Entries of the list that are not addresses, or a warning that nobody else can connect.</summary>
    public string? AccessWarning
    {
        get
        {
            var networks = AccessFilter.Parse(S.AllowedAddresses, out var invalid);
            if (S.Access == AccessMode.Anyone) return null;
            if (invalid.Count > 0) return Loc.F("Settings_AccessInvalid", string.Join(", ", invalid));
            if (S.Access == AccessMode.AllowList && networks.Count == 0) return Loc.T("Settings_AccessEmptyList");
            return null;
        }
    }

    public double? SpeedLimitPerConnection
    {
        get => S.SpeedLimitPerConnectionKBps;
        set => SetServer(S.SpeedLimitPerConnectionKBps, Clamp(value, 0, 10_000_000, 0), (s, v) => s.SpeedLimitPerConnectionKBps = v);
    }

    public double? SpeedLimitTotal
    {
        get => S.SpeedLimitTotalKBps;
        set => SetServer(S.SpeedLimitTotalKBps, Clamp(value, 0, 10_000_000, 0), (s, v) => s.SpeedLimitTotalKBps = v);
    }

    // ---- HTTP -----------------------------------------------------------------

    public double? HttpPort
    {
        get => S.HttpPort;
        set => SetServer(S.HttpPort, Clamp(value, 1, 65535, 8080), (s, v) => s.HttpPort = v);
    }

    public bool HttpDirectoryListing { get => S.HttpDirectoryListing; set => SetServer(S.HttpDirectoryListing, value, (s, v) => s.HttpDirectoryListing = v); }
    public bool HttpAllowZip { get => S.HttpAllowZip; set => SetServer(S.HttpAllowZip, value, (s, v) => s.HttpAllowZip = v); }
    public bool HttpServeIndexHtml { get => S.HttpServeIndexHtml; set => SetServer(S.HttpServeIndexHtml, value, (s, v) => s.HttpServeIndexHtml = v); }
    public bool HttpAllowUpload { get => S.HttpAllowUpload; set => SetServer(S.HttpAllowUpload, value, (s, v) => s.HttpAllowUpload = v); }
    public bool WebDavEnabled { get => S.WebDavEnabled; set => SetServer(S.WebDavEnabled, value, (s, v) => s.WebDavEnabled = v); }
    public bool WebDavAllowWrite { get => S.WebDavAllowWrite; set => SetServer(S.WebDavAllowWrite, value, (s, v) => s.WebDavAllowWrite = v); }

    /// <summary>Largest uploaded file in MB, 0 = no limit (up to 1 TB).</summary>
    public double? HttpMaxUploadMB
    {
        get => S.HttpMaxUploadMB;
        set => SetServer(S.HttpMaxUploadMB, Clamp(value, 0, 1_048_576, 0), (s, v) => s.HttpMaxUploadMB = v);
    }
    public bool HttpRequireAuth { get => S.HttpRequireAuth; set => SetServer(S.HttpRequireAuth, value, (s, v) => s.HttpRequireAuth = v); }
    public string HttpUser { get => S.HttpUser; set => SetServer(S.HttpUser, value?.Trim() ?? "", (s, v) => s.HttpUser = v); }
    public string HttpPassword { get => S.HttpPassword; set => SetServer(S.HttpPassword, value ?? "", (s, v) => s.HttpPassword = v); }

    public double? HttpMaxConnections
    {
        get => S.HttpMaxConnections;
        set => SetServer(S.HttpMaxConnections, Clamp(value, 1, 100_000, 200), (s, v) => s.HttpMaxConnections = v);
    }

    // ---- FTP ------------------------------------------------------------------

    public double? FtpPort
    {
        get => S.FtpPort;
        set => SetServer(S.FtpPort, Clamp(value, 1, 65535, 2121), (s, v) => s.FtpPort = v);
    }

    public double? FtpPassivePortMin
    {
        get => S.FtpPassivePortMin;
        set => SetServer(S.FtpPassivePortMin, Clamp(value, 1024, 65535, 50000), (s, v) => s.FtpPassivePortMin = v);
    }

    public double? FtpPassivePortMax
    {
        get => S.FtpPassivePortMax;
        set => SetServer(S.FtpPassivePortMax, Clamp(value, 1024, 65535, 50100), (s, v) => s.FtpPassivePortMax = v);
    }

    public string FtpPassiveAddress { get => S.FtpPassiveAddress; set => SetServer(S.FtpPassiveAddress, value?.Trim() ?? "", (s, v) => s.FtpPassiveAddress = v); }
    public bool FtpAllowAnonymous { get => S.FtpAllowAnonymous; set => SetServer(S.FtpAllowAnonymous, value, (s, v) => s.FtpAllowAnonymous = v); }
    public string FtpUser { get => S.FtpUser; set => SetServer(S.FtpUser, value?.Trim() ?? "", (s, v) => s.FtpUser = v); }
    public string FtpPassword { get => S.FtpPassword; set => SetServer(S.FtpPassword, value ?? "", (s, v) => s.FtpPassword = v); }

    public double? FtpMaxConnections
    {
        get => S.FtpMaxConnections;
        set => SetServer(S.FtpMaxConnections, Clamp(value, 1, 10_000, 50), (s, v) => s.FtpMaxConnections = v);
    }

    public double? FtpIdleTimeout
    {
        get => S.FtpIdleTimeoutSeconds;
        set => SetServer(S.FtpIdleTimeoutSeconds, Clamp(value, 30, 86_400, 300), (s, v) => s.FtpIdleTimeoutSeconds = v);
    }

    // ---- SFTP -----------------------------------------------------------------

    public double? SftpPort
    {
        get => S.SftpPort;
        set => SetServer(S.SftpPort, Clamp(value, 1, 65535, 2222), (s, v) => s.SftpPort = v);
    }

    public bool SftpAllowWrite
    {
        get => S.SftpAllowWrite;
        set
        {
            SetServer(S.SftpAllowWrite, value, (s, v) => s.SftpAllowWrite = v);
            OnPropertyChanged(nameof(SftpWarning));
        }
    }

    public bool SftpAllowAnonymous { get => S.SftpAllowAnonymous; set => SetServer(S.SftpAllowAnonymous, value, (s, v) => s.SftpAllowAnonymous = v); }
    public string SftpUser { get => S.SftpUser; set => SetServer(S.SftpUser, value?.Trim() ?? "", (s, v) => s.SftpUser = v); }

    public string SftpPassword
    {
        get => S.SftpPassword;
        set
        {
            SetServer(S.SftpPassword, value ?? "", (s, v) => s.SftpPassword = v);
            OnPropertyChanged(nameof(SftpWarning));
        }
    }

    public double? SftpMaxConnections
    {
        get => S.SftpMaxConnections;
        set => SetServer(S.SftpMaxConnections, Clamp(value, 1, 10_000, 50), (s, v) => s.SftpMaxConnections = v);
    }

    /// <summary>Changes are allowed but anyone who knows the user name could make them.</summary>
    public string? SftpWarning => S.SftpAllowWrite && string.IsNullOrEmpty(S.SftpPassword) ? Loc.T("Settings_SftpNoPassword") : null;

    /// <summary>Fingerprint of the host key; the key is created on first use.</summary>
    public string SftpFingerprint => App.Host.SftpFingerprint;

    // ---- Validation / info ------------------------------------------------------------

    public string? PortWarning
    {
        get
        {
            if (S.HttpPort == S.FtpPort) return Loc.T("Settings_PortsEqual");
            if (S.SftpEnabled && (S.SftpPort == S.HttpPort || S.SftpPort == S.FtpPort)) return Loc.T("Settings_SftpPortEqual");
            if (S.FtpPassivePortMin > S.FtpPassivePortMax) return Loc.T("Settings_PassiveRangeInvalid");
            if (S.FtpPort >= S.FtpPassivePortMin && S.FtpPort <= S.FtpPassivePortMax) return Loc.T("Settings_FtpPortInRange");
            if (S.HttpPort >= S.FtpPassivePortMin && S.HttpPort <= S.FtpPassivePortMax) return Loc.T("Settings_FtpPortInRange");
            if (S.SftpEnabled && S.SftpPort >= S.FtpPassivePortMin && S.SftpPort <= S.FtpPassivePortMax) return Loc.T("Settings_FtpPortInRange");
            return null;
        }
    }

    public string VersionText => Loc.F("About_Version", typeof(App).Assembly.GetName().Version?.ToString(3));

    public string DataFolderText => App.Config.IsPortable
        ? Loc.F("About_DataPortable", App.Config.DataDirectory)
        : App.Config.DataDirectory;

    // ------------------------------------------------------------------------

    private void BuildBindOptions()
    {
        string current = S.BindAddress;
        BindOptions.Clear();
        BindOptions.Add(new BindOption("*", Loc.T("Bind_All")));
        BindOptions.Add(new BindOption("0.0.0.0", Loc.T("Bind_AllIPv4")));
        BindOptions.Add(new BindOption("127.0.0.1", Loc.T("Bind_Local")));
        foreach (var a in NetworkInfo.GetLocalIPv4Addresses())
            BindOptions.Add(new BindOption(a.Address.ToString(), $"{a.Address} ({a.InterfaceName})"));
        if (BindOptions.All(o => o.Value != current))
            BindOptions.Add(new BindOption(current, Loc.F("Bind_Unavailable", current)));
        OnPropertyChanged(nameof(BindAddress));
    }

    private static int Clamp(double? value, int min, int max, int fallback) =>
        value is null || double.IsNaN(value.Value) ? fallback : (int)Math.Clamp(Math.Round(value.Value), min, max);

    private void SetApp<T>(T current, T value, Action<AppSettings, T> apply, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(current, value)) return;
        apply(A, value);
        App.Config.SaveSoon();
        OnPropertyChanged(name);
    }

    private void SetServer<T>(T current, T value, Action<ServerSettings, T> apply, [CallerMemberName] string? name = null)
    {
        if (EqualityComparer<T>.Default.Equals(current, value))
        {
            OnPropertyChanged(name); // re-sync a clamped value back to the control
            return;
        }
        apply(S, value);
        App.Host.ApplySettings(S);
        App.Config.SaveSoon();
        OnPropertyChanged(name);
        OnPropertyChanged(nameof(RestartRequired));
        OnPropertyChanged(nameof(PortWarning));
        App.DashboardVm.Refresh();
    }

    private void AddFirewallRule()
    {
        if (FirewallService.AddRule())
            App.Notify(Loc.T("Settings_Firewall"), Loc.T("Settings_FirewallDone"));
        else
            App.Notify(Loc.T("Settings_Firewall"), Loc.T("Settings_FirewallFailed"), ControlAppearance.Caution, SymbolRegular.Warning24);
    }

    private async Task InstallUpdateAsync()
    {
        var box = new Wpf.Ui.Controls.MessageBox
        {
            Title = Loc.T("Update_InstallConfirmTitle"),
            Content = Loc.T("Update_InstallConfirmMessage"),
            PrimaryButtonText = Loc.T("Update_Install"),
            CloseButtonText = Loc.T("Common_Cancel"),
            Owner = Application.Current.MainWindow,
        };
        if (await box.ShowDialogAsync() != Wpf.Ui.Controls.MessageBoxResult.Primary) return;

        // The installer replaces LanMirror.exe: stop the servers and quit so the file is not in use.
        if (Updates.StartInstaller()) await App.Current.ExitAsync();
    }

    private async Task ResetAsync()
    {
        var box = new Wpf.Ui.Controls.MessageBox
        {
            Title = Loc.T("Settings_ResetTitle"),
            Content = Loc.T("Settings_ResetText"),
            PrimaryButtonText = Loc.T("Settings_ResetButton"),
            CloseButtonText = Loc.T("Common_Cancel"),
            Owner = Application.Current.MainWindow,
        };
        if (await box.ShowDialogAsync() != Wpf.Ui.Controls.MessageBoxResult.Primary) return;

        bool autostart = A.StartWithWindows;
        App.Config.Reset();
        if (autostart) AutostartService.Set(false);
        App.Host.ApplySettings(S);
        Loc.Apply(A.Language);
        ThemeService.Apply(A.Theme);
        BuildBindOptions();
        OnAllPropertiesChanged();
        App.DashboardVm.Refresh();
        await App.Host.RestartAsync();
    }
}
