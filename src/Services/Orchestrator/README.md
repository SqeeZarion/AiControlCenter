# Orchestrator

Orchestrator володіє `AgentRun`/`RunStep`, trusted immutable AI/runtime snapshot, `AiProviderAttempt`, `ExternalExecution`, versioned/hash-verified checkpoint, pause/resume transitions та PostgreSQL transactional outbox. Він перевіряє runnable Agent snapshot через ControlPlane gRPC, асинхронно ставить Test/AI execution у RabbitMQ і є єдиним компонентом, який застосовує terminal Run state. Зовнішні runtimes не пишуть у базу Orchestrator напряму.

```mermaid
flowchart LR
    Gateway --> Api["Orchestrator.Api"]
    Api -->|"gRPC AgentCatalog + delegated JWT"| ControlPlane
    Api -->|"EF outbox"| RabbitMQ
    Worker -->|"RunProgress gRPC"| Api
    Api --> Application
    Api --> Infrastructure
    Infrastructure --> Db["PostgreSQL orchestrator"]
```

- [Api](AiControlCenter.Orchestrator.Api/README.md)
- [Application](AiControlCenter.Orchestrator.Application/README.md)
- [Domain](AiControlCenter.Orchestrator.Domain/README.md)
- [Infrastructure](AiControlCenter.Orchestrator.Infrastructure/README.md)

[Комунікація](../../../docs/architecture/communication.md) · [Межі сервісів](../../../docs/architecture/service-boundaries.md)

[Agents, Runs і Worker](../../../docs/architecture/agents-runs-worker.md)

[AI providers, attempts і checkpoint/resume](../../../docs/architecture/ai-providers.md)

[Agent Runtime Adapters і ExternalExecution](../../../docs/architecture/agent-runtime-adapters.md)
