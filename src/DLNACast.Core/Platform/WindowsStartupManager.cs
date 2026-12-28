using System.Diagnostics;
using Microsoft.Win32;

namespace DLNACast.Core.Platform;

/// <summary>
/// Manages per-user Windows auto-start registration under HKCU\...\Run
/// without requiring administrator privileges.
/// </summary>
public static class WindowsStartupManager
{
    public const string RunRegistryKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    public const string ValueName = "MiPlayCast";
    public const string MinimizedArgument = "--minimized";

    public static string BuildCommandLine(string executablePath, bool startMinimized = true)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executablePath);
        var trimmed = executablePath.Trim().Trim('"');
        return startMinimized ? $"\"{trimmed}\" {MinimizedArgument}" : $"\"{trimmed}\"";
    }

    public static bool HasMinimizedArgument(IEnumerable<string> args)
    {
        ArgumentNullException.ThrowIfNull(args);
        foreach (var arg in args)
        {
            if (string.Equals(arg, MinimizedArgument, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(arg, "/minimized", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    public static string? ResolveCurrentExecutablePath()
    {
        var processPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(processPath) &&
            !processPath.EndsWith("dotnet.exe", StringComparison.OrdinalIgnoreCase))
        {
            return processPath;
        }
        try
        {
            var mainModule = Process.GetCurrentProcess().MainModule?.FileName;
            if (!string.IsNullOrWhiteSpace(mainModule) &&
                !mainModule.EndsWith("dotnet.exe", StringComparison.OrdinalIgnoreCase))
            {
                return mainModule;
            }
        }
        catch
        {
        }
        return null;
    }

    public static bool IsEnabled()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunRegistryKeyPath, writable: false);
            var existing = key?.GetValue(ValueName) as string;
            return !string.IsNullOrWhiteSpace(existing);
        }
        catch
        {
            return false;
        }
    }

    public static bool SetEnabled(bool enabled, string? executablePath = null, bool startMinimized = true)
    {
        try
        {
            using var key = Registry.CurrentUser.CreateSubKey(RunRegistryKeyPath, writable: true);
            if (key is null) return false;
            if (!enabled)
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
                return true;
            }

            var exe = executablePath ?? ResolveCurrentExecutablePath();
            if (string.IsNullOrWhiteSpace(exe)) return false;
            key.SetValue(ValueName, BuildCommandLine(exe, startMinimized), RegistryValueKind.String);
            return true;
        }
        catch
        {
            return false;
        }
    }
}
