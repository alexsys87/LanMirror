using System.Collections.ObjectModel;
using System.IO;
using System.Windows;
using System.Windows.Input;
using LanMirror.Core.Models;
using LanMirror.Core.Services;
using LanMirror.Infrastructure;
using LanMirror.Localization;
using LanMirror.Services;
using Microsoft.Win32;
using Wpf.Ui.Controls;

namespace LanMirror.ViewModels;

/// <summary>One node of the shares tree (root, virtual folder, real folder or file).</summary>
public sealed class ShareNodeViewModel : ObservableObject
{
    private readonly SharesViewModel _owner;
    private bool _isExpanded;
    private bool _isSelected;
    private bool? _missing;

    public ShareNodeViewModel(SharesViewModel owner, ShareNode? model, ShareNodeViewModel? parent)
    {
        _owner = owner;
        Model = model;
        Parent = parent;
        var children = model is null ? App.Config.Config.Shares : model.Children;
        Children = new ObservableCollection<ShareNodeViewModel>(children.Select(c => new ShareNodeViewModel(owner, c, this)));
    }

    /// <summary>Null for the root node.</summary>
    public ShareNode? Model { get; }

    public ShareNodeViewModel? Parent { get; set; }

    public ObservableCollection<ShareNodeViewModel> Children { get; }

    /// <summary>The underlying list that holds this node's children in the config.</summary>
    public List<ShareNode> ModelChildren => Model is null ? App.Config.Config.Shares : Model.Children;

    public bool IsRoot => Model is null;

    public ShareNodeKind Kind => Model?.Kind ?? ShareNodeKind.VirtualFolder;

    public bool IsFolder => IsRoot || Kind != ShareNodeKind.File;

    public bool IsPhysical => !IsRoot && Kind != ShareNodeKind.VirtualFolder;

    public bool CanEdit => !IsRoot;

    public string Name
    {
        get => Model is null ? Loc.T("Shares_Root") : Model.Name;
        set => _owner.Rename(this, value);
    }

    /// <summary>The name used in the published tree (not localized for root).</summary>
    public string PublishedName => Model?.Name ?? "";

    public string? SourcePath => Model?.SourcePath;

    public bool Enabled
    {
        get => Model?.Enabled ?? true;
        set
        {
            if (Model is null || Model.Enabled == value) return;
            Model.Enabled = value;
            OnPropertyChanged();
            OnPropertyChanged(nameof(Opacity));
            _owner.OnTreeChanged();
        }
    }

    public double Opacity => Enabled ? 1.0 : 0.5;

    public SymbolRegular Icon => IsRoot
        ? SymbolRegular.Server24
        : Kind switch
        {
            ShareNodeKind.VirtualFolder => SymbolRegular.Folder24,
            ShareNodeKind.PhysicalFolder => SymbolRegular.FolderLink24,
            _ => SymbolRegular.Document24,
        };

    public bool SourceMissing
    {
        get
        {
            if (!IsPhysical) return false;
            _missing ??= Kind == ShareNodeKind.File ? !File.Exists(SourcePath) : !Directory.Exists(SourcePath);
            return _missing.Value;
        }
    }

    public string VirtualPath
    {
        get
        {
            if (IsRoot || Parent is null) return "/";
            string parent = Parent.VirtualPath;
            return (parent.EndsWith('/') ? parent : parent + "/") + PublishedName;
        }
    }

    public string KindText => IsRoot
        ? Loc.T("Kind_Root")
        : Kind switch
        {
            ShareNodeKind.VirtualFolder => Loc.T("Kind_Virtual"),
            ShareNodeKind.PhysicalFolder => Loc.T("Kind_Folder"),
            _ => Loc.T("Kind_File"),
        };

    /// <summary>Short secondary line shown in the tree.</summary>
    public string Subtitle => IsRoot
        ? Loc.T("Shares_RootHint")
        : IsPhysical
            ? (SourceMissing ? Loc.T("Shares_Missing") + " — " : "") + SourcePath
            : Loc.F("Shares_VirtualItems", Children.Count);

    public string DetailsText
    {
        get
        {
            try
            {
                if (IsRoot || Kind == ShareNodeKind.VirtualFolder) return Loc.F("Shares_VirtualItems", Children.Count);
                if (SourceMissing) return Loc.T("Shares_Missing");
                if (Kind == ShareNodeKind.File)
                {
                    var fi = new FileInfo(SourcePath!);
                    return $"{Format.Size(fi.Length, Loc.Language)} · {fi.LastWriteTime:g}";
                }
                var di = new DirectoryInfo(SourcePath!);
                int dirs = 0, files = 0;
                foreach (var e in di.EnumerateFileSystemInfos("*", new EnumerationOptions { IgnoreInaccessible = true }))
                {
                    if ((e.Attributes & FileAttributes.Directory) != 0) dirs++;
                    else files++;
                    if (dirs + files > 100_000) break;
                }
                return Loc.F("Shares_OnDisk", dirs, files);
            }
            catch (Exception ex)
            {
                return ex.Message;
            }
        }
    }

    public bool IsExpanded
    {
        get => _isExpanded;
        set => Set(ref _isExpanded, value);
    }

    public bool IsSelected
    {
        get => _isSelected;
        set
        {
            if (Set(ref _isSelected, value) && value) _owner.Selected = this;
        }
    }

    public bool IsDescendantOf(ShareNodeViewModel other)
    {
        for (var p = Parent; p is not null; p = p.Parent)
        {
            if (p == other) return true;
        }
        return false;
    }

    public void Refresh(bool recursive = false)
    {
        _missing = null;
        OnAllPropertiesChanged();
        if (recursive)
        {
            foreach (var c in Children) c.Refresh(true);
        }
    }
}

public sealed class SharesViewModel : ObservableObject
{
    private ShareNodeViewModel? _selected;

    public SharesViewModel()
    {
        Root = new ShareNodeViewModel(this, null, null) { IsExpanded = true };
        Roots.Add(Root);

        AddFilesCommand = new RelayCommand(p => AddFiles(p as ShareNodeViewModel));
        AddFolderCommand = new RelayCommand(p => AddFolder(p as ShareNodeViewModel));
        NewFolderCommand = new RelayCommand(p => NewFolder(p as ShareNodeViewModel));
        RemoveCommand = new AsyncRelayCommand(p => RemoveAsync(p as ShareNodeViewModel ?? Selected), p => (p as ShareNodeViewModel ?? Selected) is { IsRoot: false });
        RenameCommand = new RelayCommand(p => { if ((p as ShareNodeViewModel ?? Selected) is { IsRoot: false } n) RenameRequested?.Invoke(n); },
            p => (p as ShareNodeViewModel ?? Selected) is { IsRoot: false });
        OpenLocationCommand = new RelayCommand(p => { if ((p as ShareNodeViewModel ?? Selected)?.SourcePath is { } path) Shell.ShowInExplorer(path); },
            p => (p as ShareNodeViewModel ?? Selected) is { IsPhysical: true });
        ChangeSourceCommand = new RelayCommand(p => ChangeSource(p as ShareNodeViewModel ?? Selected), p => (p as ShareNodeViewModel ?? Selected) is { IsPhysical: true });
        CopyHttpLinkCommand = new RelayCommand(p => CopyLink(p as ShareNodeViewModel ?? Selected, "http"));
        CopyFtpLinkCommand = new RelayCommand(p => CopyLink(p as ShareNodeViewModel ?? Selected, "ftp"));
        OpenInBrowserCommand = new RelayCommand(p => { if (BuildLink(p as ShareNodeViewModel ?? Selected, "http") is { } url) Shell.Open(url); });
        RefreshCommand = new RelayCommand(() => Root.Refresh(true));

        Loc.LanguageChanged += (_, _) => Root.Refresh(true);
        Selected = Root;
        Root.IsSelected = true;
    }

    public ObservableCollection<ShareNodeViewModel> Roots { get; } = [];

    public ShareNodeViewModel Root { get; }

    public ShareNodeViewModel? Selected
    {
        get => _selected;
        set
        {
            if (Set(ref _selected, value))
            {
                OnPropertyChanged(nameof(HasSelection));
                OnPropertyChanged(nameof(SelectedHttpLink));
                OnPropertyChanged(nameof(SelectedFtpLink));
                CommandManager.InvalidateRequerySuggested();
            }
        }
    }

    public bool HasSelection => _selected is not null;

    public string? SelectedHttpLink => BuildLink(Selected, "http");

    public string? SelectedFtpLink => BuildLink(Selected, "ftp");

    public bool IsEmpty => Root.Children.Count == 0;

    /// <summary>Asks the view to focus the name editor.</summary>
    public event Action<ShareNodeViewModel>? RenameRequested;

    public ICommand AddFilesCommand { get; }
    public ICommand AddFolderCommand { get; }
    public ICommand NewFolderCommand { get; }
    public ICommand RemoveCommand { get; }
    public ICommand RenameCommand { get; }
    public ICommand OpenLocationCommand { get; }
    public ICommand ChangeSourceCommand { get; }
    public ICommand CopyHttpLinkCommand { get; }
    public ICommand CopyFtpLinkCommand { get; }
    public ICommand OpenInBrowserCommand { get; }
    public ICommand RefreshCommand { get; }

    /// <summary>Folder that receives new items: the selected folder, or the parent of the selected file.</summary>
    private ShareNodeViewModel TargetOf(ShareNodeViewModel? node)
    {
        node ??= Selected;
        if (node is null) return Root;
        return node.IsFolder ? node : node.Parent ?? Root;
    }

    // ---- Adding -------------------------------------------------------------

    private void AddFiles(ShareNodeViewModel? target)
    {
        var dlg = new OpenFileDialog { Multiselect = true, Title = Loc.T("Shares_AddFilesTitle"), CheckFileExists = true };
        if (dlg.ShowDialog(Application.Current.MainWindow) == true) AddPaths(dlg.FileNames, target);
    }

    private void AddFolder(ShareNodeViewModel? target)
    {
        var dlg = new OpenFolderDialog { Multiselect = true, Title = Loc.T("Shares_AddFolderTitle") };
        if (dlg.ShowDialog(Application.Current.MainWindow) == true) AddPaths(dlg.FolderNames, target);
    }

    public void AddPaths(IEnumerable<string> paths, ShareNodeViewModel? target = null)
    {
        var folder = TargetOf(target);
        ShareNodeViewModel? last = null;
        int added = 0;

        foreach (var raw in paths)
        {
            string full;
            try { full = Path.GetFullPath(raw); }
            catch { continue; }
            if (!File.Exists(full) && !Directory.Exists(full)) continue;
            if (folder.Children.Any(c => string.Equals(c.SourcePath, full, StringComparison.OrdinalIgnoreCase))) continue;

            var node = ShareNode.FromPath(full);
            node.Name = NameRules.MakeUnique(node.Name, folder.ModelChildren.Select(n => n.Name));
            folder.ModelChildren.Add(node);
            var vm = new ShareNodeViewModel(this, node, folder);
            folder.Children.Add(vm);
            last = vm;
            added++;
        }

        if (added == 0) return;
        folder.IsExpanded = true;
        folder.Refresh();
        Select(last!);
        OnTreeChanged();
        App.Notify(Loc.T("Shares_AddedTitle"), Loc.F("Shares_Added", added, folder.VirtualPath));
    }

    private void NewFolder(ShareNodeViewModel? target)
    {
        var folder = TargetOf(target);
        var node = ShareNode.CreateVirtualFolder(NameRules.MakeUnique(Loc.T("Shares_NewFolderName"), folder.ModelChildren.Select(n => n.Name)));
        folder.ModelChildren.Add(node);
        var vm = new ShareNodeViewModel(this, node, folder);
        folder.Children.Add(vm);
        folder.IsExpanded = true;
        folder.Refresh();
        Select(vm);
        OnTreeChanged();
        RenameRequested?.Invoke(vm);
    }

    // ---- Editing ------------------------------------------------------------

    public void Rename(ShareNodeViewModel node, string? newName)
    {
        if (node.Model is null) return;
        newName = (newName ?? "").Trim();
        if (newName == node.Model.Name) return;

        string? error = null;
        if (!NameRules.IsValid(newName))
            error = Loc.T("Shares_InvalidName");
        else if (node.Parent is { } parent && parent.ModelChildren.Any(n => n != node.Model && n.Name.Equals(newName, StringComparison.OrdinalIgnoreCase)))
            error = Loc.F("Shares_NameExists", newName);

        if (error is not null)
        {
            App.Notify(Loc.T("Shares_RenameFailed"), error, ControlAppearance.Caution, SymbolRegular.Warning24);
            node.Refresh(); // revert the text box
            return;
        }

        node.Model.Name = newName;
        node.Refresh(true);
        OnTreeChanged();
    }

    private async Task RemoveAsync(ShareNodeViewModel? node)
    {
        if (node?.Model is null || node.Parent is null) return;

        var box = new Wpf.Ui.Controls.MessageBox
        {
            Title = Loc.T("Shares_RemoveTitle"),
            Content = Loc.F(node.IsFolder && node.Children.Count > 0 ? "Shares_RemoveFolderText" : "Shares_RemoveText", node.Name),
            PrimaryButtonText = Loc.T("Common_Remove"),
            CloseButtonText = Loc.T("Common_Cancel"),
            Owner = Application.Current.MainWindow,
        };
        if (await box.ShowDialogAsync() != Wpf.Ui.Controls.MessageBoxResult.Primary) return;

        var parent = node.Parent;
        parent.ModelChildren.Remove(node.Model);
        parent.Children.Remove(node);
        parent.Refresh();
        Select(parent);
        OnTreeChanged();
    }

    /// <summary>Moves a node into another folder (drag &amp; drop inside the tree).</summary>
    public void Move(ShareNodeViewModel node, ShareNodeViewModel? target)
    {
        if (node.Model is null || node.Parent is null) return;
        var folder = TargetOf(target);
        if (folder == node || folder == node.Parent || folder.IsDescendantOf(node)) return;

        var oldParent = node.Parent;
        oldParent.ModelChildren.Remove(node.Model);
        oldParent.Children.Remove(node);

        node.Model.Name = NameRules.MakeUnique(node.Model.Name, folder.ModelChildren.Select(n => n.Name));
        folder.ModelChildren.Add(node.Model);
        folder.Children.Add(node);
        node.Parent = folder;
        folder.IsExpanded = true;

        oldParent.Refresh();
        folder.Refresh();
        node.Refresh(true);
        Select(node);
        OnTreeChanged();
    }

    private void ChangeSource(ShareNodeViewModel? node)
    {
        if (node?.Model is not { } model || !node.IsPhysical) return;

        string? path = null;
        if (model.Kind == ShareNodeKind.File)
        {
            var dlg = new OpenFileDialog { Title = Loc.T("Shares_ChangeSource"), FileName = model.SourcePath ?? "" };
            if (dlg.ShowDialog(Application.Current.MainWindow) == true) path = dlg.FileName;
        }
        else
        {
            var dlg = new OpenFolderDialog { Title = Loc.T("Shares_ChangeSource"), InitialDirectory = model.SourcePath ?? "" };
            if (dlg.ShowDialog(Application.Current.MainWindow) == true) path = dlg.FolderName;
        }
        if (path is null) return;

        model.SourcePath = Path.GetFullPath(path);
        node.Refresh();
        OnTreeChanged();
    }

    // ---- Links ----------------------------------------------------------------

    public string? BuildLink(ShareNodeViewModel? node, string scheme)
    {
        node ??= Root;
        var s = App.Config.Config.Server;
        string host = NetworkInfo.GetReachableHosts(App.Host.Settings.BindAddress).FirstOrDefault() ?? "localhost";
        int port = scheme == "ftp" ? s.FtpPort : s.HttpPort;
        int defaultPort = scheme == "ftp" ? 21 : 80;

        var segments = new List<string>();
        for (var n = node; n is { IsRoot: false }; n = n.Parent) segments.Insert(0, n.PublishedName);
        string path = "/" + string.Join("/", segments.Select(Uri.EscapeDataString));
        if (node.IsFolder && !path.EndsWith('/')) path += "/";

        return port == defaultPort ? $"{scheme}://{host}{path}" : $"{scheme}://{host}:{port}{path}";
    }

    private void CopyLink(ShareNodeViewModel? node, string scheme)
    {
        if (BuildLink(node, scheme) is { } url && Shell.CopyText(url))
            App.Notify(Loc.T("Common_Copied"), url);
    }

    // ------------------------------------------------------------------------

    private void Select(ShareNodeViewModel node)
    {
        for (var p = node.Parent; p is not null; p = p.Parent) p.IsExpanded = true;
        node.IsSelected = true;
        Selected = node;
    }

    /// <summary>Publishes the edited tree to the servers and saves the config.</summary>
    public void OnTreeChanged()
    {
        App.Host.UpdateShares(App.Config.Config.Shares);
        App.Config.SaveSoon();
        OnPropertyChanged(nameof(IsEmpty));
        OnPropertyChanged(nameof(SelectedHttpLink));
        OnPropertyChanged(nameof(SelectedFtpLink));
        App.DashboardVm?.Refresh();
    }
}
