# Stage 5.1 — corrective acceptance evidence

## 5.1 завершено в погодженому обсязі — рішення від 2026-12-09

Поточний статус: **5.1 завершено в погодженому обсязі**. На гілці `feature/stage-5.1-runtime-adapters`, HEAD `f84bff5f195c588652c27f81a40fcd8385e87188`, звірено кандидат **0 staged / 5 modified / 0 untracked**: план, архітектура, цей acceptance-звіт та HTTP/Angular регресії. До цієї документаційної зміни SHA-256 усіх п'яти файлів збіглися з фінальним кандидатом попереднього проходу. Production-код не змінений; обидва тестові файли цього разу не редагувалися.

Підстава рішення — збережені докази, не новий прогін:

- **Hermes isolation PASS `aicc-hermes-isolation-e0ba950954`:** два Runs одного owner/connection одночасно Running із різними persisted upstream IDs. A `ad839464-178b-4a05-b4f5-49830cbb6310` / `run_45fd098db21b48688e0521c03bed7533` отримав єдиний `/stop` через AiControlCenter та terminal `cancelled`; B `9751aa0a-63be-4b6a-bf63-573d20d41d6d` / `run_646b7a533b1844f98eb03b04c04d16f2` лишився активним до власного release й завершився Succeeded із persisted `HERMES_CANCEL_ISOLATION_B_OK`. Фінальні **2 Start / 1 stop A / 0 stop B / 2 upstream Runs / 2 completion POST**, без повторного Start. Звірено saved barrier/history/persistence evidence, а не лише підсумковий прапорець PASS.
- **Негативні HTTP/Angular регресії:** нетермінальні n8n/OpenClaw fixtures мають owner-доступ, upstream ID та `Available=true / SupportsCancel=false`; HTTP відмовляє саме **409 / `External runtime does not support cancellation.`**, persisted state незмінний, stop calls=0. Angular не пропонує дії та не викликає cancel handler API. Це component HTTP/JWT/PostgreSQL tests із контрольованою Integrations capability boundary, **не реальний E2E зовнішніх n8n/OpenClaw runtime**.
- Раніше отримані focused результати **9/9 backend** (4 integration + 3 domain + 2 adapter) та **24/24 Angular** залишаються результатами попереднього проходу. У цьому проході тести, Docker, міграції, Runs чи model APIs не запускалися. Закриття погодженого scope спирається також на попередні sync/async n8n, Hermes execution/health і OpenClaw controlled execution/recovery/health докази нижче, а не оголошує один Hermes тест перевіркою всіх інтеграцій.

Межі рішення незмінні: **«Зупинити» стосується лише вибраного Hermes Run та його зовнішнього виконання; інші роботи не зачіпаються. Для n8n/OpenClaw зупинка вже прийнятої зовнішньої роботи не підтримується.** Revoke, timeout, HTTP acknowledgement і локальний статус не прирівнюються до фактичного upstream stop. OpenClaw лишається **default-off** з чинними scoped grants/paired credentials та без глобального Verified=true; n8n async v2 також лишається окремим opt-in контрактом. Ізольований PASS на application images не є активацією чи перевіркою основного стека, production rollout або real-LLM acceptance. TOCTOU n8n, обмеження health-представлення, непідтверджене recovery після рестарту OpenClaw Gateway та відсутність exactly-once гарантії збережені.

Це явне рішення про завершення погодженого обсягу замість попередньої рекомендації «готовий до закриття». Старі `partially completed`/«ще не готовий» у датованих записах нижче описують історичний стан і не переписуються заднім числом; усі **FAILED/BLOCKED збережені окремо від PASS**, зокрема build timeout і некоректний JSON/SSE fixture. Переходу до 5.2, змін workflows, staging, commit або push немає.

## PASS — selected-Run cancellation isolation and unsupported-runtime regressions — 2026-12-08

Baseline: `feature/stage-5.1-runtime-adapters`, HEAD `f84bff5f195c588652c27f81a40fcd8385e87188`, **0 staged / 3 modified / 0 untracked**, усі три початкові правки — документація. Їх збережено; після нових доказів уточнено лише рекомендацію готовності та посилання на закриті gaps у плані/архітектурі. Production-код, migrations, runtime gates, capabilities і правила помилок workflows не змінені. Цей запис доповнює, а не підміняє попередній readiness review та single-Run Hermes PASS нижче.

### Реальний Hermes Compose — два одночасні Runs

Новий ізольований project **`aicc-hermes-isolation-e0ba950954`**: офіційний Hermes **v0.23.1**, pinned image `nousresearch/hermes-agent@sha256:276d44685c65c0cb2a25f190b63c65c8906f9dc76486fb1c05ae71b5826bda08`, власні internal networks/PostgreSQL/RabbitMQ/volumes та синтетичні credentials. Штатні JWT login/password change, owner Admin grant (**200**), створення агента й обох Runs (**202**) пройшли через API Gateway; Worker, Integrations та Hermes не підмінялися bridge. Runtime мав лише локальний deterministic backend, без tools, зовнішніх model routes чи fallback.

Application images **повторно використані, не зібрані заново у PASS-спробі**. Перевірено шість image IDs і їхні revision labels з попереднього Hermes Compose: source commit `d4f3d1a62298829959b58c3f7e921e96d22c5234`. `git diff` між ним і поточним HEAD містить лише цей acceptance-файл; production tree незмінне. Фактично запущені IDs збігаються з таблицею шести images у попередньому single-Run cancel записі нижче. Це реальні application containers, не Kestrel host. Перед сценарієм **10 runtime services healthy**, чотири мігратори й два init jobs — **Exited (0)**; нова тестова БД, не upgrade основного стека.

| Execution | AiControlCenter Run ID | ExternalExecution ID | Persisted upstream Hermes ID | Фінальні Run / Step / ExternalExecution; Hermes |
| --- | --- | --- | --- | --- |
| A | `ad839464-178b-4a05-b4f5-49830cbb6310` | `dd380f61-4ff3-975d-acff-9f3f770559e6` | `run_45fd098db21b48688e0521c03bed7533` | **Cancelled / Failed / Cancelled; cancelled** |
| B | `9751aa0a-63be-4b6a-bf63-573d20d41d6d` | `c8de5933-b972-7859-a4b6-dc2caa4079b6` | `run_646b7a533b1844f98eb03b04c04d16f2` | **Succeeded / Succeeded / Succeeded; completed** |

- **До cancel:** два незалежні backend barriers утримували по одному request; обидва local Runs — Running, обидва external executions мали збережені різні upstream IDs. Прямі read-only Hermes status/history показали два **running** Runs. Наступний read-only SQL audit додатково підтвердив **2 Runs / 1 owner / 1 connection / 2 ExternalExecutions**, ті самі різні upstream IDs.
- **Cancel лише A:** controller викликав тільки `POST /api/orchestrator/v1/runs/{A}/cancel` (**202**), ніколи не викликав Hermes `/stop` напряму. Structured HttpClient metadata самого Integrations зафіксували один `POST /v1/runs/{upstream A}/stop`, після нього один GET для того самого ID. Hermes повернув terminal **cancelled**, AiControlCenter зберіг cancellation confirmation; Step=Failed — чинне представлення скасування. Backend A від'єднався до cleanup, не отримав release й не видав природної відповіді.
- **B після terminal A, до release B:** local Run/ExternalExecution **Running**, upstream **running**, backend B **pending=true / released=false / responseSent=false / peerDisconnected=false**. CancellationRequestedAt/ConfirmedAt B відсутні; upstream ID незмінний. Це прямий доказ активності другого Run під час завершеного скасування першого, не припущення за ID.
- **Відпущено тільки B:** synthetic control release повернув **200**; backend підтвердив `streamRequested=true` і повернув штатний SSE fixed-response. Run, Step та ExternalExecution B завершилися **Succeeded**, результат **`HERMES_CANCEL_ISOLATION_B_OK`** однаковий у Run та ExternalExecution й належить збереженому upstream B. Hermes status/history показали **completed** для цього ID. Повторний Start або Resume не виконувався.
- **Фінальні лічильники після завершення B, до cleanup:** **2 POST Start / 1 POST stop A / 0 POST stop B / 2 upstream Runs / 2 local completion POST / 1 catalog GET / 0 tools**. Історія самого Hermes містить рівно A=cancelled та B=completed, не лише HTTP counters. На кожен backend barrier прийшов один completion request. Усі **9** E2E assertions — PASS; додаткові **4/4** read-only persistence/stop-state audit checks — PASS. Polling timestamps/revision B могли штатно оновлюватися; це не mutation від cancel A.

### Негативні HTTP та Angular регресії n8n/OpenClaw

Додано `OrchestratorRunTests.HttpCancelRejectsUnsupportedRuntimeWithCurrentAccessAndPreservesActiveExecution` — два theory cases, **N8n/OpenClaw**. Штатний Orchestrator HTTP test host, справжня JWT-перевірка, owner-доступ, production application/cancellation gRPC client і ізольована PostgreSQL. Integrations transport boundary контрольована: повертає **Available=true, SupportsCancel=false** для очікуваних owner/connection/runtime, перевіряє внутрішню авторизацію; це не реальні n8n/OpenClaw runtime або application-images E2E і не доказ видачі їхніх grants. Run/Step та ExternalExecution попередньо нетермінальні Running, upstream ID існує.

Обидва POST отримали саме **409 / `External runtime does not support cancellation.`**; capability validation викликана рівно раз — отже відмова не через authentication, відсутній ID, terminal Run або unavailable connection. Cancel/stop transport calls — **0**. Hash повних збережених Run/Step/ExternalExecution rows до/після однаковий; revision, upstream ID, timestamps і відсутні cancellation markers збережені. GET до й після — **200 / Running**. Це перевірка фактичного endpoint, не лише DTO-десеріалізації.

У `run-detail.component.spec.ts` додано два cases `does not offer or send cancellation for an active %s execution without cancel capability`. Catalog entry існує й явно має SupportsCancel=false при Healthy/current fixture; local Run і execution Running зі збереженим ID. Немає кнопок «Скасувати execution»/«Зупинити»; пряме звернення до handler не викликає `api.cancel`, не змінює Run і не показує pending success.

| Новий прогін у цій задачі | Результат |
| --- | --- |
| Два нові HTTP cases + existing terminal-success/cancel race і Worker cancellation regressions | **4/4 passed, failed 0, skipped 0**, Release |
| Orchestrator domain cancellation markers, terminal immutability та Run/Step cancellation | **3/3 passed, failed 0, skipped 0**, Release |
| Integrations Hermes accepted-stop/NextPollAt та stable idempotency regressions | **2/2 passed, failed 0, skipped 0**, Release |
| Focused Angular run-detail + run-api suites, фінальний кандидат | **24/24 passed**, 2 files; два unsupported-runtime cases нові |
| Scoped Angular Prettier | **passed**; `git diff --check` — passed |

Команди: `dotnet test` для відповідних Integration/Orchestrator Unit/Integrations Unit projects з `--configuration Release --no-restore --disable-build-servers` та filters за наведеними назвами; локальний Angular CLI `test --watch=false --include=src/app/features/runs/run-detail.component.spec.ts --include=src/app/features/runs/run-api.service.spec.ts`. Це focused перевірки, не новий full backend/Angular suite або окремий full Release solution build. Angular повторено після додаткового assertion явного false в існуючому catalog entry; фінальний результат знову 24/24, попередній запуск не підсумовується вдруге.

### Збережені невдалі спроби та готовність

- **BLOCKED `aicc-hermes-isolation-fe30f52cc3`:** свіжий Identity image build досяг 10-хвилинного command timeout; контейнерів і Runs не створено. Docker/WSL не скидалися; PASS використав перевірені source-equivalent images, як зазначено вище, не видається за свіжу успішну збірку.
- **FAILED `aicc-hermes-isolation-c934468a96`:** A `99e672d4-f3e6-47bd-bd8b-f98a07dccd81`, upstream `run_8268dbaa59fa4a94818074b73834db22`, скасовано; B `96ae468a-b2bb-47d4-9aaf-f6490509e643`, upstream `run_caf3c0075ee64a89ab0462b7ccdd51ff`, лишався Running під barrier, але після release завершився **failed / hermes_run_failed**, а harness отримав `B-succeeded-after-release_timeout`. Безпечна upstream exception category — **EmptyStreamError**. Причина у зовнішньому backend fixture: JSON completion замість потрібного streaming SSE. Виправлено тільки fixture за вже перевіреним PoC-форматом; у новому project обидва requests явно зафіксували `streamRequested=true`, B — `responseProtocol=sse`. Попередні Run/history не переписувалися й не запускалися повторно. Read-only audit того FAILED також показав 2 Start / 1 stop A / 0 stop B; це не повний cancellation-isolation PASS. Невдалий direct read-only SQLite reader виправлено копіюванням DB/WAL у тимчасове сховище reader, без запису в retained runtime volume; він не рахується E2E.

**Вердикт: готовий до закриття 5.1 за погодженим capability-обсягом**, із збереженням експериментальних/default-off меж і явного unsupported upstream stop n8n/OpenClaw. Дві прогалини попереднього readiness review — ізоляція двох Runs та негативні HTTP/Angular cases — тепер мають наведені докази. Це рекомендація після focused verification, **не автоматичне завершення етапу**: статус лишається **Stage 5.1 partially completed** до окремого рішення. Реальна LLM, основний deployment, OpenClaw Gateway restart recovery та exactly-once не заявляються; 5.2 не починається.

Створені runtime projects зупинені, volumes збережено; початкова build-only спроба не мала контейнерів. Для фінального SQL audit запускалася тільки owned тестова PostgreSQL та була знову зупинена; Worker/Hermes після E2E не перезапускалися. Evidence JSON, тимчасові Compose/config/backend scripts і синтетичні ключі залишилися поза Git. Основний стек/DB/credentials/volumes не змінені; production-дефект не встановлено, production fix не робився. Staging, commit і push не виконувалися.

## Readiness review — selected-Run stop semantics — 2026-12-08

Документаційний перегляд на clean baseline `feature/stage-5.1-runtime-adapters`, HEAD `f84bff5f195c588652c27f81a40fcd8385e87188`. Docker, тести, Runs і model APIs у цьому проході **не запускалися**. Нижче розділені статичні висновки, наявні assertions та вже отримані докази; це не новий E2E PASS. Історичні записи нижче залишено без змін. **Stage 5.1 partially completed.**

### Погоджений scope та актуалізація плану

**«Зупинити» діє лише на вибраний `Run` і його зовнішнє виконання, якщо інтеграція підтримує підтверджену зупинку. Інші запущені роботи не зачіпаються.** Hermes має реальний cancel E2E. Для n8n і OpenClaw припинення вже запущеної зовнішньої роботи не підтримується; це явна межа можливостей, не успішне локальне скасування. Revoke, timeout, HTTP acknowledgement і локальний `Cancelled` окремо не доводять upstream stop.

Раніший опис 5.1 у плані помилково залишав Hermes на health-only, OpenClaw без execution adapter, а callbacks — непідтвердженими. Поточний перевірений обсяг:

| Runtime | Наявний доказ запуску, статусу й результату | Фактична зупинка прийнятої роботи |
| --- | --- | --- |
| n8n 2.47.5 | Sync v1 Compose `aicc-img-2ff266f2d6`: штатний grant, upstream ID/result, `0 → 1 → 1`; async v2 Compose `aicc-async-img-92b5c7bf01`: `0 → 0 → 1`, підписаний callback `202`, один durable receipt, Succeeded. Durable admission, crash/replay та populated-v1 upgrade мають окремі попередні тести. | Не підтримується ні v1, ні v2; callback completion не є cancel API. |
| Hermes v0.23.1 | Compose `aicc-hermes-app-1a2c924978`: штатний grant, polling, збережений ID/result і `0 → 1 → 1`; локальний fixed-response backend. | Compose `aicc-hermes-cancel-777b766870`: один Run, один Start, один `/stop`, наступний polling, `running → cancelled`; запит до утримуваного backend перервано до cleanup. |
| OpenClaw 2026.11.3 | Compose `aicc-oc-start-03a48cc86c`: штатні WSS/paired credentials/grant без bridge, `0 → 1 → 1`, після revoke NotStarted без upstream ID. Окремий health Compose `aicc-oc-health-46016b61f5` не запускав роботи; recovery з втратою Start-відповіді має окремі тести зі WSS double. | Не підтримується; Start-прапорець вимкнений за замовчуванням. Успішний Start/recovery не є доказом stop або recovery після рестарту самого OpenClaw Gateway. |

Ці ізольовані application-images докази не є перевіркою основного стека чи реальної LLM. n8n v2 лишається окремим disabled-by-default контрактом; health не видає grant, глобальний Verified не підвищується. Старі FAILED/BLOCKED, TOCTOU n8n і межі recovery не усуваються зміною опису плану.

### Що звірено за кодом

- `run-detail.component.ts`: `runId` береться з `ActivatedRoute` відкритої сторінки. Дія «Скасувати execution» викликає `api.cancel(this.runId, operationId)`; `run-api.service.ts` формує `POST /api/orchestrator/v1/runs/{id}/cancel`. Це ID вибраного Run, не агента або connection і не глобальний stop.
- `AgentRunEndpointExtensions` передає route ID і authenticated user у `CancelExternalAgentRunCommand`. `ExternalExecutionApplicationService.CancelAsync` перевіряє доступ, Running і delegated runtime, читає лише `ListByRunAsync(run.Id)` та передає cancellation client саме persisted upstream ID вибраного активного execution. EF repository фільтрує `AgentRunId == runId`; інші Runs цей шлях не перебирає.
- `canCancel` вимагає активний Run/execution, upstream ID і server capability `supportsCancel=true`. Orchestrator повторно запитує Integrations; за непідтримуваної можливості кидає `AgentRunConflictException`, що HTTP handler відображає як **409**, до запису cancellation marker і виклику adapter. UI обробляє rejection як помилку й не встановлює успішний terminal статус оптимістично. Це статичне підтвердження, не новий негативний HTTP/Angular тест.
- `CancellationRequestedAt` означає запит, не результат. Hermes accepted stop повертається як Running із подальшим polling; `CancellationConfirmedAt` з'являється при підтвердженому terminal cancellation. Worker зберігає Run=Cancelled і Step=Failed; terminal guards не дають пізній відповіді переписати збережений outcome. n8n/OpenClaw cancel capability відсутня.

### Що покривають наявні тести й попередній E2E

Цього разу прочитано assertions, але тести **не виконувалися повторно**, і нових passed/failed чисел немає:

- Angular `uses an explicit operation id for external runtime cancellation` перевіряє POST на `run%2Fid/cancel` і body з operationId. `shows cancellation only for a capability-verified active external execution` має позитивний assertion видимості кнопки для активного Hermes; сам по собі він не доводить негативну матрицю n8n/OpenClaw або ізоляцію двох Runs.
- `AgentRuntimeAdapterTests.HermesAcceptedStopIsPolledUntilTerminalState` перевіряє, що acknowledgement `stopping` лишає нормалізований Running і NextPollAt, а не одразу Cancelled; `HermesCancellationUsesStableIdempotencyKey` — стабільний ключ запиту. Наступний реальний terminal poll доведено окремим Compose cancel E2E нижче, не лише назвою unit-тесту.
- `ExternalExecutionTests.CancellationRequestIsIdempotentAndConfirmationIsTerminal`, `CancellationCannotRewriteAnotherTerminalOutcome` та `AgentRunTests.ConfirmedCancellationTerminatesRunAndActiveStep` перевіряють markers/terminal guards і чинне представлення Step=Failed. `ExternalExecutionApplicationServiceTests.ConcurrentTerminalSuccessWinsOverCancellationReply` перевіряє гонку одного execution з terminal success, не два незалежні Runs.
- `WorkerConsumerTests.DelegatedRuntimeCancellationCompletesRunAsCancelled` перевіряє Worker completion=Cancelled і StartCalls=1 через контрольований invoker; це не real Hermes stop. Реальний Compose `aicc-hermes-cancel-777b766870`, уже закомічений у baseline, окремо підтвердив той самий upstream ID у `/stop`, наступному GET та збереженому cancellation, **1 upstream Run / 1 Start / 1 stop / 1 completion POST** і розрив backend request до cleanup. Його початкові harness-збої нижче збережені; прогін тут не повторювався.

### Вердикт і залишкова перевірка

**Ще не готовий до закриття:** для погодженого правила «інші запущені роботи не зачіпаються» є адресний кодовий шлях, але немає прямого regression/E2E із двома одночасними Running Runs. Наявний single-Run Hermes PASS і гонка success/cancel в одному execution цього не доводять. Окремих HTTP/Angular негативних cancel-тестів для n8n/OpenClaw у переглянутому наборі також не знайдено; відхилення поки підтверджено кодом, не результатом цього прогону. Це verification gaps, не встановлений production-дефект.

Найменша наступна задача: один ізольований Hermes cancel-isolation E2E з двома прийнятими Runs на тому самому owner/connection і незалежними backend barriers. Через AiControlCenter скасувати лише A; підтвердити `/stop` тільки для upstream A, його terminal cancelled та той самий upstream ID B, який лишається Running без cancellation markers або нав'язаного terminal outcome. Звичайні polling observations B можуть оновлювати timestamps/revision і не є побічним скасуванням. Потім звільнити тільки backend B, отримати його Succeeded без другого Start; порахувати всі upstream Runs і completion requests та виключити додатковий запуск. Негативні cancel-запити для непідтримуваних runtimes мають повертати rejection без mutation або upstream call, а UI не повинен показувати успіх.

Непідтримуваний stop n8n/OpenClaw не оголошується вимогою реалізувати його всупереч погодженій capability policy. Реальна LLM, основний rollout, OpenClaw Gateway restart recovery і ширші можливості не зараховані як PASS і цим проходом не реалізуються. Увесь Stage 5.1 не позначається завершеним; 5.2 та правила помилок workflows не змінюються.

## PASS — Hermes cancel through Compose application images — 2026-12-08

Baseline: `feature/stage-5.1-runtime-adapters`, HEAD `d4f3d1a62298829959b58c3f7e921e96d22c5234`, clean working tree. Це новий автоматизований cancel E2E, не повторне зарахування попередніх execution PoC. Production-код і критерії етапу не змінювалися. **Stage 5.1 partially completed.**

### Ізоляція та application images

Окремий Compose project **`aicc-hermes-cancel-777b766870`** використав справжній Hermes **v0.23.1**, pinned official image `nousresearch/hermes-agent@sha256:276d44685c65c0cb2a25f190b63c65c8906f9dc76486fb1c05ae71b5826bda08` (локальний image ID `sha256:ed43b1c44a722eff23041b7db2f3866ac80edc33650104a684837830d3798cd3`). Дві internal networks, власні PostgreSQL/RabbitMQ, нові тестові volumes і синтетичні credentials; без host ports, основного `.env`, реальних ключів або зовнішнього model route. Локальний backend лише приймає completion request і утримує відповідь за barrier; release endpoint відсутній. Tools і fallback вимкнені.

Шість application images зібрано з цього clean HEAD у початковому disposable project `aicc-hermes-cancel-3a460a067c`, потім використано ті самі image IDs під окремими тегами фінального project. Revision labels і відповідність фактично запущених контейнерів перевірено; це **Compose application images, не Kestrel/test bridge**.

| Application | Built and running image ID |
| --- | --- |
| Identity | `sha256:5bace1eec4c8d72b04e0822e0fb5e18f94a32c24f86d654f095d7138b2b79fa6` |
| ControlPlane | `sha256:a3841b32dd4308002df4909d37390280c9fa086dc86312df947ecdeba5c14470` |
| Orchestrator | `sha256:4974008854ebdcf6131e85a50a89490c815c5c65a1c86658348ffa362ec0ebd4` |
| Integrations | `sha256:7105ce571a9698864d8ba80bb61093493d2055dbc5a3ae30bec400af858ae012` |
| Worker | `sha256:03805b90a36384026802c91fe71fde70cc65d4aa2c571ef80b046c59071d3f04` |
| API Gateway | `sha256:c18524d5fbb3baf9686a848364fcba721fa823dde721f0bbbeb62fe686e62f2b` |

Перед сценарієм **10 runtime services healthy**, чотири штатні migration jobs і два init jobs — **Exited (0)**. На новій тестовій БД Integrations EF history підтвердила всі 18 міграцій до `20261207001729_AddOpenClawGatewayHealthBinding`, включно з `20261126231249_AddHermesExecutionGrants`. Це fresh-schema deployment, не додатковий upgrade-тест.

### Штатний cancel і докази upstream stop

Синтетичний Admin пройшов штатний Gateway login/password change та видав owner-scoped Hermes grant (**HTTP 200**). Агент створений через штатний API, один `POST /api/orchestrator/v1/runs` повернув **202**. Після цього barrier підтвердив один pending completion request, а GET ExternalExecution — **Running** зі вже збереженим upstream ID. Безпосередньо перед cancel Hermes Runs API та його власна SQLite history показували той самий єдиний Run у стані **running**.

- Run: **`0a11bf95-a752-4200-bcb2-2858713f8815`**.
- Step: **`6c523811-7ea5-40e5-82d3-d20bee529603`**.
- ExternalExecution: **`a59c3bb5-d72c-5e51-8c5f-7ff93578603a`**.
- Upstream Hermes Run: **`run_8a40c4105e474d889bab49cec7f5d3de`**.

| Перевірка цього прогону | Фактичний результат |
| --- | --- |
| Cancel через AiControlCenter | `POST /api/orchestrator/v1/runs/{runId}/cancel` — **202**, відповідь ще **Running**, не terminal confirmation |
| Вихідні виклики самого Integrations | **1 POST /v1/runs**, **1 POST /v1/runs/run_8a40c4105e474d889bab49cec7f5d3de/stop**, потім **1 GET** для цього самого upstream ID; підтверджено allowlisted structured HttpClient method/URI metadata |
| Фактичний upstream outcome | Hermes `GET /v1/runs/{id}` — **200 / cancelled**; власна SQLite history — рівно **1** Run, той самий ID, **cancelled** |
| Фінальні стани AiControlCenter | Run **Cancelled**, Step **Failed** із completion timestamp, ExternalExecution **Cancelled / TransportAccepted / runtime_execution_cancelled**, upstream ID незмінний |
| Підтвердження скасування в persistence | `cancellationRequestedAt=2026-12-07T23:36:40.014479Z`, `cancellationConfirmedAt=2026-12-07T23:36:43.795854Z`; Run і Step мають збережені completion timestamps, звірені read-only SQL |
| Фінальні лічильники до cleanup | **1 upstream Run / 1 Start / 1 stop / 1 completion POST / 0 catalog GET / 0 tools**; другого Start немає |
| Окрема перевірка backend transport | **peerDisconnected=true, pending=0, responseSent=false, barrierHeld=true** ще до зупинки project: запит до локального backend перервано; природної успішної відповіді не було |

Step **Failed** при Run **Cancelled** — чинне представлення cancellation в Worker/Orchestrator, не твердження про Step=Cancelled. HTTP acknowledgement stop або локальний статус окремо не зараховувалися: після реального stop Integrations виконав polling, ExternalExecution отримав підтверджене cancellation, а Hermes зберіг terminal **cancelled**. Тестовий controller **не викликав `/stop` напряму**; прямі upstream звернення сценарію були лише читанням status/history. Переривання backend підтверджене окремим socket-disconnect barrier, а не виведене лише зі стану Run.

### Початкові збої harness та межі висновку

Початковий project `aicc-hermes-cancel-3a460a067c` залишився **BLOCKED** на Compose deployment після успішної збірки images, до створення контейнерів і Run; точну причину deployment-відмови не встановлено. Фінальний project використав перевірені вільні явні підмережі. Перший підсумковий assertion фінального сценарію показав **FAILED**, бо regex зовнішнього harness захопив JSON-суфікс у URI й помилково нарахував 0 stop/polls. Цей артефакт збережено, не підмінено. Окремий audit уже отриманих доказів прочитав структуровані `State.HttpMethod`/`State.Uri` зі зупиненого Integrations і підтвердив **1 stop + наступний poll**; перевірив також збережені terminal timestamps у власній тестовій PostgreSQL. Усі 11 підсумкових audit checks — **PASS**, без нового Run, повторного cancel, ослаблення upstream assertions чи production-правок.

Це доказ скасування одного прийнятого Hermes Run з утримуваним локальним backend, не тест реальної LLM, довільного провайдера або основного стека. Повні suites не запускалися й їхні попередні числа не зараховані як нові. n8n/OpenClaw cancellation і критерії 5.1 не змінені. Обидва створені projects зупинені; у фінального project **0 running containers**, усі **5 volumes збережено**. Для read-only SQL audit піднімалася тільки його PostgreSQL і була знову зупинена; runtime/Worker повторно не запускалися. Основний стек, credentials і volumes не змінювалися. Evidence JSON, тимчасові Compose/config/harness і синтетичні секрети залишилися поза репозиторієм. Змінено лише цей acceptance-звіт; staging, commit і push не виконувалися.

## PASS — OpenClaw Gateway availability, independent of execution approval — report 2026-12-08

Baseline: `feature/stage-5.1-runtime-adapters`, HEAD `3ec7928b37f2d5d77f74bdb6dbda8746532cecd6`, clean working tree. No pending Hermes cancel changes were present. Tests and the real Compose evidence below were obtained on **2026-12-07**; this report was finalized on 2026-12-08. **Stage 5.1 partially completed.** No cancellation implementation, Hermes/n8n production adapter, Worker, Gateway routing or execution feature flag was changed.

### Implementation and scope

- The existing owner-scoped `POST /api/integrations/v1/agent-runtimes/{id}/validate` now probes OpenClaw through the production protocol-v4 WSS factory, current profile/TLS policy and confirmed paired-device credentials. Only the already proven authenticated `connect` handshake is used: no new RPC, `agent`, `agent.wait`, model call or execution binding. It proves **Gateway reachability**, not prepared-agent existence, model/tools policy or agent readiness.
- A single **10-second** deadline covers credential lookup, connect and handshake; disposal aborts the socket without awaiting the remote close handshake. Internal timeout has safe code `openclaw_gateway_timeout`; caller cancellation propagates without saving a new result. Raw WSS errors, private identity and device token are not returned.
- `gatewayAvailability` is separate from execution capabilities: `Available`, `Unavailable`, `NotChecked`, safe code and check time. GET list/catalog reads persisted metadata only. The Angular panel separately displays Gateway availability and server-derived execution permission; it does not present a successful handshake as permission or readiness. Stale generic health badges/codes/timestamps are not used as current OpenClaw availability.
- Migration **`20261207001729_AddOpenClawGatewayHealthBinding`**, Integrations only, adds two nullable stamps to the existing connection health record: profile revision and credential version. Profile/endpoint/TLS or credentials changes/revocation mask the previous result as `NotChecked`; missing stamps do not turn legacy Healthy into a verified probe. The migration does not backfill grants or activate execution. Grant and health writes are independent; a network failure does not revoke approval.

### RED → GREEN and new automated verification

`OpenClawControlledStartTests.AdminGrantAloneIsNotEvidenceThatGatewayIsAvailable` first failed **0 passed / 1 failed / 0 skipped**, Expected false / Actual true: the old health implementation derived availability solely from grant. After the fix it passes in the full Integrations unit suite.

| New verification in this task | Actual result |
| --- | --- |
| Integrations unit suite, including OpenClaw health/default-off and existing runtime adapter regressions | **350/350 passed, skipped 0** |
| Focused integration filter: OpenClawExecutionControlTests, OpenClawOnboardingTests, OpenClawFoundationTests, HermesExecutionControlTests, N8nExecutionControlTests, N8nWorkflowInspectionDeadlineTests, IntegrationsMigrationTests | **126/126 passed, skipped 0** |
| Additional `CallerCancellationDoesNotBecomeGatewayTimeoutOrPersistAProbe` and `HealthMigrationPreservesExistingGrantButDoesNotTrustLegacyHealthyMetadata` | **2/2 passed, skipped 0**, separate subsequent run; not included in the 126 |
| Architecture tests | **3/3 passed** |
| Focused Angular runtime panel | **5/5 passed**, including Available/Unavailable/NotChecked, separate permission, no automatic probe and suppression of stale fields |
| Full Angular suite | **156/156 passed**, 23 files |
| Release solution build | **0 warnings / 0 errors** |
| Angular production build | **passed** |
| Integrations EF pending-model check | **no pending changes**, synthetic nonconnecting design-time configuration |
| Scoped C# whitespace / frontend Prettier | **passed** |

New PostgreSQL health cases also prove no grant issuance by a successful probe without consent; an unchanged existing grant across Available → Unavailable and timeout; no Start/Wait/bindings; no list/catalog reconnect; invalidation by profile change, credential replacement and credential revoke; bounded hung-handshake cancellation synchronized by a signal rather than sleep; and preservation of an existing grant across the nullable health-stamp migration. The pre-existing default-off HTTP/gRPC Start rejection remains covered by the approval suite.

Initial integration runs were not all green: **41 passed / 1 failed** in the 42-case approval run, then **90 passed / 1 failed** in the broader 91-case run. The two failures were old-schema fixture setup using the latest ORM before newly added nullable columns existed (`42703`), in approval/onboarding upgrade tests. Fixture arrangement now seeds the unchanged connection before migrating to the genuine previous schema; legacy data and the original upgrade assertions remain checked. The foundation fixture uses the same arrangement. The n8n E2E fixture changed only its expected EF history. No production Hermes/n8n behavior was changed. An initial npm argument-forwarding invocation was stopped without a test result; the successful focused/full frontend runs used the local Angular CLI directly.

Commands: `rtk dotnet test` with the project/filter names above, `--configuration Release --no-restore --disable-build-servers --logger 'console;verbosity=minimal' --verbosity quiet`; `rtk node node_modules/@angular/cli/bin/ng.js test --watch=false` (focused run adds `--include=src/app/features/runtimes/runtime-connections.component.spec.ts`); `rtk dotnet build AiControlCenter.sln --configuration Release --no-restore --disable-build-servers --verbosity quiet`; local Angular CLI `build --configuration=production`; Integrations Infrastructure `dotnet ef migrations has-pending-model-changes --configuration Release --no-build` using its own design-time startup project. None of these automated tests uses external model APIs.

### Real isolated Compose health up/down — PASS

Project **`aicc-oc-health-46016b61f5`**, private subnet `10.252.200.0/24`, used real official OpenClaw **2026.11.3**, pinned digest `sha256:e73f689d663567f0fe3c5a85c54beb3e102dc21f0814bf375e9039ee2d2df51b`, native WSS with certificate pin and officially paired synthetic operator.read/write device credentials. Real JWT login/password change, paired-device import and owner Admin approval went through the normal API Gateway. No bridge, fixture transport, database grant write, main .env, main volumes or external model route was used.

Six application images were built from this baseline plus the health candidate in the preceding isolated attempt `aicc-oc-health-1c0352ec9c`. The final fresh project reused those exact candidate image IDs under its own tags; production source did not change between attempts. Every running application container's image ID matched its tag:

| Application | Image ID |
| --- | --- |
| Identity | `sha256:7f43cb8bef83f806eddc8f1b5f6140f56b082b0250e83aecda233c37eeaa358f` |
| ControlPlane | `sha256:2471d2c97a15750a0b7ada11add3f3e84cc2020feb4eb1acadcf86796f766c22` |
| Orchestrator | `sha256:9d07ce74be2c72e9c0efca88434f0f83519ec11e2dc06aa2ff8bf801fc38c5a9` |
| Integrations | `sha256:9f07b6d7d447ec6db388a291a3dcc813e2f291d37518a201eb540cc7f5862081` |
| Worker | `sha256:1635b28c79ede81e4967d2786fe358801e90e08b1343ee2d6c9a95305cfbdedb` |
| API Gateway | `sha256:0f705f4d58e48de20fe4d75202499db5ea244be324b24b0088be841632bf7fdc` |

Before the deliberate stop all **10 runtime services were healthy**; four migration and two initialization jobs exited **0**. Fresh test-DB EF history includes `20261207001729_AddOpenClawGatewayHealthBinding`; this Compose deployment is not an upgrade proof. Upgrade with preserved approval is separately covered by the PostgreSQL regression above. The execution option remained **false** throughout, even after the normal Admin approval.

| Phase | Measured result |
| --- | --- |
| Imported credentials, before an explicit health probe | Cached availability **NotChecked** |
| Gateway running, connection `0a0d6826-f877-46f4-9873-9de44450e344` | Validate **HTTP 200 / Available / openclaw_gateway_available**; grant approved, execution capability still disabled |
| GET list after the successful probe | Cached Available and the same database-normalized timestamp; successful `hello-ok` handshake metadata **5 → 5**, proving no new WSS connection for this read |
| Stop only the owned test `gateway` service, then validate again | **HTTP 200 / Unavailable / openclaw_gateway_unavailable** |
| Approval after failure | **approved=true**, same profile/credential versions and timestamps; full safe grant metadata hash unchanged |
| Final counters after the failed probe | **0 agent / 0 agent.wait / 0 completion POST / 0 catalog GET / 0 upstream Runs / 0 new execution bindings** |

Upstream history was read from OpenClaw's own SQLite through a read-only test-volume reader after the Gateway stopped, not inferred only from HTTP calls. No AiControlCenter agent or Run was created. The backend stayed local/deterministic and received no model request. The UI was verified by Angular tests/build, not browser smoke or a frontend Compose image. This is a real application-images **health** proof, not a new execution/cancellation E2E and not main-stack verification.

Earlier health harness attempts remain **BLOCKED**, not PASS: `aicc-oc-health-2fe1485251` compared seven-digit .NET timestamps with PostgreSQL microseconds as exact strings; `aicc-oc-health-0cd49a3f99` refused to create resources because the retained previous subnet overlapped; `aicc-oc-health-1c0352ec9c` used an unsupported log pattern `req connect` (both counters were 0). Only the external harness changed: database timestamp normalization plus the actually observed `hello-ok` marker with a positive, unchanged **5 → 5** count. No production assertion or timeout was weakened to achieve PASS.

All created health test stacks were stopped; volumes/networks were retained. The overlap-blocked attempt created no Compose stack. Main stack, real credentials and volumes were not touched. Evidence JSON, synthetic settings, keys and absolute local paths remain outside Git. No staging, commit or push. Cancellation remains outside this task; **Stage 5.1 partially completed**.

### Files changed for this task

- Application: `AgentRuntimeConnectionService.cs`, `AgentRuntimeModels.cs`, new `OpenClawGatewayHealth.cs`.
- Domain/persistence: `AgentRuntimeConnection.cs`, `AgentRuntimeConnectionConfiguration.cs`, `20261207001729_AddOpenClawGatewayHealthBinding.cs`, its Designer and `IntegrationsDbContextModelSnapshot.cs`.
- Infrastructure: `DependencyInjection.cs`, `ControlledOpenClawAgentRuntimeAdapter.cs`, new `Runtimes/OpenClaw/OpenClawGatewayHealth.cs`.
- Frontend: `runtime.models.ts`, `runtime-connections.component.ts`, `.html`, `.spec.ts`.
- Tests: `OpenClawControlledStartTests.cs`, `OpenClawExecutionControlTests.cs`; old-schema fixture arrangement only in `OpenClawOnboardingTests.cs`/`OpenClawFoundationTests.cs`; expected migration history only in `N8nGatewayWorkerE2eTests.cs`.
- Documentation: this report and `docs/architecture/agent-runtime-adapters.md`.

## P2 CLOSED / PASS — explicit preflight evidence and fresh OpenClaw Compose E2E — 2026-12-07

Baseline: `feature/stage-5.1-runtime-adapters`, HEAD `4fac7118b11a93de39fe83985c2402541207ac46`, **0 staged / 35 modified / 6 untracked**. SHA-256 was captured for all 41 existing candidate files. Before this report update they were all unchanged: the fix adds changes only in three previously clean Orchestrator files and one new regression file. The preceding **FAILED** Compose record below is preserved as historical evidence; it is not relabeled PASS. **Stage 5.1 partially completed.**

### Narrow fix and RED → GREEN

The real Worker already reports `Failed / NotStarted / runtime_preflight_failed` on a pre-dispatch FailedPrecondition/InvalidArgument/NotFound RPC rejection. The missing transition was in Orchestrator reporting after its earlier DispatchStarted checkpoint.

- `RunProgressGrpcService` now requires a defined, canonical named dispatch-state string. Omitted/empty values, numeric `0`/unknown defaults and noncanonical text are rejected with InvalidArgument without mutation. The internal command carries `HasExplicitDispatchEvidence`; its default is false, so an application enum's zero/default value is not confirmation.
- `ReportAsync` considers a pre-dispatch rejection only for **explicit Failed + NotStarted evidence**, not an error-code string. `ExternalExecution.TryRejectBeforeDispatch` allows it only from Requested/Dispatching, without an upstream ID or submitted timestamp and without accepted/unknown dispatch evidence. It retains the supplied safe failure code, records Failed/NotStarted and leaves the upstream ID/result absent.
- Accepted/running history, a contradictory supplied upstream ID and OutcomeUnknown cannot be downgraded by a late NotStarted report. Existing terminal guards remain; repetitions or late reports do not change result, upstream ID, version or timestamps. Ownership/message identity and the existing transaction/row-lock boundary remain unchanged. No schema, approval, WSS, Worker retry/recovery or public execution-contract change was needed.

`ExternalExecutionPreflightReportingTests.WorkerPreflightRejectionPersistsFailedNotStartedWithoutUpstream` uses the **real Worker consumer, authenticated HTTP/2 reporting service and isolated PostgreSQL**. Only the runtime's preflight rejection is synthetic; no model is called. It verifies the same registered execution, safe error, no upstream ID, Failed Run/Step and completion timestamps.

- **RED before the production fix:** **0 passed / 3 failed / 0 skipped** for OpenClaw, Hermes and n8n. Every failure was exactly **Expected NotStarted / Actual DispatchStarted**. Container startup/migrations and the reporting requests succeeded; this was not an infrastructure failure.
- **GREEN after the fix:** the new suite passed **21/21, skipped 0**. It covers the three Worker paths, explicit evidence with different safe codes, an application default enum with a matching error string, omitted/default/noncanonical wire values, accepted/running state, all five terminal outcomes, a persisted nonterminal OutcomeUnknown boundary, contradictory upstream identity, wrong message identity, and exact snapshot preservation on replay.
- Fresh extended integration filter (`ExternalExecutionPreflightReportingTests`, `ExternalExecutionApplicationServiceTests`, `WorkerConsumerTests`, `WorkerRabbitMqTransportTests`, `N8nCallbackSafetyTests`, `HermesExecutionControlTests`): **53/53 passed, skipped 0**. This includes the 21 cases, not 53 additional cases. Fresh Orchestrator unit suite: **30/30 passed, skipped 0**. These are **83 distinct selected tests**; older 36/426 results are not counted as new runs.
- Fresh Release solution build: **0 warnings / 0 errors**. Orchestrator EF pending-model check: **no changes since the last migration**, using a synthetic nonconnecting design-time configuration. No migration was added for this fix. Whitespace formatting was scoped to the four changed C# files only.

Commands: `rtk dotnet test tests/Integration/AiControlCenter.Services.IntegrationTests/AiControlCenter.Services.IntegrationTests.csproj --configuration Release --no-restore --disable-build-servers --filter 'FullyQualifiedName~ExternalExecutionPreflightReportingTests.WorkerPreflightRejectionPersistsFailedNotStartedWithoutUpstream' --logger 'console;verbosity=minimal' --verbosity quiet` for RED; class filter `FullyQualifiedName~ExternalExecutionPreflightReportingTests` for GREEN; the six-class filter above with `--configuration Release --no-build` for the extended pass. Orchestrator unit project was run in Release; `rtk dotnet build AiControlCenter.sln --configuration Release --no-restore --disable-build-servers --verbosity quiet` verified the solution.

### Fresh real application-images Compose PASS

Project **`aicc-oc-start-03a48cc86c`** used newly built/tagged application images from this uncommitted candidate, fresh synthetic PostgreSQL/RabbitMQ/volumes/keys, and an isolated internal network (`10.251.224.0/24`, checked with zero overlaps). No main .env or credentials were loaded. All six application containers' image IDs matched their freshly built tags:

| Application | Built and running image ID |
| --- | --- |
| Identity | `sha256:088b45007afcc74f674506c86e30b335528d72b914a0ee648053f741cebeea1e` |
| ControlPlane | `sha256:555d58566a348f425b3479d6f3d1b9f483e182ed506bca35c299096abd7bc623` |
| Orchestrator | `sha256:616d078365ed23c3e102b9fdec9afb96e2ec54f3faf258f6d1040ffa3e42f8f6` |
| Integrations | `sha256:e654997af1aa54a661e11cbbf37d360052ddc71c08bc2e24f5e4809ca3d2816f` |
| Worker | `sha256:34b7c4bc568b8e719a041f8ed952ae93bc97a3ee3ab1b9cef7ab0ab402a417c7` |
| API Gateway | `sha256:d4886b826ef2db5b4fd93e61a730f64c3e8eeb5b2a6a47cd09e0b924d6c11f62` |

All **10 runtime services were healthy**; four migration jobs and two initialization jobs exited **0**. The authenticated negative gRPC probe also exited 0. The normal migrators populated fresh-schema EF history through ControlPlane `20261206151306_AddAgentSystemInstructionMode`, Orchestrator `20261206151312_AddRunSystemInstructionMode`, Integrations `20261202230806_AddOpenClawExecutionGrants` and Identity `20260823114857_AddRefreshSessions`. This is fresh-schema deployment, not another upgrade test.

The external runtime was real official OpenClaw **2026.11.3**, revision `847611dcaa3bf0e2783335f961dd1fd0580e4d9f`, pinned digest `sha256:e73f689d663567f0fe3c5a85c54beb3e102dc21f0814bf375e9039ee2d2df51b`. Official pairing outside the application supplied only protocol-v4 operator.read/write device credentials to the application's normal import API. Native WSS used the configured certificate pin. The prepared agent had only a local fixed-response backend, tools denied and no fallback/external routes. The execution option was enabled only in this test project. Real JWT login/password-change and owner Admin approval were used through the normal API Gateway; no test-only selection/Start bridge, authorization substitution, direct database grant/status write, Kestrel application test host or alternative execution transport was used.

| Phase | New measured result |
| --- | --- |
| Before grant | Agent creation **400 / RuntimeConnectionUnavailable**; authenticated direct Start **FailedPrecondition / openclaw_approval_required**; OpenClaw storage **0** Runs even after that direct call; **0** Integrations bindings. |
| Approval and one positive Run | Normal Admin approval **200**, validation **200**, agent creation **201**, Run creation **202**. A deterministic held-backend barrier observed Run/Step **Running** and a persisted Accepted binding before releasing the response. |
| Successful terminal outcome | Run **48c35f15-41d8-45f2-a0b4-c456bb1ddc98**; ExternalExecution/local binding **d7dfdda3-91e6-fc55-98a0-6179600a4afb**; upstream ID **48c35f1541d845f2a0b4c456bb1ddc98:runtime:1**. Run, Step and ExternalExecution **Succeeded**, binding Terminal, matching persisted result **OPENCLAW_LOCAL_BACKEND_OK**. Exactly **1 binding / 1 upstream Run**. |
| After revoke | Normal Admin revoke **200**. The saved-agent attempt created local Run **fdb33cba-a529-4cdd-9357-630968af987a** with HTTP **202**, then Run/Step became **Failed** with completion timestamp. Negative ExternalExecution **378285c5-5742-da57-88da-c715294af689** persisted **Failed / runtime_preflight_failed / NotStarted**, upstream ID **NULL**. This is an asynchronous preflight rejection, not a 4xx rejection of local Run creation. |
| Final counts read AFTER revoke/negative completion | OpenClaw's own storage: **1** upstream Run, same ID — **0 → 1 → 1**; Integrations: **1** binding. Payload-free inbound WSS request metadata: **1 agent request**. The local backend status endpoint was queried again and returned **1 completion POST**. These are fresh final samples, not previous-run counters. |
| Terminal history | Successful Run, ExternalExecution and binding snapshots (including result, IDs, revision/timestamps) hashed identically before and after revoke. |

The actual backend request also passed all boolean role assertions: prepared base instructions and additional instructions were in the system part; user input stayed in the user part; neither leaked into the opposite role. The backend required zero tools for its successful fixed reply. No raw prompt is reproduced. This complete test ran **without a harness pause, container/backend restart, second positive Run, repeated Start or Resume** between the three phases. The NotStarted assertion is unchanged from the failed run; only the external evidence-reader SQL alias was corrected so jsonb is read accurately.

After all final samples the owned project was stopped; volumes/networks were retained. No main stack, real credentials or provider API was touched. This proves the selected controlled Start/revoke path with a fixed-response backend, **not** a real LLM, stop support, exactly-once execution or recovery after OpenClaw Gateway restart. The previous failed project/Run is not resumed or rewritten.

### Files changed only in this corrective pass

1. `src/Services/Orchestrator/AiControlCenter.Orchestrator.Api/Grpc/RunProgressGrpcService.cs` — canonical evidence validation and presence propagation.
2. `src/Services/Orchestrator/AiControlCenter.Orchestrator.Application/ExternalExecutionApplicationService.cs` — explicit evidence and guarded preflight-failure reporting.
3. `src/Services/Orchestrator/AiControlCenter.Orchestrator.Domain/ExternalExecution.cs` — narrow no-send rejection transition that cannot undo stronger/terminal history.
4. `tests/Integration/AiControlCenter.Services.IntegrationTests/ExternalExecutionPreflightReportingTests.cs` — 21 real PostgreSQL/HTTP2/Worker and boundary regressions.
5. This acceptance report — new RED/GREEN and complete fresh Compose evidence; previous FAILED record retained.

No migration, approval/WSS/retry/recovery implementation, n8n/Hermes adapter, UI or deployment file was changed by this fix. Final `git diff --check` passed. Scans of all **45 candidate files** found **0** high-signal secret matches, conflict markers, build-artifact paths or trailing-whitespace matches. The other **40 pre-existing files** still matched their starting SHA-256 values; only this report changed among the original 41 files. Final Git state: unchanged branch/HEAD, **0 staged / 38 modified / 7 untracked**. No staging, commit or push performed.

## FOLLOW-UP — PostgreSQL PASS; controlled OpenClaw Compose assertion FAILED — 2026-12-06

Baseline matched exactly: branch `feature/stage-5.1-runtime-adapters`, HEAD `4fac7118b11a93de39fe83985c2402541207ac46`, **0 staged / 35 modified / 6 untracked**. SHA-256 was captured for all 41 candidate files. After the executions and before this documentation update, **all 41 hashes still matched**. Implementation and assertions were not changed in this pass; only this report is updated. **Stage 5.1 partially completed.** The earlier Docker-unavailable report below remains historical, not the current engine result.

### Fresh engine and PostgreSQL verification

- `rtk docker version` reported **Client 29.7.2 / Server 29.7.2**, exit 0; `rtk docker info` reported **OSType=linux**, exit 0. No Docker/WSL reset or global cleanup was performed.
- Fresh command: `rtk dotnet test tests/Integration/AiControlCenter.Services.IntegrationTests/AiControlCenter.Services.IntegrationTests.csproj --configuration Release --no-restore --disable-build-servers --filter 'FullyQualifiedName~OpenClawExecutionControlTests' --logger 'console;verbosity=minimal' --verbosity quiet`.
- **36 passed / 0 failed / 0 skipped**, duration **2 m 12 s**. Testcontainers/PostgreSQL initialization succeeded. There were **0 container-start failures** in this suite and **0 assertion failures**. This is a new result, unlike the earlier failed 32-case initialization attempt or the historical 426 local tests. The 426 tests were not rerun here.

### Real Compose deployment, not Kestrel/Testcontainers application hosts

Primary evidence project: **`aicc-oc-start-e4731dfb1e`**. Six application images were built using the repository Dockerfiles from the **uncommitted candidate on baseline 4fac711**, with separate project-local tags. Running container image IDs were checked against the build outputs, including after the evidence-reader pause:

| Application service | Built and running image ID |
| --- | --- |
| Identity | `sha256:2f128dd3e1714bc6541d95ca9f56278bb96b1cb46d229d0124f2fd2fcc94bb04` |
| ControlPlane | `sha256:142cc1170a6d8019eed07bcc85ca6fe51020bd7618027175a4c951c89e947f8f` |
| Orchestrator | `sha256:8fc79fe38ab2efd5b99618b6feb32824b66a7dbf8f44e81577539a63436123ce` |
| Integrations | `sha256:a769005d1dcc9c6af5d08add68d4685dc6f7bd472910c31221e436f4524a0e55` |
| Worker | `sha256:581a81a5fe9eb84865fb094167a05d2869e9cfa1ddf56273d72f27cd5a039b24` |
| API Gateway | `sha256:0145aefbb100cd46a9fb5b133c0ed735fa332047c5ba2c5bbf8144d8883c8841` |

All **10 runtime services** were healthy: these six applications, PostgreSQL, RabbitMQ, OpenClaw and the local backend. Four normal migration jobs and two initialization jobs exited **0**; the authenticated negative gRPC client job also exited **0**. The pairing helper was running with its inherited server healthcheck disabled because it is an idle client, not a Gateway server.

Normal migrators applied the schemas on a **new synthetic test database**, confirmed by each schema's `__EFMigrationsHistory`. Latest entries: Identity `20260823114857_AddRefreshSessions`; ControlPlane **20261206151306_AddAgentSystemInstructionMode**; Orchestrator **20261206151312_AddRunSystemInstructionMode**; Integrations **20261202230806_AddOpenClawExecutionGrants**. This is fresh-schema deployment evidence, **not** a new upgrade test.

OpenClaw was the official **2026.11.3**, revision `847611dcaa3bf0e2783335f961dd1fd0580e4d9f`, pinned image `ghcr.io/openclaw/openclaw@sha256:e73f689d663567f0fe3c5a85c54beb3e102dc21f0814bf375e9039ee2d2df51b`. Official out-of-application pairing supplied protocol **v4**, `operator.read` and `operator.write` device credentials; the application imported them through its normal authenticated API and used native certificate-pinned WSS. No bootstrap/Admin credential was supplied to the execution transport. The prepared `main` agent used only the local fixed-response backend, tools denied and fallbacks empty. A project-local internal network and separate volumes/keys were used; the main .env, data and credentials were not loaded. The opt-in setting was enabled only in isolated test configurations, not in the main stack. No selection/Start interceptor, test-host gate override, alternate application transport or direct database grant/status mutation was used.

### Actual execution evidence

| Phase | Observed result |
| --- | --- |
| No grant | Agent creation through the normal Gateway returned **400 / RuntimeConnectionUnavailable**. Authenticated direct gRPC Start returned **FailedPrecondition / openclaw_approval_required**. OpenClaw storage showed **0** upstream Runs, including after the direct Start; Integrations bindings were empty. |
| Admin approval | Normal owner Admin PUT returned **200**, followed by normal connection validation **200**, agent creation **201**, and Run creation **202**. The held backend barrier confirmed Run/Step were not prematurely successful; Accepted binding existed before release. |
| Successful execution | Run **f65cc276-c27b-44a6-a62d-315ddfcb5c09**, ExternalExecution/local binding **d0d653ff-5444-2453-b419-dfdcfe1dfb26**, upstream ID **f65cc276c27b44a6a62d315ddfcb5c09:runtime:1**. Run, Step and ExternalExecution were **Succeeded**, binding Terminal. Persisted binding result, external result and Run result matched **OPENCLAW_LOCAL_BACKEND_OK**. OpenClaw storage showed exactly **1** upstream Run. |
| Actual model request | Backend counter recorded **1 completion POST**, with **0 tools**. Boolean assertions confirmed prepared base rules and additional instructions in the system part, user input in the user part, and no role mixing. Raw prompts were not copied to this report. |
| After revoke | Normal Admin revoke returned **200 / approved=false**. A new attempt through the already saved agent returned local Run-creation **202**, then Run **2013d17b-f9b3-4376-a3fc-ec5b194a71fc** and its Step became **Failed**. The negative ExternalExecution was **Failed / runtime_preflight_failed**, with **no upstream ID**. It was not an HTTP rejection of Run creation. |
| Post-revoke independent reads | Integrations still contained **1 binding**, belonging to the successful execution. Read-only inspection of OpenClaw's own SQLite storage showed **1** upstream Run with the same ID: **0 → 1 → 1**. Payload-free inbound WebSocket RPC metadata across the project showed exactly **1 agent request**. |

### Assertion failure — no overall Compose PASS

The negative Run's persisted dispatch evidence was **DispatchStarted**, not the proven **NotStarted** sent by Worker. A read-only PostgreSQL query confirmed `status=Failed`, `dispatch_state=DispatchStarted`, `external_execution_id=NULL`, `safe_error_code=runtime_preflight_failed`. The E2E assertion `revoked_run_not_preflight_rejection` failed on that mismatch. **It was not weakened and production code was not fixed in this pass.** Functional gating/counter observations above are real, but this run is **FAILED**, not an unconditional Compose PASS.

**P2 — dispatch diagnostics lose a proven preflight rejection:** Worker marks DispatchStarted before the RPC (`AiAgentRunConsumer.cs:387`) and reports Failed/NotStarted for FailedPrecondition (`:416`). `ExternalExecutionApplicationService.ReportAsync` (`:170-183`) handles DispatchStarted and TransportAccepted but does not apply NotStarted; Domain `ExternalExecution.ApplyStatus` changes terminal status without updating dispatch evidence. The result falsely suggests dispatch began despite the safe rejection. This is the existing shared Orchestrator lifecycle, not a changed implementation file in this follow-up. In this observation the Run was terminal Failed, not Ambiguous, and no repeated agent/new upstream Run occurred. Recommended separate correction: explicitly preserve a **proven pre-dispatch rejection** under the existing ownership/row-lock rules, without downgrading actual TransportAccepted/OutcomeUnknown evidence; add a Gateway/Worker regression asserting terminal Failed + accurate NotStarted evidence and zero extra binding/agent calls.

The assertion stopped the continuation before its final direct backend-counter sample and full before/after terminal-history hash assertion. Consequently the recorded **1 completion POST** is the successful execution's measured value, not a freshly sampled post-revoke counter. The independent upstream/agent/binding counts above were read after the failure; no broader assertion coverage is inferred from them.

### Harness interruptions and limits (not hidden as PASS)

- `aicc-oc-start-03b5e0584c`: the idle pairing client inherited the official image's server healthcheck. Startup verification failed before any Run; the temporary harness healthcheck was corrected outside the repository.
- `aicc-oc-start-8cb4920934`: pairing succeeded, but host-published HTTP on the internal-only network returned **ECONNREFUSED**, while the same Gateway health request from the client container returned **200**. Subsequent normal JWT/API and direct gRPC clients ran inside that isolated network; authorization was not replaced.
- `aicc-oc-start-e6cda7929e`: earlier synthetic Run **9dbbcb73-30cd-4752-90f9-a811ff606200** reached the result-reading phase, but a temporary JSON/jsonb evidence-reader error prevented complete acceptance. It is **not counted as a PASS**, was stopped, and was never resumed or started again. Its counters are not substituted for the primary project's measurements.
- `aicc-oc-start-af5dc03dde`: no application containers or Run started; Docker returned **all predefined address pools have been fully subnetted**. Existing networks were not deleted. The primary project instead used explicit private test-only subnet `10.251.223.0/24`, checked against all 32 existing Docker networks with **0 overlaps**. Global pools/WSL were not reset.
- In the primary project the temporary SQL reader used an unquoted camel-case alias, which PostgreSQL lowercased. After the successful Run had already completed, this produced a harness error and stop. Read-only result verification and the revoke scenario were continued in **the same project, with the same volumes, images, binding and Run**, using the corrected reader only. No second positive Run, Start or HTTP Resume was sent for that execution. The local backend restarted empty; its initial continuation counter was **0**, while **1** completion had been recorded before the pause. This is transparently a split verification, not an uninterrupted single-process counter measurement. It is **not** evidence of nonterminal recovery after OpenClaw Gateway restart.

All created test projects/containers were stopped after inspection; volumes and networks were retained. No primary stack, provider credentials or database was changed. No external model API, real LLM, stop operation or recovery-after-OpenClaw-Gateway-restart support is claimed. Temporary Compose/client/evidence files stayed outside the repository; no full JSON report, absolute profile paths, key, token, signature or raw CLI/model payload was added. Only this acceptance report changed during this follow-up. No staging, commit or push performed.

## IMPLEMENTED / COMPOSE BLOCKED — controlled OpenClaw Start — 2026-12-06

Baseline confirmed: `feature/stage-5.1-runtime-adapters`, HEAD `4fac7118b11a93de39fe83985c2402541207ac46`, clean working tree. **Stage 5.1 partially completed.** This entry supersedes the earlier approval-only statements for the explicitly enabled path, not their historical test results. Default-off remains Unsupported; no main-stack activation occurred.

### Implementation and safety boundary

- New server option `AgentRuntimes:OpenClawExecution:Enabled=false` (`AgentRuntimes__OpenClawExecution__Enabled`) is independent of administrative consent. Selection requires the flag, the owned connection's current grant/profile/confirmed credential version and a validated local admission status. Global `VerifiedContract` stays false. Enabled capabilities are Experimental; health is local administrative readiness, not upstream agent/model/tools attestation.
- `ControlledOpenClawAgentRuntimeAdapter` routes only explicitly supported requests to the existing protocol-v4 WSS runtime. New Start rechecks consent under the connection-row `FOR NO KEY UPDATE` and credential-row `FOR SHARE`, then inserts the unique durable execution binding and commits **before any WSS**. Lock timeout remains 3 seconds and the independent DB deadline 5 seconds; no transport is held under the DB lock. Missing/stale/foreign consent or credentials deny Start without WSS or a new binding. Unknown storage/commit outcomes fail closed, not as permission to retry.
- The admission commit is the revoke race boundary. A revoke committed first blocks queued/new not-yet-admitted work. An admission committed first may still send after revoke returns; revoke does not cancel that accepted admission, revoke the device token or change history. Recovery of Accepted/Terminal bindings uses the existing storage-only `ReadPersistedExecution` and correlated observation, without another agent. Observation still requires valid scoped credentials/TLS. Unknown outcomes retain the existing ambiguity protection; no fallback/Resume or new retry policy is added.
- `systemInstructionMode` is explicit in agent definition, catalog, immutable Run snapshot, RabbitMQ job and internal gRPC request. Only `AdditionalSystemInstructions` maps the separately persisted instruction text to `agent.extraSystemPrompt`; user input remains `agent.message`. None/omitted mode accepts no instruction text. Existing SystemPrompt does not grant additive consent. Unknown/replacement modes, nonempty model routes/tools and multiple attempts are rejected before dispatch. Prepared `agentId` and session namespace come only from the approved profile. Raw instructions are not added to the binding or diagnostics.
- New nullable migrations: ControlPlane `20261206151306_AddAgentSystemInstructionMode`, Orchestrator `20261206151312_AddRunSystemInstructionMode`. Neither backfills consent nor changes Integrations schema/grants. Database application/upgrade was **not** verified in this pass because Docker is unavailable; the migrations were scaffolded and their models checked only.

### Fresh local results (not prior Compose/PoC evidence)

| Check | New result |
| --- | --- |
| Integrations unit suite, including OpenClaw foundation/recovery/deadline and n8n/Hermes adapter regressions | **349/349 passed, skipped 0** |
| ControlPlane unit suite, including 10 explicit mode/override cases | **41/41 passed, skipped 0** |
| Orchestrator unit suite, including immutable instruction-consent snapshot | **30/30 passed, skipped 0** |
| Architecture suite | **3/3 passed, skipped 0** |
| `OpenClawRecoveryWssFixtureTests` (synthetic TLS/WSS double, not real OpenClaw) | **3/3 passed, skipped 0** |
| Release solution build | **0 warnings / 0 errors** |
| EF pending-model checks: ControlPlane, Orchestrator, Integrations | **No pending model changes**, using Infrastructure design-time factories and synthetic nonconnecting configuration |
| Candidate hygiene (41 tracked/untracked files) | `git diff --check` passed; high-signal secret, conflict-marker, build-artifact-path and trailing-whitespace scans found **0** matches |

`OpenClawControlledStartTests` adds **19** unit cases: flag+grant capabilities, default-off and unsupported overrides before admission, revoke-before-claim, explicit profile agent/instruction mapping, ambiguous persistence failure, storage uncertainty, lost caller reply after persisted Accepted, changed profile and deadline expiring during WSS preparation. These use deterministic in-memory doubles. The lost-reply test discards the caller result after persistence; it is **not** a new HTTP/2 fault or Worker/RabbitMQ E2E proof.

The PostgreSQL approval suite now contains **36** cases, including default-off/missing grant, foreign/stale consent, unsupported overrides, a queued-work barrier released only after committed revoke, and accepted-run observation after revoke. An earlier invocation of the then-32-case suite produced **0 passed / 32 failed at Testcontainers initialization** (`DockerUnavailableException` / named-pipe connection failure), before assertions or migrations. The four subsequently added isolation/staleness cases compile but have not executed. These are **BLOCKED**, not GREEN/functional RED. PostgreSQL Worker recovery, real transport and n8n/Hermes integration regressions were not newly executed for the same reason.

Initial unit execution had two incorrect new assertions about the old default-off Experimental capability; only the assertions were corrected, preserving default-off behavior. Initial WSS-fixture attempts failed at host setup because application Kestrel endpoints were inherited, followed by an empty-provider setup failure. The fixture now clears ambient configuration and adds an isolated in-memory source; its final three tests passed on one dynamically assigned loopback TLS endpoint. None of those setup failures is counted as a successful runtime/Compose proof.

Commands: `rtk dotnet test` for the three named unit projects and architecture project, `--configuration Release --no-build --logger 'console;verbosity=minimal' --verbosity quiet`; integration filter `FullyQualifiedName~OpenClawRecoveryWssFixtureTests`. The blocked PostgreSQL run used `FullyQualifiedName~OpenClawExecutionControlTests`. Release: `rtk dotnet build AiControlCenter.sln --configuration Release --no-restore --disable-build-servers --verbosity quiet`. Model checks: `rtk dotnet ef migrations has-pending-model-changes` for each Infrastructure project/context, with that same Infrastructure startup project, `--configuration Release --no-build`. Scoped C# whitespace formatting was applied only to this candidate.

### Real application-images Compose acceptance: BLOCKED

Docker context is `desktop-linux`; the Linux engine named pipe `dockerDesktopLinuxEngine` is absent. Both the server-version check and an explicit Integrations Dockerfile image build failed before an image could be produced. Docker Desktop/daemon was **not** restarted, to avoid affecting the main stack. No isolated Compose project, new volumes, application containers, migrations or live Runs were created. Therefore there are **no new image IDs, Run/ExternalExecution/upstream IDs, real agent/completion counts or 0 → 1 → 1 evidence** for this controlled path. Earlier non-loopback/transport PoCs and the historical test-only selection/Start bridge do not satisfy this acceptance criterion.

Required next verification, still open: isolated application images + pinned real OpenClaw 2026.11.3 + WSS paired device + local fixed-response backend, using normal API authorization and Admin approval only, with no bridge; prove no-grant direct Start refusal, one successful Gateway → Worker → Integrations Run with matching persisted upstream ID and one agent/completion, then revoke with a saved-agent attempt leaving the upstream count at one. Also execute the new PostgreSQL lock/revoke and recovery regressions when the engine is available. No external model calls were made. Stop, real LLM, recovery after OpenClaw Gateway restart and exactly-once execution are **not claimed**.

### Candidate files by responsibility

- Shared contracts: `AgentRunContracts.cs`, `agent_execution.proto`; Worker: `AiAgentRunConsumer.cs`.
- ControlPlane: `AgentDefinitionRequests.cs`, `AgentCatalogGrpcService.cs`, Application `Abstractions.cs`, `AgentDefinitionApplicationService.cs`, `AgentDefinitionModels.cs`, `AgentDefinitionValidators.cs`, Domain `AgentDefinition.cs`, persistence `AgentDefinitionConfiguration.cs`/`AgentDefinitionRepository.cs`, the new migration/Designer and `ControlPlaneDbContextModelSnapshot.cs`.
- Orchestrator: `AgentCatalogClient.cs`, `AgentRunTransport.cs`, Domain `AgentRun.cs`, `AgentRunConfiguration.cs`, the new migration/Designer and `OrchestratorDbContextModelSnapshot.cs`.
- Integrations: `AgentRuntimeExecutionGrpcService.cs`, `appsettings.json`, `AgentRuntimeConnectionService.cs`, `AgentRuntimeModels.cs`, `DependencyInjection.cs`, new `ControlledOpenClawAgentRuntimeAdapter.cs`, `OpenClawInternalRuntime.cs`, `OpenClawStateStore.cs`, `OpenClawSystemInstructions.cs`, `PostgresOpenClawExecutionControl.cs`.
- Tests: `OpenClawExecutionControlTests.cs`, `OpenClawGatewayWorkerRecoveryE2eTests.cs` (explicit fixture mode only, bridge retained solely in that historical default-off regression), `OpenClawRecoveryWssFixture.cs` (isolated configuration), new `OpenClawControlledStartTests.cs`, `AiAgentDefinitionTests.cs`, `AgentRunTests.cs`.
- Documentation: this report, `docs/architecture/agent-runtime-adapters.md`, `src/Services/Integrations/README.md`. n8n/Hermes production implementations, Compose deployment, credentials and volumes are unchanged. No staging/commit/push performed.

## P2 CLOSED — OpenClaw requires explicit enabled, HTTP RED→GREEN — 2026-12-03

Follow-up to the Admin grant review at HEAD `7425928bc172fc917f5c4b08c0e9471c33dd8faf`, starting with `0 staged / 6 modified / 7 untracked`. The existing candidate is preserved. Only `SetOpenClawExecutionPermissionRequest.Enabled` gains `[property: JsonRequired]`; its `JsonUnmappedMemberHandling.Disallow` is retained. No global JSON options, authorization, schema, grant/dispatch implementation or other runtime changes are made.

`MissingEnabledIsRejectedOverHttpWithoutRevokingCurrentGrant` uses the normal integration `WebApplicationFactory`, real JWT Admin-owner authorization, the production endpoint/service and isolated PostgreSQL. It first approves via HTTP, reads the stored metadata, sends `{}` with JSON content type to the same PUT, then reads it again via GET. This is an HTTP proof, not only DTO deserialization; the factory completed normally.

- **RED, old DTO:** **1/1 failed as expected** at the state assertion: `HTTP=200; approved True->False; ApprovedAt unchanged=True; RevokedAt unchanged=False`. The following GET proved that the unintended revoke was persisted, so the request reached the intended endpoint. No factory failure is counted as RED evidence.
- **GREEN, local JsonRequired:** missing `enabled` returns **400**; GET returns **200**, the same grant remains **Approved=true**, and the complete metadata record (including both pinned versions, ApprovedAt and null RevokedAt) is unchanged.
- Fresh targeted HTTP/closed-Start tests: **2/2 passed, skipped 0**. The existing `AdminApiUsesServerVersionsAndDoesNotExposeSecretsOrEnableProductionStart` also confirms explicit `true` approval **200**, explicit `false` revoke **200**, and unknown version fields **400**. With a valid grant, OpenClaw remains Unsupported, selection refuses, authenticated gRPC Start returns FailedPrecondition and adds **0 WSS / 0 agent / 0 agent.wait / 0 execution bindings**.
- Fresh complete OpenClaw approval suite: **23/23 passed, skipped 0**, in Release configuration. The earlier 22-case foundation results below are historical, not this follow-up's new count. No main stack, external model API, real OpenClaw execution or production dispatch is used. **Stage 5.1 partially completed.**

Files changed in this P2 follow-up only: `src/Services/Integrations/AiControlCenter.Integrations.Api/AgentRuntimeConnectionEndpoints.cs`, `tests/Integration/AiControlCenter.Services.IntegrationTests/OpenClawExecutionControlTests.cs`, and this acceptance report. Commands: `rtk dotnet test tests/Integration/AiControlCenter.Services.IntegrationTests/AiControlCenter.Services.IntegrationTests.csproj --configuration Release --no-restore --disable-build-servers --filter 'FullyQualifiedName~MissingEnabledIsRejectedOverHttpWithoutRevokingCurrentGrant|FullyQualifiedName~AdminApiUsesServerVersionsAndDoesNotExposeSecretsOrEnableProductionStart' --logger 'console;verbosity=minimal' --verbosity quiet`; full filter `FullyQualifiedName~OpenClawExecutionControlTests` with `--configuration Release --no-build`; `rtk git diff --check`.

## PASS — OpenClaw Admin grant foundation, production dispatch disabled — 2026-12-03

Baseline: `feature/stage-5.1-runtime-adapters`, HEAD `7425928bc172fc917f5c4b08c0e9471c33dd8faf`, clean tree. **Stage 5.1 partially completed.** This change adds only administrative approval storage/check/revocation. OpenClaw remains **Unsupported / VerifiedContract=false / SupportsStart=false / ControlledExecutionEnabled=false**, including with a current grant. No selection bridge, execution adapter, UI, pairing, stop or Resume was added.

### Contract, binding and concurrency

- Authenticated owner-scoped `GET /api/integrations/v1/agent-runtimes/{id}/openclaw-execution` reads safe approval metadata. `PUT` accepts only `{"enabled":true}` or `{"enabled":false}` and requires **AdminOnly + PasswordChanged**. Developer management of profiles/imports is unchanged; Developer approval/revoke returns **403**, a foreign Admin returns **404**. Unknown version fields in the request are rejected with **400**; the server reads the versions from storage, not the body.
- Separate `openclaw_execution_grants` rows bind owner + connection to the current monotonic profile revision/configuration hash and latest confirmed, decryptable, non-revoked device-token-only credential version. The profile covers endpoint/TLS, protocol v4, prepared agentId and explicit AdditionalSystemInstructions. Grant rows contain only identities, versions, configuration hash and timestamps; no private key, token, protected material or prompt. This is administrative consent, not a live runtime, upstream-agent/model/tools or execution-contract attestation.
- Grant read/change uses the same connection-row **FOR NO KEY UPDATE** as profile update/import. Confirmed credential reads additionally hold **FOR SHARE**, serializing with credential-row revocation. PostgreSQL `lock_timeout=3s` and the existing independent **5-second DB deadline** bound operations. Grant operations have no WSS/HTTP transport dependency. Committed profile/credential changes either precede approval and are re-read, or follow it and invalidate the saved binding; no stale supplied object is trusted.
- Identical profile PUT after PostgreSQL jsonb round-trip preserves the revision/grant. Material changes and credential replacement require renewed approval; A→B→A does not resurrect a previous revision. A failed import does not consume a credential version or invalidate the unchanged binding. An identical approval and repeated revoke preserve their saved timestamps.
- Missing/stale grant, revoked/unavailable credentials or unavailable storage fail closed. GET returns `approved=false` with a safe code; a grant mutation on storage failure returns typed **503 / openclaw_approval_store_unavailable**. Caller cancellation is not a permission. Revoke changes only the grant, not device-token authorization, stored credentials or execution history; existing observation/recovery is not wired to this approval.
- Integrations-only migration **20261202230806_AddOpenClawExecutionGrants** creates an empty table with a restrictive connection FK, no backfill/activation. The upgrade regression starts at **20261201224706_AddOpenClawCredentialProfileRevision** with a confirmed credential, applies the new migration and verifies history/payload preservation and default deny. Only isolated test databases were migrated.

### Fresh evidence in this pass

`OpenClawExecutionControlTests`: **22/22 passed, skipped 0** on isolated PostgreSQL. The HTTP/API cases use real JWT authorization and the production approval service, with a handshake-only double for preceding import; no real model/runtime execution is required.

- `DefaultDenyEvenHealthyAndApprovalRequiresVerifiedProfileCredentials`: Healthy does not grant approval; missing credentials cannot be approved.
- `ApiRejectsDeveloperAndForeignAdmin`: both approval and revoke return 403/404 as scoped above. `OwnerConnectionAndRuntimeIsolationAreNotReplacedByApproval` checks cross-connection/runtime and owner isolation.
- `GrantUsesPersistedVersionsSurvivesRestartAndIdenticalJsonbPut`, `ProfileChangesAndChangingBackNeverReactivateGrant` and `CredentialReplacementRequiresNewApprovalAndFailedReplacementPreservesGrant`: persisted versions/restart, identical PUT, endpoint/agent/TLS changes, A→B→A and successful/failed credential rotation.
- `ConcurrentProfileCommitWinsBeforeApprovalAndCannotApproveStaleCredentials` and `ConcurrentCredentialRevocationIsObservedBeforeApprovalCanCommit` use independent scopes/transactions and observe actual **pg_blocking_pids / Lock wait** before releasing the blocker. Approval then refuses the invalidated credential without inserting a grant. No fixed-delay ordering assumption is used. Concurrent approvals retain one grant; the lock-timeout regression confirms no overwrite of an existing grant.
- `RevokePreservesCredentialAndTerminalExecutionHistory` verifies unchanged serialized credential/terminal binding, repeated revoke, and a successful subsequent stored-credential verification. `RevokedOrUndecryptableCredentialCannotKeepOrReceiveApproval`, `MissingMigrationOrUnavailableStorageFailClosed` and the upgrade case cover fail-closed conditions.
- `AdminApiUsesServerVersionsAndDoesNotExposeSecretsOrEnableProductionStart`: Admin approval/revoke **200**; forged version fields **400**. With a current grant, the public DTO remains Unsupported with all three execution flags false, selection resolution fails, authenticated gRPC validation is unavailable, and production gRPC Start returns **FailedPrecondition**. There are **0 additional WSS connections / 0 agent / 0 agent.wait / 0 execution bindings**. No model execution path is entered. Grant CRUD itself does not handshake. This is an isolated API/gRPC component regression, **not** a real OpenClaw or Gateway/Worker execution E2E and not a new 0→1→1 proof.

Fresh focused unit/runtime regressions: **103/103**; architecture: **3/3**; Release solution build: **0 warnings / 0 errors**; Integrations EF pending-model check: **none**. The initial 18-case approval run had **5 failures** from in-memory versus PostgreSQL timestamp precision. The service now reloads the saved grant before returning; assertions were not weakened. A subsequent 21-case run passed, and the final 22-case run also includes credential-row revocation overlap. These earlier runs are not substituted for final evidence.

Final related integration regressions on the same final Release build: **72/72 passed, skipped 0** — OpenClaw onboarding/WSS foundation/Worker recovery, Hermes control and the n8n Gateway/Worker E2E suite (real isolated n8n **2.47.5**, deterministic JWT workflows without AI). Filter: `FullyQualifiedName~OpenClawOnboardingTests|FullyQualifiedName~OpenClawRecoveryWssFixtureTests|FullyQualifiedName~OpenClawFoundationTests|FullyQualifiedName~OpenClawWorkerRecoveryTests|FullyQualifiedName~HermesExecutionControlTests|FullyQualifiedName~N8nGatewayWorkerE2eTests`. Total focused integration results are **22 new + 72 related**, not a full backend suite. The n8n evidence is a regression of its existing path, not OpenClaw execution proof. Final `git diff --check` and all-candidate conflict/secret/artifact scans passed.

The earlier real onboarding E2E remains historical handshake-only evidence, not a newly repeated runtime test. The main stack, its DB/credentials/volumes were not changed. No external model API was called. n8n/Hermes production code and gates are untouched; the n8n Gateway/Worker test changes only its exact expected Integrations migration history for the new table.

Commands: Release solution `rtk dotnet build AiControlCenter.sln --configuration Release --no-restore --disable-build-servers --maxcpucount:2`; approval test filter `FullyQualifiedName~OpenClawExecutionControlTests` with `--configuration Release --no-build`; existing unit filter `FullyQualifiedName~OpenClaw|FullyQualifiedName~AgentRuntimeConnectionServiceTests|FullyQualifiedName~AgentRuntimeAdapterTests`; Integrations `rtk dotnet ef migrations has-pending-model-changes --project src/Services/Integrations/AiControlCenter.Integrations.Infrastructure --context IntegrationsDbContext --configuration Release --no-build` with a synthetic non-listening design-time connection.

### Files in this candidate

```text
docs/architecture/agent-runtime-adapters.md
docs/verification/stage-5.1-acceptance.md
src/Services/Integrations/AiControlCenter.Integrations.Api/AgentRuntimeConnectionEndpoints.cs
src/Services/Integrations/AiControlCenter.Integrations.Application/OpenClawExecutionControl.cs
src/Services/Integrations/AiControlCenter.Integrations.Domain/OpenClawExecutionGrant.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/DependencyInjection.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Persistence/OpenClawExecutionGrantConfiguration.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Persistence/Migrations/20261202230806_AddOpenClawExecutionGrants.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Persistence/Migrations/20261202230806_AddOpenClawExecutionGrants.Designer.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Persistence/Migrations/IntegrationsDbContextModelSnapshot.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Runtimes/OpenClaw/PostgresOpenClawExecutionControl.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/OpenClawExecutionControlTests.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/N8nGatewayWorkerE2eTests.cs
```

## PASS — OpenClaw profile and paired-device import, handshake only — 2026-12-02

Baseline: `feature/stage-5.1-runtime-adapters`, HEAD `c8c668e3ebe7f63f445d652644b99121f5e3b174`, clean working tree. **Stage 5.1 partially completed.** OpenClaw remains **Unsupported / VerifiedContract=false / SupportsStart=false**. No approval, UI, production selection or execution dispatch is added.

### Profile and management contract

- Owner-scoped `GET/PUT /v1/agent-runtimes/{id}/openclaw-profile`. Gateway uses its existing `/api/integrations` prefix. PUT uses the existing **AdminOrDeveloper + PasswordChanged** management policy; foreign owner/runtime is 404. GET is authenticated and owner-scoped. `Version` is the existing optimistic connection version; **ProfileRevision** is the server-controlled monotonic `ConfigurationRevision`, not a client-assigned counter.
- Profile contract `aicontrolcenter.openclaw.connection.v1`: allowlisted HTTPS Gateway endpoint (mapped to **WSS**, never ws), `protocolVersion=4`, canonical prepared `agentId`, explicit `instructionMode=AdditionalSystemInstructions`, and `tlsPolicy=SystemTrust` or `PinnedCertificate` with a 64-hex SHA-256 certificate pin. TLS hostname/date checks, normal trust validation or explicit pin, no redirects/proxy, existing connect/handshake/message bounds remain. Profile JSON is closed; model/tools settings are not accepted or attested.
- `POST /v1/agent-runtimes/{id}/openclaw-device-credentials` accepts only write-only `privateSeedBase64` (Ed25519 32-byte private seed), `deviceToken`, and the expected `profileRevision`. The same AdminOrDeveloper policy and JWT-derived owner apply. Unknown fields, including bootstrap/Admin credential fields, are not accepted. The generic connection Secret field now rejects OpenClaw imports with `openclaw_requires_paired_device_import`.
- Only an **already paired** identity/token is accepted. No pairing or credential export API exists. Import sends **auth.deviceToken**, not shared auth.token/bootstrapToken/password; it requires a signed protocol-v4 handshake with `auth.method=device-token`, role operator and exactly the requested `operator.read/write` session scopes. It never sends agent/agent.wait/model requests. Pinned [connect/auth contract](https://github.com/openclaw/openclaw/blob/847611dcaa3bf0e2783335f961dd1fd0580e4d9f/packages/gateway-protocol/src/schema/frames.ts#L77).
- Before verification, the service snapshots profile/hash and latest credential version. After successful bounded handshake it locks the owned connection row and rechecks both before INSERT. The whole verification has one **20-second** deadline (existing connect/handshake limits are not extended); DB operations/locks are independently bounded. Failed authentication, unavailable Gateway, deadline/caller cancellation or concurrent profile changes do not activate/consume a candidate version or overwrite the previous protected material. Error responses/logging expose only safe codes/metadata.
- Credentials reuse Data Protection, now additionally bound to **profile revision**, on top of runtime/owner/connection/credential version. Public DTOs contain configuration, versions, matching status and the successful-import timestamp only. They do not contain private identity, device token, protected material or raw handshake frames. `CredentialsMatchProfile` is a local binding check, not an entitlement/execution/remote-policy attestation.
- `POST /v1/agent-runtimes/{id}/openclaw-device-credentials/validate` opens a new WSS using the saved pinned version; it performs handshake/dispose only and does not rotate credentials. Profile changes invalidate the local match; reimport/reverification is explicit. Neither profile changes nor new imports rewrite old credential records/execution bindings. A→B→A does not resurrect an old revision. Legacy crypto purposes remain unchanged when ProfileRevision is null.
- New versioned profiles are explicitly rejected by the **internal** Start foundation (`openclaw_profile_dispatch_not_enabled`) as well as the unchanged unsupported public adapter. The stored agentId/mode are onboarding metadata, **not yet wired into execution**. Future admission must verify the prepared upstream agent, model/tools policy and execution mapping; a successful handshake is not that proof.

### Migration and regressions

Integrations-only migration **`20261201224706_AddOpenClawCredentialProfileRevision`** adds one nullable integer column on `openclaw_device_credentials`; no backfill, grant or automatic legacy activation. The upgrade test starts from `20261129195611_AddOpenClawInternalBindings` with a stored legacy protected credential, applies the migration and confirms unchanged payload, decryptability, null legacy revision and no pending model changes. Only isolated test PostgreSQL was migrated. The n8n E2E fixture's expected migration history was extended; n8n runtime behavior was not changed and its full E2E was not rerun in this pass.

A real RED→GREEN issue was found by the authenticated profile-PUT/import regression: jsonb changes JSON formatting, so raw-string comparison falsely bumped the revision for an identical profile (import then returned 409). SetProfile now compares typed configuration plus endpoint. `SameProfilePutAfterJsonbRoundTripPreservesRevisionAndCurrentCredential` and the API policy cases passed **4/4** after the fix. Real changes still increment the revision.

New regression coverage includes owner/connection/runtime isolation, non-manager 403 and foreign Admin 404 for profile/import, Developer owner 200, unsupported endpoints, failed credential replacement preserving the prior version, barrier-synchronized profile change during handshake, immutable terminal history, missing migration fail-closed, bounded timeout versus caller cancellation, encryption-purpose isolation and response/log redaction. WSS-double cases reject shared-token/bootstrap auth methods before any agent call.

### New real OpenClaw evidence — final snapshot

`OpenClawTransportE2eTests.PairedDeviceImportAndStoredReconnectNeverDispatchAgentOrModel` passed on project **`aicc-oc-transport-836a799bf7`**. Real OpenClaw **2026.11.3**, revision `847611dcaa3bf0e2783335f961dd1fd0580e4d9f`, official image `ghcr.io/openclaw/openclaw@sha256:e73f689d663567f0fe3c5a85c54beb3e102dc21f0814bf375e9039ee2d2df51b`. Separate native .NET probe and Gateway containers use WSS on an internal network, no host ports, synthetic keys and project-local PostgreSQL/volumes. Official pairing/approval is performed **outside the application**, using the existing fixture; the transport receives no Gateway shared/Admin token.

Connection: `0ed2d4be-df74-4580-a401-ca3cea85a5ef`; server profile revision **2**; credential version **1**. Production management implementation imported the paired material, persisted it encrypted with the revision-bound purpose and reconnected from storage via a fresh WSS. Assertions: **2 successful device-token handshakes / 0 agent / 0 agent.wait / 0 model or catalog requests / 0 local execution bindings / 0 upstream Runs**. The backend's request counter and the runtime's read-only execution audit were checked; no raw material/body was emitted as evidence. The project was stopped, its volumes preserved; main stack/DB/credentials were untouched.

This is a **management-service/transport E2E**, not a Gateway/Worker execution E2E or Compose smoke of all application images. HTTP authorization/API behavior was separately verified on the application test host with real JWT authorization/PostgreSQL and a controlled handshake double. Prepared agent existence/rules, models/tools, production dispatch, stop and Gateway-process restart recovery are not proven by onboarding. No real LLM/external model API or generation was used.

### Final new verification results

- Focused unit/runtime adapter regressions: **103/103 passed**, skipped 0 (includes 12 new profile/encryption cases).
- Focused PostgreSQL/API/TLS/legacy OpenClaw/Hermes integration regressions: **65/65 passed**, skipped 0.
- Final real handshake-only E2E above: **1/1 passed**, skipped 0. An earlier handshake-only project also passed before the jsonb correction; it is not substituted for this final-snapshot run.
- Architecture: **3/3 passed**. Release solution build: **0 warnings / 0 errors**. Integrations EF pending-model check: **none**, using a synthetic non-listening design-time connection.
- Initial integration fixtures failed on a duplicate display name and pre-jsonb versus persisted-JSON comparison; those fixtures were corrected. A parallel build attempt hit a Windows testhost DLL lock; final build/tests ran without that lock. These attempts are not counted as successful evidence.
- Commands: `rtk dotnet build AiControlCenter.sln --configuration Release --no-restore --disable-build-servers --maxcpucount:2`; unit project filter `FullyQualifiedName~OpenClaw|FullyQualifiedName~AgentRuntimeConnectionServiceTests|FullyQualifiedName~AgentRuntimeAdapterTests`; integration filter `FullyQualifiedName~OpenClawOnboardingTests|FullyQualifiedName~OpenClawRecoveryWssFixtureTests|FullyQualifiedName~OpenClawFoundationTests|FullyQualifiedName~OpenClawWorkerRecoveryTests|FullyQualifiedName~HermesExecutionControlTests`; real E2E filter `FullyQualifiedName~PairedDeviceImportAndStoredReconnectNeverDispatchAgentOrModel`; `rtk dotnet ef migrations has-pending-model-changes --project src/Services/Integrations/AiControlCenter.Integrations.Infrastructure --context IntegrationsDbContext --configuration Release --no-build`; `rtk git diff --check`.

### Files in this candidate

```text
docs/verification/stage-5.1-acceptance.md
src/Services/Integrations/AiControlCenter.Integrations.Api/AgentRuntimeConnectionEndpoints.cs
src/Services/Integrations/AiControlCenter.Integrations.Api/IntegrationsExceptionHandler.cs
src/Services/Integrations/AiControlCenter.Integrations.Application/Abstractions.cs
src/Services/Integrations/AiControlCenter.Integrations.Application/AgentRuntimeConnectionService.cs
src/Services/Integrations/AiControlCenter.Integrations.Application/OpenClawConnectionManagement.cs
src/Services/Integrations/AiControlCenter.Integrations.Domain/OpenClawDeviceCredential.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/DependencyInjection.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Persistence/Migrations/20261201224706_AddOpenClawCredentialProfileRevision.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Persistence/Migrations/20261201224706_AddOpenClawCredentialProfileRevision.Designer.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Persistence/Migrations/IntegrationsDbContextModelSnapshot.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Runtimes/OpenClaw/OpenClawConnectionManagement.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Runtimes/OpenClaw/OpenClawContracts.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Runtimes/OpenClaw/OpenClawEndpoint.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Runtimes/OpenClaw/OpenClawInternalRuntime.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Runtimes/OpenClaw/OpenClawStateStore.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Runtimes/OpenClaw/OpenClawWebSocketSession.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Security/ProviderCredentialProtector.cs
tests/Fixtures/AiControlCenter.OpenClawTransportProbe/OpenClawOnboardingProbe.cs
tests/Fixtures/AiControlCenter.OpenClawTransportProbe/Program.cs
tests/Fixtures/OpenClawTransport/setup.mjs
tests/Integration/AiControlCenter.Services.IntegrationTests/N8nGatewayWorkerE2eTests.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/OpenClawOnboardingTests.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/OpenClawRecoveryWssFixture.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/OpenClawRecoveryWssFixtureTests.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/OpenClawTransportE2eTests.cs
tests/Unit/AiControlCenter.Integrations.UnitTests/OpenClawProfileTests.cs
```

## PASS — internal OpenClaw additional system instructions — 2026-12-02

Baseline: `feature/stage-5.1-runtime-adapters`, HEAD `3885e3466deceb8438c380f5cacb9abf4e16efc7`, clean working tree. **Stage 5.1 partially completed.** This pass implements only an internal instruction contract; OpenClaw remains **Unsupported / VerifiedContract=false / SupportsStart=false** for production selection and dispatch.

### Explicit, additive contract

- Internal `OpenClawSystemInstructions` requires explicit `AdditionalSystemInstructions` mode and a nonblank, bounded text. It sends that text as `agent.extraSystemPrompt`; user input remains `agent.message`. This supplements the prepared agent's system rules; it does not replace them.
- An existing non-null `AgentRuntimeStartRequest.SystemPrompt` is **not** consent to additive semantics: `openclaw_system_prompt_semantics_required`. Replacement and unknown modes return `openclaw_instruction_mode_unsupported`; invalid/missing/oversized additional text returns `openclaw_additional_instructions_invalid`. These failures are `Failed / NotStarted`, before binding lookup, WSS or `agent`.
- `None` preserves the prior wire parameters and exact legacy request hash. Additional mode and text affect only the SHA-256 request binding: changed instructions or removal of the mode conflict on redelivery without another `agent`. PostgreSQL tests cover Accepted, Terminal and OutcomeUnknown across new service instances. Binding/history remain unchanged and contain no request text; diagnostic `ToString()` suppresses instruction text. Parameterized test names use case IDs, not text.
- No `provider/model` overrides, per-request tools, connection profile, credential import API, approval, gRPC/UI or migration changes were added. Validating requested model/tools policies before they are normalized or omitted at higher layers remains a **requirement for future production admission**, not an implemented end-to-end gate in this pass.
- Pinned upstream: [AgentParamsSchema](https://github.com/openclaw/openclaw/blob/847611dcaa3bf0e2783335f961dd1fd0580e4d9f/packages/gateway-protocol/src/schema/agent.ts#L294), [extraSystemPrompt forwarding](https://github.com/openclaw/openclaw/blob/847611dcaa3bf0e2783335f961dd1fd0580e4d9f/src/gateway/agent-turn/agent-run-execution-phase.ts#L512), and [additive system-prompt renderer](https://github.com/openclaw/openclaw/blob/847611dcaa3bf0e2783335f961dd1fd0580e4d9f/src/agents/system-prompt.ts#L915).

### New real-runtime transport E2E evidence

`OpenClawTransportE2eTests.PairedWssTransportPreservesAdditionalInstructionsAndRecoversWithoutSecondAgent` passed in isolated project **`aicc-oc-transport-859cc6e152`**. Real OpenClaw **2026.11.3**, revision `847611dcaa3bf0e2783335f961dd1fd0580e4d9f`, official image `ghcr.io/openclaw/openclaw@sha256:e73f689d663567f0fe3c5a85c54beb3e102dc21f0814bf375e9039ee2d2df51b`; native .NET ClientWebSocket runs in a separate container over certificate-validated WSS / protocol v4. Official out-of-app pairing supplies only `operator.read/write` device credentials to the transport. Network is internal, ports unpublished, PostgreSQL/credentials/volumes are synthetic and project-local; backend is fixed-response, tools and model fallbacks disabled.

On the **actual OpenAI-compatible model request**, the local backend recorded only boolean assertions, all **true**:

| Assertion                                                                            | Result |
| ------------------------------------------------------------------------------------ | ------ |
| Prepared agent's workspace rule remains in the system/developer instruction messages | PASS   |
| Additional instruction marker is in those system/developer messages                  | PASS   |
| User input marker is in a user message                                               | PASS   |
| Additional marker is absent from user messages                                       | PASS   |
| User input marker is absent from system/developer messages                           | PASS   |

No raw prompt/body was emitted as evidence. The fixed response alone was not used as proof of instruction propagation.

- Local Run identity: `8843a7a3-3f50-4987-a67f-2d5f0362502b`; local execution/binding identity: `238f451a-ab19-4499-9dc8-3bae75160e9d`. These are transport-probe identities, **not** a Run created through the application Gateway/Orchestrator.
- Upstream Run: `de3abf0298a84a65a66e4286f1cceb71`; `Submitted → nonterminal wait → Succeeded`, fixed result `OPENCLAW_LOCAL_BACKEND_OK`, terminal binding and correlated receipt persisted. The primary socket was closed after accepted; observation retrieved the same Run's terminal reply on a new WSS connection.
- Actual OpenClaw execution audit (read-only, test evidence only) confirmed **1 upstream Run**, matching the persisted ID. Backend confirmed **1 completion POST**, **0 tools**. Terminal replay returned the saved result; changed instructions were rejected; neither caused another upstream execution. Pinned Node/.NET Ed25519 interop passed.
- Only this isolated project was stopped; its volumes were preserved. Main stack, data and credentials were not used or changed.

### New verification results

- Focused OpenClaw unit tests: **40/40 passed**, skipped 0; includes **12** new instruction-contract cases and legacy protocol/deadline/Unsupported regressions. Final rerun uses case IDs instead of textual theory arguments.
- Focused integration regressions: **35/35 passed**, skipped 0: `OpenClawFoundationTests`, `OpenClawWorkerRecoveryTests`, `OpenClawRecoveryWssFixtureTests`. Includes real PostgreSQL concurrent admission, instruction immutability, lost-reply recovery, legacy no-instruction execution and production denial.
- Real pinned OpenClaw transport E2E above: **1/1 passed**, skipped 0. This is a new run, not a reused historical PoC.
- Architecture tests: **3/3 passed**, skipped 0.
- Final Release solution build: **0 warnings / 0 errors**. Initial sandbox build was cancelled; an intermediate CA1861 test warning was corrected before the final successful build.
- Scoped C# whitespace formatting and fixture Prettier completed; the new acceptance section was formatted while prior historical entries were preserved unchanged. JavaScript syntax and `git diff --check` passed. No schema/model changes or migrations were introduced.

Commands: `rtk dotnet test tests/Unit/AiControlCenter.Integrations.UnitTests/AiControlCenter.Integrations.UnitTests.csproj --configuration Release --no-restore --disable-build-servers --filter "FullyQualifiedName~OpenClaw"`; integration project with `--configuration Release --no-build --filter "FullyQualifiedName~OpenClawFoundationTests|FullyQualifiedName~OpenClawWorkerRecoveryTests|FullyQualifiedName~OpenClawRecoveryWssFixtureTests"`; separately `--filter "FullyQualifiedName~OpenClawTransportE2eTests"`; `rtk dotnet build AiControlCenter.sln --configuration Release --no-restore --disable-build-servers --maxcpucount:2`; `rtk git diff --check`.

**Limits:** this is an internal **transport E2E**, not Gateway/Worker E2E or Compose smoke of all AiControlCenter application images. The .NET probe is published test code in a separate container. No production gate/bridge was enabled. No real LLM or external model API was called. Full system-prompt replacement, stop, Resume, recovery after OpenClaw Gateway process restart, model/tool policy admission and production onboarding remain unverified/out of scope. n8n and Hermes behavior is unchanged; no exactly-once claim is made.

### Files in this candidate

```text
docs/verification/stage-5.1-acceptance.md
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Runtimes/OpenClaw/OpenClawContracts.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Runtimes/OpenClaw/OpenClawInternalRuntime.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Runtimes/OpenClaw/OpenClawSystemInstructions.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Runtimes/OpenClaw/OpenClawWebSocketSession.cs
tests/Fixtures/AiControlCenter.OpenClawTransportProbe/Program.cs
tests/Fixtures/OpenClawTransport/backend.mjs
tests/Fixtures/OpenClawTransport/setup.mjs
tests/Integration/AiControlCenter.Services.IntegrationTests/OpenClawFoundationTests.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/OpenClawTransportE2eTests.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/OpenClawWorkerRecoveryTests.cs
tests/Unit/AiControlCenter.Integrations.UnitTests/OpenClawReplayDeadlineTests.cs
tests/Unit/AiControlCenter.Integrations.UnitTests/OpenClawSystemInstructionsTests.cs
```

## PASS — scoped Gateway/Worker OpenClaw recovery with WSS double — 2026-11-30

На старті підтверджено `feature/stage-5.1-runtime-adapters`, HEAD `1113d68bad1ce7307ca240c63059d7bd758fd1f0`, **6 modified / 3 untracked / 0 staged**. Попередні дев'ять файлів recovery збережено. У цьому проході додано лише три test-файли та оновлено дві документації; production-код/контракти/міграції не змінювалися. **Stage 5.1 partially completed.**

### Реальна межа доказу

Штатні application entry points запускаються через WebApplicationFactory **на справжньому TCP Kestrel**, не TestServer і не application Docker images. Справжні Identity login/password change/JWT, Gateway reverse proxy, ControlPlane/Orchestrator, transactional outbox, окремий RabbitMQ 4.1.4, production Worker consumer, authenticated HTTP/2 gRPC та PostgreSQL 17.5 працюють наскрізно. Зовнішня межа — **контрольований TLS/WSS protocol-v4 double**, а не справжній OpenClaw runtime чи модельний провайдер. ClientWebSocket, production protocol session, Ed25519 signer, encrypted owner/connection/version credentials, binding/recovery/polling та Orchestrator transitions не замінюються session mocks.

**Test-only admission seam:** OpenClaw production selection/Start навмисно закриті. Лише тестовий Integrations host містить scoped gRPC interceptor для однієї synthetic owner/connection пари. Він перевіряє внутрішній ключ і persisted owner/runtime, дозволяє fixture selection та передає перший Start внутрішньому foundation. DTO зберігає **Unsupported / VerifiedContract=false / SupportsStart=false**; до ввімкнення test seam створення агента через Gateway повертає **400**, а public gRPC Start — **FailedPrecondition**. Після вимкнення seam повторно перевірили DTO та gRPC; HTTP-створення агента з очікуваним **400** не повторювали. Production flag, approval, pairing API чи альтернативного REST/CLI execution transport немає.

AI agent API вимагає SystemPrompt, внутрішній foundation його override поки відхиляє. Interceptor явно перевіряє synthetic sentinel та будує підтримуваний internal request із null SystemPrompt. Це fixture projection, **не** production-рішення для довільного SystemPrompt й не доказ end-to-end сумісності майбутнього production OpenClaw adapter. DNS bridge стосується лише fixture DNS → loopback: WSS, certificate hostname/date/pin validation та challenge-signed handshake залишаються чинними. Bootstrap/Admin credentials для WSS не використовуються; тільки synthetic paired device із `operator.read`/`operator.write`, tools/caps порожні.

### Нові детерміновані E2E assertions

`OpenClawGatewayWorkerRecoveryE2eTests` — **5/5 passed** у фінальному focused прогоні:

| Сценарій / test case | Підтверджено |
| --- | --- |
| `GatewayRunRecoversLostGrpcAcceptanceOverWssWithoutSecondAgentAndRetainsTerminalHistory(false)` | Run створено через Gateway (**202**). Новий незалежний DB scope підтверджує Accepted binding, тоді як Orchestrator має Dispatching без upstream ID. Barrier обриває HTTP/2 до повернення accepted response Worker. Штатний bounded message retry входить у recovery: точна RPC sequence **Start → ReadPersistedExecution → GetStatus → GetStatus**, без другого Start. Той самий upstream ID закомічено в ExternalExecution до першої відповіді agent.wait. |
| Той самий case, `true` | Поки Start response утримується barrier, **AiControlCenter HTTP Gateway** зупинено й запущено знову на тій самій адресі. Той самий JWT читає той самий persisted Run; Worker/Integrations продовжують recovery. Це не restart OpenClaw Gateway runtime. |
| `GatewayRunWithUnprovableHistoryFailsClosedWithoutRedispatch(missing)` | Start response втрачено до входу в foundation; binding справді відсутній. Typed `openclaw_binding_not_found`; **0 WSS / 0 agent / 0 wait**, без створення binding або другого Start. |
| Той самий case, `unknown` | Реальний pre-send claim закомічено; WSS agent прийнято один раз, fault у acceptance persistence залишає OutcomeUnknown без upstream ID. Typed `openclaw_outcome_unknown`; **1 agent / 0 wait**, без повторного dispatch. |
| Той самий case, `unavailable` | Після Accepted окрема PostgreSQL transaction отримує ACCESS EXCLUSIVE table lock **до** втрати Start response/recovery. Справжній storage-only read завершується власним 5 s deadline з `openclaw_recovery_store_unavailable`; lock відпускається, Accepted history збережена. **1 agent / 0 wait**, не другий Start. |

В обох positive cases WSS перевіряє protocol 4, device token/Ed25519 signature, operator role/scopes, local execution-derived session key, idempotency key і hash Gateway input. Перший wait повертає нетермінальний `timeout`; Run лишається Running, ExternalExecution — Submitted. Наступний socket повертає корельовані terminalReceipt/terminalReply з різними runId/turnId: **Run/Step/ExternalExecution Succeeded**, result `OPENCLAW_WSS_RECOVERY_E2E_OK`, **1 agent / 2 waits / 1 binding / 1 Run / 1 Step / 1 ExternalExecution / 0 provider attempts**. Усі waits використовують той самий upstream ID і не первинний agent socket.

Кожен case повторно публікує **те саме логічне завдання** з новим RabbitMQ envelope вже після terminal state. Real Worker PostConsume підтверджує обробку повтору; повні API snapshots Run/ExternalExecution (включно з revision/timestamps), binding/result та RPC/WSS counts залишаються незмінними. У negative cases Run/Step — Failed, ExternalExecution — Ambiguous/OutcomeUnknown, без output/вигаданого upstream ID. Навіть після відновлення доступу до Accepted binding terminal outcome не переписується. Це не AMQP nack/requeue: перша recovery використовує штатний in-process message retry, terminal replay — test logical re-publication. Exactly-once не заявляється.

### Нові перевірки цього проходу

- Focused run — **13/13 passed**, skipped 0: попередні 7 `OpenClawWorkerRecoveryTests` повторено, **5 нових E2E** та **1** `OpenClawRecoveryWssFixtureTests.FixtureAcceptsProductionSignedSessionOverPinnedTls` (окремий self-check, не додатковий E2E).
- Окремий розширений integration-прогін — **83/83 passed**, skipped 0: `OpenClawFoundationTests`, `WorkerConsumerTests`, `ExternalExecutionApplicationServiceTests`, `HermesExecutionControlTests`, `N8nDurableAdmissionTests`, `N8nExecutionControlTests`, `N8nAsyncGatewayWorkerTests`, `N8nGatewayWorkerE2eTests`. Це нові результати цього проходу, не попередні 90/90; включено чинні справжні ізольовані n8n sync/async E2E, але не real OpenClaw transport E2E.
- Integrations unit suite — **306/306 passed**, skipped 0. Architecture — **3/3 passed**, skipped 0.
- Release solution build — **0 warnings / 0 errors**. EF pending-model checks — **Integrations, Orchestrator, ControlPlane, Identity: none**; design-time endpoints synthetic/non-listening, основна БД не використовувалася. У E2E всі чотири схеми створені штатними EF migrations у новій тестовій PostgreSQL; Integrations history включає `20261129195611_AddOpenClawInternalBindings`. Це fresh-schema перевірка, не новий upgrade proof.
- Нові C# файли пройшли scoped whitespace formatting. Conflict/whitespace/secret-pattern/generated-artifact checks перевіряють усі **12** файлів кандидата, включно з untracked; staged файлів немає.

Відтворювані команди (виконано з repo root; RTK wrapper у середовищі передавав команди без фільтра, бо rtk binary відсутній):

```powershell
rtk dotnet test tests/Integration/AiControlCenter.Services.IntegrationTests/AiControlCenter.Services.IntegrationTests.csproj --configuration Release --no-build --filter "FullyQualifiedName~OpenClawWorkerRecoveryTests|FullyQualifiedName~OpenClawGatewayWorkerRecoveryE2eTests|FullyQualifiedName~OpenClawRecoveryWssFixtureTests"
rtk dotnet test tests/Integration/AiControlCenter.Services.IntegrationTests/AiControlCenter.Services.IntegrationTests.csproj --configuration Release --no-build --filter "FullyQualifiedName~OpenClawFoundationTests|FullyQualifiedName~WorkerConsumerTests|FullyQualifiedName~ExternalExecutionApplicationServiceTests|FullyQualifiedName~HermesExecutionControlTests|FullyQualifiedName~N8nDurableAdmissionTests|FullyQualifiedName~N8nExecutionControlTests|FullyQualifiedName~N8nAsyncGatewayWorkerTests|FullyQualifiedName~N8nGatewayWorkerE2eTests"
rtk dotnet test tests/Unit/AiControlCenter.Integrations.UnitTests/AiControlCenter.Integrations.UnitTests.csproj --configuration Release --no-build
rtk dotnet test tests/Architecture/AiControlCenter.ArchitectureTests/AiControlCenter.ArchitectureTests.csproj --configuration Release --no-build
rtk dotnet build AiControlCenter.sln --configuration Release --no-restore
rtk git diff --check
```

Проміжні невдалі fixtures не зараховано як PASS: виправлено Windows Schannel key-context issue через in-memory PKCS#12 round-trip того самого synthetic certificate (без послаблення TLS); outer consume observer не відображав внутрішній retry attempt — доказ замінено на реальну RPC sequence і production consumer completion. Одна початкова перевірка store-timeout очікувала вузький код, але рівні 5 s RPC/store budgets дали безпечний generic `openclaw_recovery_unavailable`. Тестовий RPC budget тепер 15 s, щоб відокремити власний DB deadline; production timeouts і fail-closed mapping не змінено.

### Що не доведено / залишкові завдання

- Це **test-assisted recovery E2E**, не відкриття production admission чи перевірка production selection без test seam.
- Не повторювався E2E зі справжнім OpenClaw runtime і не запускалися Compose application images. Попередній real transport PoC лишається окремим історичним доказом.
- Recovery після restart **OpenClaw Gateway process**, його durable history/terminal reply retention потребують окремої upstream перевірки. Успішний restart stateless AiControlCenter Gateway цього не доводить.
- Потрібні окреме рішення про SystemPrompt contract, production adapter та owner-scoped approval; `Unsupported` не знято. Real LLM, stop, Resume не тестувалися/не додавалися.

У цьому проході нові/оновлені шляхи:

```text
tests/Integration/AiControlCenter.Services.IntegrationTests/OpenClawGatewayWorkerRecoveryE2eTests.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/OpenClawRecoveryWssFixture.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/OpenClawRecoveryWssFixtureTests.cs
docs/architecture/agent-runtime-adapters.md
docs/verification/stage-5.1-acceptance.md
```

Основний stack/DB/credentials/volumes, UI та model APIs не використовувалися. Staging/commit/push/PR/merge не виконувалися. Повний Stage 5.1 acceptance не оголошується: **partially completed**.

## OpenClaw — internal Worker/Integrations recovery — 2026-11-30

Baseline confirmed: `feature/stage-5.1-runtime-adapters`, HEAD `1113d68bad1ce7307ca240c63059d7bd758fd1f0`, initially clean working tree. **Stage 5.1 partially completed.** This adds internal reconciliation only; OpenClaw remains **Unsupported**, with no production Start/selection, approval, pairing, stop or Resume enabled.

### Recovery boundary

- Worker-authenticated `ReadPersistedExecution` reads the exact persisted `(owner, connection, execution)` binding and checks the connection's runtime. It neither creates bindings nor reads credentials/prompt nor opens WSS. Accepted returns the stored upstream ID; terminal history returns its stored result/safe error. Missing, OutcomeUnknown or unavailable history returns typed Ambiguous, never permission for a second Start.
- A lost OpenClaw Start reply leaves the Orchestrator Dispatching checkpoint for read-only reconciliation on redelivery, rather than marking the Run failed before recovery. The recovered upstream ID is persisted before observation. OpenClaw `GetStatus` requires both local execution identity and matching expected upstream ID; only `agent.wait` for the bound Run can follow. A terminal result needs no runtime connection.
- Existing terminal Run/Step/ExternalExecution transitions remain immutable. No new schema/migration, retry/fallback permission or automatic Resume was added. n8n/Hermes dispatch and approval behavior is unchanged.

### Fresh deterministic integration proof

`OpenClawWorkerRecoveryTests` — **7/7 passed**, skipped 0; repeated on the final fixture after tightening its post-commit completion barrier. PostgreSQL 17.5 is disposable; both services use their real migrated schemas, real authenticated Kestrel HTTP/2 gRPC and real Orchestrator application/repository transitions. The real Worker consumer receives test republishes via the MassTransit in-memory harness.

| Case | Fresh result |
| --- | --- |
| `LostStartReplyAfterAcceptedCommitRecoversSameRunAndAppliesResultOnce(false)` | An independent DB scope confirms Accepted while Worker still has Dispatching and no upstream ID. A barrier then drops the response with a synthetic RPC failure. Redelivery reads the same binding, commits the same ID before observation, and completes Run/Step/ExternalExecution as Succeeded. **1 Start / 1 agent / 1 wait / 1 terminal application**. A third delivery preserves all serialized terminal history. |
| Same case with `terminalBeforeRedelivery=true` | Terminal result already persisted in Integrations is recovered directly: **1 Start / 1 agent**, no Worker status/transport observation on redelivery, one terminal application. |
| `RedeliveryWithUnprovableHistoryFailsClosedAndNeverRepeatsStart` — unknown, missing, unavailable | Three cases: typed `openclaw_outcome_unknown`, `openclaw_binding_not_found`, `openclaw_recovery_store_unavailable`. **0 WSS / 0 agent / 0 wait**; no second Start; ExternalExecution Ambiguous/OutcomeUnknown, Run/Step Failed. Storage unavailability is a dropped table in the isolated DB, not a missing-binding mock. |
| `StorageOnlyReadRequiresInternalAuthorizationAndExactIdentityWithoutTransportOrDisclosure` | Missing/wrong internal key rejected as Unauthenticated. Wrong owner/connection/execution/runtime reveal no upstream ID or output. Correct read adds **0 connections / 0 agent / 0 wait**, no new binding; conflicting upstream ID cannot trigger observation. |
| `PublicStartAndConnectionSelectionRemainUnsupportedEvenWithPairedCredentials` | Connection selection unavailable and public Start FailedPrecondition; **0 transport calls**, despite synthetic paired credentials. |

**Test boundary:** the first Start is deliberately bridged by a test-only CallInvoker to the existing internal runtime, because the public OpenClaw Start remains closed. It commits the real binding, independently verifies that commit, then loses the reply before Worker receives it. Recovery, observation and Run progress use actual authenticated gRPC. OpenClaw WSS is a session test double, not a genuine OpenClaw Gateway in this pass. Repeated deliveries are test republishes of the same logical job, not AMQP nack/requeue or a full Gateway/RabbitMQ/Worker deployment E2E. These tests do not replace the earlier real transport PoC or prove recovery after OpenClaw Gateway restart, real LLM execution, stop or exactly-once.

### Fresh verification results

- Focused integration regressions: **90/90 passed**, skipped 0 — `OpenClawWorkerRecoveryTests`, `OpenClawFoundationTests`, `WorkerConsumerTests`, `ExternalExecutionApplicationServiceTests`, `HermesExecutionControlTests`, `N8nDurableAdmissionTests`, `N8nExecutionControlTests`, `N8nAsyncGatewayWorkerTests`, `N8nGatewayWorkerE2eTests`. This includes the existing genuine isolated n8n synchronous/async regressions; it is not a new OpenClaw runtime E2E.
- Final recovery-only repeat after the fixture's completion/commit synchronization and history-comparison tightening: **7/7 passed**, skipped 0.
- Entire Integrations unit suite: **306/306 passed**, skipped 0. Architecture rules: **3/3 passed**, skipped 0.
- Final Release solution build: **0 warnings / 0 errors**. Integrations EF pending-model check: no changes since the last migration, using a synthetic non-listening design-time endpoint (no main DB access). Scoped .NET whitespace formatting and `git diff --check` passed.
- Earlier fixture failures are not counted as passes: two accepted-path cases initially supplied an unsupported SystemPrompt; the fixture now represents the supported null override, without weakening production validation. One parallel build failed with DLL file locks from the active testhost; the final build ran after that testhost exited and passed. An initial EF command used `-c Release` (context, not configuration) and did not perform the check; the corrected `--configuration Release` invocation passed.

Main stack/DB/credentials/volumes, model APIs and public dispatch gates were untouched. No staging, commit, push, PR or merge. Candidate paths (including new files):

```text
docs/architecture/agent-runtime-adapters.md
docs/verification/stage-5.1-acceptance.md
src/BuildingBlocks/AiControlCenter.Grpc.Contracts/Protos/agent_execution.proto
src/Services/Integrations/AiControlCenter.Integrations.Api/AgentRuntimeExecutionGrpcService.cs
src/Services/Integrations/AiControlCenter.Integrations.Application/OpenClawExecutionRecovery.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/DependencyInjection.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Runtimes/OpenClaw/OpenClawExecutionRecovery.cs
src/Services/Worker/AiControlCenter.Worker.Service/Messaging/AiAgentRunConsumer.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/OpenClawWorkerRecoveryTests.cs
```

## OpenClaw P2 corrective — deadline-safe replay (new verification)

Це окремий corrective pass після read-only review. На старті підтверджено `feature/stage-5.1-runtime-adapters`, HEAD `cda533c9aa529d2feb4d395ea22384bf8c6786f3`, **7 modified / 19 untracked / 0 staged**. Усі 26 шляхів і SHA-256 точно збіглися з фінальним review manifest. Попередні **64/64**, **16/16** і попередні E2E IDs у секції нижче залишаються історичними доказами, не результатами цього прогону.

### Виправлена межа replay / new dispatch

- Після перевірки форми/ідентифікаторів запиту runtime читає binding за owner, connection, execution/idempotency identity **до перевірки оригінального dispatch deadline**. Replay повторно звіряє owner, connection, execution, idempotency key і request hash. Невідповідний binding не розкриває upstream ID, результат або історичний код помилки.
- Прострочений `OutcomeUnknown` зберігає **Ambiguous / OutcomeUnknown**. `Accepted` повертає **Submitted / TransportAccepted** і той самий upstream Run ID без нового `agent.wait`. Terminal binding повертає той самий статус, output або safe error. Усі ці шляхи є storage-only: **0 WSS connections / 0 agent / 0 agent.wait**, без claim, acceptance/completion writes чи зміни збереженої історії.
- Якщо lookup підтвердив відсутність binding, прострочений запит отримує **Failed / NotStarted / `openclaw_deadline_expired`**; нового binding немає. Недоступний lookup повертає **Ambiguous / OutcomeUnknown**, зокрема `openclaw_store_unavailable`, а скасований lookup — `openclaw_binding_lookup_cancelled`: помилка читання не вважається доказом відсутності execution.
- Deadline для нового dispatch перевіряється після lookup, після credential preparation, після handshake та безпосередньо перед `agent` після claim; cancellation token перевіряється перед надсиланням. Ін'єкція внутрішнього `TimeProvider` дозволяє детерміновано пересунути годинник на точних preparation barriers без sleeps. Якщо час сплив до claim — нового binding немає. Якщо claim уже закомічено — tombstone залишається `OutcomeUnknown`, повертається Ambiguous, **agent не надсилається**, повтор storage-only і не переписує історію.
- Два відомі admission rejection codes, які фактичний store повертає **до INSERT** (`openclaw_credentials_unavailable`, `openclaw_connection_not_found`), зберігають попередню класифікацію NotStarted. Вони не прирівнюються до невідомого результату storage operation. Невизначена claim/persist помилка залишається fail-closed; retry, fallback або Resume не додаються.

### Нові RED → GREEN докази

`OpenClawReplayDeadlineTests` спочатку запущено на ще не виправленому runtime: **15 failed / 0 passed**. Причина — early deadline rejection до lookup. Після фіксу ті самі **15/15 passed**, skipped 0. Це unit/test-double доказ із повними лічильниками lookup, mutation, WSS, agent і agent.wait, не live generation:

- `ExpiredUnknownBindingRetainsAmbiguityWithoutTransportOrMutation`;
- `ExpiredAcceptedBindingRetainsUpstreamIdWithoutPollingOrMutation`;
- `ExpiredTerminalBindingReturnsExactStoredResultWithoutMutation` — Succeeded, Failed, Cancelled, TimedOut, Ambiguous;
- `ExpiredMissingBindingFailsTypedWithoutClaimOrTransport`;
- `ExpiredMismatchedBindingDoesNotExposeHistory` — owner, connection, execution, key, content;
- `UnavailableLookupCannotProveBindingAbsentOrExecutionNotStarted`;
- `CancelledLookupCannotProveBindingAbsentOrExecutionNotStarted`.

Окремий вузький PostgreSQL прогін — **12/12 passed** (11 нових cases + чинний missing-migration case). Реальні isolated PostgreSQL transactions підтвердили незмінність persisted binding до/після replay:

- `ExpiredPersistedBindingReplaysWithoutTransportOrHistoryChanges` — OutcomeUnknown, Accepted, terminal Succeeded/Failed, 0 transport calls;
- `ExpiredAbsentBindingCannotCreateClaimOrUseTransport` — binding відсутній до/після, 0 transport calls;
- `ExpiredReplayCannotReadAnotherOwnerConnectionOrExecution` — 3 cases, історія не розкрита й не змінена;
- `DeadlineExpiringAtPreparationBarrierNeverSendsAgent` — lookup, handshake, committed claim; керований годинник і точні callback/await barriers, не припущення за затримкою;
- `MissingMigrationFailsClosedBeforeAnySocketOrStart` тепер також перевіряє Ambiguous / OutcomeUnknown для недоступного lookup.

Перший повний integration прогін цього pass мав **25 passed / 1 failed**: existing credential-revoked-before-INSERT regression виявив надто консервативне OutcomeUnknown для відомої preflight-відмови. Runtime уточнено; очікування existing тесту не послаблено. Цей проміжний результат не зараховано як GREEN.

Остаточний новий прогін:

- Focused OpenClaw/unit/runtime: **79/79 passed**, skipped 0 (попередні 64 + 15 нових replay cases).
- Focused integration: **26/26 passed**, skipped 0 — 23 OpenClaw foundation cases, 1 реальний transport E2E і 2 Integrations migration/model cases. Попередній n8n Gateway/Worker E2E до цієї selection не входив і повторним доказом тут не називається.
- Release solution build: **0 warnings / 0 errors**. Integrations EF pending-model check: **no pending changes**. Architecture: **3/3 passed**.
- Нових міграцій або змін model/snapshot немає; існуючі migration files/snapshot з попереднього кандидата не змінені.

Команди нового focused прогону:

```text
dotnet test tests/Unit/AiControlCenter.Integrations.UnitTests -c Release --filter "FullyQualifiedName~OpenClaw|FullyQualifiedName~AgentRuntimeAdapterTests|FullyQualifiedName~AgentRuntimeConnectionServiceTests" --disable-build-servers
dotnet test tests/Integration/AiControlCenter.Services.IntegrationTests -c Release --filter "FullyQualifiedName~OpenClaw|FullyQualifiedName~IntegrationsMigrationTests.LatestToZeroToLatestPreservesADeployableSchema|FullyQualifiedName~IntegrationsMigrationTests.CurrentModelHasNoPendingChanges" --disable-build-servers
dotnet build AiControlCenter.sln -c Release --no-restore --disable-build-servers
dotnet ef migrations has-pending-model-changes --project src/Services/Integrations/AiControlCenter.Integrations.Infrastructure -c Release --no-build
git diff --check
```

### Повторний transport E2E — PASS

Новий isolated project **`aicc-oc-transport-90bd598673`** використав незмінний pinned OpenClaw **2026.11.3**, protocol v4, справжній WSS і штатно спарені device credentials з `operator.read/write`. Backend — лише локальна fixed-response fixture, без AI/tools/external providers. Це новий прогін, не повторне читання попереднього evidence JSON.

- Internal request Run ID **`04e9360c-e67a-4d3b-be5b-45b61f6619ea`**; execution binding **`1092a5ea-9d27-47f7-ba92-e8816b4da27b`**.
- Upstream Run **`7b9aa3457ed44414b68c4c51dc27da71`**. Після `accepted` ID закомічено, первинний сокет закрито. Нове з'єднання до release barrier отримало нетермінальний timeout/Submitted, після release — корельований terminal reply **`OPENCLAW_LOCAL_BACKEND_OK`**, binding **Terminal / Succeeded**.
- Історія самого OpenClaw Gateway підтвердила **1 upstream Run** з тим самим ID; backend — **1 completion POST**, tools 0. Pinned canonical/Ed25519 interop знову **PASS**. Replay повернув збережений результат без другого Start.

Це **internal transport E2E**, не Gateway/Worker E2E AiControlCenter і не Compose smoke зібраних application service images. Реальна LLM, stop та recovery після рестарту Gateway не перевірялися. Тестовий project зупинено без видалення його volumes. Основний stack/DB/credentials/volumes не змінювалися; зовнішні модельні API не викликалися.

Порівняно з baseline цього pass змінено лише `OpenClawInternalRuntime.cs`, `OpenClawFoundationTests.cs`, цей acceptance-звіт та додано `OpenClawReplayDeadlineTests.cs`. Поточний кандидат містить попередні 26 файлів + 1 новий test file; повний актуальний список нижче. Міграції, Unsupported/production dispatch, Gateway/Worker/gRPC/Angular, n8n і Hermes не змінені цим фіксом. Staging/commit/push/PR/merge не виконувалися. **Stage 5.1 partially completed.**

## PASS — internal OpenClaw protocol-v4 transport foundation — 2026-11-29

Baseline: `feature/stage-5.1-runtime-adapters`, HEAD `cda533c9aa529d2feb4d395ea22384bf8c6786f3`, clean working tree before implementation. This is an uncommitted candidate for independent review, **not** activation of an OpenClaw execution adapter. The production `OpenClawAgentRuntimeAdapter`, its `Unsupported`/capabilities behavior and registration are unchanged. No Gateway, Worker, gRPC, Angular, n8n workflow/adapter or Hermes production code changed. The only existing n8n test adjustment is its expected **Integrations migration history** (+ the new OpenClaw migration), not its execution/gate semantics.

### Internal boundary and safety

- `OpenClawWebSocketSessionFactory` uses `ClientWebSocket`, protocol **4**, challenge-signed device authentication, `agent` and `agent.wait`. No CLI transport, pairing endpoint, bootstrap/Admin fallback, production adapter registration, approval, stop or Resume was added. Already-paired material is imported only through an internal component; onboarding/pairing in the fixture uses the pinned official SDK and exact host-side device approval **outside AiControlCenter**. Execution requests/hello require exactly `operator.read` + `operator.write` and role `operator`.
- The private Ed25519 seed and device token are protected together with the existing Data Protection mechanism, purpose-bound to runtime/owner/connection/credential version. Credentials are versioned, encrypted at rest and endpoint/configuration-revision bound. Observation uses the version frozen in the execution binding, with no current-version or bootstrap fallback. Revoked/missing material fails closed. The execution container receives a separate mount containing only paired device material and test DB/barrier settings, **not** the pairing bootstrap token or backend provider credential.
- Existing server allowlisting is retained. An allowlisted `https://` connection endpoint is converted to **WSS**, never plaintext WS. TLS uses normal certificate/hostname validation, or an explicit SHA-256 certificate pin **plus hostname and certificate validity checks**. The dedicated HTTP handler disables inherited proxies, redirects and decompression; WS compression is not enabled. Defaults: connect 10 s, whole handshake 10 s, each complete RPC (send + all frames/fragments/events) 10 s; no per-chunk deadline reset. Message cap 262,144 bytes, JSON depth 32, at most 256 frames per RPC, result limit 4,000 characters with typed rejection rather than truncation. Raw frames/errors, tokens and private identity are not logged or returned.
- A PostgreSQL unique owner/connection/execution and idempotency binding commits an `OutcomeUnknown` tombstone **before any possible agent frame send**, independently of a caller transaction. Only the claim winner can send. Accepted upstream Run ID is persisted before returning `Submitted / TransportAccepted`. Lost acceptance/persist, uncertain dispatch and mismatched receipts never cause a second `agent`; there is no claim expiry/stealing, retry, fallback or Resume. Concurrent duplicates reuse durable state or return Ambiguous; changed content conflicts.
- With a stored upstream ID, a new socket calls only `agent.wait` for that ID. A wait `timeout` without a terminal receipt remains Submitted. `terminalReceipt.runId` is correlated with the stored ID; `turnId` is separately validated/persisted, **not assumed interchangeable with runId**. Visible correlated `terminalReply` supplies the result. Missing/oversized text and mismatched identifiers have safe typed outcomes. Terminal result updates use a bounded PostgreSQL row lock and cannot overwrite an existing terminal result.
- Migration **`20261129195611_AddOpenClawInternalBindings`** adds only Integrations `openclaw_device_credentials` and `openclaw_execution_bindings`, with unique constraints and connection FKs using Restrict. It does not populate credentials/grants or change existing runtime flags. Applied only in isolated test databases. Upgrade from `20261126231249_AddHermesExecutionGrants` preserves the persisted legacy connection; new tables start empty. No schema change was applied to the main database.

### Fresh verification in this implementation pass

| Check                                                                                                                          | Actual result                                                                                                                                                                                                                                                       |
| ------------------------------------------------------------------------------------------------------------------------------ | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------- |
| Focused unit: `OpenClawProtocolTests`, `AgentRuntimeAdapterTests`, `AgentRuntimeConnectionServiceTests`                        | **64/64 passed**, skipped 0 (13 new protocol cases included, not additional 13)                                                                                                                                                                                     |
| Final focused integration: `OpenClaw*`, Integrations latest→zero→latest/model checks and n8n Gateway/Worker compatibility case | **16/16 passed**, skipped 0; includes 12 foundation cases, 1 real OpenClaw transport E2E, 2 migration cases and 1 existing n8n E2E                                                                                                                                  |
| Parallel independent instances                                                                                                 | `ParallelIndependentInstancesCommitExactlyOneClaimBeforeStart`: shared real PostgreSQL, independent service providers and handshake barrier; exactly one Start/claim                                                                                                |
| Unknown acceptance / restart                                                                                                   | `AcceptedButLostPersistIsUnknownAcrossRestartAndCannotSendAgain`: fault-injected acceptance-persist failure, fresh provider reads the retained tombstone; one Start. This is not an OS-process-crash test                                                           |
| Independent transaction                                                                                                        | `CommittedClaimSurvivesCallerRollbackAndReplaysWithoutStart`: outer transaction rolls back, tombstone survives, no second Start                                                                                                                                     |
| Recovery / timeout / receipt                                                                                                   | `StoredRunIdUsesNewReadOnlySessionTimeoutThenTerminalAndReplay`, `MismatchedReceiptBecomesDurableAmbiguousNeverSuccessOrRedispatch`: no repeated Start; immutable stored terminal result                                                                            |
| Credentials                                                                                                                    | `EncryptedVersionedMaterialDoesNotFallbackAndUnavailableCredentialsCannotStart`, `RevokedPinnedVersionCannotUseNewCredentialOrStartAgain`, `CredentialsRevokedDuringHandshakeAreRejectedBeforeAgentOrClaim`: no fallback, unavailable credentials do not send agent |
| Other foundation regressions                                                                                                   | Content conflict/owner/connection isolation, missing migration, legacy upgrade and unchanged production Unsupported adapter all passed                                                                                                                              |
| Release solution build                                                                                                         | **Passed, 0 warnings / 0 errors**                                                                                                                                                                                                                                   |
| Integrations EF `has-pending-model-changes`                                                                                    | **No changes**                                                                                                                                                                                                                                                      |

Final dependency architecture check: **3/3 passed**, skipped 0. Final diff/whole-candidate checks: 26 files, no whitespace/conflict/credential-pattern/generated-artifact findings, and the candidate list below matches Git exactly.

Commands used (local `rtk` passthrough wrapper; no model API calls):

```text
dotnet test tests/Unit/AiControlCenter.Integrations.UnitTests -c Release --filter "FullyQualifiedName~OpenClaw|FullyQualifiedName~AgentRuntimeAdapterTests|FullyQualifiedName~AgentRuntimeConnectionServiceTests"
dotnet test tests/Integration/AiControlCenter.Services.IntegrationTests -c Release --filter "FullyQualifiedName~OpenClaw|FullyQualifiedName~IntegrationsMigrationTests.LatestToZeroToLatestPreservesADeployableSchema|FullyQualifiedName~IntegrationsMigrationTests.CurrentModelHasNoPendingChanges|FullyQualifiedName~N8nGatewayWorkerE2eTests.AdminScopedGrantRevocationAndQueuedWorkerKeepOneJwtAuthenticatedN8nExecution"
dotnet build AiControlCenter.sln -c Release --no-restore --disable-build-servers
dotnet ef migrations has-pending-model-changes --project src/Services/Integrations/AiControlCenter.Integrations.Infrastructure -c Release --no-build
git diff --check
```

Two earlier fixture failures are **not** counted as passes: a child-publish output-pipe hang (test watchdog extended to cover pipe completion and build servers disabled), and an initial execution-container UID mismatch reading synthetic paired material (changed to the paired-material owner UID). A later upgrade assertion compared an in-memory 100 ns timestamp with PostgreSQL microsecond precision; corrected to compare persisted rows on both sides. That run was **14 passed / 1 failed**, superseded by the fresh **16/16** final run. These were test-fixture defects, not upstream execution proofs.

### Real WSS transport E2E evidence

Final project **`aicc-oc-transport-cbd6e2e319`**: genuine OpenClaw **2026.11.3**, revision `847611dcaa3bf0e2783335f961dd1fd0580e4d9f`, pinned official image `ghcr.io/openclaw/openclaw@sha256:e73f689d663567f0fe3c5a85c54beb3e102dc21f0814bf375e9039ee2d2df51b`. Gateway, official SDK pairing client, compiled .NET transport probe, PostgreSQL and fixed-response backend use separate containers in a new **internal** Compose network, no host ports/shared network namespace/Docker socket/main data. New owned volumes were retained after stopping this project. Bootstrap credentials exist only in the external test-onboarding fixture, not the execution client's mount.

- Internal request Run ID **`b721a7ea-a55e-4f5b-9dad-5e5d0edf3304`**, execution binding ID **`bb32317c-78cd-45be-a208-296236f1d10d`**. These identify a transport test request/binding, **not a created AiControlCenter Gateway Run/Step**.
- Upstream Run **`7cc128475d9d4cc199f6962c441ed5c6`**: `agent → accepted`, committed binding `Accepted`, returned `Submitted`. The first socket was closed. Backend barrier proved one pending completion before a new socket's nonterminal `agent.wait timeout`; state remained Submitted. After release, a new connection read terminal `ok`, correlated receipt/visible reply **`OPENCLAW_LOCAL_BACKEND_OK`**, persisted binding **Terminal / Succeeded**. Receipt turn ID in this fixture happened to equal its run ID; a separate regression accepts a different valid turn ID and rejects a changed one.
- The official Gateway's own SQLite execution-identity history (read-only **test evidence only**, not an application recovery interface) confirmed **one distinct upstream Run**, matching the stored ID. Backend confirmed **one completion POST, zero tools**. Replaying the internal request returned the stored result, with no second agent/Run/completion.
- **Ed25519 interop PASS:** BouncyCastle.Cryptography **2.7.0** signatures from .NET were verified by Node's independent crypto implementation; canonical bytes matched `buildDeviceAuthPayloadV3` imported from the pinned official image. The real challenge-signed handshake also succeeded with the paired device token. Private material and signature payload were not printed.

Pinned contract sources: [device-auth v3 canonical payload](https://github.com/openclaw/openclaw/blob/847611dcaa3bf0e2783335f961dd1fd0580e4d9f/packages/gateway-client/src/device-auth.ts), [v4 handshake](https://github.com/openclaw/openclaw/blob/847611dcaa3bf0e2783335f961dd1fd0580e4d9f/docs/gateway/protocol/handshake.md), [agent / agent.wait and terminal result](https://github.com/openclaw/openclaw/blob/847611dcaa3bf0e2783335f961dd1fd0580e4d9f/docs/gateway/external-apps.md).

**Limits:** this is internal transport E2E with a real runtime and synthetic fixed-response backend, **not AiControlCenter Gateway/Worker E2E or a Compose smoke of built application service images**. No real LLM, external provider, stop, Resume, approval or recovery after Gateway process restart was tested or enabled. No exactly-once claim. Fault-injected acceptance-persist loss is not real process-crash evidence. Production OpenClaw remains **Unsupported**; no public device-onboarding or dispatch route is exposed. Main stack/database/credentials/volumes and all model APIs were untouched; no staging/commit/push/PR/merge. **Stage 5.1 partially completed.**

Candidate files (current 27 after the deadline P2 corrective pass, including untracked; no evidence JSON or synthetic credentials belong in Git):

```text
Directory.Packages.props
docs/verification/stage-5.1-acceptance.md
src/Services/Integrations/AiControlCenter.Integrations.Domain/OpenClawDeviceCredential.cs
src/Services/Integrations/AiControlCenter.Integrations.Domain/OpenClawExecutionBinding.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/AiControlCenter.Integrations.Infrastructure.csproj
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Persistence/OpenClawConfiguration.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Persistence/Migrations/20261129195611_AddOpenClawInternalBindings.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Persistence/Migrations/20261129195611_AddOpenClawInternalBindings.Designer.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Persistence/Migrations/IntegrationsDbContextModelSnapshot.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Properties/AssemblyInfo.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Runtimes/OpenClaw/OpenClawContracts.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Runtimes/OpenClaw/OpenClawDeviceProof.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Runtimes/OpenClaw/OpenClawEndpoint.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Runtimes/OpenClaw/OpenClawInternalRuntime.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Runtimes/OpenClaw/OpenClawProtocol.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Runtimes/OpenClaw/OpenClawStateStore.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Runtimes/OpenClaw/OpenClawWebSocketSession.cs
tests/Fixtures/AiControlCenter.OpenClawTransportProbe/AiControlCenter.OpenClawTransportProbe.csproj
tests/Fixtures/AiControlCenter.OpenClawTransportProbe/Program.cs
tests/Fixtures/OpenClawTransport/setup.mjs
tests/Fixtures/OpenClawTransport/backend.mjs
tests/Integration/AiControlCenter.Services.IntegrationTests/AiControlCenter.Services.IntegrationTests.csproj
tests/Integration/AiControlCenter.Services.IntegrationTests/N8nGatewayWorkerE2eTests.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/OpenClawFoundationTests.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/OpenClawTransportE2eTests.cs
tests/Unit/AiControlCenter.Integrations.UnitTests/OpenClawProtocolTests.cs
tests/Unit/AiControlCenter.Integrations.UnitTests/OpenClawReplayDeadlineTests.cs
```

## PASS — OpenClaw Gateway loopback execution PoC — 2026-11-29

Цей запис документує попередній ізольований прогін, а не новий запуск під час оновлення документації. Project **`aicc-openclaw-local-a329f416`**, справжній OpenClaw **`2026.11.3`**, revision **`847611dcaa3bf0e2783335f961dd1fd0580e4d9f`**, official image **`ghcr.io/openclaw/openclaw@sha256:e73f689d663567f0fe3c5a85c54beb3e102dc21f0814bf375e9039ee2d2df51b`**; image ID `sha256:1301d38ecf8de06316e58572c7ffb9573a3ce7a70f57758db0ffb6c9c0a9a7bc`.

Pinned upstream-контракт: [WebSocket handshake](https://github.com/openclaw/openclaw/blob/847611dcaa3bf0e2783335f961dd1fd0580e4d9f/docs/gateway/protocol/handshake.md), [agent / agent.wait](https://github.com/openclaw/openclaw/blob/847611dcaa3bf0e2783335f961dd1fd0580e4d9f/docs/gateway/external-apps.md), [stock CLI authentication policy](https://github.com/openclaw/openclaw/blob/847611dcaa3bf0e2783335f961dd1fd0580e4d9f/src/gateway/call-device-auth.ts) і [local model endpoints](https://github.com/openclaw/openclaw/blob/847611dcaa3bf0e2783335f961dd1fd0580e4d9f/docs/gateway/local-models.md). Узгоджено **WebSocket protocol v4** через штатний CLI-клієнт із того самого Gateway container. Використано token-auth; неправильний синтетичний token відхилено з RPC `INVALID_REQUEST`, detail code **`AUTH_TOKEN_MISMATCH`**. Stock loopback CLI shared-secret path не вимагає device identity/pairing; pairing не вимикався конфігурацією, bypass-прапорців не додано.

Gateway і локальний fixed-response backend працювали лише у project-private `internal` network без зовнішнього доступу: default IPv4 routes **0**, published ports **0**. Лише синтетичні credentials і новий тестовий volume; основний `.env`, домашній каталог, основні дані й Docker socket не монтувалися. Model routing — тільки локальний OpenAI-compatible endpoint, fallbacks порожні, tools вимкнено.

Створено рівно один Run **`82b37c14-fc30-49cb-9eb2-593328d7dbfa`**: `agent` спочатку повернув **`accepted`**, потім **`ok / completed`** із текстом **`OPENCLAW_LOCAL_BACKEND_OK`**. Окремий `agent.wait` повернув terminal **`ok`**; його `terminalReceipt.runId` і `turnId`, фінальна відповідь початкового RPC та `terminalReply.text` узгоджуються з цим самим Run. Короткий wait до звільнення backend barrier повернув нетермінальний **`timeout`** — це закінчення очікування, не terminal timeout Run; повторного запуску не було.

Локальний backend зафіксував **1 completion POST** (`/v1/chat/completions`), **0 catalog GET**, **0 tools**; реального модельного провайдера не викликали. Дві початкові init-спроби завершилися до будь-якого agent RPC через порядок зміни ownership нового volume; виправлено лише зовнішній fixture, без послаблення auth. Після PoC тестовий project зупинено, volume збережено, pre-existing containers незмінні.

**Межі:** авторизація з окремого контейнера, pairing для non-loopback клієнта, шлях через адаптер AiControlCenter і Gateway/Worker E2E **не перевірялися**. `stopReason: stop` у завершеному Run **не є доказом окремого скасування/stop RPC**. Реальна LLM не тестувалася. OpenClaw у застосунку лишається **`Unsupported`**; production gates, n8n і Hermes не змінено. JSON evidence, токени та абсолютні локальні шляхи до Git не додаються. Docker, тести, міграції й Runs під час цього documentation-only проходу не перезапускалися. **Stage 5.1 partially completed.**

## Hermes owner-scoped execution approval — 2026-11-28

Baseline підтверджено: `feature/stage-5.1-runtime-adapters`, HEAD `5067aa967b61e22c6aadad1c2b7a7ddd3dab33c3`, чисте дерево на старті. Це незакомічений implementation candidate для рев'ю. **Stage 5.1 partially completed.**

### Реалізація та регресії

- Новий AdminOnly `PUT /api/integrations/v1/agent-runtimes/{id}/hermes-execution` видає/відкликає persisted grant лише власному Hermes connection. Default deny, включно з legacy Healthy; foreign Admin — 404, Developer — 403. Grant містить owner/connection IDs, configuration binding hash та timestamps, без raw secret/Data Protection payload.
- Endpoint/configuration/credential revision changes потребують нового approval; зміна A → B → A не відновлює старий grant. Selection через ControlPlane і реальний Start через Integrations перевіряють дозвіл незалежно. **VerifiedContract=false / Experimental=true** незмінні; `ControlledExecutionEnabled` не глобальна верифікація. Angular відображає лише server-derived дозвіл Hermes, без нової UI-функції видачі grant. n8n/OpenClaw conditions не змінено.
- Незалежна PostgreSQL transaction із connection-row `FOR NO KEY UPDATE` серіалізує grant/revoke/edit та bounded dispatch. Committed revoke перемагає ще не допущений Start; уже допущений Start тримає lock до HTTP acceptance. Прийнятий Hermes execution може завершитися polling після revoke, без повторного Start. Missing migration/offline store — typed fail-closed. Нових retry, fallback, Resume, idempotency чи stop guarantees немає. [Runbook і точна race boundary](../architecture/agent-runtime-adapters.md#контрольований-допуск-hermes).
- Migration **`20261126231249_AddHermesExecutionGrants`** додає окрему таблицю з composite owner/connection PK та FK Restrict, без автоматичних grants і без зміни n8n tables. Застосовано лише до disposable PostgreSQL. n8n migration fixture оновлює тільки очікуваний latest history (+ нова Hermes migration), не n8n execution behavior.

Нові результати цього проходу, не попередні suites:

| Набір | Фактичний результат |
| --- | --- |
| `HermesExecutionControlTests` | **12/12 passed**: default/legacy Healthy denial, persisted restart, owner/connection/runtime isolation, config/endpoint/credential A → B → A, 403/404 API authorization, queued/revoke barrier, admitted-lock/revoke overlap, missing migration/offline store, post-boundary Ambiguous, no secret in grant |
| Focused Hermes + Worker + ExternalExecution + Integrations migrations | **34/34 passed**, skipped 0; включає ті самі 12 Hermes cases, не додаткові 12 |
| Existing runtime adapter/connection unit regressions | **52/52 passed**, skipped 0; Hermes/n8n/OpenClaw |
| Existing n8n control/admission component regressions | **18/18 passed**, skipped 0; тільки isolated PostgreSQL/synthetic transport, не новий real-n8n E2E |
| Architecture boundaries | **3/3 passed** |
| Angular agent-form regressions | **12/12 passed**, включно з Hermes approval/revoke та незмінними n8n/OpenClaw cases |
| Release solution build | **0 warnings / 0 errors** |
| Integrations EF pending-model CLI check | **none**, design-time synthetic unreachable connection; основна БД не використовувалася |
| Angular production build | **passed у стандартному frontend Dockerfile**, окремий standalone production build не заявляється |

Перший Hermes component прогін мав **10 passed / 1 failed** через duplicate display name у новій fixture, не через grant defect; fixture виправлено, додано lock-overlap case, фінальні 12/12 і 34/34 наведено вище. Перший focused Angular запуск виконав **0 tests** через sandbox EPERM під час Vitest temp rename; повтор із дозволеним temp access дав 12/12. Full backend/Angular suites цього проходу не запускалися й не підміняються попередніми результатами.

### PASS — isolated Compose Gateway/Worker E2E, fixed-response Hermes

Project **`aicc-hermes-app-1a2c924978`** запустив сім application images зі snapshot базового HEAD плюс явного manifest незакоміченого кандидата, не Kestrel/Testcontainers application hosts. Manifest hash `87a25dec0d0056cd679cf507c4705dadba06a01dcfc98f9f5456bdd6a9dfd6fe`; image revision/project/source labels звірено з actual containers. Hermes — справжній **v0.23.1**, official digest `sha256:276d44685c65c0cb2a25f190b63c65c8906f9dc76486fb1c05ae71b5826bda08`; local backend повертає `HERMES_LOCAL_BACKEND_OK`. Hermes/backend доступні лише у власній internal runtime network, без host ports/інтернет-egress. App network окрема; Gateway API доступний на тестовому localhost port. Усі credentials синтетичні, основний `.env` не завантажувався, n8n/Local Copilot services не запускалися.

| Межа | HTTP та persisted результат | Upstream Runs у власному `runs_idempotency.db` Hermes, усі статуси |
| --- | --- | --- |
| До grant | Створення агента через Gateway — **400 / `hermes_execution_disabled_or_configuration_changed`**, до створення Run | **0** |
| Admin approval | **200**; grant пережив реальний restart Integrations container; агент — **201**, Run — **202**; прийняте виконання спершу Running | **1** |
| Committed revoke | **200**; новий вибір connection — **400**; queued та новий Run через вже збереженого агента завершилися Failed без upstream IDs; останній POST Run — **202**, а не synchronous HTTP rejection | **1** |

Успішний Run **`6110c1c7-803a-4ab4-a715-549e2cf7ba0a`**, Step **`622cfb68-f64f-4a79-9e79-aa12ec007966`**, ExternalExecution **`92204393-e8b9-f855-bdf6-9143073be1a9`**, upstream **`run_daf91be520df4bcdbb21b772a3bba344`**: **Succeeded / Succeeded / Succeeded**, persisted result **`HERMES_LOCAL_BACKEND_OK`** однаковий у Run та ExternalExecution. Backend зафіксував **1 completion POST + 1 catalog GET**, tools **0**. Перед відповіддю backend бар'єр підтвердив Running; Admin revoke відбувся до її release, проте polling коректно завершив прийнятий execution. У БД AiControlCenter — 0 AI provider attempts, зовнішні модельні API не викликалися.

Queued Run **`44c8b61c-e319-43a7-9018-2f6a104ff9d9`** створено після підтвердженого `docker pause` лише owned Worker і до revoke. RabbitMQ підтвердив дві deliveries (**ready=0, unacknowledged=2** через prefetch); ExternalExecution queued Run ще не існував. Лише після committed revoke виконано backend release та unpause. Queued Run/Step — Failed, ExternalExecution `51538136-016b-ef50-85af-c904037a140c` — Failed / `runtime_preflight_failed`, upstream null. Пізніший Run зі збереженого агента **`0ceb8eef-de81-468a-95c6-e764cea4adbc`** також Failed без upstream. Це детермінований OS-process barrier, не sleep-based припущення. Existing Worker marker `DispatchStarted` у негативному ExternalExecution не використовується як доказ upstream HTTP; відсутність нового upstream доведено історією самого Hermes **0 → 1 → 1**. Фінальний Worker backlog — **0 ready / 0 unacknowledged**.

Actual application image IDs (скорочені): ControlPlane `398e143d0548`, Frontend `da5925131758`, Gateway `6eecb883cb2e`, Identity `84d9d0562b36`, Integrations `53ce3894d3a7`, Orchestrator `aaada1b80fbf`, Worker `19af9eb0e48b`. **11 runtime services healthy**, **7 init/migration jobs Exited (0)**; `20261126231249_AddHermesExecutionGrants` підтверджено в тестовій EF history. Це fresh-schema deployment, не upgrade основної БД. Після pause/unpause health одразу був stale/unhealthy; окрема read-only finalization дочекалася normal recovery і повторно звірила ті самі Run IDs, counts/result/backlog, без нового Run/dispatch.

Перший disposable project `aicc-hermes-app-9608fe8e2b` **FAILED і не зараховується як PASS**: зовнішній harness помилково вимагав ready message замість prefetched delivery й зупинився з Worker paused. До continuation минув deadline Run `9adba418-9cbe-4c67-9d19-a39e12950f0e`; ExternalExecution `7363567d-09b8-1d51-ae44-a60cedae1e8d` залишився Ambiguous / `runtime_deadline_outcome_unknown`, upstream `run_9c1e56c7b39a43d6888408cfc7cee58c`. У тому fixture локальний backend отримав 2 completion requests; це не доказ single-request execution. Історія не змінювалася, Resume не виконувався. Виправлено тільки зовнішній test harness, production deadlines не подовжувалися; PASS вище належить свіжому незалежному fixture. Обидва projects зупинено без видалення їхніх volumes; pre-existing containers незмінні.

**Не перевірено:** реальна LLM/платний provider, stop execution, production rollout або external runtime drift за незмінним endpoint. Hermes внутрішня поведінка provider retries не змінювалася й не контролюється grant. E2E harness/evidence JSON та synthetic credentials лишаються поза Git; нові component/authorization/barrier regressions — у репозиторії. Основний stack/DB/credentials/volumes, staging/commit/push/PR/merge не змінювалися. Default deny і **Stage 5.1 partially completed** збережено.

### Файли кандидата та фінальні статичні перевірки

Scoped C# whitespace verify, Prettier двох Angular файлів, `git diff --check` та conflict/secret-pattern/generated-artifact scans усіх modified і untracked файлів — PASS. Functional source hashes збігаються зі snapshot application images; після E2E додано тільки документацію. Фінально HEAD незмінний, **12 modified / 8 untracked / 0 staged**. Повний перелік 20 файлів:

```text
docs/architecture/agent-runtime-adapters.md
docs/verification/stage-5.1-acceptance.md
frontend/ai-control-center-angular/src/app/features/agents/agent-form.component.spec.ts
frontend/ai-control-center-angular/src/app/features/agents/agent-form.component.ts
src/Services/Integrations/AiControlCenter.Integrations.Api/AgentRuntimeConnectionEndpoints.cs
src/Services/Integrations/AiControlCenter.Integrations.Api/AgentRuntimeExecutionGrpcService.cs
src/Services/Integrations/AiControlCenter.Integrations.Api/IntegrationsExceptionHandler.cs
src/Services/Integrations/AiControlCenter.Integrations.Application/AgentRuntimeConnectionService.cs
src/Services/Integrations/AiControlCenter.Integrations.Application/HermesExecutionControl.cs
src/Services/Integrations/AiControlCenter.Integrations.Domain/HermesExecutionGrant.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/DependencyInjection.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Persistence/HermesExecutionGrantConfiguration.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Persistence/Migrations/20261126231249_AddHermesExecutionGrants.Designer.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Persistence/Migrations/20261126231249_AddHermesExecutionGrants.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Persistence/Migrations/IntegrationsDbContextModelSnapshot.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Runtimes/ControlledHermesAgentRuntimeAdapter.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Runtimes/PostgresHermesExecutionControl.cs
src/Services/Integrations/README.md
tests/Integration/AiControlCenter.Services.IntegrationTests/HermesExecutionControlTests.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/N8nGatewayWorkerE2eTests.cs
```

## PASS — Hermes v0.23.1 fixed-response execution PoC — 2026-11-27

Ізольований project `aicc-hermes-local-bf0bc73633` використовував справжній Hermes **v0.23.1**, upstream commit `3b421578588243f920886e6fe79a6faa87ea026e`, та офіційний image `nousresearch/hermes-agent@sha256:276d44685c65c0cb2a25f190b63c65c8906f9dc76486fb1c05ae71b5826bda08`. Версію й commit підтверджено metadata самого runtime. Локальний backend повертав фіксовану відповідь; Hermes HTTP server не підмінявся fixture. Контейнери працювали в окремій internal network без виходу до інтернету, лише із синтетичними credentials, без основних даних, домашнього каталогу чи Docker socket. Зовнішні модельні API не викликалися.

Pinned upstream-контракт: [Runs API](https://github.com/NousResearch/hermes-agent/blob/3b421578588243f920886e6fe79a6faa87ea026e/gateway/platforms/api_server_runs.py), [custom-provider resolver](https://github.com/NousResearch/hermes-agent/blob/3b421578588243f920886e6fe79a6faa87ea026e/hermes_cli/runtime_provider_backends.py) та [API Server configuration](https://github.com/NousResearch/hermes-agent/blob/3b421578588243f920886e6fe79a6faa87ea026e/gateway/config_env.py). Використано штатний route `model.provider=custom`, `model.base_url=http://local-backend:9000/v1`, `model.api_mode=chat_completions`, із синтетичним `model.api_key`; API Server захищено синтетичним `API_SERVER_KEY`. Значення credentials не публікуються.

| Перевірка | Фактичний результат |
| --- | --- |
| Runs API без авторизації | **401** |
| `GET /v1/health` і `GET /v1/capabilities` | **200 / 200**, healthy; start/status/stop advertised |
| Один `POST /v1/runs` | **202**, `started`, upstream ID отримано |
| `GET /v1/runs/{run_id}` polling | **200**, `running → completed` |
| Локальний backend | **1 completion POST + 1 catalog GET**; tools — **0** |

Upstream Run **`run_1b35db23b1aa488d8447037be7ec7b91`** повернув **`HERMES_LOCAL_BACKEND_OK`**. Той самий єдиний Run пройшов через production `HermesAgentRuntimeAdapter` у зовнішньому harness: **Submitted → Running → Succeeded**. Barrier утримував відповідь backend і підтвердив стан **Running до її повернення**. Backend зафіксував один `POST /v1/chat/completions` для `fixture-hermes-no-ai` та один `GET /v1/models`; додаткового Run або completion не було. Початкова host-probe не дійшла до створення Run через internal-network routing; успішний controller працював усередині цієї мережі.

**Межі:** `stop` лише заявлений у capabilities; endpoint зупинки Run **не тестувався**. Це component execution PoC production adapter із реальним Hermes, **не Gateway/Worker E2E**, не перевірка реальної LLM чи зовнішнього модельного провайдера і не production-readiness acceptance. **Verified=false** (`VerifiedContract=false`), **Experimental=true**, `ControlledExecutionEnabled=false` та production gates не змінено; Hermes у штатному застосунку не активовано. Тестовий runtime зупинено, volumes збережено, основний стек не змінено. Цей запис документує попередній прогін: Docker, тести й Runs під час документування повторно не запускалися. Evidence JSON, абсолютні локальні шляхи та credentials до репозиторію не додаються. **Stage 5.1 partially completed.**

## PASS — async v2 Compose application images — 2026-11-27

Ізольований Compose project `aicc-async-img-92b5c7bf01` запустив реальні application images, зібрані з commit `2a466b6dca6b2f43958d8f7d7fef896f7eb17f70`, а не Kestrel test host. Запущені image IDs та revision/source labels звірено зі зібраними образами. Використано pinned n8n **2.47.5**, committed async v2 workflow, штатні JWT, signer, callback і Admin approval без тестових обходів; workflow детермінований, без AI та зовнішніх дій.

| Сценарій | Фактичний результат через Gateway | Upstream executions усіх статусів у самому n8n |
| --- | --- | --- |
| Без override для v2 | **400 / `n8n_verification_not_configured`** | **0** |
| V2 увімкнено лише в тестовому project, без grant | **400 / `n8n_execution_disabled_or_configuration_changed`** | **0** |
| Після штатного Admin approval власного connection | Callback **202**; Run / Step / ExternalExecution — **Succeeded**; **1 receipt**, застосований один раз | **1** |

**Обидві негативні спроби блокувалися під час створення агента через Gateway (`POST /api/control-plane/v1/agents`), до створення Run.** Це не відхилені Run requests і не докази виконання workflow у негативних сценаріях. Кількість **0 → 0 → 1** підтверджено за всіма статусами виконань цього workflow у власному SQLite-сховищі n8n, не лише за HTTP-викликами чи БД AiControlCenter.

Успішний Run `751e7024-73b3-4ed2-91dd-7b8c5d7d9142`, Step `cbb75c91-0fb3-4562-b397-d7a7d8578e64`, ExternalExecution `3a1747a6-0226-6357-9337-081700d008ae`, upstream n8n execution **`1`**: усі три статуси **Succeeded**, persisted result `n8n async deterministic execution 1 completed` збігається з результатом execution. Зафіксовано один callback `POST /v1/agent-runtime-callbacks/n8n/v2` зі статусом **202**, один durable receipt та одне застосування результату. Callback ішов через Gateway без relay. Перевірено UTF-8 BOM (`EF BB BF`) у змонтованому файлі синтетичного callback key; persisted binding містить reference `compose-callback-key` і version `1`, без сирого ключа.

### Запущені образи та health

| Application service | Image ID |
| --- | --- |
| ControlPlane | `sha256:f652567fb0c7f7d684d189ffe4f5d1b7ff6e46e7e571c10e6c7d4ee508218d9f` |
| Frontend | `sha256:2200a24d60c12b4441eb9df120a0c4c2c75f9d9bb5359e1fb70a650067f9e9d4` |
| Gateway | `sha256:aa4d600d9f217ff5d48629d7513174796030fbe7d845d9ca4b980d570b140838` |
| Identity | `sha256:8a4b63e27d52b21fb83a8eb35c12e694f3c19098735a62fea08eb491170a7ebb` |
| Integrations | `sha256:0ec41d1933725611a0ad45f05bab84bb31df875ab37815e790dc577279333ea0` |
| Orchestrator | `sha256:01c385295443a5d0ee590afe7f3d1a73a5c531fb135170b6e03b4e5ef9308578` |
| Worker | `sha256:b69964dc8661ce8e868f86caaa5679f274d452058261117399a431c6b60b989e` |

Мігратори використовували ті самі відповідні API images. Runtime image n8n: `sha256:23a62c47993d8888d4e9591fe53fed421767bdabf7cc8c8b3342884976e458bd`, версію **2.47.5** підтверджено також CLI. До зупинки всі **10 runtime-сервісів** (`frontend`, `gateway`, `identity-api`, `controlplane-api`, `orchestrator-api`, `integrations-api`, `worker-service`, `postgres`, `rabbitmq`, `n8n`) були **healthy**. Усі **6 jobs** завершилися з кодом **0**: `identity-data-protection-init`, `integrations-data-protection-init`, `identity-migrations`, `controlplane-migrations`, `orchestrator-migrations`, `integrations-migrations`.

### Міграції та межі доказу

Штатні Compose мігратори застосували міграції до **нової тестової PostgreSQL**, із перевіркою `__EFMigrationsHistory` у всіх чотирьох schemas:

| Schema | Записів history | Остання підтверджена міграція |
| --- | --- | --- |
| `identity` | 3 | `20260823114857_AddRefreshSessions` |
| `control_plane` | 4 | `20261112125228_AddAgentRuntimeSelection` |
| `integrations` | 13 | `20261122162957_AddN8nExecutionGrants` |
| `orchestrator` | 11 | `20261126150831_AddN8nAsyncCallbacks` |

Integrations history також містить `20261119224454_AddN8nDispatchAdmissions`. Цей Compose smoke **не є upgrade-тестом попередньої схеми зі збереженими даними**: попередні populated-v1 upgrade та Kestrel/Testcontainers результати нижче залишаються окремими доказами. Новий запис фіксує вже виконаний Compose прогін; Docker, міграції, тести й Runs під час документування повторно не запускалися.

Використано лише окремі тестові порти, мережі, нові volumes та синтетичні credentials, без основного `.env`. Після перевірки зупинено лише цей project; усі **5 тестових volumes збережено**, pre-existing контейнери незмінні. Model APIs не викликалися. Повний JSON-звіт, локальні абсолютні шляхи, ключі й токени до репозиторію не додаються. V2 лишається **disabled by default**, в основному стеку не активований. TOCTOU inspection GET → webhook POST не усунуто; exactly-once чи production readiness не заявляються. **Stage 5.1 partially completed.**

## P2 callback key normalization — 2026-11-26

Початковий стан підтверджено: `feature/stage-5.1-runtime-adapters`, HEAD `50aee17cd8ae272b864efe4c369214d8454b87d9`, **25 modified / 19 untracked / 0 staged**, усі 44 попередні файли збережено. Scope цього проходу — лише BOM/line-ending normalization та її докази. **Stage 5.1 partially completed.**

Спільне правило reader/signer: пропустити рівно один необов'язковий UTF-8 BOM лише в позиції 0, до видалення крайового whitespace. Явний однаковий code-point set: `U+0009–000D`, `0020`, `0085`, `00A0`, `1680`, `2000–200A`, `2028`, `2029`, `202F`, `205F`, `3000`. LF і CRLF обробляються однаково; попередні нормалізовані non-BOM key values збережено. Другий/interior BOM або BOM після leading whitespace не видаляється. Немає залежності від `.NET Trim()` / JavaScript `trim()`. Raw input bounded до 4096 UTF-8 bytes; мінімум **32 bytes перевіряється після нормалізації**. Формат HMAC, timestamp/raw-body bytes та вибір persisted reference/version не змінені.

### RED → GREEN на реальному n8n

`N8nGatewayWorkerE2eTests.BomKeyFileAllowsOneSignedWorkflowCallback` створює синтетичний callback key file з `EF BB BF` і CRLF, потім запускає один deterministic async workflow через штатні Gateway/Identity JWT → RabbitMQ → Worker → Integrations admission/grant → pinned n8n **2.47.5**. Relay лише утримує й пересилає оригінальний body/signature та фіксує safe HTTP status; HMAC і авторизація не підміняються.

- **RED до production fix:** **0/1 passed / 1 failed**, exit 1. Саме assertion **Expected 202 / Actual 401**, не timeout/startup failure. Run `d754ba50-440c-4f5a-911a-aac07b4f9294`, ExternalExecution `4ea7418f-abb9-9f58-b835-ad9eab9240dc`, реальний upstream **1**, count усіх статусів **1**. Dispatch відбувся; Run лишився Running, execution Submitted, receipts **0**, валідний callback від workflow отримав **401**.
- **Перший GREEN:** новий regression + compatibility check — **2/2 passed**, skipped 0, exit 0. BOM callback **202**; Run `530ff317-ecbe-4389-b9c6-92989db10a97`, ExternalExecution `f4322bfd-6a0c-ef52-af6a-bf2006a68c2a`, upstream **1**; Run/Step/ExternalExecution **Succeeded**, рівно **1 receipt / 1 applied result / 1 upstream execution** усіх статусів. У цьому BOM case немає replay або другого dispatch.

`WorkflowSignerMatchesKeyRingForBomLineEndingsAndRejectsEmptyMaterial` виконує **точний Code node із workflow** під Node усередині pinned n8n container та порівнює HMAC із production `N8nCallbackKeyRing`. Це component interoperability check, не додатковий workflow execution. Перевіряє 10 valid variants: plain/LF/CRLF, BOM із кожним ending, legacy edge whitespace, interior/second/noninitial BOM; і 4 rejection cases: empty, BOM-only, line-endings-only, 31 bytes після BOM removal. Окремі assertions задають очікувані key bytes, щоб спільна помилка двох normalizers не змінила legacy key непомітно. Invalid keys не створюють persisted execution/binding/receipt; ця compatibility fixture не dispatch-ить workflow.

### Scope файлів і межі перевірки

Правки лише в шести файлах (п'ять уже були в async v2 candidate, один новий):

```text
src/Services/Orchestrator/AiControlCenter.Orchestrator.Api/N8nCallbackKeyRing.cs
docker/n8n/workflows/aicontrolcenter-n8n-async-v2.json
tests/Integration/AiControlCenter.Services.IntegrationTests/N8nAsyncGatewayWorkerTests.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/N8nCallbackKeyEncodingTests.cs
docs/architecture/n8n-async-v2.md
docs/verification/stage-5.1-acceptance.md
```

Hash comparison підтвердив **39/44 початкові файли byte-for-byte незмінними**; змінилися тільки п'ять перелічених вище початкових файлів і додано encoding test. Sync v1 workflow також має порожній diff; migrations, grants, admission і persisted key selection не змінено. Production v2 лишається disabled by default. Лише disposable local fixtures із синтетичними secrets; основний stack/DB/credentials/volumes, model APIs, ручні Runs, staging/commit/push/PR/merge не використовувалися. **Kestrel/Testcontainers + реальний n8n не є Compose smoke зі зібраними application images**. TOCTOU inspection GET → webhook POST та відсутність exactly-once гарантії не змінені. Оновлений v2 template природно має інший definition hash; штатна політика повторного схвалення не послаблена, grants автоматично не змінюються.

### Фінальний новий прогін цього P2

- Focused backend: **83/83 passed**, skipped 0, exit 0, **5.63 min**. Включає обидва нові encoding cases з остаточними expected-key-byte assertions, усі сім попередніх corrective cases, sync/async E2E, admission/control/deadline, Worker/Orchestrator і populated upgrade. Попередні 81/81 не підставлялися замість цього прогону.
- Фінальний BOM E2E: callback **202**; Run `55176008-ea2d-40c3-ba6a-ed5a712227da`, ExternalExecution `fa4559c5-9b80-0d5f-806d-5294ff1d96c1`, upstream **1**. **Succeeded / Succeeded / Succeeded**, рівно **1 durable receipt / 1 applied result / 1 upstream execution** усіх статусів. Raw keys/signatures/payload не виводилися.
- Existing accepted/revoke/redelivery E2E: Run `cfdee206-2bd7-4401-a30f-fac7bb3dc503`, ExternalExecution `c65323bb-3476-c852-b715-cd873b3bb6d8`, upstream **1**, n8n **1 → 1**; queued і new після revoke заблоковані. Обидва existing ordinary/early async variants також пройшли; сім попередніх corrective cases включені до 83, не заявлені як окремий додатковий suite.
- Обидва forced-process-crash regressions — PASS: перед HTTP **0 → 0**, після acceptance **1 → 1**, новий process повертає Ambiguous без transport dispatch. Історія completed v1 після upgrade незмінна; його grant не відкриває v2.
- Adapter suite повторено: **54/54 passed**, skipped 0, exit 0. Release solution build: **0 warnings / 0 errors**. Scoped C# whitespace verify, Prettier і `git diff --check` — exit 0. Candidate map **45/45** відповідає файлам; secret-pattern, conflict-marker, generated-artifact та trailing-whitespace scans чисті. EF model/migrations не змінювалися; міграції застосовувалися лише автоматизованими disposable fixtures. Angular/full suites та Compose images не заявляються як виконані.
- Фінально: HEAD незмінний `50aee17cd8ae272b864efe4c369214d8454b87d9`, **25 modified / 20 untracked / 0 staged**. Новий untracked файл — `N8nCallbackKeyEncodingTests.cs`. Stage 5.1 — **partially completed**; після звіту зупинка без Git mutation.

```powershell
# RED: test added before production normalization fix; Expected 202 / Actual 401.
dotnet test tests/Integration/AiControlCenter.Services.IntegrationTests/AiControlCenter.Services.IntegrationTests.csproj --configuration Release --no-restore --filter "FullyQualifiedName~BomKeyFileAllowsOneSignedWorkflowCallback" --logger "console;verbosity=detailed" --maxcpucount:1 --verbosity quiet
# Initial GREEN: 2/2; final broad run below includes both tests and all seven prior corrective cases.
dotnet test tests/Integration/AiControlCenter.Services.IntegrationTests/AiControlCenter.Services.IntegrationTests.csproj --configuration Release --no-restore --filter "FullyQualifiedName~BomKeyFileAllowsOneSignedWorkflowCallback|FullyQualifiedName~WorkflowSignerMatchesKeyRingForBomLineEndingsAndRejectsEmptyMaterial" --logger "console;verbosity=detailed" --maxcpucount:1 --verbosity quiet
dotnet build AiControlCenter.sln --configuration Release --no-restore --maxcpucount:1 --verbosity quiet
dotnet test tests/Integration/AiControlCenter.Services.IntegrationTests/AiControlCenter.Services.IntegrationTests.csproj --configuration Release --no-build --filter "FullyQualifiedName~N8n|FullyQualifiedName~ExternalExecutionApplicationServiceTests|FullyQualifiedName~WorkerConsumerTests|FullyQualifiedName~OrchestratorRunTests|FullyQualifiedName~OrchestratorMigrationTests" --logger "console;verbosity=detailed" --maxcpucount:1 --verbosity quiet
dotnet test tests/Unit/AiControlCenter.Integrations.UnitTests/AiControlCenter.Integrations.UnitTests.csproj --configuration Release --no-build --filter "FullyQualifiedName~N8nAsyncTransportTests|FullyQualifiedName~AgentRuntimeAdapterTests" --logger "console;verbosity=minimal" --maxcpucount:1
git diff --check
```

## Async v2 corrective pass — 2026-11-26

Початковий стан звірено: `feature/stage-5.1-runtime-adapters`, HEAD `50aee17cd8ae272b864efe4c369214d8454b87d9`, **25 modified / 15 untracked / 0 staged**. Повний diff і нові файли відповідають async v2; сторонні правки не перезаписувалися. Нижче — нові докази corrective pass, а не попередні 74/74, 54/54 чи 2/2. **Stage 5.1 partially completed.**

### Обидва P2: RED → GREEN

Тести додано й запущено до production fix: **0/3 passed, 3 failed**, exit 1.

- `KeyARejectsExecutionBWithoutReceiptAndOnlyBoundKeyBCompletes`: очікував **401**, старий глобальний ключ A повертав **202** для execution B.
- `RotationKeepsAcceptedOldVersionAndPinsNewExecutionToNewVersion`: очікував **202** для вже прийнятого execution під старою версією; старий код повертав **401** після зміни поточного ключа.
- `AcceptedV2RevokeRedeliveryThenCallbackReconcilesWithoutRedispatch`: після committed revoke повтор production Worker завершувався **RpcException**, а не успішним PostConsume; тест не падав через власний watchdog.

GREEN нового сфокусованого прогону: **7/7 passed**, skipped 0, exit 0. Перші два P2 закриті persisted key binding і read-only reconciliation, а concurrency/upgrade нижче — нове покриття, не заявлений RED production-дефект.

| Умова                                     | Тест і фактичний результат                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                                               |
| ----------------------------------------- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| Ключ конкретного execution                | `N8nCallbackSafetyTests.KeyARejectsExecutionBWithoutReceiptAndOnlyBoundKeyBCompletes` — PASS: ключ A → execution B дає 401, receipt=0, стан незмінний; B → 202 і одне застосування. Case-alias correlation payload також відхилено.                                                                                                                                                                                                                                                                                                                                                                                                                                      |
| Ротація та fail-closed                    | `RotationKeepsAcceptedOldVersionAndPinsNewExecutionToNewVersion` — PASS: старий execution зберіг версію 1 і перевіряється нею навіть при unavailable current=999; новий пінується до 2, відхиляє 1. `MissingBindingOrRetainedKeyCannotApplyOrCreateReceipt` — PASS: невідома correlation → 404; недоступний bound key → 503, без fallback/receipt/зміни стану.                                                                                                                                                                                                                                                                                                           |
| Accepted → revoke → redelivery → callback | `N8nGatewayWorkerE2eTests.AcceptedV2RevokeRedeliveryThenCallbackReconcilesWithoutRedispatch` — PASS на реальному n8n 2.47.5: Worker отримав оригінал і новий RabbitMQ envelope того самого logical job. Reconciliation лишив Run Running / execution Submitted; callback завершив Run/Step/ExternalExecution Succeeded один раз, n8n усіх статусів **1 → 1**. Queued job утримано PreConsume barrier до committed revoke; він і новий Run заблоковані без upstream ID. Це тестова повторна публікація, не AMQP nack/requeue.                                                                                                                                             |
| Конкурентні callbacks                     | `N8nCallbackSafetyTests.OverlappingCallbacksUseIndependentTransactionsAndApplyOneReceipt(false/true)` — **2/2 PASS**. Перший request тримає production FOR UPDATE lock, другий незалежний scope/transaction реально очікує lock у `pg_stat_activity`; лише тоді barrier відпускається. Однакові bytes → 202/200; різні валідно підписані bytes з тим самим event ID → 202/409. В обох: receipt=1, callback sequence=1, publish/application=1, перший terminal result незмінний. Не послідовний replay.                                                                                                                                                                   |
| Upgrade зі збереженим sync v1             | `N8nGatewayWorkerE2eTests.PreviousSchemaWithCompletedRealN8nV1UpgradesWithoutHistoryLossOrGrantTransfer` — PASS. Production Integrations gRPC/gate/admission/JWT отримав реальний v1 upstream **1** і result з n8n. На попередній Orchestrator schema `20261115195434_HardenExternalExecutionRetention` записано completed N8n Run/Step/execution із цим upstream/result; після `20261126150831_AddN8nAsyncCallbacks` порівняно цілі retained rows Run/Step/execution/admission/grant. Статуси Succeeded і дані незмінні; callback binding null, receipts=0. Зміна connection на v2 не переносить v1 grant; async executions=0. Не порожня schema й не Hermes/Requested. |

У першому GREEN прогоні accepted/revoke Run `9d141bdd-ff8b-46eb-b0be-49c22c73124e`, ExternalExecution `4d7a1f14-9395-8954-a1c0-6388f7e82b75`, upstream **1**. Upgrade fixture: Run `dd935d9f-bc3d-435c-9133-f45b40c57ae7`, Step `2d962f14-ea74-4977-a744-9da2d2425b25`, ExternalExecution `f81ad22b-c41c-4de4-8594-e038d13947a3`, реальний upstream **1**. Це різні disposable n8n fixtures, не повторний запуск одного Run.

### Реалізація та межі

- До HTTP dispatch транзакційно зберігаються UUID correlation, owner/connection/execution/contract і **key reference + version**, без сирого ключа. Operator registry містить точні owner/connection mappings та retained mounted key files. Callback спершу дістає лише bounded correlation lookup hint, потім перевіряє HMAC timestamp+raw bytes виключно persisted key version. Глобальний/поточний fallback відсутній; payload IDs не обирають ключ. Поточна версія потрібна лише для нової реєстрації. n8n signer використовує operator key ring та server-bound reference/version із submission.
- Worker спочатку виконує authenticated read-only `ReconcileExternalExecution`; лише відсутнє execution потребує current capabilities/grant і нової реєстрації. Submitted/v2 використовує збережений binding, terminal/ambiguous не запускається повторно. Новий dispatch завжди проходить чинний grant і durable admission. Revoke не відкликає вже прийнятий результат.
- Незакомічену migration `AddN8nAsyncCallbacks` доповнено nullable key-reference/version columns і відповідними model/snapshot; без backfill та перенесення grants. Основну БД не мігровано.
- Key/concurrency component tests: TCP Kestrel + реальна PostgreSQL, counting status transport; це не повний Gateway E2E. Accepted/revoke та обидва existing async E2E: production Kestrel Gateway/Identity JWT, RabbitMQ/Worker, PostgreSQL, реальний n8n 2.47.5 і справжній callback HMAC. Upgrade fixture бере upstream через production Integrations gRPC, а історичні rows явно записує на попередній schema.
- Sync v1 workflow і format його admission hash не змінені. V2 disabled by default; main stack, DB, credentials та volumes не використано. Model APIs, ручні Runs, staging/commit/push/PR/merge не виконувалися. TOCTOU inspection GET → webhook POST зберігається; exactly-once не заявляється.

### Фінальні нові перевірки corrective pass

- Пов'язаний backend набір: **81/81 passed**, skipped 0, exit 0, 4.72 min. Включає всі сім нових cases, обидва existing async E2E, sync v1 E2E, grant/admission/deadline, Worker/Orchestrator та міграції. Це новий прогін на виправленому коді, не попередні 74/74.
- У цьому прогоні accepted/revoke Run `36ce8925-252b-481e-b49b-18b4cc154f86`, ExternalExecution `40cee126-bde1-5453-b11b-c19d073a2023`, upstream **1**. Звичайний async Run `8b84f963-7998-4783-af03-818d68154fda`, ExternalExecution `5dc274eb-8a08-4353-b262-c1483e9c21a5`; ранній callback Run `f6f37c62-698e-4fbd-b716-fc867d5a591c`, ExternalExecution `22f2564f-69a9-7850-8209-5cfb64228e29`. В усіх окремих fixtures upstream **1**, Run/Step/ExternalExecution **Succeeded**, all-status n8n **1 → 1**, один applied receipt після restart/replay.
- Повторений populated upgrade: Run `3a36a411-c902-455a-9cc4-1cd3d5aaef56`, Step `e920978b-914d-4339-8342-c548ec59140a`, ExternalExecution `f8c2c944-69d3-4360-af58-48a3621ef077`, реальний v1 upstream **1**; історія й v1 grant/admission незмінні.
- Обидва OS-process-crash regressions пройшли з примусовим kill лише дочірнього test process: barrier перед HTTP → n8n **0 → 0**; після acceptance → **1 → 1**. Після нового process обидва повертають Ambiguous, admission OutcomeUnknown/result NULL, transport dispatch відсутній. Це не симуляція новим DI scope.
- Adapter unit suite повторено: **54/54 passed**, skipped 0, exit 0. Release solution build: **0 warnings / 0 errors**. Orchestrator та Integrations EF CLI pending-model checks: **none**. Model checks використовували Infrastructure design-time factories із нефункціональною синтетичною адресою, без звернення до основної БД. Початкова спроба CLI зі startup API не запустила check через відсутність EF.Design у API; повтор із наявним Infrastructure factory пройшов, пакетів не додано.
- Scoped C# whitespace verify та Prettier check — exit 0; `git diff --check` — exit 0. Перевірено всі modified **і untracked** кандидати: conflict markers, credential-pattern matches та generated-artifact paths не знайдено. Sync v1 workflow diff порожній. Початкові nullable warnings у новому upgrade fixture усунуто; наведений Release результат — фінальний чистий build.
- HEAD незмінний `50aee17cd8ae272b864efe4c369214d8454b87d9`; **25 modified / 19 untracked / 0 staged**. Чотири нові файли corrective pass: key-binding contract, API key ring, callback-safety tests і populated-v1 upgrade test; решта — збережений async v2 кандидат та його scoped правки. Повні suites/Angular не запускалися й не заявляються: запитані focused backend/adapter перевірки наведено вище.

```powershell
dotnet test tests/Integration/AiControlCenter.Services.IntegrationTests/AiControlCenter.Services.IntegrationTests.csproj --configuration Release --no-build --filter "FullyQualifiedName~N8n|FullyQualifiedName~ExternalExecutionApplicationServiceTests|FullyQualifiedName~WorkerConsumerTests|FullyQualifiedName~OrchestratorRunTests|FullyQualifiedName~OrchestratorMigrationTests" --logger "console;verbosity=detailed" --maxcpucount:1 --verbosity quiet
dotnet test tests/Unit/AiControlCenter.Integrations.UnitTests/AiControlCenter.Integrations.UnitTests.csproj --configuration Release --no-build --filter "FullyQualifiedName~N8nAsyncTransportTests|FullyQualifiedName~AgentRuntimeAdapterTests" --logger "console;verbosity=minimal" --maxcpucount:1
dotnet build AiControlCenter.sln --configuration Release --no-restore --maxcpucount:1 --verbosity quiet
dotnet ef migrations has-pending-model-changes --project src/Services/Orchestrator/AiControlCenter.Orchestrator.Infrastructure --startup-project src/Services/Orchestrator/AiControlCenter.Orchestrator.Infrastructure --context OrchestratorDbContext --configuration Release --no-build
dotnet ef migrations has-pending-model-changes --project src/Services/Integrations/AiControlCenter.Integrations.Infrastructure --startup-project src/Services/Integrations/AiControlCenter.Integrations.Infrastructure --context IntegrationsDbContext --configuration Release --no-build
git diff --check
```

## Первинна async v2 реалізація — історичні результати до corrective pass

Наведені в цьому розділі 74/74, 54/54 та 2/2 належать попередньому проходу. Два знайдені згодом P2 та нові перевірки виправленого коду описано вище; цей розділ не є новим доказом їх закриття.

Baseline: branch `feature/stage-5.1-runtime-adapters`, HEAD `50aee17cd8ae272b864efe4c369214d8454b87d9`, чисте робоче дерево. Додано окремий disabled-by-default `aicontrolcenter.n8n-async.v2`; синхронний workflow v1 не змінено, старі grants не переносяться. **Stage 5.1 partially completed.** Повний [контракт, конфігурація та межі](../architecture/n8n-async-v2.md).

- Production entry points на TCP Kestrel, справжні Gateway/Identity login + password change, RabbitMQ/Worker, migrated PostgreSQL і pinned реальний n8n **2.47.5**. Штатні JWT, per-connection grant, published-workflow verifier, durable admission та callback HMAC не підмінені. Test-only relay зберігає оригінальні bytes/signature й дає barriers; DNS bridge веде до ізольованого n8n. Це не новий deployment application images через Compose; попередній Compose-запис нижче стосується іншого HEAD.
- Orchestrator комітить випадкову callback correlation до dispatch; вона прив'язана до persisted ExternalExecution/owner/connection/async contract. Callback URL задає сервер. HMAC-SHA256 перевіряється над timestamp і сирим body до JSON parsing, fixed-time comparison; окремий callback key, вікно -300/+30 секунд, максимум 32768 bytes і один 10-секундний deadline. Owner/Run ID із callback body не приймаються.
- HTTP **202 accepted** залишає Run/Step незавершеними, ExternalExecution — **Submitted**, без result. Пізніший callback атомарно комітить receipt і **Succeeded / Succeeded / Succeeded** через наявні Run lock/UnitOfWork/outbox. Ack надсилається після commit. Останній нормальний E2E: Run `73f9ceae-311b-437e-9245-845d8cff6bdf`, ExternalExecution `59de9efa-2a9f-8157-9399-2de9430deaaa`, upstream n8n execution **1**, збережений результат `n8n async deterministic execution 1 completed`.
- У власній історії n8n перевірено всі статуси: **1 → 1** після replay, справжнього restart Orchestrator host зі збереженою БД і пізньої події. Той самий event/body не застосовано вдруге; один applied receipt і незмінні Run revision/result/Step/ExternalExecution. Same event ID + інші bytes → 409. Неправильний підпис, body tampering під старим підписом, expired timestamp, невідома correlation, чужий connection і завеликий body відхилені без зміни стану.
- Ранній callback відтворено окремим barrier: доставка справжньої HTTP acceptance відповіді Worker утримується до застосування callback. Persisted execution проходить **Dispatching → Succeeded**, а пізній Worker report не переписує статус/upstream ID/result. У фінальному вузькому прогоні: Run `78fe35fa-220e-44b7-b355-8e88779a2563`, ExternalExecution `2d3dd9be-4090-e05d-b780-499a01638b95`, upstream **1** у його окремому fixture.
- Пізні callbacks після timeout або failure перевірені окремо seeded lifecycle fixtures без додаткового webhook dispatch. Deadline переводить невідомий async outcome в **Ambiguous**, Run/Step у Failed. Пізня подія записується як ignored без зміни terminal outcome. Retry/fallback/Resume не відкриваються.
- Нова Orchestrator migration **`20261126150831_AddN8nAsyncCallbacks`** додає nullable binding та retained receipts з FK Restrict. Migration regressions пройшли upgrade/rollback/re-upgrade, pending model check та populated historical execution: старі записи залишилися без callback binding, історія й restrictive deletion збережені. Integrations schema не змінена; її pending-model check також clean.

Нові результати цього проходу:

- Adapter unit tests: **54/54 passed**, skipped 0, включно з п'ятьма новими async transport cases; повторені на фінальних Release assemblies.
- Фінальний вузький async E2E на Release assemblies після додавання raw-body tampering assertion: **2/2 passed**, skipped 0, exit 0. Обидва варіанти повторно перевірили підпис n8n, lifecycle, restart/replay, негативні callbacks і **1 → 1**; це окремі ізольовані fixtures, не два executions одного Run.
- Пов'язаний backend набір: **74/74 passed**, skipped 0, exit 0; async E2E, sync v1 E2E, control/admission/deadline/crash, Worker, Orchestrator Run і migrations. Реальні forced-process-crash cases зберегли upstream **0 → 0** до HTTP та **1 → 1** після acceptance, без redispatch.
- Release solution build: **0 warnings / 0 errors**. EF CLI pending-model checks Orchestrator/Integrations: **none**. Scoped C# whitespace formatter і Prettier пройдені; `git diff --check`, conflict-marker та candidate secret/artifact scans — clean.
- Перший широкий прогін: **61 passed / 13 failed**. Причини — historical fixture вставляв поточну EF-модель у стару schema без callback columns; інший cleanup TRUNCATE не включав нову receipt FK-таблицю. Виправлено лише fixtures: параметризований INSERT старих columns та явний список test cleanup tables, без CASCADE або послаблення production FK. Повтор **74/74** вище є новим результатом. Окремий перший unit запуск не стартував через sandbox VSTest IPC/pipe, його не зараховано; з дозволеним локальним IPC — **54/54**, timeout не збільшувався.

Команди перевірки:

```powershell
dotnet test tests/Unit/AiControlCenter.Integrations.UnitTests/AiControlCenter.Integrations.UnitTests.csproj --configuration Release --no-build --filter "FullyQualifiedName~N8nAsyncTransportTests|FullyQualifiedName~AgentRuntimeAdapterTests" --logger "console;verbosity=minimal" --maxcpucount:1
dotnet test tests/Integration/AiControlCenter.Services.IntegrationTests/AiControlCenter.Services.IntegrationTests.csproj --configuration Release --no-restore --filter "FullyQualifiedName~N8n|FullyQualifiedName~ExternalExecutionApplicationServiceTests|FullyQualifiedName~WorkerConsumerTests|FullyQualifiedName~OrchestratorRunTests|FullyQualifiedName~OrchestratorMigrationTests" --logger "console;verbosity=detailed" --maxcpucount:1 --verbosity quiet
dotnet build AiControlCenter.sln --configuration Release --no-restore --maxcpucount:1 --verbosity quiet
dotnet test tests/Integration/AiControlCenter.Services.IntegrationTests/AiControlCenter.Services.IntegrationTests.csproj --configuration Release --no-build --filter "FullyQualifiedName~SignedAsyncCallbackCompletesOneRun" --logger "console;verbosity=detailed" --maxcpucount:1
git diff --check
```

Лише автоматизовані ізольовані fixtures із тестовими секретами та deterministic workflow без AI. Основний stack/DB/credentials/volumes, Hermes/OpenClaw, model APIs, ручні Runs, staging/commit/push/PR/merge не використовувалися. Новий контракт не активовано поза тестами. TOCTOU inspection GET → webhook POST не усунуто; exactly-once чи завершення всього Stage 5.1 не заявляються.

Сукупний кандидат async v2 і corrective passes (25 modified / 20 untracked / 0 staged; без generated build outputs):

```text
docs/architecture/agent-runtime-adapters.md
docs/architecture/n8n-async-v2.md
docs/verification/stage-5.1-acceptance.md
docker/n8n/workflows/aicontrolcenter-n8n-async-v2.json
src/BuildingBlocks/AiControlCenter.Grpc.Contracts/Protos/agent_execution.proto
src/Gateway/AiControlCenter.Gateway/appsettings.json
src/Services/Integrations/AiControlCenter.Integrations.Api/AgentRuntimeExecutionGrpcService.cs
src/Services/Integrations/AiControlCenter.Integrations.Api/appsettings.json
src/Services/Integrations/AiControlCenter.Integrations.Application/AgentRuntimeModels.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/AiControlCenter.Integrations.Infrastructure.csproj
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Runtimes/AgentRuntimeAdapters.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Runtimes/N8nAsyncContract.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Runtimes/N8nAsyncTransport.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Runtimes/N8nWorkflowVerifier.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Runtimes/PostgresN8nDispatchAdmission.cs
src/Services/Integrations/AiControlCenter.Integrations.Infrastructure/Runtimes/PostgresN8nExecutionControl.cs
src/Services/Orchestrator/AiControlCenter.Orchestrator.Api/Grpc/RunProgressGrpcService.cs
src/Services/Orchestrator/AiControlCenter.Orchestrator.Api/N8nCallbackEndpoints.cs
src/Services/Orchestrator/AiControlCenter.Orchestrator.Api/N8nCallbackKeyRing.cs
src/Services/Orchestrator/AiControlCenter.Orchestrator.Api/N8nCallbackOptions.cs
src/Services/Orchestrator/AiControlCenter.Orchestrator.Api/Program.cs
src/Services/Orchestrator/AiControlCenter.Orchestrator.Api/appsettings.json
src/Services/Orchestrator/AiControlCenter.Orchestrator.Application/ExternalExecutionApplicationService.cs
src/Services/Orchestrator/AiControlCenter.Orchestrator.Application/N8nCallbackApplicationService.cs
src/Services/Orchestrator/AiControlCenter.Orchestrator.Application/N8nCallbackKeyBinding.cs
src/Services/Orchestrator/AiControlCenter.Orchestrator.Domain/ExternalExecution.cs
src/Services/Orchestrator/AiControlCenter.Orchestrator.Domain/N8nCallbackReceipt.cs
src/Services/Orchestrator/AiControlCenter.Orchestrator.Infrastructure/DependencyInjection.cs
src/Services/Orchestrator/AiControlCenter.Orchestrator.Infrastructure/Persistence/ExternalExecutionConfiguration.cs
src/Services/Orchestrator/AiControlCenter.Orchestrator.Infrastructure/Persistence/N8nCallbackReceiptConfiguration.cs
src/Services/Orchestrator/AiControlCenter.Orchestrator.Infrastructure/Persistence/N8nCallbackRepository.cs
src/Services/Orchestrator/AiControlCenter.Orchestrator.Infrastructure/Persistence/Migrations/20261126150831_AddN8nAsyncCallbacks.cs
src/Services/Orchestrator/AiControlCenter.Orchestrator.Infrastructure/Persistence/Migrations/20261126150831_AddN8nAsyncCallbacks.Designer.cs
src/Services/Orchestrator/AiControlCenter.Orchestrator.Infrastructure/Persistence/Migrations/OrchestratorDbContextModelSnapshot.cs
src/Services/Worker/AiControlCenter.Worker.Service/Messaging/AiAgentRunConsumer.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/N8nAsyncGatewayWorkerTests.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/N8nAsyncUpgradeTests.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/N8nCallbackConfigurationTests.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/N8nCallbackKeyEncodingTests.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/N8nCallbackSafetyTests.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/N8nExecutionControlTests.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/N8nGatewayWorkerE2eTests.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/OrchestratorMigrationTests.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/OrchestratorRunTests.cs
tests/Unit/AiControlCenter.Integrations.UnitTests/N8nAsyncTransportTests.cs
```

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
