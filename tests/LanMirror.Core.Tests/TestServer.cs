using System.Net;
using System.Net.Sockets;
using LanMirror.Core.Models;
using LanMirror.Core.Services;

namespace LanMirror.Core.Tests;

/// <summary>
/// A <see cref="ServerHost"/> on free loopback ports with a test folder layout:
/// <code>
/// {Temp}/secret.txt                 outside of every share
/// {Temp}/pub/hello.txt               shared as /pub
/// {Temp}/pub/data.bin                (256 known bytes, repeated)
/// {Temp}/pub/sub/nested.txt
/// {Temp}/pub/Документы/отчёт.txt
/// {Temp}/single.txt                 shared as /docs/single.txt (virtual folder "docs")
/// </code>
/// </summary>
internal sealed class TestServer : IAsyncDisposable
{
    public const string SecretContent = "TOP SECRET: must never be served";
    public const string HelloContent = "Hello, LanMirror!";

    private TestServer(TempDir temp, ServerHost host, ServerSettings settings)
    {
        Temp = temp;
        Host = host;
        Settings = settings;
    }

    public TempDir Temp { get; }

    public ServerHost Host { get; }

    public ServerSettings Settings { get; }

    public string PubPath => Temp.File("pub");

    public byte[] Data { get; } = Enumerable.Range(0, 64 * 1024).Select(i => (byte)(i * 7 % 256)).ToArray();

    public Uri BaseUri => new($"http://127.0.0.1:{Settings.HttpPort}/");

    public static async Task<TestServer> StartAsync(Action<ServerSettings>? configure = null, Action<string, List<ShareNode>>? shares = null)
    {
        var temp = new TempDir();
        int passivePort = FreePort();
        var settings = new ServerSettings
        {
            BindAddress = "127.0.0.1",
            HttpPort = FreePort(),
            FtpPort = FreePort(),
            // A one-port range: when that port is busy the server lets the OS choose one.
            FtpPassivePortMin = passivePort,
            FtpPassivePortMax = passivePort,
            FtpIdleTimeoutSeconds = 60,
            ServerName = "TestMirror",
        };
        configure?.Invoke(settings);

        var host = new ServerHost();
        var server = new TestServer(temp, host, settings);
        try
        {
            server.CreateLayout();
            var roots = new List<ShareNode>
            {
                ShareNode.FromPath(server.PubPath),
                new()
                {
                    Name = "docs",
                    Kind = ShareNodeKind.VirtualFolder,
                    Children = [ShareNode.FromPath(temp.File("single.txt"))],
                },
            };
            shares?.Invoke(temp.Path, roots);

            host.ApplySettings(settings);
            host.UpdateShares(roots);
            await host.StartAsync();
            if (settings.HttpEnabled) Assert.True(host.HttpState == ServerState.Running, host.HttpError);
            if (settings.FtpEnabled) Assert.True(host.FtpState == ServerState.Running, host.FtpError);
            return server;
        }
        catch
        {
            await server.DisposeAsync();
            throw;
        }
    }

    private void CreateLayout()
    {
        System.IO.File.WriteAllText(Temp.File("secret.txt"), SecretContent);
        System.IO.File.WriteAllText(Temp.File("single.txt"), "single file");
        Directory.CreateDirectory(Path.Combine(PubPath, "sub"));
        Directory.CreateDirectory(Path.Combine(PubPath, "Документы"));
        System.IO.File.WriteAllText(Path.Combine(PubPath, "hello.txt"), HelloContent);
        System.IO.File.WriteAllBytes(Path.Combine(PubPath, "data.bin"), Data);
        System.IO.File.WriteAllText(Path.Combine(PubPath, "sub", "nested.txt"), "nested");
        System.IO.File.WriteAllText(Path.Combine(PubPath, "Документы", "отчёт.txt"), "отчёт");
    }

    public HttpClient CreateHttpClient() => new(new SocketsHttpHandler { AllowAutoRedirect = false, UseProxy = false })
    {
        BaseAddress = BaseUri,
        Timeout = TimeSpan.FromMinutes(5),
    };

    public static int FreePort()
    {
        using var l = new TcpListener(IPAddress.Loopback, 0);
        l.Start();
        return ((IPEndPoint)l.LocalEndpoint).Port;
    }

    public async ValueTask DisposeAsync()
    {
        await Host.DisposeAsync();
        Temp.Dispose();
    }
}
