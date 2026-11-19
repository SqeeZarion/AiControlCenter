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

Stage 5.1 не прирівнює liveness до готовності виконання: n8n має перевірений deterministic webhook без доведеної upstream deduplication, Hermes — лише live health/capability PoC без LLM provider. Обидва `Experimental`, `Verified=false` і не проходять server-side execution resolution. OpenClaw залишається fail-closed `Unsupported` до реалізації офіційного Gateway protocol. Поточні обмеження та operational runbook описані в [Agent Runtime Adapters](../../../docs/architecture/agent-runtime-adapters.md).

[Межі сервісів](../../../docs/architecture/service-boundaries.md)
