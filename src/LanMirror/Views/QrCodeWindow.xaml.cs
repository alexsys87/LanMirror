using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using LanMirror.Core.Services;
using LanMirror.Localization;
using LanMirror.Services;
using Microsoft.Win32;
using Wpf.Ui.Controls;

namespace LanMirror.Views;

/// <summary>QR code of a server address, to open the share from a phone.</summary>
public partial class QrCodeWindow : FluentWindow
{
    /// <summary>Pixels per module of the saved PNG.</summary>
    private const int PngScale = 12;

    /// <summary>Size of the code on screen, in device-independent pixels (approximately).</summary>
    private const double DisplaySize = 280;

    private bool[,]? _modules;

    public QrCodeWindow()
    {
        InitializeComponent();
    }

    public string? SelectedUrl => UrlBox.SelectedItem as string;

    /// <summary>Shows <paramref name="urls"/> in the list and selects <paramref name="selected"/> (or the first one).</summary>
    public void SetUrls(IReadOnlyList<string> urls, string? selected)
    {
        UrlBox.ItemsSource = urls;
        UrlBox.SelectedItem = selected is not null && urls.Contains(selected) ? selected : urls.FirstOrDefault();
        UrlBox.Visibility = urls.Count > 1 ? Visibility.Visible : Visibility.Collapsed;
    }

    private void OnUrlChanged(object sender, SelectionChangedEventArgs e)
    {
        if (SelectedUrl is not { } url) return;
        _modules = QrCode.Create(url);
        int n = _modules.GetLength(0);
        QrImage.Source = Render(_modules, 1);
        // A whole number of device-independent pixels per module keeps the modules even at 100 % scaling.
        double perModule = Math.Max(4, Math.Floor(DisplaySize / n));
        QrImage.Width = QrImage.Height = perModule * n;

        UrlText.Text = url;
        UrlText.ToolTip = url;
        NoteText.Text = url.StartsWith("ftp:", StringComparison.OrdinalIgnoreCase)
            ? Loc.T("Qr_FtpNote")
            : url.StartsWith("sftp:", StringComparison.OrdinalIgnoreCase) ? Loc.T("Qr_SftpNote")
            : App.Config.Config.Server.HttpRequireAuth ? Loc.T("Qr_AuthNote") : "";
        NoteText.Visibility = NoteText.Text.Length > 0 ? Visibility.Visible : Visibility.Collapsed;
    }

    /// <summary>Black modules on white, <paramref name="scale"/> pixels per module, without smoothing.</summary>
    private static BitmapSource Render(bool[,] modules, int scale)
    {
        int n = modules.GetLength(0);
        int size = n * scale;
        var pixels = new byte[size * size];
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                pixels[y * size + x] = modules[y / scale, x / scale] ? (byte)0 : (byte)255;
            }
        }
        var bitmap = BitmapSource.Create(size, size, 96, 96, PixelFormats.Gray8, null, pixels, size);
        bitmap.Freeze();
        return bitmap;
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        if (SelectedUrl is { } url && Shell.CopyText(url)) App.Notify(Loc.T("Common_Copied"), url);
    }

    private void OnSaveClick(object sender, RoutedEventArgs e)
    {
        if (_modules is null) return;
        var dialog = new SaveFileDialog
        {
            Title = Loc.T("Qr_SaveTitle"),
            FileName = "LanMirror-QR.png",
            DefaultExt = ".png",
            Filter = "PNG (*.png)|*.png",
            AddExtension = true,
        };
        if (dialog.ShowDialog(this) != true) return;

        try
        {
            var encoder = new PngBitmapEncoder();
            encoder.Frames.Add(BitmapFrame.Create(Render(_modules, PngScale)));
            using var stream = File.Create(dialog.FileName);
            encoder.Save(stream);
            App.Notify(Loc.T("Qr_Saved"), dialog.FileName);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            App.ReportError(ex);
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
