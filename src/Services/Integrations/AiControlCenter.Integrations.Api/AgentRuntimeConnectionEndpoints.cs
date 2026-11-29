using System.IdentityModel.Tokens.Jwt;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Security;

namespace AiControlCenter.Integrations.Api;

public sealed record CreateAgentRuntimeConnectionRequest(AgentRuntimeKind RuntimeType,
    string DisplayName, string Endpoint, string? Secret, string ConfigurationJson);
public sealed record UpdateAgentRuntimeConnectionRequest(string DisplayName, string Endpoint,
    string? Secret, string ConfigurationJson, uint Version);
public sealed record SetN8nExecutionPermissionRequest(bool Enabled, uint Version);
public sealed record SetHermesExecutionPermissionRequest(bool Enabled, uint Version);

public static class AgentRuntimeConnectionEndpoints
{
    public static IEndpointRouteBuilder MapAgentRuntimeConnectionEndpoints(this IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/v1/agent-runtimes")
            .RequireAuthorization(SecurityPolicyNames.AnyPlatformUser, SecurityPolicyNames.PasswordChanged)
            .RequireRateLimiting("provider-credentials");
        group.MapGet("/", async (HttpContext context, AgentRuntimeConnectionService service,
            CancellationToken token) => Results.Ok(await service.ListAsync(UserId(context), token)));
        group.MapGet("/catalog", async (HttpContext context, AgentRuntimeConnectionService service,
            CancellationToken token) => Results.Ok(await service.GetCatalogAsync(UserId(context), token)));
        group.MapPost("/", async (CreateAgentRuntimeConnectionRequest request, HttpContext context,
            AgentRuntimeConnectionService service, CancellationToken token) => Results.Json(
                await service.CreateAsync(UserId(context), new(request.RuntimeType, request.DisplayName,
                    request.Endpoint, request.Secret, request.ConfigurationJson), token),
                statusCode: StatusCodes.Status201Created))
            .RequireAuthorization(SecurityPolicyNames.AdminOrDeveloper);
        group.MapPut("/{id:guid}", async (Guid id, UpdateAgentRuntimeConnectionRequest request,
            HttpContext context, AgentRuntimeConnectionService service, CancellationToken token) => Results.Ok(
                await service.UpdateAsync(UserId(context), id, new(request.DisplayName, request.Endpoint,
                    request.Secret, request.ConfigurationJson, request.Version), token)))
            .RequireAuthorization(SecurityPolicyNames.AdminOrDeveloper);
        group.MapPost("/{id:guid}/validate", async (Guid id, HttpContext context,
            AgentRuntimeConnectionService service, CancellationToken token) => Results.Ok(
                await service.ValidateAsync(UserId(context), id, token)));
        group.MapPut("/{id:guid}/n8n-execution", async (Guid id,
            SetN8nExecutionPermissionRequest request, HttpContext context,
            IN8nExecutionControl control, CancellationToken token) => Results.Ok(
                await control.SetAsync(UserId(context), id, request.Version, request.Enabled, token)))
            .RequireAuthorization(SecurityPolicyNames.AdminOnly);
        group.MapPut("/{id:guid}/hermes-execution", async (Guid id,
            SetHermesExecutionPermissionRequest request, HttpContext context,
            IHermesExecutionControl control, CancellationToken token) => Results.Ok(
                await control.SetAsync(UserId(context), id, request.Version, request.Enabled, token)))
            .RequireAuthorization(SecurityPolicyNames.AdminOnly);
        group.MapDelete("/{id:guid}", async (Guid id, HttpContext context,
            AgentRuntimeConnectionService service, CancellationToken token) =>
        {
            await service.RevokeAsync(UserId(context), id, token);
            return Results.NoContent();
        }).RequireAuthorization(SecurityPolicyNames.AdminOrDeveloper);
        return endpoints;
    }

    private static Guid UserId(HttpContext context)
    {
        var subject = context.User.FindFirst(JwtRegisteredClaimNames.Sub)?.Value;
        return Guid.TryParse(subject, out var owner) && owner != Guid.Empty
            ? owner : throw new BadHttpRequestException("Authenticated user id is invalid.");
    }
}
