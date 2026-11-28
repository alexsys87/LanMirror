using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using LanMirror.ViewModels;

namespace LanMirror.Views.Pages;

public partial class SharesPage : Page
{
    private const string NodeFormat = "LanMirror.ShareNode";

    private readonly SharesViewModel _vm;
    private Point _dragStart;
    private ShareNodeViewModel? _dragCandidate;

    public SharesPage()
    {
        InitializeComponent();
        _vm = App.SharesVm;
        DataContext = _vm;
        _vm.RenameRequested += OnRenameRequested;
    }

    private void OnRenameRequested(ShareNodeViewModel node)
    {
        Dispatcher.BeginInvoke(DispatcherPriority.Input, () =>
        {
            NameBox.Focus();
            Keyboard.Focus(NameBox);
            NameBox.SelectAll();
        });
    }

    private void OnNameKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            NameBox.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
            Tree.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            NameBox.GetBindingExpression(TextBox.TextProperty)?.UpdateTarget();
            Tree.Focus();
            e.Handled = true;
        }
    }

    // ---- Selection on right click (so the context menu acts on the clicked item) --------------

    private void OnTreeRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (FindItem(e.OriginalSource as DependencyObject) is { } item)
        {
            item.IsSelected = true;
            item.Focus();
        }
    }

    // ---- Drag inside the tree (move) ------------------------------------------------------------

    private void OnTreeMouseDown(object sender, MouseButtonEventArgs e)
    {
        _dragStart = e.GetPosition(Tree);
        _dragCandidate = FindItem(e.OriginalSource as DependencyObject)?.DataContext as ShareNodeViewModel;
    }

    private void OnTreeMouseMove(object sender, MouseEventArgs e)
    {
        if (e.LeftButton != MouseButtonState.Pressed || _dragCandidate is null || _dragCandidate.IsRoot) return;

        var pos = e.GetPosition(Tree);
        if (Math.Abs(pos.X - _dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
            Math.Abs(pos.Y - _dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;

        var node = _dragCandidate;
        _dragCandidate = null;
        DragDrop.DoDragDrop(Tree, new DataObject(NodeFormat, node), DragDropEffects.Move);
    }

    // ---- Drop: files from Explorer or a node from the tree --------------------------------

    private void OnDragOver(object sender, DragEventArgs e)
    {
        if (e.Data.GetDataPresent(DataFormats.FileDrop))
        {
            e.Effects = DragDropEffects.Copy | DragDropEffects.Link;
        }
        else if (e.Data.GetData(NodeFormat) is ShareNodeViewModel node)
        {
            var target = TargetAt(e.OriginalSource as DependencyObject);
            var folder = target is null ? _vm.Root : target.IsFolder ? target : target.Parent ?? _vm.Root;
            bool ok = folder != node && folder != node.Parent && !folder.IsDescendantOf(node);
            e.Effects = ok ? DragDropEffects.Move : DragDropEffects.None;
        }
        else
        {
            e.Effects = DragDropEffects.None;
        }
        e.Handled = true;
    }

    private void OnDrop(object sender, DragEventArgs e)
    {
        var target = TargetAt(e.OriginalSource as DependencyObject);

        if (e.Data.GetData(DataFormats.FileDrop) is string[] paths)
        {
            _vm.AddPaths(paths, target ?? _vm.Root);
        }
        else if (e.Data.GetData(NodeFormat) is ShareNodeViewModel node)
        {
            _vm.Move(node, target ?? _vm.Root);
        }
        e.Handled = true;
    }

    private static ShareNodeViewModel? TargetAt(DependencyObject? source) =>
        FindItem(source)?.DataContext as ShareNodeViewModel;

    private static TreeViewItem? FindItem(DependencyObject? d)
    {
        while (d is not null and not TreeViewItem)
        {
            d = d is Visual or System.Windows.Media.Media3D.Visual3D
                ? VisualTreeHelper.GetParent(d)
                : LogicalTreeHelper.GetParent(d);
        }
        return d as TreeViewItem;
    }
}
