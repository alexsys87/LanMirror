using System.Windows;
using System.Windows.Controls;

namespace LanMirror.Views.Pages;

public partial class DashboardPage : Page
{
    public DashboardPage()
    {
        InitializeComponent();
        DataContext = App.DashboardVm;
    }

    private void OnManageSharesClick(object sender, RoutedEventArgs e)
    {
        if (Window.GetWindow(this) is MainWindow window) window.NavigateTo(typeof(SharesPage));
    }
}
