using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;

namespace LanMirror.Core.Tests;

public sealed class FtpServerTests : IAsyncLifetime
{
    private TestServer _server = null!;

    public async Task InitializeAsync() => _server = await TestServer.StartAsync(s => s.HttpEnabled = false);

    public async Task DisposeAsync() => await _server.DisposeAsync();

    private async Task<FtpTestClient> LoginAsync(string user = "anonymous", string password = "test@example.com")
    {
        var ftp = await FtpTestClient.ConnectAsync(_server.Settings.FtpPort);
        Assert.Equal(220, (await ftp.ReadReplyAsync()).Code);
        Assert.Equal(331, (await ftp.CommandAsync("USER " + user)).Code);
        Assert.Equal(230, (await ftp.CommandAsync("PASS " + password)).Code);
        return ftp;
    }

    // ---- Login --------------------------------------------------------------

    [Fact]
    public async Task Commands_require_login()
    {
        await using var ftp = await FtpTestClient.ConnectAsync(_server.Settings.FtpPort);
        await ftp.ReadReplyAsync();

        Assert.Equal(530, (await ftp.CommandAsync("PWD")).Code);
        Assert.Equal(530, (await ftp.CommandAsync("RETR /pub/hello.txt")).Code);
    }

    [Fact]
    public async Task Anonymous_login_can_be_disabled_and_password_login_works()
    {
        _server.Settings.FtpAllowAnonymous = false;
        _server.Settings.FtpUser = "alice";
        _server.Settings.FtpPassword = "s3cret";
        _server.Host.ApplySettings(_server.Settings);

        await using (var anonymous = await FtpTestClient.ConnectAsync(_server.Settings.FtpPort))
        {
            await anonymous.ReadReplyAsync();
            await anonymous.CommandAsync("USER anonymous");
            Assert.Equal(530, (await anonymous.CommandAsync("PASS guest@")).Code);
        }

        await using var ftp = await LoginAsync("alice", "s3cret");
        Assert.Equal(TestServer.HelloContent, Encoding.UTF8.GetString(await ftp.RetrieveAsync("/pub/hello.txt")));
    }

    // ---- Navigation and downloads ------------------------------------------------------

    [Fact]
    public async Task Lists_and_downloads_files()
    {
        await using var ftp = await LoginAsync();

        Assert.Equal(250, (await ftp.CommandAsync("CWD /pub")).Code);
        Assert.Contains("\"/pub\"", (await ftp.CommandAsync("PWD")).Text);

        var names = Encoding.UTF8.GetString(await ftp.TransferAsync("NLST")).Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
        Assert.Contains("hello.txt", names);
        Assert.Contains("sub", names);
        Assert.Contains("Документы", names);

        string mlsd = Encoding.UTF8.GetString(await ftp.TransferAsync("MLSD"));
        Assert.Contains($"type=file;size={_server.Data.Length};", mlsd);
        Assert.Contains("type=dir;", mlsd);

        Assert.Equal($"213 {_server.Data.Length}", (await ftp.CommandAsync("SIZE data.bin")).Text);
        Assert.Equal(_server.Data, await ftp.RetrieveAsync("data.bin"));
        Assert.Equal("отчёт", Encoding.UTF8.GetString(await ftp.RetrieveAsync("Документы/отчёт.txt")));
        Assert.Equal("single file", Encoding.UTF8.GetString(await ftp.RetrieveAsync("/docs/single.txt")));
    }

    [Fact]
    public async Task Rest_resumes_download_from_offset()
    {
        await using var ftp = await LoginAsync();

        Assert.Equal(350, (await ftp.CommandAsync("REST 1000")).Code);
        Assert.Equal(_server.Data[1000..], await ftp.RetrieveAsync("/pub/data.bin"));

        Assert.Equal(350, (await ftp.CommandAsync($"REST {_server.Data.Length + 1}")).Code);
        await ftp.CommandAsync("PASV");
        Assert.Equal(554, (await ftp.CommandAsync("RETR /pub/data.bin")).Code);
    }

    // A client may send the next command as soon as it has the 226 reply (RFC 959): the server must not
    // still consider the previous transfer busy then.
    [Fact]
    public async Task Back_to_back_transfers_on_one_connection()
    {
        await using var ftp = await LoginAsync();

        for (int i = 0; i < 100; i++)
        {
            Assert.Equal(TestServer.HelloContent, Encoding.UTF8.GetString(await ftp.RetrieveAsync("/pub/hello.txt")));
            Assert.Contains("hello.txt", Encoding.UTF8.GetString(await ftp.TransferAsync("NLST /pub", extended: true)));
        }
    }

    [Fact]
    public async Task Server_is_read_only()
    {
        await using var ftp = await LoginAsync();

        foreach (var cmd in new[] { "STOR /pub/new.txt", "APPE /pub/hello.txt", "DELE /pub/hello.txt", "MKD /pub/new", "RMD /pub/sub", "RNFR /pub/hello.txt", "SITE CHMOD 777 /pub/hello.txt" })
        {
            Assert.Equal(550, (await ftp.CommandAsync(cmd)).Code);
        }
        Assert.True(File.Exists(Path.Combine(_server.PubPath, "hello.txt")));
        Assert.False(File.Exists(Path.Combine(_server.PubPath, "new.txt")));
    }

    // ---- Leaving the shared folders ------------------------------------------------------

    [Theory]
    [InlineData("../secret.txt")]
    [InlineData("../../secret.txt")]
    [InlineData("..\\secret.txt")]
    [InlineData("/secret.txt")]
    [InlineData("/../secret.txt")]
    [InlineData("/pub/../secret.txt")]
    [InlineData("sub/../../secret.txt")]
    [InlineData("hello.txt/../../secret.txt")]
    public async Task Files_outside_the_shares_cannot_be_downloaded(string path)
    {
        await using var ftp = await LoginAsync();
        Assert.Equal(250, (await ftp.CommandAsync("CWD /pub")).Code);

        Assert.Equal(550, (await ftp.CommandAsync("SIZE " + path)).Code);
        Assert.Equal(550, (await ftp.CommandAsync("MDTM " + path)).Code);
        await ftp.CommandAsync("PASV");
        Assert.Equal(550, (await ftp.CommandAsync("RETR " + path)).Code);
    }

    [Fact]
    public async Task Absolute_disk_path_cannot_be_downloaded()
    {
        await using var ftp = await LoginAsync();
        string secret = _server.Temp.File("secret.txt");

        foreach (var path in new[] { secret, secret.Replace('\\', '/'), "/pub/" + secret.Replace('\\', '/').TrimStart('/') })
        {
            Assert.Equal(550, (await ftp.CommandAsync("SIZE " + path)).Code);
            await ftp.CommandAsync("PASV");
            Assert.Equal(550, (await ftp.CommandAsync("RETR " + path)).Code);
        }
    }

    [Fact]
    public async Task Cwd_cannot_go_above_the_root()
    {
        await using var ftp = await LoginAsync();

        Assert.Equal(250, (await ftp.CommandAsync("CWD /pub/sub")).Code);
        await ftp.CommandAsync("CWD ../../../..");
        Assert.Contains("\"/\"", (await ftp.CommandAsync("PWD")).Text);
        Assert.Equal(250, (await ftp.CommandAsync("CDUP")).Code);
        Assert.Contains("\"/\"", (await ftp.CommandAsync("PWD")).Text);

        string list = Encoding.UTF8.GetString(await ftp.TransferAsync("LIST -la"));
        Assert.Contains("pub", list);
        Assert.DoesNotContain("secret.txt", list);
        Assert.DoesNotContain("single.txt", list);
    }

    [Fact]
    public async Task Listing_outside_the_shares_is_refused()
    {
        await using var ftp = await LoginAsync();
        string realParent = _server.Temp.Path.Replace('\\', '/');

        Assert.Equal(550, (await ftp.CommandAsync("CWD " + realParent)).Code);
        await ftp.CommandAsync("PASV");
        var reply = await ftp.CommandAsync("LIST " + realParent);
        Assert.Equal(550, reply.Code);
    }

    // ---- FTP bounce -------------------------------------------------------------------

    [Theory]
    [InlineData("PORT 10,0,0,1,200,10")]
    [InlineData("PORT 8,8,8,8,0,25")]
    [InlineData("PORT 192,168,1,1,31,144")]
    [InlineData("EPRT |1|10.0.0.1|51210|")]
    [InlineData("EPRT |1|8.8.8.8|25|")]
    [InlineData("EPRT |2|2001:db8::1|51210|")]
    public async Task Port_to_another_host_is_refused(string command)
    {
        await using var ftp = await LoginAsync();

        Assert.Equal(500, (await ftp.CommandAsync(command)).Code);
        // No data connection was set up, so the transfer cannot go anywhere.
        Assert.Equal(425, (await ftp.CommandAsync("RETR /pub/hello.txt")).Code);
    }

    [Theory]
    [InlineData("PORT 127,0,0,1,0,25")]
    [InlineData("PORT 127,0,0,1,0,80")]
    [InlineData("EPRT |1|127.0.0.1|22|")]
    [InlineData("EPRT |1|127.0.0.1|1023|")]
    public async Task Port_to_privileged_port_is_refused(string command)
    {
        await using var ftp = await LoginAsync();

        Assert.Equal(500, (await ftp.CommandAsync(command)).Code);
    }

    [Theory]
    [InlineData("PORT 127,0,0,1")]
    [InlineData("PORT 127,0,0,1,300,1")]
    [InlineData("PORT a,b,c,d,e,f")]
    [InlineData("EPRT |1|::1|5000|")]
    [InlineData("EPRT |1|127.0.0.1|0|")]
    [InlineData("EPRT garbage")]
    public async Task Malformed_port_is_rejected(string command)
    {
        await using var ftp = await LoginAsync();

        Assert.Equal(501, (await ftp.CommandAsync(command)).Code);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Active_mode_to_the_client_itself_works(bool extended)
    {
        await using var ftp = await LoginAsync();
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        int port = ((IPEndPoint)listener.LocalEndpoint).Port;

        string command = extended ? $"EPRT |1|127.0.0.1|{port}|" : $"PORT 127,0,0,1,{port >> 8},{port & 0xFF}";
        Assert.Equal(200, (await ftp.CommandAsync(command)).Code);

        await ftp.SendAsync("RETR /pub/hello.txt");
        using var data = await listener.AcceptTcpClientAsync().WaitAsync(TimeSpan.FromSeconds(30));
        Assert.Equal(150, (await ftp.ReadReplyAsync()).Code);
        using var ms = new MemoryStream();
        await data.GetStream().CopyToAsync(ms);
        Assert.Equal(226, (await ftp.ReadReplyAsync()).Code);
        Assert.Equal(TestServer.HelloContent, Encoding.UTF8.GetString(ms.ToArray()));
    }

    [Fact]
    public async Task Epsv_works()
    {
        await using var ftp = await LoginAsync();

        Assert.Equal(TestServer.HelloContent, Encoding.UTF8.GetString(await ftp.RetrieveAsync("/pub/hello.txt", extended: true)));
    }
}

/// <summary>A minimal FTP client that sends raw commands, so tests can send what real clients would refuse to.</summary>
internal sealed partial class FtpTestClient : IAsyncDisposable
{
    private readonly TcpClient _client;
    private readonly StreamReader _reader;
    private readonly Stream _stream;

    private FtpTestClient(TcpClient client)
    {
        _client = client;
        _stream = client.GetStream();
        _reader = new StreamReader(_stream, new UTF8Encoding(false));
    }

    public static async Task<FtpTestClient> ConnectAsync(int port)
    {
        var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, port);
        return new FtpTestClient(client);
    }

    public readonly record struct Reply(int Code, string Text);

    public async Task SendAsync(string command)
    {
        var bytes = Encoding.UTF8.GetBytes(command + "\r\n");
        await _stream.WriteAsync(bytes);
    }

    public async Task<Reply> ReadReplyAsync()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        string first = await _reader.ReadLineAsync(cts.Token) ?? throw new IOException("Connection closed.");
        if (first.Length > 3 && first[3] == '-')
        {
            string end = first[..3] + " ";
            string? line;
            while ((line = await _reader.ReadLineAsync(cts.Token)) is not null && !line.StartsWith(end, StringComparison.Ordinal))
            {
            }
        }
        return new Reply(int.Parse(first[..3]), first);
    }

    public async Task<Reply> CommandAsync(string command)
    {
        await SendAsync(command);
        return await ReadReplyAsync();
    }

    public Task<byte[]> RetrieveAsync(string path, bool extended = false) => TransferAsync("RETR " + path, extended);

    /// <summary>Opens a passive data connection, sends the command and returns what came over it.</summary>
    public async Task<byte[]> TransferAsync(string command, bool extended = false)
    {
        int port;
        if (extended)
        {
            var epsv = await CommandAsync("EPSV");
            Assert.Equal(229, epsv.Code);
            port = int.Parse(EpsvPort().Match(epsv.Text).Groups[1].Value);
        }
        else
        {
            var pasv = await CommandAsync("PASV");
            Assert.Equal(227, pasv.Code);
            var m = PasvAddress().Match(pasv.Text);
            Assert.Equal("127,0,0,1", m.Groups[1].Value);
            port = int.Parse(m.Groups[2].Value) * 256 + int.Parse(m.Groups[3].Value);
        }

        using var data = new TcpClient();
        await data.ConnectAsync(IPAddress.Loopback, port);
        await SendAsync(command);
        var start = await ReadReplyAsync();
        Assert.True(start.Code == 150, start.Text);

        using var ms = new MemoryStream();
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        await data.GetStream().CopyToAsync(ms, cts.Token);
        var done = await ReadReplyAsync();
        Assert.True(done.Code == 226, done.Text);
        return ms.ToArray();
    }

    [GeneratedRegex(@"\((\d+,\d+,\d+,\d+),(\d+),(\d+)\)")]
    private static partial Regex PasvAddress();

    [GeneratedRegex(@"\(\|\|\|(\d+)\|\)")]
    private static partial Regex EpsvPort();

    public async ValueTask DisposeAsync()
    {
        try
        {
            await SendAsync("QUIT");
        }
        catch (IOException)
        {
        }
        _reader.Dispose();
        _client.Dispose();
    }
}
