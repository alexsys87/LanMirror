using System.Windows.Controls;

namespace LanMirror.Views.Pages;

public partial class LogPage : Page
{
    public LogPage()
    {
        InitializeComponent();
        DataContext = App.LogVm;
        App.Log.ItemsAdded += (_, _) => ScrollToEnd();
        Loaded += (_, _) => ScrollToEnd();
    }

    private void ScrollToEnd()
    {
        if (!App.LogVm.AutoScroll || !IsVisible || List.Items.Count == 0) return;
        List.ScrollIntoView(List.Items[^1]);
    }
}
