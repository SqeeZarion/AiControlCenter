using System.Security.Cryptography;
using System.Text.Json;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Integrations.Infrastructure.Runtimes.OpenClaw;
using Org.BouncyCastle.Crypto.Parameters;
using Org.BouncyCastle.Crypto.Signers;

namespace AiControlCenter.Integrations.UnitTests;

public sealed class OpenClawProtocolTests
{
    [Fact]
    public void Ed25519ProofUsesPinnedV3CanonicalAndRawPublicKey()
    {
        var seed = RandomNumberGenerator.GetBytes(32);
        var token = Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var id = OpenClawDeviceProof.DeviceId(seed);
        var canonical = OpenClawDeviceProof.Canonical(id, 1234, token, "synthetic-challenge");
        Assert.StartsWith("v3|" + id + "|gateway-client|backend|operator|operator.read,operator.write|1234|", canonical);
        Assert.EndsWith("|synthetic-challenge|linux|server", canonical);
        var signature = OpenClawDeviceProof.Sign(seed, canonical).Replace('-', '+').Replace('_', '/');
        var verifier = new Ed25519Signer();
        verifier.Init(false, new Ed25519PublicKeyParameters(OpenClawDeviceProof.PublicKey(seed), 0));
        var bytes = System.Text.Encoding.UTF8.GetBytes(canonical);
        verifier.BlockUpdate(bytes, 0, bytes.Length);
        Assert.True(verifier.VerifySignature(Convert.FromBase64String(signature + new string('=', (4 - signature.Length % 4) % 4))));
    }
    [Fact]
    public void TimeoutWithoutReceiptIsNonterminal()
    {
        var result = Observe(new { runId = "run-a", status = "timeout" });
        Assert.Equal(AgentRuntimeExecutionState.Submitted, result.Result.State);
        Assert.NotNull(result.Result.NextPollAt);
        Assert.Null(result.TurnId);
    }
    [Fact]
    public void TurnIdIsDistinctFromRunIdAndMustRemainStable()
    {
        var payload = Terminal("run-a", "turn-b", "ok");
        Assert.Equal(AgentRuntimeExecutionState.Succeeded, Observe(payload).Result.State);
        Assert.Equal("turn-b", Observe(payload).TurnId);
        Assert.Equal("openclaw_turn_id_mismatch", Observe(payload, "turn-c").Result.SafeErrorCode);
    }
    [Theory]
    [InlineData("run-b", "run-a", "openclaw_run_id_mismatch")]
    [InlineData("run-a", "run-b", "openclaw_receipt_mismatch")]
    public void UncorrelatedResultIsNeverSucceeded(string run, string receiptRun, string code)
    {
        var result = Observe(new { runId = run, status = "ok", terminalReceipt = new { runId = receiptRun, turnId = "turn-a" },
            terminalReply = new { disposition = "visible", text = "result" } });
        Assert.Equal(AgentRuntimeExecutionState.Ambiguous, result.Result.State);
        Assert.Equal(code, result.Result.SafeErrorCode);
    }
    [Theory]
    [InlineData(0, "openclaw_result_unavailable")]
    [InlineData(4001, "openclaw_result_too_large")]
    public void MissingOrOversizedResultIsTypedWithoutTruncation(int length, string code)
    {
        var result = Observe(Terminal("run-a", "turn-a", new string('x', length)));
        Assert.Equal(AgentRuntimeExecutionState.Failed, result.Result.State);
        Assert.Equal(code, result.Result.SafeErrorCode);
        Assert.Null(result.Result.Output);
    }
    [Theory]
    [InlineData("http://gateway:18789", "{}")]
    [InlineData("https://other:18789", "{}")]
    [InlineData("https://gateway:18789", "{\"tlsSha256\":\"invalid\"}")]
    [InlineData("https://gateway:18789", "{\"allowInsecure\":true}")]
    public void PlaintextUnknownEndpointOrInvalidTlsConfigurationFailsClosed(string endpoint, string config)
    {
        var connection = AgentRuntimeConnection.Create(Guid.NewGuid(), Guid.NewGuid(), AgentRuntimeKind.OpenClaw,
            "test", endpoint, null, null, config, DateTimeOffset.UtcNow);
        Assert.Throws<OpenClawTransportException>(() => OpenClawEndpoint.Validate(connection, new(new HashSet<string> { "gateway" })));
    }
    [Fact]
    public void AdminScopesAndInvalidSeedAreRejected()
    {
        var seed = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));
        Assert.Throws<OpenClawTransportException>(() => OpenClawCredentialStore.ValidateMaterial(new()
        { PrivateSeedBase64 = seed, DeviceToken = "synthetic", Scopes = ["operator.admin"] }));
        Assert.Throws<OpenClawTransportException>(() => OpenClawCredentialStore.ValidateMaterial(new()
        { PrivateSeedBase64 = "bad", DeviceToken = "synthetic" }));
    }
    private static object Terminal(string runId, string turnId, string text) => new { runId, status = "ok",
        terminalReceipt = new { runId, turnId }, terminalReply = new { disposition = "visible", text } };
    private static OpenClawObservation Observe(object payload, string? turnId = null) => OpenClawProtocol.Observe(
        JsonSerializer.SerializeToElement(payload), "run-a", turnId, DateTimeOffset.UtcNow.AddSeconds(1));
}
