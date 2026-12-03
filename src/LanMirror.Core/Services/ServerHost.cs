using System.Net.Sockets;
using LanMirror.Core.Ftp;
using LanMirror.Core.Http;
using LanMirror.Core.Models;
using LanMirror.Core.Vfs;

namespace LanMirror.Core.Services;

public enum ServerState
{
    Stopped,
    Starting,
    Running,
    Error,
}

/// <summary>Owns the virtual file system and both servers; the single entry point for the UI.</summary>
public sealed class ServerHost : IAsyncDisposable
{
    private readonly SemaphoreSlim _gate = new(1, 1);
    private HttpFileServer? _http;
    private FtpServer? _ftp;
    private ServerSettings _settings = new();
    private ServerSettings? _httpStartedWith;
    private ServerSettings? _ftpStartedWith;

    public VirtualFileSystem Vfs { get; } = new();
    public ServerStats Stats { get; } = new();
    public BandwidthLimiter GlobalLimiter { get; } = new();
    public AccessFilter Access { get; } = new();

    public ServerSettings Settings => Volatile.Read(ref _settings);

    public ServerState HttpState { get; private set; }
    public ServerState FtpState { get; private set; }
    public string? HttpError { get; private set; }
    public string? FtpError { get; private set; }

    public bool IsAnyRunning => HttpState == ServerState.Running || FtpState == ServerState.Running;

    /// <summary>Raised on any thread.</summary>
    public event Action<LogEntry>? LogWritten;

    /// <summary>Raised on any thread when a server state changes.</summary>
    public event EventHandler? StateChanged;

    public void Write(string source, LogLevel level, string? client, string message) =>
        LogWritten?.Invoke(new LogEntry(DateTime.Now, source, level, client, message));

    /// <summary>
    /// Checks a client address against <see cref="ServerSettings.Access"/>; a refused address is logged (at most
    /// once a minute for each address).
    /// </summary>
    public bool CheckAccess(string source, System.Net.IPAddress? address)
    {
        if (Access.IsAllowed(address)) return true;
        if (address!.IsIPv4MappedToIPv6) address = address.MapToIPv4();
        if (Access.ShouldReport(address))
            Write(source, LogLevel.Warning, address.ToString(), WebText.Language == "ru"
                ? "Подключение отклонено: адрес не разрешён в настройках доступа"
                : "Connection refused: the address is not allowed by the access settings");
        return false;
    }

    /// <summary>Applies settings that take effect immediately (limits, auth, listing, …).</summary>
    public void ApplySettings(ServerSettings settings)
    {
        var copy = settings.Clone();
        Volatile.Write(ref _settings, copy);
        Vfs.ShowHidden = copy.ShowHiddenFiles;
        GlobalLimiter.BytesPerSecond = Math.Max(0, copy.SpeedLimitTotalKBps) * 1024L;
        Access.Apply(copy);
    }

    public bool RestartRequired =>
        (HttpState == ServerState.Running && _httpStartedWith is not null && Settings.HttpRestartNeeded(_httpStartedWith))
        || (FtpState == ServerState.Running && _ftpStartedWith is not null && Settings.FtpRestartNeeded(_ftpStartedWith))
        || (HttpState == ServerState.Running && !Settings.HttpEnabled)
        || (FtpState == ServerState.Running && !Settings.FtpEnabled);

    public void UpdateShares(IEnumerable<ShareNode> roots) => Vfs.Update(roots);

    // ---- Start / stop ---------------------------------------------------------

    public async Task StartAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Settings.HttpEnabled) await StartHttpCoreAsync().ConfigureAwait(false);
            if (Settings.FtpEnabled) await StartFtpCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task StopAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            await StopHttpCoreAsync().ConfigureAwait(false);
            await StopFtpCoreAsync().ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task RestartAsync()
    {
        await StopAsync().ConfigureAwait(false);
        await StartAsync().ConfigureAwait(false);
    }

    public Task StartHttpAsync() => Locked(StartHttpCoreAsync);
    public Task StopHttpAsync() => Locked(StopHttpCoreAsync);
    public Task StartFtpAsync() => Locked(StartFtpCoreAsync);
    public Task StopFtpAsync() => Locked(StopFtpCoreAsync);

    private async Task Locked(Func<Task> action)
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try { await action().ConfigureAwait(false); }
        finally { _gate.Release(); }
    }

    private async Task StartHttpCoreAsync()
    {
        if (HttpState == ServerState.Running) return;
        var s = Settings;
        SetHttp(ServerState.Starting, null);
        var server = new HttpFileServer(this);
        try
        {
            await server.StartAsync(s).ConfigureAwait(false);
            _http = server;
            _httpStartedWith = s;
            SetHttp(ServerState.Running, null);
            Write("HTTP", LogLevel.Info, null, Messages.Started("HTTP", s.HttpPort));
        }
        catch (Exception ex)
        {
            await server.DisposeAsync().ConfigureAwait(false);
            string msg = Messages.Describe(ex, s.HttpPort);
            SetHttp(ServerState.Error, msg);
            Write("HTTP", LogLevel.Error, null, msg);
        }
    }

    private async Task StopHttpCoreAsync()
    {
        var server = Interlocked.Exchange(ref _http, null);
        if (server is not null)
        {
            await server.StopAsync().ConfigureAwait(false);
            Write("HTTP", LogLevel.Info, null, Messages.Stopped("HTTP"));
        }
        _httpStartedWith = null;
        SetHttp(ServerState.Stopped, null);
    }

    private async Task StartFtpCoreAsync()
    {
        if (FtpState == ServerState.Running) return;
        var s = Settings;
        SetFtp(ServerState.Starting, null);
        var server = new FtpServer(this);
        try
        {
            await server.StartAsync(s).ConfigureAwait(false);
            _ftp = server;
            _ftpStartedWith = s;
            SetFtp(ServerState.Running, null);
            Write("FTP", LogLevel.Info, null, Messages.Started("FTP", s.FtpPort));
        }
        catch (Exception ex)
        {
            await server.DisposeAsync().ConfigureAwait(false);
            string msg = Messages.Describe(ex, s.FtpPort);
            SetFtp(ServerState.Error, msg);
            Write("FTP", LogLevel.Error, null, msg);
        }
    }

    private async Task StopFtpCoreAsync()
    {
        var server = Interlocked.Exchange(ref _ftp, null);
        if (server is not null)
        {
            await server.StopAsync().ConfigureAwait(false);
            Write("FTP", LogLevel.Info, null, Messages.Stopped("FTP"));
        }
        _ftpStartedWith = null;
        SetFtp(ServerState.Stopped, null);
    }

    private void SetHttp(ServerState state, string? error)
    {
        HttpState = state;
        HttpError = error;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    private void SetFtp(ServerState state, string? error)
    {
        FtpState = state;
        FtpError = error;
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    private static class Messages
    {
        private static bool Ru => WebText.Language == "ru";

        public static string Started(string name, int port) => Ru ? $"{name}-сервер запущен на порту {port}" : $"{name} server started on port {port}";

        public static string Stopped(string name) => Ru ? $"{name}-сервер остановлен" : $"{name} server stopped";

        public static string Describe(Exception ex, int port)
        {
            var sock = ex as SocketException ?? ex.InnerException as SocketException ?? (ex.InnerException?.InnerException as SocketException);
            if (sock?.SocketErrorCode == SocketError.AddressAlreadyInUse || ex.Message.Contains("address already in use", StringComparison.OrdinalIgnoreCase))
                return Ru ? $"Порт {port} уже занят другой программой" : $"Port {port} is already in use by another program";
            if (sock?.SocketErrorCode == SocketError.AccessDenied)
                return Ru ? $"Нет доступа к порту {port} (нужны права администратора или порт зарезервирован)" : $"Access to port {port} denied (requires admin rights or the port is reserved)";
            if (sock?.SocketErrorCode == SocketError.AddressNotAvailable)
                return Ru ? "Выбранный адрес не принадлежит этому компьютеру" : "The selected address does not belong to this computer";
            return ex.Message;
        }
    }
}
