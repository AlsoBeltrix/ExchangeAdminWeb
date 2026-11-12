using System.Management.Automation.Runspaces;
using ExchangeAdminWeb.Services;
using ExchangeAdminWeb.Services.SelfServiceGroups;
using Microsoft.Extensions.Logging.Abstractions;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The one session the directory and Exchange services start from: the default session state with the script execution
/// policy bypassed, no module in it, handed back unopened. Nothing here opens a runspace.
/// </summary>
public sealed class DefaultRunspaceTests
{
    private static void AssertTheDefaultSession(Runspace runspace)
    {
        using (runspace)
        {
            Assert.Equal(RunspaceState.BeforeOpen, runspace.RunspaceStateInfo.State);
            Assert.Equal(Microsoft.PowerShell.ExecutionPolicy.Bypass, runspace.InitialSessionState.ExecutionPolicy);
            Assert.Empty(runspace.InitialSessionState.Modules);
        }
    }

    [Fact]
    public void TheDefaultRunspace_IsUnopened_BypassesTheExecutionPolicy_AndLoadsNoModule() =>
        AssertTheDefaultSession(DirectorySessionPool.DefaultRunspace());

    [Fact]
    public void EachCall_HandsBackItsOwnRunspace()
    {
        using var first = DirectorySessionPool.DefaultRunspace();
        using var second = DirectorySessionPool.DefaultRunspace();

        Assert.NotSame(first, second);
    }

    public static TheoryData<string, Func<Runspace>> ProductionFactories => new()
    {
        { "the directory availability probe", () => new ADDirectorySearchService(NullLogger<ADDirectorySearchService>.Instance).CreateProbeRunspace() },
        { "the OU enumeration", () => new ADOrganizationalUnitService(NullLogger<ADOrganizationalUnitService>.Instance).CreateDirectoryRunspace() },
        { "the Comms-10k replace", () => new Comms10kService(NullLogger<Comms10kService>.Instance, null!, null!).CreateReplaceRunspace() },
        { "Group Management", () => new GroupManagementService(null!, null!, null!, NullLogger<GroupManagementService>.Instance).CreateDirectoryRunspace() },
        { "Self-Service Groups", () => new SelfServiceGroupService(null!, null!, null!, NullLogger<SelfServiceGroupService>.Instance).CreateDirectoryRunspace() },
    };

    [Theory]
    [MemberData(nameof(ProductionFactories))]
    public void AServicesOwnFactory_HandsBackTheDefaultSession(string service, Func<Runspace> create)
    {
        Assert.NotNull(service);
        AssertTheDefaultSession(create());
    }
}
