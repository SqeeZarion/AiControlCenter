# Stage 5.1 — corrective acceptance evidence

Date: 2026-11-19 (Europe/Kyiv). Verdict: **Stage 5.1 partially completed**.
Branch: `feature/stage-5.1-runtime-adapters`; HEAD: `410cabd8897ebde52afdcdbbff344bf0a8c85b80`.
No staging, commit, push, merge, AI generation, device flow or volume deletion was performed.

## Confirmed deterministic n8n E2E

- Run: `6e9636d4-25f2-4757-b842-400637466fff` — Succeeded.
- ExternalExecution: `65d8ccf2-a739-965d-b578-6ac75e37e6f0` — Succeeded / TransportAccepted.
- Real upstream n8n execution: `10`, status success, exactly one matching correlation.
- Correlation: `0HNQ4UI113GLS:00000001`.
- Idempotency key: `6e9636d425f24757b842400637466fff:runtime:1` matches PostgreSQL and n8n persisted request.
- Step 1: Succeeded, completed timestamp populated; terminal result persisted in both Run and ExternalExecution.
- Result: `n8n deterministic execution 10 completed`.
- Counts for successful Run: 1 Run, 1 ExternalExecution, 1 matching upstream execution, 0 AI provider attempts, 0 provider receipts. AI usage/cost is unavailable/not applicable, not fabricated.
- The user performed the mutation through the ordinary authenticated frontend/Gateway. No locally signed JWT or direct database mutation was used.
- Earlier manual Run `05f2f7e5-66b6-478c-ac4c-016ab22ffb58` failed authentication with no upstream ID. Its configured secret fingerprint did not match the local signing key. The user corrected the existing connection using the write-only UI, then created the successful control Run. Historical Run was not mutated or resumed. Total manual Runs: two (one auth failure, one success), not duplicate dispatch of one Run.
- E2E was performed before deploying the new Experimental gate; it does not bypass that guard.

## Blockers and capability matrix

| Priority | Blocker                                                                                                 | Disposition                                                                                       |
| -------- | ------------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------------------- |
| P0       | None confirmed in this focused pass                                                                     | Not a new full Stage 5.1 review                                                                   |
| P1       | Stock n8n webhook does not guarantee durable pre-execution deduplication                                | Experimental=true, Verified=false, SupportsIdempotency=false; normal execution resolution blocked |
| P2       | Hermes live execution requires configured model backend/credential and a separate model-call permission | Execution live verified=false; Experimental and blocked                                           |
| P2       | OpenClaw production WS execution adapter / safe no-model execution not verified                         | Unsupported, Verified=false, selection disabled                                                   |

| Runtime       | Version                 | Start / Status / Cancel                                            | Execution evidence                                   | Production ready    |
| ------------- | ----------------------- | ------------------------------------------------------------------ | ---------------------------------------------------- | ------------------- |
| Native Worker | Stage 5                 | Existing provider path                                             | Previously accepted Stage 5 path; not repeated       | Existing scope only |
| n8n           | 2.47.5, pinned digest   | Synchronous contract; normal dispatch now blocked; no poll/cancel  | Full deterministic Run above                         | No                  |
| Hermes        | v0.23.1                 | Advertised Runs API, polling/stop; blocked until live verification | Prior official health/capability probe only          | No                  |
| OpenClaw      | 2026.11.3 / protocol v4 | Execution adapter not implemented                                  | Prior health/readiness/authenticated health RPC only | No                  |

The official Hermes Runs API creates a model-backed agent turn, not a documented deterministic no-op. No new Hermes execution was attempted. A configured supported provider (possibly local) plus explicit model-call authorization is required. OpenClaw `agent`/`agent.wait` likewise represents an agent turn; health RPC is not execution proof. No unsupported/reverse-engineered contract was added.

## Concurrency evidence

`scripts/verification/Test-N8nWebhookConcurrency.ps1 -ConfirmDeterministicWorkflow` sent two simultaneous local deterministic requests with the same key/correlation `concurrency-91614127ae714d008663b6aca6e6eee0`. Both returned 200, upstream IDs `8` and `9`, two persisted success executions.

Thus deduplication did NOT pass. Data Tables do not establish the required pre-execution atomic unique-claim guarantee for this webhook contract; workflow static data is explicitly unreliable at high frequency. No in-memory deduplication or automatic retry workaround was introduced. A separate durable admission design or an explicitly approved scope change remains necessary.

The new application concurrency regression uses the production N8n adapter plus the production resolution service. Two concurrent requests with one idempotency key, even against a legacy Healthy connection, are both blocked before transport: upstream CallCount=0. This proves the fail-closed gate, not an upstream exactly-once guarantee.

## RED to GREEN and verification

- RED: `N8nConfiguredWebhookDoesNotClaimVerifiedOrDurableIdempotency` failed with Expected False / Actual True on the old capability advertisement.
- GREEN: focused adapter/connection/concurrency backend tests 52/52, skipped 0.
- Gateway real-Kestrel/SignalR set 8/8, skipped 0, including path-only logging with verbose Hosting settings.
- Focused Angular runtime/agent form tests 11/11; production build passed.
- Changed Gateway and Integrations API Release builds: 0 warnings, 0 errors.
- Scoped .NET formatter verify and scoped Prettier check passed.
- Final git diff --check and conflict-marker scan passed.
- Prior unchanged-dependency verification was not repeated: solution Release 0/0, backend 551/551, Angular 148/148, four EF contexts clean, production npm audit 0 vulnerabilities. Those counts predate this corrective patch; they are not represented as a rerun of the new complete suite.
- No dependency/package-lock changes were made in this pass. A changed-file secret scan found no new real secret match; `.env.example` matches were pre-existing sample values already in HEAD. `.env` is ignored. No PEM, DP keys, logs or generated outputs are in the candidate changed-file list.

## Docker and logs

Commands executed for the corrective deploy:

```powershell
docker compose build integrations-api integrations-migrations gateway frontend
docker compose config --quiet
docker compose up --detach --wait integrations-migrations integrations-api gateway frontend
docker compose ps -a
docker compose images integrations-api integrations-migrations gateway frontend
docker compose exec -T rabbitmq rabbitmqctl list_queues name messages_ready messages_unacknowledged consumers
```

| Image                   | Deployed ID  |
| ----------------------- | ------------ |
| frontend                | fa8f6d78cb59 |
| gateway                 | 2ed63965e61c |
| integrations-api        | 827f3b3b619f |
| integrations-migrations | 233ded03f069 |

Healthy: frontend, gateway, identity-api, controlplane-api, orchestrator-api, integrations-api, worker-service, postgres, rabbitmq, n8n. Identity/ControlPlane/Orchestrator/Integrations migrations and both Data Protection init jobs exited 0. The optional Local Copilot sidecar remains stopped; no Copilot operation was requested.

Frontend `/` and `/runtimes`, Gateway/Integrations live/ready and n8n readiness returned 200. Anonymous runtime catalog returned 401. All three RabbitMQ queues had messages_ready=0, unacknowledged=0 and one consumer.

Before correction, safe log classification confirmed Gateway Hosting.Diagnostics EventIds 1/2 contained SignalR access_token query values. Raw log lines/tokens were never printed. Gateway now suppresses that unsafe framework Information category and uses method/path/status/duration logs without query, headers or body. Historical logs were not deleted. Fresh post-deploy scan: Error/Critical/Unhandled/fail=0, known secret value matches=0, JWT-pattern matches=0, synthetic query value matches=0.

All six standard named volumes retained their original names/creation dates: PostgreSQL, RabbitMQ, Identity/Integrations Data Protection, n8n and Local Copilot home. No down, down -v, pruning or database cleanup was used.

## Manual browser smoke

The single allowed automation retry again could not determine the Chrome URL; no further automated app inputs were issued. On 2026-11-19 (Europe/Kyiv), the user confirmed **smoke OK** for the post-deploy checks below. Browser UI acceptance is therefore manually confirmed, not claimed as successful automation. Secret omission from API responses is independently covered by the DTO/Angular regression tests above.

1. Ctrl+F5 at http://localhost:8080/runtimes.
2. Check n8n Experimental, Verified=false, safe reason/code, Last health check and empty secret input.
3. At /agents/new choose AI: n8n and OpenClaw must be disabled.
4. Do not launch another Run, Resume or AI generation.

## Complete Git status

Snapshot includes this report itself; working tree intentionally remains uncommitted. Modified=70, untracked=38, staged=0.

```text
## feature/stage-5.1-runtime-adapters
 M .env.example
 M AiControlCenter_план_реалізації.md
 M README.md
 M docker-compose.yml
 M frontend/ai-control-center-angular/README.md
 M frontend/ai-control-center-angular/src/app/app.routes.ts
 M frontend/ai-control-center-angular/src/app/features/agents/agent-api.service.spec.ts
 M frontend/ai-control-center-angular/src/app/features/agents/agent-form.component.html
 M frontend/ai-control-center-angular/src/app/features/agents/agent-form.component.spec.ts
 M frontend/ai-control-center-angular/src/app/features/agents/agent-form.component.ts
 M frontend/ai-control-center-angular/src/app/features/agents/agent-list.component.html
 M frontend/ai-control-center-angular/src/app/features/agents/agent.models.ts
 M frontend/ai-control-center-angular/src/app/features/operations/operations-center.component.spec.ts
 M frontend/ai-control-center-angular/src/app/features/runs/run-api.service.spec.ts
 M frontend/ai-control-center-angular/src/app/features/runs/run-api.service.ts
 M frontend/ai-control-center-angular/src/app/features/runs/run-detail.component.html
 M frontend/ai-control-center-angular/src/app/features/runs/run-detail.component.spec.ts
 M frontend/ai-control-center-angular/src/app/features/runs/run-detail.component.ts
 M frontend/ai-control-center-angular/src/app/features/runs/run.models.ts
 M frontend/ai-control-center-angular/src/app/layout/shell.component.html
 M src/BuildingBlocks/AiControlCenter.Contracts/AgentRunContracts.cs
 M src/BuildingBlocks/AiControlCenter.Grpc.Contracts/Protos/agent_execution.proto
 M src/Gateway/AiControlCenter.Gateway/Program.cs
 M src/Services/ControlPlane/AiControlCenter.ControlPlane.Api/AgentDefinitionRequests.cs
 M src/Services/ControlPlane/AiControlCenter.ControlPlane.Api/Grpc/AgentCatalogGrpcService.cs
 M src/Services/ControlPlane/AiControlCenter.ControlPlane.Api/Grpc/AgentModelRouteValidator.cs
 M src/Services/ControlPlane/AiControlCenter.ControlPlane.Api/Program.cs
 M src/Services/ControlPlane/AiControlCenter.ControlPlane.Application/Abstractions.cs
 M src/Services/ControlPlane/AiControlCenter.ControlPlane.Application/AgentDefinitionApplicationService.cs
 M src/Services/ControlPlane/AiControlCenter.ControlPlane.Application/AgentDefinitionModels.cs
 M src/Services/ControlPlane/AiControlCenter.ControlPlane.Application/AgentDefinitionValidators.cs
 M src/Services/ControlPlane/AiControlCenter.ControlPlane.Domain/AgentDefinition.cs
 M src/Services/ControlPlane/AiControlCenter.ControlPlane.Infrastructure/Persistence/AgentDefinitionConfiguration.cs
 M src/Services/ControlPlane/AiControlCenter.ControlPlane.Infrastructure/Persistence/AgentDefinitionRepository.cs
 M src/Services/ControlPlane/AiControlCenter.ControlPlane.Infrastructure/Persistence/Migrations/ControlPlaneDbContextModelSnapshot.cs
 M src/Services/Identity/AiControlCenter.Identity.Api/Dockerfile
 M src/Services/Integrations/AiControlCenter.Integrations.Api/Program.cs
 M src/Services/Integrations/AiControlCenter.Integrations.Api/appsettings.json
 M src/Services/Integrations/AiControlCenter.Integrations.Application/Abstractions.cs
 M src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/DependencyInjection.cs
 M src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Persistence/IntegrationsDbContext.cs
 M src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Persistence/Migrations/IntegrationsDbContextModelSnapshot.cs
 M src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Security/ProviderCredentialProtector.cs
 M src/Services/Integrations/README.md
 M src/Services/Orchestrator/AiControlCenter.Orchestrator.Api/AgentRunEndpointExtensions.cs
 M src/Services/Orchestrator/AiControlCenter.Orchestrator.Api/AgentRunRequests.cs
 M src/Services/Orchestrator/AiControlCenter.Orchestrator.Api/Grpc/AgentCatalogClient.cs
 M src/Services/Orchestrator/AiControlCenter.Orchestrator.Api/Grpc/RunProgressGrpcService.cs
 M src/Services/Orchestrator/AiControlCenter.Orchestrator.Api/Messaging/AgentRunTransport.cs
 M src/Services/Orchestrator/AiControlCenter.Orchestrator.Api/Program.cs
 M src/Services/Orchestrator/AiControlCenter.Orchestrator.Application/Abstractions.cs
 M src/Services/Orchestrator/AiControlCenter.Orchestrator.Application/AgentRunApplicationService.cs
 M src/Services/Orchestrator/AiControlCenter.Orchestrator.Application/AgentRunModels.cs
 M src/Services/Orchestrator/AiControlCenter.Orchestrator.Application/DependencyInjection.cs
 M src/Services/Orchestrator/AiControlCenter.Orchestrator.Domain/AgentRun.cs
 M src/Services/Orchestrator/AiControlCenter.Orchestrator.Infrastructure/DependencyInjection.cs
 M src/Services/Orchestrator/AiControlCenter.Orchestrator.Infrastructure/Persistence/AgentRunConfiguration.cs
 M src/Services/Orchestrator/AiControlCenter.Orchestrator.Infrastructure/Persistence/Migrations/OrchestratorDbContextModelSnapshot.cs
 M src/Services/Orchestrator/AiControlCenter.Orchestrator.Infrastructure/Persistence/OrchestratorDbContext.cs
 M src/Services/Orchestrator/README.md
 M src/Services/Worker/AiControlCenter.Worker.Service/Messaging/AiAgentRunConsumer.cs
 M src/Services/Worker/AiControlCenter.Worker.Service/Program.cs
 M src/Services/Worker/README.md
 M tests/Integration/AiControlCenter.Gateway.IntegrationTests/GatewayWebSocketKestrelTests.cs
 M tests/Integration/AiControlCenter.Services.IntegrationTests/AgentModelRouteValidatorTests.cs
 M tests/Integration/AiControlCenter.Services.IntegrationTests/OrchestratorMigrationTests.cs
 M tests/Integration/AiControlCenter.Services.IntegrationTests/OrchestratorRunTests.cs
 M tests/Integration/AiControlCenter.Services.IntegrationTests/WorkerConsumerTests.cs
 M tests/Unit/AiControlCenter.ControlPlane.UnitTests/AgentDefinitionTests.cs
 M tests/Unit/AiControlCenter.Orchestrator.UnitTests/AgentRunTests.cs
?? docker/n8n/README.md
?? docker/n8n/workflows/aicontrolcenter-n8n-webhook-v1.json
?? docs/architecture/agent-runtime-adapters.md
?? frontend/ai-control-center-angular/src/app/features/runtimes/runtime-api.service.spec.ts
?? frontend/ai-control-center-angular/src/app/features/runtimes/runtime-api.service.ts
?? frontend/ai-control-center-angular/src/app/features/runtimes/runtime-connections.component.html
?? frontend/ai-control-center-angular/src/app/features/runtimes/runtime-connections.component.spec.ts
?? frontend/ai-control-center-angular/src/app/features/runtimes/runtime-connections.component.ts
?? frontend/ai-control-center-angular/src/app/features/runtimes/runtime.models.ts
?? scripts/verification/Test-N8nWebhookConcurrency.ps1
?? src/Gateway/AiControlCenter.Gateway/SafeGatewayRequestLoggingMiddleware.cs
?? src/Services/ControlPlane/AiControlCenter.ControlPlane.Infrastructure/Persistence/Migrations/20261112125228_AddAgentRuntimeSelection.Designer.cs
?? src/Services/ControlPlane/AiControlCenter.ControlPlane.Infrastructure/Persistence/Migrations/20261112125228_AddAgentRuntimeSelection.cs
?? src/Services/Integrations/AiControlCenter.Integrations.Api/AgentRuntimeConnectionEndpoints.cs
?? src/Services/Integrations/AiControlCenter.Integrations.Api/AgentRuntimeExecutionGrpcService.cs
?? src/Services/Integrations/AiControlCenter.Integrations.Application/AgentRuntimeConnectionService.cs
?? src/Services/Integrations/AiControlCenter.Integrations.Application/AgentRuntimeModels.cs
?? src/Services/Integrations/AiControlCenter.Integrations.Domain/AgentRuntimeConnection.cs
?? src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Persistence/AgentRuntimeConnectionConfiguration.cs
?? src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Persistence/Migrations/20261112125253_AddAgentRuntimeConnections.Designer.cs
?? src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Persistence/Migrations/20261112125253_AddAgentRuntimeConnections.cs
?? src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Runtimes/AgentRuntimeAdapters.cs
?? src/Services/Orchestrator/AiControlCenter.Orchestrator.Api/Grpc/AgentRuntimeCancellationClient.cs
?? src/Services/Orchestrator/AiControlCenter.Orchestrator.Application/ExternalExecutionApplicationService.cs
?? src/Services/Orchestrator/AiControlCenter.Orchestrator.Domain/ExternalExecution.cs
?? src/Services/Orchestrator/AiControlCenter.Orchestrator.Infrastructure/Persistence/ExternalExecutionConfiguration.cs
?? src/Services/Orchestrator/AiControlCenter.Orchestrator.Infrastructure/Persistence/ExternalExecutionRepository.cs
?? src/Services/Orchestrator/AiControlCenter.Orchestrator.Infrastructure/Persistence/Migrations/20261112225602_AddExternalExecutions.Designer.cs
?? src/Services/Orchestrator/AiControlCenter.Orchestrator.Infrastructure/Persistence/Migrations/20261112225602_AddExternalExecutions.cs
?? src/Services/Orchestrator/AiControlCenter.Orchestrator.Infrastructure/Persistence/Migrations/20261113154236_AddExternalExecutionCancellationMarkers.Designer.cs
?? src/Services/Orchestrator/AiControlCenter.Orchestrator.Infrastructure/Persistence/Migrations/20261113154236_AddExternalExecutionCancellationMarkers.cs
?? src/Services/Orchestrator/AiControlCenter.Orchestrator.Infrastructure/Persistence/Migrations/20261115195434_HardenExternalExecutionRetention.Designer.cs
?? src/Services/Orchestrator/AiControlCenter.Orchestrator.Infrastructure/Persistence/Migrations/20261115195434_HardenExternalExecutionRetention.cs
?? tests/Integration/AiControlCenter.Services.IntegrationTests/ExternalExecutionApplicationServiceTests.cs
?? tests/Unit/AiControlCenter.Integrations.UnitTests/AgentRuntimeAdapterTests.cs
?? tests/Unit/AiControlCenter.Integrations.UnitTests/AgentRuntimeConnectionServiceTests.cs
?? tests/Unit/AiControlCenter.Orchestrator.UnitTests/ExternalExecutionTests.cs
?? docs/verification/stage-5.1-acceptance.md
```

## Official references

- [Pinned n8n webhook implementation](https://raw.githubusercontent.com/n8n-io/n8n/n8n%402.47.5/packages/cli/src/webhooks/webhook-helpers.ts)
- [n8n Data Tables](https://docs.n8n.io/build/work-with-data/data-tables/)
- [n8n workflow static data limits](https://docs.n8n.io/code/cookbook/builtin/get-workflow-static-data/)
- [Hermes API server / Runs](https://hermes-agent.nousresearch.com/docs/user-guide/features/api-server)
- [Pinned Hermes source](https://raw.githubusercontent.com/NousResearch/hermes-agent/v0.23.1/gateway/platforms/api_server.py)
- [OpenClaw external apps](https://docs.openclaw.ai/gateway/external-apps)
- [Pinned OpenClaw agent RPC](https://raw.githubusercontent.com/openclaw/openclaw/v2026.11.3/src/gateway/server-methods/agent.ts)
