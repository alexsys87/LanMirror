using System.Security.Cryptography;
using Microsoft.DevTunnels.Ssh;
using Microsoft.DevTunnels.Ssh.Algorithms;
using Microsoft.DevTunnels.Ssh.Keys;

namespace LanMirror.Core.Sftp;

/// <summary>
/// The SSH host key of the SFTP server. It is created once and kept in a file (OpenSSH format), so clients that
/// trusted the server on the first connection keep trusting it.
/// </summary>
internal static class SftpHostKey
{
    /// <summary>
    /// Reads the key from <paramref name="path"/>, or creates one and saves it there. Without a path, or when the
    /// file cannot be written, the key lives only as long as the program (<paramref name="warn"/> is told why).
    /// </summary>
    public static IKeyPair LoadOrCreate(string? path, Action<string> warn)
    {
        if (path is not null && File.Exists(path))
        {
            try
            {
                var key = KeyPair.ImportKeyFile(path, null, KeyFormat.Default, KeyEncoding.Default);
                if (key.HasPrivateKey) return key;
                warn($"{path}: not a private key, a new one is created");
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or CryptographicException or FormatException or InvalidOperationException)
            {
                warn($"{path}: {ex.Message}; a new key is created");
            }
        }

        var created = SshAlgorithms.PublicKey.ECDsaSha2Nistp256!.GenerateKeyPair();
        created.Comment = "LanMirror";
        if (path is not null)
        {
            try
            {
                Save(created, path);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
            {
                warn($"{path}: {ex.Message}; the key changes after a restart");
            }
        }
        return created;
    }

    private static void Save(IKeyPair key, string path)
    {
        string text = KeyPair.ExportPrivateKey(key, null, KeyFormat.OpenSsh, KeyEncoding.Pem);
        Directory.CreateDirectory(Path.GetDirectoryName(Path.GetFullPath(path))!);
        string temp = path + ".tmp";
        var options = new FileStreamOptions { Mode = FileMode.Create, Access = FileAccess.Write, Share = FileShare.None };
        // Only the owner may read the private key (OpenSSH refuses keys that others can read).
        if (!OperatingSystem.IsWindows()) options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
        using (var fs = new FileStream(temp, options))
        using (var writer = new StreamWriter(fs))
        {
            writer.Write(text);
        }
        File.Move(temp, path, overwrite: true);
    }

    /// <summary>The fingerprint that clients show on the first connection, as OpenSSH writes it: "SHA256:…".</summary>
    public static string Fingerprint(IKeyPair key)
    {
        byte[] blob = key.GetPublicKeyBytes(key.KeyAlgorithmName).ToArray();
        return "SHA256:" + Convert.ToBase64String(SHA256.HashData(blob)).TrimEnd('=');
    }

    /// <summary>The public key line ("ecdsa-sha2-nistp256 AAAA…") for a client's known_hosts file.</summary>
    public static string PublicKeyLine(IKeyPair key) =>
        KeyPair.ExportPublicKey(key, KeyFormat.Ssh, KeyEncoding.SshBase64).Trim();
}
