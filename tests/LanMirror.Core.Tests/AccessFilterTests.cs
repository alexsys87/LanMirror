using System.Net;
using System.Net.Sockets;
using System.Text;
using LanMirror.Core.Models;
using LanMirror.Core.Services;

namespace LanMirror.Core.Tests;

public sealed class AccessFilterTests
{
    private static AccessFilter Filter(AccessMode mode, string list = "")
    {
        var filter = new AccessFilter();
        filter.Apply(new ServerSettings { Access = mode, AllowedAddresses = list });
        return filter;
    }

    [Fact]
    public void Local_network_is_the_default()
    {
        Assert.Equal(AccessMode.LocalNetwork, new ServerSettings().Access);
    }

    [Theory]
    [InlineData("192.168.1.20")]
    [InlineData("10.20.30.40")]
    [InlineData("172.16.0.1")]
    [InlineData("172.31.255.254")]
    [InlineData("169.254.10.10")]
    [InlineData("fd12:3456::1")]
    [InlineData("fe80::1")]
    [InlineData("::ffff:192.168.0.5")]
    public void Local_network_allows_private_addresses(string address)
    {
        Assert.True(Filter(AccessMode.LocalNetwork).IsAllowed(IPAddress.Parse(address)));
    }

    [Theory]
    [InlineData("8.8.8.8")]
    [InlineData("172.32.0.1")]
    [InlineData("100.64.0.1")]
    [InlineData("2001:4860:4860::8888")]
    [InlineData("::ffff:8.8.8.8")]
    public void Local_network_refuses_internet_addresses(string address)
    {
        Assert.False(Filter(AccessMode.LocalNetwork).IsAllowed(IPAddress.Parse(address)));
    }

    [Fact]
    public void The_list_extends_the_local_network()
    {
        var filter = Filter(AccessMode.LocalNetwork, "100.64.0.0/10, 8.8.8.8");

        Assert.True(filter.IsAllowed(IPAddress.Parse("100.100.1.2")));
        Assert.True(filter.IsAllowed(IPAddress.Parse("8.8.8.8")));
        Assert.True(filter.IsAllowed(IPAddress.Parse("192.168.1.1")));
        Assert.False(filter.IsAllowed(IPAddress.Parse("8.8.4.4")));
    }

    [Fact]
    public void Allow_list_allows_only_its_addresses_and_this_pc()
    {
        var filter = Filter(AccessMode.AllowList, "192.168.1.0/24\n2001:db8::/32; 203.0.113.7");

        Assert.True(filter.IsAllowed(IPAddress.Parse("192.168.1.200")));
        Assert.True(filter.IsAllowed(IPAddress.Parse("::ffff:192.168.1.5")));
        Assert.True(filter.IsAllowed(IPAddress.Parse("2001:db8:1::5")));
        Assert.True(filter.IsAllowed(IPAddress.Parse("203.0.113.7")));
        Assert.True(filter.IsAllowed(IPAddress.Loopback));
        Assert.True(filter.IsAllowed(IPAddress.IPv6Loopback));
        Assert.False(filter.IsAllowed(IPAddress.Parse("192.168.2.1")));
        Assert.False(filter.IsAllowed(IPAddress.Parse("10.0.0.1")));
        Assert.False(filter.IsAllowed(IPAddress.Parse("203.0.113.8")));
    }

    [Fact]
    public void Anyone_allows_everything()
    {
        var filter = Filter(AccessMode.Anyone, "10.0.0.1");

        Assert.True(filter.IsAllowed(IPAddress.Parse("8.8.8.8")));
        Assert.True(filter.IsAllowed(IPAddress.Parse("2001:4860:4860::8888")));
    }

    [Fact]
    public void Parse_accepts_host_bits_and_reports_bad_entries()
    {
        var networks = AccessFilter.Parse("192.168.1.5/24, 10.1.2.3, fe80::1%7/64, 1.2.3.4/33, 1.2.3, nonsense, 300.1.1.1, ::/0", out var invalid);

        Assert.Equal(["192.168.1.0/24", "10.1.2.3/32", "fe80::/64", "::/0"], networks.Select(n => n.ToString()));
        Assert.Equal(["1.2.3.4/33", "1.2.3", "nonsense", "300.1.1.1"], invalid);
        Assert.Empty(AccessFilter.Parse("", out invalid));
        Assert.Empty(invalid);
    }

    [Fact]
    public void Refusals_are_reported_once_a_minute_per_address()
    {
        var filter = new AccessFilter();
        var a = IPAddress.Parse("8.8.8.8");

        Assert.True(filter.ShouldReport(a));
        Assert.False(filter.ShouldReport(a));
        Assert.True(filter.ShouldReport(IPAddress.Parse("8.8.4.4")));
    }

    // ---- The servers --------------------------------------------------------------------------------
    // The test clients connect from 127.0.0.1, which is always allowed; LoopbackAlwaysAllowed = false makes the
    // servers treat it like any other address.

    [Theory]
    [InlineData(AccessMode.LocalNetwork, "")]
    [InlineData(AccessMode.AllowList, "192.168.1.0/24")]
    public async Task Http_refuses_addresses_that_are_not_allowed(AccessMode mode, string list)
    {
        await using var server = await TestServer.StartAsync(s =>
        {
            s.FtpEnabled = false;
            s.Access = mode;
            s.AllowedAddresses = list;
            s.WebDavEnabled = true;
        });
        server.Host.Access.LoopbackAlwaysAllowed = false;
        var logged = new List<string>();
        server.Host.LogWritten += e => { lock (logged) logged.Add(e.Message); };
        using var http = server.CreateHttpClient();

        using var get = await http.GetAsync("pub/hello.txt");
        using var propfind = await http.SendAsync(new HttpRequestMessage(new HttpMethod("PROPFIND"), "pub/") { Headers = { { "Depth", "1" } } });
        using var options = await http.SendAsync(new HttpRequestMessage(HttpMethod.Options, ""));

        Assert.Equal(HttpStatusCode.Forbidden, get.StatusCode);
        Assert.DoesNotContain(TestServer.HelloContent, await get.Content.ReadAsStringAsync());
        Assert.Equal(HttpStatusCode.Forbidden, propfind.StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, options.StatusCode);
        lock (logged) Assert.Single(logged, m => m.Contains("refused") || m.Contains("отклонено"));
    }

    [Fact]
    public async Task Http_allows_addresses_in_the_list()
    {
        await using var server = await TestServer.StartAsync(s =>
        {
            s.FtpEnabled = false;
            s.Access = AccessMode.AllowList;
            s.AllowedAddresses = "127.0.0.0/8";
        });
        server.Host.Access.LoopbackAlwaysAllowed = false;
        using var http = server.CreateHttpClient();

        Assert.Equal(TestServer.HelloContent, await http.GetStringAsync("pub/hello.txt"));
    }

    [Fact]
    public async Task Access_settings_apply_without_a_restart()
    {
        await using var server = await TestServer.StartAsync(s => s.FtpEnabled = false);
        server.Host.Access.LoopbackAlwaysAllowed = false;
        using var http = server.CreateHttpClient();

        using var before = await http.GetAsync("pub/hello.txt");
        var settings = server.Settings.Clone();
        settings.Access = AccessMode.Anyone;
        server.Host.ApplySettings(settings);
        using var after = await http.GetAsync("pub/hello.txt");

        Assert.Equal(HttpStatusCode.Forbidden, before.StatusCode);
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
    }

    [Fact]
    public async Task Ftp_refuses_addresses_that_are_not_allowed()
    {
        await using var server = await TestServer.StartAsync(s =>
        {
            s.HttpEnabled = false;
            s.Access = AccessMode.AllowList;
            s.AllowedAddresses = "10.0.0.0/8";
        });
        server.Host.Access.LoopbackAlwaysAllowed = false;

        using var client = new TcpClient();
        await client.ConnectAsync(IPAddress.Loopback, server.Settings.FtpPort);
        using var reader = new StreamReader(client.GetStream(), Encoding.ASCII);
        string? greeting = await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10));

        Assert.StartsWith("421 ", greeting);
        Assert.Null(await reader.ReadLineAsync().WaitAsync(TimeSpan.FromSeconds(10)));
    }
}
