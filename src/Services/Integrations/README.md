# Integrations

Integrations володіє user-scoped підключеннями AI-провайдерів і Agent Runtime connections, OAuth flow GitHub Copilot, write-only secrets, dynamic model catalog, контекстним шифруванням credentials, trusted route/runtime resolution, atomic budget reservations, allowlisted tool execution і authenticated gRPC. `IAgentRuntimeAdapter` нормалізує capability/health/start/status/cancel для Hermes, n8n і OpenClaw; непідтверджені контракти залишаються fail-closed. У тестах доступний безкоштовний `DeterministicTestProvider`; live paid requests під час перевірки не виконуються.

```mermaid
flowchart LR
    Gateway --> Api["Integrations.Api"]
    Api --> Application
    Api --> Infrastructure
    Infrastructure --> Db["PostgreSQL integrations"]
    Orchestrator -->|"resolve routes"| Api
    Worker -->|"execute provider"| Api
```

- [Api](AiControlCenter.Integrations.Api/README.md)
- [Application](AiControlCenter.Integrations.Application/README.md)
- [Infrastructure](AiControlCenter.Integrations.Infrastructure/README.md)
- [AI providers architecture](../../../docs/architecture/ai-providers.md)
- [Agent Runtime Adapters](../../../docs/architecture/agent-runtime-adapters.md)

`AiControlCenter.Integrations.Domain` містить `ProviderConnection` та одноразовий OAuth state. Credentials ніколи не повертаються через DTO.

Stage 5.1 не прирівнює liveness до готовності виконання. n8n default-deny; лише конкретний owner/connection може отримати persisted Admin-допуск після read-only inspection published JWT workflow. Зміни configuration/credentials/published version вимагають нового підтвердження; перед dispatch grant перевіряється повторно під PostgreSQL lock, а durable admission комітиться до HTTP. `Experimental=true` і `SupportsIdempotency=false` залишаються. Hermes має окремий [owner-scoped Admin approval](../../../docs/architecture/agent-runtime-adapters.md#контрольований-допуск-hermes), лишаючись `VerifiedContract=false / Experimental=true`; OpenClaw — fail-closed Unsupported. [n8n grant/revoke runbook та race boundary](../../../docs/architecture/agent-runtime-adapters.md#контрольований-допуск-n8n--22-листопада-2026) описують точні межі, без exactly-once чи production-readiness тверджень.

[Межі сервісів](../../../docs/architecture/service-boundaries.md)

OpenClaw controlled Start має окремий default-off server opt-in `AgentRuntimes__OpenClawExecution__Enabled`. Сам прапорець не дає права на execution: потрібні актуальні owner/connection Admin grant, profile revision і paired credential version, повторно перевірені в атомарній admission транзакції до WSS. Без opt-in старий Unsupported gate збережено; глобальний Verified не вмикається. Явний `SystemInstructionMode=AdditionalSystemInstructions` додає інструкції до prepared agent, не замінює його системні правила. Model/tools overrides не підтримуються. [Race/recovery boundary та межі поточної перевірки](../../../docs/architecture/agent-runtime-adapters.md#openclaw-контрольований-start-default-deny).
