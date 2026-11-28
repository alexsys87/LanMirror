using System.ComponentModel;
using System.IO;
using System.Text;
using System.Windows.Data;
using System.Windows.Input;
using LanMirror.Infrastructure;
using LanMirror.Localization;
using LanMirror.Services;

namespace LanMirror.ViewModels;

public sealed class LogViewModel : ObservableObject
{
    private string _filter = "";
    private bool _autoScroll = true;
    private int _sourceIndex;

    public LogViewModel()
    {
        View = CollectionViewSource.GetDefaultView(App.Log.Items);
        View.Filter = Matches;

        ClearCommand = new RelayCommand(() => App.Log.Clear());
        CopyCommand = new RelayCommand(Copy);
        OpenFolderCommand = new RelayCommand(() =>
        {
            Directory.CreateDirectory(App.Config.LogDirectory);
            Shell.Open(App.Config.LogDirectory);
        });
    }

    public ICollectionView View { get; }

    public ICommand ClearCommand { get; }
    public ICommand CopyCommand { get; }
    public ICommand OpenFolderCommand { get; }

    public string Filter
    {
        get => _filter;
        set
        {
            if (Set(ref _filter, value)) View.Refresh();
        }
    }

    /// <summary>0 = all, 1 = HTTP, 2 = FTP, 3 = warnings and errors.</summary>
    public int SourceIndex
    {
        get => _sourceIndex;
        set
        {
            if (Set(ref _sourceIndex, value)) View.Refresh();
        }
    }

    public bool AutoScroll
    {
        get => _autoScroll;
        set => Set(ref _autoScroll, value);
    }

    private bool Matches(object o)
    {
        if (o is not LogItem item) return false;
        bool sourceOk = _sourceIndex switch
        {
            1 => item.Source == "HTTP",
            2 => item.Source == "FTP",
            3 => item.IsWarning || item.IsError,
            _ => true,
        };
        if (!sourceOk) return false;
        if (_filter.Length == 0) return true;
        return item.Message.Contains(_filter, StringComparison.OrdinalIgnoreCase)
               || item.Client.Contains(_filter, StringComparison.OrdinalIgnoreCase);
    }

    private void Copy()
    {
        var sb = new StringBuilder();
        foreach (var item in View.OfType<LogItem>()) sb.AppendLine(item.ToString());
        if (sb.Length > 0 && Shell.CopyText(sb.ToString()))
            App.Notify(Loc.T("Common_Copied"), Loc.T("Log_Copied"));
    }
}
