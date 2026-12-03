using System.Net;
using System.Net.Sockets;
using System.Text;
using LanMirror.Core.Models;
using LanMirror.Core.Services;
using Renci.SshNet;
using Renci.SshNet.Common;
using Renci.SshNet.Sftp;

namespace LanMirror.Core.Tests;

/// <summary>The SFTP server, driven by SSH.NET (an independent SSH and SFTP implementation).</summary>
public sealed class SftpServerTests
{
    private static Task<TestServer> StartAsync(Action<ServerSettings>? configure = null) =>
        TestServer.StartAsync(s =>
        {
            s.HttpEnabled = false;
            s.FtpEnabled = false;
            s.SftpEnabled = true;
            s.SftpUser = "user";
            s.SftpPassword = "secret";
            configure?.Invoke(s);
        });

    private static Task<TestServer> StartWritableAsync(Action<ServerSettings>? configure = null) =>
        StartAsync(s =>
        {
            s.SftpAllowWrite = true;
            configure?.Invoke(s);
        });

    private static SftpClient Connect(TestServer server, string user = "user", string password = "secret")
    {
        var client = server.CreateSftpClient(user, password);
        client.Connect();
        return client;
    }

    private static string ReadText(SftpClient client, string path)
    {
        using var ms = new MemoryStream();
        client.DownloadFile(path, ms);
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static void Upload(SftpClient client, string path, string text) =>
        client.UploadFile(new MemoryStream(Encoding.UTF8.GetBytes(text)), path, canOverride: true);

    private static void AssertDenied(Action action) =>
        Assert.IsType<SftpPermissionDeniedException>(Record.Exception(action));

    // ---- Login ----------------------------------------------------------------------------------------

    [Fact]
    public async Task Sftp_is_off_by_default()
    {
        var s = new ServerSettings();
        Assert.False(s.SftpEnabled);
        Assert.False(s.SftpAllowWrite);
        Assert.False(s.SftpAllowAnonymous);
        Assert.Equal(2222, s.SftpPort);

        await using var server = await TestServer.StartAsync(c => c.SftpPort = TestServer.FreePort());
        Assert.Equal(ServerState.Stopped, server.Host.SftpState);
    }

    [Fact]
    public async Task User_logs_in_with_the_password()
    {
        await using var server = await StartAsync();
        var logged = new List<string>();
        server.Host.LogWritten += e => { lock (logged) logged.Add(e.Message); };

        using var client = Connect(server);

        Assert.True(client.IsConnected);
        Assert.Equal("/", client.WorkingDirectory);
        Assert.Equal(1, server.Host.Stats.SftpConnections);
        lock (logged) Assert.Contains(logged, m => m.Contains("user") && (m.Contains("logged in") || m.Contains("Вход")));

        // A client that leaves frees its connection slot.
        client.Disconnect();
        for (int i = 0; i < 50 && server.Host.Stats.SftpConnections > 0; i++) await Task.Delay(100);
        Assert.Equal(0, server.Host.Stats.SftpConnections);
    }

    [Theory]
    [InlineData("user", "wrong")]
    [InlineData("other", "secret")]
    [InlineData("anonymous", "")]
    public async Task Wrong_login_is_refused(string user, string password)
    {
        await using var server = await StartAsync();
        using var client = server.CreateSftpClient(user, password);

        Assert.Throws<SshAuthenticationException>(client.Connect);
    }

    [Fact]
    public async Task Anonymous_login_reads_but_never_writes()
    {
        await using var server = await StartWritableAsync(s => s.SftpAllowAnonymous = true);

        using (var anonymous = Connect(server, "anonymous", "whatever"))
        {
            Assert.Equal(TestServer.HelloContent, ReadText(anonymous, "/pub/hello.txt"));
            AssertDenied(() => Upload(anonymous, "/pub/new.txt", "x"));
            AssertDenied(() => anonymous.DeleteFile("/pub/hello.txt"));
        }

        // The configured user still needs the password, and may write.
        using (var wrong = server.CreateSftpClient("user", "wrong"))
            Assert.Throws<SshAuthenticationException>(wrong.Connect);
        using var user = Connect(server);
        Upload(user, "/pub/new.txt", "x");
        Assert.True(File.Exists(Path.Combine(server.PubPath, "new.txt")));
    }

    [Theory]
    [InlineData("secret", true)]
    [InlineData("wrong", false)]
    public async Task Password_is_also_asked_with_keyboard_interactive(string password, bool ok)
    {
        // PuTTY, WinSCP and many mobile apps ask for the password this way rather than with "password".
        await using var server = await StartAsync();
        var prompts = new List<string>();
        var method = new KeyboardInteractiveAuthenticationMethod("user");
        method.AuthenticationPrompt += (_, e) =>
        {
            foreach (var prompt in e.Prompts)
            {
                lock (prompts) prompts.Add(prompt.Request);
                Assert.False(prompt.IsEchoed);
                prompt.Response = password;
            }
        };
        var info = new ConnectionInfo("127.0.0.1", server.Settings.SftpPort, "user", method) { Timeout = TimeSpan.FromSeconds(30) };
        using var client = new SftpClient(info) { OperationTimeout = TimeSpan.FromSeconds(30) };

        if (ok)
        {
            client.Connect();
            Assert.Equal(TestServer.HelloContent, ReadText(client, "/pub/hello.txt"));
        }
        else
        {
            Assert.Throws<SshAuthenticationException>(client.Connect);
        }
        lock (prompts) Assert.Contains("Password: ", prompts);
    }

    [Fact]
    public async Task Empty_password_works_when_none_is_set()
    {
        await using var server = await StartAsync(s => s.SftpPassword = "");
        using var client = Connect(server, "user", "");

        Assert.Equal(TestServer.HelloContent, ReadText(client, "/pub/hello.txt"));
    }

    [Fact]
    public async Task Host_key_is_kept_in_a_file_and_matches_the_fingerprint()
    {
        using var keys = new TempDir();
        string keyFile = keys.File("keys/sftp_host_key");
        await using var server = await StartAsync(); // its key lives in memory only
        var fingerprints = new List<string?>();

        for (int run = 0; run < 2; run++)
        {
            // A new host (a restart of the program) reads the key file again.
            await using var host = new ServerHost { SftpHostKeyPath = keyFile };
            var settings = server.Settings.Clone();
            settings.SftpPort = TestServer.FreePort();
            host.ApplySettings(settings);
            host.UpdateShares([ShareNode.FromPath(server.PubPath)]);
            await host.StartSftpAsync();
            Assert.Equal(ServerState.Running, host.SftpState);

            string? seen = null;
            using var client = new SftpClient("127.0.0.1", settings.SftpPort, "user", "secret");
            client.HostKeyReceived += (_, e) => seen = "SHA256:" + e.FingerPrintSHA256;
            client.Connect();

            Assert.Equal(host.SftpFingerprint, seen);
            Assert.StartsWith("ecdsa-sha2-nistp256 AAAA", host.SftpPublicKey);
            fingerprints.Add(seen);
        }

        Assert.Equal(fingerprints[0], fingerprints[1]);
        Assert.NotEqual(server.Host.SftpFingerprint, fingerprints[0]);
        Assert.Contains("OPENSSH PRIVATE KEY", File.ReadAllText(keyFile));
        if (!OperatingSystem.IsWindows())
            Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(keyFile));
    }

    [Fact]
    public async Task Shell_and_commands_are_refused()
    {
        await using var server = await StartAsync();
        using var ssh = new SshClient("127.0.0.1", server.Settings.SftpPort, "user", "secret");
        ssh.Connect();

        using var command = ssh.RunCommand("echo hacked");
        Assert.NotEqual(0, command.ExitStatus);
        Assert.DoesNotContain("hacked", command.Result + command.Error);
        Assert.Contains("SFTP connections only", command.Result + command.Error);
        Assert.ThrowsAny<SshException>(() =>
        {
            var forward = new ForwardedPortLocal("127.0.0.1", 0, "127.0.0.1", 80);
            ssh.AddForwardedPort(forward);
            forward.Start();
            using var tcp = new TcpClient();
            tcp.Connect(IPAddress.Loopback, (int)forward.BoundPort);
            // The server refuses the channel: the forwarded connection is closed at once.
            tcp.ReceiveTimeout = 10_000;
            if (tcp.GetStream().Read(new byte[1]) == 0) throw new SshException("refused");
        });
    }

    // ---- Reading ----------------------------------------------------------------------------------------

    [Fact]
    public async Task Lists_the_shares_and_folders()
    {
        await using var server = await StartAsync();
        using var client = Connect(server);

        var root = client.ListDirectory("/").Select(f => f.Name).Where(n => n is not "." and not "..").Order().ToList();
        var pub = client.ListDirectory("/pub").Where(f => f.Name is not "." and not "..").ToDictionary(f => f.Name);

        Assert.Equal(["docs", "pub"], root);
        Assert.Equal(["data.bin", "hello.txt", "sub", "Документы"], pub.Keys.Order(StringComparer.Ordinal));
        Assert.True(pub["sub"].IsDirectory);
        Assert.Equal(server.Data.Length, pub["data.bin"].Length);
        Assert.Equal(File.GetLastWriteTimeUtc(Path.Combine(server.PubPath, "hello.txt")).ToString("yyyy-MM-dd HH:mm:ss"),
            pub["hello.txt"].LastWriteTimeUtc.ToString("yyyy-MM-dd HH:mm:ss"));
        Assert.Equal(["single.txt"], client.ListDirectory("/docs").Select(f => f.Name).Where(n => n is not "." and not ".."));
    }

    [Fact]
    public async Task Downloads_files_and_parts_of_files()
    {
        await using var server = await StartAsync();
        using var client = Connect(server);

        using var ms = new MemoryStream();
        client.DownloadFile("/pub/data.bin", ms);
        Assert.Equal(server.Data, ms.ToArray());
        Assert.Equal("отчёт", ReadText(client, "/pub/Документы/отчёт.txt"));
        Assert.Equal("single file", ReadText(client, "docs/single.txt"));

        using var file = client.OpenRead("/pub/data.bin");
        file.Seek(1000, SeekOrigin.Begin);
        var part = new byte[100];
        Assert.Equal(100, file.Read(part, 0, 100));
        Assert.Equal(server.Data.AsSpan(1000, 100).ToArray(), part);
    }

    [Fact]
    public async Task Large_file_downloads_completely()
    {
        await using var server = await StartAsync();
        var data = new byte[5 * 1024 * 1024 + 123];
        new Random(1).NextBytes(data);
        File.WriteAllBytes(Path.Combine(server.PubPath, "big.bin"), data);
        using var client = Connect(server);

        using var ms = new MemoryStream();
        client.DownloadFile("/pub/big.bin", ms);

        Assert.Equal(data, ms.ToArray());
        Assert.True(server.Host.Stats.BytesSent >= data.Length);
    }

    [Fact]
    public async Task Stat_and_realpath()
    {
        await using var server = await StartAsync();
        using var client = Connect(server);

        client.ChangeDirectory("/pub/./sub/../sub");
        Assert.Equal("/pub/sub", client.WorkingDirectory);
        client.ChangeDirectory("/../../pub");
        Assert.Equal("/pub", client.WorkingDirectory);
        Assert.Equal(TestServer.HelloContent, ReadText(client, "hello.txt")); // relative to the working folder
        Assert.True(client.GetAttributes("/pub").IsDirectory);
        Assert.Equal(TestServer.HelloContent.Length, client.GetAttributes("/pub/hello.txt").Size);
        Assert.True(client.Exists("/pub/hello.txt"));
        Assert.False(client.Exists("/pub/missing.txt"));
    }

    [Theory]
    [InlineData("/secret.txt")]
    [InlineData("/pub/../secret.txt")]
    [InlineData("/pub/../../secret.txt")]
    [InlineData("/pub/..\\secret.txt")]
    [InlineData("/pub/sub/../../secret.txt")]
    public async Task Never_leaves_the_shares(string path)
    {
        await using var server = await StartAsync();
        using var client = Connect(server);

        Assert.IsType<SftpPathNotFoundException>(Record.Exception(() => ReadText(client, path)));
    }

    [Fact]
    public async Task Hidden_files_are_not_shown_or_served()
    {
        await using var server = await StartWritableAsync();
        string hidden = Path.Combine(server.PubPath, ".hidden");
        File.WriteAllText(hidden, "hidden");
        if (OperatingSystem.IsWindows()) File.SetAttributes(hidden, FileAttributes.Hidden);
        if (!OperatingSystem.IsWindows() && !server.Host.Vfs.ShowHidden && server.Host.Vfs.Resolve("/pub/.hidden") is not null)
            return; // dot files are ordinary files on this system
        using var client = Connect(server);

        Assert.DoesNotContain(client.ListDirectory("/pub"), f => f.Name == ".hidden");
        Assert.IsType<SftpPathNotFoundException>(Record.Exception(() => ReadText(client, "/pub/.hidden")));
        AssertDenied(() => Upload(client, "/pub/.hidden", "replaced"));
        Assert.Equal("hidden", File.ReadAllText(hidden));
    }

    // ---- Read-only ----------------------------------------------------------------------------------------

    [Fact]
    public async Task Read_only_server_refuses_every_change()
    {
        await using var server = await StartAsync();
        using var client = Connect(server);

        AssertDenied(() => Upload(client, "/pub/new.txt", "x"));
        AssertDenied(() => client.DeleteFile("/pub/hello.txt"));
        AssertDenied(() => client.CreateDirectory("/pub/newdir"));
        AssertDenied(() => client.DeleteDirectory("/pub/sub"));
        AssertDenied(() => client.RenameFile("/pub/hello.txt", "/pub/renamed.txt"));
        AssertDenied(() => client.SetLastWriteTimeUtc("/pub/hello.txt", new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc)));

        Assert.False(File.Exists(Path.Combine(server.PubPath, "new.txt")));
        Assert.Equal(TestServer.HelloContent, File.ReadAllText(Path.Combine(server.PubPath, "hello.txt")));
        Assert.True(Directory.Exists(Path.Combine(server.PubPath, "sub")));
        Assert.Equal(TestServer.HelloContent, ReadText(client, "/pub/hello.txt"));
    }

    // ---- Writing ----------------------------------------------------------------------------------------

    [Fact]
    public async Task Uploads_replaces_and_reads_back()
    {
        await using var server = await StartWritableAsync();
        using var client = Connect(server);
        var data = new byte[3 * 1024 * 1024 + 7];
        new Random(2).NextBytes(data);

        client.UploadFile(new MemoryStream(data), "/pub/sub/upload.bin");
        Upload(client, "/pub/hello.txt", "replaced");
        Upload(client, "/pub/Документы/новый.txt", "новый");

        Assert.Equal(data, File.ReadAllBytes(Path.Combine(server.PubPath, "sub", "upload.bin")));
        Assert.Equal("replaced", File.ReadAllText(Path.Combine(server.PubPath, "hello.txt")));
        Assert.Equal("новый", ReadText(client, "/pub/Документы/новый.txt"));
    }

    [Fact]
    public async Task Writes_at_offsets_appends_and_truncates()
    {
        await using var server = await StartWritableAsync();
        using var client = Connect(server);
        string path = Path.Combine(server.PubPath, "edit.txt");

        Upload(client, "/pub/edit.txt", "0123456789");
        using (var file = client.Open("/pub/edit.txt", FileMode.Open, FileAccess.ReadWrite))
        {
            file.Seek(2, SeekOrigin.Begin);
            file.Write("ab"u8.ToArray(), 0, 2);
        }
        Assert.Equal("01ab456789", File.ReadAllText(path));

        client.AppendAllText("/pub/edit.txt", "XY");
        Assert.Equal("01ab456789XY", File.ReadAllText(path));

        using (var file = client.Open("/pub/edit.txt", FileMode.Open, FileAccess.Write))
            file.SetLength(4);
        Assert.Equal("01ab", File.ReadAllText(path));

        using (var file = client.Open("/pub/edit.txt", FileMode.Truncate, FileAccess.Write))
            file.Write("new"u8.ToArray(), 0, 3);
        Assert.Equal("new", File.ReadAllText(path));
    }

    [Fact]
    public async Task Exclusive_create_does_not_replace()
    {
        await using var server = await StartWritableAsync();
        using var client = Connect(server);

        Assert.IsAssignableFrom<SshException>(Record.Exception(() => client.Open("/pub/hello.txt", FileMode.CreateNew, FileAccess.Write).Dispose()));
        Assert.Equal(TestServer.HelloContent, File.ReadAllText(Path.Combine(server.PubPath, "hello.txt")));
    }

    [Fact]
    public async Task Folders_are_created_renamed_and_removed()
    {
        await using var server = await StartWritableAsync();
        using var client = Connect(server);

        client.CreateDirectory("/pub/new");
        Upload(client, "/pub/new/a.txt", "a");
        client.RenameFile("/pub/new", "/pub/renamed");
        Assert.True(File.Exists(Path.Combine(server.PubPath, "renamed", "a.txt")));

        Assert.IsAssignableFrom<SshException>(Record.Exception(() => client.DeleteDirectory("/pub/renamed"))); // not empty
        client.DeleteFile("/pub/renamed/a.txt");
        client.DeleteDirectory("/pub/renamed");
        Assert.False(Directory.Exists(Path.Combine(server.PubPath, "renamed")));

        Assert.IsAssignableFrom<SshException>(Record.Exception(() => client.CreateDirectory("/pub/sub"))); // exists
        Assert.IsAssignableFrom<SshException>(Record.Exception(() => client.RenameFile("/pub/sub", "/pub/sub/inner")));
    }

    [Fact]
    public async Task Rename_keeps_existing_files_and_posix_rename_replaces_them()
    {
        await using var server = await StartWritableAsync();
        using var client = Connect(server);
        Upload(client, "/pub/a.txt", "a");
        Upload(client, "/pub/b.txt", "b");

        Assert.IsAssignableFrom<SshException>(Record.Exception(() => client.RenameFile("/pub/a.txt", "/pub/b.txt")));
        Assert.Equal("b", File.ReadAllText(Path.Combine(server.PubPath, "b.txt")));

        client.RenameFile("/pub/a.txt", "/pub/b.txt", isPosix: true);
        Assert.Equal("a", File.ReadAllText(Path.Combine(server.PubPath, "b.txt")));
        Assert.False(File.Exists(Path.Combine(server.PubPath, "a.txt")));

        client.RenameFile("/pub/b.txt", "/pub/sub/moved.txt");
        Assert.Equal("a", File.ReadAllText(Path.Combine(server.PubPath, "sub", "moved.txt")));
    }

    [Fact]
    public async Task Modification_time_can_be_set()
    {
        await using var server = await StartWritableAsync();
        using var client = Connect(server);
        var time = new DateTime(2001, 2, 3, 4, 5, 6, DateTimeKind.Utc);

        Upload(client, "/pub/timed.txt", "t");
        client.SetLastWriteTimeUtc("/pub/timed.txt", time);
        client.SetLastWriteTimeUtc("/pub/sub", time);

        Assert.Equal(time, File.GetLastWriteTimeUtc(Path.Combine(server.PubPath, "timed.txt")));
        Assert.Equal(time, Directory.GetLastWriteTimeUtc(Path.Combine(server.PubPath, "sub")));
        Assert.Equal(time, client.GetLastWriteTimeUtc("/pub/timed.txt"));
    }

    [Theory]
    [InlineData("/pub")]
    [InlineData("/docs")]
    [InlineData("/docs/single.txt")]
    public async Task Shares_themselves_cannot_be_changed(string path)
    {
        await using var server = await StartWritableAsync();
        using var client = Connect(server);

        AssertDenied(() => client.RenameFile(path, path + "2"));
        if (client.GetAttributes(path).IsDirectory) AssertDenied(() => client.DeleteDirectory(path));
        else AssertDenied(() => client.DeleteFile(path));
        AssertDenied(() => Upload(client, "/new.txt", "x"));
        AssertDenied(() => Upload(client, "/docs/new.txt", "x"));
        AssertDenied(() => client.CreateDirectory("/newdir"));
        Assert.True(Directory.Exists(server.PubPath));
    }

    [Theory]
    [InlineData("/pub/a:b.txt")]
    [InlineData("/pub/con.txt")]
    [InlineData("/pub/bad?.txt")]
    [InlineData("/pub/trailing.")]
    public async Task Names_that_are_not_valid_everywhere_are_refused(string path)
    {
        await using var server = await StartWritableAsync();
        using var client = Connect(server);

        int before = Directory.GetFileSystemEntries(server.PubPath).Length;

        Assert.NotNull(Record.Exception(() => Upload(client, path, "x")));
        Assert.Equal(before, Directory.GetFileSystemEntries(server.PubPath).Length);
    }

    [Fact]
    public async Task Changes_outside_the_shares_are_refused()
    {
        await using var server = await StartWritableAsync();
        using var client = Connect(server);

        Assert.NotNull(Record.Exception(() => Upload(client, "/pub/../evil.txt", "x")));
        Assert.NotNull(Record.Exception(() => client.RenameFile("/pub/hello.txt", "/pub/../../evil.txt")));
        Assert.False(File.Exists(server.Temp.File("evil.txt")));
        Assert.False(File.Exists(Path.Combine(Path.GetDirectoryName(server.Temp.Path)!, "evil.txt")));
        Assert.Equal(TestServer.SecretContent, File.ReadAllText(server.Temp.File("secret.txt")));
    }

    [Fact]
    public async Task Write_setting_applies_without_a_restart()
    {
        await using var server = await StartAsync();
        using var client = Connect(server);
        AssertDenied(() => Upload(client, "/pub/new.txt", "x"));

        var settings = server.Settings.Clone();
        settings.SftpAllowWrite = true;
        server.Host.ApplySettings(settings);

        Upload(client, "/pub/new.txt", "x");
        Assert.True(File.Exists(Path.Combine(server.PubPath, "new.txt")));
    }

    // ---- Connections ------------------------------------------------------------------------------------

    [Fact]
    public async Task Addresses_that_are_not_allowed_cannot_connect()
    {
        await using var server = await StartAsync(s =>
        {
            s.Access = AccessMode.AllowList;
            s.AllowedAddresses = "10.0.0.0/8";
        });
        server.Host.Access.LoopbackAlwaysAllowed = false;
        using var client = server.CreateSftpClient("user", "secret");

        Assert.ThrowsAny<Exception>(client.Connect);
        Assert.False(client.IsConnected);
    }

    [Fact]
    public async Task Connection_limit_is_kept()
    {
        await using var server = await StartAsync(s => s.SftpMaxConnections = 1);
        using var first = Connect(server);
        using var second = server.CreateSftpClient("user", "secret");

        Assert.ThrowsAny<Exception>(second.Connect);
        Assert.Equal(TestServer.HelloContent, ReadText(first, "/pub/hello.txt"));
    }

    [Fact]
    public async Task Stopping_the_server_disconnects_clients()
    {
        await using var server = await StartAsync();
        using var client = Connect(server);
        Assert.Equal(1, server.Host.Stats.SftpConnections);

        await server.Host.StopSftpAsync();

        Assert.ThrowsAny<Exception>(() => client.ListDirectory("/pub"));
        Assert.Equal(ServerState.Stopped, server.Host.SftpState);
        for (int i = 0; i < 50 && server.Host.Stats.SftpConnections > 0; i++) await Task.Delay(100);
        Assert.Equal(0, server.Host.Stats.SftpConnections);
    }

    [Fact]
    public async Task Downloads_and_uploads_are_logged()
    {
        await using var server = await StartWritableAsync();
        var logged = new List<string>();
        server.Host.LogWritten += e => { lock (logged) logged.Add(e.Message); };
        using var client = Connect(server);

        ReadText(client, "/pub/hello.txt");
        Upload(client, "/pub/up.txt", "up");
        client.DeleteFile("/pub/up.txt");

        lock (logged)
        {
            Assert.Contains(logged, m => m.StartsWith("GET /pub/hello.txt"));
            Assert.Contains(logged, m => m.StartsWith("PUT /pub/up.txt"));
            Assert.Contains(logged, m => m.StartsWith("DELETE /pub/up.txt"));
        }
    }
}
