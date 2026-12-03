using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Xml.Linq;
using LanMirror.Core.Models;

namespace LanMirror.Core.Tests;

public sealed class WebDavTests
{
    private static readonly XNamespace D = "DAV:";

    private static Task<TestServer> StartAsync(bool write = false, Action<ServerSettings>? configure = null) =>
        TestServer.StartAsync(s =>
        {
            s.FtpEnabled = false;
            s.WebDavEnabled = true;
            s.WebDavAllowWrite = write;
            configure?.Invoke(s);
        });

    // ---- Switched off / read-only ----------------------------------------------------------------

    [Fact]
    public async Task WebDav_is_off_by_default()
    {
        Assert.False(new ServerSettings().WebDavEnabled);
        Assert.False(new ServerSettings().WebDavAllowWrite);
        await using var server = await TestServer.StartAsync(s => s.FtpEnabled = false);
        using var http = server.CreateHttpClient();

        using var options = await http.SendAsync(new HttpRequestMessage(HttpMethod.Options, ""));
        using var propfind = await SendAsync(http, "PROPFIND", "pub/", depth: "1");

        Assert.False(options.Headers.Contains("DAV"));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, propfind.StatusCode);
    }

    [Fact]
    public async Task Options_tells_the_class_and_methods()
    {
        await using var readOnly = await StartAsync();
        await using var writable = await StartAsync(write: true);
        using var ro = readOnly.CreateHttpClient();
        using var rw = writable.CreateHttpClient();

        using var a = await ro.SendAsync(new HttpRequestMessage(HttpMethod.Options, "pub/"));
        using var b = await rw.SendAsync(new HttpRequestMessage(HttpMethod.Options, "pub/"));

        Assert.Equal("1", string.Join(",", a.Headers.GetValues("DAV")));
        Assert.Contains("PROPFIND", a.Content.Headers.Allow);
        Assert.DoesNotContain("DELETE", a.Content.Headers.Allow);
        Assert.Equal("1, 2", string.Join(",", b.Headers.GetValues("DAV")));
        Assert.Contains("MOVE", b.Content.Headers.Allow);
    }

    [Fact]
    public async Task Read_only_refuses_changes()
    {
        await using var server = await StartAsync();
        using var http = server.CreateHttpClient();

        foreach (var method in new[] { "MKCOL", "DELETE", "MOVE", "COPY", "LOCK", "PROPPATCH", "PUT" })
        {
            using var res = await SendAsync(http, method, "pub/hello.txt", headers: new() { ["Destination"] = "/pub/moved.txt" });
            Assert.Equal(HttpStatusCode.MethodNotAllowed, res.StatusCode);
        }
        Assert.True(File.Exists(Path.Combine(server.PubPath, "hello.txt")));
        Assert.False(File.Exists(Path.Combine(server.PubPath, "moved.txt")));
    }

    // ---- PROPFIND -------------------------------------------------------------------------------------

    [Fact]
    public async Task Propfind_lists_a_folder_like_rclone_asks()
    {
        await using var server = await StartAsync();
        using var http = server.CreateHttpClient();
        File.SetLastWriteTimeUtc(Path.Combine(server.PubPath, "hello.txt"), new DateTime(2024, 5, 6, 7, 8, 9, DateTimeKind.Utc));
        const string rcloneProps = """
            <?xml version="1.0"?>
            <d:propfind xmlns:d="DAV:">
             <d:prop>
              <d:displayname/>
              <d:getlastmodified/>
              <d:getcontentlength/>
              <d:resourcetype/>
             </d:prop>
            </d:propfind>
            """;

        using var res = await SendAsync(http, "PROPFIND", "pub/", rcloneProps, depth: "1");
        var responses = await ResponsesAsync(res);

        Assert.Equal(HttpStatusCode.MultiStatus, res.StatusCode);
        string[] expected = ["/pub/", "/pub/data.bin", "/pub/hello.txt", "/pub/sub/", "/pub/%D0%94%D0%BE%D0%BA%D1%83%D0%BC%D0%B5%D0%BD%D1%82%D1%8B/"];
        Assert.Equal(expected.Order(StringComparer.Ordinal), responses.Keys.Order(StringComparer.Ordinal));

        var hello = Ok(responses["/pub/hello.txt"]);
        Assert.Equal("hello.txt", hello.Element(D + "displayname")?.Value);
        Assert.Equal(TestServer.HelloContent.Length.ToString(), hello.Element(D + "getcontentlength")?.Value);
        Assert.Equal("Mon, 06 May 2024 07:08:09 GMT", hello.Element(D + "getlastmodified")?.Value);
        Assert.False(hello.Element(D + "resourcetype")!.HasElements);

        var sub = Ok(responses["/pub/sub/"]);
        Assert.NotNull(sub.Element(D + "resourcetype")?.Element(D + "collection"));
        // A folder has no length: that property is reported as missing, not as 0.
        Assert.Null(sub.Element(D + "getcontentlength"));
        Assert.Contains(responses["/pub/sub/"].Elements(D + "propstat"), p => p.Element(D + "status")!.Value.Contains("404")
            && p.Element(D + "prop")!.Element(D + "getcontentlength") is not null);
    }

    [Fact]
    public async Task Propfind_of_the_root_shows_the_published_tree()
    {
        await using var server = await StartAsync();
        using var http = server.CreateHttpClient();

        using var res = await SendAsync(http, "PROPFIND", "", depth: "1");
        var responses = await ResponsesAsync(res);

        Assert.Equal(["/", "/docs/", "/pub/"], responses.Keys.Order(StringComparer.Ordinal));
        Assert.Equal("TestMirror", Ok(responses["/"]).Element(D + "displayname")?.Value);
        Assert.DoesNotContain(responses.Keys, k => k.Contains("secret"));
    }

    [Fact]
    public async Task Propfind_depth_0_and_files()
    {
        await using var server = await StartAsync();
        using var http = server.CreateHttpClient();

        using var folder = await SendAsync(http, "PROPFIND", "pub/sub", depth: "0");
        using var file = await SendAsync(http, "PROPFIND", "docs/single.txt", depth: "1");

        Assert.Equal(["/pub/sub/"], (await ResponsesAsync(folder)).Keys);
        var single = Assert.Single(await ResponsesAsync(file));
        Assert.Equal("/docs/single.txt", single.Key);
        Assert.Equal("text/plain; charset=utf-8", Ok(single.Value).Element(D + "getcontenttype")?.Value);
        Assert.NotNull(Ok(single.Value).Element(D + "getetag"));
    }

    [Fact]
    public async Task Propfind_refuses_infinite_depth_missing_paths_and_dtds()
    {
        await using var server = await StartAsync();
        using var http = server.CreateHttpClient();
        const string xxe = """
            <?xml version="1.0"?>
            <!DOCTYPE d [<!ENTITY x SYSTEM "file:///etc/passwd">]>
            <d:propfind xmlns:d="DAV:"><d:prop><d:displayname>&x;</d:displayname></d:prop></d:propfind>
            """;

        using var infinity = await SendAsync(http, "PROPFIND", "pub/", depth: "infinity");
        using var missing = await SendAsync(http, "PROPFIND", "pub/missing/", depth: "1");
        using var dtd = await SendAsync(http, "PROPFIND", "pub/", xxe, depth: "0");
        using var outside = await SendAsync(http, "PROPFIND", "pub/../../", depth: "1");

        Assert.Equal(HttpStatusCode.Forbidden, infinity.StatusCode);
        Assert.Contains("propfind-finite-depth", await infinity.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, dtd.StatusCode);
        Assert.DoesNotContain("secret", await outside.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Propfind_asks_for_the_password()
    {
        await using var server = await StartAsync(configure: s =>
        {
            s.HttpRequireAuth = true;
            s.HttpPassword = "p";
        });
        using var http = server.CreateHttpClient();

        using var options = await http.SendAsync(new HttpRequestMessage(HttpMethod.Options, ""));
        using var res = await SendAsync(http, "PROPFIND", "pub/", depth: "1");

        Assert.Equal(HttpStatusCode.OK, options.StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, res.StatusCode);
        Assert.DoesNotContain("hello.txt", await res.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Quota_is_reported_when_asked()
    {
        await using var server = await StartAsync();
        using var http = server.CreateHttpClient();
        const string body = """<?xml version="1.0"?><D:propfind xmlns:D="DAV:"><D:prop><D:quota-available-bytes/><D:quota-used-bytes/></D:prop></D:propfind>""";

        using var res = await SendAsync(http, "PROPFIND", "pub/", body, depth: "0");

        var prop = Ok((await ResponsesAsync(res))["/pub/"]);
        Assert.True(long.Parse(prop.Element(D + "quota-available-bytes")!.Value) > 0);
    }

    // ---- PUT ------------------------------------------------------------------------------------------

    [Fact]
    public async Task Put_creates_then_replaces_and_keeps_the_rclone_mtime()
    {
        await using var server = await StartAsync(write: true);
        using var http = server.CreateHttpClient();
        string path = Path.Combine(server.PubPath, "sub", "файл.txt");

        using var created = await SendAsync(http, "PUT", "pub/sub/файл.txt", "first");
        using var replaced = await SendAsync(http, "PUT", "pub/sub/файл.txt", "second",
            headers: new() { ["X-OC-Mtime"] = "1700000000" });

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, replaced.StatusCode);
        Assert.Equal("accepted", string.Join("", replaced.Headers.GetValues("X-OC-Mtime")));
        Assert.Equal("second", File.ReadAllText(path));
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1700000000).UtcDateTime, File.GetLastWriteTimeUtc(path));
        Assert.Empty(Directory.GetFiles(server.PubPath, ".lanmirror-upload-*", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("pub/sub", HttpStatusCode.MethodNotAllowed)]       // a folder
    [InlineData("docs/single.txt", HttpStatusCode.Forbidden)]     // a published file
    [InlineData("docs/new.txt", HttpStatusCode.Forbidden)]        // a virtual folder
    [InlineData("new.txt", HttpStatusCode.Forbidden)]             // the root
    [InlineData("pub/missing/new.txt", HttpStatusCode.Conflict)]  // no parent folder
    public async Task Put_only_writes_inside_folders_on_disk(string target, HttpStatusCode expected)
    {
        await using var server = await StartAsync(write: true);
        using var http = server.CreateHttpClient();

        using var res = await SendAsync(http, "PUT", target, "x");

        Assert.Equal(expected, res.StatusCode);
        Assert.Equal("single file", File.ReadAllText(server.Temp.File("single.txt")));
        Assert.Empty(Directory.GetFiles(server.Temp.Path, "new.txt", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("/pub/../evil.txt")]
    [InlineData("/pub/..%5c..%5cevil.txt")]
    [InlineData("/pub/..%2f..%2fevil.txt")]
    public async Task Put_cannot_write_outside_the_shares(string target)
    {
        await using var server = await StartAsync(write: true);

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Settings.HttpPort);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes($"PUT {target} HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: 4\r\nConnection: close\r\n\r\nevil"));
        using var ms = new MemoryStream();
        await stream.CopyToAsync(ms);

        Assert.False(File.Exists(server.Temp.File("evil.txt")));
        foreach (var file in Directory.GetFiles(server.Temp.Path, "*evil*", SearchOption.AllDirectories))
            Assert.StartsWith(server.PubPath + Path.DirectorySeparatorChar, file);
    }

    // ---- MKCOL, DELETE ---------------------------------------------------------------------------------

    [Fact]
    public async Task Mkcol_creates_folders()
    {
        await using var server = await StartAsync(write: true);
        using var http = server.CreateHttpClient();

        using var created = await SendAsync(http, "MKCOL", "pub/Новая папка/");
        using var again = await SendAsync(http, "MKCOL", "pub/Новая папка/");
        using var noParent = await SendAsync(http, "MKCOL", "pub/a/b/");
        using var inVirtual = await SendAsync(http, "MKCOL", "docs/x/");

        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        Assert.True(Directory.Exists(Path.Combine(server.PubPath, "Новая папка")));
        Assert.Equal(HttpStatusCode.MethodNotAllowed, again.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, noParent.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, inVirtual.StatusCode);
    }

    [Fact]
    public async Task Delete_removes_files_and_folders_on_disk_only()
    {
        await using var server = await StartAsync(write: true);
        using var http = server.CreateHttpClient();

        using var file = await SendAsync(http, "DELETE", "pub/hello.txt");
        using var folder = await SendAsync(http, "DELETE", "pub/sub/");
        using var share = await SendAsync(http, "DELETE", "pub/");
        using var mapped = await SendAsync(http, "DELETE", "docs/single.txt");
        using var virtualFolder = await SendAsync(http, "DELETE", "docs/");
        using var missing = await SendAsync(http, "DELETE", "pub/missing.txt");

        Assert.Equal(HttpStatusCode.NoContent, file.StatusCode);
        Assert.False(File.Exists(Path.Combine(server.PubPath, "hello.txt")));
        Assert.Equal(HttpStatusCode.NoContent, folder.StatusCode);
        Assert.False(Directory.Exists(Path.Combine(server.PubPath, "sub")));
        Assert.Equal(HttpStatusCode.Forbidden, share.StatusCode);
        Assert.True(Directory.Exists(server.PubPath));
        Assert.Equal(HttpStatusCode.Forbidden, mapped.StatusCode);
        Assert.True(File.Exists(server.Temp.File("single.txt")));
        Assert.Equal(HttpStatusCode.Forbidden, virtualFolder.StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
    }

    // ---- MOVE, COPY ------------------------------------------------------------------------------------

    [Fact]
    public async Task Move_renames_and_respects_overwrite()
    {
        await using var server = await StartAsync(write: true);
        using var http = server.CreateHttpClient();
        string pub = server.PubPath;
        File.WriteAllText(Path.Combine(pub, "a.txt"), "a");
        File.WriteAllText(Path.Combine(pub, "b.txt"), "b");

        using var renamed = await SendAsync(http, "MOVE", "pub/a.txt", headers: new() { ["Destination"] = server.BaseUri + "pub/sub/%D0%B0.txt" });
        using var refused = await SendAsync(http, "MOVE", "pub/b.txt", headers: new() { ["Destination"] = "/pub/hello.txt", ["Overwrite"] = "F" });
        using var replaced = await SendAsync(http, "MOVE", "pub/b.txt", headers: new() { ["Destination"] = "/pub/hello.txt", ["Overwrite"] = "T" });
        using var folder = await SendAsync(http, "MOVE", "pub/sub/", headers: new() { ["Destination"] = $"/pub/{Uri.EscapeDataString("Документы")}/sub2/" });

        Assert.Equal(HttpStatusCode.Created, renamed.StatusCode);
        Assert.Equal(HttpStatusCode.PreconditionFailed, refused.StatusCode);
        Assert.Equal(HttpStatusCode.NoContent, replaced.StatusCode);
        Assert.Equal("b", File.ReadAllText(Path.Combine(pub, "hello.txt")));
        Assert.False(File.Exists(Path.Combine(pub, "b.txt")));
        Assert.Equal(HttpStatusCode.Created, folder.StatusCode);
        Assert.Equal("a", File.ReadAllText(Path.Combine(pub, "Документы", "sub2", "а.txt")));
        Assert.Equal("nested", File.ReadAllText(Path.Combine(pub, "Документы", "sub2", "nested.txt")));
        Assert.False(Directory.Exists(Path.Combine(pub, "sub")));
    }

    [Theory]
    [InlineData("pub/", "/pub2/")]                           // a share
    [InlineData("docs/single.txt", "/pub/single.txt")]      // a published file
    [InlineData("pub/hello.txt", "/docs/hello.txt")]        // into a virtual folder
    [InlineData("pub/hello.txt", "/pub/../../evil.txt")]    // out of the shares
    [InlineData("pub/hello.txt", "/pub/..%2f..%2fevil.txt")]
    [InlineData("pub/sub/", "/pub/sub/inside/")]            // into itself
    public async Task Move_refuses_what_it_must_not_touch(string source, string destination)
    {
        await using var server = await StartAsync(write: true);
        using var http = server.CreateHttpClient();

        using var res = await SendAsync(http, "MOVE", source, headers: new() { ["Destination"] = destination });

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.True(File.Exists(Path.Combine(server.PubPath, "hello.txt")));
        Assert.True(File.Exists(server.Temp.File("single.txt")));
        Assert.True(Directory.Exists(Path.Combine(server.PubPath, "sub")));
        Assert.False(File.Exists(server.Temp.File("evil.txt")));
    }

    [Fact]
    public async Task Move_to_another_server_is_refused()
    {
        await using var server = await StartAsync(write: true);
        using var http = server.CreateHttpClient();

        using var res = await SendAsync(http, "MOVE", "pub/hello.txt", headers: new() { ["Destination"] = "http://example.com/pub/x.txt" });

        Assert.Equal(HttpStatusCode.BadGateway, res.StatusCode);
    }

    [Fact]
    public async Task Copy_copies_files_and_folders_and_reads_published_files()
    {
        await using var server = await StartAsync(write: true);
        using var http = server.CreateHttpClient();
        string pub = server.PubPath;

        using var folder = await SendAsync(http, "COPY", "pub/sub/", headers: new() { ["Destination"] = "/pub/copy/" });
        using var shallow = await SendAsync(http, "COPY", "pub/sub/", headers: new() { ["Destination"] = "/pub/empty/", ["Depth"] = "0" });
        using var mapped = await SendAsync(http, "COPY", "docs/single.txt", headers: new() { ["Destination"] = "/pub/single-copy.txt" });

        Assert.Equal(HttpStatusCode.Created, folder.StatusCode);
        Assert.Equal("nested", File.ReadAllText(Path.Combine(pub, "copy", "nested.txt")));
        Assert.True(File.Exists(Path.Combine(pub, "sub", "nested.txt")));
        Assert.Equal(HttpStatusCode.Created, shallow.StatusCode);
        Assert.Empty(Directory.GetFileSystemEntries(Path.Combine(pub, "empty")));
        Assert.Equal(HttpStatusCode.Created, mapped.StatusCode);
        Assert.Equal("single file", File.ReadAllText(Path.Combine(pub, "single-copy.txt")));
    }

    // ---- PROPPATCH, LOCK ---------------------------------------------------------------------------------

    [Theory]
    [InlineData("""<lastmodified xmlns="DAV:">1600000000</lastmodified>""")]
    [InlineData("""<D:getlastmodified>Sun, 13 Sep 2020 12:26:40 GMT</D:getlastmodified>""")]
    [InlineData("""<Z:Win32LastModifiedTime xmlns:Z="urn:schemas-microsoft-com:">Sun, 13 Sep 2020 12:26:40 GMT</Z:Win32LastModifiedTime>""")]
    public async Task Proppatch_sets_the_modification_time(string property)
    {
        await using var server = await StartAsync(write: true);
        using var http = server.CreateHttpClient();
        string body = $"""<?xml version="1.0"?><D:propertyupdate xmlns:D="DAV:"><D:set><D:prop>{property}</D:prop></D:set></D:propertyupdate>""";

        using var res = await SendAsync(http, "PROPPATCH", "pub/hello.txt", body);

        Assert.Equal(HttpStatusCode.MultiStatus, res.StatusCode);
        Assert.Contains("200 OK", await res.Content.ReadAsStringAsync());
        Assert.Equal(DateTimeOffset.FromUnixTimeSeconds(1600000000).UtcDateTime, File.GetLastWriteTimeUtc(Path.Combine(server.PubPath, "hello.txt")));
    }

    [Fact]
    public async Task Lock_creates_an_empty_file_and_unlock_succeeds()
    {
        await using var server = await StartAsync(write: true);
        using var http = server.CreateHttpClient();
        const string body = """
            <?xml version="1.0" encoding="utf-8"?>
            <D:lockinfo xmlns:D="DAV:"><D:lockscope><D:exclusive/></D:lockscope><D:locktype><D:write/></D:locktype>
            <D:owner><D:href>me</D:href></D:owner></D:lockinfo>
            """;

        using var locked = await SendAsync(http, "LOCK", "pub/new.docx", body, headers: new() { ["Timeout"] = "Second-600" });
        string token = string.Join("", locked.Headers.GetValues("Lock-Token"));
        using var refreshed = await SendAsync(http, "LOCK", "pub/new.docx", headers: new() { ["If"] = $"({token})" });
        using var unlocked = await SendAsync(http, "UNLOCK", "pub/new.docx", headers: new() { ["Lock-Token"] = token });

        Assert.Equal(HttpStatusCode.Created, locked.StatusCode);
        Assert.StartsWith("<opaquelocktoken:", token);
        Assert.Contains("activelock", await locked.Content.ReadAsStringAsync());
        Assert.Equal(0, new FileInfo(Path.Combine(server.PubPath, "new.docx")).Length);
        Assert.Equal(HttpStatusCode.OK, refreshed.StatusCode);
        Assert.Contains(token.Trim('<', '>'), await refreshed.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.NoContent, unlocked.StatusCode);
    }

    // ---- Protection ----------------------------------------------------------------------------------------

    [Fact]
    public async Task Changes_from_other_sites_are_refused()
    {
        await using var server = await StartAsync(write: true);
        using var http = server.CreateHttpClient();

        using var res = await SendAsync(http, "DELETE", "pub/hello.txt", headers: new() { ["Origin"] = "http://evil.example" });

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.True(File.Exists(Path.Combine(server.PubPath, "hello.txt")));
    }

    [Fact]
    public async Task Password_protects_changes()
    {
        await using var server = await StartAsync(write: true, s =>
        {
            s.HttpRequireAuth = true;
            s.HttpUser = "u";
            s.HttpPassword = "p";
        });
        using var http = server.CreateHttpClient();

        using var anonymous = await SendAsync(http, "DELETE", "pub/hello.txt");
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String("u:p"u8.ToArray()));
        using var authorized = await SendAsync(http, "DELETE", "pub/data.bin");

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.True(File.Exists(Path.Combine(server.PubPath, "hello.txt")));
        Assert.Equal(HttpStatusCode.NoContent, authorized.StatusCode);
    }

    [Fact]
    public async Task Upload_put_still_never_overwrites_when_webdav_is_read_only()
    {
        await using var server = await StartAsync(configure: s => s.HttpAllowUpload = true);
        using var http = server.CreateHttpClient();

        using var res = await SendAsync(http, "PUT", "pub/hello.txt", "replaced");

        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        Assert.Equal(TestServer.HelloContent, File.ReadAllText(Path.Combine(server.PubPath, "hello.txt")));
    }

    // ---- Helpers --------------------------------------------------------------------------------------------

    private static Task<HttpResponseMessage> SendAsync(HttpClient http, string method, string url, string? body = null,
        string? depth = null, Dictionary<string, string>? headers = null)
    {
        var req = new HttpRequestMessage(new HttpMethod(method), url);
        if (body is not null) req.Content = new StringContent(body, Encoding.UTF8, "application/xml");
        if (depth is not null) req.Headers.TryAddWithoutValidation("Depth", depth);
        foreach (var (k, v) in headers ?? []) req.Headers.TryAddWithoutValidation(k, v);
        return http.SendAsync(req);
    }

    /// <summary>The responses of a multistatus, by href.</summary>
    private static async Task<Dictionary<string, XElement>> ResponsesAsync(HttpResponseMessage res)
    {
        Assert.Equal(HttpStatusCode.MultiStatus, res.StatusCode);
        var doc = XDocument.Parse(await res.Content.ReadAsStringAsync());
        return doc.Root!.Elements(D + "response").ToDictionary(r => r.Element(D + "href")!.Value, r => r);
    }

    /// <summary>The properties reported with status 200.</summary>
    private static XElement Ok(XElement response) =>
        response.Elements(D + "propstat").Single(p => p.Element(D + "status")!.Value.Contains("200")).Element(D + "prop")!;
}
