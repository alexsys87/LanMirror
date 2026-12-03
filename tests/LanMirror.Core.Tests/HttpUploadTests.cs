using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LanMirror.Core.Http;
using LanMirror.Core.Models;

namespace LanMirror.Core.Tests;

public sealed class HttpUploadTests
{
    private static Task<TestServer> StartAsync(Action<ServerSettings>? configure = null) =>
        TestServer.StartAsync(s =>
        {
            s.FtpEnabled = false;
            s.HttpAllowUpload = true;
            configure?.Invoke(s);
        });

    // ---- Switched off ---------------------------------------------------------------

    [Fact]
    public async Task Upload_is_off_by_default()
    {
        Assert.False(new ServerSettings().HttpAllowUpload);
        await using var server = await TestServer.StartAsync(s => s.FtpEnabled = false);
        using var http = server.CreateHttpClient();

        using var post = await http.PostAsync("pub/", Multipart(("new.txt", "x"u8.ToArray())));
        using var put = await http.PutAsync("pub/new.txt", new StringContent("x"));

        Assert.Equal(HttpStatusCode.MethodNotAllowed, post.StatusCode);
        Assert.Equal(HttpStatusCode.MethodNotAllowed, put.StatusCode);
        Assert.False(File.Exists(Path.Combine(server.PubPath, "new.txt")));
        Assert.DoesNotContain("id=\"u\"", await http.GetStringAsync("pub/"));
    }

    // ---- POST (form of the listing page) -------------------------------------------------

    [Fact]
    public async Task Form_upload_saves_all_files_and_answers_json()
    {
        await using var server = await StartAsync();
        using var http = server.CreateHttpClient();
        var big = Enumerable.Range(0, 300_000).Select(i => (byte)(i % 251)).ToArray();

        using var res = await PostJsonAsync(http, "pub/sub/", Multipart(("photo.jpg", big), ("заметка.txt", "привет"u8.ToArray())));

        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        Assert.Equal(big, File.ReadAllBytes(Path.Combine(server.PubPath, "sub", "photo.jpg")));
        Assert.Equal("привет", File.ReadAllText(Path.Combine(server.PubPath, "sub", "заметка.txt")));

        using var doc = JsonDocument.Parse(await res.Content.ReadAsStringAsync());
        var files = doc.RootElement.GetProperty("files").EnumerateArray().ToList();
        Assert.Equal(["photo.jpg", "заметка.txt"], files.Select(f => f.GetProperty("name").GetString()));
        Assert.Equal(big.Length, files[0].GetProperty("size").GetInt64());
        Assert.Equal("/pub/sub/%D0%B7%D0%B0%D0%BC%D0%B5%D1%82%D0%BA%D0%B0.txt", files[1].GetProperty("url").GetString());

        // The new files are served right away, and no temporary file is left behind.
        Assert.Equal("привет", await http.GetStringAsync("pub/sub/заметка.txt"));
        AssertNoTemporaryFiles(server);
    }

    [Fact]
    public async Task Names_encoded_by_dotnet_clients_are_decoded()
    {
        await using var server = await StartAsync();
        using var http = server.CreateHttpClient();
        using var form = new MultipartFormDataContent { { new ByteArrayContent("x"u8.ToArray()), "file", "Отчёт за год.txt" } };

        using var res = await PostJsonAsync(http, "pub/", form);

        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        Assert.True(File.Exists(Path.Combine(server.PubPath, "Отчёт за год.txt")));
    }

    [Fact]
    public async Task Taken_names_get_a_number_and_nothing_is_overwritten()
    {
        await using var server = await StartAsync();
        using var http = server.CreateHttpClient();

        using var first = await PostJsonAsync(http, "pub/", Multipart(("hello.txt", "new 1"u8.ToArray())));
        using var second = await PostJsonAsync(http, "pub/", Multipart(("HELLO.txt", "new 2"u8.ToArray())));
        // "sub" is a folder: a file cannot take its name either.
        using var third = await PostJsonAsync(http, "pub/", Multipart(("sub", "new 3"u8.ToArray())));

        Assert.Equal(HttpStatusCode.Created, first.StatusCode);
        Assert.Equal(TestServer.HelloContent, File.ReadAllText(Path.Combine(server.PubPath, "hello.txt")));
        Assert.Equal("new 1", File.ReadAllText(Path.Combine(server.PubPath, "hello (2).txt")));
        Assert.Equal("new 2", File.ReadAllText(Path.Combine(server.PubPath, "HELLO (3).txt")));
        Assert.Equal("new 3", File.ReadAllText(Path.Combine(server.PubPath, "sub (2)")));
        Assert.Contains("\"hello (2).txt\"", await first.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Plain_form_post_redirects_back_to_the_folder()
    {
        await using var server = await StartAsync();
        using var http = server.CreateHttpClient();

        using var res = await http.PostAsync("pub/Документы/", Multipart(("a.txt", "a"u8.ToArray())));

        Assert.Equal(HttpStatusCode.SeeOther, res.StatusCode);
        Assert.Equal("/pub/%D0%94%D0%BE%D0%BA%D1%83%D0%BC%D0%B5%D0%BD%D1%82%D1%8B/", res.Headers.Location?.OriginalString);
        Assert.True(File.Exists(Path.Combine(server.PubPath, "Документы", "a.txt")));
    }

    [Theory]
    [InlineData("../../secret.txt", "secret.txt")]
    [InlineData(@"..\..\secret.txt", "secret.txt")]
    [InlineData(@"C:\Users\me\Pictures\photo.jpg", "photo.jpg")]
    [InlineData("/etc/passwd", "passwd")]
    public async Task Paths_in_file_names_are_dropped(string sent, string saved)
    {
        await using var server = await StartAsync();
        using var http = server.CreateHttpClient();

        using var res = await PostJsonAsync(http, "pub/", Multipart((sent, "uploaded"u8.ToArray())));

        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        Assert.Equal("uploaded", File.ReadAllText(Path.Combine(server.PubPath, saved)));
        Assert.Equal(TestServer.SecretContent, File.ReadAllText(server.Temp.File("secret.txt")));
    }

    [Fact]
    public async Task Request_without_files_is_rejected()
    {
        await using var server = await StartAsync();
        using var http = server.CreateHttpClient();

        using var empty = await PostJsonAsync(http, "pub/", Multipart());
        using var notMultipart = await PostJsonAsync(http, "pub/", new StringContent("file=x", Encoding.UTF8, "application/x-www-form-urlencoded"));

        Assert.Equal(HttpStatusCode.BadRequest, empty.StatusCode);
        Assert.Contains("error", await empty.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.UnsupportedMediaType, notMultipart.StatusCode);
    }

    // ---- PUT (curl -T) ----------------------------------------------------------------------

    [Fact]
    public async Task Put_creates_a_new_file()
    {
        await using var server = await StartAsync();
        using var http = server.CreateHttpClient();

        using var res = await http.PutAsync("pub/sub/новый.bin", new ByteArrayContent(server.Data));

        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        Assert.Equal("/pub/sub/%D0%BD%D0%BE%D0%B2%D1%8B%D0%B9.bin", res.Headers.Location?.OriginalString);
        Assert.Equal(server.Data, File.ReadAllBytes(Path.Combine(server.PubPath, "sub", "новый.bin")));
    }

    [Theory]
    [InlineData("pub/hello.txt")]
    [InlineData("pub/sub")]
    public async Task Put_never_replaces_an_existing_entry(string target)
    {
        await using var server = await StartAsync();
        using var http = server.CreateHttpClient();

        using var res = await http.PutAsync(target, new StringContent("replaced"));

        Assert.Equal(HttpStatusCode.Conflict, res.StatusCode);
        Assert.Equal(TestServer.HelloContent, File.ReadAllText(Path.Combine(server.PubPath, "hello.txt")));
        Assert.True(Directory.Exists(Path.Combine(server.PubPath, "sub")));
        AssertNoTemporaryFiles(server);
    }

    [Theory]
    [InlineData("pub/con.txt")]
    [InlineData("pub/name.")]
    public async Task Put_with_unsafe_name_is_rejected(string target)
    {
        await using var server = await StartAsync();
        using var http = server.CreateHttpClient();

        using var res = await http.PutAsync(target, new StringContent("x"));

        Assert.Equal(HttpStatusCode.BadRequest, res.StatusCode);
    }

    // ---- Where uploads may go ----------------------------------------------------------------

    [Theory]
    [InlineData("", HttpStatusCode.Forbidden)]          // the virtual root
    [InlineData("docs/", HttpStatusCode.Forbidden)]     // a virtual folder
    [InlineData("pub/hello.txt/", HttpStatusCode.Forbidden)]
    [InlineData("pub/missing/", HttpStatusCode.NotFound)]
    public async Task Only_folders_on_disk_accept_uploads(string target, HttpStatusCode expected)
    {
        await using var server = await StartAsync();
        using var http = server.CreateHttpClient();

        using var res = await PostJsonAsync(http, target, Multipart(("x.txt", "x"u8.ToArray())));

        Assert.Equal(expected, res.StatusCode);
        Assert.Empty(Directory.GetFiles(server.Temp.Path, "x.txt", SearchOption.AllDirectories));
    }

    [Theory]
    [InlineData("/pub/../evil.txt")]
    [InlineData("/pub/sub/../../evil.txt")]
    [InlineData("/docs/single.txt/../../evil.txt")]
    [InlineData("/pub/..%2f..%2fevil.txt")]
    [InlineData("/pub/..%5c..%5cevil.txt")]
    public async Task Put_cannot_write_outside_the_shares(string target)
    {
        await using var server = await StartAsync();

        int status = await RawPutAsync(server, target, "evil");

        Assert.True(status is 400 or 403 or 404 or 201, $"{target} → {status}");
        Assert.False(File.Exists(server.Temp.File("evil.txt")), $"{target} wrote outside of the share");
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(server.Temp.Path)!, "evil.txt")));
        // Whatever was created must be inside the shared folder.
        foreach (var file in Directory.GetFiles(server.Temp.Path, "*evil*", SearchOption.AllDirectories))
            Assert.StartsWith(server.PubPath + Path.DirectorySeparatorChar, file);
    }

    // ---- Limits and protection ---------------------------------------------------------------------

    [Fact]
    public async Task Files_over_the_size_limit_are_refused()
    {
        await using var server = await StartAsync(s => s.HttpMaxUploadMB = 1);
        using var http = server.CreateHttpClient();
        var tooBig = new byte[1024 * 1024 + 1];

        using var post = await PostJsonAsync(http, "pub/", Multipart(("ok.bin", new byte[1024 * 1024]), ("big.bin", tooBig)));
        using var put = await http.PutAsync("pub/big2.bin", new ByteArrayContent(tooBig));

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, post.StatusCode);
        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, put.StatusCode);
        Assert.True(File.Exists(Path.Combine(server.PubPath, "ok.bin")), "A file within the limit is kept.");
        Assert.False(File.Exists(Path.Combine(server.PubPath, "big.bin")));
        Assert.False(File.Exists(Path.Combine(server.PubPath, "big2.bin")));
        AssertNoTemporaryFiles(server);
    }

    [Fact]
    public async Task Uploads_larger_than_kestrels_default_body_limit_work()
    {
        await using var server = await StartAsync();
        using var http = server.CreateHttpClient();
        var data = new byte[32 * 1024 * 1024];
        new Random(1).NextBytes(data);

        using var res = await http.PutAsync("pub/large.bin", new ByteArrayContent(data));

        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
        Assert.Equal(data.Length, new FileInfo(Path.Combine(server.PubPath, "large.bin")).Length);
    }

    [Theory]
    [InlineData("Origin", "http://evil.example")]
    [InlineData("Origin", "null")]
    [InlineData("Sec-Fetch-Site", "cross-site")]
    [InlineData("Sec-Fetch-Site", "same-site")]
    public async Task Uploads_from_other_sites_are_refused(string header, string value)
    {
        await using var server = await StartAsync();
        using var http = server.CreateHttpClient();
        using var req = new HttpRequestMessage(HttpMethod.Post, "pub/") { Content = Multipart(("csrf.txt", "x"u8.ToArray())) };
        req.Headers.TryAddWithoutValidation(header, value);

        using var res = await http.SendAsync(req);

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
        Assert.False(File.Exists(Path.Combine(server.PubPath, "csrf.txt")));
    }

    [Fact]
    public async Task Uploads_from_the_servers_own_page_are_accepted()
    {
        await using var server = await StartAsync();
        using var http = server.CreateHttpClient();
        using var req = new HttpRequestMessage(HttpMethod.Post, "pub/") { Content = Multipart(("same.txt", "x"u8.ToArray())) };
        req.Headers.TryAddWithoutValidation("Origin", $"http://127.0.0.1:{server.Settings.HttpPort}");
        req.Headers.TryAddWithoutValidation("Sec-Fetch-Site", "same-origin");
        req.Headers.Accept.ParseAdd("application/json");

        using var res = await http.SendAsync(req);

        Assert.Equal(HttpStatusCode.Created, res.StatusCode);
    }

    [Fact]
    public async Task Password_protects_uploads_too()
    {
        await using var server = await StartAsync(s =>
        {
            s.HttpRequireAuth = true;
            s.HttpUser = "u";
            s.HttpPassword = "p";
        });
        using var http = server.CreateHttpClient();

        using var anonymous = await http.PutAsync("pub/a.txt", new StringContent("x"));
        http.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String("u:p"u8.ToArray()));
        using var authorized = await http.PutAsync("pub/b.txt", new StringContent("x"));

        Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
        Assert.False(File.Exists(Path.Combine(server.PubPath, "a.txt")));
        Assert.Equal(HttpStatusCode.Created, authorized.StatusCode);
    }

    [Fact]
    public async Task Aborted_upload_leaves_no_file()
    {
        await using var server = await StartAsync();
        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, server.Settings.HttpPort);
            var stream = client.GetStream();
            await stream.WriteAsync(Encoding.ASCII.GetBytes(
                "PUT /pub/partial.bin HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: 10000000\r\n\r\n"));
            await stream.WriteAsync(new byte[200_000]);
            await stream.FlushAsync();
            await WaitUntilAsync(() => Directory.GetFiles(server.PubPath, HttpFileServer.UploadTempPrefix + "*").Length > 0);
        }

        await WaitUntilAsync(() => Directory.GetFiles(server.PubPath, HttpFileServer.UploadTempPrefix + "*").Length == 0);
        Assert.False(File.Exists(Path.Combine(server.PubPath, "partial.bin")));
    }

    [Fact]
    public async Task Upload_in_progress_is_hidden_from_the_listing()
    {
        await using var server = await StartAsync();
        using var http = server.CreateHttpClient();
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Settings.HttpPort);
        var stream = client.GetStream();
        await stream.WriteAsync(Encoding.ASCII.GetBytes("PUT /pub/slow.bin HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: 1000\r\n\r\n"));
        await stream.WriteAsync(new byte[100]);
        await stream.FlushAsync();
        await WaitUntilAsync(() => Directory.GetFiles(server.PubPath, HttpFileServer.UploadTempPrefix + "*").Length > 0);

        string listing = await http.GetStringAsync("pub/?format=json");

        Assert.DoesNotContain(HttpFileServer.UploadTempPrefix, listing);
        Assert.DoesNotContain("slow.bin", listing);
    }

    // ---- Listing page --------------------------------------------------------------------------

    [Fact]
    public async Task Listing_shows_the_upload_form_only_for_folders_on_disk()
    {
        await using var server = await StartAsync(s => s.HttpMaxUploadMB = 5);
        using var http = server.CreateHttpClient();

        string pub = await http.GetStringAsync("pub/sub/");
        string root = await http.GetStringAsync("");
        string docs = await http.GetStringAsync("docs/");

        Assert.Contains("<form class=\"up\" id=\"u\" method=\"post\" enctype=\"multipart/form-data\" data-max=\"5242880\">", pub);
        Assert.Contains("type=\"file\" name=\"file\" multiple", pub);
        Assert.DoesNotContain("id=\"u\"", root);
        Assert.DoesNotContain("id=\"u\"", docs);
    }

    [Fact]
    public async Task Listing_script_strings_cannot_break_out_of_the_script()
    {
        await using var server = await StartAsync();
        using var http = server.CreateHttpClient();

        string html = await http.GetStringAsync("pub/");
        int start = html.IndexOf("<script>var T=", StringComparison.Ordinal);
        Assert.True(start >= 0);
        start += "<script>var T=".Length;
        int end = html.IndexOf(";(function", start, StringComparison.Ordinal);
        string texts = html[start..end];

        Assert.DoesNotContain("<", texts);
        Assert.DoesNotContain(">", texts);
        using var doc = JsonDocument.Parse(texts);
        Assert.False(string.IsNullOrEmpty(doc.RootElement.GetProperty("failed").GetString()));
    }

    // ---- File names ------------------------------------------------------------------------------

    [Theory]
    [InlineData("photo.jpg", "photo.jpg")]
    [InlineData("отчёт 2026.pdf", "отчёт 2026.pdf")]
    [InlineData(@"C:\fakepath\photo.jpg", "photo.jpg")]
    [InlineData("dir/sub/file.txt", "file.txt")]
    [InlineData("a:b*c?.txt", "a_b_c_.txt")]
    [InlineData("name. . ", "name")]
    [InlineData("con", "_con")]
    [InlineData("CON.txt", "_CON.txt")]
    [InlineData("com1.tar.gz", "_com1.tar.gz")]
    [InlineData("console.txt", "console.txt")]
    [InlineData(".hidden", ".hidden")]
    [InlineData("..", null)]
    [InlineData("...", null)]
    [InlineData("dir/", null)]
    [InlineData("   ", null)]
    [InlineData("", null)]
    public void Upload_names_are_made_safe(string sent, string? expected)
    {
        Assert.Equal(expected, UploadNames.Sanitize(sent));
    }

    [Fact]
    public void Long_names_are_shortened_keeping_the_extension()
    {
        string name = UploadNames.Sanitize(new string('я', 300) + ".txt")!;

        Assert.Equal(200, name.Length);
        Assert.EndsWith("я.txt", name);
    }

    // ---- Helpers --------------------------------------------------------------------------------

    /// <summary>A multipart body as browsers send it: file names in raw UTF-8, plus a text field.</summary>
    private static ByteArrayContent Multipart(params (string Name, byte[] Data)[] files)
    {
        string boundary = "----LanMirrorTest" + Guid.NewGuid().ToString("N");
        using var ms = new MemoryStream();
        void Write(string s) => ms.Write(Encoding.UTF8.GetBytes(s));
        Write($"--{boundary}\r\nContent-Disposition: form-data; name=\"note\"\r\n\r\nnot a file\r\n");
        foreach (var (name, data) in files)
        {
            Write($"--{boundary}\r\nContent-Disposition: form-data; name=\"file\"; filename=\"{name.Replace("\"", "%22")}\"\r\n");
            Write("Content-Type: application/octet-stream\r\n\r\n");
            ms.Write(data);
            Write("\r\n");
        }
        Write($"--{boundary}--\r\n");
        var content = new ByteArrayContent(ms.ToArray());
        content.Headers.ContentType = MediaTypeHeaderValue.Parse($"multipart/form-data; boundary={boundary}");
        return content;
    }

    private static Task<HttpResponseMessage> PostJsonAsync(HttpClient http, string url, HttpContent content)
    {
        var req = new HttpRequestMessage(HttpMethod.Post, url) { Content = content };
        req.Headers.Accept.ParseAdd("application/json");
        return http.SendAsync(req);
    }

    private static async Task<int> RawPutAsync(TestServer server, string target, string body)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Settings.HttpPort);
        var stream = client.GetStream();
        byte[] data = Encoding.UTF8.GetBytes(body);
        await stream.WriteAsync(Encoding.ASCII.GetBytes(
            $"PUT {target} HTTP/1.1\r\nHost: 127.0.0.1\r\nContent-Length: {data.Length}\r\nConnection: close\r\n\r\n"));
        await stream.WriteAsync(data);

        using var ms = new MemoryStream();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await stream.CopyToAsync(ms, cts.Token);
        return int.Parse(Encoding.ASCII.GetString(ms.ToArray()).Split(' ', 3)[1]);
    }

    private static void AssertNoTemporaryFiles(TestServer server) =>
        Assert.Empty(Directory.GetFiles(server.PubPath, HttpFileServer.UploadTempPrefix + "*", SearchOption.AllDirectories));

    private static async Task WaitUntilAsync(Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!condition())
        {
            Assert.True(DateTime.UtcNow < until, "Timed out waiting for the condition.");
            await Task.Delay(50);
        }
    }
}
