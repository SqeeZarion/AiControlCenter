# Worker

Каталог містить stateless executable Worker для deterministic Test workflow, native Stage 5 provider execution і делегованих runtime executions. Для delegated path Worker реєструє deterministic `ExternalExecution`, викликає Integrations gRPC, виконує bounded polling із backoff/jitter та продовжує polling після RabbitMQ redelivery лише за підтвердженим external ID.

```mermaid
flowchart LR
    RabbitMQ --> Worker["AiControlCenter.Worker.Service"]
    Worker -->|"RunProgress gRPC"| Orchestrator
    Worker -->|"AgentRuntimeExecution gRPC"| Integrations
    Worker --> Health["Health endpoints"]
```

- [AiControlCenter.Worker.Service](AiControlCenter.Worker.Service/README.md)
- [Комунікація](../../../docs/architecture/communication.md)
- [Agent Runtime Adapters](../../../docs/architecture/agent-runtime-adapters.md)
