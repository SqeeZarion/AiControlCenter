# Stage 5.1 — corrective acceptance evidence

## Ізольоване Compose deployment verification — 2026-11-26 — PASS

Compose project `aicc-img-2ff266f2d6` запустив реальні application images, зібрані з HEAD `dfb765d6d3ddc095cbb9487d9dc3d3af31e0a4b6`, а не Kestrel test host. Image IDs запущених контейнерів звірено зі зібраними образами. n8n pinned `2.47.5`; усі 10 runtime-сервісів були `healthy`, усі 7 migration/init/baseline jobs завершилися з кодом `0`.

- Перевірено саме оновлення попередньої Integrations schema: спочатку `20261119224454_AddN8nDispatchAdmissions` без grants-таблиці, потім штатний Compose мігратор застосував `20261122162957_AddN8nExecutionGrants`. Обидва стани підтверджено через `__EFMigrationsHistory`, не через створення готової latest-схеми.
- Через штатний API Gateway із синтетичним Admin, реальні RabbitMQ/Worker та JWT workflow підтверджено **0 → 1 → 1** executions у сховищі самого n8n, за всіма статусами: без допуску вибір connection відхилено й executions **0**; після схвалення власного connection — **1**; після revoke нове виконання заблоковано навіть через збереженого агента, executions лишилися **1** із тим самим upstream ID. Успішна історія незмінна.
- Успішний Run `928262ee-f30b-4e76-b40c-453eab79ead7`, ExternalExecution `6c919841-254c-285d-ab83-3ae7a5706b85`, upstream n8n execution `1`: `Run`, `Step` і `ExternalExecution` — `Succeeded`; результат `n8n deterministic execution 1 completed` збережено. Негативна спроба після revoke завершилася `Failed` без upstream ID.
- Стек використовував лише окремі тестові контейнери, мережі, volumes і секрети. Після перевірки зупинено тільки цей project; volumes збережено, основний stack не змінено. Model APIs не викликалися.

**Stage 5.1 partially completed.** Цей PASS не змінює задокументоване TOCTOU-обмеження між inspection GET і webhook POST, не доводить exactly-once чи production readiness та не означає активацію n8n в основному стеку.

## P2 corrective — inspection body deadline — 2026-11-25

Branch `feature/stage-5.1-runtime-adapters`, HEAD `5288b223011805524877b9c62430a2664aa300ba`; початково **26 modified / 8 untracked / 0 staged**. Це вузький фікс deadline, не повторна реалізація grant/revoke або durable admission. **Stage 5.1 partially completed.**

- `N8nWorkflowVerifier.VerifyAsync` створює один linked CTS з незмінним **10-секундним** бюджетом на весь inspection; цей token проходить через HTTP send, отримання stream і всі reads. Немає поновлення таймера на chunks чи збільшення бюджету. Header-only `HttpClient.Timeout` замінено цим спільним deadline, а не додатковим довшим timeout.
- Внутрішнє вичерпання часу → `N8nExecutionControlException`, safe code `n8n_workflow_inspection_timeout`. Caller cancellation зберігає `OperationCanceledException` і не маркується внутрішнім timeout. Наявні `using`/`await using` звільняють response/stream, DbContext і transaction; логіка `SetAsync`, grant/revoke, schema та admission не змінювалася.
- Новий `N8nWorkflowInspectionDeadlineTests` використовує справжній loopback Kestrel на випадковому порту, production verifier/control DI і disposable PostgreSQL. Fixture надсилає headers та початок body й утримує відповідь barrier-ом. Test-only stream observer сигналізує фактичний початок client body read і disposal, не підміняючи HTTP або execution control. Серверна конфігурація ізольована від application appsettings/endpoints; первісний harness bind failure до inspection не зараховано як RED.
- **RED на старому compiled production-коді:** два timeout cases (grant існує / grant відсутній) очікували `N8nExecutionControlException`, але отримали `System.TimeoutException` від 25-секундного test watchdog. Watchdog лише припиняв await, не скасовував inspection (`CancellationToken.None`); fixture звільнявся тільки в cleanup. Caller-cancellation case очікував `OperationCanceledException`, але отримував загальну `N8nExecutionControlException`. Результат: **0/3 passed, 3 failed**.
- **GREEN окремого нового regression:** **3/3 passed**. Внутрішній timeout повернув точний safe code; persisted grant snapshot не змінився, новий grant не створено. Response/content stream disposal підтверджено сигналами. З **окремого scope/DbContext/transaction** revoke успішно завершився в межах 5-секундного test watchdog, поки `Release` і `HandlerFinished` fixture лишалися незавершеними. Це доказ звільнення PostgreSQL lock, а не лише правильного error mapping. Webhook calls=0, admission rows=0. Caller-cancellation case також звільнив lock і не змінив grant.
- Нова Release solution build: **0 warnings / 0 errors**. Scoped formatter verify двох C# файлів пройшов. Новий спільний focused deadline/control/admission/E2E/crash прогін: **34/34 passed, skipped 0**, exit code 0, 4.42 хв. Новий regression повторно пройшов у цьому наборі. Обидва forced-process-crash cases зберегли `Ambiguous` без dispatch: до HTTP **0 → 0**, після прийняття **1 → 1**.
- Свіжий E2E зі штатним grant: Run `e9f99204-a6b6-4e94-811f-97ce0284cdd2`, ExternalExecution `fae6c2a6-6627-a15a-aa65-937aba7c7df2`, upstream n8n ID `1` — Succeeded; logical repeat і revoke з queued barrier залишили **1 → 1** executions, історія незмінна. Це production entry points на Kestrel з disposable PostgreSQL/RabbitMQ/n8n, не deployment усіх application images у Compose.
- Повні backend та Angular suites цього вузького фіксу не повторювалися; попередні 585/585 backend і 152/152 Angular не є новими результатами. Історичний перший RabbitMQ timeout із недоведеною причиною нижче не приховується.

Команди нової перевірки:

```powershell
dotnet test tests/Integration/AiControlCenter.Services.IntegrationTests/AiControlCenter.Services.IntegrationTests.csproj --configuration Release --no-restore --filter "FullyQualifiedName~N8nWorkflowInspectionDeadlineTests" --logger "console;verbosity=detailed" --maxcpucount:1 --verbosity quiet
dotnet build AiControlCenter.sln --configuration Release --no-restore --maxcpucount:1 --verbosity quiet
dotnet test tests/Integration/AiControlCenter.Services.IntegrationTests/AiControlCenter.Services.IntegrationTests.csproj --configuration Release --no-build --filter "FullyQualifiedName~N8nWorkflowInspectionDeadlineTests|FullyQualifiedName~N8nExecutionControlTests|FullyQualifiedName~N8nGatewayWorkerE2eTests|FullyQualifiedName~N8nDurableAdmissionTests|FullyQualifiedName~N8nRealExecutionAdmissionTests" --logger "console;verbosity=detailed" --maxcpucount:1
git diff --check
```

TOCTOU між inspection GET і webhook POST залишається окремим зовнішнім обмеженням: цей deadline не блокує републікацію в n8n й не прив'язує POST атомарно до inspected version. Основний stack/DB/volumes/credentials, ручні Runs, модельні API, Hermes/OpenClaw/callbacks не використовувалися. Staging/commit/push/PR/merge не виконувалися.

## Штатний контрольований допуск n8n — 2026-11-22

Baseline HEAD: `5288b223011805524877b9c62430a2664aa300ba`; branch `feature/stage-5.1-runtime-adapters`; початкове робоче дерево чисте. **Stage 5.1 partially completed.** Це нова перевірка штатного дозволу, не переіменування попереднього E2E з test-only capability decorator.

### Реалізація та межі

- Default deny включає legacy Healthy connections. Новий `PUT /api/integrations/v1/agent-runtimes/{id}/n8n-execution` захищено штатними JWT policies `AnyPlatformUser AND PasswordChanged AND AdminOnly`. Область — власні connections authenticated Admin; owner не приймається з body. Non-Admin → 403, foreign Admin → 404.
- `20261122162957_AddN8nExecutionGrants` додає retained owner/connection grant і монотонний `configuration_revision`; не видає жодного дозволу старим connections. Grant зберігає hash конфігурації/credentials revision, перевіреної published definition та published version ID. A → B → A не відновлює попереднє схвалення. FK Restrict, без cascade/TTL. Попередні migrations не змінені.
- Штатний verifier виконує лише read-only n8n API GET із окремим operator-provisioned `workflow:read` key. Порівнює active published nodes/credentials/connections/settings з embedded byte-defined JWT workflow; health, draft або введена версія доказом не є. Ключ не повертається користувачу. Порожній deployment allowlist означає блокування; у стандартному stack нічого не ввімкнено.
- Перед dispatch grant/configuration і published workflow перевіряються повторно під PostgreSQL connection-row `FOR NO KEY UPDATE`. Durable admission комітиться незалежно **до HTTP**. Revoke та редагування серіалізуються row lock: committed revoke до отримання lock забороняє новий dispatch; уже допущений під lock запит може завершитися до ефективного revoke. Успішний revoke не скасовує його. Lock timeout не зараховується як успішне відкликання. Детальний [runbook і race boundary](../architecture/agent-runtime-adapters.md#контрольований-допуск-n8n--22-листопада-2026).
- `Experimental=true` та `SupportsIdempotency=false` зберігаються. Verified/ControlledExecutionEnabled — тільки per-connection серверний стан. Це не exactly-once чи production readiness. Unknown post-boundary errors залишаються Ambiguous; retry/fallback/Resume не додаються. Hermes/OpenClaw/callbacks і Native Worker production-код не змінені.

### Новий ізольований E2E без gate bypass

`AdminScopedGrantRevocationAndQueuedWorkerKeepOneJwtAuthenticatedN8nExecution` використовує production entry points на Kestrel, YARP, Identity login/password-change, реальні PostgreSQL/RabbitMQ та pinned n8n 2.47.5 з незмінним JWT workflow. Integrations control/admission/adapter/authorization **не підмінені**. Лише DNS bridge від тестового service name до випадкового loopback port контейнера залишається тестовою мережевою адаптацією. Synthetic n8n read-only API key provisioned тільки в disposable n8n fixture; це не host credential. Inspection GET не створює workflow execution. Main `.env`, DB, credentials, volumes і Compose не використовуються.

| Сценарій / об'єкт      | Фактичний результат фінального focused-прогону                                                                                                                                                                                                             |
| ---------------------- | ---------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| EF upgrade             | Попередня Integrations schema → `20261119224454_AddN8nDispatchAdmissions` → `20261122162957_AddN8nExecutionGrants`; обидва записи в EF history; pending changes 0                                                                                          |
| До grant               | Connection Experimental / Verified=false; agent creation відхилено; n8n executions **0**                                                                                                                                                                   |
| Scope                  | Developer grant 403; Admin іншого owner grant 404                                                                                                                                                                                                          |
| Після grant            | Штатний PUT/inspection/validate; справжній restart Integrations host на тих самих endpoints зберіг дозвіл; інший connection лишився заблокованим і через API                                                                                               |
| Успішний Run           | `3618984d-b93a-47c1-aaf0-3593a30f7060` — Succeeded                                                                                                                                                                                                         |
| Step                   | `e40190a5-84f9-4e60-a92b-b08e8199c0f7` — Succeeded, completion timestamp                                                                                                                                                                                   |
| ExternalExecution      | `009e6837-2130-6b58-84da-d7b0aa6dd0d9` — Succeeded / TransportAccepted                                                                                                                                                                                     |
| Upstream               | n8n ID **1**, success; ID і `n8n deterministic execution 1 completed` збігаються в Run, ExternalExecution та Completed admission                                                                                                                           |
| Логічний повтор        | Worker PostConsume для envelopes `5ce5b428-def2-4ec8-b391-542e329abcaa` і `84be0000-d4b5-1d23-1bab-08df48b9d235`; той самий logical job; n8n **1 → 1** усіх статусів                                                                                       |
| Queued під час revoke  | Run `49155bb8-2d6c-44de-96b1-f06983cc8c49`: PreConsume barrier утримує реальне RabbitMQ-завдання до production consumer; committed revoke, потім release → Failed, без upstream ID, typed `n8n_execution_disabled_or_configuration_changed`; n8n **1 → 1** |
| Новий Run після revoke | `ba34c48c-c94a-414c-bb96-325a04a48c69` → Failed без другого execution; успішна історія та admission незмінні                                                                                                                                               |
| Немає нової migration  | Production Integrations gRPC Start на попередній schema повертає `Failed / NotStarted / n8n_execution_store_unavailable`; n8n лишається 1; нова migration знову застосовується тільки в disposable DB                                                      |

Логічний повтор — тестове повторне надсилання, **не AMQP nack/requeue**. Barrier є synchronization до фактичного consumer, не sleep. Persisted ExternalExecution може містити попередній `DispatchStarted` як orchestration intent; для заблокованих Runs немає TransportAccepted/upstream ID, а safe code і n8n storage доводять відсутність webhook execution. Terminal успішний Run/revision/result і його ExternalExecution/admission не переписуються.

### Нові регресії та verification

Focused `N8nGatewayWorkerE2eTests|N8nExecutionControlTests|N8nDurableAdmissionTests|N8nRealExecutionAdmissionTests`: **31/31 passed**, skipped 0. Це новий прогін поточного коду. Він охоплює configuration/credential changes, A→B→A, published drift/draft-only/no-JWT/extra nodes, grant restart, missing grant migration/admission table, недоступну БД, невідомий post-dispatch exception, дедуплікацію та обидва process-crash cases. Окремий lock regression спостерігає `pg_stat_activity.wait_event_type='Lock'`, перш ніж відпустити dispatch barrier: revoke справді очікує, а наступний dispatch блокується.

RED → GREEN: недоступна БД спочатку повертала EF-wrapped InvalidOperationException; mapping тепер розпізнає вкладений DbException і повертає typed fail-closed без callback. Додатково production gRPC composition покриває missing-column failure ще під час Resolve, до входу в adapter. Неочікувана помилка після можливої межі dispatch не може бути перекласифікована на безпечний FailedPrecondition.

- Release solution build: **0 warnings / 0 errors**.
- Повний Angular suite: **152/152**, 23 files; production build passed.
- EF pending-model checks Identity, ControlPlane, Orchestrator, Integrations: **none**; нова migration застосована лише у fixture DB.
- Scoped formatter verify та Prettier пройдені; `git diff --check` clean, conflict markers / secret-pattern matches / generated-artifact candidates: **0** для всіх tracked/untracked кандидатів. Це автоматизований scan, не гарантія виявлення довільного секрету.
- Перший full backend прогін: **584 passed / 1 failed / skipped 0**, єдиний timeout — незмінений `WorkerRabbitMqTransportTests.ProductionRabbitTransportCoversSuccessDuplicateRetryAndFault` (очікування першого native terminal result). Окремий новий прогін цього тесту: **1/1 passed**. Причина timeout не доведена; його код/timeout не змінено, результат не приховується. Повторний повний suite без паралельного focused/Angular навантаження: **585/585 passed, skipped 0**, exit code 0. Breakdown: Architecture 3, Gateway 26, Services 182, BuildingBlocks 25, Identity 15, ControlPlane 31, Orchestrator 29, Integrations 274.

Команди нового проходу:

```powershell
dotnet build AiControlCenter.sln --configuration Release --no-restore --maxcpucount:1 --verbosity quiet
dotnet test tests/Integration/AiControlCenter.Services.IntegrationTests/AiControlCenter.Services.IntegrationTests.csproj --configuration Release --no-build --filter "FullyQualifiedName~N8nGatewayWorkerE2eTests|FullyQualifiedName~N8nExecutionControlTests|FullyQualifiedName~N8nDurableAdmissionTests|FullyQualifiedName~N8nRealExecutionAdmissionTests" --logger "console;verbosity=detailed" --maxcpucount:1
dotnet test AiControlCenter.sln --configuration Release --no-build --maxcpucount:1 --logger "console;verbosity=minimal"
npm.cmd test --prefix frontend/ai-control-center-angular -- --watch=false
npm.cmd run build --prefix frontend/ai-control-center-angular -- --configuration production
git diff --check
```

Це локальна автоматизована перевірка, не standard-stack/browser rollout. Жодних Copilot/OpenAI/інших model APIs, ручних Runs, Resume, device flow, staging, commit, push, PR чи merge. Нижні admission/crash fixtures тепер явно ізолюють admission через test-only pass-through authorization; вони **не** є доказом grant, на відміну від нового unmodified-control Gateway E2E.

## Isolated Gateway → RabbitMQ → Worker → n8n E2E — 2026-11-22

Baseline: `092f5b664e093bf0ce2ae75f0301225f961a5c51`, branch `feature/stage-5.1-runtime-adapters`, clean working tree. **PASS for this isolated E2E scope; Stage 5.1 remains partially completed.** This does not enable normal n8n dispatch or claim exactly-once execution/production readiness.

### Composition and migration

- `N8nGatewayWorkerE2eTests.MigratedGatewayRunAndWorkerLogicalRedeliveryKeepOneJwtAuthenticatedN8nExecution` starts production Identity, Gateway/YARP, ControlPlane, Orchestrator, Worker and Integrations entry points on real loopback Kestrel HTTP/1 and HTTP/2 sockets. There is no TestServer, fake Gateway, fake RabbitMQ, replacement consumer or direct adapter call in the scenario.
- PostgreSQL 17.5, RabbitMQ 4.1.4 and pinned n8n 2.47.5 are separate disposable Testcontainers on a unique fixture network. Application hosts run in the test process, not application Docker images. A test-only DNS bridge maps the exact allowlisted `n8n-e2e:5678` destination to the isolated n8n container's random loopback port; real HTTP transport, redirect/proxy blocking and the production JWT adapter are retained. This is not standard Compose/server deployment evidence.
- n8n imports the unaltered repository workflow bytes, including `authentication=jwtAuth`, with an ephemeral synthetic HS256 credential. No standard `.env`, database, volume, user credential or model API is used. Access tokens are issued by the real Identity login API through Gateway, after bootstrap and mandatory password change; no manually signed test access token or authentication replacement is used.
- EF `IMigrator` first creates the previous Integrations schema at `20261112125253_AddAgentRuntimeConnections`. An independent SQL query confirms the admission table is absent. The same migrator then applies `20261119224454_AddN8nDispatchAdmissions`: `integrations.__EFMigrationsHistory` gains precisely that migration, the table exists, and pending model changes are zero. No `EnsureCreated` or manual schema/status update is involved. Identity, ControlPlane and Orchestrator also use their actual migrations in the isolated PostgreSQL.

### Gate, successful Run and processed logical repeat

| Evidence                             | Observed result in the final focused run                                                                                   |
| ------------------------------------ | -------------------------------------------------------------------------------------------------------------------------- |
| Ordinary capabilities                | `Experimental=true`, `VerifiedContract=false`, `SupportsIdempotency=false`                                                 |
| Negative Gateway agent creation      | HTTP 400 / `RuntimeConnectionUnavailable`; zero Runs and **0** executions in n8n storage                                   |
| Run                                  | `63c1872d-a78a-42ff-8811-3cef5e169dc3` — Succeeded                                                                         |
| Step                                 | `c10b4d4b-9653-4f9d-a79c-9331e8695566` — Succeeded, completion timestamp present                                           |
| ExternalExecution                    | `4825d3c9-aecf-1551-a3c3-19dfa1e60a58` — Succeeded / TransportAccepted, completion timestamp present                       |
| Upstream n8n execution               | `1` — success, matches ExternalExecution and admission result                                                              |
| Terminal result                      | `n8n deterministic execution 1 completed`, identical in Run, ExternalExecution and admission                               |
| Admission                            | Completed; key `63c1872da78a42ff88113cef5e169dc3:runtime:1`; claim/hash/result/completion timestamp unchanged after repeat |
| First Worker envelope                | `3a29a970-08ea-4078-8375-a93889941865`                                                                                     |
| Second Worker envelope               | `8ca70000-d4b5-1d23-e409-08df4821a277`                                                                                     |
| Logical job MessageId                | `3a29a970-08ea-4078-8375-a93889941865` — identical in both deliveries                                                      |
| n8n executions before → after repeat | **1 → 1**, querying **all statuses**, not only successes                                                                   |
| Persisted totals after repeat        | 1 Run, 1 Step, 1 ExternalExecution, 0 AI provider attempts; terminal result/revision unchanged                             |

The positive case uses a capability decorator defined **only in the test assembly**, initially disabled. After the negative control, it permits exactly the authenticated synthetic owner and the connection created by that owner. Only capability metadata for that pair is decorated; owner/connection lookup, endpoint policy, secret encryption/decryption, health check, gRPC authentication, actual durable admission and actual HTTP/JWT dispatch are unchanged. No production feature flag, registration, `Experimental`/`Verified` value or normal-dispatch gate is changed.

The repeat is explicitly a **test re-publication of the same logical task**, sent through the actual RabbitMQ queue after first completion, not an AMQP nack/requeue. It uses a fresh envelope MessageId with the complete original `ExecuteAiAgentRunV1` payload unchanged, including logical MessageId, Run ID and snapshot. MassTransit's receive observer records two successful `PostConsume` callbacks naming the production `AiAgentRunConsumer`; both have `Redelivered=false`. Thus broker/inbox filtering cannot substitute for the second Worker invocation. The production terminal-Run guard prevents redispatch. This E2E does not claim a second admission insert: lower-level concurrent/restart/crash admission guarantees remain covered by the separate regression tests below.

The workflow-wide n8n SQLite query has no success-only or correlation filter, so an extra failed/no-op execution would fail the test. The stored upstream ID and terminal result are checked against that history before and after repeat. One Run is created via Gateway per fresh E2E fixture, with no Resume or direct database lifecycle mutation.

### New commands and verification

```powershell
dotnet test tests/Integration/AiControlCenter.Services.IntegrationTests/AiControlCenter.Services.IntegrationTests.csproj --configuration Release --no-restore --filter FullyQualifiedName~N8nGatewayWorkerE2eTests --logger "console;verbosity=detailed" --maxcpucount:1
dotnet build AiControlCenter.sln --configuration Release --no-restore --maxcpucount:1 --verbosity quiet
dotnet test tests/Integration/AiControlCenter.Services.IntegrationTests/AiControlCenter.Services.IntegrationTests.csproj --configuration Release --no-build --filter "FullyQualifiedName~N8nGatewayWorkerE2eTests|FullyQualifiedName~N8nDurableAdmissionTests|FullyQualifiedName~N8nRealExecutionAdmissionTests|FullyQualifiedName~WorkerRabbitMqTransportTests|FullyQualifiedName~ExternalExecutionApplicationServiceTests|FullyQualifiedName~WorkerConsumerTests" --logger "console;verbosity=detailed" --maxcpucount:1
dotnet format tests/Integration/AiControlCenter.Services.IntegrationTests/AiControlCenter.Services.IntegrationTests.csproj --no-restore --include tests/Integration/AiControlCenter.Services.IntegrationTests/N8nGatewayWorkerE2eTests.cs --verify-no-changes
git diff --check
```

The standalone E2E passed **1/1**. Its initial harness run failed before creating a Run because the synthetic agent supplied a zero budget, which the existing validator rejects; the fixture now supplies a valid positive ceiling with no model routes. This was not a production deduplication failure. The final focused E2E/regression set passed **29/29**, skipped 0, in 3.58 minutes, including the new full-path test, durable admission tests, authenticated real-n8n concurrency and both forced-process-crash tests, actual RabbitMQ Worker transport, delegated execution and terminal-state regressions. Release solution build: **0 warnings / 0 errors**; scoped C# formatter verification, Markdown Prettier and tracked/untracked whitespace/conflict/secret-pattern scans passed. Full backend/Angular suites, browser smoke and standard Docker stack are not rerun in this task. No production source, migration, deployment configuration or normal runtime capabilities were changed; no staging, commit, push, PR or merge was performed.

## Independent JWT and OS-process crash verification — 2026-11-20

Baseline HEAD: `91b21458c1fa26ff7253e88e82e933e53e44c4e8`; initial status: 6 modified / 9 untracked / 0 staged. The production admission, EF model and migration were reviewed without a new production fix. Status remains **Stage 5.1 partially completed**. Earlier unauthenticated/DI-reconstruction/seeded-row tests below are historical evidence and are not presented as these new proofs.

### JWT concurrency proof

- An isolated pinned n8n 2.47.5 container imports the **unaltered production workflow bytes**, including `authentication=jwtAuth`, and a separate ephemeral test-only JWT Auth credential (HS256/passphrase, 48 random signing bytes). No host `.env`, OAuth/PAT, provider credential or standard volume is read/imported.
- Two separate OS processes run `AiControlCenter.N8nDispatchProbe` with production Integrations DI and the registered durable adapter. There is no production endpoint/feature-flag override; component tests resolve the registered adapter directly while normal runtime resolution stays blocked.
- Both children wait for a `go` signal. The sole HTTP owner waits at a test-only DelegatingHandler barrier until both competing PostgreSQL insert attempts have completed (`claim:owner` and `claim:duplicate`). An independent DB read sees the committed `OutcomeUnknown` row, and read-only n8n SQLite sees zero executions before release.
- After release, both processes receive the same successful result. SQLite in n8n contains **one** success execution (`id=1` in this focused fixture), matching the ID persisted in admission `result_json`. A third OS process replays it without `transport-dispatch`; SQLite remains at one execution. This excludes the misleading two-executions/one-no-op outcome.
- Negative controls prove JWT enforcement: the production transport with the wrong signing key and a correctly signed but expired JWT are rejected; n8n execution count stays **0**. Tokens, signing keys, request bodies and raw child/CLI output are never printed.

### Real forced-crash proof

The test-only executable sends safe protocol markers over redirected stdout; test configuration goes only over stdin, not command arguments. The parent holds barriers, queries the independently committed row and n8n storage, then calls `Process.Kill` on its own tracked child process, waits for its nonzero exit and starts a fresh process with the same request/database. There is no graceful shutdown, prepared admission-row mutation or fixed crash delay in these tests. Bounded waits are failure deadlines, not timing substitutes.

| Crash barrier                                        | Focused-run evidence                                                           | Admission before kill / after kill / after replay             | n8n executions before / after replay | Fresh process result                                |
| ---------------------------------------------------- | ------------------------------------------------------------------------------ | ------------------------------------------------------------- | ------------------------------------ | --------------------------------------------------- |
| Before HTTP, committed claim visible                 | `barrier:before-http`; PID 3460 force-killed, exit -1; no `transport-dispatch` | Same claim/hash; `OutcomeUnknown`, result NULL, no completion | **0 → 0**                            | `Ambiguous / OutcomeUnknown`, no transport dispatch |
| n8n accepted/responded, before adapter/result commit | `barrier:after-http:1`; SQLite execution ID 1; PID 5164 force-killed, exit -1  | Same claim/hash; `OutcomeUnknown`, result NULL, no completion | **1 → 1**                            | `Ambiguous / OutcomeUnknown`, no transport dispatch |

PIDs/exit codes above are observations from this focused Windows run, not constants required by the tests. The post-response barrier holds the HTTP response before the adapter can return it to admission persistence. The second case proves an accepted upstream execution exists, but deliberately does **not** mark the AiControlCenter outcome successful. Neither scenario permits automatic redispatch, fallback or Resume; this is not exactly-once.

### Review and verification scope

- No new P0/P1/P2 production defect was confirmed: atomic unique claim precedes HTTP, ambient caller transactions are suppressed, replay/conflict/owner/connection isolation are retained, and orphaned claims cannot be re-acquired. Worker redelivery reuses terminal evidence or fails closed for an uncertain dispatch; delegated failures do not enter native fallback. Terminal Failed Runs cannot Resume.
- Test-only build wiring was corrected during implementation: the probe is explicitly included in the solution and referenced as a non-runtime test build dependency, so a root Release build produces a Release probe on a clean checkout rather than relying on a previously built artifact.
- New focused tests: **13/13 passed**, skipped 0, including JWT controls and both real process kills. A separate new full backend run passed **567/567**, skipped 0 (Services integration **164/164**, Gateway **26/26**). Both crash cases and JWT controls passed again within that full run.
- Root Release solution build (including the Release probe): **0 warnings / 0 errors**. New full Angular suite: **150/150**, 23 test files; Angular production build passed. Scoped C# formatter verify and Markdown Prettier passed. Tracked/untracked whitespace and conflict/secret/artifact scans are clean; no generated outputs are candidates for Git.
- No EF model/migration changes were made in this pass; a fresh Release Integrations pending-model check is clean. Production flags/registration semantics are unchanged from the prior durable-admission patch. The standard stack/DB/volumes/credentials, Hermes/OpenClaw/callbacks and model APIs were not used or modified. No staging, commit, push, PR or merge was performed.

Verdict for this scope: **deduplication is ready for a separate local commit**, with normal n8n dispatch still blocked and Stage 5.1 partially completed. Final working-tree snapshot: 8 modified / 11 untracked / 0 staged; HEAD unchanged. This is not production readiness or browser/standard-stack acceptance.

## Historical preliminary durable-admission pass — 2026-11-20

Baseline: `91b21458c1fa26ff7253e88e82e933e53e44c4e8`, branch `feature/stage-5.1-runtime-adapters`, initial working tree clean. Status remains **Stage 5.1 partially completed**. The older 2026-11-19 report below is historical; its HEAD, Git status, Docker commands and counts are not a rerun of this pass.

- Production DI now wraps the n8n transport with PostgreSQL durable admission. The composite primary key is owner + connection + idempotency key. A committed insert grants the sole dispatch claim; same-key/different-context requests receive `n8n_idempotency_conflict` without another HTTP call.
- Completed normalized response/upstream ID is replayed across new independent DI instances. Initial `OutcomeUnknown` and persisted `Ambiguous` records are never automatically reclaimed, expired or resent. Caller transaction rollback cannot erase the independent claim/result commit. Result persistence is bounded separately from caller cancellation.
- Migration `20261119224454_AddN8nDispatchAdmissions` adds the table, status constraint and connection FK with `Restrict`; previous migrations are unchanged. Tombstones must survive retention and restarts. Rolling back/deleting admission storage after dispatch invalidates the protection and requires separate operational reconciliation.
- RED on the original compiled production registration: concurrent regression expected HTTP Calls=1, actual=2. This is a real PostgreSQL + synthetic HTTP regression, not upstream execution-count proof.
- Real upstream proof uses a separate pinned n8n 2.47.5 Testcontainer and PostgreSQL Testcontainer. Two independent production DI adapters plus replay through a new DI instance return one result. Read-only SQLite metadata in that n8n container must contain exactly one success execution with the returned ID. The fixture clones the deterministic workflow with authentication disabled on an ephemeral loopback-only port; it does not import real secrets or alter the production JWT workflow.
- Other regressions cover a barrier-held concurrent HTTP call with both SQL insert attempts completed; result replay/restart; response lost after fixture acceptance; orphaned crash-window claim; content conflict; owner/connection namespaces; foreign-owner rejection; unavailable admission table (zero HTTP); migration Down/Up; ambient transaction rollback.
- The automatic restart test reconstructs DI instances over the same database; it does not claim an OS-process kill test. The crash-window test seeds the persisted no-result state in its isolated fixture.
- The protection is at-most-one admission/dispatch through the registered adapter with the same retained database. It is not exactly-once execution or proof that an orphaned claim succeeded. Direct stock-webhook calls, different admission databases and deleted/restored stale tombstones are outside this guarantee.
- `Experimental=true`, `VerifiedContract=false`, `SupportsIdempotency=false` and normal resolution blocking are unchanged. No standard-stack migration/deploy or manual/standard-stack Run, Resume, webhook or browser smoke was performed. Only the automated isolated webhook fixtures ran; there was no model request, device flow, credential change, staging, commit or push. Hermes/OpenClaw/callback implementation is unchanged.

### New verification results for this pass

- Focused `N8nDurableAdmissionTests|N8nRealExecutionAdmissionTests`: **10/10 passed**, skipped 0, on the final implementation (SQL barriers, ambient suppression and loopback binding included).
- Full `dotnet test AiControlCenter.sln --configuration Release --no-build --maxcpucount:1`: **564/564 passed**, skipped 0. Services integration: 161/161; Gateway: 26/26. These are new runs, not previous acceptance counts.
- Release solution build: **0 warnings, 0 errors**.
- Full Angular suite: **150/150 passed**, 23 test files; Angular production build passed. No frontend source changed.
- Release EF pending-model checks: Identity, ControlPlane, Orchestrator and Integrations all report no model changes since the last migration.
- Scoped C# formatter verify, scoped Markdown Prettier, tracked/untracked whitespace check and conflict/secret/artifact scans are performed on this patch. No real credentials are used; fixed fixture signing strings/hash are explicitly synthetic. Standard Docker configuration, workflow export and persistent volumes are not changed.

## Historical corrective evidence — 2026-11-19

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
