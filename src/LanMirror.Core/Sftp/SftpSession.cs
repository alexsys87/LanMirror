using System.Buffers;
using System.Buffers.Binary;
using System.Globalization;
using System.Text;
using LanMirror.Core.Http;
using LanMirror.Core.Services;
using LanMirror.Core.Vfs;
using Microsoft.Win32.SafeHandles;

namespace LanMirror.Core.Sftp;

/// <summary>
/// The SFTP protocol, version 3 (draft-ietf-secsh-filexfer-02, what OpenSSH, WinSCP, FileZilla and rclone use),
/// over the shared folders. Requests are answered one after another, in the order they come.
/// </summary>
internal sealed class SftpSession : IDisposable
{
    // Packet types.
    private const byte Init = 1, Version = 2, Open = 3, CloseHandle = 4, Read = 5, Write = 6, LStat = 7, FStat = 8,
        SetStat = 9, FSetStat = 10, OpenDir = 11, ReadDir = 12, Remove = 13, MkDir = 14, RmDir = 15, RealPath = 16,
        Stat = 17, Rename = 18, ReadLink = 19, Symlink = 20, Extended = 200;

    private const byte StatusPacket = 101, HandlePacket = 102, DataPacket = 103, NamePacket = 104, AttrsPacket = 105, ExtendedReply = 201;

    // Status codes.
    internal const uint Ok = 0, Eof = 1, NoSuchFile = 2, PermissionDenied = 3, Failure = 4, BadMessage = 5, OpUnsupported = 8;

    // Open flags.
    private const uint FxRead = 1, FxWrite = 2, FxAppend = 4, FxCreate = 8, FxTruncate = 0x10, FxExclusive = 0x20;

    // Attribute flags.
    private const uint AttrSize = 1, AttrUidGid = 2, AttrPermissions = 4, AttrTimes = 8, AttrExtended = 0x80000000;

    /// <summary>The largest request accepted (OpenSSH: 256 KiB); a WRITE carries at most this much data.</summary>
    internal const int MaxPacket = 256 * 1024 + 1024;

    /// <summary>The most a READ returns.</summary>
    internal const int MaxRead = 256 * 1024 - 1024;

    private const int MaxHandles = 256;
    private const int NamesPerReadDir = 100;

    private static readonly Encoding Utf8 = new UTF8Encoding(false);

    private readonly ServerHost _host;
    private readonly Stream _stream;
    private readonly string _client;
    private readonly bool _anonymous;
    private readonly Dictionary<string, Handle> _handles = new(StringComparer.Ordinal);
    private readonly BandwidthLimiter _limiter = new();
    private readonly PacketWriter _out = new();
    private uint _nextHandle;
    private bool _disposed;

    public SftpSession(ServerHost host, Stream stream, string client, bool anonymous)
    {
        _host = host;
        _stream = stream;
        _client = client;
        _anonymous = anonymous;
    }

    private bool Ru => WebText.Language == "ru";

    /// <summary>Changes are allowed in the settings and the user logged in with the password.</summary>
    private bool CanWrite => _host.Settings.SftpAllowWrite && !_anonymous;

    /// <summary>Entries inside a shared folder on disk; the published entries themselves cannot be changed.</summary>
    private bool CanChange(VfsItem item) => CanWrite && item is { PhysicalPath: not null, Node: null };

    public async Task RunAsync(CancellationToken ct)
    {
        byte[] header = new byte[4];
        byte[] buffer = ArrayPool<byte>.Shared.Rent(MaxPacket);
        try
        {
            bool initialized = false;
            while (!ct.IsCancellationRequested)
            {
                if (!await ReadExactAsync(header, 4, ct).ConfigureAwait(false)) return;
                uint length = BinaryPrimitives.ReadUInt32BigEndian(header);
                if (length is 0 or > MaxPacket) return; // not SFTP, or a client gone wrong

                if (!await ReadExactAsync(buffer, (int)length, ct).ConfigureAwait(false)) return;
                var reader = new PacketReader(buffer, (int)length);
                byte type = reader.Byte();

                if (!initialized)
                {
                    if (type != Init) return;
                    initialized = true;
                    await SendVersionAsync(ct).ConfigureAwait(false);
                    continue;
                }

                uint id = 0;
                try
                {
                    id = reader.UInt32();
                    await HandleAsync(type, id, reader, ct).ConfigureAwait(false);
                }
                catch (SftpException ex)
                {
                    await SendStatusAsync(id, ex.Code, ex.Message, ct).ConfigureAwait(false);
                }
                catch (PacketException)
                {
                    await SendStatusAsync(id, BadMessage, "Malformed request", ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
                {
                    await SendStatusAsync(id, NoSuchFile, "No such file", ct).ConfigureAwait(false);
                }
                catch (UnauthorizedAccessException)
                {
                    await SendStatusAsync(id, PermissionDenied, "Permission denied", ct).ConfigureAwait(false);
                }
                catch (IOException ex) when (ex is not EndOfStreamException && _stream.CanWrite)
                {
                    await SendStatusAsync(id, Failure, ex.Message, ct).ConfigureAwait(false);
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task<bool> ReadExactAsync(byte[] buffer, int count, CancellationToken ct)
    {
        int done = 0;
        while (done < count)
        {
            int n = await _stream.ReadAsync(buffer.AsMemory(done, count - done), ct).ConfigureAwait(false);
            if (n == 0) return false;
            done += n;
        }
        return true;
    }

    private Task HandleAsync(byte type, uint id, PacketReader r, CancellationToken ct) => type switch
    {
        Open => OpenAsync(id, r, ct),
        CloseHandle => CloseAsync(id, r, ct),
        Read => ReadAsync(id, r, ct),
        Write => WriteAsync(id, r, ct),
        LStat or Stat => StatAsync(id, r, ct),
        FStat => FStatAsync(id, r, ct),
        SetStat => SetStatAsync(id, r, ct),
        FSetStat => FSetStatAsync(id, r, ct),
        OpenDir => OpenDirAsync(id, r, ct),
        ReadDir => ReadDirAsync(id, r, ct),
        Remove => RemoveAsync(id, r, ct),
        MkDir => MkDirAsync(id, r, ct),
        RmDir => RmDirAsync(id, r, ct),
        RealPath => RealPathAsync(id, r, ct),
        Rename => RenameAsync(id, r, posix: false, ct),
        Extended => ExtendedAsync(id, r, ct),
        ReadLink or Symlink => throw new SftpException(OpUnsupported, "Links are not supported"),
        _ => throw new SftpException(OpUnsupported, "Operation not supported"),
    };

    // ---- Files ------------------------------------------------------------------------------------------

    private async Task OpenAsync(uint id, PacketReader r, CancellationToken ct)
    {
        string path = r.String();
        uint flags = r.UInt32();
        r.Attributes();
        if (_handles.Count >= MaxHandles) throw new SftpException(Failure, "Too many open files");

        bool write = (flags & (FxWrite | FxAppend)) != 0;
        var item = _host.Vfs.Resolve(path);
        if (item is { IsDirectory: true }) throw new SftpException(Failure, "Is a folder");

        SafeFileHandle file;
        string virtualPath;
        if (!write)
        {
            if (item?.PhysicalPath is null) throw new SftpException(NoSuchFile, "No such file");
            file = File.OpenHandle(item.PhysicalPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous);
            virtualPath = item.VirtualPath;
        }
        else
        {
            if (!CanWrite) throw ReadOnly();
            string target;
            FileMode mode;
            if (item is not null)
            {
                if (!CanChange(item)) throw new SftpException(PermissionDenied, "This entry cannot be changed");
                if ((flags & FxCreate) != 0 && (flags & FxExclusive) != 0) throw new SftpException(Failure, "File already exists");
                target = item.PhysicalPath!;
                mode = (flags & FxTruncate) != 0 ? FileMode.Truncate : FileMode.Open;
                virtualPath = item.VirtualPath;
            }
            else
            {
                if ((flags & FxCreate) == 0) throw new SftpException(NoSuchFile, "No such file");
                (_, target, virtualPath) = ResolveNewEntry(path);
                mode = FileMode.CreateNew;
            }
            var access = (flags & FxRead) != 0 ? FileAccess.ReadWrite : FileAccess.Write;
            try
            {
                file = File.OpenHandle(target, mode, access, FileShare.ReadWrite | FileShare.Delete, FileOptions.Asynchronous);
            }
            catch (IOException ex) when (mode == FileMode.CreateNew && DiskOps.Exists(target))
            {
                throw new SftpException(Failure, ex.Message);
            }
            if (mode == FileMode.CreateNew) _host.Write("SFTP", LogLevel.Info, _client, $"CREATE {virtualPath}");
        }

        var handle = new FileHandle(file, virtualPath, write, (flags & FxAppend) != 0);
        await SendHandleAsync(id, Add(handle), ct).ConfigureAwait(false);
    }

    private async Task ReadAsync(uint id, PacketReader r, CancellationToken ct)
    {
        var handle = Get<FileHandle>(r.String());
        ulong offset = r.UInt64();
        int length = (int)Math.Min(r.UInt32(), (uint)MaxRead);
        if (offset >= (ulong)RandomAccess.GetLength(handle.File) || length == 0)
        {
            await SendStatusAsync(id, Eof, "End of file", ct).ConfigureAwait(false);
            return;
        }

        if (!handle.Counted)
        {
            handle.Counted = true;
            _host.Stats.TransferStarted();
        }

        var w = _out.Start(DataPacket, id);
        var data = w.ReserveData(length);
        int n = await RandomAccess.ReadAsync(handle.File, data, (long)offset, ct).ConfigureAwait(false);
        if (n == 0)
        {
            await SendStatusAsync(id, Eof, "End of file", ct).ConfigureAwait(false);
            return;
        }
        w.CommitData(n);

        // Speed limits apply to downloads, as for HTTP and FTP.
        _limiter.BytesPerSecond = Math.Max(0, _host.Settings.SpeedLimitPerConnectionKBps) * 1024L;
        var d1 = _limiter.Consume(n);
        var d2 = _host.GlobalLimiter.Consume(n);
        var delay = d1 > d2 ? d1 : d2;
        if (delay > TimeSpan.Zero) await Task.Delay(delay, ct).ConfigureAwait(false);

        handle.BytesRead += n;
        _host.Stats.AddBytes(n);
        await SendAsync(w, ct).ConfigureAwait(false);
    }

    private async Task WriteAsync(uint id, PacketReader r, CancellationToken ct)
    {
        var handle = Get<FileHandle>(r.String());
        ulong offset = r.UInt64();
        var data = r.Bytes();
        if (!handle.Writable) throw new SftpException(PermissionDenied, "The file is not open for writing");
        if (!CanWrite) throw ReadOnly();

        long at = handle.Append ? RandomAccess.GetLength(handle.File) : (long)offset;
        try
        {
            await RandomAccess.WriteAsync(handle.File, data, at, ct).ConfigureAwait(false);
        }
        catch (IOException ex) when (ex is not EndOfStreamException)
        {
            throw new SftpException(Failure, ex.Message);
        }
        handle.BytesWritten += data.Length;
        await SendStatusAsync(id, Ok, "", ct).ConfigureAwait(false);
    }

    private async Task CloseAsync(uint id, PacketReader r, CancellationToken ct)
    {
        string key = r.String();
        var handle = Get<Handle>(key);
        _handles.Remove(key);
        Finish(handle);
        await SendStatusAsync(id, Ok, "", ct).ConfigureAwait(false);
    }

    /// <summary>Closes a handle and logs what was transferred.</summary>
    private void Finish(Handle handle)
    {
        if (handle is not FileHandle file)
        {
            handle.Dispose();
            return;
        }

        file.Dispose();
        if (file.Counted) _host.Stats.TransferFinished();
        var seconds = (DateTime.UtcNow - file.Opened).TotalSeconds;
        string Speed(long bytes) => seconds >= 1 && bytes >= 1024 * 1024 ? ", " + Format.Speed(bytes / seconds, WebText.Language) : "";
        if (file.BytesRead > 0)
            _host.Write("SFTP", LogLevel.Info, _client, $"GET {file.VirtualPath} — {Format.Size(file.BytesRead, WebText.Language)}{Speed(file.BytesRead)}");
        if (file.BytesWritten > 0)
            _host.Write("SFTP", LogLevel.Info, _client, $"PUT {file.VirtualPath} — {Format.Size(file.BytesWritten, WebText.Language)}{Speed(file.BytesWritten)}");
    }

    // ---- Attributes -------------------------------------------------------------------------------------

    private async Task StatAsync(uint id, PacketReader r, CancellationToken ct)
    {
        var item = ResolveExisting(r.String());
        var w = _out.Start(AttrsPacket, id);
        WriteAttributes(w, item);
        await SendAsync(w, ct).ConfigureAwait(false);
    }

    private async Task FStatAsync(uint id, PacketReader r, CancellationToken ct)
    {
        var handle = Get<Handle>(r.String());
        var w = _out.Start(AttrsPacket, id);
        if (handle is FileHandle file)
        {
            var item = _host.Vfs.Resolve(file.VirtualPath);
            long length = RandomAccess.GetLength(file.File);
            WriteAttributes(w, length, isDirectory: false, writable: file.Writable || (item is not null && CanChange(item)),
                item?.LastWriteTimeUtc ?? DateTime.UtcNow);
        }
        else
        {
            WriteAttributes(w, ((DirHandle)handle).Dir);
        }
        await SendAsync(w, ct).ConfigureAwait(false);
    }

    private async Task SetStatAsync(uint id, PacketReader r, CancellationToken ct)
    {
        var item = ResolveExisting(r.String());
        ApplyAttributes(item, r.Attributes());
        await SendStatusAsync(id, Ok, "", ct).ConfigureAwait(false);
    }

    private async Task FSetStatAsync(uint id, PacketReader r, CancellationToken ct)
    {
        var handle = Get<Handle>(r.String());
        var attributes = r.Attributes();
        var item = handle switch
        {
            FileHandle f => ResolveExisting(f.VirtualPath),
            DirHandle d => d.Dir,
            _ => throw new SftpException(Failure, "Invalid handle"),
        };
        ApplyAttributes(item, attributes, handle as FileHandle);
        await SendStatusAsync(id, Ok, "", ct).ConfigureAwait(false);
    }

    /// <summary>Size and times are changed; permissions and owners have no meaning here and are ignored.</summary>
    private void ApplyAttributes(VfsItem item, Attributes a, FileHandle? open = null)
    {
        if (a.Size is null && a.ModifiedUtc is null) return;
        if (!CanWrite) throw ReadOnly();
        if (!CanChange(item)) throw new SftpException(PermissionDenied, "This entry cannot be changed");
        string path = item.PhysicalPath!;

        if (a.Size is { } size)
        {
            if (item.IsDirectory) throw new SftpException(Failure, "Is a folder");
            using var fs = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);
            fs.SetLength((long)size);
        }

        if (a.ModifiedUtc is { } modified)
        {
            if (open is { Writable: true })
            {
                // Through the handle that writes: Windows would otherwise set the time of the last write when it closes.
                File.SetLastWriteTimeUtc(open.File, modified);
                if (a.AccessedUtc is { } accessedOpen) File.SetLastAccessTimeUtc(open.File, accessedOpen);
            }
            else if (item.IsDirectory)
            {
                Directory.SetLastWriteTimeUtc(path, modified);
            }
            else
            {
                File.SetLastWriteTimeUtc(path, modified);
                if (a.AccessedUtc is { } accessed) File.SetLastAccessTimeUtc(path, accessed);
            }
        }
    }

    private void WriteAttributes(PacketWriter w, VfsItem item)
    {
        // A folder on disk can take new entries even when it is a share itself (which cannot be changed).
        bool writable = item.IsDirectory ? CanWrite && item.PhysicalPath is not null : CanChange(item);
        WriteAttributes(w, item.Length, item.IsDirectory, writable, item.LastWriteTimeUtc);
    }

    private static void WriteAttributes(PacketWriter w, long length, bool isDirectory, bool writable, DateTime modifiedUtc)
    {
        w.UInt32(AttrSize | AttrPermissions | AttrTimes);
        w.UInt64(isDirectory ? 0 : (ulong)Math.Max(0, length));
        w.UInt32(Permissions(isDirectory, writable));
        uint time = UnixTime(modifiedUtc);
        w.UInt32(time); // atime
        w.UInt32(time); // mtime
    }

    private static uint Permissions(bool isDirectory, bool writable) =>
        isDirectory ? 0x4000u | (writable ? 0x1EDu : 0x16Du) // drwxr-xr-x / dr-xr-xr-x
                    : 0x8000u | (writable ? 0x1A4u : 0x124u); // -rw-r--r-- / -r--r--r--

    private static uint UnixTime(DateTime utc)
    {
        long seconds = new DateTimeOffset(DateTime.SpecifyKind(utc, DateTimeKind.Utc)).ToUnixTimeSeconds();
        return (uint)Math.Clamp(seconds, 0, uint.MaxValue);
    }

    /// <summary>The "ls -l" line clients like the OpenSSH sftp show.</summary>
    private static string LongName(VfsItem item, uint permissions)
    {
        var sb = new StringBuilder(10);
        sb.Append(item.IsDirectory ? 'd' : '-');
        for (int shift = 6; shift >= 0; shift -= 3)
        {
            uint bits = (permissions >> shift) & 7;
            sb.Append((bits & 4) != 0 ? 'r' : '-').Append((bits & 2) != 0 ? 'w' : '-').Append((bits & 1) != 0 ? 'x' : '-');
        }
        var local = item.LastWriteTimeUtc.ToLocalTime();
        string date = Math.Abs((DateTime.Now - local).TotalDays) < 180
            ? local.ToString("MMM dd HH:mm", CultureInfo.InvariantCulture)
            : local.ToString("MMM dd  yyyy", CultureInfo.InvariantCulture);
        long size = item.IsDirectory ? 0 : item.Length;
        return $"{sb} 1 lanmirror lanmirror {size,12} {date} {item.Name}";
    }

    // ---- Folders --------------------------------------------------------------------------------------

    private async Task OpenDirAsync(uint id, PacketReader r, CancellationToken ct)
    {
        var dir = ResolveExisting(r.String());
        if (!dir.IsDirectory) throw new SftpException(Failure, "Not a folder");
        if (_handles.Count >= MaxHandles) throw new SftpException(Failure, "Too many open folders");
        await SendHandleAsync(id, Add(new DirHandle(dir)), ct).ConfigureAwait(false);
    }

    private async Task ReadDirAsync(uint id, PacketReader r, CancellationToken ct)
    {
        var handle = Get<DirHandle>(r.String());
        handle.Items ??= _host.Vfs.List(handle.Dir).OrderBy(i => i.Name, StringComparer.OrdinalIgnoreCase).ToList();
        if (handle.Next >= handle.Items.Count)
        {
            await SendStatusAsync(id, Eof, "End of folder", ct).ConfigureAwait(false);
            return;
        }

        var batch = handle.Items.Skip(handle.Next).Take(NamesPerReadDir).ToList();
        handle.Next += batch.Count;
        var w = _out.Start(NamePacket, id);
        w.UInt32((uint)batch.Count);
        foreach (var item in batch)
        {
            bool writable = item.IsDirectory ? CanWrite && item.PhysicalPath is not null : CanChange(item);
            w.String(item.Name);
            w.String(LongName(item, Permissions(item.IsDirectory, writable)));
            WriteAttributes(w, item);
        }
        await SendAsync(w, ct).ConfigureAwait(false);
    }

    private async Task MkDirAsync(uint id, PacketReader r, CancellationToken ct)
    {
        string path = r.String();
        r.Attributes();
        if (!CanWrite) throw ReadOnly();
        if (_host.Vfs.Resolve(path) is not null) throw new SftpException(Failure, "Already exists");
        var (_, target, virtualPath) = ResolveNewEntry(path);
        Directory.CreateDirectory(target);
        _host.Write("SFTP", LogLevel.Info, _client, $"MKDIR {virtualPath}");
        await SendStatusAsync(id, Ok, "", ct).ConfigureAwait(false);
    }

    private async Task RmDirAsync(uint id, PacketReader r, CancellationToken ct)
    {
        var item = ResolveExisting(r.String());
        if (!item.IsDirectory) throw new SftpException(Failure, "Not a folder");
        if (!CanWrite) throw ReadOnly();
        if (!CanChange(item)) throw new SftpException(PermissionDenied, "This entry cannot be changed");
        try
        {
            Directory.Delete(item.PhysicalPath!, recursive: false); // SFTP removes empty folders only
        }
        catch (IOException) when (Directory.Exists(item.PhysicalPath!) && Directory.EnumerateFileSystemEntries(item.PhysicalPath!).Any())
        {
            throw new SftpException(Failure, "The folder is not empty");
        }
        _host.Write("SFTP", LogLevel.Info, _client, $"RMDIR {item.VirtualPath}");
        await SendStatusAsync(id, Ok, "", ct).ConfigureAwait(false);
    }

    private async Task RemoveAsync(uint id, PacketReader r, CancellationToken ct)
    {
        var item = ResolveExisting(r.String());
        if (item.IsDirectory) throw new SftpException(Failure, "Is a folder");
        if (!CanWrite) throw ReadOnly();
        if (!CanChange(item)) throw new SftpException(PermissionDenied, "This entry cannot be changed");
        File.Delete(item.PhysicalPath!);
        _host.Write("SFTP", LogLevel.Info, _client, $"DELETE {item.VirtualPath}");
        await SendStatusAsync(id, Ok, "", ct).ConfigureAwait(false);
    }

    private async Task RenameAsync(uint id, PacketReader r, bool posix, CancellationToken ct)
    {
        var source = ResolveExisting(r.String());
        string targetPath = r.String();
        if (!CanWrite) throw ReadOnly();
        if (!CanChange(source)) throw new SftpException(PermissionDenied, "This entry cannot be changed");

        var (_, target, virtualTarget) = ResolveNewEntry(targetPath);
        string sourcePhysical = Path.GetFullPath(source.PhysicalPath!);
        bool samePath = DiskOps.SamePath(sourcePhysical, target);
        if (samePath && string.Equals(Path.GetFullPath(target), sourcePhysical.TrimEnd(Path.DirectorySeparatorChar), StringComparison.Ordinal))
        {
            await SendStatusAsync(id, Ok, "", ct).ConfigureAwait(false); // to itself
            return;
        }
        if (source.IsDirectory && Path.GetFullPath(target).StartsWith(sourcePhysical.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
            throw new SftpException(Failure, "A folder cannot be moved into itself");

        if (!samePath)
        {
            var existing = _host.Vfs.Resolve(targetPath);
            if (existing is not null || DiskOps.Exists(target))
            {
                // SFTP v3 RENAME never replaces; posix-rename@openssh.com replaces a file.
                if (!posix || existing is null || existing.IsDirectory || source.IsDirectory) throw new SftpException(Failure, "Already exists");
                if (!CanChange(existing)) throw new SftpException(PermissionDenied, "This entry cannot be changed");
                File.Move(sourcePhysical, target, overwrite: true);
                Log();
                await SendStatusAsync(id, Ok, "", ct).ConfigureAwait(false);
                return;
            }
        }

        // A change of letter case only ("a.txt" → "A.txt") on a disk that ignores case is a plain rename.
        DiskOps.Move(sourcePhysical, target, source.IsDirectory);
        Log();
        await SendStatusAsync(id, Ok, "", ct).ConfigureAwait(false);

        void Log() => _host.Write("SFTP", LogLevel.Info, _client, $"RENAME {source.VirtualPath} → {virtualTarget}");
    }

    private async Task RealPathAsync(uint id, PacketReader r, CancellationToken ct)
    {
        var segments = VirtualFileSystem.SplitPath(r.String()) ?? throw new SftpException(NoSuchFile, "No such file");
        string path = VirtualFileSystem.JoinPath(segments);
        var w = _out.Start(NamePacket, id);
        w.UInt32(1);
        w.String(path);
        w.String(path);
        w.UInt32(0); // no attributes
        await SendAsync(w, ct).ConfigureAwait(false);
    }

    // ---- Extensions -----------------------------------------------------------------------------------

    private async Task ExtendedAsync(uint id, PacketReader r, CancellationToken ct)
    {
        switch (r.String())
        {
            case "posix-rename@openssh.com":
                await RenameAsync(id, r, posix: true, ct).ConfigureAwait(false);
                break;

            case "limits@openssh.com":
                // Lets OpenSSH 8.7+ use large reads and writes instead of 32 KiB ones.
                var w = _out.Start(ExtendedReply, id);
                w.UInt64(MaxPacket);
                w.UInt64(MaxRead);
                w.UInt64(MaxPacket - 1024);
                w.UInt64(MaxHandles);
                await SendAsync(w, ct).ConfigureAwait(false);
                break;

            default:
                throw new SftpException(OpUnsupported, "Extension not supported");
        }
    }

    private async Task SendVersionAsync(CancellationToken ct)
    {
        var w = _out.Start(Version);
        w.UInt32(3);
        w.String("posix-rename@openssh.com");
        w.String("1");
        w.String("limits@openssh.com");
        w.String("1");
        await SendAsync(w, ct).ConfigureAwait(false);
    }

    // ---- Helpers --------------------------------------------------------------------------------------

    private SftpException ReadOnly() => new(PermissionDenied, _anonymous && _host.Settings.SftpAllowWrite
        ? "Anonymous users cannot change files"
        : "The server is read-only");

    private VfsItem ResolveExisting(string path) =>
        _host.Vfs.Resolve(path) ?? throw new SftpException(NoSuchFile, "No such file");

    /// <summary>
    /// For a path that is about to be created: the folder on disk it goes into, its full path on disk and its
    /// virtual path. The folder must be a folder on disk; the name must be valid on any system.
    /// </summary>
    private (VfsItem Dir, string Target, string VirtualPath) ResolveNewEntry(string path)
    {
        var segments = VirtualFileSystem.SplitPath(path);
        if (segments is null || segments.Count == 0) throw new SftpException(PermissionDenied, "This entry cannot be changed");
        string name = segments[^1];
        if (UploadNames.Sanitize(name) != name) throw new SftpException(Failure, "This name is not allowed");

        string parentPath = VirtualFileSystem.JoinPath(segments.Take(segments.Count - 1));
        var dir = _host.Vfs.Resolve(parentPath) ?? throw new SftpException(NoSuchFile, "No such folder");
        if (dir is not { IsDirectory: true, PhysicalPath: not null }) throw new SftpException(PermissionDenied, "Files cannot be created here");
        string target = Path.Combine(dir.PhysicalPath, name);
        // A hidden entry with this name (not shown when hidden files are off) is never touched.
        if (_host.Vfs.Resolve(VirtualFileSystem.Combine(dir.VirtualPath, name)) is null && DiskOps.Exists(target))
            throw new SftpException(PermissionDenied, "This entry cannot be changed");
        return (dir, target, VirtualFileSystem.Combine(dir.VirtualPath, name));
    }

    private string Add(Handle handle)
    {
        string key = (++_nextHandle).ToString(CultureInfo.InvariantCulture);
        _handles[key] = handle;
        return key;
    }

    private T Get<T>(string key) where T : Handle =>
        _handles.TryGetValue(key, out var h) && h is T t ? t : throw new SftpException(Failure, "Invalid handle");

    private async Task SendStatusAsync(uint id, uint code, string message, CancellationToken ct)
    {
        var w = _out.Start(StatusPacket, id);
        w.UInt32(code);
        w.String(message);
        w.String("en");
        await SendAsync(w, ct).ConfigureAwait(false);
    }

    private async Task SendHandleAsync(uint id, string handle, CancellationToken ct)
    {
        var w = _out.Start(HandlePacket, id);
        w.String(handle);
        await SendAsync(w, ct).ConfigureAwait(false);
    }

    private async Task SendAsync(PacketWriter w, CancellationToken ct)
    {
        await _stream.WriteAsync(w.Finish(), ct).ConfigureAwait(false);
        await _stream.FlushAsync(ct).ConfigureAwait(false);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        foreach (var handle in _handles.Values)
        {
            try { Finish(handle); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        _handles.Clear();
    }

    // ---- Types ----------------------------------------------------------------------------------------

    private abstract class Handle : IDisposable
    {
        public virtual void Dispose()
        {
        }
    }

    private sealed class FileHandle(SafeFileHandle file, string virtualPath, bool writable, bool append) : Handle
    {
        public SafeFileHandle File { get; } = file;
        public string VirtualPath { get; } = virtualPath;
        public bool Writable { get; } = writable;
        public bool Append { get; } = append;
        public DateTime Opened { get; } = DateTime.UtcNow;
        public long BytesRead { get; set; }
        public long BytesWritten { get; set; }
        public bool Counted { get; set; }

        public override void Dispose() => File.Dispose();
    }

    private sealed class DirHandle(VfsItem dir) : Handle
    {
        public VfsItem Dir { get; } = dir;
        public List<VfsItem>? Items { get; set; }
        public int Next { get; set; }
    }

    internal readonly record struct Attributes(ulong? Size, DateTime? AccessedUtc, DateTime? ModifiedUtc);

    private sealed class PacketException : Exception;

    /// <summary>Reads the fields of a request.</summary>
    private sealed class PacketReader(byte[] buffer, int length)
    {
        private int _pos;

        private ReadOnlySpan<byte> Take(int count)
        {
            if (count < 0 || count > length - _pos) throw new PacketException();
            var span = buffer.AsSpan(_pos, count);
            _pos += count;
            return span;
        }

        public byte Byte() => Take(1)[0];

        public uint UInt32() => BinaryPrimitives.ReadUInt32BigEndian(Take(4));

        public ulong UInt64() => BinaryPrimitives.ReadUInt64BigEndian(Take(8));

        public ReadOnlyMemory<byte> Bytes()
        {
            uint count = UInt32();
            if (count > int.MaxValue) throw new PacketException();
            int start = _pos;
            Take((int)count);
            return buffer.AsMemory(start, (int)count);
        }

        public string String() => Utf8.GetString(Bytes().Span);

        public Attributes Attributes()
        {
            uint flags = UInt32();
            ulong? size = (flags & AttrSize) != 0 ? UInt64() : null;
            if ((flags & AttrUidGid) != 0) { UInt32(); UInt32(); }
            if ((flags & AttrPermissions) != 0) UInt32();
            DateTime? accessed = null, modified = null;
            if ((flags & AttrTimes) != 0)
            {
                accessed = DateTimeOffset.FromUnixTimeSeconds(UInt32()).UtcDateTime;
                modified = DateTimeOffset.FromUnixTimeSeconds(UInt32()).UtcDateTime;
            }
            if ((flags & AttrExtended) != 0)
            {
                uint count = UInt32();
                for (uint i = 0; i < count; i++) { Bytes(); Bytes(); }
            }
            return new Attributes(size, accessed, modified);
        }
    }

    /// <summary>Builds one reply; the buffer is reused for the next one.</summary>
    private sealed class PacketWriter
    {
        private byte[] _buffer = new byte[64 * 1024];
        private int _pos;
        private int _dataLengthAt;

        public PacketWriter Start(byte type, uint? id = null)
        {
            _pos = 4; // length, written by Finish
            Byte(type);
            if (id is { } value) UInt32(value);
            return this;
        }

        private Span<byte> Grow(int count)
        {
            if (_pos + count > _buffer.Length) Array.Resize(ref _buffer, Math.Max(_buffer.Length * 2, _pos + count));
            var span = _buffer.AsSpan(_pos, count);
            _pos += count;
            return span;
        }

        public void Byte(byte value) => Grow(1)[0] = value;

        public void UInt32(uint value) => BinaryPrimitives.WriteUInt32BigEndian(Grow(4), value);

        public void UInt64(ulong value) => BinaryPrimitives.WriteUInt64BigEndian(Grow(8), value);

        public void String(string value)
        {
            int count = Utf8.GetByteCount(value);
            UInt32((uint)count);
            Utf8.GetBytes(value, Grow(count));
        }

        /// <summary>Room for a data field of up to <paramref name="max"/> bytes; <see cref="CommitData"/> sets its size.</summary>
        public Memory<byte> ReserveData(int max)
        {
            _dataLengthAt = _pos;
            UInt32(0);
            int start = _pos;
            Grow(max);
            return _buffer.AsMemory(start, max);
        }

        public void CommitData(int count)
        {
            BinaryPrimitives.WriteUInt32BigEndian(_buffer.AsSpan(_dataLengthAt), (uint)count);
            _pos = _dataLengthAt + 4 + count;
        }

        public ReadOnlyMemory<byte> Finish()
        {
            BinaryPrimitives.WriteUInt32BigEndian(_buffer, (uint)(_pos - 4));
            return _buffer.AsMemory(0, _pos);
        }
    }
}

/// <summary>An SFTP status reply: the request failed.</summary>
internal sealed class SftpException(uint code, string message) : Exception(message)
{
    public uint Code { get; } = code;
}
