using System.IO.Compression;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using LanMirror.Core.Models;
using LanMirror.Core.Services;
using LanMirror.Core.Vfs;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.StaticFiles;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using LogLevel = LanMirror.Core.Services.LogLevel;
using Microsoft.Net.Http.Headers;

namespace LanMirror.Core.Http;

/// <summary>HTTP file server based on Kestrel (no admin rights / URL ACL required).</summary>
public sealed partial class HttpFileServer : IAsyncDisposable
{
    private static readonly FileExtensionContentTypeProvider ContentTypes = CreateContentTypes();

    private static readonly HashSet<string> StoredExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".7z", ".rar", ".gz", ".tgz", ".xz", ".txz", ".bz2", ".zst", ".lz", ".lzma", ".cab", ".iso", ".img",
        ".deb", ".rpm", ".apk", ".msi", ".msix", ".appx", ".jar", ".whl", ".nupkg", ".snap", ".appimage", ".dmg",
        ".jpg", ".jpeg", ".png", ".gif", ".webp", ".avif", ".heic", ".mp3", ".aac", ".m4a", ".ogg", ".opus", ".flac",
        ".mp4", ".m4v", ".mkv", ".webm", ".avi", ".mov", ".docx", ".xlsx", ".pptx", ".odt", ".epub", ".vmdk", ".qcow2",
    };

    private readonly ServerHost _host;
    private WebApplication? _app;

    public HttpFileServer(ServerHost host) => _host = host;

    public int Port { get; private set; }

    public async Task StartAsync(ServerSettings settings, CancellationToken ct = default)
    {
        Port = settings.HttpPort;
        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
        {
            Args = [],
            ContentRootPath = AppContext.BaseDirectory,
            EnvironmentName = "Production",
        });
        builder.Logging.ClearProviders();
        // The server is embedded: its lifetime is controlled by ServerHost, not by console signals.
        builder.Services.AddSingleton<IHostLifetime, EmbeddedLifetime>();
        builder.WebHost.UseKestrel(k =>
        {
            k.AddServerHeader = false;
            k.Limits.MinResponseDataRate = null; // allow throttled / very slow clients
            k.Limits.MaxConcurrentConnections = settings.HttpMaxConnections > 0 ? settings.HttpMaxConnections : null;
            k.Limits.KeepAliveTimeout = TimeSpan.FromMinutes(2);

            void Configure(Microsoft.AspNetCore.Server.Kestrel.Core.ListenOptions o) =>
                o.Use(next => async connection =>
                {
                    _host.Stats.HttpConnected();
                    try { await next(connection); }
                    finally { _host.Stats.HttpDisconnected(); }
                });

            var ip = NetworkInfo.ParseBind(settings.BindAddress);
            if (ip is null) k.ListenAnyIP(settings.HttpPort, Configure);
            else k.Listen(ip, settings.HttpPort, Configure);
        });

        var app = builder.Build();
        app.Run(HandleAsync);
        await app.StartAsync(ct).ConfigureAwait(false);
        _app = app;
    }

    public async Task StopAsync()
    {
        var app = Interlocked.Exchange(ref _app, null);
        if (app is null) return;
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
            await app.StopAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            await app.DisposeAsync().ConfigureAwait(false);
        }
    }

    public async ValueTask DisposeAsync() => await StopAsync().ConfigureAwait(false);

    // ------------------------------------------------------------------------

    private async Task HandleAsync(HttpContext ctx)
    {
        var s = _host.Settings;
        var req = ctx.Request;
        var res = ctx.Response;
        string client = ClientOf(ctx);
        _host.Stats.AddRequest();

        res.Headers["Server"] = "LanMirror";
        res.Headers["X-Content-Type-Options"] = "nosniff";

        bool isHead = HttpMethods.IsHead(req.Method);
        if (!_host.CheckAccess("HTTP", ctx.Connection.RemoteIpAddress))
        {
            res.Headers.Connection = "close";
            await WritePageAsync(ctx, 403, WebText.T("Forbidden"), WebText.T("AccessDenied"), s, isHead);
            return;
        }

        var route = RouteOf(req.Method, s);
        if (route == Route.Options)
        {
            // Answered without a password: it only tells what the server can do (Windows asks before signing in).
            WriteOptions(res, s);
            return;
        }
        if (route == Route.None)
        {
            res.StatusCode = StatusCodes.Status405MethodNotAllowed;
            res.Headers.Allow = AllowedMethods(s);
            return;
        }

        if (s.HttpRequireAuth && !CheckAuth(req, s))
        {
            res.StatusCode = StatusCodes.Status401Unauthorized;
            res.Headers.WWWAuthenticate = $"Basic realm=\"{s.ServerName.Replace("\"", "")}\", charset=\"UTF-8\"";
            if (req.Headers.Authorization.Count > 0)
                _host.Write("HTTP", LogLevel.Warning, client, $"401 {req.Path.Value}");
            await WritePageAsync(ctx, 401, WebText.T("Unauthorized"), WebText.T("Unauthorized"), s, isHead);
            return;
        }

        string path = req.Path.HasValue ? req.Path.Value! : "/";
        switch (route)
        {
            case Route.Upload:
                await HandleUploadAsync(ctx, path, client);
                return;
            case Route.WebDav:
                await HandleWebDavAsync(ctx, path, client);
                return;
        }

        var item = _host.Vfs.Resolve(path);

        if (item is null)
        {
            if (!path.Equals("/favicon.ico", StringComparison.OrdinalIgnoreCase))
                _host.Write("HTTP", LogLevel.Warning, client, $"404 {path}");
            await WritePageAsync(ctx, 404, WebText.T("NotFound"), string.Format(WebText.T("NotFoundText"), path), s, isHead);
            return;
        }

        if (item.IsDirectory)
        {
            if (!path.EndsWith('/'))
            {
                res.StatusCode = StatusCodes.Status301MovedPermanently;
                res.Headers.Location = req.PathBase.Add(req.Path).ToUriComponent() + "/" + req.QueryString.ToUriComponent();
                return;
            }

            if (req.Query.ContainsKey("zip"))
            {
                if (!s.HttpAllowZip)
                {
                    await WritePageAsync(ctx, 403, WebText.T("Forbidden"), WebText.T("Forbidden"), s, isHead);
                    return;
                }
                await ServeZipAsync(ctx, item, client, isHead);
                return;
            }

            if (s.HttpServeIndexHtml)
            {
                var index = _host.Vfs.Resolve(VirtualFileSystem.Combine(item.VirtualPath, "index.html"))
                            ?? _host.Vfs.Resolve(VirtualFileSystem.Combine(item.VirtualPath, "index.htm"));
                if (index is { IsDirectory: false })
                {
                    await ServeFileAsync(ctx, index, client, isHead);
                    return;
                }
            }

            if (!s.HttpDirectoryListing)
            {
                await WritePageAsync(ctx, 403, WebText.T("Forbidden"), WebText.T("ForbiddenText"), s, isHead);
                return;
            }

            var items = _host.Vfs.List(item);
            res.Headers.CacheControl = "no-cache";

            if (string.Equals(req.Query["format"], "json", StringComparison.OrdinalIgnoreCase))
            {
                res.ContentType = "application/json; charset=utf-8";
                if (!isHead) await res.Body.WriteAsync(ToJson(items), ctx.RequestAborted);
                return;
            }

            string col = req.Query["C"].ToString().ToUpperInvariant() switch { "M" => "M", "S" => "S", _ => "N" };
            bool desc = string.Equals(req.Query["O"], "D", StringComparison.OrdinalIgnoreCase);
            long? uploadLimit = CanUploadTo(item, s) ? MaxUploadBytes(s) ?? 0 : null;
            string html = ListingPage.Render(item, items, col, desc, s.HttpAllowZip, uploadLimit, s.ServerName);
            byte[] body = Encoding.UTF8.GetBytes(html);
            res.ContentType = "text/html; charset=utf-8";
            res.ContentLength = body.Length;
            _host.Write("HTTP", LogLevel.Info, client, $"{req.Method} {path}");
            if (!isHead) await res.Body.WriteAsync(body, ctx.RequestAborted);
            return;
        }

        await ServeFileAsync(ctx, item, client, isHead);
    }

    private async Task ServeFileAsync(HttpContext ctx, VfsItem item, string client, bool isHead)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        var s = _host.Settings;

        FileStream fs;
        try
        {
            fs = Transfer.OpenRead(item.PhysicalPath!);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _host.Write("HTTP", LogLevel.Error, client, $"{item.VirtualPath}: {ex.Message}");
            await WritePageAsync(ctx, 403, WebText.T("Forbidden"), ex.Message, s, isHead);
            return;
        }

        await using (fs)
        {
            long length = fs.Length;
            var lastModified = LastModifiedOf(item.LastWriteTimeUtc);
            string etag = ETagOf(lastModified, length);

            res.Headers.ETag = etag;
            res.Headers.LastModified = lastModified.ToString("R");
            res.Headers.AcceptRanges = "bytes";
            res.ContentType = GetContentType(item.Name);
            if (req.Query.ContainsKey("download"))
                res.Headers.ContentDisposition = ContentDispositionValue(item.Name);

            // Conditional GET
            var ifNoneMatch = req.Headers.IfNoneMatch.ToString();
            if (ifNoneMatch.Length > 0)
            {
                if (ifNoneMatch == "*" || ifNoneMatch.Split(',').Any(t => t.Trim() == etag))
                {
                    res.StatusCode = StatusCodes.Status304NotModified;
                    return;
                }
            }
            else if (DateTimeOffset.TryParse(req.Headers.IfModifiedSince.ToString(), out var ims) && lastModified <= ims)
            {
                res.StatusCode = StatusCodes.Status304NotModified;
                return;
            }

            // Range
            long start = 0, end = length - 1;
            bool partial = false;
            string range = req.Headers.Range.ToString();
            if (range.Length > 0 && IfRangeMatches(req, etag, lastModified))
            {
                var r = ParseRange(range, length);
                if (r == RangeResult.Unsatisfiable)
                {
                    res.StatusCode = StatusCodes.Status416RangeNotSatisfiable;
                    res.Headers.ContentRange = $"bytes */{length}";
                    return;
                }
                if (r.Valid)
                {
                    start = r.Start;
                    end = r.End;
                    partial = true;
                }
            }

            long count = length == 0 ? 0 : end - start + 1;
            res.StatusCode = partial ? StatusCodes.Status206PartialContent : StatusCodes.Status200OK;
            if (partial) res.Headers.ContentRange = $"bytes {start}-{end}/{length}";
            res.ContentLength = count;
            if (isHead || count == 0) return;

            var perConnection = BandwidthLimiter.FromKBps(s.SpeedLimitPerConnectionKBps);
            _host.Stats.TransferStarted();
            long sent = 0;
            var started = DateTime.UtcNow;
            try
            {
                if (start > 0) fs.Seek(start, SeekOrigin.Begin);
                sent = await Transfer.CopyAsync(fs, res.Body, count, _host.Stats, perConnection, _host.GlobalLimiter, ctx.RequestAborted);
                await res.Body.FlushAsync(ctx.RequestAborted);
                if (count >= 1024 * 1024 || !partial)
                {
                    _host.Write("HTTP", LogLevel.Info, client,
                        $"{(partial ? "206" : "200")} {item.VirtualPath} — {Format.Size(sent, WebText.Language)}{Elapsed(started, sent)}");
                }
            }
            catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException
                                           or Microsoft.AspNetCore.Connections.ConnectionResetException)
            {
                _host.Write("HTTP", LogLevel.Warning, client,
                    $"{item.VirtualPath} — {WebLog.Aborted} ({Format.Size(sent, WebText.Language)})");
            }
            finally
            {
                _host.Stats.TransferFinished();
            }
        }
    }

    private async Task ServeZipAsync(HttpContext ctx, VfsItem dir, string client, bool isHead)
    {
        var res = ctx.Response;
        var s = _host.Settings;
        string zipName = (dir.IsRoot ? s.ServerName : dir.Name) + ".zip";

        res.ContentType = "application/zip";
        res.Headers.ContentDisposition = ContentDispositionValue(zipName, attachment: true);
        res.Headers.CacheControl = "no-store";
        if (isHead) return;

        // ZipArchive may write synchronously; allow it for this request only.
        var bodyControl = ctx.Features.Get<IHttpBodyControlFeature>();
        if (bodyControl is not null) bodyControl.AllowSynchronousIO = true;

        _host.Write("HTTP", LogLevel.Info, client, $"ZIP {dir.VirtualPath}");
        _host.Stats.TransferStarted();
        var output = new ThrottledWriteStream(res.Body, _host.Stats,
            BandwidthLimiter.FromKBps(s.SpeedLimitPerConnectionKBps), _host.GlobalLimiter, ctx.RequestAborted);
        try
        {
            // .NET 10 can write the ZIP central directory asynchronously; .NET 8 has only Dispose()
            // (allowed by AllowSynchronousIO above).
#if NET10_0_OR_GREATER
            await using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: Encoding.UTF8))
#else
            using (var zip = new ZipArchive(output, ZipArchiveMode.Create, leaveOpen: true, entryNameEncoding: Encoding.UTF8))
#endif
            {
                foreach (var (rel, item) in _host.Vfs.Walk(dir))
                {
                    ctx.RequestAborted.ThrowIfCancellationRequested();
                    if (item.IsDirectory)
                    {
                        zip.CreateEntry(rel + "/");
                        continue;
                    }

                    FileStream src;
                    try { src = Transfer.OpenRead(item.PhysicalPath!); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { continue; }

                    await using (src)
                    {
                        var level = StoredExtensions.Contains(Path.GetExtension(item.Name)) || src.Length > 512L * 1024 * 1024
                            ? CompressionLevel.NoCompression
                            : CompressionLevel.Fastest;
                        var entry = zip.CreateEntry(rel, level);
                        entry.LastWriteTime = new DateTimeOffset(DateTime.SpecifyKind(item.LastWriteTimeUtc, DateTimeKind.Utc)).ToLocalTime();
                        await using var es = entry.Open();
                        await src.CopyToAsync(es, Transfer.BufferSize, ctx.RequestAborted);
                    }
                }
            }
            await output.FlushAsync(ctx.RequestAborted);
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException
                                       or Microsoft.AspNetCore.Connections.ConnectionResetException)
        {
            _host.Write("HTTP", LogLevel.Warning, client, $"ZIP {dir.VirtualPath} — {WebLog.Aborted}");
            ctx.Abort();
        }
        finally
        {
            _host.Stats.TransferFinished();
        }
    }

    // ------------------------------------------------------------------------

    private static async Task WritePageAsync(HttpContext ctx, int status, string title, string text, ServerSettings s, bool isHead)
    {
        var res = ctx.Response;
        if (res.HasStarted) return;
        res.StatusCode = status;
        if (ctx.Request.Path.Value?.Equals("/favicon.ico", StringComparison.OrdinalIgnoreCase) == true) return;
        byte[] body = Encoding.UTF8.GetBytes(ListingPage.ErrorPage(status, title, text, s.ServerName));
        res.ContentType = "text/html; charset=utf-8";
        res.ContentLength = body.Length;
        if (!isHead) await res.Body.WriteAsync(body, ctx.RequestAborted);
    }

    private static bool CheckAuth(HttpRequest req, ServerSettings s)
    {
        string header = req.Headers.Authorization.ToString();
        if (!header.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase)) return false;
        try
        {
            string decoded = Encoding.UTF8.GetString(Convert.FromBase64String(header[6..].Trim()));
            int colon = decoded.IndexOf(':');
            if (colon < 0) return false;
            bool userOk = SecureEquals(decoded[..colon], s.HttpUser);
            bool passOk = SecureEquals(decoded[(colon + 1)..], s.HttpPassword);
            return userOk & passOk;
        }
        catch (FormatException)
        {
            return false;
        }
    }

    internal static bool SecureEquals(string a, string b) =>
        CryptographicOperations.FixedTimeEquals(
            SHA256.HashData(Encoding.UTF8.GetBytes(a)),
            SHA256.HashData(Encoding.UTF8.GetBytes(b)));

    private static string ClientOf(HttpContext ctx)
    {
        var ip = ctx.Connection.RemoteIpAddress;
        if (ip is null) return "?";
        if (ip.IsIPv4MappedToIPv6) ip = ip.MapToIPv4();
        return ip.ToString();
    }

    /// <summary>Last write time in whole seconds, as HTTP dates have no fractions.</summary>
    internal static DateTimeOffset LastModifiedOf(DateTime lastWriteUtc)
    {
        var t = new DateTimeOffset(DateTime.SpecifyKind(lastWriteUtc, DateTimeKind.Utc));
        return t.AddTicks(-(t.Ticks % TimeSpan.TicksPerSecond));
    }

    internal static string ETagOf(DateTimeOffset lastModified, long length) => $"\"{lastModified.ToUnixTimeSeconds():x}-{length:x}\"";

    private static bool IfRangeMatches(HttpRequest req, string etag, DateTimeOffset lastModified)
    {
        string ifRange = req.Headers.IfRange.ToString();
        if (ifRange.Length == 0) return true;
        if (ifRange.StartsWith('"') || ifRange.StartsWith("W/")) return ifRange == etag;
        return DateTimeOffset.TryParse(ifRange, out var d) && d >= lastModified;
    }

    internal readonly record struct RangeResult(bool Valid, long Start, long End)
    {
        public static readonly RangeResult None = new(false, 0, 0);
        public static readonly RangeResult Unsatisfiable = new(false, -1, -1);
    }

    /// <summary>Parses a single "bytes=" range. Multiple ranges are ignored (the whole file is sent).</summary>
    internal static RangeResult ParseRange(string header, long length)
    {
        header = header.Trim();
        if (!header.StartsWith("bytes=", StringComparison.OrdinalIgnoreCase)) return RangeResult.None;
        string spec = header[6..].Trim();
        if (spec.Contains(',')) return RangeResult.None;
        int dash = spec.IndexOf('-');
        if (dash < 0) return RangeResult.None;

        string a = spec[..dash].Trim(), b = spec[(dash + 1)..].Trim();
        if (a.Length == 0)
        {
            // Suffix range: last N bytes.
            if (!long.TryParse(b, out long suffix) || suffix < 0) return RangeResult.None;
            if (suffix == 0 || length == 0) return RangeResult.Unsatisfiable;
            long st = Math.Max(0, length - suffix);
            return new RangeResult(true, st, length - 1);
        }

        if (!long.TryParse(a, out long start) || start < 0) return RangeResult.None;
        long end = length - 1;
        if (b.Length > 0)
        {
            if (!long.TryParse(b, out end) || end < start) return RangeResult.None;
            end = Math.Min(end, length - 1);
        }
        if (start >= length) return RangeResult.Unsatisfiable;
        return new RangeResult(true, start, end);
    }

    private static string ContentDispositionValue(string fileName, bool attachment = true)
    {
        var cd = new ContentDispositionHeaderValue(attachment ? "attachment" : "inline");
        cd.SetHttpFileName(fileName);
        return cd.ToString();
    }

    private static string GetContentType(string name)
    {
        if (ContentTypes.TryGetContentType(name, out var ct))
            return ct.StartsWith("text/", StringComparison.Ordinal) && !ct.Contains("charset") ? ct + "; charset=utf-8" : ct;

        string upper = Path.GetFileName(name).ToUpperInvariant();
        if (upper.EndsWith("SUMS") || upper is "README" or "LICENSE" or "COPYING" or "CHANGELOG" or "AUTHORS" or "NEWS" or "INSTALL")
            return "text/plain; charset=utf-8";
        return "application/octet-stream";
    }

    private static FileExtensionContentTypeProvider CreateContentTypes()
    {
        var p = new FileExtensionContentTypeProvider();
        foreach (var ext in new[] { ".sha1", ".sha256", ".sha512", ".md5", ".asc", ".sig", ".log", ".ini", ".cfg", ".conf", ".nfo", ".md", ".yml", ".yaml", ".toml", ".sh", ".ps1", ".bat", ".cmd", ".py", ".cs" })
            p.Mappings[ext] = "text/plain";
        p.Mappings[".iso"] = "application/x-iso9660-image";
        p.Mappings[".img"] = "application/octet-stream";
        p.Mappings[".deb"] = "application/vnd.debian.binary-package";
        p.Mappings[".rpm"] = "application/x-rpm";
        p.Mappings[".apk"] = "application/vnd.android.package-archive";
        p.Mappings[".xz"] = "application/x-xz";
        p.Mappings[".zst"] = "application/zstd";
        p.Mappings[".7z"] = "application/x-7z-compressed";
        p.Mappings[".mkv"] = "video/x-matroska";
        p.Mappings[".flac"] = "audio/flac";
        p.Mappings[".webp"] = "image/webp";
        p.Mappings[".avif"] = "image/avif";
        return p;
    }

    private static byte[] ToJson(List<VfsItem> items)
    {
        using var ms = new MemoryStream();
        using (var w = new Utf8JsonWriter(ms, new JsonWriterOptions { Indented = true }))
        {
            w.WriteStartArray();
            foreach (var i in ListingPage.Sort(items, "N", false))
            {
                w.WriteStartObject();
                w.WriteString("name", i.Name);
                w.WriteString("type", i.IsDirectory ? "directory" : "file");
                if (!i.IsDirectory) w.WriteNumber("size", i.Length);
                w.WriteString("mtime", DateTime.SpecifyKind(i.LastWriteTimeUtc, DateTimeKind.Utc).ToString("O"));
                w.WriteEndObject();
            }
            w.WriteEndArray();
        }
        return ms.ToArray();
    }

    private static string Elapsed(DateTime started, long bytes)
    {
        var sec = (DateTime.UtcNow - started).TotalSeconds;
        if (sec < 1 || bytes < 1024 * 1024) return "";
        return $", {Format.Speed(bytes / sec, WebText.Language)}";
    }
}

internal sealed class EmbeddedLifetime : IHostLifetime
{
    public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
}

internal static class WebLog
{
    public static string Aborted => WebText.Language == "ru" ? "прервано клиентом" : "aborted by client";
    public static string Uploaded => WebText.Language == "ru" ? "ЗАГРУЖЕН" : "UPLOADED";
}

/// <summary>Write-only wrapper that counts bytes and applies speed limits (used for ZIP streaming).</summary>
internal sealed class ThrottledWriteStream(Stream inner, ServerStats stats, BandwidthLimiter perConnection, BandwidthLimiter global, CancellationToken ct) : Stream
{
    private long _position;

    public override bool CanRead => false;
    public override bool CanSeek => false;
    public override bool CanWrite => true;
    public override long Length => throw new NotSupportedException();
    public override long Position { get => _position; set => throw new NotSupportedException(); }

    public override void Flush() => inner.Flush();
    public override Task FlushAsync(CancellationToken cancellationToken) => inner.FlushAsync(cancellationToken);
    public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
    public override void SetLength(long value) => throw new NotSupportedException();

    private TimeSpan Delay(int n)
    {
        var a = perConnection.Consume(n);
        var b = global.Consume(n);
        return a > b ? a : b;
    }

    public override void Write(byte[] buffer, int offset, int count) => Write(buffer.AsSpan(offset, count));

    public override void Write(ReadOnlySpan<byte> buffer)
    {
        ct.ThrowIfCancellationRequested();
        var d = Delay(buffer.Length);
        if (d > TimeSpan.Zero) Thread.Sleep(d);
        inner.Write(buffer);
        _position += buffer.Length;
        stats.AddBytes(buffer.Length);
    }

    public override Task WriteAsync(byte[] buffer, int offset, int count, CancellationToken cancellationToken) =>
        WriteAsync(buffer.AsMemory(offset, count), cancellationToken).AsTask();

    public override async ValueTask WriteAsync(ReadOnlyMemory<byte> buffer, CancellationToken cancellationToken = default)
    {
        var d = Delay(buffer.Length);
        if (d > TimeSpan.Zero) await Task.Delay(d, ct).ConfigureAwait(false);
        await inner.WriteAsync(buffer, ct).ConfigureAwait(false);
        _position += buffer.Length;
        stats.AddBytes(buffer.Length);
    }
}
