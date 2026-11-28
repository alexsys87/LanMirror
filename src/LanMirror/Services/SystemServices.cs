using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using Microsoft.Win32;
using Wpf.Ui.Appearance;
using Wpf.Ui.Controls;

namespace LanMirror.Services;

/// <summary>"Start with Windows" via HKCU\...\Run (no admin rights needed).</summary>
public static class AutostartService
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "LanMirror";
    public const string AutostartArgument = "--autostart";

    private static string Command => $"\"{Environment.ProcessPath}\" {AutostartArgument}";

    public static bool IsEnabled()
    {
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        return key?.GetValue(ValueName) is string;
    }

    public static void Set(bool enabled)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunKey, writable: true);
            if (enabled) key.SetValue(ValueName, Command);
            else key.DeleteValue(ValueName, throwOnMissingValue: false);
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
        }
    }

    /// <summary>Re-writes the entry if the program was moved to another folder.</summary>
    public static void Repair(bool enabled)
    {
        if (!enabled) return;
        using var key = Registry.CurrentUser.OpenSubKey(RunKey);
        if (key?.GetValue(ValueName) as string != Command) Set(true);
    }
}

public static class ThemeService
{
    private static AppTheme _current = AppTheme.System;
    private static bool _subscribed;

    public static void Apply(AppTheme theme)
    {
        _current = theme;
        if (!_subscribed)
        {
            SystemEvents.UserPreferenceChanged += OnUserPreferenceChanged;
            _subscribed = true;
        }

        switch (theme)
        {
            case AppTheme.Light:
                ApplicationThemeManager.Apply(ApplicationTheme.Light, WindowBackdropType.Mica, true);
                break;
            case AppTheme.Dark:
                ApplicationThemeManager.Apply(ApplicationTheme.Dark, WindowBackdropType.Mica, true);
                break;
            default:
                ApplicationThemeManager.ApplySystemTheme(true);
                break;
        }
    }

    private static void OnUserPreferenceChanged(object sender, UserPreferenceChangedEventArgs e)
    {
        if (_current != AppTheme.System) return;
        if (e.Category is not (UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)) return;
        Application.Current?.Dispatcher.BeginInvoke(() =>
        {
            var system = ApplicationThemeManager.GetSystemTheme();
            var wanted = system is SystemTheme.Dark or SystemTheme.HC1 or SystemTheme.HC2 or SystemTheme.HCBlack or SystemTheme.Glow or SystemTheme.CapturedMotion
                ? ApplicationTheme.Dark
                : ApplicationTheme.Light;
            if (ApplicationThemeManager.GetAppTheme() != wanted) ApplicationThemeManager.ApplySystemTheme(true);
        });
    }
}

/// <summary>One instance per user; a second launch brings the running window to front.</summary>
public sealed class SingleInstance : IDisposable
{
    private const string Name = "LanMirror-5E2B7C1A-SingleInstance";
    private Mutex? _mutex;
    private EventWaitHandle? _event;
    private RegisteredWaitHandle? _registration;

    public bool TryAcquire()
    {
        _mutex = new Mutex(true, @"Local\" + Name, out bool created);
        if (created)
        {
            _event = new EventWaitHandle(false, EventResetMode.AutoReset, @"Local\" + Name + "-Show");
            return true;
        }

        try
        {
            using var ev = EventWaitHandle.OpenExisting(@"Local\" + Name + "-Show");
            ev.Set();
        }
        catch
        {
            // The first instance is still starting up.
        }
        _mutex.Dispose();
        _mutex = null;
        return false;
    }

    public void OnActivationRequested(Action action)
    {
        if (_event is null) return;
        _registration = ThreadPool.RegisterWaitForSingleObject(_event, (_, _) => action(), null, Timeout.Infinite, false);
    }

    public void Dispose()
    {
        _registration?.Unregister(null);
        _event?.Dispose();
        if (_mutex is not null)
        {
            try { _mutex.ReleaseMutex(); } catch { }
            _mutex.Dispose();
        }
    }
}

public static class FirewallService
{
    private const string RuleName = "LanMirror";

    /// <summary>Adds an inbound "allow" rule for this executable (all ports, incl. FTP passive). Asks for elevation.</summary>
    public static bool AddRule()
    {
        string exe = Environment.ProcessPath ?? "";
        string args = $"/c netsh advfirewall firewall delete rule name=\"{RuleName}\" >nul 2>&1 & " +
                      $"netsh advfirewall firewall add rule name=\"{RuleName}\" dir=in action=allow program=\"{exe}\" enable=yes profile=any";
        try
        {
            using var p = Process.Start(new ProcessStartInfo("cmd.exe", args)
            {
                UseShellExecute = true,
                Verb = "runas",
                WindowStyle = ProcessWindowStyle.Hidden,
                CreateNoWindow = true,
            });
            if (p is null) return false;
            p.WaitForExit(30_000);
            return p.HasExited && p.ExitCode == 0;
        }
        catch (Win32Exception)
        {
            return false; // UAC prompt was cancelled
        }
    }
}

public static class Shell
{
    public static void Open(string target)
    {
        try
        {
            Process.Start(new ProcessStartInfo(target) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
        }
    }

    public static void OpenWith(string program, string argument)
    {
        try
        {
            Process.Start(new ProcessStartInfo(program, argument) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
        }
    }

    public static void ShowInExplorer(string path)
    {
        try
        {
            if (File.Exists(path)) Process.Start("explorer.exe", $"/select,\"{path}\"");
            else if (Directory.Exists(path)) Process.Start("explorer.exe", $"\"{path}\"");
        }
        catch (Exception ex)
        {
            App.ReportError(ex);
        }
    }

    public static bool CopyText(string text)
    {
        // The clipboard may be locked by another process for a moment.
        for (int i = 0; i < 5; i++)
        {
            try
            {
                Clipboard.SetDataObject(text, true);
                return true;
            }
            catch (System.Runtime.InteropServices.COMException)
            {
                Thread.Sleep(50);
            }
        }
        return false;
    }
}
