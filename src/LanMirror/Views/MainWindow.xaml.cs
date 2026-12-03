using System.ComponentModel;
using System.Windows;
using LanMirror.Localization;
using LanMirror.Views.Pages;
using Wpf.Ui.Abstractions;
using Wpf.Ui.Controls;

namespace LanMirror.Views;

public partial class MainWindow : FluentWindow
{
    public MainWindow()
    {
        InitializeComponent();

        var cfg = App.Config.Config.App;
        Width = Math.Clamp(cfg.WindowWidth, MinWidth, SystemParameters.VirtualScreenWidth);
        Height = Math.Clamp(cfg.WindowHeight, MinHeight, SystemParameters.VirtualScreenHeight);

        App.Snackbar.SetSnackbarPresenter(SnackbarPresenter);
        RootNavigation.SetPageProviderService(new PageProvider());
        Loaded += (_, _) => RootNavigation.Navigate(typeof(DashboardPage));

        App.Updates.PropertyChanged += (_, e) =>
        {
            if (e.PropertyName == nameof(Services.UpdateService.HasRelease))
                UpdateBadge.Visibility = App.Updates.HasRelease ? Visibility.Visible : Visibility.Collapsed;
        };
    }

    public void NavigateTo(Type pageType)
    {
        App.Current.ShowMainWindow();
        RootNavigation.Navigate(pageType);
    }

    public void RememberSize()
    {
        if (WindowState != WindowState.Normal) return;
        App.Config.Config.App.WindowWidth = ActualWidth > 0 ? ActualWidth : Width;
        App.Config.Config.App.WindowHeight = ActualHeight > 0 ? ActualHeight : Height;
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (!App.Current.IsExiting)
        {
            e.Cancel = true;
            RememberSize();
            if (App.Config.Config.App.CloseToTray && App.Tray is not null) HideToTray();
            else _ = App.Current.ExitAsync();
            return;
        }
        base.OnClosing(e);
    }

    protected override void OnStateChanged(EventArgs e)
    {
        base.OnStateChanged(e);
        if (WindowState == WindowState.Minimized && App.Config.Config.App.MinimizeToTray && App.Tray is not null)
            HideToTray();
    }

    private void HideToTray()
    {
        Hide();
        var app = App.Config.Config.App;
        if (!app.TrayHintShown && app.ShowNotifications)
        {
            App.Tray?.ShowBalloon("LanMirror", Loc.T("Tray_RunningHint"));
            app.TrayHintShown = true;
            App.Config.SaveSoon();
        }
    }

    /// <summary>Pages are created once and reused, so their state (tree selection, scroll) is kept.</summary>
    private sealed class PageProvider : INavigationViewPageProvider
    {
        private readonly Dictionary<Type, object> _pages = [];

        public object? GetPage(Type pageType)
        {
            if (!_pages.TryGetValue(pageType, out var page))
            {
                page = Activator.CreateInstance(pageType)!;
                _pages[pageType] = page;
            }
            return page;
        }
    }
}
