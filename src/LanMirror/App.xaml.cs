using System.Windows;
using System.Windows.Threading;
using LanMirror.Core.Services;
using LanMirror.Localization;
using LanMirror.Services;
using LanMirror.ViewModels;
using LanMirror.Views;
using Wpf.Ui;
using Wpf.Ui.Controls;

namespace LanMirror;

public partial class App : Application
{
    private SingleInstance? _singleInstance;
    private MainWindow? _window;
    private QrCodeWindow? _qrWindow;
    private bool _exiting;

    public static ConfigStore Config { get; private set; } = null!;
    public static ServerHost Host { get; private set; } = null!;
    public static LogStore Log { get; private set; } = null!;
    public static TrayIcon? Tray { get; private set; }
    public static ISnackbarService Snackbar { get; } = new SnackbarService();
    public static UpdateService Updates { get; private set; } = null!;

    public static DashboardViewModel DashboardVm { get; private set; } = null!;
    public static SharesViewModel SharesVm { get; private set; } = null!;
    public static LogViewModel LogVm { get; private set; } = null!;
    public static SettingsViewModel SettingsVm { get; private set; } = null!;

    public static new App Current => (App)Application.Current;

    public bool IsExiting => _exiting;

    protected override async void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);
        DispatcherUnhandledException += OnDispatcherUnhandledException;
        TaskScheduler.UnobservedTaskException += (_, args) => args.SetObserved();

        _singleInstance = new SingleInstance();
        if (!_singleInstance.TryAcquire())
        {
            Shutdown();
            return;
        }

        Config = new ConfigStore();
        Config.Load();
        var cfg = Config.Config;

        Loc.Apply(cfg.App.Language);
        Services.ThemeService.Apply(cfg.App.Theme);

        Log = new LogStore(Config);
        // The SFTP host key stays with the settings, so clients keep trusting the server after updates.
        Host = new ServerHost { SftpHostKeyPath = System.IO.Path.Combine(Config.DataDirectory, "sftp_host_key") };
        Host.LogWritten += Log.Add;
        Host.ApplySettings(cfg.Server);
        Host.UpdateShares(cfg.Shares);
        AutostartService.Repair(cfg.App.StartWithWindows);

        Updates = new UpdateService();
        Updates.UpdateFound += (_, _) => OnUpdateFound();

        DashboardVm = new DashboardViewModel();
        SharesVm = new SharesViewModel();
        LogVm = new LogViewModel();
        SettingsVm = new SettingsViewModel();

        Tray = new TrayIcon(ShowMainWindow, () => _ = ToggleServersAsync(), DashboardVm.OpenFirstHttpUrl, DashboardVm.CopyFirstHttpUrl, () => ShowQrCode(null), () => _ = ExitAsync())
        {
            Visible = true,
        };
        Host.StateChanged += (_, _) => { if (!_exiting) Dispatcher.BeginInvoke(UpdateTray); };
        Loc.LanguageChanged += (_, _) => UpdateTray();

        _window = new MainWindow();
        MainWindow = _window;

        bool startHidden = cfg.App.StartMinimized || e.Args.Contains("--minimized", StringComparer.OrdinalIgnoreCase);
        if (startHidden)
        {
            if (cfg.App.ShowNotifications)
                Tray.ShowBalloon("LanMirror", Loc.T("Tray_RunningHint"));
        }
        else
        {
            _window.Show();
        }

        _singleInstance.OnActivationRequested(() => Dispatcher.BeginInvoke(ShowMainWindow));

        Log.Add(LogLevel.Info, Loc.F("Log_AppStarted", typeof(App).Assembly.GetName().Version?.ToString(3)));
        if (cfg.App.StartServersOnLaunch) await Host.StartAsync();
        UpdateTray();

        // Silent: a failed check only goes to the log; at most about once a day.
        _ = Updates.CheckOnStartupAsync();
    }

    /// <summary>Announces a newer release once per version (snackbar or tray balloon).</summary>
    private void OnUpdateFound()
    {
        if (Updates.LastCheck?.Latest is not { } release || _exiting) return;
        if (string.Equals(Config.Config.App.AnnouncedUpdate, release.TagName, StringComparison.OrdinalIgnoreCase)) return;
        Config.Config.App.AnnouncedUpdate = release.TagName;
        Config.SaveSoon();
        Notify(Loc.T("Update_Section"), Loc.F("Update_Notification", release.TagName), ControlAppearance.Info, SymbolRegular.ArrowSyncCircle24);
    }

    public void ShowMainWindow()
    {
        if (_window is null || _exiting) return;
        if (!_window.IsVisible) _window.Show();
        if (_window.WindowState == WindowState.Minimized) _window.WindowState = WindowState.Normal;
        _window.Activate();
        // Bring to front even if another app has focus.
        _window.Topmost = true;
        _window.Topmost = false;
        _window.Focus();
    }

    /// <summary>
    /// Shows the QR code window for <paramref name="url"/>, or for the best address when it is null. The window
    /// lists the addresses of the running servers; one window is reused.
    /// </summary>
    public void ShowQrCode(string? url)
    {
        if (_exiting) return;
        var urls = DashboardVm.ShareableUrls();
        if (urls.Count == 0)
        {
            Notify(Loc.T("Qr_Title"), Loc.T("Qr_NotRunning"), ControlAppearance.Caution, SymbolRegular.Warning24);
            return;
        }

        if (_qrWindow is null)
        {
            _qrWindow = new QrCodeWindow();
            _qrWindow.Closed += (_, _) => _qrWindow = null;
            if (_window is { IsVisible: true } && _window.WindowState != WindowState.Minimized)
            {
                _qrWindow.Owner = _window;
            }
            else
            {
                _qrWindow.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            }
            _qrWindow.SetUrls(urls, url);
            _qrWindow.Show();
        }
        else
        {
            _qrWindow.SetUrls(urls, url ?? _qrWindow.SelectedUrl);
            if (_qrWindow.WindowState == WindowState.Minimized) _qrWindow.WindowState = WindowState.Normal;
        }
        _qrWindow.Activate();
    }

    public async Task ToggleServersAsync()
    {
        if (Host.IsAnyRunning) await Host.StopAsync();
        else await Host.StartAsync();
    }

    public async Task ExitAsync()
    {
        if (_exiting) return;
        _exiting = true;

        try
        {
            Updates?.Cancel();
            _window?.RememberSize();
            Config.Save();
            Tray?.Dispose();
            _window?.Hide();
            _qrWindow?.Close();
            var stop = Host.StopAsync();
            await Task.WhenAny(stop, Task.Delay(TimeSpan.FromSeconds(5)));
        }
        catch
        {
            // Exit anyway.
        }
        finally
        {
            _singleInstance?.Dispose();
            Shutdown();
        }
    }

    private void UpdateTray()
    {
        if (Tray is null || _exiting) return;
        var s = Host.Settings;
        string http = Host.HttpState == ServerState.Running ? $"HTTP :{s.HttpPort}" : "HTTP —";
        string ftp = Host.FtpState == ServerState.Running ? $"FTP :{s.FtpPort}" : "FTP —";
        string sftp = Host.SftpState == ServerState.Running ? $" · SFTP :{s.SftpPort}" : "";
        string state = Host.IsAnyRunning ? Loc.T("Status_Running") : Loc.T("Status_Stopped");
        Tray.Update(Host.IsAnyRunning, Host.HttpState == ServerState.Running, $"LanMirror — {state}\n{http} · {ftp}{sftp}");
        // Keep the open QR window in step with the running servers and current addresses.
        if (_qrWindow is not null)
        {
            var urls = DashboardVm.ShareableUrls();
            if (urls.Count == 0) _qrWindow.Close();
            else _qrWindow.SetUrls(urls, _qrWindow.SelectedUrl);
        }
    }

    /// <summary>Shows a short message: snackbar if the window is visible, otherwise a tray balloon.</summary>
    public static void Notify(string title, string message, ControlAppearance appearance = ControlAppearance.Success, SymbolRegular icon = SymbolRegular.Checkmark24)
    {
        try
        {
            var window = Current?._window;
            if (window is { IsVisible: true })
            {
                Snackbar.Show(title, message, appearance, new SymbolIcon(icon, 20), TimeSpan.FromSeconds(3));
            }
            else if (Config?.Config.App.ShowNotifications == true)
            {
                Tray?.ShowBalloon(title, message);
            }
        }
        catch
        {
            // Notifications are best-effort.
        }
    }

    public static void ReportError(Exception ex, bool silent = false)
    {
        try
        {
            Log?.Add(LogLevel.Error, ex.Message);
            if (!silent) Notify(Loc.T("Common_Error"), ex.Message, ControlAppearance.Danger, SymbolRegular.ErrorCircle24);
        }
        catch
        {
        }
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        ReportError(e.Exception);
        e.Handled = true;
    }
}
