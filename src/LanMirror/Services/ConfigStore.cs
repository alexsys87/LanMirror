using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Windows.Threading;
using LanMirror.Core.Models;
using LanMirror.Localization;

namespace LanMirror.Services;

public enum AppTheme
{
    System,
    Light,
    Dark,
}

/// <summary>Settings of the desktop application itself (UI, tray, startup).</summary>
public sealed class AppSettings
{
    public string Language { get; set; } = Loc.DefaultLanguage;
    public AppTheme Theme { get; set; } = AppTheme.System;
    public bool StartWithWindows { get; set; }
    public bool StartMinimized { get; set; }
    public bool MinimizeToTray { get; set; } = true;
    public bool CloseToTray { get; set; } = true;
    public bool StartServersOnLaunch { get; set; } = true;
    public bool ShowNotifications { get; set; } = true;
    public bool LogToFile { get; set; }
    public int MaxLogEntries { get; set; } = 2000;
    public double WindowWidth { get; set; } = 1100;
    public double WindowHeight { get; set; } = 720;
    public bool TrayHintShown { get; set; }

    /// <summary>Ask GitHub for a new release at startup (at most about once a day).</summary>
    public bool CheckForUpdates { get; set; } = true;

    /// <summary>Also offer releases marked as pre-release on GitHub.</summary>
    public bool IncludePrereleaseUpdates { get; set; }

    /// <summary>Time of the last successful update check (UTC).</summary>
    public DateTimeOffset? LastUpdateCheck { get; set; }

    /// <summary>Tag of the newest release already announced by a notification.</summary>
    public string? AnnouncedUpdate { get; set; }
}

public sealed class AppConfig
{
    public int Version { get; set; } = 1;
    public AppSettings App { get; set; } = new();
    public ServerSettings Server { get; set; } = new();
    public List<ShareNode> Shares { get; set; } = [];
}

/// <summary>
/// Loads and saves <see cref="AppConfig"/> as JSON. Location: %AppData%\LanMirror\config.json,
/// or next to the executable if a file named "portable" exists there (portable mode).
/// Passwords are encrypted with Windows DPAPI (current user).
/// </summary>
public sealed class ConfigStore
{
    private const string ProtectedPrefix = "dpapi:";

    private static readonly JsonSerializerOptions Json = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.Never,
        Converters = { new JsonStringEnumConverter() },
    };

    private readonly DispatcherTimer _saveTimer;

    public ConfigStore()
    {
        string exeDir = AppContext.BaseDirectory;
        bool portable = File.Exists(Path.Combine(exeDir, "portable")) || File.Exists(Path.Combine(exeDir, "portable.txt"));
        DataDirectory = portable
            ? Path.Combine(exeDir, "data")
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "LanMirror");
        IsPortable = portable;
        ConfigPath = Path.Combine(DataDirectory, "config.json");
        LogDirectory = Path.Combine(DataDirectory, "logs");

        _saveTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(600) };
        _saveTimer.Tick += (_, _) =>
        {
            _saveTimer.Stop();
            Save();
        };
    }

    public AppConfig Config { get; private set; } = new();
    public string DataDirectory { get; }
    public string ConfigPath { get; }
    public string LogDirectory { get; }
    public bool IsPortable { get; }

    public void Load()
    {
        try
        {
            if (File.Exists(ConfigPath))
            {
                var cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(ConfigPath), Json) ?? new AppConfig();
                cfg.App ??= new AppSettings();
                cfg.Server ??= new ServerSettings();
                cfg.Shares ??= [];
                cfg.Server.HttpPassword = Unprotect(cfg.Server.HttpPassword);
                cfg.Server.FtpPassword = Unprotect(cfg.Server.FtpPassword);
                cfg.Server.SftpPassword = Unprotect(cfg.Server.SftpPassword);
                Config = cfg;
                return;
            }
        }
        catch (Exception)
        {
            // Corrupted file: keep a copy for the user and start with defaults.
            try { File.Copy(ConfigPath, ConfigPath + ".broken", overwrite: true); } catch { }
        }

        Config = new AppConfig();
    }

    /// <summary>Schedules a save (debounced) — call after every change.</summary>
    public void SaveSoon()
    {
        _saveTimer.Stop();
        _saveTimer.Start();
    }

    public void Save()
    {
        _saveTimer.Stop();
        try
        {
            Directory.CreateDirectory(DataDirectory);
            var copy = new AppConfig
            {
                Version = Config.Version,
                App = Config.App,
                Server = Config.Server.Clone(),
                Shares = Config.Shares,
            };
            copy.Server.HttpPassword = Protect(Config.Server.HttpPassword);
            copy.Server.FtpPassword = Protect(Config.Server.FtpPassword);
            copy.Server.SftpPassword = Protect(Config.Server.SftpPassword);

            string tmp = ConfigPath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(copy, Json), Encoding.UTF8);
            File.Move(tmp, ConfigPath, overwrite: true);
        }
        catch (Exception ex)
        {
            App.ReportError(ex, silent: true);
        }
    }

    public void Reset()
    {
        var shares = Config.Shares;
        Config = new AppConfig { Shares = shares };
        Save();
    }

    private static string Protect(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        try
        {
            byte[] data = ProtectedData.Protect(Encoding.UTF8.GetBytes(value), null, DataProtectionScope.CurrentUser);
            return ProtectedPrefix + Convert.ToBase64String(data);
        }
        catch
        {
            return value;
        }
    }

    private static string Unprotect(string? value)
    {
        if (string.IsNullOrEmpty(value)) return "";
        if (!value.StartsWith(ProtectedPrefix, StringComparison.Ordinal)) return value;
        try
        {
            byte[] data = ProtectedData.Unprotect(Convert.FromBase64String(value[ProtectedPrefix.Length..]), null, DataProtectionScope.CurrentUser);
            return Encoding.UTF8.GetString(data);
        }
        catch
        {
            return ""; // config copied from another user / PC
        }
    }
}
