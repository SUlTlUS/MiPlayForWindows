using System.ComponentModel;
using System.Diagnostics;
using Microsoft.Win32;

namespace DLNACast.Core.Platform;

[Flags]
public enum FirewallProfileMask
{
    None = 0,
    Domain = 1,
    Private = 2,
    Public = 4,
    LanProfiles = Private | Public,
    All = Domain | Private | Public,
}

public readonly record struct FirewallInboundCoverage(
    FirewallProfileMask EffectiveTcpProfiles,
    FirewallProfileMask EffectiveUdpProfiles)
{
    public bool IsLanInboundAllowed =>
        (EffectiveTcpProfiles & FirewallProfileMask.LanProfiles) == FirewallProfileMask.LanProfiles &&
        (EffectiveUdpProfiles & FirewallProfileMask.LanProfiles) == FirewallProfileMask.LanProfiles;
}

/// <summary>
/// Inspects and optionally repairs Windows Firewall inbound rules for the running
/// executable so reverse RTSP/TCP and UDP timer connections from MiPlay speakers
/// are not dropped when a LAN switches between Public and Private profiles.
/// </summary>
public static class WindowsFirewallHelper
{
    private const string FirewallRulesKeyPath =
        @"SYSTEM\CurrentControlSet\Services\SharedAccess\Parameters\FirewallPolicy\FirewallRules";

    private static readonly SemaphoreSlim RepairGate = new(1, 1);

    public static FirewallInboundCoverage InspectCurrentProcessInboundRules()
    {
        if (!OperatingSystem.IsWindows())
        {
            return new FirewallInboundCoverage(FirewallProfileMask.All, FirewallProfileMask.All);
        }

        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return new FirewallInboundCoverage(FirewallProfileMask.All, FirewallProfileMask.All);
        }

        try
        {
            using var key = Registry.LocalMachine.OpenSubKey(FirewallRulesKeyPath, writable: false);
            if (key is null)
            {
                return new FirewallInboundCoverage(FirewallProfileMask.All, FirewallProfileMask.All);
            }

            var values = new List<string>();
            foreach (var name in key.GetValueNames())
            {
                if (key.GetValue(name) is string raw && !string.IsNullOrEmpty(raw))
                {
                    values.Add(raw);
                }
            }

            return EvaluateExecutableInboundCoverage(values, exePath);
        }
        catch
        {
            // Never prevent startup if the registry key cannot be queried.
            return new FirewallInboundCoverage(FirewallProfileMask.All, FirewallProfileMask.All);
        }
    }

    public static FirewallInboundCoverage EvaluateExecutableInboundCoverage(
        IEnumerable<string> rawRegistryRuleValues,
        string executablePath)
    {
        ArgumentNullException.ThrowIfNull(rawRegistryRuleValues);
        if (string.IsNullOrWhiteSpace(executablePath))
        {
            return new FirewallInboundCoverage(FirewallProfileMask.None, FirewallProfileMask.None);
        }

        var targetExe = NormalizePath(executablePath);
        var allowedTcp = FirewallProfileMask.None;
        var allowedUdp = FirewallProfileMask.None;
        var blockedTcp = FirewallProfileMask.None;
        var blockedUdp = FirewallProfileMask.None;

        foreach (var raw in rawRegistryRuleValues)
        {
            if (string.IsNullOrWhiteSpace(raw)) continue;

            var active = false;
            var dirIn = false;
            bool? isAllow = null;
            string? app = null;
            string? protocol = null;
            var hasRestrictiveScope = false;
            var hasProfileToken = false;
            var profileMask = FirewallProfileMask.None;

            foreach (var token in raw.Split('|', StringSplitOptions.RemoveEmptyEntries))
            {
                var eq = token.IndexOf('=');
                if (eq <= 0) continue;

                var k = token.AsSpan(0, eq);
                var v = token.AsSpan(eq + 1);

                if (k.Equals("Active", StringComparison.OrdinalIgnoreCase))
                {
                    active = v.Equals("TRUE", StringComparison.OrdinalIgnoreCase);
                }
                else if (k.Equals("Dir", StringComparison.OrdinalIgnoreCase))
                {
                    dirIn = v.Equals("In", StringComparison.OrdinalIgnoreCase);
                }
                else if (k.Equals("Action", StringComparison.OrdinalIgnoreCase))
                {
                    if (v.Equals("Allow", StringComparison.OrdinalIgnoreCase)) isAllow = true;
                    else if (v.Equals("Block", StringComparison.OrdinalIgnoreCase)) isAllow = false;
                }
                else if (k.Equals("App", StringComparison.OrdinalIgnoreCase))
                {
                    app = v.ToString();
                }
                else if (k.Equals("Protocol", StringComparison.OrdinalIgnoreCase))
                {
                    protocol = v.ToString();
                }
                else if (k.Equals("Profile", StringComparison.OrdinalIgnoreCase))
                {
                    hasProfileToken = true;
                    if (v.Equals("Domain", StringComparison.OrdinalIgnoreCase))
                        profileMask |= FirewallProfileMask.Domain;
                    else if (v.Equals("Private", StringComparison.OrdinalIgnoreCase))
                        profileMask |= FirewallProfileMask.Private;
                    else if (v.Equals("Public", StringComparison.OrdinalIgnoreCase))
                        profileMask |= FirewallProfileMask.Public;
                    else if (v.Equals("Any", StringComparison.OrdinalIgnoreCase))
                        profileMask |= FirewallProfileMask.All;
                }
                else if (k.Equals("LPort", StringComparison.OrdinalIgnoreCase) &&
                         !v.Equals("Any", StringComparison.OrdinalIgnoreCase))
                {
                    hasRestrictiveScope = true;
                }
                else if (k.Equals("RA4", StringComparison.OrdinalIgnoreCase) &&
                         !v.Equals("Any", StringComparison.OrdinalIgnoreCase))
                {
                    hasRestrictiveScope = true;
                }
            }

            if (!active || !dirIn || isAllow is null || string.IsNullOrWhiteSpace(app))
            {
                continue;
            }

            if (!string.Equals(NormalizePath(app), targetExe, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (!hasProfileToken)
            {
                profileMask = FirewallProfileMask.All;
            }
            if (profileMask == FirewallProfileMask.None)
            {
                continue;
            }

            var coversTcp = string.IsNullOrEmpty(protocol)
                || string.Equals(protocol, "Any", StringComparison.OrdinalIgnoreCase)
                || string.Equals(protocol, "6", StringComparison.OrdinalIgnoreCase)
                || string.Equals(protocol, "TCP", StringComparison.OrdinalIgnoreCase);
            var coversUdp = string.IsNullOrEmpty(protocol)
                || string.Equals(protocol, "Any", StringComparison.OrdinalIgnoreCase)
                || string.Equals(protocol, "17", StringComparison.OrdinalIgnoreCase)
                || string.Equals(protocol, "UDP", StringComparison.OrdinalIgnoreCase);

            if (isAllow == false)
            {
                // Explicit block overrides allow regardless of port restriction.
                if (coversTcp) blockedTcp |= profileMask;
                if (coversUdp) blockedUdp |= profileMask;
            }
            else if (!hasRestrictiveScope)
            {
                if (coversTcp) allowedTcp |= profileMask;
                if (coversUdp) allowedUdp |= profileMask;
            }
        }

        return new FirewallInboundCoverage(
            allowedTcp & ~blockedTcp,
            allowedUdp & ~blockedUdp);
    }

    public static async Task<bool> EnsureCurrentProcessInboundAllowedAsync(
        CancellationToken cancellationToken = default)
    {
        if (!OperatingSystem.IsWindows())
        {
            return true;
        }

        var exePath = Environment.ProcessPath;
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return true;
        }

        await RepairGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (InspectCurrentProcessInboundRules().IsLanInboundAllowed)
            {
                return true;
            }

            var escapedExe = exePath.Replace("\"", string.Empty, StringComparison.Ordinal);
            var command =
                $"netsh advfirewall firewall delete rule name=all dir=in program=\"{escapedExe}\" >nul 2>&1 " +
                $"& netsh advfirewall firewall add rule name=\"MiPlay Cast (TCP-In)\" dir=in action=allow program=\"{escapedExe}\" protocol=TCP profile=any enable=yes >nul " +
                $"& netsh advfirewall firewall add rule name=\"MiPlay Cast (UDP-In)\" dir=in action=allow program=\"{escapedExe}\" protocol=UDP profile=any enable=yes >nul";

            var startInfo = new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c {command}",
                Verb = "runas",
                UseShellExecute = true,
                WindowStyle = ProcessWindowStyle.Hidden,
            };

            using var process = Process.Start(startInfo);
            if (process is null)
            {
                return false;
            }

            await process.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            return InspectCurrentProcessInboundRules().IsLanInboundAllowed;
        }
        catch (Win32Exception)
        {
            // User declined the UAC prompt.
            return false;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch
        {
            return false;
        }
        finally
        {
            RepairGate.Release();
        }
    }

    private static string NormalizePath(string path)
    {
        var expanded = Environment.ExpandEnvironmentVariables(path.Trim().Trim('"'));
        try
        {
            return Path.GetFullPath(expanded);
        }
        catch
        {
            return expanded;
        }
    }
}
