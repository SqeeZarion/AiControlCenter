using AiControlCenter.Orchestrator.Application;
using AiControlCenter.Orchestrator.Domain;
using FluentValidation;

namespace AiControlCenter.Orchestrator.Api;

//Цей файл описує HTTP-запит на створення нового запуску агента.

//Це модель JSON, який Orchestrator приймає від frontend.
public sealed record CreateAgentRunRequest(Guid? AgentId, string? Input, TestRunOutcome? ExpectedOutcome)
{
    public CreateAgentRunCommand ToCommand(
        Guid ownerUserId,
        string correlationId,
        string delegatedAuthorization) =>
        new(AgentId!.Value, Input ?? string.Empty, ExpectedOutcome,
            ownerUserId, correlationId, delegatedAuthorization);
}

public sealed class CreateAgentRunRequestValidator : AbstractValidator<CreateAgentRunRequest>
{
    public CreateAgentRunRequestValidator()
    {
        RuleFor(request => request.AgentId).NotNull().NotEqual(Guid.Empty);
        RuleFor(request => request.Input).NotNull();
    }
}

public sealed record ResumeAgentRunRequest(Guid? OperationId);

public sealed class ResumeAgentRunRequestValidator : AbstractValidator<ResumeAgentRunRequest>
{
    public ResumeAgentRunRequestValidator() =>
        RuleFor(request => request.OperationId).NotNull().NotEqual(Guid.Empty);
}

public sealed record CancelAgentRunRequest(Guid? OperationId);

public sealed class CancelAgentRunRequestValidator : AbstractValidator<CancelAgentRunRequest>
{
    public CancelAgentRunRequestValidator() =>
        RuleFor(request => request.OperationId).NotNull().NotEqual(Guid.Empty);
}
