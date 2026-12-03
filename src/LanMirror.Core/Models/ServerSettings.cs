using LanMirror.Core.Services;

namespace LanMirror.Core.Models;

/// <summary>Settings that affect the HTTP, FTP and SFTP servers.</summary>
public sealed class ServerSettings
{
    // ---- Common -------------------------------------------------------------

    /// <summary>
    /// "*" = all interfaces (IPv4 + IPv6), "0.0.0.0" = all IPv4, "127.0.0.1" = this PC only,
    /// or a specific local IP address.
    /// </summary>
    public string BindAddress { get; set; } = "*";

    /// <summary>Shown in page titles and in the FTP greeting.</summary>
    public string ServerName { get; set; } = "LanMirror";

    public bool ShowHiddenFiles { get; set; }

    /// <summary>
    /// Who may connect to the HTTP, WebDAV, FTP and SFTP servers. The local network by default: a forwarded port does not
    /// open the shares to the whole Internet by accident. This PC itself is always allowed.
    /// </summary>
    public AccessMode Access { get; set; } = AccessMode.LocalNetwork;

    /// <summary>
    /// Addresses and subnets ("192.168.1.20, 100.64.0.0/10"): added to the local network in
    /// <see cref="AccessMode.LocalNetwork"/>, the only allowed ones in <see cref="AccessMode.AllowList"/>.
    /// </summary>
    public string AllowedAddresses { get; set; } = "";

    /// <summary>Per-download speed limit in KB/s, 0 = unlimited.</summary>
    public int SpeedLimitPerConnectionKBps { get; set; }

    /// <summary>Total speed limit for all downloads in KB/s, 0 = unlimited.</summary>
    public int SpeedLimitTotalKBps { get; set; }

    // ---- HTTP ---------------------------------------------------------------

    public bool HttpEnabled { get; set; } = true;
    public int HttpPort { get; set; } = 8080;
    public bool HttpDirectoryListing { get; set; } = true;
    public bool HttpAllowZip { get; set; } = true;
    public bool HttpServeIndexHtml { get; set; }
    public bool HttpRequireAuth { get; set; }
    public string HttpUser { get; set; } = "user";
    public string HttpPassword { get; set; } = "";
    public int HttpMaxConnections { get; set; } = 200;

    /// <summary>
    /// Lets visitors upload files into shared folders on disk (form on the listing page, POST, PUT).
    /// Existing files are never overwritten. Off by default: anyone who can open the pages could write to the disk.
    /// </summary>
    public bool HttpAllowUpload { get; set; }

    /// <summary>Largest file that can be uploaded, in MB. 0 = no limit.</summary>
    public int HttpMaxUploadMB { get; set; }

    /// <summary>
    /// WebDAV on the HTTP port (the same addresses): folders can be mounted as a drive or used by rclone,
    /// Windows Explorer, macOS Finder and file managers. Read-only unless <see cref="WebDavAllowWrite"/> is set.
    /// </summary>
    public bool WebDavEnabled { get; set; }

    /// <summary>
    /// Lets WebDAV clients change the shared folders on disk: create, replace, delete, rename, move and copy files
    /// and folders. The shared entries themselves (configured in the program) cannot be changed.
    /// </summary>
    public bool WebDavAllowWrite { get; set; }

    // ---- FTP ----------------------------------------------------------------

    public bool FtpEnabled { get; set; } = true;
    public int FtpPort { get; set; } = 2121;
    public int FtpPassivePortMin { get; set; } = 50000;
    public int FtpPassivePortMax { get; set; } = 50100;

    /// <summary>Address announced in PASV replies (for NAT / port forwarding). Empty = automatic.</summary>
    public string FtpPassiveAddress { get; set; } = "";

    public bool FtpAllowAnonymous { get; set; } = true;
    public string FtpUser { get; set; } = "user";
    public string FtpPassword { get; set; } = "";
    public int FtpMaxConnections { get; set; } = 50;
    public int FtpIdleTimeoutSeconds { get; set; } = 300;

    // ---- SFTP ---------------------------------------------------------------

    /// <summary>
    /// SFTP (file transfer over SSH): encrypted access for WinSCP, FileZilla, rclone, ssh/sftp and file managers.
    /// Off by default. Read-only unless <see cref="SftpAllowWrite"/> is set.
    /// </summary>
    public bool SftpEnabled { get; set; }

    public int SftpPort { get; set; } = 2222;

    /// <summary>Any user name and password is accepted, with read-only access.</summary>
    public bool SftpAllowAnonymous { get; set; }

    public string SftpUser { get; set; } = "user";
    public string SftpPassword { get; set; } = "";

    /// <summary>
    /// Lets the user (never an anonymous one) change the shared folders on disk: upload, replace, delete, rename
    /// files and folders. The shared entries themselves (configured in the program) cannot be changed.
    /// </summary>
    public bool SftpAllowWrite { get; set; }

    public int SftpMaxConnections { get; set; } = 50;

    public ServerSettings Clone() => (ServerSettings)MemberwiseClone();

    /// <summary>True if switching from <paramref name="other"/> to this requires restarting the HTTP server.</summary>
    public bool HttpRestartNeeded(ServerSettings other) =>
        BindAddress != other.BindAddress || HttpPort != other.HttpPort || HttpMaxConnections != other.HttpMaxConnections;

    /// <summary>True if switching from <paramref name="other"/> to this requires restarting the FTP server.</summary>
    public bool FtpRestartNeeded(ServerSettings other) =>
        BindAddress != other.BindAddress || FtpPort != other.FtpPort;

    /// <summary>True if switching from <paramref name="other"/> to this requires restarting the SFTP server.</summary>
    public bool SftpRestartNeeded(ServerSettings other) =>
        BindAddress != other.BindAddress || SftpPort != other.SftpPort;
}
