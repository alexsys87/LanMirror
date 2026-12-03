using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using LanMirror.Localization;
using Wpf.Ui.Controls;
using MenuItem = System.Windows.Controls.MenuItem;
using WinForms = System.Windows.Forms;

namespace LanMirror.Services;

/// <summary>
/// Notification-area icon. Uses the reliable WinForms NotifyIcon for the icon itself and a
/// WPF ContextMenu (styled by WPF-UI, localized via DynamicResource) for the menu.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private readonly WinForms.NotifyIcon _icon;
    private readonly ContextMenu _menu;
    private readonly MenuItem _toggleItem;
    private readonly MenuItem _copyHttpItem;
    private readonly MenuItem _openBrowserItem;
    private readonly MenuItem _qrItem;

    public TrayIcon(Action showWindow, Action toggleServers, Action openInBrowser, Action copyHttpLink, Action showQrCode, Action exit)
    {
        _icon = new WinForms.NotifyIcon
        {
            Icon = LoadIcon(),
            Text = "LanMirror",
            Visible = false,
        };
        _icon.MouseClick += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Left) showWindow();
        };
        _icon.MouseUp += (_, e) =>
        {
            if (e.Button == WinForms.MouseButtons.Right) ShowMenu();
        };
        _icon.BalloonTipClicked += (_, _) => showWindow();

        _menu = new ContextMenu { Placement = PlacementMode.MousePoint, StaysOpen = false };
        _menu.Items.Add(Item("Tray_Open", SymbolRegular.Window24, showWindow, bold: true));
        _menu.Items.Add(new Separator());
        _toggleItem = Item("Tray_Stop", SymbolRegular.Stop24, toggleServers);
        _menu.Items.Add(_toggleItem);
        _openBrowserItem = Item("Tray_OpenBrowser", SymbolRegular.Globe24, openInBrowser);
        _menu.Items.Add(_openBrowserItem);
        _copyHttpItem = Item("Tray_CopyLink", SymbolRegular.Copy24, copyHttpLink);
        _menu.Items.Add(_copyHttpItem);
        _qrItem = Item("Tray_ShowQr", SymbolRegular.QrCode24, showQrCode);
        _menu.Items.Add(_qrItem);
        _menu.Items.Add(new Separator());
        _menu.Items.Add(Item("Tray_Exit", SymbolRegular.Power24, exit));
    }

    public bool Visible
    {
        get => _icon.Visible;
        set => _icon.Visible = value;
    }

    public void Update(bool running, bool httpRunning, string tooltip)
    {
        _toggleItem.SetResourceReference(HeaderedItemsControl.HeaderProperty, running ? "Tray_Stop" : "Tray_Start");
        _toggleItem.Icon = new SymbolIcon { Symbol = running ? SymbolRegular.Stop24 : SymbolRegular.Play24 };
        _openBrowserItem.IsEnabled = httpRunning;
        _copyHttpItem.IsEnabled = httpRunning;
        _qrItem.IsEnabled = running;
        // NotifyIcon.Text is limited to 127 characters.
        _icon.Text = tooltip.Length > 127 ? tooltip[..127] : tooltip;
    }

    public void ShowBalloon(string title, string text)
    {
        if (!_icon.Visible) return;
        _icon.ShowBalloonTip(3000, title, text, WinForms.ToolTipIcon.Info);
    }

    private static MenuItem Item(string key, SymbolRegular symbol, Action action, bool bold = false)
    {
        var item = new MenuItem { Icon = new SymbolIcon { Symbol = symbol } };
        item.SetResourceReference(HeaderedItemsControl.HeaderProperty, key);
        if (bold) item.FontWeight = FontWeights.SemiBold;
        item.Click += (_, _) => action();
        return item;
    }

    private void ShowMenu()
    {
        _menu.IsOpen = true;
        // Without this the menu would not close when the user clicks elsewhere.
        if (PresentationSource.FromVisual(_menu) is HwndSource source)
        {
            SetForegroundWindow(source.Handle);
        }
        _menu.Focus();
    }

    private static System.Drawing.Icon LoadIcon()
    {
        var info = Application.GetResourceStream(new Uri("pack://application:,,,/Assets/app.ico"));
        if (info is null) return System.Drawing.SystemIcons.Application;
        using var stream = info.Stream;
        return new System.Drawing.Icon(stream, WinForms.SystemInformation.SmallIconSize);
    }

    public void Dispose()
    {
        _icon.Visible = false;
        _icon.Dispose();
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);
}
