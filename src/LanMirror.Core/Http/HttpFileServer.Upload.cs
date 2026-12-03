using System.Text.Json;
using LanMirror.Core.Models;
using LanMirror.Core.Services;
using LanMirror.Core.Vfs;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.Net.Http.Headers;
using LogLevel = LanMirror.Core.Services.LogLevel;

namespace LanMirror.Core.Http;

// Uploads (ServerSettings.HttpAllowUpload):
//   POST <folder>/   multipart/form-data, any number of files — the form of the listing page, "curl -F f=@file";
//                    a name that is taken gets a " (2)" suffix.
//   PUT  <folder>/<name>   the request body is the file — "curl -T file http://host/folder/";
//                    409 if the name is taken.
// Only into folders that exist on disk; nothing is ever overwritten. A file is written under a temporary hidden
// name first and renamed when it is complete, so an aborted upload never leaves a partial file behind.
public sealed partial class HttpFileServer
{
    internal const string UploadTempPrefix = ".lanmirror-upload-";

    internal static bool CanUploadTo(VfsItem dir, ServerSettings s) =>
        s.HttpAllowUpload && dir is { IsDirectory: true, PhysicalPath: not null };

    internal static long? MaxUploadBytes(ServerSettings s) => s.HttpMaxUploadMB > 0 ? s.HttpMaxUploadMB * 1024L * 1024 : null;

    private sealed class UploadException(int status, string message) : Exception(message)
    {
        public int Status { get; } = status;
    }

    private readonly record struct Uploaded(string Name, string VirtualPath, long Length);

    private async Task HandleUploadAsync(HttpContext ctx, string path, string client)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        var s = _host.Settings;
        bool json = req.Headers.Accept.ToString().Contains("application/json", StringComparison.OrdinalIgnoreCase);
        bool put = HttpMethods.IsPut(req.Method);
        try
        {
            // A page from another site may send a form here from the browser of someone in the LAN.
            if (!IsSameOrigin(req)) throw new UploadException(403, WebText.T("UploadCrossSite"));

            // Kestrel limits request bodies to 30 MB by default; the size of each file is checked below.
            var bodySize = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
            if (bodySize is { IsReadOnly: false }) bodySize.MaxRequestBodySize = null;

            if (put)
            {
                var file = await ReceivePutAsync(ctx, path, client);
                res.StatusCode = StatusCodes.Status201Created;
                res.Headers.Location = UrlOf(file.VirtualPath);
                if (json) await WriteJsonAsync(ctx, [file]);
                return;
            }

            var files = await ReceivePostAsync(ctx, path, client);
            if (json)
            {
                res.StatusCode = StatusCodes.Status201Created;
                await WriteJsonAsync(ctx, files);
            }
            else
            {
                // A plain HTML form (no JavaScript): back to the listing.
                res.StatusCode = StatusCodes.Status303SeeOther;
                res.Headers.Location = UrlOf(path.EndsWith('/') ? path : path + "/");
            }
        }
        catch (UploadException ex)
        {
            _host.Write("HTTP", LogLevel.Warning, client, $"{ex.Status} {req.Method} {path}: {ex.Message}");
            if (res.HasStarted) return;
            // The client may still be sending the body: do not keep the connection.
            res.Headers.Connection = "close";
            if (json)
            {
                res.StatusCode = ex.Status;
                res.ContentType = "application/json; charset=utf-8";
                await res.Body.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(new Dictionary<string, string> { ["error"] = ex.Message }), ctx.RequestAborted);
            }
            else
            {
                await WritePageAsync(ctx, ex.Status, WebText.T("UploadFailed"), ex.Message, s, isHead: false);
            }
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or BadHttpRequestException
                                       or Microsoft.AspNetCore.Connections.ConnectionResetException)
        {
            _host.Write("HTTP", LogLevel.Warning, client, $"{req.Method} {path} — {WebLog.Aborted}");
            ctx.Abort();
        }
    }

    private async Task<List<Uploaded>> ReceivePostAsync(HttpContext ctx, string path, string client)
    {
        var dir = ResolveUploadFolder(path);
        if (!MediaTypeHeaderValue.TryParse(ctx.Request.ContentType, out var type)
            || !type.MediaType.Equals("multipart/form-data", StringComparison.OrdinalIgnoreCase))
        {
            throw new UploadException(StatusCodes.Status415UnsupportedMediaType, WebText.T("UploadBadRequest"));
        }
        string boundary = HeaderUtilities.RemoveQuotes(type.Boundary).Value ?? "";
        if (boundary.Length is 0 or > 200) throw new UploadException(400, WebText.T("UploadBadRequest"));

        var reader = new MultipartReader(boundary, ctx.Request.Body);
        var files = new List<Uploaded>();
        try
        {
            MultipartSection? section;
            while ((section = await reader.ReadNextSectionAsync(ctx.RequestAborted)) is not null)
            {
                string? rawName = FileNameOf(section.GetContentDispositionHeader());
                if (string.IsNullOrEmpty(rawName))
                {
                    // A text field, or a file input with no file chosen.
                    await section.Body.DrainAsync(ctx.RequestAborted);
                    continue;
                }
                string name = UploadNames.Sanitize(rawName) ?? throw new UploadException(400, WebText.T("UploadBadName"));
                files.Add(await SaveAsync(ctx, dir, name, section.Body, MaxUploadBytes(_host.Settings),
                    temp => Commit(dir, temp, name, unique: true), client));
            }
        }
        catch (InvalidDataException)
        {
            throw new UploadException(400, WebText.T("UploadBadRequest"));
        }

        if (files.Count == 0) throw new UploadException(400, WebText.T("UploadNoFiles"));
        return files;
    }

    private async Task<Uploaded> ReceivePutAsync(HttpContext ctx, string path, string client)
    {
        var segments = VirtualFileSystem.SplitPath(path);
        if (segments is null || segments.Count == 0 || path.EndsWith('/')) throw new UploadException(400, WebText.T("UploadBadName"));
        string name = segments[^1];
        if (UploadNames.Sanitize(name) != name) throw new UploadException(400, WebText.T("UploadBadName"));

        var dir = ResolveUploadFolder(VirtualFileSystem.JoinPath(segments.Take(segments.Count - 1)));
        if (_host.Vfs.Resolve(path) is not null || Exists(Path.Combine(dir.PhysicalPath!, name)))
            throw new UploadException(409, WebText.T("UploadExists"));

        long? max = MaxUploadBytes(_host.Settings);
        if (ctx.Request.ContentLength > max)
            throw new UploadException(413, string.Format(WebText.T("UploadTooLarge"), name, WebText.FormatSize(max!.Value)));
        return await SaveAsync(ctx, dir, name, ctx.Request.Body, max, temp => Commit(dir, temp, name, unique: false), client);
    }

    private VfsItem ResolveUploadFolder(string path)
    {
        var dir = _host.Vfs.Resolve(path) ?? throw new UploadException(404, string.Format(WebText.T("NotFoundText"), path));
        if (!CanUploadTo(dir, _host.Settings)) throw new UploadException(403, WebText.T("UploadNotHere"));
        return dir;
    }

    /// <summary>
    /// Receives <paramref name="body"/> into a hidden temporary file in <paramref name="dir"/>, then lets
    /// <paramref name="commit"/> rename it (it returns the final name).
    /// </summary>
    private async Task<Uploaded> SaveAsync(HttpContext ctx, VfsItem dir, string name, Stream body, long? max,
        Func<string, string> commit, string client)
    {
        string folder = dir.PhysicalPath!;
        long? announced = ctx.Request.ContentLength;
        if (announced > 0 && FreeSpace(folder) is { } free && free < announced)
            throw new UploadException(507, WebText.T("UploadDiskFull"));

        string temp = Path.Combine(folder, UploadTempPrefix + Guid.NewGuid().ToString("N") + ".part");
        bool committed = false;
        long length = 0;
        var started = DateTime.UtcNow;
        _host.Stats.TransferStarted();
        try
        {
            await using (var fs = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, Transfer.BufferSize, FileOptions.Asynchronous))
            {
                // A dot does not hide a file on Windows.
                if (OperatingSystem.IsWindows())
                {
                    try { File.SetAttributes(temp, FileAttributes.Hidden); }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
                }

                var buffer = new byte[Transfer.BufferSize];
                int n;
                while ((n = await body.ReadAsync(buffer, ctx.RequestAborted)) > 0)
                {
                    length += n;
                    if (length > max)
                        throw new UploadException(413, string.Format(WebText.T("UploadTooLarge"), name, WebText.FormatSize(max.Value)));
                    await fs.WriteAsync(buffer.AsMemory(0, n), ctx.RequestAborted);
                }
            }

            string final = commit(temp);
            committed = true;
            string virtualPath = VirtualFileSystem.Combine(dir.VirtualPath, final);
            _host.Write("HTTP", LogLevel.Info, client,
                $"{WebLog.Uploaded} {virtualPath} — {Format.Size(length, WebText.Language)}{Elapsed(started, length)}");
            return new Uploaded(final, virtualPath, length);
        }
        catch (UnauthorizedAccessException)
        {
            throw new UploadException(403, WebText.T("UploadDenied"));
        }
        catch (IOException ex) when (IsDiskFull(folder, ex))
        {
            throw new UploadException(507, WebText.T("UploadDiskFull"));
        }
        finally
        {
            _host.Stats.TransferFinished();
            if (!committed)
            {
                try { File.Delete(temp); }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
            }
        }
    }

    /// <summary>Renames the complete temporary file to <paramref name="name"/>, or to "name (2)" etc. if it is taken.</summary>
    private string Commit(VfsItem dir, string temp, string name, bool unique)
    {
        // Entries of the published tree hide real files with the same name: they count as taken too.
        var taken = new HashSet<string>(_host.Vfs.List(dir).Select(i => i.Name), StringComparer.OrdinalIgnoreCase);
        for (int attempt = 0; attempt < 1000; attempt++)
        {
            string candidate = unique ? NameRules.MakeUnique(name, taken) : name;
            string target = Path.Combine(dir.PhysicalPath!, candidate);
            if (!taken.Contains(candidate) && !Exists(target))
            {
                try
                {
                    File.Move(temp, target, overwrite: false);
                    Unhide(target);
                    return candidate;
                }
                catch (IOException) when (Exists(target))
                {
                    // Taken in the meantime by another upload.
                }
            }
            if (!unique) break;
            taken.Add(candidate);
        }
        throw new UploadException(409, WebText.T("UploadExists"));
    }

    /// <summary>The temporary file is hidden on Windows; the finished one must not be.</summary>
    private static void Unhide(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        try { File.SetAttributes(path, File.GetAttributes(path) & ~FileAttributes.Hidden); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    private static bool Exists(string path) => File.Exists(path) || Directory.Exists(path);

    private static string? FileNameOf(ContentDispositionHeaderValue? cd)
    {
        if (cd is null || !cd.DispositionType.Equals("form-data", StringComparison.OrdinalIgnoreCase)) return null;
        // filename* (RFC 5987) wins; browsers send filename="…" with the name in raw UTF-8.
        var name = cd.FileNameStar.HasValue && cd.FileNameStar.Length > 0 ? cd.FileNameStar : cd.FileName;
        return HeaderUtilities.RemoveQuotes(name).Value;
    }

    private static bool IsSameOrigin(HttpRequest req)
    {
        string site = req.Headers["Sec-Fetch-Site"].ToString();
        if (site.Length > 0 && site is not ("same-origin" or "none")) return false;

        string origin = req.Headers.Origin.ToString();
        if (origin.Length == 0) return true; // not a browser (curl, scripts)
        if (!Uri.TryCreate(origin, UriKind.Absolute, out var o)) return false;
        int port = req.Host.Port ?? (req.IsHttps ? 443 : 80);
        return o.Scheme == req.Scheme
               && string.Equals(o.Host, req.Host.Host, StringComparison.OrdinalIgnoreCase)
               && o.Port == port;
    }

    private static long? FreeSpace(string folder)
    {
        try { return new DriveInfo(folder).AvailableFreeSpace; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }

    private static bool IsDiskFull(string folder, IOException ex)
    {
        const int ErrorHandleDiskFull = unchecked((int)0x80070027), ErrorDiskFull = unchecked((int)0x80070070);
        return ex.HResult is ErrorHandleDiskFull or ErrorDiskFull || FreeSpace(folder) < 1024 * 1024;
    }

    private static string UrlOf(string virtualPath) =>
        "/" + string.Join('/', virtualPath.Split('/', StringSplitOptions.RemoveEmptyEntries).Select(Uri.EscapeDataString))
            + (virtualPath.Length > 1 && virtualPath.EndsWith('/') ? "/" : "");

    private static async Task WriteJsonAsync(HttpContext ctx, IEnumerable<Uploaded> files)
    {
        var body = new
        {
            files = files.Select(f => new { name = f.Name, size = f.Length, url = UrlOf(f.VirtualPath) }),
        };
        ctx.Response.ContentType = "application/json; charset=utf-8";
        await ctx.Response.Body.WriteAsync(JsonSerializer.SerializeToUtf8Bytes(body), ctx.RequestAborted);
    }
}

/// <summary>Turns the name a client sent into a safe file name for any OS (or null if nothing is left).</summary>
internal static class UploadNames
{
    private const int MaxLength = 200;

    private static readonly HashSet<string> Reserved = new(
        ["CON", "PRN", "AUX", "NUL", "CONIN$", "CONOUT$",
         .. Enumerable.Range(1, 9).SelectMany(i => new[] { $"COM{i}", $"LPT{i}" })],
        StringComparer.OrdinalIgnoreCase);

    public static string? Sanitize(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        // Old browsers send the full path of the file on the client.
        string name = raw.Replace('\\', '/');
        name = name[(name.LastIndexOf('/') + 1)..];
        if (string.IsNullOrWhiteSpace(name) || name.Trim() is "." or "..") return null;

        // Windows strips trailing dots and spaces: "a.txt." would be a different file than the one announced.
        name = NameRules.Sanitize(name).TrimEnd('.', ' ');
        if (name.Length == 0) return null;

        int dot = name.IndexOf('.');
        if (Reserved.Contains((dot < 0 ? name : name[..dot]).TrimEnd())) name = "_" + name;

        if (name.Length > MaxLength)
        {
            string ext = Path.GetExtension(name);
            if (ext.Length > 20) ext = "";
            int keep = MaxLength - ext.Length;
            if (char.IsHighSurrogate(name[keep - 1])) keep--;
            name = name[..keep].TrimEnd('.', ' ') + ext;
        }
        return name;
    }
}
