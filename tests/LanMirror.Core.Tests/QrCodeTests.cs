using LanMirror.Core.Services;
using ZXing;
using ZXing.Common;

namespace LanMirror.Core.Tests;

public sealed class QrCodeTests
{
    [Theory]
    [InlineData("http://192.168.1.37:8080/")]
    [InlineData("ftp://10.0.0.5:2121/")]
    [InlineData("http://[fe80::1c2b:3a4d:5e6f:7a8b%12]:8080/")]
    [InlineData("http://my-very-long-computer-name.home.arpa:65535/Дистрибутивы/Linux/")]
    public void Code_reads_back_as_the_same_text(string text)
    {
        var modules = QrCode.Create(text);

        Assert.Equal(text, Decode(modules));
    }

    [Fact]
    public void Code_is_square_with_a_light_quiet_zone()
    {
        var modules = QrCode.Create("http://192.168.1.37:8080/");
        int size = modules.GetLength(0);

        Assert.Equal(size, modules.GetLength(1));
        Assert.Equal(0, (size - 2 * QrCode.QuietZone - 17) % 4); // 17 + 4 × version modules: 21, 25, 29…
        for (int i = 0; i < size; i++)
        {
            for (int b = 0; b < QrCode.QuietZone; b++)
            {
                Assert.False(modules[b, i]);
                Assert.False(modules[size - 1 - b, i]);
                Assert.False(modules[i, b]);
                Assert.False(modules[i, size - 1 - b]);
            }
        }
        // The top-left finder pattern starts right after the quiet zone.
        Assert.True(modules[QrCode.QuietZone, QrCode.QuietZone]);
    }

    [Fact]
    public void Text_rendering_has_one_line_per_two_rows()
    {
        var modules = QrCode.Create("http://192.168.1.37:8080/");
        int size = modules.GetLength(0);

        var lines = QrCode.ToText(modules).Split('\n', StringSplitOptions.RemoveEmptyEntries);

        Assert.Equal((size + 1) / 2, lines.Length);
        Assert.All(lines, l => Assert.Equal(size, l.Length));
        Assert.Equal(new string('█', size), lines[0]); // quiet zone: light, drawn as blocks
    }

    /// <summary>Draws the modules as a grayscale image (dark = 0) and decodes it with ZXing.</summary>
    private static string? Decode(bool[,] modules, int scale = 4)
    {
        int size = modules.GetLength(0);
        int pixels = size * scale;
        var gray = new byte[pixels * pixels];
        for (int y = 0; y < pixels; y++)
        {
            for (int x = 0; x < pixels; x++)
            {
                gray[y * pixels + x] = modules[y / scale, x / scale] ? (byte)0 : (byte)255;
            }
        }

        var source = new RGBLuminanceSource(gray, pixels, pixels, RGBLuminanceSource.BitmapFormat.Gray8);
        var reader = new BarcodeReaderGeneric
        {
            Options = new DecodingOptions { PossibleFormats = [BarcodeFormat.QR_CODE], PureBarcode = true },
        };
        return reader.Decode(source)?.Text;
    }
}
