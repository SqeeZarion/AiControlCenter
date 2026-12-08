# Agent Runtime Adapters

## Статус на 9 грудня 2026

**5.1 завершено в погодженому обсязі.** Рішення спирається на збережені acceptance-докази, зокрема два одночасні Hermes Runs у `aicc-hermes-isolation-e0ba950954` та негативні HTTP/Angular регресії unsupported cancellation. Зупинка діє лише на вибраний Hermes Run і його upstream execution; n8n/OpenClaw stop вже запущеної роботи не підтримують. Revoke, timeout і локальний статус не є доказом upstream stop. OpenClaw лишається default-off; закриття етапу не активує основний стек, не змінює grants/Verified або production readiness. Реальна LLM, recovery після рестарту OpenClaw Gateway та exactly-once не заявляються. Історичні дослідницькі snapshots і FAILED/BLOCKED у [acceptance-звіті](../verification/stage-5.1-acceptance.md) залишаються історією, не поточним статусом етапу. Цей прохід не запускає Docker/тести й не починає 5.2.

The separate, disabled-by-default [n8n async callback v2 contract](n8n-async-v2.md) adds signed terminal callbacks without replacing synchronous v1 or transferring its grants. Each execution pins an owner/connection-scoped callback key reference/version before dispatch; reconciliation of accepted work does not require a current dispatch grant. The published-workflow TOCTOU limitation remains in force within the agreed scope.

## Призначення і межі

Stage 5.1 додає єдиний versioned контракт делегованого виконання агентів, не створюючи другу систему Run state. `AgentRun` і `RunStep` залишаються в Orchestrator, а зовнішній runtime ніколи не отримує доступ до PostgreSQL або RabbitMQ і не може самостійно завершити Run чи запустити fallback.

`NativeOpenAI` — історична назва persisted enum. У UI він називається **Native Worker** і означає чинний Stage 5 шлях через Worker та owner-scoped provider routes; це не прямий виклик OpenAI.

## OpenClaw: контрольований Start, default deny

`AgentRuntimes:OpenClawExecution:Enabled` (environment: `AgentRuntimes__OpenClawExecution__Enabled`) має значення **false** за замовчуванням. Без нього OpenClaw залишається Unsupported незалежно від grant. За явного ввімкнення тільки конкретна owner/connection пара з актуальним Admin grant, профілем та підтвердженими paired credentials може пройти selection і Start. `VerifiedContract` не стає true; enabled capabilities залишаються Experimental. Це не атестація існування upstream-агента, моделі чи tools. Підготовлений upstream-агент і його локальні model/tools/fallback policies — відповідальність адміністратора deployment.

Перед вибором connection Integrations перевіряє поточний grant; штатний endpoint `/{id}/validate` окремо перевіряє доступність Gateway, а не видає допуск. Безпосередньо перед **новим** Start окрема транзакція повторно читає connection під `FOR NO KEY UPDATE`, grant і актуальну credential row під `FOR SHARE`. Перевіряються profile revision/hash, credential version і endpoint policy, після чого виконується унікальний INSERT execution binding. `lock_timeout=3s`, незалежний DB deadline=5s. **Commit binding є межею допуску, до будь-якого WSS/agent.** Відсутнє сховище або неоднозначний commit не дозволяють redispatch.

Якщо revoke закомічено раніше цієї межі, новий або queued Start відхиляється без WSS та нового Integrations binding. Якщо admission commit був першим, revoke не скасовує вже допущений запит: WSS/agent можуть відбутися після повернення revoke. Lock не утримується на час мережевої операції. Це явна межа гонки, а не гарантія миттєвої зупинки. Невідомий результат після claim залишається Ambiguous без retry/fallback/Resume. Прийняте виконання відновлюється через `ReadPersistedExecution` і читає той самий upstream ID, незалежно від нового grant, але з чинними scoped credentials і TLS policy.

Агент AiControlCenter з OpenClaw має окреме nullable поле `systemInstructionMode`, яке зберігається в definition та Run snapshot. `AdditionalSystemInstructions` — лише явна згода на доповнення: `SystemPrompt` передається в `agent.extraSystemPrompt`, user input — тільки в `agent.message`. `None`/відсутній режим дозволяє лише відсутній текст. Заміна prompt, невідомий режим, непорожні model routes/tools та більше однієї спроби відхиляються до dispatch, а не тихо нормалізуються. `agentId` та session namespace беруться тільки з погодженого профілю. Нові nullable міграції ControlPlane/Orchestrator нічого не backfill-ять і не надають старим агентам additive consent. Dispatch не відкриває provider/model/tools overrides, pairing, stop або recovery після рестарту OpenClaw Gateway.

Пізніший ізольований Compose-прогін `aicc-oc-start-03a48cc86c` отримав **PASS**: application images зі справжнім OpenClaw і локальним fixed-response backend підтвердили `0 → 1 → 1`; після revoke — `NotStarted` без upstream ID. Прапорець увімкнули лише в тестовому стеку, не в основному; за замовчуванням OpenClaw вимкнений. [Acceptance-звіт](../verification/stage-5.1-acceptance.md) зберігає також історію попереднього **FAILED**.

### Погодження як окремий адміністративний механізм

Сам grant без окремого server opt-in залишає OpenClaw **Unsupported / VerifiedContract=false / SupportsStart=false**. Погодження зберігає лише згоду адміністратора на конкретне локальне підключення; pairing, model/tools attestation та UI ним не додаються. Handshake не доводить існування upstream-агента, його правила чи model/tools policy.

- `GET /api/integrations/v1/agent-runtimes/{id}/openclaw-execution` — автентифіковане owner-scoped читання `approved/code` і безпечних версій/timestamps. `approved=true` не є execution capability.
- `PUT` того самого URL з **лише** `{"enabled":true}` або `{"enabled":false}` — **AdminOnly + PasswordChanged**, owner із JWT. Developer може керувати profile/import за попередньою політикою, але тут отримує 403; чужий Admin — 404. Поля revision/credential version у body не приймаються.
- Сервер під connection-row `FOR NO KEY UPDATE` читає поточний профіль та останню підтверджену, decryptable, невідкликану device-token-only версію credentials. Окрема таблиця `openclaw_execution_grants` містить тільки owner/connection, profile revision, credential version, configuration hash і timestamps — без prompt, private identity або token. Профільна ревізія/hash охоплюють endpoint/TLS policy, protocol v4, prepared agentId та явну additive instruction policy.
- Ідентичний profile PUT після jsonb round-trip не змінює ревізію й не скасовує grant. Суттєва зміна або нова версія credentials потребують нового погодження; A→B→A не відновлює стару ревізію. Це не перевірка живої доступності або віддаленого відкликання token.
- Profile update, перевірений credential INSERT і зміна grant серіалізуються одним connection-row lock; читання підтвердженої credential row додатково бере `FOR SHARE`, узгоджуючись із її відкликанням. Lock timeout — 3 секунди, незалежний DB deadline — 5 секунд; WSS/HTTP під цим lock не викликаються. GET відмовляє через `approved=false` при відсутньому/застарілому grant або недоступному сховищі; зміна grant при storage failure повертає typed 503. Міграція створює порожню таблицю без backfill.
- Revoke змінює лише grant: не відкликає device token, не змінює credential rows чи execution history. Recovery-процес не залежить від цього погодження. Серіалізацію нового dispatch і точну межу гонки описано вище; WSS/HTTP не викликаються під lock.

## Внутрішнє відновлення OpenClaw — без допуску нового dispatch

За default-off конфігурації OpenClaw залишається **Unsupported**: production adapter не рекламує `SupportsStart`, вибір connection та публічний Start закриті. Внутрішня observation/recovery capability не є approval, pairing, stop або Resume і не змінює n8n/Hermes; вона також використовується для вже прийнятого controlled Start.

Authenticated Worker → Integrations `ReadPersistedExecution` приймає тільки локальний execution ID та owner/connection/runtime identity. API key перевіряється до читання; у PostgreSQL звіряються connection owner/runtime та точний binding `(owner, connection, execution)`. Це storage-only шлях із власним скінченним DB deadline: **не створює binding, не читає credentials/prompt, не відкриває WSS, не викликає agent/agent.wait**. Accepted повертає Submitted і збережений upstream ID; Terminal — збережений результат/safe error. OutcomeUnknown, відсутня історія або недоступне сховище повертають Ambiguous, ніколи дозвіл повторити Start. Відкликана connection не стирає право на читання власної історії.

Якщо Start response загублено після можливого надсилання, Worker залишає durable Dispatching checkpoint та fault поточної доставки замість передчасного terminal failure. При наступній доставці спочатку звіряється Orchestrator registration, а потім читається Integrations binding за тим самим локальним execution ID — **Start не повторюється**. Accepted upstream ID зберігається в ExternalExecution до observation. `GetStatus` для OpenClaw додатково вимагає цей локальний execution ID і збіг очікуваного upstream ID; лише після звірки можливий новий WSS для `agent.wait` того самого Run. Terminal binding не відкриває WSS. Нетермінальний wait timeout лишається нетермінальним; сплив загального execution deadline без доведеного результату не відкриває redispatch.

Збережений terminal ExternalExecution/Run має пріоритет над пізніми відповідями: наявні Orchestrator row locks та idempotent progress transitions не дозволяють переписати результат. Нових claims про exactly-once, recovery після рестарту OpenClaw Gateway або автоматичне повернення втраченої terminal reply немає. Модель БД не змінюється: використовуються наявні OpenClaw bindings і ExternalExecution.

### Наскрізні recovery-тести, не production-допуск

`OpenClawGatewayWorkerRecoveryE2eTests` запускає штатні application entry points на TCP Kestrel: authenticated Gateway → Orchestrator/ControlPlane → справжній RabbitMQ → Worker → authenticated Integrations gRPC → production protocol-v4 session на контрольованому TLS/WSS double. Читання binding, storage transitions, message retry та polling не підмінюються. Цей тест не є Compose smoke application images або перевіркою справжнього OpenClaw runtime/LLM.

У цьому історичному recovery fixture default-off gate навмисно лишається закритим, тому використовується **test-host-only** gRPC interceptor, scoped до однієї synthetic owner/connection пари: він дозволяє fixture selection і передає перший Start внутрішньому foundation. DTO/capabilities залишаються Unsupported / Verified=false / SupportsStart=false. Fixture тепер явно позначає additive consent для валідації definition, але interceptor усе ще проєктує тільки synthetic request на старий null-SystemPrompt foundation. Це не доказ production-передачі інструкцій і не заміна потрібного Compose E2E нового controlled adapter без bridge.

Після persisted Accepted interceptor обриває HTTP/2 до повернення ID Worker. Штатний bounded message retry повторно входить у consumer та викликає ReadPersistedExecution, не Start. Це retry **локальної обробки повідомлення/читання**, не повтор generation. Пізніша test re-publication завершеного логічного завдання має новий transport envelope і доводить terminal immutability; її не слід називати AMQP nack/requeue. TLS double перевіряє device token, Ed25519 challenge signature, protocol/role/scopes і повертає корельований terminal receipt/reply з окремими runId/turnId.

Stateless **AiControlCenter HTTP Gateway** можна перезапустити під час held Start response: Worker, Integrations і persistence від нього не залежать. Це не перевірка рестарту **OpenClaw Gateway runtime**, його durable execution history або відновлення результату після його process restart. Останнє залишається окремим завданням Stage 5.1; exactly-once не заявляється.

## Контрольований допуск Hermes

Hermes лишається **Experimental=true / VerifiedContract=false**. За замовчуванням немає рядка в `integrations.hermes_execution_grants`, тому навіть legacy `Healthy` connection не дозволяє dispatch. Health/capabilities самі по собі не створюють дозволу. `ControlledExecutionEnabled` — окремий server-derived дозвіл конкретній парі owner/connection, не глобальна верифікація runtime.

Admin із чинною сесією та зміненим тимчасовим паролем викликає `PUT /api/integrations/v1/agent-runtimes/{id}/hermes-execution`. Тіло містить `enabled` та `version` із поточного connection DTO; owner визначається лише JWT. `enabled=true` перевіряє allowlisted endpoint, авторизовані health та Runs capabilities під єдиним 15-секундним deadline й зберігає grant; `enabled=false` відкликає його. Non-Admin отримує 403, чужий Admin або не-Hermes connection — 404. Окремого bypass env flag немає.

Grant містить лише owner/connection IDs, SHA-256 binding і approved/revoked timestamps. Binding включає endpoint, configuration JSON, monotonic configuration revision та credential version, без raw secret або Data Protection payload. Зміна endpoint/configuration/credential, включно з A → B → A, потребує нового Admin approval; перейменування без зміни конфігурації — ні. Відсутня migration або недоступне сховище не дозволяють новий dispatch (`hermes_execution_store_unavailable`). FK Restrict не дозволяє каскадно видалити grant через connection.

Вибір connection для агента перевіряється ControlPlane → authenticated Integrations gRPC. Перед реальним Start wrapper повторно читає поточний connection/grant у незалежній PostgreSQL transaction під `FOR NO KEY UPDATE` connection-row lock. Lock очікується не довше 10 секунд; єдиний dispatch deadline — 15 секунд, включно з читанням HTTP body. Після перевірки дозволу lock утримується до bounded Start response. Committed revoke блокує ще не допущений Start; якщо dispatch уже отримав lock і пройшов перевірку, revoke очікує його завершення, а прийнятий upstream Run може продовжитися. Це точна межа гонки, не скасування вже відправленого запиту.

Polling прийнятого Hermes execution використовує owner-scoped observation resolution з повторною endpoint policy перевіркою, але без вимоги чинного NEW-dispatch grant. Worker redelivery користується persisted ExternalExecution; revoke не відкриває повторний Start. Відкликання допуску не змінює історичний Run/Step/result. Невідомий результат після входу в transport лишається Ambiguous; нових retry/fallback/Resume механізмів немає. Поточний cancel path не розширено, stop не вважається execution-tested лише через advertised capability.

Admin довіряє runtime deployment за allowlisted DNS: grant не засвідчує hash upstream runtime/model і не виявляє зміну runtime за незмінним endpoint. Він не додає exactly-once чи нової гарантії idempotency. [Acceptance evidence](../verification/stage-5.1-acceptance.md) відокремлює fixed-response backend від справжньої LLM і Compose Gateway/Worker E2E від попереднього direct-adapter PoC; рішення про завершення погодженого обсягу не змінює ці межі.

## Контрольований допуск n8n — 22 листопада 2026

За замовчуванням dispatch n8n заборонений, зокрема для legacy `Healthy` connections. Допуск не глобальний: тільки конкретний `(owner_user_id, runtime_connection_id)` може отримати persisted `n8n_execution_grants`. `Experimental=true` і `SupportsIdempotency=false` залишаються; `VerifiedContract=true` та `ControlledExecutionEnabled=true` повертаються лише для відповідного чинного допуску. Це перевірка конкретного pinned контракту, не production-readiness усього runtime.

### Підготовка довіреного workflow

Для синхронного v1 operator має опублікувати незмінений `docker/n8n/workflows/aicontrolcenter-n8n-webhook-v1.json` у pinned n8n 2.47.5. Підтримується тільки workflow ID `AiCCN8nWebhookV1`, контракт `aicontrolcenter.n8n-webhook.v1`, path `webhook/aicontrolcenter-agent-v1` та JWT credential reference з цього шаблону. Інші workflows, довільні nodes/options або caller-claimed версії не схвалюються. Окремий opt-in async v2 має власний embedded шаблон і потребує нового допуску; див. [async contract](n8n-async-v2.md).

Окремий server-controlled read-only API key із scope `workflow:read` необхідний для inspection. Він створюється оператором у n8n Settings → n8n API, монтується в Integrations як read-only secret file і ніколи не вводиться в connection JSON або API request. [Офіційна n8n authentication документація](https://docs.n8n.io/api/authentication/) описує header `X-N8N-API-KEY` і scoped keys. Не надавати workflow write/execute чи credential read permissions.

Deployment configuration Integrations (за замовчуванням `Deployments=[]`):

```json
{
  "AgentRuntimes": {
    "AllowedHosts": ["n8n"],
    "N8nVerification": {
      "Deployments": [
        {
          "Endpoint": "http://n8n:5678",
          "ApiKeyPath": "/run/secrets/n8n-workflow-read-key"
        }
      ]
    }
  }
}
```

Еквівалентні .NET environment keys: `AgentRuntimes__N8nVerification__Deployments__0__Endpoint` та `AgentRuntimes__N8nVerification__Deployments__0__ApiKeyPath`. Це довірене deployment налаштування, не дозвіл виконання. Наявність endpoint у списку не створює grant. Основний Compose stack цим patch не активується й не перебудовується.

### Видати або відкликати допуск

1. Увійти штатно як **Admin**, змінити тимчасовий пароль. Поточна область адміністрування — лише власні owner-scoped connections; owner береться з JWT `sub`, не з body. Неадмін отримує 403; інший Admin для чужого connection — 404.
2. Створити connection із write-only HS256 secret і наведеним вище контрактом. Через `GET /api/integrations/v1/agent-runtimes` отримати його актуальний `version` (`xmin`). Саме редагування/health check не надає допуску.
3. Через Gateway виконати authenticated `PUT /api/integrations/v1/agent-runtimes/{connectionId}/n8n-execution` з body `{"enabled":true,"version":123}` (123 замінити фактичною server version). Сервер робить тільки GET `/api/v1/workflows/AiCCN8nWebhookV1`, не запускає webhook. Перевіряє active state, `activeVersionId`, **published** nodes/credentials/connections та settings проти embedded шаблону. Draft/health/введений номер версії доказом не є. Response містить тільки enabled/code/approvedAt, не inspection key чи workflow body.
4. Виконати звичайний `POST /api/integrations/v1/agent-runtimes/{connectionId}/validate`, щоб оновити health; після цього сервер пропонує connection для вибору. Angular читає серверні capabilities/status, а не вмикає runtime локально. Окремих grant-кнопок у UI поки немає: адміністрування виконується через цей API.
5. Відкликання: той самий PUT з `{"enabled":false,"version":123}`, використовуючи **актуальний** version. Не видаляється connection, secret, Run, ExternalExecution або admission tombstone. Health сам по собі не поверне допуск.

Grant містить hash endpoint + canonical configuration + secret version/protected-secret binding + монотонний `configuration_revision`, digest перевіреного workflow та його published version ID. Зміна endpoint, path, contract/configuration або credentials вимагає нового схвалення; **A → B → A не відновлює старий grant**. Републікація/зміна published workflow також блокує dispatch до нового схвалення. Grant переживає restart; втрата key ring або довіреної deployment configuration не дає автоматичного обходу. Міграція `20261122162957_AddN8nExecutionGrants` створює таблицю grants і `configuration_revision=1` для старих connections, але не створює жодного дозволу.

### Dispatch і гонка відкликання

Безпосередньо перед dispatch Integrations знову читає connection/grant із PostgreSQL, звіряє binding і повторно інспектує published workflow. Connection row утримується через `FOR NO KEY UPDATE` до завершення bounded dispatch; grant/revoke та звичайне редагування серіалізуються тим самим row lock. Цей lock сумісний із FK `KEY SHARE` незалежної admission transaction. Загальний bound dispatch-control — 60 секунд; очікування lock — максимум 20 секунд. Неоднозначна помилка після можливої межі HTTP повертає `Ambiguous / OutcomeUnknown`, а не retryable preflight failure.

Inspection має один власний 10-секундний deadline, спільний для HTTP headers, отримання stream і всіх читань body (ліміт 1 MiB); він не перезапускається на кожному chunk. Цей linked cancellation token також діє під час видачі grant у `SetAsync`. Внутрішнє вичерпання часу повертає typed `n8n_workflow_inspection_timeout`; caller cancellation поширюється як cancellation, не підміняється внутрішнім timeout. Response/stream і transaction звільняються, чинний grant не змінюється і новий не видається. `HttpClient` не має другого header-only таймера: скінченний загальний бюджет забезпечує verifier.

- Якщо revoke **закомічено до** отримання dispatch lock, завдання в черзі/раніше збережений агент не може відправити webhook.
- Якщо dispatch уже отримав lock і пройшов перевірки, revoke очікує його завершення. Такий уже допущений запит ще може бути відправлений до того, як revoke стане ефективним. Успішна відповідь revoke означає committed заборону наступним dispatch; вона не скасовує виконання запиту, який уже був допущений/відправлений. Timeout/conflict revoke — це не успішне відкликання.
- Атомарний admission `INSERT` комітиться **до HTTP**, незалежно від зовнішньої transaction. Missing migration, grant/admission storage outage або inspection failure до dispatch повертають typed fail-closed code без webhook. Якщо межа вже невідома — `Ambiguous`, без retry/fallback/Resume. Усі інстанси повинні використовувати ту саму retained PostgreSQL.

Це контрольований at-most-one dispatch, не exactly-once. Published n8n instance, його DNS, administrators і inspection key залишаються deployment trust boundary: цей механізм не є sandbox для скомпрометованого n8n. Прямий виклик webhook поза Integrations не захищений admission. Втрата/видалення tombstones або відновлення stale DB не є дозволеним способом повтору.

TOCTOU між inspection GET і webhook POST залишається: PostgreSQL lock не блокує републікацію в n8n, а POST не є атомарно прив'язаним до перевіреного `activeVersionId`. Оператор має відкликати допуск і дочекатися завершення вже допущених запитів до зміни workflow, а потім схвалити нову версію. Inspection deadline цього зовнішнього обмеження не усуває.

Ізольований E2E використовує справжній Admin API, production authorization/control/admission/Worker, RabbitMQ та реальний n8n API/JWT workflow; тестовий capability decorator більше не використовується. Component/crash admission fixtures із pass-through control перевіряють **тільки** нижній шар дедуплікації, а не цей дозвіл. Фактичні результати та межі доказів — у [acceptance report](../verification/stage-5.1-acceptance.md).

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

Terminal entity immutable: late polling/callback result, dispatch evidence і duplicate sequence не переписують outcome; прийнятий external ID також не може бути замінений іншим. `UpdatedAt` є останнім persisted status observation, `SubmittedAt` — acceptance time, `PollAttempts` — кількість running observations. Окремий opt-in n8n async v2 збільшує callback sequence лише після застосування підписаного результату; receipts переживають restart. Foreign keys використовують `Restrict`, тому видалення Run/RunStep не каскадно стирає історичний execution record.

## Кероване скасування

**«Зупинити» діє лише на вибраний `Run` і його зовнішнє виконання, якщо інтеграція підтримує підтверджену зупинку. Інші запущені роботи не зачіпаються.** Це не глобальна команда для connection, агента, Worker чи runtime Gateway.

Кнопка скасування з'являється лише для owner-scoped delegated execution, яке має зовнішній ID і runtime capability `supportsCancel=true`. UI не визначає цю можливість самостійно: перед mutation Orchestrator повторно перевіряє capability через Integrations і перевіряє persisted owner, runtime type, connection та поточний стан Run.

Фактична назва кнопки — «Скасувати execution». `RunDetailComponent` бере ID з маршруту відкритого Run; `RunApiService.cancel` передає його в `POST /api/orchestrator/v1/runs/{id}/cancel`. Orchestrator знаходить саме цей Run, перевіряє доступ користувача (або право Admin керувати чужими Runs) і вибирає активний ExternalExecution лише через `ListByRunAsync(run.Id)`. До Integrations передаються його persisted owner/connection/runtime та upstream ID; команда не перебирає інші Runs. Якщо capability відсутня, UI не пропонує дію, а forged HTTP cancel отримує `409` до cancellation mutation/adapter call. Це висновок зі статичного шляху, не твердження про новий HTTP-тест у цьому проході.

`CancellationRequestedAt` зберігається до виклику adapter, а `CancellationConfirmedAt` — лише після підтвердженого terminal `Cancelled`. Повторний click використовує стабільний idempotency key, похідний від `ExternalExecution.Id`, і не створює інший cancel operation. Якщо transport outcome невідомий, execution стає `Ambiguous`, Run завершується fail-closed, а автоматичний redispatch, retry і fallback не дозволяються. Deterministic відмова cancel не підміняє поточний execution outcome.

Hermes cancel підтверджений реальним Compose E2E `aicc-hermes-cancel-777b766870`: AiControlCenter викликав один `/v1/runs/{id}/stop`, після нього polling отримав `cancelled` для того самого ID; Run/ExternalExecution збережено як `Cancelled`, Step — як `Failed` із completion timestamp за чинним контрактом. Відповідь stop/HTTP `202` сама по собі не означає успіх. n8n v1/v2 і OpenClaw не рекламують cancel capability: зупинка вже запущеної роботи цими адаптерами не підтримується.

Revoke grant блокує новий, ще не допущений dispatch, а не зупиняє прийняту роботу й не відкликає paired device token. Timeout або локальний terminal статус також не є доказом upstream stop. Початковий single-Run Hermes cancel E2E не перевіряв ізоляцію двох Runs; її окремо підтвердив новий Compose `aicc-hermes-isolation-e0ba950954`: два активні Runs одного owner/connection, лише A скасовано, B лишився Running до незалежного release й завершився Succeeded; `2 Start / 1 stop A / 0 stop B`. Негативні n8n/OpenClaw HTTP/Angular регресії окремо перевіряють unsupported cancellation без mutation або stop. Межі fixtures, повторно використаних application images та історія FAILED/BLOCKED наведені в [acceptance-звіті](../verification/stage-5.1-acceptance.md). Production-код, capabilities і workflow error policy цим уточненням не змінюються.

## Callback policy

Hermes і синхронний n8n v1 не змінені: для них callback transport не вмикається. Окремий [n8n async v2](n8n-async-v2.md) додає disabled-by-default HMAC endpoint із raw-body signature, timestamp window, server-generated persisted correlation та durable event receipts. Він не покладається на owner/Run ID із callback body й атомарно застосовує результат через Orchestrator. Неперевірений webhook не може змінити Run; terminal outcome не переписується. Це контракт AiControlCenter для явно перевіреного workflow, не універсальний офіційний n8n callback API.

## Capability matrix

Дані нижче — research і live-verification snapshot на 17 листопада 2026. Capability cards у UI приходять із backend, а не hardcoded у Angular. `Live verified` означає тільки те, що прямо зазначено в таблиці; health probe не прирівнюється до execution proof.

| Runtime       | Version                                                                                                             | Contract                                                         |                                                    Start |              Poll |                       Callback |         Cancel |                                                  Health | Live verified                                                                       |      Production ready |
| ------------- | ------------------------------------------------------------------------------------------------------------------- | ---------------------------------------------------------------- | -------------------------------------------------------: | ----------------: | -----------------------------: | -------------: | ------------------------------------------------------: | ----------------------------------------------------------------------------------- | --------------------: |
| Native Worker | AiControlCenter Stage 5                                                                                             | RabbitMQ + Worker + Integrations gRPC                            |                                                      Так | internal progress |                  SignalR до UI |             Ні |                                                     Так | Так, existing production-like path і automated tests                                | Так для Stage 5 scope |
| n8n           | 2.47.5, image digest `sha256:e29e9cc965a16d07d989f115f729f8a1c7aff58688d4850247fa495d4d7aae2f`                      | `aicontrolcenter.n8n-webhook.v1`, synchronous webhook, HS256 JWT | Contract так; звичайний dispatch blocked як Experimental |                Ні |                             Ні |             Ні |                                    `/healthz/readiness` | Так для deterministic E2E, ID `10`; concurrency guarantee провалена, Verified=false |                    Ні |
| Hermes        | v0.23.1, commit `3b42157`, image digest `sha256:276d44685c65c0cb2a25f190b63c65c8906f9dc76486fb1c05ae71b5826bda08`   | official Runs API v1                                             | Experimental; owner/connection Admin grant required | Advertised, stop not execution-tested | Ні | Advertised | `/v1/health` | Fixed-response runtime + Compose Gateway/Worker proof; real LLM unverified | Ні |
| OpenClaw      | 2026.11.3, commit `847611d`, image digest `sha256:e73f689d663567f0fe3c5a85c54beb3e102dc21f0814bf375e9039ee2d2df51b` | official Gateway WebSocket protocol v4                           |                                           Не реалізовано |    Не реалізовано | protocol events не інтегровані | Не реалізовано | `/healthz`, `/readyz`, authenticated Gateway health RPC | Execution false; лише health/protocol probe                                         |                    Ні |

### Live PoC evidence

Реальний користувач через штатний frontend/Gateway створив deterministic n8n Agent Run `6e9636d4-25f2-4757-b842-400637466fff`, correlation `0HNQ4UI113GLS:00000001`. PostgreSQL підтвердила рівно один Run та ExternalExecution `65d8ccf2-a739-965d-b578-6ac75e37e6f0`, обидва `Succeeded`, dispatch `TransportAccepted`, external ID `10`; Step `Succeeded` із completion timestamp. Result: `n8n deterministic execution 10 completed`. Read-only n8n SQLite query знайшла рівно один execution для correlation, з тим самим contract/idempotency key `6e9636d425f24757b842400637466fff:runtime:1`. Provider attempts — 0; жоден model call не виконувався. Це доказ E2E до ввімкнення blocked Experimental gate, не дозвіл обійти новий production guard.

Перед цим вручну створений Run `05f2f7e5-66b6-478c-ac4c-016ab22ffb58` коректно завершився `Failed` через неправильний signing secret (`runtime_authentication_failed`, без upstream execution ID). Порівняння fingerprint без розкриття secret підтвердило mismatch. Користувач виправив existing connection через write-only UI та створив один окремий контрольний Run вище. Старий Run/receipt не змінювався, Resume не виконувався. Загалом два ручні Runs — одна auth failure і один success; це не duplicate dispatch одного Run.

- n8n official container став `healthy`, production webhook прийняв короткоживучий JWT і повернув фактичні execution IDs. Після recreate той самий named volume зберіг workflow, credential і published state. Неправильний підпис повернув `403`, а невідома версія контракту — typed `422 contract_version_unsupported` із фактичним n8n execution ID.
- Hermes official v0.23.1 container повернув `200` на `/v1/health` і advertised `run_submission`, `run_status`, `run_stop`. Санітизований startup diagnostic зафіксував `nous_auth_missing`: official documentation вимагає хоча б один LLM provider. Run не створювався, model request і платний виклик не виконувалися.
- OpenClaw official 2026.11.3 container пройшов `/healthz`, `/readyz` та authenticated Gateway health RPC (`ok=true`) у режимі `--allow-unconfigured`; жоден agent method не викликався. Documentation підтверджує WebSocket protocol v4, `connect` handshake, scopes і accepted/final agent responses. Agent execution запускає provider-backed agent turn, а credential-free deterministic operation не задокументована. Тому поточний HTTP stub не підмінюється неофіційним transport і `OpenClaw` залишається `Unsupported`.

### Історичний n8n idempotency boundary та початковий gate

До corrective pass 20 листопада AiControlCenter зберігав deterministic `ExternalExecution`, але не мав окремого admission gate в Integrations. Production webhook n8n створює власний execution до виконання workflow nodes: прямий повторний HTTP delivery з тим самим `Idempotency-Key` може створити другий upstream execution, навіть якщо workflow одразу розпізнає duplicate. Новий durable decorator нижче закриває цей boundary для викликів через Integrations. Він не робить stock webhook ідемпотентним і не відкриває production dispatch; ambiguous retry/fallback лишаються заблокованими.

Контрольований concurrent PoC pinned n8n 2.47.5 відправив два одночасні deterministic requests із key/correlation `concurrency-91614127ae714d008663b6aca6e6eee0`: обидва отримали `200`, але upstream execution IDs — `8` і `9`. Read-only SQLite metadata підтвердила два `success` executions. Це не exactly-once гарантія. Відтворення: `scripts/verification/Test-N8nWebhookConcurrency.ps1 -ConfirmDeterministicWorkflow`; script друкує тільки safe IDs/status, не secret/JWT/raw response.

Тому за замовчуванням n8n має `Experimental=true`, `VerifiedContract=false`, `SupportsIdempotency=false`. Навіть persisted legacy `Healthy` connection без чинного контрольованого допуску проєктується як `Experimental`; server-side resolution блокує execution до transport, а Angular не дозволяє вибрати його для нових запусків. Hermes також лишається `Experimental`; його окремий owner/connection Admin-допуск описано вище. Health успіх не вмикає Verified. Вузький виняток для конкретного n8n connection описаний у новому розділі контрольованого допуску вище.

Офіційні [Data Tables](https://docs.n8n.io/build/work-with-data/data-tables/) придатні для persistent markers, але документація не встановлює atomic unique-claim/admission гарантію до webhook execution. [Workflow static data](https://docs.n8n.io/code/cookbook/builtin/get-workflow-static-data/) експериментальні й можуть бути ненадійними за високої частоти. На їхній основі тут не заявляється exactly-once. Цей історичний gate збережено; новий admission layer нижче перевіряється ізольовано, без відкриття звичайного dispatch.

### Durable admission до n8n HTTP dispatch — 20 листопада 2026

Production DI реєструє `DurableN8nAgentRuntimeAdapter`, який обгортає наявний n8n transport. Шлях: Orchestrator `ExternalExecution` → Worker → authenticated Integrations gRPC → owner/connection execution control → durable admission → n8n webhook. Сам admission не надає дозволу. За замовчуванням Start заблокований; із 22 листопада конкретне підключення може отримати перевірений контрольований допуск за описаним вище протоколом. `Experimental=true` і `SupportsIdempotency=false` зберігаються.

Таблиця Integrations `n8n_dispatch_admissions` має composite primary key `(owner_user_id, runtime_connection_id, idempotency_key)`. Атомарний `INSERT ... ON CONFLICT DO NOTHING` комітиться **до** HTTP і поза caller ambient transaction. Лише переможець insert може викликати transport. Кілька інстансів використовують одну PostgreSQL, а не process lock, cache чи workflow static data. Workflow не отримує доступу до цієї БД.

- SHA-256 рахується з serialized UTF-8 immutable context: версія схеми, owner/connection, endpoint/configuration/secret version, Run/step/operation/correlation/key, input/system prompt і UTC deadline. Input і secret у admission row не записуються.
- Повтор із відмінним hash повертає `Failed / NotStarted / n8n_idempotency_conflict` без dispatch. Owner і connection мають окремі namespaces; чужий owner відхиляється до БД/HTTP.
- Повтор незміненого запиту повертає persisted normalized result разом з upstream ID. За незавершеного першого виклику дозволено лише bounded read-only reconciliation wait (20 секунд); другий HTTP не відправляється.
- Одразу після claim зберігається консервативний `OutcomeUnknown`. Якщо процес завершився до або після відправлення, але до result commit, orphaned claim ніколи автоматично не забирається іншим інстансом. Після bounded wait повертається `Ambiguous / OutcomeUnknown`.
- Втрата відповіді/невідомий exception/cancellation зберігає `Ambiguous`; підтверджений результат зберігається як `Completed`. Result commit має окремий п’ятисекундний bound і перевіряє claim token. Worker застосовує чинний terminal fail-closed lifecycle, без retry, fallback або Resume.
- Tombstones не мають TTL чи автоматичного cleanup; FK до connection — `Restrict`. Не видаляти/відкочувати admission records після dispatch і не відновлювати стару БД як спосіб retry. Втрата admission storage, різні БД інстансів або прямий виклик webhook поза adapter лежать за межами гарантії.

Це **at-most-one admission/dispatch через цей adapter**, не exactly-once виконання. Claim без результату не доводить, що workflow виконався. Crash між claim і HTTP може означати нуль executions; crash після прийняття може означати невідомий результат. Повний стандартний Docker/browser шлях з новою migration в цьому завданні не розгортався.

Component real-n8n тест використовує окремі PostgreSQL і pinned n8n 2.47.5 Testcontainers та **незмінений production JWT workflow** з окремим випадковим тестовим HS256 credential. Два незалежні OS-процеси з production admission/transport (і test-only pass-through execution control лише для ізоляції цього нижнього шару) синхронізуються за обома SQL insert attempts і transport barrier: після release SQLite n8n містить один success execution, ID якого збігається з persisted result. Третій процес повертає replay без нового HTTP. Wrong-signature та expired JWT негативні контроли залишають нуль executions. Штатний Admin-допуск окремо перевіряється Gateway/Worker E2E без pass-through. Старий unauthenticated fixture цього не доводив і збережений у звіті лише як історична перевірка.

Два окремі crash regression cases примусово завершують тільки створений тестом дочірній процес (`Process.Kill`, не graceful stop): (1) committed claim, до HTTP — n8n **0 → 0** після нового процесу/replay; (2) після відповіді n8n, до admission result commit — n8n **1 → 1**. Точки crash утримуються IPC/DelegatingHandler barriers, а не sleep; незалежні DB reads підтверджують той самий claim, `OutcomeUnknown`, result NULL. Новий процес повертає `Ambiguous` без transport dispatch. У цих cases БД не підмінюється підготовленим станом. Probe — лише test executable з redirected stdin/stdout; secrets не передаються в arguments/logs. Це component/infrastructure proof з реальною JWT authentication, не нова browser/Gateway/standard-stack acceptance і не production readiness.

### Execution PoC blockers

- Hermes v0.23.1: `POST /v1/runs` створює agent turn, а не deterministic no-op. Штатний custom-provider route дозволив fixed-response PoC та Compose Gateway/Worker E2E з локальним backend без зовнішніх model calls. Це не перевірка реальної LLM, stop чи production readiness; `VerifiedContract=false`, `Experimental=true` зберігаються. Новий dispatch потребує окремого owner/connection Admin-допуску, описаного вище.
- OpenClaw 2026.11.3: пізніший ізольований Compose application-images прогін `aicc-oc-start-03a48cc86c` підтвердив **PASS / `0 → 1 → 1`** для controlled adapter зі scoped Admin grant і локальним fixed-response backend; після revoke — `NotStarted` без upstream ID. Це доказ тестового стека, не активація в основному: opt-in за замовчуванням вимкнений, `Unsupported` без opt-in і завжди `VerifiedContract=false`. Реальна LLM і recovery після рестарту OpenClaw Gateway не підтверджені; зупинка вже прийнятого Run адаптером не підтримується.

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

OpenClaw використовує ту саму дію перевірки connection (`POST /api/integrations/v1/agent-runtimes/{id}/validate`), але його Gateway availability відокремлено від grant та execution capability. Перевірка виконує лише штатний автентифікований protocol-v4 `connect` handshake через WSS із поточним профілем, TLS policy/pin і paired device credentials. Вона не надсилає `agent`, `agent.wait`, модельні запити або новий health RPC. Один deadline **10 секунд** охоплює credentials lookup, connect і handshake; disposal не очікує відповіді remote peer. Caller cancellation не маскується під внутрішній timeout. Це доказ **«Gateway доступний»**, не **«Агент готовий до роботи»**, не перевірка існування agentId чи model/tools policy.

Панель читає серверне `gatewayAvailability`: `Available`, `Unavailable` або `NotChecked`, із safe code і часом перевірки. Окремий рядок показує чинний серверний дозвіл на запуск; навіть доступний Gateway не обходить default-off або Admin grant. Успішний probe не створює grant, failure його не відкликає. GET list/catalog читають лише збережені дані й не відкривають WSS. Два nullable stamp-поля Integrations (`gateway_health_profile_revision`, `gateway_health_credential_version`, migration `20261207001729_AddOpenClawGatewayHealthBinding`) прив'язують результат до перевіреної конфігурації та credentials. Після їх зміни/відкликання або за відсутніх stamps старий результат не показується актуальним: `NotChecked`, без часу старого probe. Старі generic health metadata не є джерелом актуальної OpenClaw availability; UI використовує саме `gatewayAvailability`, включно з badge, safe code та timestamp. Сирі помилки WSS, ключі й device token не повертаються в цій моделі.

Health probe не запускає Run або AI generation. Поточні persisted status: `NotConfigured`, `Healthy`, `Degraded`, `Unavailable`, `Unsupported`, `Unknown`, `Revoked`. `AuthenticationFailed` і `VersionMismatch` повертаються як safe error codes, а не окремі persisted enum values; це відоме обмеження представлення health у погодженому обсязі, не відсутня health-перевірка. Рішення про закриття етапу не змінює цей контракт. Для діагностики перевіряйте:

1. service DNS усередині Compose network, а не `localhost`;
2. host у `AgentRuntimes:AllowedHosts`;
3. runtime contract/version і capability response;
4. write-only secret та health status;
5. Orchestrator `ExternalExecution` dispatch state і safe error;
6. RabbitMQ Worker consumer і backlog.

`OpenClaw` використовує official versioned WSS transport, не REST/CLI wrapper; без нового opt-in і актуального scoped grant він лишається недоступним для Start. Перевірений n8n connection може отримати лише контрольований допуск; це не робить весь runtime production-ready і не змінює Native Worker path.

## Threat model і deployment policy

- runtime DNS name є deployment trust boundary; connection endpoint повторно проходить allowlist перед кожним dispatch;
- `runtime-adapters` network містить тільки n8n та Integrations; n8n не має route до PostgreSQL або RabbitMQ;
- redirects, environment proxy, URL user-info/query/fragment, IP literals, `localhost`, punycode та trailing-dot hosts блокуються;
- secret write-only, шифрується окремими key rings у Integrations та n8n і ніколи не входить до webhook body/URL;
- n8n JWT живе одну хвилину, містить `iss`, `aud`, connection reference, operation `jti`, `iat`, `nbf`, `exp`; signature перевіряє official JWT credential;
- synchronous timeout після початку dispatch є ambiguous: retry, fallback і Resume заборонені;
- n8n async v2 має окремий opt-in callback surface: raw-body HMAC, timestamp window, persisted event hash/receipt та owner/connection/execution binding; replay і пізні події не змінюють terminal outcome. Синхронний v1 не приймає callbacks.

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
