using System.Windows.Controls;

namespace LanMirror.Views.Pages;

public partial class SettingsPage : Page
{
    public SettingsPage()
    {
        InitializeComponent();
        DataContext = App.SettingsVm;
    }
}
