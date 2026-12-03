using System.Text;
using QRCoder;

namespace LanMirror.Core.Services;

/// <summary>QR codes of server addresses, to open them with a phone camera.</summary>
public static class QrCode
{
    /// <summary>Width of the light border around the code, in modules, as the QR standard requires.</summary>
    public const int QuietZone = 4;

    /// <summary>
    /// The modules of a QR code for <paramref name="text"/>: <c>true</c> is dark. Row-major
    /// (<c>[row, column]</c>), square, including the <see cref="QuietZone"/>.
    /// </summary>
    public static bool[,] Create(string text)
    {
        ArgumentException.ThrowIfNullOrEmpty(text);
        using var generator = new QRCodeGenerator();
        // Level M (15 % recovery) keeps the code small for a URL and survives a glare on the screen.
        using var data = generator.CreateQrCode(text, QRCodeGenerator.ECCLevel.M);

        // QRCoder's matrix already has its own quiet zone; take the code itself and add ours, so the
        // result does not depend on that detail.
        var matrix = data.ModuleMatrix;
        int border = (matrix.Count - (17 + 4 * data.Version)) / 2;
        int size = 17 + 4 * data.Version;
        var modules = new bool[size + 2 * QuietZone, size + 2 * QuietZone];
        for (int y = 0; y < size; y++)
        {
            for (int x = 0; x < size; x++)
            {
                modules[y + QuietZone, x + QuietZone] = matrix[y + border][x + border];
            }
        }
        return modules;
    }

    /// <summary>
    /// Renders the code for a terminal with Unicode half blocks, two rows of modules per line. Light modules
    /// are drawn as blocks, so the code reads correctly on the usual dark console background.
    /// </summary>
    public static string ToText(bool[,] modules)
    {
        int size = modules.GetLength(0);
        var sb = new StringBuilder();
        for (int y = 0; y < size; y += 2)
        {
            for (int x = 0; x < size; x++)
            {
                bool top = !modules[y, x];
                bool bottom = y + 1 < size ? !modules[y + 1, x] : true;
                sb.Append((top, bottom) switch
                {
                    (true, true) => '█',
                    (true, false) => '▀',
                    (false, true) => '▄',
                    _ => ' ',
                });
            }
            sb.Append('\n');
        }
        return sb.ToString();
    }
}
