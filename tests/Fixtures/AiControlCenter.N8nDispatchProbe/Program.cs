using System.Data.Common;
using System.Text.Json;
using AiControlCenter.Integrations.Application;
using AiControlCenter.Integrations.Domain;
using AiControlCenter.Integrations.Infrastructure;
using AiControlCenter.Integrations.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace AiControlCenter.N8nDispatchProbe;

// Test-only executable, never referenced/deployed by production. Configuration travels over stdin,
// not arguments/environment/output. Barriers surround real HTTP; no production hook or gate override.
internal static class Program
{
    public static async Task<int> Main()
    {
        try
        {
            var command = JsonSerializer.Deserialize<ProbeCommand>((await Console.In.ReadLineAsync())!);
            if (command is null || command.Mode is not ("normal" or "concurrent" or "before-http" or "after-http"))
                return 2;
            var services = new ServiceCollection();
            services.AddLogging(); // Deliberately no console logger/provider/request-body logging.
            services.AddIntegrationsInfrastructure(new ConfigurationBuilder().AddInMemoryCollection(
                new Dictionary<string, string?>
                {
                    ["ConnectionStrings:IntegrationsDatabase"] = command.Database,
                    ["DataProtection:KeysPath"] = Path.Combine(Path.GetTempPath(), "aicc-probe-unused-keys"),
                    ["AgentRuntimes:AllowedHosts:0"] = "n8n",
                }).Build());
            services.AddDbContext<IntegrationsDbContext>(options => options.AddInterceptors(new ClaimObserver()));
            // Component/crash probe isolates admission, not authorization. No production bypass flag.
            services.AddScoped<IN8nExecutionControl, AdmissionComponentControl>();
            services.AddHttpClient("agent-runtime").AddHttpMessageHandler(() => new BarrierHandler(command.Mode));
            await using var provider = services.BuildServiceProvider(validateScopes: true);
            await using var scope = provider.CreateAsyncScope();
            var connection = await scope.ServiceProvider.GetRequiredService<IntegrationsDbContext>()
                .AgentRuntimeConnections.AsNoTracking().SingleAsync(x => x.Id == command.ConnectionId);
            var adapter = scope.ServiceProvider.GetServices<IAgentRuntimeAdapter>()
                .Single(x => x.RuntimeType == AgentRuntimeKind.N8n);
            Emit("ready");
            if (await Console.In.ReadLineAsync() != "go") return 3;
            var result = await adapter.StartAsync(connection, command.Secret, command.Request, default);
            Emit("result:" + JsonSerializer.Serialize(new
            {
                State = result.State.ToString(),
                Evidence = result.DispatchEvidence.ToString(),
                result.ExternalExecutionId,
                result.SafeErrorCode,
            }));
            return 0;
        }
        catch (Exception)
        {
            Emit("probe_failed"); // Never return exception message, configuration, headers or body.
            return 1;
        }
    }

    private static void Emit(string value)
    {
        Console.WriteLine(value);
        Console.Out.Flush();
    }

    private sealed record ProbeCommand(string Database, Guid ConnectionId, string Secret,
        AgentRuntimeStartRequest Request, string Mode);

    private sealed class AdmissionComponentControl : IN8nExecutionControl
    {
        public Task<N8nExecutionAccess> GetAsync(AgentRuntimeConnection connection, CancellationToken token) =>
            Task.FromResult(new N8nExecutionAccess(false, "component_fixture"));
        public Task<N8nExecutionAccess> SetAsync(Guid owner, Guid connection, uint version, bool enabled, CancellationToken token) =>
            throw new NotSupportedException();
        public Task<AgentRuntimeStartResult> DispatchAsync(AgentRuntimeConnection connection,
            Func<CancellationToken, Task<AgentRuntimeStartResult>> dispatch, CancellationToken token) => dispatch(token);
    }

    private sealed class ClaimObserver : DbCommandInterceptor
    {
        public override ValueTask<int> NonQueryExecutedAsync(DbCommand command, CommandExecutedEventData eventData,
            int result, CancellationToken cancellationToken = default)
        {
            if (command.CommandText.StartsWith("INSERT INTO integrations.n8n_dispatch_admissions", StringComparison.Ordinal))
                Emit(result == 1 ? "claim:owner" : "claim:duplicate");
            return ValueTask.FromResult(result);
        }
    }

    private sealed class BarrierHandler(string mode) : DelegatingHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            if (mode is "concurrent" or "before-http")
            {
                Emit("barrier:before-http");
                // Intentionally held until the parent explicitly releases or kills THIS process.
                if (await Console.In.ReadLineAsync(CancellationToken.None) != "release") throw new InvalidOperationException();
            }
            Emit("transport-dispatch");
            var response = await base.SendAsync(request, token);
            if (mode == "after-http")
            {
                response.EnsureSuccessStatusCode();
                using var body = JsonDocument.Parse(await response.Content.ReadAsStringAsync(token));
                var id = body.RootElement.GetProperty("executionId").GetString();
                if (string.IsNullOrWhiteSpace(id) || id.Any(c => !char.IsAsciiDigit(c)))
                    throw new InvalidOperationException();
                Emit("barrier:after-http:" + id);
                if (await Console.In.ReadLineAsync(CancellationToken.None) != "release") throw new InvalidOperationException();
            }
            return response;
        }
    }
}
