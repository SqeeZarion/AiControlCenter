using System.Security.Cryptography;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Integrations.Infrastructure.Security;
using Microsoft.AspNetCore.DataProtection;

namespace AiControlCenter.Integrations.UnitTests;

public sealed class OpenClawProfileTests
{
    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    public void InvalidProfileContractIsRejected(int scenario)
    {
        var profile = Profile();
        profile = scenario switch
        {
            0 => profile with { ProtocolVersion = 3 },
            1 => profile with { AgentId = "../main" },
            2 => profile with { InstructionMode = "ReplaceSystemPrompt" },
            3 => profile with { TlsPolicy = "TrustAll" },
            4 => profile with { TlsPolicy = "PinnedCertificate", TlsSha256 = "invalid" },
            _ => profile with { TlsSha256 = new string('a', 64) },
        };
        Assert.Equal("openclaw_profile_invalid", Assert.Throws<OpenClawConnectionException>(profile.Validate).Code);
    }

    [Fact]
    public void ProfileIsClosedAndDoesNotClaimModelOrToolVerification()
    {
        var profile = Profile();
        Assert.Equal(profile, OpenClawProfileConfiguration.Parse(profile.ToJson()));
        var json = profile.ToJson().TrimEnd('}') + ",\"model\":\"not-verified\"}";
        Assert.Equal("openclaw_profile_invalid", Assert.Throws<OpenClawConnectionException>(() => OpenClawProfileConfiguration.Parse(json)).Code);
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    public void EncryptionBindsOwnerConnectionCredentialAndProfileRevision(int changed)
    {
        var protector = new ProviderCredentialProtector(new EphemeralDataProtectionProvider());
        var context = new RuntimeSecretProtectionContext(AgentRuntimeKind.OpenClaw, Guid.NewGuid(), Guid.NewGuid(), 1, 2);
        var protectedValue = protector.ProtectRuntimeSecret("synthetic material", context);
        var other = changed switch
        {
            0 => context with { OwnerUserId = Guid.NewGuid() },
            1 => context with { ConnectionId = Guid.NewGuid() },
            2 => context with { SecretVersion = 2 },
            _ => context with { ProfileRevision = 3 },
        };
        Assert.Throws<CryptographicException>(() => protector.UnprotectRuntimeSecret(protectedValue, other));
        Assert.Equal("synthetic material", protector.UnprotectRuntimeSecret(protectedValue, context));
    }

    [Fact]
    public void LegacyProtectionPurposeRemainsCompatibleAndImportDiagnosticsAreRedacted()
    {
        var provider = new EphemeralDataProtectionProvider();
        var protector = new ProviderCredentialProtector(provider);
        var context = new RuntimeSecretProtectionContext(AgentRuntimeKind.OpenClaw, Guid.NewGuid(), Guid.NewGuid(), 1);
        var old = provider.CreateProtector("AiControlCenter.Integrations.Secrets.v2", "runtime-secret", "v1", "OpenClaw",
            context.OwnerUserId.ToString("N"), context.ConnectionId.ToString("N"), "1").Protect("synthetic legacy material");
        Assert.Equal("synthetic legacy material", protector.UnprotectRuntimeSecret(old, context));
        var command = new ImportOpenClawDeviceCommand("synthetic private identity", "synthetic device credential", 1);
        Assert.False(command.ToString().Contains(command.PrivateSeedBase64, StringComparison.Ordinal));
        Assert.False(command.ToString().Contains(command.DeviceToken, StringComparison.Ordinal));
    }

    private static OpenClawProfileConfiguration Profile() => new(OpenClawProfileConfiguration.Contract, 4, "main",
        "AdditionalSystemInstructions", "SystemTrust", null);
}
