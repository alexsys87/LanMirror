using System.Globalization;
using System.Text;
using System.Xml;
using System.Xml.Linq;
using LanMirror.Core.Models;
using LanMirror.Core.Services;
using LanMirror.Core.Vfs;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.AspNetCore.WebUtilities;
using LogLevel = LanMirror.Core.Services.LogLevel;

namespace LanMirror.Core.Http;

// WebDAV (RFC 4918) on the HTTP port, on the same addresses as the pages (ServerSettings.WebDavEnabled).
//
// Read: PROPFIND (Depth 0 and 1) — enough for rclone, Windows Explorer ("Map network drive"), macOS Finder,
// Linux file managers (davfs2, GVfs, KIO) and mobile file managers; files are read with GET as usual.
// Write (WebDavAllowWrite): PUT (create or replace), MKCOL, DELETE, COPY, MOVE, PROPPATCH (modification time)
// and LOCK/UNLOCK. Locks are advisory only: they are granted so that Finder and Office mount the folder writable,
// but nothing is locked. The modification time is kept with the X-OC-Mtime header (rclone with vendor "rclone"
// or "owncloud") or a PROPPATCH of lastmodified / getlastmodified / Win32LastModifiedTime.
//
// Changes are only allowed inside shared folders on disk, never to the published entries themselves (the shares,
// virtual folders and mapped files configured in the program) — the same rule as for uploads.
public sealed partial class HttpFileServer
{
    private enum Route
    {
        None,
        Read,
        Options,
        Upload,
        WebDav,
    }

    private static readonly XNamespace Dav = "DAV:";
    private static readonly XNamespace Ms = "urn:schemas-microsoft-com:";
    private const int MaxXmlBody = 1024 * 1024;

    private static readonly XName[] AllProps =
    [
        Dav + "displayname", Dav + "resourcetype", Dav + "getlastmodified", Dav + "creationdate",
        Dav + "getcontentlength", Dav + "getcontenttype", Dav + "getetag", Dav + "supportedlock", Dav + "lockdiscovery",
    ];

    private static bool DavWritable(ServerSettings s) => s.WebDavEnabled && s.WebDavAllowWrite;

    private static Route RouteOf(string method, ServerSettings s)
    {
        switch (method.ToUpperInvariant())
        {
            case "GET" or "HEAD": return Route.Read;
            case "OPTIONS": return Route.Options;
            case "POST": return s.HttpAllowUpload ? Route.Upload : Route.None;
            // A WebDAV PUT may replace a file; an upload never does.
            case "PUT": return DavWritable(s) ? Route.WebDav : s.HttpAllowUpload ? Route.Upload : Route.None;
            case "PROPFIND": return s.WebDavEnabled ? Route.WebDav : Route.None;
            case "PROPPATCH" or "MKCOL" or "DELETE" or "COPY" or "MOVE" or "LOCK" or "UNLOCK":
                return DavWritable(s) ? Route.WebDav : Route.None;
            default: return Route.None;
        }
    }

    private static string AllowedMethods(ServerSettings s)
    {
        var methods = new List<string> { "GET", "HEAD", "OPTIONS" };
        if (s.HttpAllowUpload) methods.Add("POST");
        if (s.HttpAllowUpload || DavWritable(s)) methods.Add("PUT");
        if (s.WebDavEnabled) methods.Add("PROPFIND");
        if (DavWritable(s)) methods.AddRange(["PROPPATCH", "MKCOL", "DELETE", "COPY", "MOVE", "LOCK", "UNLOCK"]);
        return string.Join(", ", methods);
    }

    private static void WriteOptions(HttpResponse res, ServerSettings s)
    {
        res.StatusCode = StatusCodes.Status200OK;
        res.Headers.Allow = AllowedMethods(s);
        if (s.WebDavEnabled)
        {
            // Class 2 (locks) only when writable: Finder then mounts a read-only server read-only.
            res.Headers["DAV"] = DavWritable(s) ? "1, 2" : "1";
            res.Headers["MS-Author-Via"] = "DAV";
        }
        res.ContentLength = 0;
    }

    private async Task HandleWebDavAsync(HttpContext ctx, string path, string client)
    {
        var req = ctx.Request;
        var res = ctx.Response;
        string method = req.Method.ToUpperInvariant();
        try
        {
            // Browsers send these methods to another site only after a CORS preflight, which this server never
            // allows; the check also covers a page that manages to send one anyway.
            if (method != "PROPFIND" && !IsSameOrigin(req)) throw new UploadException(403, WebText.T("UploadCrossSite"));

            switch (method)
            {
                case "PROPFIND": await PropFindAsync(ctx, path); break;
                case "PROPPATCH": await PropPatchAsync(ctx, path); break;
                case "PUT": await DavPutAsync(ctx, path, client); break;
                case "MKCOL": await MkColAsync(ctx, path, client); break;
                case "DELETE": Delete(ctx, path, client); break;
                case "COPY": CopyOrMove(ctx, path, client, move: false); break;
                case "MOVE": CopyOrMove(ctx, path, client, move: true); break;
                case "LOCK": await LockAsync(ctx, path); break;
                case "UNLOCK": res.StatusCode = StatusCodes.Status204NoContent; break;
            }
        }
        catch (UploadException ex)
        {
            if (ex.Status != 404) _host.Write("WebDAV", LogLevel.Warning, client, $"{ex.Status} {method} {path}: {ex.Message}");
            if (res.HasStarted) return;
            res.StatusCode = ex.Status;
            res.Headers.Connection = "close";
            res.ContentType = "text/plain; charset=utf-8";
            await res.WriteAsync(ex.Message, ctx.RequestAborted);
        }
        catch (XmlException)
        {
            if (!res.HasStarted) res.StatusCode = StatusCodes.Status400BadRequest;
        }
        catch (UnauthorizedAccessException ex)
        {
            _host.Write("WebDAV", LogLevel.Warning, client, $"403 {method} {path}: {ex.Message}");
            if (!res.HasStarted) res.StatusCode = StatusCodes.Status403Forbidden;
        }
        catch (IOException ex) when (!ctx.RequestAborted.IsCancellationRequested)
        {
            _host.Write("WebDAV", LogLevel.Error, client, $"{method} {path}: {ex.Message}");
            if (!res.HasStarted) res.StatusCode = StatusCodes.Status500InternalServerError;
        }
        catch (Exception ex) when (ex is OperationCanceledException or IOException or ObjectDisposedException or BadHttpRequestException
                                       or Microsoft.AspNetCore.Connections.ConnectionResetException)
        {
            _host.Write("WebDAV", LogLevel.Warning, client, $"{method} {path} — {WebLog.Aborted}");
            ctx.Abort();
        }
    }

    // ---- PROPFIND -----------------------------------------------------------------------------

    private async Task PropFindAsync(HttpContext ctx, string path)
    {
        var item = _host.Vfs.Resolve(path) ?? throw new UploadException(404, string.Format(WebText.T("NotFoundText"), path));

        string depth = ctx.Request.Headers["Depth"].ToString().Trim();
        if (depth.Equals("infinity", StringComparison.OrdinalIgnoreCase))
        {
            // RFC 4918 9.1: a server may refuse a listing of the whole tree.
            await WriteXmlAsync(ctx, StatusCodes.Status403Forbidden,
                new XElement(Dav + "error", new XElement(Dav + "propfind-finite-depth")));
            return;
        }

        var body = await ReadXmlAsync(ctx);
        XName[] requested;
        bool namesOnly = false;
        var prop = body?.Root?.Element(Dav + "prop");
        if (body is null || body.Root?.Element(Dav + "allprop") is not null)
        {
            requested = AllProps;
        }
        else if (body.Root?.Element(Dav + "propname") is not null)
        {
            requested = AllProps;
            namesOnly = true;
        }
        else if (prop is not null)
        {
            requested = prop.Elements().Select(e => e.Name).Distinct().ToArray();
        }
        else
        {
            throw new UploadException(400, WebText.T("UploadBadRequest"));
        }

        var items = new List<VfsItem> { item };
        if (item.IsDirectory && depth != "0") items.AddRange(ListingPage.Sort(_host.Vfs.List(item), "N", false));

        var multistatus = new XElement(Dav + "multistatus", new XAttribute(XNamespace.Xmlns + "D", Dav));
        foreach (var i in items)
        {
            var found = new XElement(Dav + "prop");
            var missing = new XElement(Dav + "prop");
            foreach (var name in requested)
            {
                var value = PropertyOf(i, name);
                if (value is null) missing.Add(new XElement(name));
                else found.Add(namesOnly ? new XElement(name) : value);
            }

            var response = new XElement(Dav + "response", new XElement(Dav + "href", HrefOf(i)));
            if (found.HasElements) response.Add(PropStat(found, "200 OK"));
            if (missing.HasElements) response.Add(PropStat(missing, "404 Not Found"));
            multistatus.Add(response);
        }

        ctx.Response.Headers.CacheControl = "no-cache";
        await WriteXmlAsync(ctx, StatusCodes.Status207MultiStatus, multistatus);
    }

    private XElement? PropertyOf(VfsItem item, XName name)
    {
        var modified = LastModifiedOf(item.LastWriteTimeUtc);
        if (name.Namespace == Dav)
        {
            switch (name.LocalName)
            {
                case "displayname":
                    return new XElement(name, item.IsRoot ? _host.Settings.ServerName : item.Name);
                case "resourcetype":
                    return item.IsDirectory ? new XElement(name, new XElement(Dav + "collection")) : new XElement(name);
                case "getlastmodified":
                    return new XElement(name, modified.ToString("R", CultureInfo.InvariantCulture));
                case "creationdate":
                    return new XElement(name, CreationTimeOf(item).ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture));
                case "getcontentlength":
                    return item.IsDirectory ? null : new XElement(name, item.Length.ToString(CultureInfo.InvariantCulture));
                case "getcontenttype":
                    return item.IsDirectory ? null : new XElement(name, GetContentType(item.Name));
                case "getetag":
                    return item.IsDirectory ? null : new XElement(name, ETagOf(modified, item.Length));
                case "supportedlock":
                    return DavWritable(_host.Settings)
                        ? new XElement(name,
                            new XElement(Dav + "lockentry",
                                new XElement(Dav + "lockscope", new XElement(Dav + "exclusive")),
                                new XElement(Dav + "locktype", new XElement(Dav + "write"))),
                            new XElement(Dav + "lockentry",
                                new XElement(Dav + "lockscope", new XElement(Dav + "shared")),
                                new XElement(Dav + "locktype", new XElement(Dav + "write"))))
                        : new XElement(name);
                case "lockdiscovery":
                    return new XElement(name);
                // RFC 4331, only when asked for: the free space of the disk (shown by Windows and "rclone about").
                case "quota-available-bytes" or "quota-used-bytes":
                    if (item.PhysicalPath is null || !item.IsDirectory) return null;
                    try
                    {
                        var drive = new DriveInfo(item.PhysicalPath);
                        long value = name.LocalName == "quota-available-bytes"
                            ? drive.AvailableFreeSpace
                            : drive.TotalSize - drive.TotalFreeSpace;
                        return new XElement(name, value.ToString(CultureInfo.InvariantCulture));
                    }
                    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
                    {
                        return null;
                    }
            }
        }
        else if (name.Namespace == Ms && name.LocalName == "Win32FileAttributes")
        {
            // Windows Explorer: 0x10 = directory, 0x20 = archive (an ordinary file).
            return new XElement(name, item.IsDirectory ? "00000010" : "00000020");
        }
        return null;
    }

    private static DateTime CreationTimeOf(VfsItem item)
    {
        if (item.PhysicalPath is not null)
        {
            try
            {
                var t = item.IsDirectory ? Directory.GetCreationTimeUtc(item.PhysicalPath) : File.GetCreationTimeUtc(item.PhysicalPath);
                if (t > DateTime.UnixEpoch) return t;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
        }
        return item.LastWriteTimeUtc;
    }

    private static string HrefOf(VfsItem item) => item.IsRoot ? "/" : UrlOf(item.VirtualPath) + (item.IsDirectory ? "/" : "");

    private static XElement PropStat(XElement prop, string status) =>
        new(Dav + "propstat", prop, new XElement(Dav + "status", "HTTP/1.1 " + status));

    // ---- PROPPATCH -----------------------------------------------------------------------------

    private async Task PropPatchAsync(HttpContext ctx, string path)
    {
        var item = _host.Vfs.Resolve(path) ?? throw new UploadException(404, string.Format(WebText.T("NotFoundText"), path));
        var body = await ReadXmlAsync(ctx);
        if (body?.Root is null || body.Root.Name != Dav + "propertyupdate") throw new UploadException(400, WebText.T("UploadBadRequest"));
        bool canChange = CanChange(item);

        var results = new XElement(Dav + "prop");
        var refused = new XElement(Dav + "prop");
        foreach (var op in body.Root.Elements())
        {
            foreach (var p in op.Element(Dav + "prop")?.Elements() ?? [])
            {
                if (!canChange)
                {
                    refused.Add(new XElement(p.Name));
                    continue;
                }
                if (op.Name == Dav + "set" && ParseTime(p) is { } time)
                {
                    if (p.Name == Ms + "Win32CreationTime")
                    {
                        if (item.IsDirectory) Directory.SetCreationTimeUtc(item.PhysicalPath!, time);
                        else File.SetCreationTimeUtc(item.PhysicalPath!, time);
                    }
                    else
                    {
                        if (item.IsDirectory) Directory.SetLastWriteTimeUtc(item.PhysicalPath!, time);
                        else File.SetLastWriteTimeUtc(item.PhysicalPath!, time);
                    }
                }
                // Other properties (Windows attributes and access time, properties of other programs) are not
                // stored, but accepted: refusing them makes Windows Explorer report every copy as failed.
                results.Add(new XElement(p.Name));
            }
        }

        var response = new XElement(Dav + "response", new XElement(Dav + "href", HrefOf(item)));
        if (results.HasElements) response.Add(PropStat(results, "200 OK"));
        if (refused.HasElements) response.Add(PropStat(refused, "403 Forbidden"));
        await WriteXmlAsync(ctx, StatusCodes.Status207MultiStatus,
            new XElement(Dav + "multistatus", new XAttribute(XNamespace.Xmlns + "D", Dav), response));
    }

    /// <summary>A modification or creation time from PROPPATCH, or null for other properties.</summary>
    private static DateTime? ParseTime(XElement p)
    {
        string value = p.Value.Trim();
        // rclone (vendor owncloud/nextcloud) sends <lastmodified xmlns="DAV:"> with Unix seconds.
        if (p.Name == Dav + "lastmodified" && long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out long unix))
            return DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime;
        if (p.Name == Dav + "lastmodified" || p.Name == Dav + "getlastmodified"
            || p.Name == Ms + "Win32LastModifiedTime" || p.Name == Ms + "Win32CreationTime")
        {
            if (DateTimeOffset.TryParse(value, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var t))
                return t.UtcDateTime;
        }
        return null;
    }

    // ---- PUT, MKCOL, DELETE ----------------------------------------------------------------------

    private async Task DavPutAsync(HttpContext ctx, string path, string client)
    {
        var (dir, name, target) = ResolveNewEntry(path);
        var existing = _host.Vfs.Resolve(path);
        if (existing is not null && (existing.IsDirectory || !CanChange(existing)))
            throw new UploadException(existing.IsDirectory ? 405 : 403, WebText.T("UploadNotHere"));
        if (existing is null && Exists(target)) throw new UploadException(403, WebText.T("UploadExists")); // hidden

        var bodySize = ctx.Features.Get<IHttpMaxRequestBodySizeFeature>();
        if (bodySize is { IsReadOnly: false }) bodySize.MaxRequestBodySize = null;

        DateTime? mtime = long.TryParse(ctx.Request.Headers["X-OC-Mtime"], NumberStyles.Integer, CultureInfo.InvariantCulture, out long unix)
            ? DateTimeOffset.FromUnixTimeSeconds(unix).UtcDateTime
            : null;

        await SaveAsync(ctx, dir, name, ctx.Request.Body, max: null, temp =>
        {
            if (mtime is not null) File.SetLastWriteTimeUtc(temp, mtime.Value);
            // A rename over the old file: readers see either the old or the new file, never a partial one.
            File.Move(temp, target, overwrite: true);
            Unhide(target);
            return name;
        }, client);

        if (mtime is not null) ctx.Response.Headers["X-OC-Mtime"] = "accepted";
        ctx.Response.StatusCode = existing is null ? StatusCodes.Status201Created : StatusCodes.Status204NoContent;
    }

    private async Task MkColAsync(HttpContext ctx, string path, string client)
    {
        if (_host.Vfs.Resolve(path) is not null) throw new UploadException(405, WebText.T("UploadExists"));
        var (_, _, target) = ResolveNewEntry(path);
        if (Exists(target)) throw new UploadException(405, WebText.T("UploadExists"));
        if (ctx.Request.ContentLength > 0 || ctx.Request.Headers.TransferEncoding.Count > 0)
        {
            await ctx.Request.Body.DrainAsync(ctx.RequestAborted);
            throw new UploadException(415, WebText.T("UploadBadRequest"));
        }

        Directory.CreateDirectory(target);
        _host.Write("WebDAV", LogLevel.Info, client, $"MKCOL {path}");
        ctx.Response.StatusCode = StatusCodes.Status201Created;
    }

    private void Delete(HttpContext ctx, string path, string client)
    {
        var item = _host.Vfs.Resolve(path) ?? throw new UploadException(404, string.Format(WebText.T("NotFoundText"), path));
        if (!CanChange(item)) throw new UploadException(403, WebText.T("UploadNotHere"));

        DeletePhysical(item.PhysicalPath!, item.IsDirectory);
        _host.Write("WebDAV", LogLevel.Info, client, $"DELETE {item.VirtualPath}");
        ctx.Response.StatusCode = StatusCodes.Status204NoContent;
    }

    private static void DeletePhysical(string path, bool isDirectory)
    {
        if (!isDirectory)
        {
            File.Delete(path);
            return;
        }
        // A symbolic link or junction is removed itself; what it points to is left alone.
        if ((File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0) Directory.Delete(path, recursive: false);
        else Directory.Delete(path, recursive: true);
    }

    // ---- COPY, MOVE --------------------------------------------------------------------------------

    private void CopyOrMove(HttpContext ctx, string path, string client, bool move)
    {
        var req = ctx.Request;
        var source = _host.Vfs.Resolve(path) ?? throw new UploadException(404, string.Format(WebText.T("NotFoundText"), path));
        if (move ? !CanChange(source) : source.PhysicalPath is null) throw new UploadException(403, WebText.T("UploadNotHere"));

        string destPath = DestinationPath(req);
        var (_, _, target) = ResolveNewEntry(destPath);
        string sourcePhysical = Path.GetFullPath(source.PhysicalPath!);
        target = Path.GetFullPath(target);

        var cmp = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        bool samePath = string.Equals(sourcePhysical.TrimEnd(Path.DirectorySeparatorChar), target, cmp);
        // A change of letter case only ("a.txt" → "A.txt") on a case-insensitive disk.
        bool caseRename = move && samePath && !string.Equals(sourcePhysical.TrimEnd(Path.DirectorySeparatorChar), target, StringComparison.Ordinal);
        if (samePath && !caseRename) throw new UploadException(403, WebText.T("UploadExists"));
        if (source.IsDirectory && target.StartsWith(sourcePhysical.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, cmp))
            throw new UploadException(403, WebText.T("UploadBadRequest"));

        bool replaced = false;
        if (!caseRename)
        {
            var existing = _host.Vfs.Resolve(destPath);
            if (existing is not null || Exists(target))
            {
                if (req.Headers["Overwrite"].ToString().Trim().Equals("F", StringComparison.OrdinalIgnoreCase))
                    throw new UploadException(412, WebText.T("UploadExists"));
                if (existing is null || !CanChange(existing)) throw new UploadException(403, WebText.T("UploadNotHere"));
                DeletePhysical(target, existing.IsDirectory);
                replaced = true;
            }
        }

        if (move)
        {
            MovePhysical(sourcePhysical, target, source.IsDirectory);
        }
        else if (source.IsDirectory)
        {
            bool shallow = req.Headers["Depth"].ToString().Trim() == "0";
            CopyDirectory(sourcePhysical, target, shallow ? 0 : 64);
        }
        else
        {
            File.Copy(sourcePhysical, target, overwrite: false);
        }

        _host.Write("WebDAV", LogLevel.Info, client, $"{(move ? "MOVE" : "COPY")} {source.VirtualPath} → {destPath}");
        ctx.Response.StatusCode = replaced ? StatusCodes.Status204NoContent : StatusCodes.Status201Created;
    }

    /// <summary>The path of the Destination header; it must point to this server.</summary>
    private static string DestinationPath(HttpRequest req)
    {
        string dest = req.Headers["Destination"].ToString().Trim();
        if (dest.Length == 0) throw new UploadException(400, WebText.T("UploadBadRequest"));
        string rawPath;
        if (Uri.TryCreate(dest, UriKind.Absolute, out var uri) && uri.Scheme is "http" or "https")
        {
            int port = req.Host.Port ?? (req.IsHttps ? 443 : 80);
            if (!string.Equals(uri.Host, req.Host.Host, StringComparison.OrdinalIgnoreCase) || uri.Port != port)
                throw new UploadException(502, WebText.T("UploadBadRequest"));
            rawPath = uri.AbsolutePath;
        }
        else if (dest.StartsWith('/'))
        {
            rawPath = dest;
        }
        else
        {
            throw new UploadException(400, WebText.T("UploadBadRequest"));
        }
        return Uri.UnescapeDataString(rawPath);
    }

    private static void MovePhysical(string source, string target, bool isDirectory)
    {
        if (!isDirectory)
        {
            File.Move(source, target, overwrite: false); // copies when the target is on another disk
            return;
        }
        try
        {
            Directory.Move(source, target);
        }
        catch (IOException) when (!Exists(target) && Exists(source))
        {
            // Another disk: copy, then remove the original.
            CopyDirectory(source, target, 64);
            Directory.Delete(source, recursive: true);
        }
    }

    private static void CopyDirectory(string source, string target, int depth)
    {
        Directory.CreateDirectory(target);
        if (depth <= 0) return;
        foreach (var entry in new DirectoryInfo(source).EnumerateFileSystemInfos())
        {
            string to = Path.Combine(target, entry.Name);
            if ((entry.Attributes & FileAttributes.Directory) == 0)
            {
                File.Copy(entry.FullName, to, overwrite: false);
            }
            else if ((entry.Attributes & FileAttributes.ReparsePoint) == 0)
            {
                // Links to folders are not followed: they could lead out of the share or into a loop.
                CopyDirectory(entry.FullName, to, depth - 1);
            }
        }
    }

    // ---- LOCK ------------------------------------------------------------------------------------------

    private async Task LockAsync(HttpContext ctx, string path)
    {
        var req = ctx.Request;
        var body = await ReadXmlAsync(ctx);
        string token;
        bool created = false;
        if (body?.Root is null)
        {
            // A refresh: the token comes back in the If header, as "(<opaquelocktoken:…>)".
            string ifHeader = req.Headers["If"].ToString();
            int start = ifHeader.IndexOf('<'), end = ifHeader.IndexOf('>', start + 1);
            if (start < 0 || end < 0) throw new UploadException(400, WebText.T("UploadBadRequest"));
            token = ifHeader[(start + 1)..end];
        }
        else
        {
            token = "opaquelocktoken:" + Guid.NewGuid().ToString("D");
            if (_host.Vfs.Resolve(path) is null)
            {
                // RFC 4918 9.10.4: locking a name that does not exist creates an empty file (Finder and Office do this).
                var (_, _, target) = ResolveNewEntry(path);
                if (Exists(target)) throw new UploadException(403, WebText.T("UploadExists"));
                await using (new FileStream(target, FileMode.CreateNew, FileAccess.Write)) { }
                created = true;
            }
        }

        string scope = body?.Root?.Element(Dav + "lockscope")?.Elements().FirstOrDefault()?.Name.LocalName ?? "exclusive";
        var owner = body?.Root?.Element(Dav + "owner");
        string depth = req.Headers["Depth"].ToString().Trim() == "0" ? "0" : "infinity";
        string href = _host.Vfs.Resolve(path) is { } locked ? HrefOf(locked) : UrlOf(path);

        var active = new XElement(Dav + "activelock",
            new XElement(Dav + "locktype", new XElement(Dav + "write")),
            new XElement(Dav + "lockscope", new XElement(Dav + (scope == "shared" ? "shared" : "exclusive"))),
            new XElement(Dav + "depth", depth),
            owner is null ? null : new XElement(owner),
            new XElement(Dav + "timeout", "Second-3600"),
            new XElement(Dav + "locktoken", new XElement(Dav + "href", token)),
            new XElement(Dav + "lockroot", new XElement(Dav + "href", href)));

        ctx.Response.Headers["Lock-Token"] = "<" + token + ">";
        await WriteXmlAsync(ctx, created ? StatusCodes.Status201Created : StatusCodes.Status200OK,
            new XElement(Dav + "prop", new XAttribute(XNamespace.Xmlns + "D", Dav), new XElement(Dav + "lockdiscovery", active)));
    }

    // ---- Helpers ------------------------------------------------------------------------------------------

    /// <summary>
    /// True for entries inside a shared folder on disk. The published entries themselves (shares, virtual
    /// folders, mapped files) are configured in the program and cannot be changed by clients.
    /// </summary>
    private bool CanChange(VfsItem item) => DavWritable(_host.Settings) && item is { PhysicalPath: not null, Node: null };

    /// <summary>
    /// For a path that is about to be created: the folder on disk it goes into, its name and its full path.
    /// The folder must exist (409 otherwise, as RFC 4918 asks) and be a folder on disk.
    /// </summary>
    private (VfsItem Dir, string Name, string Target) ResolveNewEntry(string path)
    {
        var segments = VirtualFileSystem.SplitPath(path);
        if (segments is null || segments.Count == 0) throw new UploadException(403, WebText.T("UploadNotHere"));
        string name = segments[^1];
        if (UploadNames.Sanitize(name) != name) throw new UploadException(400, WebText.T("UploadBadName"));

        string parentPath = VirtualFileSystem.JoinPath(segments.Take(segments.Count - 1));
        var dir = _host.Vfs.Resolve(parentPath) ?? throw new UploadException(409, string.Format(WebText.T("NotFoundText"), parentPath));
        if (dir is not { IsDirectory: true, PhysicalPath: not null }) throw new UploadException(403, WebText.T("UploadNotHere"));
        return (dir, name, Path.Combine(dir.PhysicalPath, name));
    }

    /// <summary>Reads a small XML request body; null when there is none. DTDs (and so XXE) are refused.</summary>
    private static async Task<XDocument?> ReadXmlAsync(HttpContext ctx)
    {
        var req = ctx.Request;
        if (req.ContentLength == 0) return null;
        if (req.ContentLength > MaxXmlBody) throw new UploadException(413, WebText.T("UploadBadRequest"));

        using var buffer = new MemoryStream();
        var chunk = new byte[16 * 1024];
        int n;
        while ((n = await req.Body.ReadAsync(chunk, ctx.RequestAborted)) > 0)
        {
            if (buffer.Length + n > MaxXmlBody) throw new UploadException(413, WebText.T("UploadBadRequest"));
            buffer.Write(chunk, 0, n);
        }
        if (buffer.Length == 0) return null;

        buffer.Position = 0;
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersInDocument = MaxXmlBody,
        };
        using var reader = XmlReader.Create(buffer, settings);
        return XDocument.Load(reader);
    }

    private static async Task WriteXmlAsync(HttpContext ctx, int status, XElement root)
    {
        using var ms = new MemoryStream();
        using (var writer = XmlWriter.Create(ms, new XmlWriterSettings { Encoding = new UTF8Encoding(false), Indent = false }))
        {
            new XDocument(new XDeclaration("1.0", "utf-8", null), root).Save(writer);
        }
        var res = ctx.Response;
        res.StatusCode = status;
        res.ContentType = "application/xml; charset=utf-8";
        res.ContentLength = ms.Length;
        await res.Body.WriteAsync(ms.GetBuffer().AsMemory(0, (int)ms.Length), ctx.RequestAborted);
    }
}
