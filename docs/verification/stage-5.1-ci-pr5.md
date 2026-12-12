# PR #5 — мінімальне виправлення CI fixtures

Baseline: `5eb1e7d24a66aced2c088c5967e32f1254acf6d5`, локальна гілка `fix/stage-5.1-ci` в окремому worktree. Нижче збережено результати implementation/review до публікації CI-фіксу в [PR #5](https://github.com/SqeeZarion/AiControlCenter/pull/5); окремий повтор після P3 описано нижче. Локальні результати не є новим GitHub Actions run або дозволом на merge.

## Першопричини 23 падінь GitHub CI

Джерело: [run 48906029579](https://github.com/SqeeZarion/AiControlCenter/actions/runs/48906029579), job `build-and-test`. Backend build пройшов; Services Integration Tests — **315 passed / 23 failed / 0 skipped**. Frontend steps не виконувалися.

| Cases | Первинна помилка                                                                                                                                                                           | Що насправді було перевірено до відмови                                                                                                                                              |
| ----- | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ | ------------------------------------------------------------------------------------------------------------------------------------------------------------------------------------ |
| 15    | Standalone test hosts успадковували application `Kestrel:Endpoints`: додаткові `8080/8081`, `Assert.Single` бачив три адреси, наступні hosts отримували address-in-use                     | Спільна ініціалізація: OpenClaw Worker recovery 7, n8n Gateway/Worker 7, RabbitMQ Worker 1. Основні assertions цих cases ще не виконувалися                                          |
| 5     | Shared recovery fixture очікував старий connection health `Unsupported`, хоча після відокремлення health від admission новий connection без paired credentials має `Degraded / NotChecked` | Shared `InitializeAsync` assertion; це не п'ять незалежних recovery-дефектів                                                                                                         |
| 1     | Current EF model робив INSERT `agent_runs.system_instruction_mode` у схему `20261113154236_AddExternalExecutionCancellationMarkers`, де колонки ще немає                                   | `SaveChangesAsync` historical seed, не сама upgrade migration                                                                                                                        |
| 2     | OpenClaw `prepare`: один watchdog, один пригнічений `setup_failed`; обидва до перевірки runtime execution                                                                                  | CI fixture не зберіг stderr перед watchdog. Точний прихований stderr того timeout з CI відновити неможливо; нижче наведені окремі локальні відтворення, а не вигадана деталізація CI |

## Мінімальні зміни

- Standalone gRPC host, callback relay і RabbitMQ probe очищають успадковані configuration sources. Host, який сам записує settings, додає in-memory provider. Ефемерні listeners та паралельність збережені; production Kestrel configuration не змінена.
- `HistoricalOrchestratorRunSeed` використовує явний перелік старих колонок для Run/Steps, а не current EF INSERT. Обидва populated upgrade-тести дійсно починають зі старої схеми. Після upgrade збережено всі старі поля; новий instruction mode перевіряється окремо як null, а не мовчки ігнорується. n8n v1 history включає реальний fixture upstream ID, terminal result/Step, admission і grant; новий v2 grant не видається.
- Health assertion тепер перевіряє фактичні `Degraded / NotChecked` та окремо default-off, `VerifiedContract=false`, `SupportsStart=false`, selection denial і gRPC `FailedPrecondition`. Admission не послаблено.
- Pure file preparation виконується локальним Node від імені test host. Pinned upstream SDK імпортується лише у фазах, де він потрібний. Deadline preparation залишається 30 секунд.
- CI явно завантажує ті самі OpenClaw/transport images до backend tests. Image acquisition відокремлена від bounded runtime operations; job timeout 30 хвилин, connect/read/handshake/runtime watchdogs і assertions не збільшені, автоматичних повторів не додано.

### Дефекти, що проявилися лише після розблокування setup

- У populated real-n8n upgrade case був такий самий current-model INSERT у стару схему; він тепер використовує спільний historical seed. Перевіряється наявність callback migration і реальна latest migration, без застарілого припущення, що callback migration досі остання.
- Для native Linux callback hostname міг резолвитися на інший host. Контрольований ephemeral HTTP listener: без явного gateway запит завершився timeout, з `host-gateway` — HTTP 200. Linux-only `ExtraHosts` у test container виправляє маршрут; Windows/Desktop configuration незмінна.
- Linux reproduction старого `prepare`: каталог UID 1001/mode 0755, Node UID 1000, перший запис `settings.json` — **EACCES**, зовнішній safe code — `setup_failed`. Виправлена preparation під UID власника створює валідні файли mode 0600, без `agent` або model calls.
- Native Linux cold-cache спроба досягла startup watchdog до появи pinned image; окремий image pull завершився успішно. Це окремо підтверджує необхідність image prerequisite, не є доказом прихованого stderr первинного CI timeout.
- Backend fixture міг читати private settings до завершення `init`; у власному container log безпечно підтверджено `EACCES`. Тепер backend залежить від успішного init. Paired material копіюється всередині fixture containers UID 1000: test-host UID не мусить читати private files або записувати в directory mode 0700. Interop proof після P3 читається лише з private transport directory, без копіювання у shared fixture. Ключі не робляться world-readable.

## Фактичні локальні прогони

Linux: Ubuntu 22.04 WSL, native Docker 29.1.3, synthetic UID 1001 з доступом лише до test orchestration, portable **.NET SDK 10.0.302 / Node 24.18.1 / npm 11.16.0**. Це isolated source-copy runner, не application-images deployment. SHA-256 усіх **11 functional files** збігаються з fix worktree; manifest збережено поза Git. Main stack, його БД, credentials і volumes не використовувалися; model APIs не викликалися.

| Перевірка фінального functional кандидата                                                             | Результат                                                                            |
| ----------------------------------------------------------------------------------------------------- | ------------------------------------------------------------------------------------ |
| Linux Release solution build                                                                          | **PASS, 0 errors / 20 warnings**; warnings — existing dependency audit, не приховані |
| Linux — усі 23 cases початкового CI failure set                                                       | **23 passed / 0 failed / 0 skipped**                                                 |
| Linux — повний Services Integration Tests                                                             | **338 passed / 0 failed / 0 skipped**, 8 хв 44 с                                     |
| Linux — frontend workflow steps після повного backend suite                                           | `npm ci` і production build PASS; **158/158 tests**, 23 files                        |
| Windows — ті самі frontend workflow argv, Node 24.18.1                                                | `npm ci` і production build PASS; **158/158 tests**, 23 files                        |
| Windows — короткий повтор recovery + populated retention migration після уточнення in-memory provider | **8/8 passed**, skipped 0                                                            |
| Linux — architecture/dependency rules                                                                 | **3/3 passed**, skipped 0                                                            |
| Native Linux permission та callback-route probes                                                      | EACCES → successful private preparation; timeout → HTTP 200                          |
| Scoped Prettier, git diff --check, Compose config з .env.example                                      | PASS; стек не запускався                                                             |
| Scope/conflict/secret-pattern/generated-artifact scan                                                 | Усі 12 файлів, findings 0; 11 functional SHA незмінні після Linux прогону            |
| Захищена Stage 5.2 copy та її індекс                                                                  | Усі 26 SHA-256 збігаються; індекс byte-for-byte незмінний                            |

### P3 — приватний interop proof, новий прогін 2026-12-12

Canonical payload `proof.json` містить синтетичний device token, тому це не public artifact. Копіювання у shared `/fixture` прибрано: pinned-upstream interop читає його на місці з `/transport-state`, directory mode `0700`, owner/reader UID `1000`. Це захист приватним каталогом, а не твердження про `0600` самого proof від моменту створення. Proof і його вміст не включаються в logs, safe evidence або CI artifacts; evidence містить лише булеві assertions та UID.

Новий ізольований Linux source-copy прогін під непривілейованим UID `1001`, Docker Server `29.1.3`, .NET SDK `10.0.302`, Node `24.18.1`: `OpenClawTransportE2eTests` — **2 passed / 0 failed / 0 skipped**, **2 хв 32 с**. Transport-контейнер і pinned interop reader працюють під UID `1000`; canonical/signature interop PASS. Окремий container exec під UID `1001` отримав `EACCES` при читанні private proof; shared `/fixture/proof.json` відсутній. Збережено assertions **1 upstream Run / 1 completion POST**, а onboarding case — без dispatch. Це transport E2E, не application-images Gateway/Worker deployment.

Попередні **23/23**, **338/338**, **158/158** та **3/3** у таблиці вище не видаються за результати цього P3-повтору. Production-код, залежності й захищена Stage 5.2 copy не змінені; status GitHub Actions треба перевіряти окремо на опублікованому SHA.

Попередні невдалі локальні спроби не видаються за GREEN: pre-fix Windows — 0/23 (також environmental Docker subnet-pool exhaustion); перша patch-ітерація — 15/23 (7 cases потребували in-memory configuration provider, один masked n8n historical seed). Перший Linux прогін — 17/23, 6 failures до native routing/ownership/pre-pull fixes; він містив довгу паузу середовища, тому elapsed time непридатний як performance evidence, а тимчасовий TRX не зберігся після очищення `/tmp`. Фінальний runner використовує окреме durable scratch directory і копіює TRX поза репозиторієм.

Для локального subnet-pool blocker видалено лише чотири перевірені порожні мережі завершених тестів; main networks звірено до/після, volumes не видалялися. Глобальний prune, reset Docker/WSL і cleanup основного стека не виконувалися.

## Окремі застереження, не виправлені цим CI-кандидатом

- Restore/build повідомляють existing NuGet advisories для `Microsoft.Bcl.Cryptography 10.0.2` та `Microsoft.Extensions.Identity.Core 10.0.10`. Залежності не змінені й warnings не пригнічені.
- `npm ci` повідомляє 8 advisories. Додатковий production-only audit повертає **1 high** для транзитивного `ws 7.5.13`: [GHSA-37g9-w4hg-h9qr](https://github.com/advisories/GHSA-37g9-w4hg-h9qr). Audit має nonzero exit; це не PASS і не крок чинного workflow. Dependency/security remediation потребує окремого погодження; `npm audit fix` не застосовувався.
- Локальний Linux runner максимально наближений за SDK/Node/UID, але не є самим GitHub `ubuntu-latest`. Новий GitHub CI без commit/push не запускався; PR досі має старий failure run.
- Це не новий Gateway/Worker Compose proof, не main-stack rollout, не real-LLM test. Default-off OpenClaw, grants, WSS/TLS, sync/async contracts, production dispatch/recovery і migrations не змінювалися. Статус погодженого Stage 5.1 scope не переписується.

## Файли кандидата

```text
.github/workflows/ci.yml
tests/Fixtures/OpenClawTransport/setup.mjs
tests/Integration/AiControlCenter.Services.IntegrationTests/HistoricalOrchestratorRunSeed.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/N8nAsyncGatewayWorkerTests.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/N8nAsyncUpgradeTests.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/N8nGatewayWorkerE2eTests.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/OpenClawGatewayWorkerRecoveryE2eTests.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/OpenClawTransportE2eTests.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/OpenClawWorkerRecoveryTests.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/OrchestratorMigrationTests.cs
tests/Integration/AiControlCenter.Services.IntegrationTests/WorkerRabbitMqTransportTests.cs
docs/verification/stage-5.1-ci-pr5.md
```

Жоден production source, migration, package/lock file не змінено. На кінець вихідного implementation/review захищена копія Stage 5.2 звірена за SHA-256 усіх 26 файлів та байтів індексу: гілка й HEAD ті самі, **0 staged / 10 modified / 16 untracked**. У fix worktree тоді було **0 staged / 10 modified / 2 untracked**, HEAD — baseline; кандидат залишався незакоміченим. Окремо погоджені commit/push після P3 не перетворюють ці локальні PASS на результат GitHub CI; remote PR #5 потребує нового Actions run на SHA CI-фіксу.
