using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Text;
using LanMirror.Core.Http;
using LanMirror.Core.Services;
using LanMirror.Core.Vfs;

namespace LanMirror.Core.Ftp;

internal sealed class FtpSession
{
    private static readonly Encoding Utf8 = new UTF8Encoding(false);
    private static readonly HashSet<string> WriteCommands = new(StringComparer.OrdinalIgnoreCase)
    {
        "STOR", "STOU", "APPE", "DELE", "MKD", "XMKD", "RMD", "XRMD", "RNFR", "RNTO", "SITE", "MFMT", "MFCT", "MFF", "XCRC",
    };

    private readonly FtpServer _server;
    private readonly TcpClient _control;
    private readonly NetworkStream _stream;
    private readonly StreamReader _reader;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly IPAddress _remoteIp;
    private readonly IPAddress _localIp;

    private string _cwd = "/";
    private string? _user;
    private bool _loggedIn;
    private bool _anonymous;
    private int _failedLogins;
    private long _restOffset;
    private TcpListener? _passive;
    private IPEndPoint? _active;
    private Task? _transfer;
    private ActiveTransfer? _current;
    private CancellationTokenSource? _transferCts;
    private volatile bool _closed;

    public FtpSession(FtpServer server, TcpClient control)
    {
        _server = server;
        _control = control;
        _control.NoDelay = true;
        // Clients send "ABOR" (and Telnet IP/DM) as TCP urgent data; receive it inline so the line is complete.
        try { _control.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.OutOfBandInline, true); } catch { }
        _stream = control.GetStream();
        _reader = new StreamReader(_stream, Utf8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);

        var remote = (IPEndPoint)control.Client.RemoteEndPoint!;
        var local = (IPEndPoint)control.Client.LocalEndPoint!;
        _remoteIp = Normalize(remote.Address);
        _localIp = Normalize(local.Address);
        ClientAddress = _remoteIp.ToString();
    }

    public string ClientAddress { get; }

    private ServerHost Host => _server.Host;

    private static IPAddress Normalize(IPAddress ip) => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip;

    public void Close()
    {
        if (_closed) return;
        _closed = true;
        try { _transferCts?.Cancel(); } catch { }
        try { _passive?.Stop(); } catch { }
        try { _control.Close(); } catch { }
    }

    // ------------------------------------------------------------------------

    public async Task RunAsync(CancellationToken serverToken)
    {
        await ReplyAsync(220, $"{Host.Settings.ServerName} FTP server ready (read-only).").ConfigureAwait(false);

        Task<string?>? pendingLine = null;
        while (!serverToken.IsCancellationRequested && !_closed)
        {
            pendingLine ??= _reader.ReadLineAsync(serverToken).AsTask();
            int idle = Math.Max(30, Host.Settings.FtpIdleTimeoutSeconds);
            Task winner;
            using (var delayCts = CancellationTokenSource.CreateLinkedTokenSource(serverToken))
            {
                winner = await Task.WhenAny(pendingLine, Task.Delay(TimeSpan.FromSeconds(idle), delayCts.Token)).ConfigureAwait(false);
                delayCts.Cancel();
            }

            if (winner != pendingLine)
            {
                if (serverToken.IsCancellationRequested) break;
                if (_transfer is { IsCompleted: false }) continue; // a download is running: not idle
                await ReplyAsync(421, "Idle timeout, closing control connection.").ConfigureAwait(false);
                break;
            }

            string? line = await pendingLine.ConfigureAwait(false);
            pendingLine = null;
            if (line is null) break;

            line = CleanLine(line);
            if (line.Length == 0) continue;

            int sp = line.IndexOf(' ');
            string cmd = (sp < 0 ? line : line[..sp]).ToUpperInvariant();
            string arg = sp < 0 ? "" : line[(sp + 1)..];

            if (!await DispatchAsync(cmd, arg).ConfigureAwait(false)) break;
        }

        if (_transfer is { IsCompleted: false })
        {
            try { _transferCts?.Cancel(); await _transfer.ConfigureAwait(false); } catch { }
        }
    }

    /// <summary>Removes Telnet IAC sequences and stray control characters.</summary>
    private static string CleanLine(string line)
    {
        var sb = new StringBuilder(line.Length);
        foreach (char c in line)
        {
            if (c == '�' || (char.IsControl(c) && c != '\t')) continue;
            sb.Append(c);
        }
        return sb.ToString().TrimStart();
    }

    private async Task<bool> DispatchAsync(string cmd, string arg)
    {
        var s = Host.Settings;

        switch (cmd)
        {
            case "USER":
                _user = arg.Trim();
                _loggedIn = false;
                _anonymous = false;
                if (s.FtpAllowAnonymous && IsAnonymousName(_user))
                    await ReplyAsync(331, "Anonymous login okay, send your e-mail as password.");
                else
                    await ReplyAsync(331, $"Password required for {_user}.");
                return true;

            case "PASS":
                return await HandlePassAsync(arg);

            case "AUTH":
            case "PBSZ":
            case "PROT":
            case "CCC":
            case "ADAT":
                await ReplyAsync(502, "TLS is not supported by this server.");
                return true;

            case "SYST":
                await ReplyAsync(215, "UNIX Type: L8");
                return true;

            case "FEAT":
                await ReplyLinesAsync(211, "Features:", [" UTF8", " SIZE", " MDTM", " REST STREAM", " PASV", " EPSV", " EPRT", " MLST type*;size*;modify*;perm*;", " TVFS"], "End");
                return true;

            case "OPTS":
                if (arg.StartsWith("UTF8", StringComparison.OrdinalIgnoreCase)) await ReplyAsync(200, "UTF8 mode is always on.");
                else if (arg.StartsWith("MLST", StringComparison.OrdinalIgnoreCase)) await ReplyAsync(200, "MLST OPTS type;size;modify;perm;");
                else await ReplyAsync(501, "Option not understood.");
                return true;

            case "NOOP":
                await ReplyAsync(200, "NOOP ok.");
                return true;

            case "CLNT":
                await ReplyAsync(200, "Noted.");
                return true;

            case "HELP":
                await ReplyLinesAsync(214, "The following commands are recognized:",
                    [" USER PASS QUIT SYST FEAT OPTS NOOP PWD CWD CDUP TYPE MODE STRU", " PASV EPSV PORT EPRT LIST NLST MLSD MLST RETR REST SIZE MDTM STAT ABOR"],
                    "Help OK.");
                return true;

            case "QUIT":
                await ReplyAsync(221, "Goodbye.");
                return false;
        }

        if (!_loggedIn)
        {
            await ReplyAsync(530, "Please login with USER and PASS.");
            return true;
        }

        if (WriteCommands.Contains(cmd))
        {
            await ReplyAsync(550, "Permission denied: this server is read-only.");
            return true;
        }

        switch (cmd)
        {
            case "PWD":
            case "XPWD":
                await ReplyAsync(257, $"\"{_cwd.Replace("\"", "\"\"")}\" is the current directory.");
                return true;

            case "CWD":
            case "XCWD":
                await ChangeDirectoryAsync(arg.Length == 0 ? "/" : arg);
                return true;

            case "CDUP":
            case "XCUP":
                await ChangeDirectoryAsync("..");
                return true;

            case "TYPE":
                string t = arg.Trim().ToUpperInvariant();
                if (t is "I" or "L 8" or "A" or "A N")
                    await ReplyAsync(200, $"Type set to {(t.StartsWith('A') ? "A" : "I")}.");
                else
                    await ReplyAsync(504, "Type not supported.");
                return true;

            case "MODE":
                await ReplyAsync(arg.Trim().Equals("S", StringComparison.OrdinalIgnoreCase) ? 200 : 504, "Mode S only.");
                return true;

            case "STRU":
                await ReplyAsync(arg.Trim().Equals("F", StringComparison.OrdinalIgnoreCase) ? 200 : 504, "Structure F only.");
                return true;

            case "ALLO":
                await ReplyAsync(202, "No storage allocation necessary.");
                return true;

            case "PASV":
                await HandlePasvAsync(extended: false);
                return true;

            case "EPSV":
                if (arg.Trim().Equals("ALL", StringComparison.OrdinalIgnoreCase))
                    await ReplyAsync(200, "EPSV ALL ok.");
                else
                    await HandlePasvAsync(extended: true);
                return true;

            case "PORT":
                await HandlePortAsync(ParsePort(arg));
                return true;

            case "EPRT":
                await HandlePortAsync(ParseEprt(arg));
                return true;

            case "REST":
                if (long.TryParse(arg.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out long rest) && rest >= 0)
                {
                    _restOffset = rest;
                    await ReplyAsync(350, $"Restarting at {rest}. Send RETR to resume.");
                }
                else
                {
                    await ReplyAsync(501, "Invalid REST offset.");
                }
                return true;

            case "SIZE":
            {
                var item = Host.Vfs.Resolve(ResolvePath(arg));
                if (item is null) await ReplyAsync(550, "No such file.");
                else if (item.IsDirectory) await ReplyAsync(550, "Not a regular file.");
                else await ReplyAsync(213, item.Length.ToString(CultureInfo.InvariantCulture));
                return true;
            }

            case "MDTM":
            {
                var item = Host.Vfs.Resolve(ResolvePath(arg));
                if (item is null || item.IsDirectory) await ReplyAsync(550, "No such file.");
                else await ReplyAsync(213, item.LastWriteTimeUtc.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture));
                return true;
            }

            case "MLST":
            {
                var item = Host.Vfs.Resolve(ResolvePath(arg));
                if (item is null) await ReplyAsync(550, "No such file or directory.");
                else await ReplyLinesAsync(250, "Listing " + item.VirtualPath, [" " + MlsdFacts(item, item.VirtualPath)], "End");
                return true;
            }

            case "STAT":
                if (arg.Trim().Length == 0)
                {
                    await ReplyLinesAsync(211, $"{Host.Settings.ServerName} FTP status:",
                        [$" Connected from {ClientAddress}", $" Logged in as {(_anonymous ? "anonymous" : _user)}", " TYPE: BINARY, read-only",
                         _transfer is { IsCompleted: false } ? " A transfer is in progress" : " No data connection"],
                        "End of status.");
                }
                else
                {
                    var lines = BuildListing(ParseListArgument(arg), out var error);
                    if (lines is null) await ReplyAsync(550, error ?? "No such file or directory.");
                    else await ReplyLinesAsync(213, "Status follows:", lines.Select(l => " " + l), "End of status.");
                }
                return true;

            case "LIST":
            case "NLST":
            case "MLSD":
                await StartListingAsync(cmd, arg);
                return true;

            case "RETR":
                await StartRetrieveAsync(arg);
                return true;

            case "ABOR":
                if (TransferBusy && _transfer is { } running)
                {
                    _transferCts?.Cancel();
                    try { await running; } catch { }
                    await ReplyAsync(226, "ABOR command successful.");
                }
                else
                {
                    ClosePassive();
                    await ReplyAsync(225, "No transfer to abort.");
                }
                return true;

            default:
                await ReplyAsync(502, $"Command {cmd} not implemented.");
                return true;
        }
    }

    // ---- Login --------------------------------------------------------------

    private static bool IsAnonymousName(string user) =>
        user.Equals("anonymous", StringComparison.OrdinalIgnoreCase) || user.Equals("ftp", StringComparison.OrdinalIgnoreCase);

    private async Task<bool> HandlePassAsync(string password)
    {
        var s = Host.Settings;
        if (_user is null)
        {
            await ReplyAsync(503, "Login with USER first.");
            return true;
        }

        if (s.FtpAllowAnonymous && IsAnonymousName(_user))
        {
            _loggedIn = true;
            _anonymous = true;
            Host.Write("FTP", LogLevel.Info, ClientAddress, "Anonymous login");
            await ReplyAsync(230, "Anonymous access granted, restrictions apply.");
            return true;
        }

        bool userOk = !string.IsNullOrEmpty(s.FtpUser) && HttpFileServer.SecureEquals(_user, s.FtpUser);
        bool passOk = HttpFileServer.SecureEquals(password, s.FtpPassword);
        if (userOk & passOk)
        {
            _loggedIn = true;
            _anonymous = false;
            Host.Write("FTP", LogLevel.Info, ClientAddress, $"User {_user} logged in");
            await ReplyAsync(230, "User logged in, proceed.");
            return true;
        }

        _failedLogins++;
        Host.Write("FTP", LogLevel.Warning, ClientAddress, $"Failed login for '{_user}'");
        await Task.Delay(1000);
        await ReplyAsync(530, "Login incorrect.");
        if (_failedLogins >= 5)
        {
            await ReplyAsync(421, "Too many failed login attempts.");
            return false;
        }
        return true;
    }

    // ---- Navigation -----------------------------------------------------------

    private string ResolvePath(string arg)
    {
        arg = arg.Trim();
        if (arg.Length == 0) return _cwd;
        string combined = arg.StartsWith('/') ? arg : VirtualFileSystem.Combine(_cwd, arg);
        var segs = VirtualFileSystem.SplitPath(combined);
        return segs is null ? "/\0invalid" : VirtualFileSystem.JoinPath(segs);
    }

    private async Task ChangeDirectoryAsync(string arg)
    {
        var item = Host.Vfs.Resolve(ResolvePath(arg));
        if (item is { IsDirectory: true })
        {
            _cwd = item.VirtualPath;
            await ReplyAsync(250, $"Directory changed to {_cwd}");
        }
        else
        {
            await ReplyAsync(550, "No such directory.");
        }
    }

    // ---- Data connection setup ----------------------------------------------------

    private void ClosePassive()
    {
        try { _passive?.Stop(); } catch { }
        _passive = null;
    }

    private async Task HandlePasvAsync(bool extended)
    {
        ClosePassive();
        _active = null;

        IPAddress bindIp = _localIp;
        if (!extended && bindIp.AddressFamily != AddressFamily.InterNetwork)
        {
            await ReplyAsync(425, "PASV is IPv4 only, use EPSV.");
            return;
        }

        try
        {
            _passive = _server.OpenPassiveListener(bindIp);
        }
        catch (SocketException ex)
        {
            await ReplyAsync(425, "Cannot open passive connection: " + ex.Message);
            return;
        }

        int port = ((IPEndPoint)_passive.LocalEndpoint).Port;
        if (extended)
        {
            await ReplyAsync(229, $"Entering Extended Passive Mode (|||{port}|)");
            return;
        }

        IPAddress announce = await GetAnnouncedAddressAsync();
        byte[] b = announce.GetAddressBytes();
        await ReplyAsync(227, $"Entering Passive Mode ({b[0]},{b[1]},{b[2]},{b[3]},{port >> 8},{port & 0xFF}).");
    }

    /// <summary>
    /// The address put into PASV replies. The configured external address is used only for clients
    /// that come from outside the local network; LAN clients get the local address.
    /// </summary>
    private async Task<IPAddress> GetAnnouncedAddressAsync()
    {
        string configured = Host.Settings.FtpPassiveAddress.Trim();
        if (configured.Length > 0 && !IsPrivate(_remoteIp))
        {
            if (IPAddress.TryParse(configured, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork) return ip;
            try
            {
                var resolved = await Dns.GetHostAddressesAsync(configured);
                var v4 = resolved.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork);
                if (v4 is not null) return v4;
            }
            catch (SocketException)
            {
            }
        }
        return _localIp;
    }

    private static bool IsPrivate(IPAddress ip)
    {
        if (IPAddress.IsLoopback(ip)) return true;
        if (ip.AddressFamily == AddressFamily.InterNetworkV6) return ip.IsIPv6LinkLocal || ip.IsIPv6SiteLocal || ip.IsIPv6UniqueLocal;
        byte[] b = ip.GetAddressBytes();
        return b[0] == 10
               || (b[0] == 172 && b[1] >= 16 && b[1] <= 31)
               || (b[0] == 192 && b[1] == 168)
               || (b[0] == 169 && b[1] == 254)
               || (b[0] == 100 && b[1] >= 64 && b[1] <= 127); // CGNAT / Tailscale
    }

    private async Task HandlePortAsync(IPEndPoint? endpoint)
    {
        ClosePassive();
        if (endpoint is null)
        {
            await ReplyAsync(501, "Syntax error in PORT/EPRT arguments.");
            return;
        }
        if (!Normalize(endpoint.Address).Equals(_remoteIp) || endpoint.Port < 1024)
        {
            // Prevents FTP bounce attacks.
            await ReplyAsync(500, "Illegal PORT command: address must match the control connection.");
            return;
        }
        _active = endpoint;
        await ReplyAsync(200, "PORT command successful.");
    }

    private static IPEndPoint? ParsePort(string arg)
    {
        var parts = arg.Trim().Split(',');
        if (parts.Length != 6) return null;
        var bytes = new byte[6];
        for (int i = 0; i < 6; i++)
        {
            if (!byte.TryParse(parts[i].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out bytes[i])) return null;
        }
        return new IPEndPoint(new IPAddress(bytes.AsSpan(0, 4)), bytes[4] << 8 | bytes[5]);
    }

    private static IPEndPoint? ParseEprt(string arg)
    {
        arg = arg.Trim();
        if (arg.Length < 7) return null;
        char d = arg[0];
        var parts = arg.Split(d);
        // "|1|132.235.1.2|6275|" -> ["", "1", "132.235.1.2", "6275", ""]
        if (parts.Length < 5) return null;
        if (!IPAddress.TryParse(parts[2], out var ip)) return null;
        if (!int.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out int port) || port is < 1 or > 65535) return null;
        if ((parts[1] == "1" && ip.AddressFamily != AddressFamily.InterNetwork) || (parts[1] == "2" && ip.AddressFamily != AddressFamily.InterNetworkV6)) return null;
        return new IPEndPoint(ip, port);
    }

    private async Task<TcpClient?> OpenDataConnectionAsync(CancellationToken ct)
    {
        if (_passive is { } listener)
        {
            _passive = null;
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(30));
                while (true)
                {
                    var client = await listener.AcceptTcpClientAsync(timeout.Token);
                    var ip = Normalize(((IPEndPoint)client.Client.RemoteEndPoint!).Address);
                    if (ip.Equals(_remoteIp) || IPAddress.IsLoopback(_remoteIp)) return client;
                    client.Dispose(); // data connection from a foreign host — ignore
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException or ObjectDisposedException)
            {
                return null;
            }
            finally
            {
                try { listener.Stop(); } catch { }
            }
        }

        if (_active is { } ep)
        {
            _active = null;
            var client = new TcpClient(ep.AddressFamily);
            try
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(TimeSpan.FromSeconds(20));
                await client.ConnectAsync(ep, timeout.Token);
                return client;
            }
            catch (Exception ex) when (ex is OperationCanceledException or SocketException)
            {
                client.Dispose();
                return null;
            }
        }

        return null;
    }

    // ---- Transfers ----------------------------------------------------------

    /// <summary>
    /// A transfer is busy until its final reply (226, 425, 426, 451) is sent, not until its task ends: a client
    /// may send the next command as soon as it reads that reply, while the task is still cleaning up.
    /// </summary>
    private bool TransferBusy => _current is { Done: false };

    private sealed class ActiveTransfer
    {
        public volatile bool Done;
    }

    private async Task CompleteTransferAsync(ActiveTransfer transfer, int code, string text)
    {
        transfer.Done = true;
        await ReplyAsync(code, text);
    }

    private async Task StartListingAsync(string cmd, string arg)
    {
        if (TransferBusy)
        {
            await ReplyAsync(450, "Another transfer is in progress.");
            return;
        }
        if (_passive is null && _active is null)
        {
            await ReplyAsync(425, "Use PORT, EPRT, PASV or EPSV first.");
            return;
        }

        string target = ParseListArgument(arg);
        List<string>? lines;
        string? error;
        if (cmd == "MLSD")
        {
            var item = Host.Vfs.Resolve(target);
            if (item is not { IsDirectory: true })
            {
                ClosePassive();
                await ReplyAsync(550, "No such directory.");
                return;
            }
            lines = ListingPage.Sort(Host.Vfs.List(item), "N", false).Select(i => MlsdFacts(i, i.Name)).ToList();
            error = null;
        }
        else if (cmd == "NLST")
        {
            var item = Host.Vfs.Resolve(target);
            if (item is null)
            {
                ClosePassive();
                await ReplyAsync(550, "No such file or directory.");
                return;
            }
            lines = item.IsDirectory
                ? ListingPage.Sort(Host.Vfs.List(item), "N", false).Select(i => i.Name).ToList()
                : [item.Name];
            error = null;
        }
        else
        {
            lines = BuildListing(target, out error);
        }

        if (lines is null)
        {
            ClosePassive();
            await ReplyAsync(550, error ?? "No such file or directory.");
            return;
        }

        var data = Utf8.GetBytes(lines.Count == 0 ? "" : string.Join("\r\n", lines) + "\r\n");
        StartTransfer(async (transfer, ct) =>
        {
            using var client = await OpenDataConnectionAsync(ct);
            if (client is null)
            {
                await CompleteTransferAsync(transfer, 425, "Can't open data connection.");
                return;
            }
            await ReplyAsync(150, "Here comes the directory listing.");
            var ds = client.GetStream();
            await ds.WriteAsync(data, ct);
            Host.Stats.AddBytes(data.Length);
            await ds.FlushAsync(ct);
            client.Client.Shutdown(SocketShutdown.Send);
            await CompleteTransferAsync(transfer, 226, "Directory send OK.");
        });
    }

    private async Task StartRetrieveAsync(string arg)
    {
        if (TransferBusy)
        {
            await ReplyAsync(450, "Another transfer is in progress.");
            return;
        }

        long offset = _restOffset;
        _restOffset = 0;

        var item = Host.Vfs.Resolve(ResolvePath(arg));
        if (item is null || item.IsDirectory)
        {
            ClosePassive();
            await ReplyAsync(550, "No such file.");
            return;
        }
        if (_passive is null && _active is null)
        {
            await ReplyAsync(425, "Use PORT, EPRT, PASV or EPSV first.");
            return;
        }

        FileStream fs;
        try
        {
            fs = Transfer.OpenRead(item.PhysicalPath!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            ClosePassive();
            await ReplyAsync(550, "Cannot open file: " + ex.Message);
            return;
        }

        if (offset > fs.Length)
        {
            await fs.DisposeAsync();
            ClosePassive();
            await ReplyAsync(554, "Restart offset is beyond the end of the file.");
            return;
        }

        StartTransfer(async (transfer, ct) =>
        {
            await using (fs)
            {
                using var client = await OpenDataConnectionAsync(ct);
                if (client is null)
                {
                    await CompleteTransferAsync(transfer, 425, "Can't open data connection.");
                    return;
                }

                long length = fs.Length;
                await ReplyAsync(150, $"Opening BINARY mode data connection for {item.Name} ({length - offset} bytes).");
                if (offset > 0) fs.Seek(offset, SeekOrigin.Begin);

                Host.Stats.TransferStarted();
                var started = DateTime.UtcNow;
                long sent = 0;
                try
                {
                    var ds = client.GetStream();
                    var limiter = BandwidthLimiter.FromKBps(Host.Settings.SpeedLimitPerConnectionKBps);
                    sent = await Transfer.CopyAsync(fs, ds, -1, Host.Stats, limiter, Host.GlobalLimiter, ct);
                    await ds.FlushAsync(ct);
                    client.Client.Shutdown(SocketShutdown.Send);
                    await CompleteTransferAsync(transfer, 226, "Transfer complete.");
                    var sec = (DateTime.UtcNow - started).TotalSeconds;
                    string speed = sec >= 1 && sent >= 1024 * 1024 ? ", " + Format.Speed(sent / sec, WebText.Language) : "";
                    Host.Write("FTP", LogLevel.Info, ClientAddress,
                        $"RETR {item.VirtualPath}{(offset > 0 ? $" @{offset}" : "")} — {Format.Size(sent, WebText.Language)}{speed}");
                }
                finally
                {
                    Host.Stats.TransferFinished();
                    if (sent + offset < length)
                        Host.Write("FTP", LogLevel.Warning, ClientAddress, $"RETR {item.VirtualPath} — {WebLog.Aborted} ({Format.Size(sent, WebText.Language)})");
                }
            }
        });
    }

    private void StartTransfer(Func<ActiveTransfer, CancellationToken, Task> work)
    {
        var transfer = new ActiveTransfer();
        var cts = new CancellationTokenSource();
        _current = transfer;
        _transferCts = cts;
        _transfer = Task.Run(async () =>
        {
            try
            {
                await work(transfer, cts.Token);
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or SocketException or ObjectDisposedException)
            {
                if (!_closed && !transfer.Done)
                {
                    transfer.Done = true;
                    await SafeReplyAsync(426, "Connection closed; transfer aborted.");
                }
            }
            catch (Exception ex)
            {
                Host.Write("FTP", LogLevel.Error, ClientAddress, ex.Message);
                if (!_closed && !transfer.Done)
                {
                    transfer.Done = true;
                    await SafeReplyAsync(451, "Local error in processing.");
                }
            }
            finally
            {
                transfer.Done = true;
                cts.Dispose();
            }
        });
    }

    // ---- Listing helpers ------------------------------------------------------

    /// <summary>Strips "ls"-style options ("-la") from a LIST argument and resolves the path.</summary>
    private string ParseListArgument(string arg)
    {
        arg = arg.Trim();
        while (arg.StartsWith('-'))
        {
            int sp = arg.IndexOf(' ');
            arg = sp < 0 ? "" : arg[(sp + 1)..].TrimStart();
        }
        return ResolvePath(arg);
    }

    private List<string>? BuildListing(string target, out string? error)
    {
        error = null;
        var item = Host.Vfs.Resolve(target);
        if (item is null)
        {
            error = "No such file or directory.";
            return null;
        }
        if (!item.IsDirectory) return [UnixLine(item)];
        return ListingPage.Sort(Host.Vfs.List(item), "N", false).Select(UnixLine).ToList();
    }

    private static readonly string[] Months = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];

    internal static string UnixLine(VfsItem i)
    {
        var t = i.LastWriteTimeUtc.ToLocalTime();
        string date = Math.Abs((DateTime.Now - t).TotalDays) < 180
            ? $"{Months[t.Month - 1]} {t.Day,2} {t:HH\\:mm}"
            : $"{Months[t.Month - 1]} {t.Day,2}  {t.Year}";
        string perms = i.IsDirectory ? "drwxr-xr-x" : "-rw-r--r--";
        return string.Create(CultureInfo.InvariantCulture, $"{perms} 1 ftp ftp {(i.IsDirectory ? 0 : i.Length),13} {date} {i.Name}");
    }

    internal static string MlsdFacts(VfsItem i, string name)
    {
        string modify = i.LastWriteTimeUtc.ToString("yyyyMMddHHmmss", CultureInfo.InvariantCulture);
        return i.IsDirectory
            ? $"type=dir;modify={modify};perm=el; {name}"
            : string.Create(CultureInfo.InvariantCulture, $"type=file;size={i.Length};modify={modify};perm=r; {name}");
    }

    // ---- Replies ------------------------------------------------------------

    private async Task ReplyAsync(int code, string text)
    {
        var bytes = Utf8.GetBytes($"{code} {text}\r\n");
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(bytes).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private async Task SafeReplyAsync(int code, string text)
    {
        try { await ReplyAsync(code, text).ConfigureAwait(false); }
        catch { }
    }

    private async Task ReplyLinesAsync(int code, string first, IEnumerable<string> lines, string last)
    {
        var sb = new StringBuilder();
        sb.Append(code).Append('-').Append(first).Append("\r\n");
        foreach (var l in lines) sb.Append(l.StartsWith(' ') ? l : " " + l).Append("\r\n");
        sb.Append(code).Append(' ').Append(last).Append("\r\n");
        var bytes = Utf8.GetBytes(sb.ToString());
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            await _stream.WriteAsync(bytes).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }
}
