# 自动化与发布

Emenda 使用 GitHub Actions 进行验证与发布。工作流参照维护者的其他产品仓库（Lexarbor、Doctheca、StructaDoc）：拉取请求先验证，`main` 发布移动的 edge 镜像，语义化版本标签发布版本镜像与 GitHub Release。

## 工作流

| 工作流 | 触发 | 作用 |
|---|---|---|
| [`ci.yml`](../../.github/workflows/ci.yml) | `push` 到 `main`、`pull_request` 到 `main`、`workflow_call`、`workflow_dispatch` | `build-and-plan` 只恢复并构建一次，运行真实测试发现生成计划、执行 Domain 套件并上传计划与构建产物；`service-tests-without-postgres` 复用产物运行普通 Service 套件与独立进程套件；`postgres-tests` 按计划动态生成的矩阵（4 个均衡分片与一个备份恢复分片）在各自独立的 `postgres:15` service 容器中并行运行；`gate`（检查名 `Backend build and tests`）下载全部 TRX 并使用 `verify-run` 复核完整集合；同时构建不推送的容器镜像。 |
| [`release.yml`](../../.github/workflows/release.yml) | 标签 `v*.*.*` | 校验语义化版本，通过 `ci.yml` 重新验证，发布带 SBOM 与来源证明的 amd64/arm64 GHCR 镜像并创建 GitHub Release。合并到 `main` 不构建也不发布镜像。 |
| [`codeql.yml`](../../.github/workflows/codeql.yml) | 推送到 `main`、拉取请求、每周计划、手动 | 对 `actions` 与 `csharp` 执行 CodeQL 分析。 |
| [`dependency-review.yml`](../../.github/workflows/dependency-review.yml) | 到 `main` 的拉取请求 | 高或更高严重级别的依赖变更会让拉取请求失败。 |
| [`registry-cleanup.yml`](../../.github/workflows/registry-cleanup.yml) | 每周计划、手动 | 在保留窗口后删除无法由任何标签到达的 GHCR 镜像版本，遍历多平台索引与证明引用图以避免部分删除。曾用的移动标签（默认 `edge`）按退役处理。支持手动 dry run。 |

Dependabot 在 [`.github/dependabot.yml`](../../.github/dependabot.yml) 中配置 NuGet、Dockerfile 基础镜像与 GitHub Actions。

## 测试任务与完整性

测试计划由 `script/verification/test_plan.py` 从已构建程序集的 `dotnet test --list-tests` 真实发现生成。PostgreSQL 测试由测试类源码中的可验证证据（`PostgresTestDatabase`、`ScratchDatabase`、`MISTAKE_*_TEST_CONNECTION`）自动分类，不再在 YAML 中维护手写 `FullyQualifiedName` 列表。

- 构建任务生成 `test-plan` 与 `test-build` 产物，后续测试任务只下载产物，使用 `dotnet vstest` 运行，不重复 restore/build。
- 每个测试任务生成带 `runToken` 的执行标记，并用独立生成的预期集合校验 TRX（缺项、重复、总数相同但对象不同、失败、意外跳过、损坏、过期或来自其他构建的报告都会失败）。
- `postgres-tests` 的每个矩阵条目使用独立、可销毁的 `postgres:15` service 容器，并注入全部任务专用测试连接变量与备份容器 id。
- `gate` 的检查名保持 `Backend build and tests`，其 `needs` 包含构建任务、普通 Service 测试任务与全部 PostgreSQL 矩阵任务，并执行 `verify-run` 检查所有套件报告与证明文件齐全。因此既有的必需检查已覆盖普通 Service 测试与全部 PostgreSQL 测试，无需修改远端分支保护设置；任一测试任务失败、被跳过或缺少分片报告都会使该检查失败。
- 旧流程中重复的构建与重复执行（`StorageSizing...`、`CrossPage...` 的独立步骤）已合并进生成计划和分片。

详见[测试发现、分片与完整性校验](TestVerification.md)。

## 本地验证

CI 中的命令与本地一致：

```bash
dotnet restore src/Emenda.sln
dotnet build src/Emenda.sln --configuration Release --no-restore
python3 script/verification/test_plan.py plan --repo-root . --configuration Release --output /tmp/emenda-test-plan.json
python3 script/verification/test_plan.py run-suite --plan /tmp/emenda-test-plan.json --suite domain --results-dir /tmp/emenda-test-results --repo-root .
python3 script/verification/test_plan.py run-suite --plan /tmp/emenda-test-plan.json --suite service-fresh-process --results-dir /tmp/emenda-test-results --repo-root .
python3 script/verification/test_plan.py run-suite --plan /tmp/emenda-test-plan.json --suite service-portable --results-dir /tmp/emenda-test-results --repo-root .
```

数据库套件由各自的 `MISTAKE_*_TEST_CONNECTION` 控制，需要任务专用的可销毁 PostgreSQL 15 容器；`postgres-backup` 还需要提供与服务器主版本一致的 `pg_dump`/`pg_restore` 容器 id。未提供这些环境时，生成的计划与 `run-suite` 会明确报告阻塞，而不是跳过并计为通过。发布预演（`script/build-script/06-mistake.minimal-source-rehearsal.sh`）会在仓库外构建并测试导出的发布闭包。

## 仓库设置

- GHCR 包 `ghcr.io/philfanzhou/emenda` 是公开的，可匿名拉取。
- 已启用 CodeQL；`main` 上的首次运行确定了代码扫描结果。
- `main` 受必需状态检查 `Backend build and tests`、`Container image build`、`Analyze actions`、`Analyze csharp` 与 `Review dependency changes` 保护。强制推送与删除被禁用，仓库管理员同样受保护，因此每次进入 `main` 的变更都经由检查全部通过的拉取请求。现在 `Backend build and tests` 门禁包含普通 Service 测试与全部 PostgreSQL 分片。发布标签不是分支推送，不受影响。
- Dependabot 已为 NuGet、Dockerfile 基础镜像和 GitHub Actions 配置，安全更新已启用。
