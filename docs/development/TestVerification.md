# 测试发现、分片与完整性校验

本页说明 `script/verification/test_plan.py` 及其反例测试 `script/verification/test_test_plan.py`。它们是 CI 与本地共用的测试计划生成器和执行结果校验器，用来替代手写的 `FullyQualifiedName` 白名单筛选。

## 发现真实测试集合

- 使用真实工具链发现测试：`plan` 对已构建的 Domain 与 Service 测试程序集运行 `dotnet test <项目> --configuration Release --no-build --list-tests`，保留 Theory 展出的每一个用例显示名（包含参数；超长参数按 xunit 相同规则截断），并保留重复显示名的重数。
- 每个用例再拆分为“类、方法、完整方法名”。方法名（`FullyQualifiedName`）是所有 Theory 用例共享的测试标识，也是生成套件过滤器的依据。
- 当前基线（2027-01-02，提交 `5c1e3ce`）：Service 项目 120 个类、690 个方法、1188 个用例；Domain 项目 2 个类、24 个方法、24 个用例。

## PostgreSQL 测试的分类判据

分类不依赖类名是否包含 `Postgres`，而是检查每个 Service 测试类源码类体（支持 partial class 合并、注释/字符串/原始字符串屏蔽）中的可验证证据：

- 引用 `PostgresTestDatabase` 或 `ScratchDatabase`；
- 读取 `MISTAKE_*_TEST_CONNECTION` 或 `MISTAKE_BACKUP_TEST_PG_CONTAINER` 环境变量。

满足任一条件即归类为 `postgres`，并记录该类所需的连接环境变量；否则归类为普通 `service`。

以下情况会让 `plan` 以非零退出并列出具体类或变量，阻止遗漏继续静默存在：

- 发现的测试类在源码中找不到类声明，或类体内没有 `[Fact]` / `[Theory]`；
- 普通测试类引用了 `SkipException`（不能以动态跳过掩盖数据库依赖）；
- PostgreSQL 测试类引用了未映射到 CI 环境的 `MISTAKE_*` 变量。

当前基线分类结果：PostgreSQL 61 个类、302 个方法、488 个用例；普通 Service 59 个类、388 个方法、700 个用例。基线提交上的漏测（旧 CI 手工过滤器未选中）：39 个类、211 个方法、379 个用例；旧 CI 的 PostgreSQL 选择覆盖 25 个类、91 个方法、109 个用例。

## 动态套件与分片

`plan` 把全部用例按“每个方法恰好属于一个套件”分区，并为每个套件生成过滤器：整个类都归属该套件时生成 `FullyQualifiedName~命名空间.类.`，否则生成精确的 `FullyQualifiedName=命名空间.类.方法` 子句并以 `|` 连接。

| 套件 | 内容 | 说明 |
|---|---|---|
| `domain` | Domain 项目全部测试 | 不连接数据库 |
| `service-fresh-process` | `ExtractionImageTests.CrossPageCompositionFlattensTransparentRegionsOntoWhite` | 必须在初始化 ImageMagick 之前的独立进程中运行；脚本内固定声明并在测试消失时让 `plan` 失败 |
| `service-portable` | 其余普通 Service 测试 | 不提供任何数据库连接变量 |
| `postgres-1` … `postgres-4` | 非备份恢复的 PostgreSQL 测试类 | 按用例数贪心均衡，默认 4 片（`--postgres-shards` 可调），每片 120 个用例 |
| `postgres-backup` | `BackupRestorePostgresTests` | 需要 `MISTAKE_BACKUP_TEST_PG_CONTAINER` 在运行器上执行 `docker exec ... pg_dump/pg_restore`，单独成片 |

每个 PostgreSQL 任务都在独立、可销毁的 `postgres:15` service 容器上运行，CI 为其注入：

- `MISTAKE_MIGRATION_TEST_CONNECTION`
- `MISTAKE_READONLY_TEST_CONNECTION`
- `MISTAKE_LEGACY_GUARD_TEST_CONNECTION`
- `MISTAKE_BACKUP_TEST_CONNECTION`
- `MISTAKE_BACKUP_TEST_PG_CONTAINER`（该 job 的 postgres service 容器 id）

不连接生产数据库，也不使用真实业务资料。`run-suite` 在执行前检查套件声明的全部环境变量，缺失时以退出码 2 明确阻塞。

## 完整性校验

预期集合只由构建后的真实测试发现生成，与实际执行结果无关。`run-suite` 先写入带本次计划 `runToken` 的执行标记，再以 `dotnet vstest <已构建程序集> --TestCaseFilter:<生成的过滤器> --logger:trx` 运行套件，然后校验 TRX：

- 报告必须存在、非空、是完整 XML，且 `<TestRun>`、`<Times>`、`<ResultSummary>` 与 `Counters` 齐全；
- `Counters.total/passed/failed/notExecuted` 必须与结果行一致，结果行必须包含 `testName`、`testId`、`outcome`，重复 `executionId` 视为损坏；
- 以显示名为键比较预期与实际的多重集合：缺一条、重复一条、总数相同但对象不同、多出计划外结果都会失败；
- 任何 `Failed` 失败；任何 `NotExecuted`/其他非通过结果默认按“意外跳过”失败；只有计划 `allowedSkips` 明确列出且其 `requiresSuite` 的证明文件也属于同一 `runToken` 时才允许跳过；
- 报告创建时间不得早于计划生成时间，也不得早于本次执行标记；文件 mtime 不得早于标记；`runToken` 必须匹配；
- 校验计划记录的 `Emenda.Domain.Tests.dll`、`Emenda.Service.Tests.dll`、`Emenda.Host.dll`、`Emenda.Service.dll`、`Emenda.Database.dll` 的 SHA-256，旧构建或替换产物不能冒充；
- 校验通过后写出 `proofs/<suite>.proof.json`，绑定 `runToken`、套件 id 与 TRX 的 SHA-256。

聚合门禁 `verify-run` 检查全部计划套件都有 TRX 与证明文件、证明中的 TRX 哈希一致、没有计划外的 `*.trx`，并重新核对每个 TRX 与预期集合；缺任一分片、任一测试套件未执行都会失败。

## 反例自测

```bash
python3 -m unittest discover -s script/verification -p "test_test_plan.py" -v
```

共 20 个反例测试（临时目录 + 合成 TRX），证明：完整正确结果通过（含参数化用例）；空报告、零执行、缺一条、重复一条、总数相同但对象不同、缺分片、损坏报告（截断/计数器不一致/缺字段）、失败测试、意外跳过均被拒绝；允许跳过但专项套件未执行被拒绝，专项执行后通过；旧计划 schema、旧构建产物、过期报告、错误 `runToken`、证明与 TRX 哈希不匹配被拒绝；新增 PostgreSQL 测试自动进入分片，新增未知连接变量或无法分类的测试类阻止计划；参数化用例按显示名与重数比较不被误判为重复；并演示旧式“仅看退出码”检查会接受不完整报告，而新校验器拒绝。

## CI 组织与成本

`.github/workflows/ci.yml` 中：

1. `build-and-plan` 只恢复、构建一次，生成计划，运行并校验 Domain 套件，然后上传计划、构建产物与 Domain 报告；
2. `service-tests-without-postgres` 下载构建产物与计划，在无数据库环境中依次运行 `service-fresh-process` 与 `service-portable`；
3. `postgres-tests` 使用由计划输出生成的矩阵（`postgres-1..4` 与 `postgres-backup`），每个分片一个独立 `postgres:15` service，并行运行，不再在 YAML 中维护任何测试类或方法白名单；
4. `gate`（检查名保持 `Backend build and tests`）汇总所有测试任务，运行 `verify-run`。因此普通 Service 测试与全部 PostgreSQL 测试都在这个既有必需检查之内，不需要修改远端分支保护设置；
5. `container-build` 保持不变。

旧的重复构建、重复执行（`StorageSizing...` 同时出现在组合过滤器和独立步骤、`CrossPage...` 同时出现在普通过滤器和独立步骤）已消除；测试任务只下载构建产物，不重复 restores/build。

## 已知限制

- 本机整改环境没有 Docker、PostgreSQL 15 与 WSL，因此 PostgreSQL 套件、聚合门禁中的 PostgreSQL 报告以及 GitHub Actions 远端运行无法在本机执行；本机只真实执行并校验了 `domain`、`service-fresh-process`、`service-portable`（699 用例，1 分 53 秒），并验证全部 8 个生成过滤器经 `vstest --ListTests` 精确匹配预期集合。
- `allowedSkips` 机制目前在所有真实套件中为空；其“允许跳过但专项未执行则拒绝”的行为由反例测试覆盖。
