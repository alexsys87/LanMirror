using System.Net;
using System.Net.Sockets;
using LanMirror.Core.Models;
using LanMirror.Core.Services;

namespace LanMirror.Core.Ftp;

/// <summary>Read-only FTP server (RFC 959 + RFC 2428 EPSV/EPRT + RFC 3659 SIZE/MDTM/MLSD/REST).</summary>
public sealed class FtpServer : IAsyncDisposable
{
    private readonly ServerHost _host;
    private readonly List<FtpSession> _sessions = [];
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private int _nextPassivePort;

    public FtpServer(ServerHost host) => _host = host;

    internal ServerHost Host => _host;

    public int Port { get; private set; }

    public Task StartAsync(ServerSettings settings)
    {
        Port = settings.FtpPort;
        var listener = NetworkInfo.StartListener(settings.BindAddress, settings.FtpPort);

        _listener = listener;
        _cts = new CancellationTokenSource();
        _nextPassivePort = Random.Shared.Next(0, 1000);
        _acceptLoop = AcceptLoopAsync(_cts.Token);
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is null) return;
        cts.Cancel();
        try { _listener?.Stop(); } catch { }
        _listener = null;

        FtpSession[] sessions;
        lock (_sessions) sessions = _sessions.ToArray();
        foreach (var s in sessions) s.Close();

        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.ConfigureAwait(false); } catch { }
        }
        cts.Dispose();
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private async Task AcceptLoopAsync(CancellationToken ct)
    {
        var listener = _listener!;
        while (!ct.IsCancellationRequested)
        {
            TcpClient client;
            try
            {
                client = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (SocketException)
            {
                if (ct.IsCancellationRequested) break;
                continue;
            }

            var remote = (client.Client.RemoteEndPoint as IPEndPoint)?.Address;
            if (!_host.CheckAccess("FTP", remote))
            {
                _ = RejectAsync(client, "421 Access from your address is not allowed.\r\n");
                continue;
            }

            int max = _host.Settings.FtpMaxConnections;
            int count;
            lock (_sessions) count = _sessions.Count;
            if (max > 0 && count >= max)
            {
                _ = RejectAsync(client, "421 Too many connections, try again later.\r\n");
                continue;
            }

            var session = new FtpSession(this, client);
            lock (_sessions) _sessions.Add(session);
            _ = RunSessionAsync(session, ct);
        }
    }

    private async Task RunSessionAsync(FtpSession session, CancellationToken ct)
    {
        _host.Stats.FtpConnected();
        try
        {
            await session.RunAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            _host.Write("FTP", LogLevel.Error, session.ClientAddress, ex.Message);
        }
        finally
        {
            session.Close();
            lock (_sessions) _sessions.Remove(session);
            _host.Stats.FtpDisconnected();
        }
    }

    private static async Task RejectAsync(TcpClient client, string reply)
    {
        try
        {
            using (client)
            {
                var bytes = System.Text.Encoding.ASCII.GetBytes(reply);
                await client.GetStream().WriteAsync(bytes).ConfigureAwait(false);
            }
        }
        catch
        {
        }
    }

    /// <summary>Opens a passive-mode listener on a free port from the configured range.</summary>
    internal TcpListener OpenPassiveListener(IPAddress localAddress)
    {
        var s = _host.Settings;
        int min = Math.Clamp(Math.Min(s.FtpPassivePortMin, s.FtpPassivePortMax), 1, 65535);
        int max = Math.Clamp(Math.Max(s.FtpPassivePortMin, s.FtpPassivePortMax), 1, 65535);
        int span = max - min + 1;
        int startOffset = Interlocked.Increment(ref _nextPassivePort);

        for (int i = 0; i < span; i++)
        {
            int port = min + (int)((uint)(startOffset + i) % (uint)span);
            var l = new TcpListener(localAddress, port);
            try
            {
                l.Start(1);
                return l;
            }
            catch (SocketException)
            {
                // busy — try next
            }
        }

        // Range exhausted — let the OS choose.
        var any = new TcpListener(localAddress, 0);
        any.Start(1);
        return any;
    }
}
