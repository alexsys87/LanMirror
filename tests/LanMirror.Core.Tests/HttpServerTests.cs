using System.IO.Compression;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using LanMirror.Core.Http;
using LanMirror.Core.Models;

namespace LanMirror.Core.Tests;

public sealed class HttpServerTests : IAsyncLifetime
{
    private TestServer _server = null!;
    private HttpClient _http = null!;

    public async Task InitializeAsync()
    {
        _server = await TestServer.StartAsync(s => s.FtpEnabled = false);
        _http = _server.CreateHttpClient();
    }

    public async Task DisposeAsync()
    {
        _http.Dispose();
        await _server.DisposeAsync();
    }

    // ---- Files and listing ----------------------------------------------------

    [Fact]
    public async Task Serves_file_with_ranges_advertised()
    {
        using var res = await _http.GetAsync("pub/hello.txt");

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(TestServer.HelloContent, await res.Content.ReadAsStringAsync());
        Assert.Equal("bytes", Assert.Single(res.Headers.AcceptRanges));
        Assert.NotNull(res.Headers.ETag);
        Assert.StartsWith("text/plain", res.Content.Headers.ContentType?.ToString());
    }

    [Fact]
    public async Task Serves_file_from_virtual_folder_and_unicode_names()
    {
        Assert.Equal("single file", await _http.GetStringAsync("docs/single.txt"));
        Assert.Equal("отчёт", await _http.GetStringAsync("pub/Документы/отчёт.txt"));
    }

    [Fact]
    public async Task Directory_without_slash_redirects()
    {
        using var res = await _http.GetAsync("pub/sub");

        Assert.Equal(HttpStatusCode.MovedPermanently, res.StatusCode);
        Assert.Equal("/pub/sub/", res.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task Json_listing_contains_entries()
    {
        using var doc = JsonDocument.Parse(await _http.GetStringAsync("pub/?format=json"));

        var entries = doc.RootElement.EnumerateArray()
            .ToDictionary(e => e.GetProperty("name").GetString()!, e => e.GetProperty("type").GetString());
        Assert.Equal("file", entries["hello.txt"]);
        Assert.Equal("directory", entries["sub"]);
        Assert.Equal("directory", entries["Документы"]);
        Assert.Equal(_server.Data.Length, doc.RootElement.EnumerateArray().Single(e => e.GetProperty("name").GetString() == "data.bin").GetProperty("size").GetInt64());
    }

    [Fact]
    public async Task Html_listing_of_root_shows_shares_only()
    {
        string html = await _http.GetStringAsync("");

        Assert.Contains("pub", html);
        Assert.Contains("docs", html);
        Assert.DoesNotContain("secret.txt", html);
    }

    [Fact]
    public async Task Head_returns_length_without_body()
    {
        using var req = new HttpRequestMessage(HttpMethod.Head, "pub/data.bin");
        using var res = await _http.SendAsync(req);

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(_server.Data.Length, res.Content.Headers.ContentLength);
        Assert.Empty(await res.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Write_methods_are_rejected()
    {
        using var res = await _http.PutAsync("pub/new.txt", new StringContent("x"));

        Assert.Equal(HttpStatusCode.MethodNotAllowed, res.StatusCode);
        Assert.False(File.Exists(Path.Combine(_server.PubPath, "new.txt")));
    }

    // ---- Range and conditional requests --------------------------------------------

    [Fact]
    public async Task Range_returns_partial_content()
    {
        using var res = await GetWithRange("bytes=100-199");

        Assert.Equal(HttpStatusCode.PartialContent, res.StatusCode);
        Assert.Equal($"bytes 100-199/{_server.Data.Length}", res.Content.Headers.ContentRange?.ToString());
        Assert.Equal(100, res.Content.Headers.ContentLength);
        Assert.Equal(_server.Data[100..200], await res.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Open_ended_range_returns_tail()
    {
        int length = _server.Data.Length;
        using var res = await GetWithRange($"bytes={length - 10}-");

        Assert.Equal(HttpStatusCode.PartialContent, res.StatusCode);
        Assert.Equal($"bytes {length - 10}-{length - 1}/{length}", res.Content.Headers.ContentRange?.ToString());
        Assert.Equal(_server.Data[^10..], await res.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Suffix_range_returns_last_bytes()
    {
        using var res = await GetWithRange("bytes=-5");

        Assert.Equal(HttpStatusCode.PartialContent, res.StatusCode);
        Assert.Equal(_server.Data[^5..], await res.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Range_end_beyond_length_is_clamped()
    {
        int length = _server.Data.Length;
        using var res = await GetWithRange($"bytes={length - 3}-{length + 1000}");

        Assert.Equal(HttpStatusCode.PartialContent, res.StatusCode);
        Assert.Equal($"bytes {length - 3}-{length - 1}/{length}", res.Content.Headers.ContentRange?.ToString());
        Assert.Equal(_server.Data[^3..], await res.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task Range_beyond_end_is_unsatisfiable()
    {
        using var res = await GetWithRange($"bytes={_server.Data.Length}-");

        Assert.Equal(HttpStatusCode.RequestedRangeNotSatisfiable, res.StatusCode);
        Assert.Equal($"bytes */{_server.Data.Length}", res.Content.Headers.ContentRange?.ToString());
    }

    [Fact]
    public async Task Multiple_ranges_return_whole_file()
    {
        using var res = await GetWithRange("bytes=0-1,5-6");

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal(_server.Data, await res.Content.ReadAsByteArrayAsync());
    }

    [Fact]
    public async Task If_range_with_matching_etag_returns_part_and_with_stale_etag_whole_file()
    {
        using var first = await _http.GetAsync("pub/data.bin");
        var etag = first.Headers.ETag!;

        using var matching = new HttpRequestMessage(HttpMethod.Get, "pub/data.bin");
        matching.Headers.Range = new RangeHeaderValue(0, 9);
        matching.Headers.IfRange = new RangeConditionHeaderValue(etag);
        using var partial = await _http.SendAsync(matching);
        Assert.Equal(HttpStatusCode.PartialContent, partial.StatusCode);

        using var stale = new HttpRequestMessage(HttpMethod.Get, "pub/data.bin");
        stale.Headers.Range = new RangeHeaderValue(0, 9);
        stale.Headers.IfRange = new RangeConditionHeaderValue(new EntityTagHeaderValue("\"stale\""));
        using var whole = await _http.SendAsync(stale);
        Assert.Equal(HttpStatusCode.OK, whole.StatusCode);
        Assert.Equal(_server.Data.Length, (await whole.Content.ReadAsByteArrayAsync()).Length);
    }

    [Fact]
    public async Task If_none_match_returns_not_modified()
    {
        using var first = await _http.GetAsync("pub/hello.txt");

        using var req = new HttpRequestMessage(HttpMethod.Get, "pub/hello.txt");
        req.Headers.IfNoneMatch.Add(first.Headers.ETag!);
        using var res = await _http.SendAsync(req);

        Assert.Equal(HttpStatusCode.NotModified, res.StatusCode);
    }

    [Theory]
    [InlineData("bytes=0-9", 100, true, 0, 9)]
    [InlineData("bytes=90-", 100, true, 90, 99)]
    [InlineData("bytes=-10", 100, true, 90, 99)]
    [InlineData("bytes=-500", 100, true, 0, 99)]
    [InlineData("bytes=50-5000", 100, true, 50, 99)]
    [InlineData("BYTES = 1-2", 100, false, 0, 0)]
    [InlineData("items=0-9", 100, false, 0, 0)]
    [InlineData("bytes=9-0", 100, false, 0, 0)]
    [InlineData("bytes=a-b", 100, false, 0, 0)]
    [InlineData("bytes=0-1,3-4", 100, false, 0, 0)]
    public void ParseRange_handles_valid_and_ignored_ranges(string header, long length, bool valid, long start, long end)
    {
        var r = HttpFileServer.ParseRange(header, length);

        Assert.Equal(valid, r.Valid);
        if (valid)
        {
            Assert.Equal(start, r.Start);
            Assert.Equal(end, r.End);
        }
        else
        {
            Assert.NotEqual(HttpFileServer.RangeResult.Unsatisfiable, r);
        }
    }

    [Theory]
    [InlineData("bytes=100-", 100)]
    [InlineData("bytes=-0", 100)]
    [InlineData("bytes=-1", 0)]
    public void ParseRange_reports_unsatisfiable(string header, long length)
    {
        Assert.Equal(HttpFileServer.RangeResult.Unsatisfiable, HttpFileServer.ParseRange(header, length));
    }

    // ---- ZIP of a folder -------------------------------------------------------------

    [Fact]
    public async Task Folder_is_downloaded_as_zip()
    {
        using var res = await _http.GetAsync("pub/?zip");

        Assert.Equal(HttpStatusCode.OK, res.StatusCode);
        Assert.Equal("application/zip", res.Content.Headers.ContentType?.MediaType);
        Assert.Equal("pub.zip", res.Content.Headers.ContentDisposition?.FileNameStar ?? res.Content.Headers.ContentDisposition?.FileName?.Trim('"'));

        using var zip = new ZipArchive(new MemoryStream(await res.Content.ReadAsByteArrayAsync()), ZipArchiveMode.Read);
        Assert.Equal(TestServer.HelloContent, ReadEntry(zip, "hello.txt"));
        Assert.Equal("nested", ReadEntry(zip, "sub/nested.txt"));
        Assert.Equal("отчёт", ReadEntry(zip, "Документы/отчёт.txt"));
        using (var data = new MemoryStream())
        {
            using (var es = zip.GetEntry("data.bin")!.Open()) await es.CopyToAsync(data);
            Assert.Equal(_server.Data, data.ToArray());
        }
        Assert.DoesNotContain(zip.Entries, e => e.FullName.Contains("secret", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Root_zip_contains_virtual_and_physical_shares()
    {
        using var res = await _http.GetAsync("?zip");
        using var zip = new ZipArchive(new MemoryStream(await res.Content.ReadAsByteArrayAsync()), ZipArchiveMode.Read);

        Assert.Equal("single file", ReadEntry(zip, "docs/single.txt"));
        Assert.Equal(TestServer.HelloContent, ReadEntry(zip, "pub/hello.txt"));
        Assert.DoesNotContain(zip.Entries, e => e.FullName.Contains("secret", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task Zip_can_be_disabled()
    {
        _server.Settings.HttpAllowZip = false;
        _server.Host.ApplySettings(_server.Settings);

        using var res = await _http.GetAsync("pub/?zip");

        Assert.Equal(HttpStatusCode.Forbidden, res.StatusCode);
    }

    private static string ReadEntry(ZipArchive zip, string name)
    {
        var entry = zip.GetEntry(name) ?? throw new Xunit.Sdk.XunitException($"ZIP entry '{name}' is missing; entries: {string.Join(", ", zip.Entries.Select(e => e.FullName))}");
        using var reader = new StreamReader(entry.Open(), Encoding.UTF8);
        return reader.ReadToEnd();
    }

    // ---- Leaving the shared folders ------------------------------------------------------

    // Sent as raw request lines: HttpClient would normalize "../" before sending.
    [Theory]
    [InlineData("/secret.txt")]
    [InlineData("/pub/../secret.txt")]
    [InlineData("/pub/../../secret.txt")]
    [InlineData("/pub/%2e%2e/secret.txt")]
    [InlineData("/pub/%2E%2E/%2E%2E/secret.txt")]
    [InlineData("/pub/..%2fsecret.txt")]
    [InlineData("/pub/..%2Fsecret.txt")]
    [InlineData("/pub/..%5csecret.txt")]
    [InlineData("/pub/..%5C..%5Csecret.txt")]
    [InlineData("/pub/sub/..%5c..%5csecret.txt")]
    [InlineData("/pub\\..\\secret.txt")]
    [InlineData("/pub/%00/../secret.txt")]
    [InlineData("/pub/secret.txt%00.txt")]
    [InlineData("/pub/hello.txt/../../secret.txt")]
    [InlineData("/docs/single.txt/../../secret.txt")]
    [InlineData("/docs/..%2f..%2fsecret.txt")]
    public async Task Paths_outside_the_shares_are_not_served(string target)
    {
        var (status, response) = await RawGetAsync(target);

        Assert.DoesNotContain(TestServer.SecretContent, response);
        Assert.True(status is 400 or 404, $"{target} → {status}");
    }

    [Fact]
    public async Task Absolute_paths_are_not_served()
    {
        string secret = _server.Temp.File("secret.txt").Replace('\\', '/');
        foreach (var target in new[] { "/pub/" + secret.TrimStart('/'), "/pub//" + secret.TrimStart('/'), "/pub/" + Uri.EscapeDataString(secret) })
        {
            var (status, response) = await RawGetAsync(target);

            Assert.DoesNotContain(TestServer.SecretContent, response);
            Assert.True(status is 400 or 404, $"{target} → {status}");
        }
    }

    [Fact]
    public async Task Dot_segments_inside_the_share_still_work()
    {
        var (status, response) = await RawGetAsync("/pub/sub/../hello.txt");

        Assert.Equal(200, status);
        Assert.EndsWith(TestServer.HelloContent, response);
    }

    private async Task<(int Status, string Response)> RawGetAsync(string target)
    {
        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, _server.Settings.HttpPort);
        var stream = client.GetStream();
        byte[] request = Encoding.ASCII.GetBytes($"GET {target} HTTP/1.1\r\nHost: 127.0.0.1\r\nConnection: close\r\n\r\n");
        await stream.WriteAsync(request);

        using var ms = new MemoryStream();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await stream.CopyToAsync(ms, cts.Token);
        string response = Encoding.UTF8.GetString(ms.ToArray());
        int status = int.Parse(response.Split(' ', 3)[1]);
        return (status, response);
    }

    private async Task<HttpResponseMessage> GetWithRange(string range)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "pub/data.bin");
        req.Headers.TryAddWithoutValidation("Range", range);
        return await _http.SendAsync(req);
    }

    // ---- Authorization ---------------------------------------------------------------

    [Fact]
    public async Task Basic_authentication_is_required_when_enabled()
    {
        _server.Settings.HttpRequireAuth = true;
        _server.Settings.HttpUser = "alice";
        _server.Settings.HttpPassword = "пароль";
        _server.Host.ApplySettings(_server.Settings);

        using (var anonymous = await _http.GetAsync("pub/hello.txt"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, anonymous.StatusCode);
            Assert.Equal("Basic", Assert.Single(anonymous.Headers.WwwAuthenticate).Scheme);
            Assert.DoesNotContain(TestServer.HelloContent, await anonymous.Content.ReadAsStringAsync());
        }

        using (var wrong = await GetAuthorized("alice", "wrong"))
        {
            Assert.Equal(HttpStatusCode.Unauthorized, wrong.StatusCode);
        }

        using var ok = await GetAuthorized("alice", "пароль");
        Assert.Equal(HttpStatusCode.OK, ok.StatusCode);
        Assert.Equal(TestServer.HelloContent, await ok.Content.ReadAsStringAsync());
    }

    private Task<HttpResponseMessage> GetAuthorized(string user, string password)
    {
        var req = new HttpRequestMessage(HttpMethod.Get, "pub/hello.txt");
        req.Headers.Authorization = new AuthenticationHeaderValue("Basic", Convert.ToBase64String(Encoding.UTF8.GetBytes($"{user}:{password}")));
        return _http.SendAsync(req);
    }

    [Fact]
    public async Task Disabled_share_is_not_served()
    {
        var pub = ShareNode.FromPath(_server.PubPath);
        pub.Enabled = false;
        _server.Host.UpdateShares([pub]);

        using var res = await _http.GetAsync("pub/hello.txt");

        Assert.Equal(HttpStatusCode.NotFound, res.StatusCode);
    }
}
