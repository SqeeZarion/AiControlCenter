using System.Security.Cryptography;
using System.Text.Json;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Integrations.Infrastructure.Runtimes.OpenClaw;

namespace AiControlCenter.Integrations.UnitTests;

// Replay is storage-only, including when the original dispatch deadline has expired.
public sealed class OpenClawReplayDeadlineTests
{
    [Fact]
    public async Task ExpiredUnknownBindingRetainsAmbiguityWithoutTransportOrMutation()
    {
        var request = ExpiredRequest();
        var binding = Binding(request, "OutcomeUnknown");
        var store = new SavedStore(binding);
        var sockets = new NoTransport();
        var before = JsonSerializer.Serialize(binding);
        var result = await Runtime(store, sockets).StartAsync(binding.RuntimeConnectionId, request, default);
        Assert.Equal(AgentRuntimeExecutionState.Ambiguous, result.State);
        Assert.Equal(AgentRuntimeDispatchEvidence.OutcomeUnknown, result.DispatchEvidence);
        Assert.Equal("openclaw_outcome_unknown", result.SafeErrorCode);
        Assert.Null(result.ExternalExecutionId);
        Assert.Equal(before, JsonSerializer.Serialize(binding));
        AssertReadOnly(store, sockets, request, binding.RuntimeConnectionId);
    }

    [Fact]
    public async Task ExpiredAcceptedBindingRetainsUpstreamIdWithoutPollingOrMutation()
    {
        var request = ExpiredRequest();
        var binding = Binding(request, "Accepted");
        var store = new SavedStore(binding);
        var sockets = new NoTransport();
        var before = JsonSerializer.Serialize(binding);
        var result = await Runtime(store, sockets).StartAsync(binding.RuntimeConnectionId, request, default);
        Assert.Equal(AgentRuntimeExecutionState.Submitted, result.State);
        Assert.Equal(AgentRuntimeDispatchEvidence.TransportAccepted, result.DispatchEvidence);
        Assert.Equal(binding.UpstreamRunId, result.ExternalExecutionId);
        Assert.Null(result.Output);
        Assert.Null(result.SafeErrorCode);
        Assert.Equal(before, JsonSerializer.Serialize(binding));
        AssertReadOnly(store, sockets, request, binding.RuntimeConnectionId);
    }

    [Theory]
    [InlineData(AgentRuntimeExecutionState.Succeeded)]
    [InlineData(AgentRuntimeExecutionState.Failed)]
    [InlineData(AgentRuntimeExecutionState.Cancelled)]
    [InlineData(AgentRuntimeExecutionState.TimedOut)]
    [InlineData(AgentRuntimeExecutionState.Ambiguous)]
    public async Task ExpiredTerminalBindingReturnsExactStoredResultWithoutMutation(AgentRuntimeExecutionState state)
    {
        var request = ExpiredRequest();
        var binding = Binding(request, "Terminal");
        var stored = new AgentRuntimeStatusResult(state, state == AgentRuntimeExecutionState.Succeeded ? "synthetic retained result" : null,
            state == AgentRuntimeExecutionState.Succeeded ? null : "synthetic_retained_failure",
            state == AgentRuntimeExecutionState.Succeeded ? null : "Synthetic retained safe error.", null);
        binding.ResultJson = JsonSerializer.Serialize(stored);
        var before = JsonSerializer.Serialize(binding);
        var store = new SavedStore(binding);
        var sockets = new NoTransport();
        var result = await Runtime(store, sockets).StartAsync(binding.RuntimeConnectionId, request, default);
        Assert.Equal(stored.State, result.State);
        Assert.Equal(stored.Output, result.Output);
        Assert.Equal(stored.SafeErrorCode, result.SafeErrorCode);
        Assert.Equal(stored.SafeError, result.SafeError);
        Assert.Equal(stored.NextPollAt, result.NextPollAt);
        Assert.Equal(binding.UpstreamRunId, result.ExternalExecutionId);
        Assert.Equal(before, JsonSerializer.Serialize(binding));
        AssertReadOnly(store, sockets, request, binding.RuntimeConnectionId);
    }

    [Fact]
    public async Task ExpiredMissingBindingFailsTypedWithoutClaimOrTransport()
    {
        var request = ExpiredRequest();
        var connectionId = Guid.NewGuid();
        var store = new SavedStore(null);
        var sockets = new NoTransport();
        var result = await Runtime(store, sockets).StartAsync(connectionId, request, default);
        Assert.Equal(AgentRuntimeExecutionState.Failed, result.State);
        Assert.Equal(AgentRuntimeDispatchEvidence.NotStarted, result.DispatchEvidence);
        Assert.Equal("openclaw_deadline_expired", result.SafeErrorCode);
        Assert.Null(result.ExternalExecutionId);
        Assert.Null(result.Output);
        AssertReadOnly(store, sockets, request, connectionId);
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("connection")]
    [InlineData("execution")]
    [InlineData("key")]
    [InlineData("content")]
    public async Task ExpiredMismatchedBindingDoesNotExposeHistory(string mismatch)
    {
        var request = ExpiredRequest();
        var binding = Binding(request, "Terminal");
        binding.ResultJson = JsonSerializer.Serialize(new AgentRuntimeStatusResult(AgentRuntimeExecutionState.Succeeded,
            "synthetic result from mismatched binding", null, null, null));
        var connectionId = binding.RuntimeConnectionId;
        switch (mismatch)
        {
            case "owner": binding.OwnerUserId = Guid.NewGuid(); break;
            case "connection": binding.RuntimeConnectionId = Guid.NewGuid(); break;
            case "execution": binding.ExecutionId = Guid.NewGuid(); break;
            case "key": binding.IdempotencyKey = "different-synthetic-key"; break;
            case "content": binding.RequestHash = new string('0', 64); break;
        }
        var before = JsonSerializer.Serialize(binding);
        // Deliberately return an untrusted/mismatched row to verify the runtime's own identity check.
        var store = new SavedStore(binding);
        var sockets = new NoTransport();
        var result = await Runtime(store, sockets).StartAsync(connectionId, request, default);
        Assert.Equal(AgentRuntimeExecutionState.Failed, result.State);
        Assert.Equal("openclaw_execution_content_conflict", result.SafeErrorCode);
        Assert.Null(result.ExternalExecutionId);
        Assert.Null(result.Output);
        Assert.Equal(before, JsonSerializer.Serialize(binding));
        AssertReadOnly(store, sockets, request, connectionId);
    }

    [Fact]
    public async Task UnavailableLookupCannotProveBindingAbsentOrExecutionNotStarted()
    {
        var request = ExpiredRequest();
        var connectionId = Guid.NewGuid();
        var store = new SavedStore(null) { LookupError = new OpenClawTransportException("openclaw_store_unavailable") };
        var sockets = new NoTransport();
        var result = await Runtime(store, sockets).StartAsync(connectionId, request, default);
        Assert.Equal(AgentRuntimeExecutionState.Ambiguous, result.State);
        Assert.Equal(AgentRuntimeDispatchEvidence.OutcomeUnknown, result.DispatchEvidence);
        Assert.Equal("openclaw_store_unavailable", result.SafeErrorCode);
        Assert.Null(result.ExternalExecutionId);
        Assert.Null(result.Output);
        AssertReadOnly(store, sockets, request, connectionId);
    }

    [Fact]
    public async Task CancelledLookupCannotProveBindingAbsentOrExecutionNotStarted()
    {
        var request = ExpiredRequest();
        var connectionId = Guid.NewGuid();
        var store = new SavedStore(null) { LookupError = new OperationCanceledException() };
        var sockets = new NoTransport();
        var result = await Runtime(store, sockets).StartAsync(connectionId, request, default);
        Assert.Equal(AgentRuntimeExecutionState.Ambiguous, result.State);
        Assert.Equal(AgentRuntimeDispatchEvidence.OutcomeUnknown, result.DispatchEvidence);
        Assert.Equal("openclaw_binding_lookup_cancelled", result.SafeErrorCode);
        AssertReadOnly(store, sockets, request, connectionId);
    }

    private static OpenClawInternalRuntime Runtime(SavedStore store, NoTransport sockets) => new(null!, store, sockets,
        new(new HashSet<string> { "gateway" }));
    private static AgentRuntimeStartRequest ExpiredRequest() => new(Guid.NewGuid(), Guid.NewGuid(), 1, "synthetic-operation",
        "synthetic-correlation", Guid.NewGuid().ToString("N"), "synthetic deadline regression input", null,
        DateTimeOffset.UtcNow.AddHours(-1), null, null, Guid.NewGuid());
    private static OpenClawExecutionBinding Binding(AgentRuntimeStartRequest request, string status) => new()
    {
        OwnerUserId = request.OwnerUserId,
        RuntimeConnectionId = Guid.NewGuid(),
        ExecutionId = request.ExecutionId!.Value,
        IdempotencyKey = request.IdempotencyKey,
        Status = status,
        UpstreamRunId = status == "OutcomeUnknown" ? null : "synthetic-stored-run",
        RequestHash = Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(new
        {
            request.OwnerUserId,
            request.RunId,
            request.ExecutionId,
            request.StepSequence,
            request.OperationId,
            request.IdempotencyKey,
            request.Input,
            request.SystemPrompt,
            request.DeadlineAt,
        }))),
    };
    private static void AssertReadOnly(SavedStore store, NoTransport sockets, AgentRuntimeStartRequest request, Guid connectionId)
    {
        Assert.Equal(1, store.FindCalls);
        Assert.Equal((request.OwnerUserId, connectionId, request.ExecutionId!.Value, request.IdempotencyKey), store.LookupIdentity);
        Assert.Equal(0, store.Mutations);
        Assert.Equal(0, sockets.Connections);
        Assert.Equal(0, sockets.Starts);
        Assert.Equal(0, sockets.Waits);
    }
    private sealed class SavedStore(OpenClawExecutionBinding? binding) : IOpenClawExecutionStore
    {
        internal int FindCalls, Mutations;
        internal Exception? LookupError;
        internal (Guid Owner, Guid Connection, Guid Execution, string Key) LookupIdentity;
        public Task<OpenClawExecutionBinding?> FindAsync(Guid owner, Guid connection, Guid execution, string key, CancellationToken ct)
        {
            FindCalls++; LookupIdentity = (owner, connection, execution, key);
            if (LookupError is not null) throw LookupError;
            return Task.FromResult(binding);
        }
        public Task<bool> ClaimAsync(OpenClawExecutionBinding b, CancellationToken ct) { Mutations++; throw new InvalidOperationException("Unexpected claim."); }
        public Task AcceptAsync(OpenClawExecutionBinding b, string runId, CancellationToken ct) { Mutations++; throw new InvalidOperationException("Unexpected acceptance."); }
        public Task<OpenClawExecutionBinding> CompleteAsync(OpenClawExecutionBinding b, OpenClawObservation o, CancellationToken ct)
        { Mutations++; throw new InvalidOperationException("Unexpected completion."); }
    }
    private sealed class NoTransport : IOpenClawSessionFactory, IOpenClawSession
    {
        internal int Connections, Starts, Waits;
        public Task<IOpenClawSession> ConnectAsync(AgentRuntimeConnection c, OpenClawPairedMaterial material, CancellationToken ct)
        { Connections++; return Task.FromResult<IOpenClawSession>(this); }
        public Task<OpenClawAccepted> StartAsync(AgentRuntimeStartRequest r, CancellationToken ct,
            OpenClawSystemInstructions? instructions = null) { Starts++; throw new InvalidOperationException("Unexpected agent."); }
        public Task<OpenClawObservation> WaitAsync(string runId, string? turnId, CancellationToken ct) { Waits++; throw new InvalidOperationException("Unexpected wait."); }
        public ValueTask DisposeAsync() => ValueTask.CompletedTask;
    }
}
