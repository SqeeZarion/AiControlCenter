# Agent Runtime Adapters

## Призначення і межі

Stage 5.1 додає єдиний versioned контракт делегованого виконання агентів, не створюючи другу систему Run state. `AgentRun` і `RunStep` залишаються в Orchestrator, а зовнішній runtime ніколи не отримує доступ до PostgreSQL або RabbitMQ і не може самостійно завершити Run чи запустити fallback.

`NativeOpenAI` — історична назва persisted enum. У UI він називається **Native Worker** і означає чинний Stage 5 шлях через Worker та owner-scoped provider routes; це не прямий виклик OpenAI.

```mermaid
flowchart LR
    UI[Angular] --> GW[Gateway]
    GW --> ORCH[Orchestrator]
    ORCH --> MQ[RabbitMQ]
    MQ --> WORKER[Worker]
    WORKER -->|Native Worker| PROVIDERS[Provider route in Integrations]
    WORKER -->|Delegated runtime| GRPC[Integrations gRPC]
    GRPC --> ADAPTER[IAgentRuntimeAdapter v1]
    ADAPTER --> EXT[Hermes / n8n]
    WORKER -->|normalized progress| ORCH
    ORCH --> DB[(Orchestrator DB)]
    ORCH --> HUB[SignalR]
    HUB --> UI
```

## Контракт адаптера

`IAgentRuntimeAdapter` має п’ять операцій: `GetCapabilitiesAsync`, `GetHealthAsync`, `StartAsync`, `GetStatusAsync` і `CancelAsync`. Start отримує owner, Run, step, operation/correlation/idempotency identifiers, bounded input, deadline та cancellation token. Connection ID і secret резолвить тільки Integrations; RabbitMQ не містить endpoint або credential.

Normalized response містить state, safe error, external execution ID, next poll time та dispatch evidence:

- `NotStarted` — зовнішній dispatch доведено не розпочато;
- `DispatchStarted` — виклик почався, acceptance ще не підтверджено;
- `TransportAccepted` — runtime повернув стабільний external ID;
- `OutcomeUnknown` — неможливо довести, чи runtime створив execution.

`OutcomeUnknown` зберігається як `Ambiguous`; автоматичний redispatch, retry і fallback блокуються.

## Native та delegated flow

```mermaid
sequenceDiagram
    participant O as Orchestrator
    participant Q as RabbitMQ
    participant W as Worker
    participant I as Integrations
    participant R as External runtime

    O->>Q: immutable Run snapshot
    Q->>W: ExecuteAiAgentRunV1
    W->>O: Begin Run + RunStep
    alt Native Worker
        W->>I: resolve/execute provider route
        I-->>W: provider result/receipt
    else Delegated runtime
        W->>O: register deterministic ExternalExecution
        W->>I: Start(owner, connection, operation, idempotency)
        I->>R: documented runtime request
        R-->>I: external ID + normalized state
        I-->>W: acceptance evidence
        loop bounded polling with backoff and jitter
            W->>I: GetStatus(external ID)
            I->>R: documented status request
            R-->>I: normalized state/result
            W->>O: persist ExternalExecution progress
        end
    end
    W->>O: terminal step and Run result
```

Worker створює deterministic `ExternalExecution.Id` із `RunId + operationId`. Після process crash RabbitMQ redelivery повторно реєструє той самий ID. Якщо persisted execution має підтверджений `Submitted/Running` та external ID, Worker продовжує polling із первісним deadline. Якщо execution уже terminal, Worker завершує Run із persisted result/error без повторного dispatch. Лише неповний `Requested/Dispatching`, для якого неможливо довести acceptance boundary, блокується fail-closed.

## ExternalExecution lifecycle

`ExternalExecution` зберігає owner/Run/RunStep, runtime connection, operation/correlation/idempotency identifiers, external ID, normalized status, dispatch state, bounded result/error, timestamps, deadline, next poll, poll/callback counters і PostgreSQL `xmin` concurrency token.

```mermaid
stateDiagram-v2
    [*] --> Requested
    Requested --> Dispatching: DispatchCallStarted
    Dispatching --> Submitted: RuntimeAccepted + external ID
    Dispatching --> Ambiguous: outcome unknown
    Submitted --> Running: poll
    Running --> Running: poll
    Submitted --> Succeeded
    Running --> Succeeded
    Submitted --> Failed
    Running --> Failed
    Submitted --> Cancelled
    Running --> Cancelled
    Submitted --> Ambiguous: deadline without terminal proof
    Running --> Ambiguous: deadline without terminal proof
    Succeeded --> [*]
    Failed --> [*]
    Cancelled --> [*]
    Ambiguous --> [*]
```

Terminal entity immutable: late polling/callback result, dispatch evidence і duplicate sequence не переписують outcome; прийнятий external ID також не може бути замінений іншим. `UpdatedAt` є останнім persisted status observation, `SubmittedAt` — acceptance time, `PollAttempts` — кількість running observations. Callback counters зарезервовані в schema, але callback transport не активований. Foreign keys використовують `Restrict`, тому видалення Run/RunStep не каскадно стирає історичний execution record.

## Кероване скасування

Кнопка скасування з'являється лише для owner-scoped delegated execution, яке має зовнішній ID і runtime capability `supportsCancel=true`. UI не визначає цю можливість самостійно: перед mutation Orchestrator повторно перевіряє capability через Integrations і перевіряє persisted owner, runtime type, connection та поточний стан Run.

`CancellationRequestedAt` зберігається до виклику adapter, а `CancellationConfirmedAt` — лише після підтвердженого terminal `Cancelled`. Повторний click використовує стабільний idempotency key, похідний від `ExternalExecution.Id`, і не створює інший cancel operation. Якщо transport outcome невідомий, execution стає `Ambiguous`, Run завершується fail-closed, а автоматичний redispatch, retry і fallback не дозволяються. Deterministic відмова cancel не підміняє поточний execution outcome.

Hermes рекламує cancel capability за перевіреним Runs API. n8n fixture і OpenClaw її не рекламують, тому UI не пропонує cancel та Orchestrator відхиляє forged cancel request до виклику adapter.

## Callback policy

У цій реалізації callback endpoints **не створені**. Для перевірених контрактів використовується polling (Hermes) або synchronous response (AiControlCenter n8n fixture). Офіційний підписаний callback contract для цих обраних поверхонь не підтверджений. Тому `supportsCallback=false`; opaque callback tokens не генеруються, а неперевірений webhook не може змінити Run.

## Capability matrix

Дані нижче — research і live-verification snapshot на 17 листопада 2026. Capability cards у UI приходять із backend, а не hardcoded у Angular. `Live verified` означає тільки те, що прямо зазначено в таблиці; health probe не прирівнюється до execution proof.

| Runtime       | Version                                                                                                             | Contract                                                         |                                                    Start |              Poll |                       Callback |         Cancel |                                                  Health | Live verified                                                                       |      Production ready |
| ------------- | ------------------------------------------------------------------------------------------------------------------- | ---------------------------------------------------------------- | -------------------------------------------------------: | ----------------: | -----------------------------: | -------------: | ------------------------------------------------------: | ----------------------------------------------------------------------------------- | --------------------: |
| Native Worker | AiControlCenter Stage 5                                                                                             | RabbitMQ + Worker + Integrations gRPC                            |                                                      Так | internal progress |                  SignalR до UI |             Ні |                                                     Так | Так, existing production-like path і automated tests                                | Так для Stage 5 scope |
| n8n           | 2.47.5, image digest `sha256:e29e9cc965a16d07d989f115f729f8a1c7aff58688d4850247fa495d4d7aae2f`                      | `aicontrolcenter.n8n-webhook.v1`, synchronous webhook, HS256 JWT | Contract так; звичайний dispatch blocked як Experimental |                Ні |                             Ні |             Ні |                                    `/healthz/readiness` | Так для deterministic E2E, ID `10`; concurrency guarantee провалена, Verified=false |                    Ні |
| Hermes        | v0.23.1, commit `3b42157`, image digest `sha256:276d44685c65c0cb2a25f190b63c65c8906f9dc76486fb1c05ae71b5826bda08`   | official Runs API v1                                             |                Advertised; dispatch Experimental/blocked |        Advertised |                             Ні |     Advertised |                                            `/v1/health` | Execution false; лише health/capabilities official container                        |                    Ні |
| OpenClaw      | 2026.11.3, commit `847611d`, image digest `sha256:e73f689d663567f0fe3c5a85c54beb3e102dc21f0814bf375e9039ee2d2df51b` | official Gateway WebSocket protocol v4                           |                                           Не реалізовано |    Не реалізовано | protocol events не інтегровані | Не реалізовано | `/healthz`, `/readyz`, authenticated Gateway health RPC | Execution false; лише health/protocol probe                                         |                    Ні |

### Live PoC evidence

Реальний користувач через штатний frontend/Gateway створив deterministic n8n Agent Run `6e9636d4-25f2-4757-b842-400637466fff`, correlation `0HNQ4UI113GLS:00000001`. PostgreSQL підтвердила рівно один Run та ExternalExecution `65d8ccf2-a739-965d-b578-6ac75e37e6f0`, обидва `Succeeded`, dispatch `TransportAccepted`, external ID `10`; Step `Succeeded` із completion timestamp. Result: `n8n deterministic execution 10 completed`. Read-only n8n SQLite query знайшла рівно один execution для correlation, з тим самим contract/idempotency key `6e9636d425f24757b842400637466fff:runtime:1`. Provider attempts — 0; жоден model call не виконувався. Це доказ E2E до ввімкнення blocked Experimental gate, не дозвіл обійти новий production guard.

Перед цим вручну створений Run `05f2f7e5-66b6-478c-ac4c-016ab22ffb58` коректно завершився `Failed` через неправильний signing secret (`runtime_authentication_failed`, без upstream execution ID). Порівняння fingerprint без розкриття secret підтвердило mismatch. Користувач виправив existing connection через write-only UI та створив один окремий контрольний Run вище. Старий Run/receipt не змінювався, Resume не виконувався. Загалом два ручні Runs — одна auth failure і один success; це не duplicate dispatch одного Run.

- n8n official container став `healthy`, production webhook прийняв короткоживучий JWT і повернув фактичні execution IDs. Після recreate той самий named volume зберіг workflow, credential і published state. Неправильний підпис повернув `403`, а невідома версія контракту — typed `422 contract_version_unsupported` із фактичним n8n execution ID.
- Hermes official v0.23.1 container повернув `200` на `/v1/health` і advertised `run_submission`, `run_status`, `run_stop`. Санітизований startup diagnostic зафіксував `nous_auth_missing`: official documentation вимагає хоча б один LLM provider. Run не створювався, model request і платний виклик не виконувалися.
- OpenClaw official 2026.11.3 container пройшов `/healthz`, `/readyz` та authenticated Gateway health RPC (`ok=true`) у режимі `--allow-unconfigured`; жоден agent method не викликався. Documentation підтверджує WebSocket protocol v4, `connect` handshake, scopes і accepted/final agent responses. Agent execution запускає provider-backed agent turn, а credential-free deterministic operation не задокументована. Тому поточний HTTP stub не підмінюється неофіційним transport і `OpenClaw` залишається `Unsupported`.

### Історичний n8n idempotency boundary та поточний gate

До corrective pass 20 листопада AiControlCenter зберігав deterministic `ExternalExecution`, але не мав окремого admission gate в Integrations. Production webhook n8n створює власний execution до виконання workflow nodes: прямий повторний HTTP delivery з тим самим `Idempotency-Key` може створити другий upstream execution, навіть якщо workflow одразу розпізнає duplicate. Новий durable decorator нижче закриває цей boundary для викликів через Integrations. Він не робить stock webhook ідемпотентним і не відкриває production dispatch; ambiguous retry/fallback лишаються заблокованими.

Контрольований concurrent PoC pinned n8n 2.47.5 відправив два одночасні deterministic requests із key/correlation `concurrency-91614127ae714d008663b6aca6e6eee0`: обидва отримали `200`, але upstream execution IDs — `8` і `9`. Read-only SQLite metadata підтвердила два `success` executions. Це не exactly-once гарантія. Відтворення: `scripts/verification/Test-N8nWebhookConcurrency.ps1 -ConfirmDeterministicWorkflow`; script друкує тільки safe IDs/status, не secret/JWT/raw response.

Тому n8n має `Experimental=true`, `VerifiedContract=false`, `SupportsIdempotency=false`. Навіть persisted legacy `Healthy` connection проєктується як `Experimental`; server-side resolution блокує execution до transport, а Angular не дозволяє вибрати його для нових запусків. Hermes також лишається `Experimental` без live execution proof. Health успіх не вмикає Verified. Це безпечний blocked fallback, не реалізація durable deduplication. Regression із двома конкурентними application requests підтверджує нуль upstream calls за цього guard.

Офіційні [Data Tables](https://docs.n8n.io/build/work-with-data/data-tables/) придатні для persistent markers, але документація не встановлює atomic unique-claim/admission гарантію до webhook execution. [Workflow static data](https://docs.n8n.io/code/cookbook/builtin/get-workflow-static-data/) експериментальні й можуть бути ненадійними за високої частоти. На їхній основі тут не заявляється exactly-once. Цей історичний gate збережено; новий admission layer нижче перевіряється ізольовано, без відкриття звичайного dispatch.

### Durable admission до n8n HTTP dispatch — 20 листопада 2026

Production DI реєструє `DurableN8nAgentRuntimeAdapter`, який обгортає наявний n8n transport. Шлях: Orchestrator `ExternalExecution` → Worker → authenticated Integrations gRPC → незмінний runtime gate → durable adapter → n8n webhook. Новий механізм не обходить gate: `Experimental=true`, `VerifiedContract=false`, `SupportsIdempotency=false` залишаються незмінними; звичайні Start requests і раніше заблоковано resolution service.

Таблиця Integrations `n8n_dispatch_admissions` має composite primary key `(owner_user_id, runtime_connection_id, idempotency_key)`. Атомарний `INSERT ... ON CONFLICT DO NOTHING` комітиться **до** HTTP і поза caller ambient transaction. Лише переможець insert може викликати transport. Кілька інстансів використовують одну PostgreSQL, а не process lock, cache чи workflow static data. Workflow не отримує доступу до цієї БД.

- SHA-256 рахується з serialized UTF-8 immutable context: версія схеми, owner/connection, endpoint/configuration/secret version, Run/step/operation/correlation/key, input/system prompt і UTC deadline. Input і secret у admission row не записуються.
- Повтор із відмінним hash повертає `Failed / NotStarted / n8n_idempotency_conflict` без dispatch. Owner і connection мають окремі namespaces; чужий owner відхиляється до БД/HTTP.
- Повтор незміненого запиту повертає persisted normalized result разом з upstream ID. За незавершеного першого виклику дозволено лише bounded read-only reconciliation wait (20 секунд); другий HTTP не відправляється.
- Одразу після claim зберігається консервативний `OutcomeUnknown`. Якщо процес завершився до або після відправлення, але до result commit, orphaned claim ніколи автоматично не забирається іншим інстансом. Після bounded wait повертається `Ambiguous / OutcomeUnknown`.
- Втрата відповіді/невідомий exception/cancellation зберігає `Ambiguous`; підтверджений результат зберігається як `Completed`. Result commit має окремий п’ятисекундний bound і перевіряє claim token. Worker застосовує чинний terminal fail-closed lifecycle, без retry, fallback або Resume.
- Tombstones не мають TTL чи автоматичного cleanup; FK до connection — `Restrict`. Не видаляти/відкочувати admission records після dispatch і не відновлювати стару БД як спосіб retry. Втрата admission storage, різні БД інстансів або прямий виклик webhook поза adapter лежать за межами гарантії.

Це **at-most-one admission/dispatch через цей adapter**, не exactly-once виконання. Claim без результату не доводить, що workflow виконався. Crash між claim і HTTP може означати нуль executions; crash після прийняття може означати невідомий результат. Повний стандартний Docker/browser шлях з новою migration в цьому завданні не розгортався.

Поточний real-n8n тест використовує окремі PostgreSQL і pinned n8n 2.47.5 Testcontainers та **незмінений production JWT workflow** з окремим випадковим тестовим HS256 credential. Два незалежні OS-процеси з production DI синхронізуються за обома SQL insert attempts і transport barrier: після release SQLite n8n містить один success execution, ID якого збігається з persisted result. Третій процес повертає replay без нового HTTP. Wrong-signature та expired JWT негативні контроли залишають нуль executions. Старий unauthenticated fixture цього не доводив і збережений у звіті лише як історична перевірка.

Два окремі crash regression cases примусово завершують тільки створений тестом дочірній процес (`Process.Kill`, не graceful stop): (1) committed claim, до HTTP — n8n **0 → 0** після нового процесу/replay; (2) після відповіді n8n, до admission result commit — n8n **1 → 1**. Точки crash утримуються IPC/DelegatingHandler barriers, а не sleep; незалежні DB reads підтверджують той самий claim, `OutcomeUnknown`, result NULL. Новий процес повертає `Ambiguous` без transport dispatch. У цих cases БД не підмінюється підготовленим станом. Probe — лише test executable з redirected stdin/stdout; secrets не передаються в arguments/logs. Це component/infrastructure proof з реальною JWT authentication, не нова browser/Gateway/standard-stack acceptance і не production readiness.

### Execution PoC blockers

- Hermes v0.23.1: `POST /v1/runs` створює agent turn, а не deterministic no-op. Official API documentation вимагає configured provider; source `gateway/platforms/api_server.py` і Runs API не дають підтвердженого no-model execution режиму. Потрібні окремо налаштований provider (можливий локальний) і явний дозвіл на model call. Без цього Start/Status/Result/Cancel/timeout execution PoC **не виконано**, `Live verified=false` для execution.
- OpenClaw 2026.11.3: official protocol має authenticated handshake і `agent`/`agent.wait`, але agent method запускає provider-backed turn. Health RPC не замінює execution. Потрібні підтримуваний model backend, явний дозвіл та реалізація/перевірка versioned WS adapter; до цього `Unsupported`, `VerifiedContract=false`, selection disabled. Неофіційний no-op або reverse-engineered REST wrapper не додається.

### Manual browser verification

Єдина повторна спроба Computer Use не змогла визначити URL Chrome; подальші автоматизовані UI inputs не виконувалися. 19 листопада 2026 користувач підтвердив `smoke OK` після ручної перевірки оновленого stack: `/runtimes` показує `Experimental`, `Verified: false`, capabilities, safe error/code, Last health check і порожнє Secret поле; у `/agents/new` OpenClaw/n8n disabled. Browser UI smoke закрито ручним підтвердженням, а не успішною автоматизацією. Відсутність secret у response окремо покрита DTO/Angular regression tests.

### Safe Gateway request logging

Fresh scan виявив JWT у framework request-start/finish logs через SignalR `access_token` query. Gateway обмежує цей framework category до Warning та зберігає корисні request logs через path-only middleware (method/path/status/duration, без query/headers/body). Real-Kestrel regression перевіряє відсутність synthetic credential навіть за verbose Hosting config. Старі logs не видалялися; це не твердження про відсутність історичного витоку.

Офіційні джерела:

- Hermes API Server / Runs API: <https://hermes-agent.nousresearch.com/docs/user-guide/features/api-server>
- Hermes providers requirement: <https://hermes-agent.nousresearch.com/docs/integrations/providers>
- Hermes repository/releases/licence: <https://github.com/NousResearch/hermes-agent>
- OpenClaw Gateway protocol: <https://docs.openclaw.ai/gateway/protocol>
- OpenClaw external apps and agent lifecycle: <https://docs.openclaw.ai/gateway/external-apps>
- OpenClaw repository/releases: <https://github.com/openclaw/openclaw>
- n8n repository/releases/licence: <https://github.com/n8n-io/n8n>

## Runtime connections і secrets

Connection owner-scoped і містить runtime type, display name, allowlisted base URL, capability/health metadata, bounded JSON configuration та encrypted secret. Secret вводиться write-only, шифрується existing Data Protection із purpose binding `runtime + owner + connection + secret version`; DTO повертає лише fingerprint.

Захист HTTP adapter:

- тільки absolute `http/https` base endpoint із allowlisted host;
- user info, query і fragment заборонені;
- configured allowlist приймає лише trusted ASCII DNS names: IP literals, `localhost`, trailing dot, IDN/punycode та некоректні labels відхиляються;
- redirects і environment proxy вимкнені, тому allowlisted host не підміняється redirect/proxy route;
- n8n `webhookPath` мусить бути relative і не може замінити allowlisted host;
- JSON response читається через `ResponseHeadersRead` і обмежується 1 MiB після явної bounded gzip/deflate/Brotli decompression; unknown/multiple encodings fail-closed;
- configuration key names із `secret`, `password`, `token`, `credential`, `apiKey` або `authorization` заборонені — такі значення вводяться тільки у write-only secret field;
- raw response, Authorization header і secret не зберігаються та не повертаються в UI.

Allowed hosts задаються deployment configuration:

```dotenv
HERMES_RUNTIME_HOST=hermes
OPENCLAW_RUNTIME_HOST=openclaw
N8N_RUNTIME_HOST=n8n
```

Ці змінні не запускають upstream runtime автоматично. Runtime має бути окремо розгорнутий у довіреній Docker network і доступний за відповідним service DNS. Exact hostname allowlist є deployment trust boundary: Docker/cluster DNS і network policy не повинні дозволяти недовіреній стороні переприв'язати ці імена. AiControlCenter images не містять Hermes, n8n або OpenClaw.

Приклад Hermes connection (secret вводиться окремим password field):

```text
Runtime: Hermes
Endpoint: http://hermes:8642
Configuration: {}
```

Hermes має бути налаштований із `API_SERVER_ENABLED=true` та власним `API_SERVER_KEY`; key не додається у JSON чи Git.

Приклад n8n connection для versioned workflow:

```json
{
  "contract": "aicontrolcenter.n8n-webhook.v1",
  "webhookPath": "webhook/aicontrolcenter-agent-v1"
}
```

Write-only secret є спільним HS256 signing key. AiControlCenter передає не secret, а короткоживучий JWT; n8n перевіряє його official JWT Auth credential. Workflow синхронно повертає bounded JSON із фактичним `executionId`, terminal `output`, contract/workflow version і request bindings. Відсутність ID/output або невідповідність binding класифікується як ambiguous.

## Health і troubleshooting

Health probe не запускає Run або AI generation. Поточні persisted status: `NotConfigured`, `Healthy`, `Degraded`, `Unavailable`, `Unsupported`, `Unknown`, `Revoked`. `AuthenticationFailed` і `VersionMismatch` поки повертаються як safe error codes, а не окремі persisted enum values; це лишається Stage 5.1 health-model gap. Для діагностики перевіряйте:

1. service DNS усередині Compose network, а не `localhost`;
2. host у `AgentRuntimes:AllowedHosts`;
3. runtime contract/version і capability response;
4. write-only secret та health status;
5. Orchestrator `ExternalExecution` dispatch state і safe error;
6. RabbitMQ Worker consumer і backlog.

`OpenClaw` не треба «виправляти» випадковим REST/CLI wrapper: до реалізації official versioned WebSocket transport він залишається `Unsupported`. n8n workflow live-перевірений, але connection не вважається production-ready до authenticated Agent Run і вирішення upstream pre-execution idempotency. Жоден із цих gaps не змінює Native Worker path.

## Threat model і deployment policy

- runtime DNS name є deployment trust boundary; connection endpoint повторно проходить allowlist перед кожним dispatch;
- `runtime-adapters` network містить тільки n8n та Integrations; n8n не має route до PostgreSQL або RabbitMQ;
- redirects, environment proxy, URL user-info/query/fragment, IP literals, `localhost`, punycode та trailing-dot hosts блокуються;
- secret write-only, шифрується окремими key rings у Integrations та n8n і ніколи не входить до webhook body/URL;
- n8n JWT живе одну хвилину, містить `iss`, `aud`, connection reference, operation `jti`, `iat`, `nbf`, `exp`; signature перевіряє official JWT credential;
- synchronous timeout після початку dispatch є ambiguous: retry, fallback і Resume заборонені;
- callback endpoint не існує, тому replay/late-callback surface відсутній; додавати його можна лише разом із raw-body signature, timestamp/nonce store та owner/execution binding.

## Upgrade/versioning policy

1. Runtime images pinяться version tag + digest; `latest` заборонений.
2. Спочатку import у disposable environment і fixture/contract suite, потім live no-op PoC.
3. Зміна request/response schema потребує нового `contractVersion`; старий номер не перевикористовується.
4. Capability можна ввімкнути тільки після proof конкретної версії; TCP/HTTP liveness недостатньо.
5. Named volume backup/restore і rollback image перевіряються до upgrade; n8n workflow export не містить credentials.

## Runbook live-діагностики

1. Перевірити image tag/digest, container health та membership лише в очікуваних networks.
2. Перевірити `/healthz/readiness` або official health RPC без agent execution.
3. Звірити connection owner, contract version, last health code та secret fingerprint — не secret.
4. Для n8n звірити published workflow ID, workflow version, correlation/idempotency і фактичний `$execution.id`.
5. Для Hermes `nous_auth_missing`/відсутній provider є blocker до dispatch; не підмінювати його `Healthy` лише через `/v1/health`.
6. Для OpenClaw вимагати `hello-ok` protocol negotiation та official agent method; REST/CLI wrapper не є доказом adapter compatibility.
7. За невідомої acceptance boundary позначити execution `Ambiguous` і не повторювати request.
