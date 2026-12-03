using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Security.Claims;
using LanMirror.Core.Http;
using LanMirror.Core.Models;
using LanMirror.Core.Services;
using Microsoft.DevTunnels.Ssh;
using Microsoft.DevTunnels.Ssh.Algorithms;
using Microsoft.DevTunnels.Ssh.Events;
using Microsoft.DevTunnels.Ssh.Messages;

namespace LanMirror.Core.Sftp;

/// <summary>
/// SFTP server: SSH (Microsoft.DevTunnels.Ssh) with password login and only the "sftp" subsystem — no shell,
/// commands or port forwarding.
/// </summary>
public sealed class SftpServer : IAsyncDisposable
{
    /// <summary>A client that has not logged in by then is disconnected (it holds a connection slot).</summary>
    internal static TimeSpan LoginTimeout { get; set; } = TimeSpan.FromSeconds(60);

    private static readonly TraceSource Trace = new("LanMirror.Sftp", SourceLevels.Off);

    private readonly ServerHost _host;
    private readonly List<Connection> _connections = [];
    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private Task? _acceptLoop;
    private SshSessionConfiguration? _config;
    private IKeyPair? _hostKey;

    public SftpServer(ServerHost host) => _host = host;

    public int Port { get; private set; }

    public Task StartAsync(ServerSettings settings)
    {
        Port = settings.SftpPort;
        _hostKey = _host.SftpHostKey;
        _config = CreateConfig();
        _listener = NetworkInfo.StartListener(settings.BindAddress, settings.SftpPort);
        _cts = new CancellationTokenSource();
        _acceptLoop = AcceptLoopAsync(_listener, _cts.Token);
        return Task.CompletedTask;
    }

    private static SshSessionConfiguration CreateConfig()
    {
        var config = new SshSessionConfiguration(useSecurity: true, enableCompression: false, enableReconnect: false);
        // CBC is the weakest mode on the list; every client that has it also has CTR or GCM.
        foreach (var weak in config.EncryptionAlgorithms.Where(a => a?.Name.EndsWith("-cbc", StringComparison.Ordinal) == true).ToList())
            config.EncryptionAlgorithms.Remove(weak);
        config.AuthenticationMethods.Clear();
        config.AuthenticationMethods.Add(AuthenticationMethods.None); // anonymous login, and the list of methods
        config.AuthenticationMethods.Add(AuthenticationMethods.Password);
        // Some clients (PuTTY, mobile apps) ask for the password this way.
        config.AuthenticationMethods.Add(AuthenticationMethods.KeyboardInteractive);
        config.ProtocolExtensions.Remove(SshProtocolExtensionNames.OpenChannelRequest);
        config.MaxClientAuthenticationAttempts = 5;
        return config;
    }

    public async Task StopAsync()
    {
        var cts = Interlocked.Exchange(ref _cts, null);
        if (cts is null) return;
        cts.Cancel();
        try { _listener?.Stop(); } catch { }
        _listener = null;

        Connection[] connections;
        lock (_connections) connections = _connections.ToArray();
        foreach (var c in connections) c.Close();

        if (_acceptLoop is not null)
        {
            try { await _acceptLoop.ConfigureAwait(false); } catch { }
        }
        await Task.WhenAll(connections.Select(c => c.Finished)).WaitAsync(TimeSpan.FromSeconds(5)).ContinueWith(_ => { });
        cts.Dispose();
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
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
            // SSH has no way to say why before the key exchange: the connection is just closed.
            if (!_host.CheckAccess("SFTP", remote))
            {
                client.Dispose();
                continue;
            }

            int max = _host.Settings.SftpMaxConnections;
            int count;
            lock (_connections) count = _connections.Count;
            if (max > 0 && count >= max)
            {
                _host.Write("SFTP", LogLevel.Warning, Normalize(remote)?.ToString(), Ru
                    ? "Подключение отклонено: слишком много подключений"
                    : "Connection refused: too many connections");
                client.Dispose();
                continue;
            }

            var connection = new Connection(this, client);
            lock (_connections) _connections.Add(connection);
            connection.Finished = RunAsync(connection, ct);
        }
    }

    private static bool Ru => WebText.Language == "ru";

    private static IPAddress? Normalize(IPAddress? ip) => ip is { IsIPv4MappedToIPv6: true } ? ip.MapToIPv4() : ip;

    private async Task RunAsync(Connection connection, CancellationToken ct)
    {
        await Task.Yield();
        _host.Stats.SftpConnected();
        try
        {
            await connection.RunAsync(ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or SocketException or OperationCanceledException or ObjectDisposedException
                                       or SshConnectionException or SshChannelException or TimeoutException)
        {
        }
        catch (Exception ex)
        {
            _host.Write("SFTP", LogLevel.Error, connection.Client, ex.Message);
        }
        finally
        {
            connection.Close();
            lock (_connections) _connections.Remove(connection);
            _host.Stats.SftpDisconnected();
        }
    }

    /// <summary>One TCP connection: the SSH session and the SFTP sessions of its channels.</summary>
    private sealed class Connection
    {
        private readonly SftpServer _server;
        private readonly TcpClient _tcp;
        private readonly SshServerSession _session;
        private readonly TaskCompletionSource _closed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _authenticated = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly List<Task> _sftp = [];
        private readonly CancellationTokenSource _cts = new();
        private bool _anonymous;
        private int _closing;

        public Connection(SftpServer server, TcpClient tcp)
        {
            _server = server;
            _tcp = tcp;
            _tcp.NoDelay = true;
            Client = Normalize((tcp.Client.RemoteEndPoint as IPEndPoint)?.Address)?.ToString() ?? "?";

            _session = new SshServerSession(server._config!, Trace)
            {
                Credentials = new SshServerCredentials([server._hostKey!]),
            };
            _session.Authenticating += (_, e) => e.AuthenticationTask = AuthenticateAsync(e);
            _session.ClientAuthenticated += (_, _) => _authenticated.TrySetResult();
            _session.ChannelOpening += OnChannelOpening;
            _session.Request += (_, e) => e.IsAuthorized = false; // tcpip-forward and the like
            _session.Closed += (_, _) => _closed.TrySetResult();
        }

        public string Client { get; }

        public Task Finished { get; set; } = Task.CompletedTask;

        private ServerHost Host => _server._host;

        public async Task RunAsync(CancellationToken serverToken)
        {
            using var link = CancellationTokenSource.CreateLinkedTokenSource(serverToken, _cts.Token);
            var ct = link.Token;
            var stream = _tcp.GetStream();

            var login = Task.Delay(LoginTimeout, ct);
            var connect = _session.ConnectAsync(stream, ct);
            if (await Task.WhenAny(connect, login).ConfigureAwait(false) != connect) return;
            await connect.ConfigureAwait(false);

            if (await Task.WhenAny(_authenticated.Task, _closed.Task, login).ConfigureAwait(false) != _authenticated.Task) return;
            await Task.WhenAny(_closed.Task, Task.Delay(Timeout.Infinite, ct)).ConfigureAwait(false);

            Task[] sessions;
            lock (_sftp) sessions = _sftp.ToArray();
            _cts.Cancel();
            await Task.WhenAll(sessions).ContinueWith(_ => { }, CancellationToken.None).ConfigureAwait(false);
        }

        public void Close()
        {
            if (Interlocked.Exchange(ref _closing, 1) == 1) return;
            try { _cts.Cancel(); } catch (ObjectDisposedException) { }
            _ = CloseSessionAsync();
        }

        private async Task CloseSessionAsync()
        {
            try
            {
                if (!_session.IsClosed)
                    await _session.CloseAsync(SshDisconnectReason.ByApplication, "Server stopped").WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
            }
            finally
            {
                _session.Dispose();
                _tcp.Dispose();
            }
        }

        // ---- Login ------------------------------------------------------------------------------------

        private static bool IsAnonymousName(string user) =>
            user.Equals("anonymous", StringComparison.OrdinalIgnoreCase) || user.Equals("ftp", StringComparison.OrdinalIgnoreCase);

        private async Task<ClaimsPrincipal?> AuthenticateAsync(SshAuthenticatingEventArgs e)
        {
            var s = Host.Settings;
            string user = e.Username ?? "";
            bool isConfiguredUser = !string.IsNullOrEmpty(s.SftpUser) && HttpFileServer.SecureEquals(user, s.SftpUser);
            // The configured user must give the password even when anonymous login is on: only it may write.
            bool anonymousOk = s.SftpAllowAnonymous && (!isConfiguredUser || IsAnonymousName(user));

            switch (e.AuthenticationType)
            {
                case SshAuthenticationType.ClientNone:
                    return anonymousOk ? LoggedIn(user, anonymous: true) : null; // a client asks for the methods

                case SshAuthenticationType.ClientPassword:
                    return await CheckPasswordAsync(e, user, e.Password ?? "", isConfiguredUser, anonymousOk).ConfigureAwait(false);

                case SshAuthenticationType.ClientInteractive:
                    if (e.InfoResponse is null)
                    {
                        // First round: ask the client for the password, as "ssh" does with a password prompt.
                        var request = new AuthenticationInfoRequestMessage("LanMirror");
                        request.AddPrompt("Password: ", false);
                        e.InfoRequest = request;
                        return null;
                    }
                    string answer = e.InfoResponse.Responses.Count > 0 ? e.InfoResponse.Responses[0] ?? "" : "";
                    return await CheckPasswordAsync(e, user, answer, isConfiguredUser, anonymousOk).ConfigureAwait(false);

                default:
                    return null; // public keys are not supported
            }
        }

        private async Task<ClaimsPrincipal?> CheckPasswordAsync(SshAuthenticatingEventArgs e, string user, string password, bool isConfiguredUser, bool anonymousOk)
        {
            if (isConfiguredUser && HttpFileServer.SecureEquals(password, Host.Settings.SftpPassword))
                return LoggedIn(user, anonymous: false);
            if (anonymousOk) return LoggedIn(user, anonymous: true);

            Host.Write("SFTP", LogLevel.Warning, Client, Ru ? $"Неудачный вход: «{user}»" : $"Failed login for '{user}'");
            await Task.Delay(1000, e.Cancellation).ConfigureAwait(false);
            return null;
        }

        private ClaimsPrincipal LoggedIn(string user, bool anonymous)
        {
            _anonymous = anonymous;
            Host.Write("SFTP", LogLevel.Info, Client, anonymous
                ? (Ru ? $"Анонимный вход ({user})" : $"Anonymous login ({user})")
                : (Ru ? $"Вход пользователя {user}" : $"User {user} logged in"));
            return new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.Name, user)], anonymous ? "none" : "password"));
        }

        // ---- Channels -----------------------------------------------------------------------------------

        private void OnChannelOpening(object? sender, SshChannelOpeningEventArgs e)
        {
            if (!e.IsRemoteRequest) return;
            if (e.Request.ChannelType != SshChannel.SessionChannelType || _session.Principal is null)
            {
                e.FailureReason = SshChannelOpenFailureReason.AdministrativelyProhibited;
                e.FailureDescription = "Only SFTP is available on this server.";
                return;
            }

            var channel = e.Channel;
            bool started = false;
            channel.Request += (_, r) =>
            {
                if (started || r.RequestType != "subsystem"
                    || r.Request.ConvertTo<CommandRequestMessage>(false).Command != "sftp")
                {
                    // shell, exec, pty-req, env, x11-req…
                    r.IsAuthorized = false;
                    if (r.RequestType is "shell" or "exec")
                    {
                        // As OpenSSH with "ForceCommand internal-sftp": say so and end the channel (some clients
                        // would wait for the command forever otherwise).
                        r.ResponseContinuation = async _ =>
                        {
                            try
                            {
                                await channel.SendAsync(Microsoft.DevTunnels.Ssh.Buffer.From(
                                    "This service allows SFTP connections only.\r\n"u8.ToArray()), CancellationToken.None).ConfigureAwait(false);
                                await channel.CloseAsync(1u, CancellationToken.None).ConfigureAwait(false);
                            }
                            catch
                            {
                            }
                        };
                    }
                    return;
                }

                started = true;
                r.IsAuthorized = true;
                // The stream must be attached before the reply goes out: the client sends right after it.
                var stream = new SshStream(channel);
                var sftp = new SftpSession(Host, stream, Client, _anonymous);
                var task = Task.Run(() => RunSftpAsync(sftp, channel));
                lock (_sftp) _sftp.Add(task);
            };
        }

        private async Task RunSftpAsync(SftpSession sftp, SshChannel channel)
        {
            try
            {
                await sftp.RunAsync(_cts.Token).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException
                                           or SshConnectionException or SshChannelException)
            {
            }
            catch (Exception ex)
            {
                Host.Write("SFTP", LogLevel.Error, Client, ex.Message);
            }
            finally
            {
                sftp.Dispose();
                try
                {
                    if (!channel.IsClosed) await channel.CloseAsync(0u, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }
    }
}
