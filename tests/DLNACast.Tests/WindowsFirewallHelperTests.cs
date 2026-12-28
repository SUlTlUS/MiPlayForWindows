using DLNACast.Core.Platform;
using Xunit;

namespace DLNACast.Tests;

public sealed class WindowsFirewallHelperTests
{
    private const string ExePath = @"C:\Users\demo\AppData\Local\MiPlayCast\current\DLNACast.App.exe";

    [Fact]
    public void EvaluateExecutableInboundCoverage_PublicOnlyQueryUserRules_ReportsLanNotAllowed()
    {
        var rules = new[]
        {
            $"v2.10|Action=Allow|Active=TRUE|Dir=In|Protocol=6|Profile=Public|App={ExePath.ToLowerInvariant()}|Name=dlnacast.app.exe|Desc=dlnacast.app.exe|Defer=User|",
            $"v2.10|Action=Allow|Active=TRUE|Dir=In|Protocol=17|Profile=Public|App={ExePath.ToLowerInvariant()}|Name=dlnacast.app.exe|Desc=dlnacast.app.exe|Defer=User|",
        };

        var coverage = WindowsFirewallHelper.EvaluateExecutableInboundCoverage(rules, ExePath);

        Assert.Equal(FirewallProfileMask.Public, coverage.EffectiveTcpProfiles);
        Assert.Equal(FirewallProfileMask.Public, coverage.EffectiveUdpProfiles);
        Assert.False(coverage.IsLanInboundAllowed);
    }

    [Fact]
    public void EvaluateExecutableInboundCoverage_ProfileAnyAndMultiProfile_AllowsLan()
    {
        var anyRules = new[]
        {
            $"v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=6|App={ExePath}|Name=MiPlay Cast (TCP-In)|",
            $"v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=17|App={ExePath}|Name=MiPlay Cast (UDP-In)|",
        };
        var anyCoverage = WindowsFirewallHelper.EvaluateExecutableInboundCoverage(anyRules, ExePath);
        Assert.True(anyCoverage.IsLanInboundAllowed);
        Assert.Equal(FirewallProfileMask.All, anyCoverage.EffectiveTcpProfiles);
        Assert.Equal(FirewallProfileMask.All, anyCoverage.EffectiveUdpProfiles);

        var multiRules = new[]
        {
            $"v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=6|Profile=Private|Profile=Public|App={ExePath}|Name=TCP|",
            $"v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=17|Profile=Private|Profile=Public|App={ExePath}|Name=UDP|",
        };
        var multiCoverage = WindowsFirewallHelper.EvaluateExecutableInboundCoverage(multiRules, ExePath);
        Assert.True(multiCoverage.IsLanInboundAllowed);
        Assert.Equal(FirewallProfileMask.LanProfiles, multiCoverage.EffectiveTcpProfiles);
        Assert.Equal(FirewallProfileMask.LanProfiles, multiCoverage.EffectiveUdpProfiles);
    }

    [Fact]
    public void EvaluateExecutableInboundCoverage_ExplicitBlockOverridesAllow()
    {
        var rules = new[]
        {
            $"v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=6|App={ExePath}|Name=TCP Allow|",
            $"v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=17|App={ExePath}|Name=UDP Allow|",
            $"v2.33|Action=Block|Active=TRUE|Dir=In|Protocol=6|Profile=Private|App={ExePath}|Name=TCP Block|",
        };

        var coverage = WindowsFirewallHelper.EvaluateExecutableInboundCoverage(rules, ExePath);

        Assert.False(coverage.IsLanInboundAllowed);
        Assert.Equal(FirewallProfileMask.Domain | FirewallProfileMask.Public, coverage.EffectiveTcpProfiles);
        Assert.Equal(FirewallProfileMask.All, coverage.EffectiveUdpProfiles);
    }

    [Fact]
    public void EvaluateExecutableInboundCoverage_PortRestrictedRuleDoesNotSatisfyEphemeralRtsp()
    {
        var rules = new[]
        {
            $"v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=6|LPort=5353|Profile=Private|Profile=Public|App={ExePath}|Name=TCP 5353|",
            $"v2.33|Action=Allow|Active=TRUE|Dir=In|Protocol=17|LPort=5353|Profile=Private|Profile=Public|App={ExePath}|Name=UDP 5353|",
        };

        var coverage = WindowsFirewallHelper.EvaluateExecutableInboundCoverage(rules, ExePath);

        Assert.False(coverage.IsLanInboundAllowed);
        Assert.Equal(FirewallProfileMask.None, coverage.EffectiveTcpProfiles);
        Assert.Equal(FirewallProfileMask.None, coverage.EffectiveUdpProfiles);
    }
}
