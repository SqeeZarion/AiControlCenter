using AiControlCenter.Orchestrator.Api;

namespace AiControlCenter.Services.IntegrationTests;

public sealed class N8nCallbackConfigurationTests
{
    [Fact]
    public void AsyncCallbacksAreDisabledByDefault() => Assert.False(new N8nCallbackOptions().Enabled);

    [Fact]
    public void EnabledWithoutOperatorKeyFailsControlledValidation() =>
        Assert.False(new N8nCallbackOptions { Enabled = true }.IsValid());
}
