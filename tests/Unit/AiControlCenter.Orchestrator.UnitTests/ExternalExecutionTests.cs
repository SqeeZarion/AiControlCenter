using AiControlCenter.Orchestrator.Domain;

namespace AiControlCenter.Orchestrator.UnitTests;

public sealed class ExternalExecutionTests
{
    private static readonly DateTimeOffset Now = new(2026, 11, 12, 10, 0, 0, TimeSpan.Zero);

    [Fact]
    public void CreateStartsRequestedWithoutDispatchEvidence()
    {
        var execution = Create();
        Assert.Equal(ExternalExecutionStatus.Requested, execution.Status);
        Assert.Equal(ExternalDispatchState.NotStarted, execution.DispatchState);
        Assert.False(execution.IsTerminal);
    }

    [Fact]
    public void DispatchAndSubmissionRecordAcceptedBoundary()
    {
        var execution = Create();
        execution.MarkDispatchStarted(Now.AddSeconds(1));
        execution.MarkSubmitted("external-1", Now.AddSeconds(2), Now.AddSeconds(4));
        Assert.Equal(ExternalExecutionStatus.Submitted, execution.Status);
        Assert.Equal(ExternalDispatchState.TransportAccepted, execution.DispatchState);
        Assert.Equal("external-1", execution.ExternalExecutionId);
    }

    [Fact]
    public void TerminalResultRejectsLateStateRegression()
    {
        var execution = Create();
        execution.MarkSubmitted("external-1", Now.AddSeconds(1));
        execution.ApplyStatus(ExternalExecutionStatus.Succeeded, "done", null, null, Now.AddSeconds(2));
        execution.ApplyStatus(ExternalExecutionStatus.Running, null, null, null, Now.AddSeconds(3));
        Assert.Equal(ExternalExecutionStatus.Succeeded, execution.Status);
        Assert.Equal("done", execution.Result);
    }

    [Fact]
    public void UnknownDispatchBecomesTerminalAmbiguous()
    {
        var execution = Create();
        execution.MarkDispatchStarted(Now.AddSeconds(1));
        execution.MarkAmbiguous("transport_unknown", "Outcome is unknown.", Now.AddSeconds(2));
        Assert.Equal(ExternalExecutionStatus.Ambiguous, execution.Status);
        Assert.Equal(ExternalDispatchState.OutcomeUnknown, execution.DispatchState);
        Assert.True(execution.IsTerminal);
    }

    [Fact]
    public void DuplicateCallbackSequenceIsIgnored()
    {
        var execution = Create();
        execution.MarkSubmitted("external-1", Now.AddSeconds(1));
        execution.ApplyStatus(ExternalExecutionStatus.Running, null, null, null, Now.AddSeconds(2), 2, "hash-2");
        execution.ApplyStatus(ExternalExecutionStatus.Failed, null, "late", "late", Now.AddSeconds(3), 1, "hash-1");
        Assert.Equal(ExternalExecutionStatus.Running, execution.Status);
        Assert.Equal(2, execution.CallbackSequence);
    }

    [Fact]
    public void SuccessStoresBoundedResultAndCompletionTimestamp()
    {
        var execution = Create();
        execution.MarkSubmitted("external-1", Now.AddSeconds(1));
        execution.ApplyStatus(ExternalExecutionStatus.Succeeded, "result", null, null, Now.AddSeconds(2));
        Assert.Equal("result", execution.Result);
        Assert.Equal(Now.AddSeconds(2), execution.CompletedAt);
    }

    [Fact]
    public void DeadlineMustBeAfterCreation() => Assert.Throws<ArgumentOutOfRangeException>(() =>
        ExternalExecution.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1, "Hermes", Guid.NewGuid(),
            "operation", "correlation", "idempotency", Now, Now));

    [Fact]
    public void OwnerIsRequired() => Assert.Throws<ArgumentException>(() =>
        ExternalExecution.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.Empty, Guid.NewGuid(), 1, "Hermes", Guid.NewGuid(),
            "operation", "correlation", "idempotency", Now.AddMinutes(1), Now));

    [Fact]
    public void IdempotencyKeyIsBounded() => Assert.Throws<ArgumentException>(() =>
        ExternalExecution.Create(Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), Guid.NewGuid(), 1, "Hermes", Guid.NewGuid(),
            "operation", "correlation", new string('x', 161), Now.AddMinutes(1), Now));

    [Fact]
    public void TerminalExecutionCannotDispatchAgain()
    {
        var execution = Create();
        execution.MarkAmbiguous("unknown", "unknown", Now.AddSeconds(1));
        Assert.Throws<InvalidOperationException>(() => execution.MarkDispatchStarted(Now.AddSeconds(2)));
    }

    [Fact]
    public void CancellationRequestIsIdempotentAndConfirmationIsTerminal()
    {
        var execution = Create();
        execution.MarkSubmitted("external-1", Now.AddSeconds(1));

        Assert.True(execution.MarkCancellationRequested(Now.AddSeconds(2)));
        Assert.False(execution.MarkCancellationRequested(Now.AddSeconds(3)));
        execution.ConfirmCancellation(Now.AddSeconds(4));

        Assert.Equal(ExternalExecutionStatus.Cancelled, execution.Status);
        Assert.Equal(Now.AddSeconds(2), execution.CancellationRequestedAt);
        Assert.Equal(Now.AddSeconds(4), execution.CancellationConfirmedAt);
        Assert.True(execution.IsTerminal);
    }

    [Fact]
    public void CancellationCannotRewriteAnotherTerminalOutcome()
    {
        var execution = Create();
        execution.MarkSubmitted("external-1", Now.AddSeconds(1));
        execution.ApplyStatus(ExternalExecutionStatus.Succeeded, "done", null, null,
            Now.AddSeconds(2));

        Assert.Throws<InvalidOperationException>(() =>
            execution.ConfirmCancellation(Now.AddSeconds(3)));
        Assert.Equal(ExternalExecutionStatus.Succeeded, execution.Status);
    }

    [Fact]
    public void LateAmbiguousObservationCannotRewriteTerminalDispatchEvidence()
    {
        var execution = Create();
        execution.MarkSubmitted("external-1", Now.AddSeconds(1));
        execution.ApplyStatus(ExternalExecutionStatus.Succeeded, "done", null, null,
            Now.AddSeconds(2));

        execution.MarkAmbiguous("late", "late", Now.AddSeconds(3));

        Assert.Equal(ExternalExecutionStatus.Succeeded, execution.Status);
        Assert.Equal(ExternalDispatchState.TransportAccepted, execution.DispatchState);
        Assert.Equal("done", execution.Result);
    }

    [Fact]
    public void AcceptedExternalIdentifierCannotBeReplaced()
    {
        var execution = Create();
        execution.MarkSubmitted("external-1", Now.AddSeconds(1));

        Assert.Throws<InvalidOperationException>(() =>
            execution.MarkSubmitted("external-2", Now.AddSeconds(2)));
        Assert.Equal("external-1", execution.ExternalExecutionId);
    }

    private static ExternalExecution Create() => ExternalExecution.Create(Guid.NewGuid(), Guid.NewGuid(),
        Guid.NewGuid(), Guid.NewGuid(), 1, "Hermes", Guid.NewGuid(), "operation", "correlation", "idempotency",
        Now.AddMinutes(1), Now);
}
