// Headless LanMirror: shares paths over HTTP and FTP without the GUI (works on Windows, Linux and macOS).
// Usage: lanmirror [--http 8080] [--ftp 2121] [--bind *] [--lang en|ru] [--user u --password p] [--upload] <path> [<path> ...]
//        Without paths the current folder is shared.
//        A path can be given as "virtual/folder=C:\real\path" to put it into a virtual folder.
using LanMirror.Core.Models;
using LanMirror.Core.Services;

var settings = new ServerSettings();
var roots = new List<ShareNode>();
bool pathsGiven = false;
bool showQr = false;

for (int i = 0; i < args.Length; i++)
{
    string a = args[i];
    string Next() => i + 1 < args.Length ? args[++i] : throw new ArgumentException($"Missing value for {a}");
    switch (a)
    {
        case "--http": settings.HttpPort = int.Parse(Next()); break;
        case "--ftp": settings.FtpPort = int.Parse(Next()); break;
        case "--no-http": settings.HttpEnabled = false; break;
        case "--no-ftp": settings.FtpEnabled = false; break;
        case "--bind": settings.BindAddress = Next(); break;
        case "--name": settings.ServerName = Next(); break;
        case "--lang": WebText.Language = Next(); break;
        case "--user": settings.HttpUser = settings.FtpUser = Next(); break;
        case "--password":
            settings.HttpPassword = settings.FtpPassword = Next();
            settings.HttpRequireAuth = true;
            settings.FtpAllowAnonymous = false;
            break;
        case "--limit": settings.SpeedLimitPerConnectionKBps = int.Parse(Next()); break;
        case "--total-limit": settings.SpeedLimitTotalKBps = int.Parse(Next()); break;
        case "--pasv": var r = Next().Split('-'); settings.FtpPassivePortMin = int.Parse(r[0]); settings.FtpPassivePortMax = int.Parse(r[1]); break;
        case "--pasv-address": settings.FtpPassiveAddress = Next(); break;
        case "--hidden": settings.ShowHiddenFiles = true; break;
        case "--upload": settings.HttpAllowUpload = true; break;
        case "--max-upload": settings.HttpAllowUpload = true; settings.HttpMaxUploadMB = int.Parse(Next()); break;
        case "--webdav": settings.WebDavEnabled = true; break;
        case "--access":
            settings.Access = Next().ToLowerInvariant() switch
            {
                "anyone" or "all" => AccessMode.Anyone,
                "local" or "lan" => AccessMode.LocalNetwork,
                "list" => AccessMode.AllowList,
                var v => throw new ArgumentException($"Unknown --access value: {v} (anyone, local or list)"),
            };
            break;
        case "--allow":
            settings.AllowedAddresses = Next();
            AccessFilter.Parse(settings.AllowedAddresses, out var invalid);
            if (invalid.Count > 0) throw new ArgumentException($"Not an address or subnet: {string.Join(", ", invalid)}");
            break;
        case "--webdav-write": settings.WebDavEnabled = settings.WebDavAllowWrite = true; break;
        case "--qr": showQr = true; break;
        case "-h" or "--help":
            Console.WriteLine("lanmirror [--http 8080] [--ftp 2121] [--no-http] [--no-ftp] [--bind *] [--name LanMirror] [--lang en|ru] [--user u --password p]");
            Console.WriteLine("          [--limit KBps] [--total-limit KBps] [--pasv 50000-50100] [--pasv-address host] [--hidden] [--qr]");
            Console.WriteLine("          [--upload] [--max-upload MB] [--webdav] [--webdav-write] [--access local|list|anyone] [--allow list]");
            Console.WriteLine("          [virtual/dir=]<path> ...");
            Console.WriteLine("  --upload          let visitors upload files into the shared folders (HTTP; existing files are never overwritten)");
            Console.WriteLine("  --max-upload MB   largest file that can be uploaded (implies --upload)");
            Console.WriteLine("  --webdav          WebDAV on the HTTP port, read-only (rclone, Explorer, Finder, file managers)");
            Console.WriteLine("  --webdav-write    WebDAV with changes: create, replace, delete, rename, move and copy");
            Console.WriteLine("  --access local    who may connect: local = the local network (default), list = only --allow,");
            Console.WriteLine("                    anyone = any address (Internet). This computer is always allowed.");
            Console.WriteLine("  --allow list      addresses and subnets, e.g. \"192.168.1.20,100.64.0.0/10\" (added to local, or the only ones)");
            return 0;
        default: pathsGiven = true; AddPath(a); break;
    }
}

if (!pathsGiven) AddPath(Environment.CurrentDirectory);
if (roots.Count == 0)
{
    // Never fall back to the current folder when the given paths are missing: it may be the program's own folder.
    Console.Error.WriteLine("Nothing to share.");
    return 2;
}

await using var host = new ServerHost();
host.LogWritten += e => Console.WriteLine($"{e.Time:HH:mm:ss} [{e.Source}] {e.Level,-7} {e.Client,-15} {e.Message}");
host.ApplySettings(settings);
host.UpdateShares(roots);
await host.StartAsync();

var urls = new List<string>();
foreach (var h in NetworkInfo.GetReachableHosts(settings.BindAddress))
{
    if (host.HttpState == ServerState.Running) urls.Add($"http://{h}:{settings.HttpPort}/");
    if (host.FtpState == ServerState.Running) urls.Add($"ftp://{h}:{settings.FtpPort}/");
}
foreach (var url in urls) Console.WriteLine($"  {url}");
if (!host.IsAnyRunning) return 1;

// The first address is the best one to open from a phone (see NetworkInfo.GetReachableHosts).
if (showQr && urls.Count > 0)
{
    Console.OutputEncoding = System.Text.Encoding.UTF8;
    Console.WriteLine();
    Console.Write(QrCode.ToText(QrCode.Create(urls[0])));
    Console.WriteLine($"  {urls[0]}");
}

var done = new TaskCompletionSource();
Console.CancelKeyPress += (_, e) => { e.Cancel = true; done.TrySetResult(); };
using var sigterm = System.Runtime.InteropServices.PosixSignalRegistration.Create(
    System.Runtime.InteropServices.PosixSignal.SIGTERM, ctx => { ctx.Cancel = true; done.TrySetResult(); });
await done.Task;
return 0;

void AddPath(string spec)
{
    string? virtualDir = null;
    string path = spec;
    int eq = spec.IndexOf('=');
    if (eq > 0 && !File.Exists(spec) && !Directory.Exists(spec))
    {
        virtualDir = spec[..eq];
        path = spec[(eq + 1)..];
    }
    if (!File.Exists(path) && !Directory.Exists(path))
    {
        Console.Error.WriteLine($"Not found: {path}");
        return;
    }

    var list = roots;
    if (virtualDir is not null)
    {
        foreach (var seg in virtualDir.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            var folder = list.FirstOrDefault(n => n.Kind == ShareNodeKind.VirtualFolder && n.Name.Equals(seg, StringComparison.OrdinalIgnoreCase));
            if (folder is null)
            {
                folder = ShareNode.CreateVirtualFolder(seg);
                list.Add(folder);
            }
            list = folder.Children;
        }
    }
    var node = ShareNode.FromPath(path);
    node.Name = NameRules.MakeUnique(node.Name, list.Select(n => n.Name));
    list.Add(node);
}
