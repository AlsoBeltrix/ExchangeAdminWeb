using ExchangeAdminWeb.Modules;
using ExchangeAdminWeb.Services;
using Microsoft.Extensions.Configuration;

namespace ExchangeAdminWeb.Tests;

/// <summary>
/// The default a module's setting reads as while it is unset comes from the catalog, for the editor and for the code that
/// reads the setting alike. Each expected value here is written out, so a changed default fails a test.
/// </summary>
public sealed class ModuleConfigDefaultTests
{
    [Theory]
    [InlineData("ExchangeOnline", "CertificateSubject", "CN=EXO-Automation")]
    [InlineData("MailboxPermissions", "PreventSelfGrant", "true")]
    [InlineData("Migration", "HybridEndpoint", "hybrid1")]
    [InlineData("Migration", "CloudQuotaGB", "99")]
    [InlineData("Migration", "CloudTargetDeliveryDomain", "")]
    [InlineData("Migration", "OnPremTargetDeliveryDomain", "")]
    [InlineData("CloudPasswordReset", "FillMissingEmployeeId", "false")]
    [InlineData("AccountLockoutRemediation", "DefaultThrottleLimit", "32")]
    [InlineData("AccountLockoutRemediation", "MaxSweepTargets", "10000")]
    [InlineData("RiskyUsers", "MaxTotalRows", "10000")]
    [InlineData("BitLockerRecovery", "SearchResultLimit", "50")]
    [InlineData("DefenderEndpointDevices", "MaxDevices", "100000")]
    [InlineData("DefenderEndpointDevices", "IncludeDiscoverySources", "true")]
    [InlineData("IntuneDevices", "SearchResultLimit", "50")]
    [InlineData("LicensingUpdates", "AllowedLicenseTypes", "E5,EOP2+SOP2,F3,F3+EOP1")]
    [InlineData("AdminEventLog", "UsageTelemetryEnabled", "true")]
    public void DefaultValue_IsWhatTheDescriptorDeclares(string moduleId, string key, string expected)
    {
        Assert.Equal(expected, ModuleCatalog.DefaultValue(moduleId, key));
        Assert.Equal(expected, new ModuleCatalog().GetById(moduleId)!.ConfigFields.Single(f => f.Key == key).DefaultValue);
    }

    [Fact]
    public void DefaultInt_ReadsAWholeNumberDefault()
    {
        Assert.Equal(32, ModuleCatalog.DefaultInt("AccountLockoutRemediation", "DefaultThrottleLimit"));
    }

    [Fact]
    public void DefaultBool_ReadsAnOnOrOffDefault()
    {
        Assert.True(ModuleCatalog.DefaultBool("AdminEventLog", "UsageTelemetryEnabled"));
        Assert.False(ModuleCatalog.DefaultBool("CloudPasswordReset", "FillMissingEmployeeId"));
    }

    [Theory]
    [InlineData("NoSuchModule", "DefaultThrottleLimit")]
    [InlineData("AccountLockoutRemediation", "NoSuchSetting")]
    [InlineData("accountlockoutremediation", "DefaultThrottleLimit")]
    public void DefaultValue_ThrowsForWhatTheCatalogDoesNotDeclare(string moduleId, string key)
    {
        Assert.Throws<InvalidOperationException>(() => ModuleCatalog.DefaultValue(moduleId, key));
    }

    [Fact]
    public void AnUnsetLimit_ClampsToTheDeclaredDefault()
    {
        Assert.Equal(50, IntuneDeviceService.ClampSearchResultLimit(null));
        Assert.Equal(10000, RiskyUsersService.ClampCeiling(null));
        Assert.Equal(100000, DefenderEndpointDeviceService.ClampMaxDevices(null));
    }

    [Fact]
    public void ACertificateSubjectWithNoRowAndNoAppsettingsEntry_IsTheDeclaredDefault()
    {
        var resolved = ExoConfigFallback.Resolve(
            new ConfigurationBuilder().Build(), ExoConnectionPool.ConfigCertSubjectKey, stored: null);

        Assert.Equal(new ExoConfigValue("CN=EXO-Automation", ExoConfigSource.BuiltInDefault, ExoConfigFallback.CertificateSubjectSetting), resolved);
    }

    [Fact]
    public void AnUnsetEmployeeIdFillSwitch_IsOff()
    {
        var setting = CloudPasswordResetService.ParseFillSetting(configReadable: true, rawSwitch: null, rawEndings: null);

        Assert.Equal(CloudPasswordResetService.FillSwitch.Off, setting.Switch);
        Assert.Null(setting.RawSwitch);
    }
}
