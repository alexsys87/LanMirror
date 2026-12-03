using System.Collections.ObjectModel;
using System.Net.NetworkInformation;
using System.Windows;
using System.Windows.Input;
using System.Windows.Threading;
using LanMirror.Core.Services;
using LanMirror.Infrastructure;
using LanMirror.Localization;
using LanMirror.Services;

namespace LanMirror.ViewModels;

public sealed class EndpointItem(string url)
{
    public string Url { get; } = url;
}

public sealed class DashboardViewModel : ObservableObject
{
    private readonly DispatcherTimer _timer;
    private long _lastBytes;
    private DateTime _lastSample = DateTime.UtcNow;
    private double _speed;

    public DashboardViewModel()
    {
        ToggleAllCommand = new AsyncRelayCommand(() => App.Current.ToggleServersAsync());
        RestartCommand = new AsyncRelayCommand(() => App.Host.RestartAsync(), () => App.Host.IsAnyRunning);
        CopyCommand = new RelayCommand(p => Copy(p as string));
        OpenCommand = new RelayCommand(p => { if (p is string url) Shell.Open(url); });
        ShowQrCommand = new RelayCommand(p => App.Current.ShowQrCode(p as string));
        // Browsers dropped ftp:// — Windows Explorer can still browse FTP folders.
        OpenInExplorerCommand = new RelayCommand(p =>
        {
            if (p is string url) Shell.OpenWith("explorer.exe", url);
        });
        ResetStatsCommand = new RelayCommand(() =>
        {
            App.Host.Stats.Reset();
            _lastBytes = 0;
            UpdateStats();
        });

        App.Host.StateChanged += (_, _) => Application.Current?.Dispatcher.BeginInvoke(Refresh);
        Loc.LanguageChanged += (_, _) => Refresh();
        NetworkChange.NetworkAddressChanged += (_, _) => Application.Current?.Dispatcher.BeginInvoke(RefreshUrls);

        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => UpdateStats();
        _timer.Start();

        Refresh();
    }

    public ICommand ToggleAllCommand { get; }
    public ICommand RestartCommand { get; }
    public ICommand CopyCommand { get; }
    public ICommand OpenCommand { get; }
    public ICommand ShowQrCommand { get; }
    public ICommand OpenInExplorerCommand { get; }
    public ICommand ResetStatsCommand { get; }

    public ObservableCollection<EndpointItem> HttpUrls { get; } = [];
    public ObservableCollection<EndpointItem> FtpUrls { get; } = [];
    public ObservableCollection<EndpointItem> SftpUrls { get; } = [];

    // ---- Overall state --------------------------------------------------------

    public bool IsAnyRunning => App.Host.IsAnyRunning;
    public string MainTitle => IsAnyRunning ? Loc.T("Dash_RunningTitle") : Loc.T("Dash_StoppedTitle");
    public string MainSubtitle => IsAnyRunning ? Loc.T("Dash_RunningSubtitle") : Loc.T("Dash_StoppedSubtitle");
    public string ToggleAllText => IsAnyRunning ? Loc.T("Dash_StopAll") : Loc.T("Dash_StartAll");
    public bool RestartRequired => App.Host.RestartRequired;

    // ---- HTTP -----------------------------------------------------------------

    public bool HttpEnabled
    {
        get => App.Config.Config.Server.HttpEnabled;
        set
        {
            if (App.Config.Config.Server.HttpEnabled == value) return;
            App.Config.Config.Server.HttpEnabled = value;
            App.Host.ApplySettings(App.Config.Config.Server);
            App.Config.SaveSoon();
            _ = value ? App.Host.StartHttpAsync() : App.Host.StopHttpAsync();
            OnPropertyChanged();
        }
    }

    public bool HttpRunning => App.Host.HttpState == ServerState.Running;
    public bool HttpHasError => App.Host.HttpState == ServerState.Error;
    public string? HttpError => App.Host.HttpError;
    public string HttpStatus => StateText(App.Host.HttpState);
    public string HttpPortText => Loc.F("Dash_Port", App.Config.Config.Server.HttpPort);

    // ---- FTP ------------------------------------------------------------------

    public bool FtpEnabled
    {
        get => App.Config.Config.Server.FtpEnabled;
        set
        {
            if (App.Config.Config.Server.FtpEnabled == value) return;
            App.Config.Config.Server.FtpEnabled = value;
            App.Host.ApplySettings(App.Config.Config.Server);
            App.Config.SaveSoon();
            _ = value ? App.Host.StartFtpAsync() : App.Host.StopFtpAsync();
            OnPropertyChanged();
        }
    }

    public bool FtpRunning => App.Host.FtpState == ServerState.Running;
    public bool FtpHasError => App.Host.FtpState == ServerState.Error;
    public string? FtpError => App.Host.FtpError;
    public string FtpStatus => StateText(App.Host.FtpState);
    public string FtpPortText => Loc.F("Dash_Port", App.Config.Config.Server.FtpPort);

    public string FtpLoginText
    {
        get
        {
            var s = App.Config.Config.Server;
            return s.FtpAllowAnonymous ? Loc.T("Dash_FtpAnonymous") : Loc.F("Dash_FtpUser", s.FtpUser);
        }
    }

    // ---- SFTP -----------------------------------------------------------------

    public bool SftpEnabled
    {
        get => App.Config.Config.Server.SftpEnabled;
        set
        {
            if (App.Config.Config.Server.SftpEnabled == value) return;
            App.Config.Config.Server.SftpEnabled = value;
            App.Host.ApplySettings(App.Config.Config.Server);
            App.Config.SaveSoon();
            _ = value ? App.Host.StartSftpAsync() : App.Host.StopSftpAsync();
            OnPropertyChanged();
        }
    }

    public bool SftpRunning => App.Host.SftpState == ServerState.Running;
    public bool SftpHasError => App.Host.SftpState == ServerState.Error;
    public string? SftpError => App.Host.SftpError;
    public string SftpStatus => StateText(App.Host.SftpState);
    public string SftpPortText => Loc.F("Dash_Port", App.Config.Config.Server.SftpPort);

    public string SftpLoginText
    {
        get
        {
            var s = App.Config.Config.Server;
            string user = Loc.F(s.SftpAllowWrite ? "Dash_SftpUserWrite" : "Dash_SftpUser", s.SftpUser);
            return s.SftpAllowAnonymous ? Loc.T("Dash_SftpAnonymous") + " " + user : user;
        }
    }

    /// <summary>The host key fingerprint, known only once the server has run (the key is created then).</summary>
    public string? SftpFingerprint => SftpRunning ? App.Host.SftpFingerprint : null;

    public string HttpLoginText
    {
        get
        {
            var s = App.Config.Config.Server;
            return s.HttpRequireAuth ? Loc.F("Dash_HttpAuth", s.HttpUser) : Loc.T("Dash_HttpOpen");
        }
    }

    // ---- Statistics -------------------------------------------------------------

    public string Connections => (App.Host.Stats.HttpConnections + App.Host.Stats.FtpConnections + App.Host.Stats.SftpConnections).ToString();
    public string Transfers => App.Host.Stats.ActiveTransfers.ToString();
    public string Requests => App.Host.Stats.Requests.ToString("N0");
    public string BytesSent => Format.Size(App.Host.Stats.BytesSent, Loc.Language);
    public string Speed => Format.Speed(_speed, Loc.Language);

    public string SharesSummary
    {
        get
        {
            int n = App.Config.Config.Shares.Count;
            return n == 0 ? Loc.T("Dash_NoShares") : Loc.F("Dash_SharesCount", n);
        }
    }

    public bool HasNoShares => App.Config.Config.Shares.Count == 0;

    // ------------------------------------------------------------------------

    public void Refresh()
    {
        RefreshUrls();
        OnAllPropertiesChanged();
        CommandManager.InvalidateRequerySuggested();
    }

    private void RefreshUrls()
    {
        var s = App.Config.Config.Server;
        var hosts = NetworkInfo.GetReachableHosts(App.Host.Settings.BindAddress);

        HttpUrls.Clear();
        FtpUrls.Clear();
        SftpUrls.Clear();
        // The user name in the address saves typing it in WinSCP, FileZilla and the like.
        string sftpUser = s.SftpAllowAnonymous || string.IsNullOrEmpty(s.SftpUser) ? "" : Uri.EscapeDataString(s.SftpUser) + "@";
        foreach (var h in hosts)
        {
            SftpUrls.Add(new EndpointItem(s.SftpPort == 22 ? $"sftp://{sftpUser}{h}/" : $"sftp://{sftpUser}{h}:{s.SftpPort}/"));
            HttpUrls.Add(new EndpointItem(s.HttpPort == 80 ? $"http://{h}/" : $"http://{h}:{s.HttpPort}/"));
            FtpUrls.Add(new EndpointItem(s.FtpPort == 21 ? $"ftp://{h}/" : $"ftp://{h}:{s.FtpPort}/"));
        }
    }

    private void UpdateStats()
    {
        var now = DateTime.UtcNow;
        long bytes = App.Host.Stats.BytesSent;
        double sec = (now - _lastSample).TotalSeconds;
        if (sec > 0.2)
        {
            double instant = Math.Max(0, bytes - _lastBytes) / sec;
            _speed = _speed * 0.4 + instant * 0.6; // light smoothing
            if (instant == 0 && _speed < 1024) _speed = 0;
            _lastBytes = bytes;
            _lastSample = now;
        }

        OnPropertyChanged(nameof(Connections));
        OnPropertyChanged(nameof(Transfers));
        OnPropertyChanged(nameof(Requests));
        OnPropertyChanged(nameof(BytesSent));
        OnPropertyChanged(nameof(Speed));
        OnPropertyChanged(nameof(RestartRequired));
    }

    private static string StateText(ServerState state) => state switch
    {
        ServerState.Running => Loc.T("Status_Running"),
        ServerState.Starting => Loc.T("Status_Starting"),
        ServerState.Error => Loc.T("Status_Error"),
        _ => Loc.T("Status_Stopped"),
    };

    private static void Copy(string? text)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (Shell.CopyText(text)) App.Notify(Loc.T("Common_Copied"), text);
    }

    /// <summary>Best URL to share: first LAN address (not localhost).</summary>
    public string? FirstHttpUrl => HttpUrls.FirstOrDefault()?.Url;

    public void OpenFirstHttpUrl()
    {
        var s = App.Config.Config.Server;
        Shell.Open(FirstHttpUrl ?? (s.HttpPort == 80 ? "http://localhost/" : $"http://localhost:{s.HttpPort}/"));
    }

    public void CopyFirstHttpUrl() => Copy(FirstHttpUrl);

    /// <summary>
    /// Addresses of the running servers that another device can open: HTTP first, then FTP and SFTP. "localhost" is left
    /// out unless it is the only address (the server listens on 127.0.0.1).
    /// </summary>
    public List<string> ShareableUrls()
    {
        RefreshUrls();
        var urls = new List<string>();
        if (HttpRunning) urls.AddRange(HttpUrls.Select(u => u.Url));
        if (FtpRunning) urls.AddRange(FtpUrls.Select(u => u.Url));
        if (SftpRunning) urls.AddRange(SftpUrls.Select(u => u.Url));
        var lan = urls.Where(u => !new Uri(u).IsLoopback).ToList();
        return lan.Count > 0 ? lan : urls;
    }
}
