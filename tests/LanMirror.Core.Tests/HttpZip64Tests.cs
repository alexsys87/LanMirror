using System.Buffers.Binary;
using System.Net;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using LanMirror.Core.Models;

namespace LanMirror.Core.Tests;

/// <summary>
/// A folder with a file larger than 4 GiB is streamed as ZIP64. The file is created sparse (no disk
/// space on Linux, unwritten clusters on NTFS) and the archive is checked from its tail while it is
/// downloaded, so the test needs neither 4 GiB of memory nor of disk space for the result.
/// </summary>
public sealed class HttpZip64Tests
{
    private const long BigLength = 4L * 1024 * 1024 * 1024 + 1024 * 1024 + 123; // 4 GiB + 1 MiB + 123 bytes

    [Fact]
    public async Task Folder_with_file_over_4_GiB_is_streamed_as_zip64()
    {
        await using var server = await TestServer.StartAsync(s => s.FtpEnabled = false, (root, shares) =>
        {
            string big = Path.Combine(root, "big");
            Directory.CreateDirectory(big);
            using (var fs = new FileStream(Path.Combine(big, "big.img"), FileMode.CreateNew))
            {
                MakeSparse(fs.SafeFileHandle);
                fs.SetLength(BigLength);
            }
            File.WriteAllText(Path.Combine(big, "zz-after.txt"), "after");
            shares.Add(ShareNode.FromPath(big));
        });
        using var http = server.CreateHttpClient();

        using var res = await http.GetAsync("big/?zip", HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.OK, res.StatusCode);

        var (total, tail) = await ReadTotalAndTailAsync(await res.Content.ReadAsStreamAsync(), 1024 * 1024);
        Assert.True(total > BigLength, $"The archive has only {total} bytes.");

        var entries = ReadCentralDirectory(tail, total);
        var big = Assert.Single(entries, e => e.Name == "big.img");
        Assert.Equal(BigLength, big.UncompressedSize);
        Assert.True(big.CompressedSize > uint.MaxValue, "The compressed size must not be truncated to 32 bits.");
        var after = Assert.Single(entries, e => e.Name == "zz-after.txt");
        Assert.True(after.LocalHeaderOffset > uint.MaxValue, "Entries after the 4 GiB mark need a 64-bit offset.");
    }

    /// <summary>On NTFS a file is sparse only when asked; elsewhere extending a file already leaves a hole.</summary>
    private static void MakeSparse(SafeFileHandle handle)
    {
        if (OperatingSystem.IsWindows())
        {
            const uint FsctlSetSparse = 0x000900C4;
            DeviceIoControl(handle, FsctlSetSparse, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(SafeFileHandle device, uint controlCode, IntPtr inBuffer, uint inBufferSize,
        IntPtr outBuffer, uint outBufferSize, out uint bytesReturned, IntPtr overlapped);

    private static async Task<(long Total, byte[] Tail)> ReadTotalAndTailAsync(Stream stream, int tailSize)
    {
        var ring = new byte[tailSize];
        var buffer = new byte[1024 * 1024];
        long total = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        int n;
        while ((n = await stream.ReadAsync(buffer, cts.Token)) > 0)
        {
            for (int copied = 0; copied < n;)
            {
                int pos = (int)((total + copied) % tailSize);
                int chunk = Math.Min(n - copied, tailSize - pos);
                Buffer.BlockCopy(buffer, copied, ring, pos, chunk);
                copied += chunk;
            }
            total += n;
        }

        int length = (int)Math.Min(total, tailSize);
        var tail = new byte[length];
        for (int i = 0; i < length; i++) tail[i] = ring[(int)((total - length + i) % tailSize)];
        return (total, tail);
    }

    private sealed record Entry(string Name, long CompressedSize, long UncompressedSize, long LocalHeaderOffset);

    /// <summary>Parses the end of a ZIP64 archive: EOCD → ZIP64 locator → ZIP64 EOCD → central directory.</summary>
    private static List<Entry> ReadCentralDirectory(byte[] tail, long total)
    {
        long tailStart = total - tail.Length;
        int eocd = LastIndexOf(tail, 0x06054b50);
        Assert.True(eocd >= 0, "End of central directory record not found.");
        Assert.Equal(tail.Length, eocd + 22 + BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocd + 20)));

        int locator = eocd - 20;
        Assert.True(locator >= 0 && U32(tail, locator) == 0x07064b50, "ZIP64 end of central directory locator not found.");
        long zip64EocdOffset = (long)U64(tail, locator + 8);
        int zip64Eocd = (int)(zip64EocdOffset - tailStart);
        Assert.True(zip64Eocd >= 0 && U32(tail, zip64Eocd) == 0x06064b50, "ZIP64 end of central directory record not found.");

        long entryCount = (long)U64(tail, zip64Eocd + 32);
        long cdSize = (long)U64(tail, zip64Eocd + 40);
        long cdOffset = (long)U64(tail, zip64Eocd + 48);
        Assert.Equal(zip64EocdOffset, cdOffset + cdSize);

        var entries = new List<Entry>();
        int p = (int)(cdOffset - tailStart);
        for (long i = 0; i < entryCount; i++)
        {
            Assert.Equal(0x02014b50u, U32(tail, p));
            long compressed = U32(tail, p + 20);
            long uncompressed = U32(tail, p + 24);
            int nameLength = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(p + 28));
            int extraLength = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(p + 30));
            int commentLength = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(p + 32));
            long offset = U32(tail, p + 42);
            string name = System.Text.Encoding.UTF8.GetString(tail, p + 46, nameLength);

            // ZIP64 extended information: only the fields whose 32-bit value is 0xFFFFFFFF, in this order.
            for (int x = p + 46 + nameLength; x < p + 46 + nameLength + extraLength;)
            {
                int id = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(x));
                int size = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(x + 2));
                if (id == 0x0001)
                {
                    int f = x + 4;
                    if (uncompressed == uint.MaxValue) { uncompressed = (long)U64(tail, f); f += 8; }
                    if (compressed == uint.MaxValue) { compressed = (long)U64(tail, f); f += 8; }
                    if (offset == uint.MaxValue) { offset = (long)U64(tail, f); }
                }
                x += 4 + size;
            }

            entries.Add(new Entry(name, compressed, uncompressed, offset));
            p += 46 + nameLength + extraLength + commentLength;
        }
        return entries;
    }

    private static int LastIndexOf(byte[] data, uint signature)
    {
        for (int i = data.Length - 22; i >= 0; i--)
        {
            if (U32(data, i) == signature) return i;
        }
        return -1;
    }

    private static uint U32(byte[] data, int offset) => BinaryPrimitives.ReadUInt32LittleEndian(data.AsSpan(offset));

    private static ulong U64(byte[] data, int offset) => BinaryPrimitives.ReadUInt64LittleEndian(data.AsSpan(offset));
}
