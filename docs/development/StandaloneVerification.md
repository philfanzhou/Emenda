# 独立服务隔离验收

`script/verification/standalone.py` 是新调用方的可重复验收入口。它不启动旧平台、不连接生产数据库、不运行构建或测试项目，也不改全局 Docker context。仅使用 Python 3.10+ 标准库、Docker CLI；本机没有运行中的 Docker daemon 时，可以自动创建任务独占的 Colima profile。

该入口已从已移除的同步 `/api/intake/uploads` 迁移到当前自动提取流程（`POST /api/intake/extractions` 异步受理 + Worker 分析 + 重试/审核契约）。本机没有 Docker 与 PostgreSQL 15，本页所述的完整验收尚未在执行整改的机器上重新运行；不要把文档或准备步骤当作通过记录。

## 边界与真实依赖

- PostgreSQL **15**：全新容器及空库；实际 Host 启动时应用迁移并记录迁移历史。
- 实际 S3：`chrislusf/seaweedfs:3.85`，启用独立随机凭据，创建私有 bucket，真实签名对象操作；不是内存对象存储或 HTTP 假 S3。验收配置固定 `volume.max=8`、`master.volumeSizeLimitMB=64`，避免默认 30GB 卷规格耗尽小型测试 VM；仍须为镜像、数据库及存储元数据留出空间。
- 实际 Host：将已构建的 Host 输出复制进 `.NET 10 aspnet` 容器，运行 `dotnet /app/Emenda.Host.dll`。不依赖源码挂载，也不隐式运行 `dotnet build/run/publish`。
- 提取上游 fixture：同一独占 `python:3.13-alpine` 容器（角色名仍为 `vl`）提供确定性的 **StructaDoc 布局**（`POST /api/v1/layout/detect`，校验 `Authorization: ApiKey`，返回整页区域与真实图像尺寸）与 **AI Tutor 分析**（`POST /api/v1/problems/analyze-images`，校验 `X-Emenda-Analysis-Key` 与 `application/x-ndjson`，每页产生一道 `incorrect` 题）。控制端点 `POST /control` 需要生成的 bearer 密钥，可将会话切换到 AI Tutor 503 故障。它只验证协议、入库、恢复和整批语义，**不证明真实模型识别质量或外部模型供应商可用性**。
- 每次 `prepare` 使用随机 owner 前缀、端口、API key、数据库、S3 密钥、AI Tutor 密钥与布局密钥。PG、S3、Host 对宿主机只发布 `127.0.0.1` 端口；提取上游 fixture 不发布宿主机端口。容器使用独占 bridge network，Host 的数据库、S3、布局与 AI Tutor 都显式指向该 owner 的依赖，关闭旧平台和外部可选能力。没有使用 Docker `--internal`，因为该 daemon 会禁止 internal network 的端口发布；不把配置隔离夸大为网络层出站防火墙。
- 调用方是可信后端，不是租户；第二个调用方仅验证 `sourceKey` 的 caller 作用域，不声称提供多租户隔离。
- Shared、旧平台、Student、OIDC、生产部署不在验收范围。

MinIO 的部分旧镜像现已无法匿名拉取；此入口固定使用 SeaweedFS，不需要 Docker Hub/Quay 的 MinIO 私有仓库凭据。

## 准备依赖（不会启动 Host 或运行验收）

从仓库根目录执行：

```bash
WORK_DIR="$(mktemp -d "${TMPDIR:-/tmp}/emenda-verification.XXXXXXXX")"
chmod 700 "$WORK_DIR"
FIXTURE="$WORK_DIR/fixture.json"
python3 script/verification/standalone.py prepare --fixture "$FIXTURE"
```

未指定 daemon 时，脚本创建新的随机 `emenda-verify-*` profile，使用 `--activate=false --ssh-config=false --mount none`，仅通过该 profile 的 `DOCKER_HOST` 操作。**不启动、停止或修改 Colima default profile，不执行 `docker context use`。** 自动创建的 profile 会在 `cleanup` 中删除。

若任务已经单独创建了运行中的专用 profile：

```bash
python3 script/verification/standalone.py prepare \
  --fixture "$FIXTURE" --colima-profile "$TASK_PROFILE"
```

此方式不负责启动或删除该 profile；不要传 `default`。Linux 或已有专用 daemon 可以显式传 `--docker-host "$TASK_DOCKER_HOST"`，脚本不会读取全局 active context。

首次需要访问 Docker Hub、Microsoft Container Registry；自动新建 Colima 时可能还需下载 VM 镜像。下载失败会返回非零，不会伪造可用依赖。`prepare` 成功只代表镜像、PG15、真实私有 S3 及桶已准备，不代表业务矩阵已通过。

### Fixture 与保密

`--fixture` 必须在仓库外的现存 **0700** 目录内，文件权限为 **0600**。脚本拒绝覆盖已有 fixture。已有的受限路径可直接交给统一验收步骤，不需要重新准备依赖。

Fixture 包含：显式 `docker_host`、owner、资源名、随机端口、`db_connection`（仅本任务全新 PG）、S3 endpoint/bucket/凭据、两个调用方 key、`vl_key`、`tutor_api_key` 与 `layout_api_key`。它是**秘密文件**，不要 `cat` 到终端、提交、复制进报告或发到聊天。需要 PG 集成测试时，由运行器从 fixture 读取 `db_connection` 并仅传给子进程环境变量；不要把连接串放在命令行参数中。迁移前的旧 fixture 缺少提取上游密钥，`run` 会拒绝并要求重新 `prepare`。

同一私有目录中的 `*-s3.json`、`*-callers.json` 也是受限 fixture。Host 启动前会预置动态调用方文件 `{"version":1,"callers":[]}`，满足动态凭据文件缺失即拒绝服务的 fail-closed 行为；两个随机静态调用方通过环境传入。

## 统一构建后运行

构建由主验收步骤完成。提供可在 Linux `.NET 10` runtime 下运行的框架依赖 Host 目录，至少包含 `Emenda.Host.dll`、`.deps.json`、`.runtimeconfig.json` 及全部运行依赖。推荐使用统一步骤已有的 `dotnet publish` 输出，而不是缺依赖的单独 DLL；脚本不会补构建。

```bash
python3 script/verification/standalone.py run \
  --fixture "$FIXTURE" \
  --host-dir "$HOST_OUTPUT_DIR" \
  --results "$WORK_DIR/results.json"
```

`run` 首先要求 public schema 没有任何表，然后才启动 Host；因此不能复用已运行过业务验收的数据库来冒充空库启动。再次完整运行需新 `prepare` 一个 fixture。Host 重启步骤是在同一轮内显式验证持久化，不是另起空数据库。

### 验收矩阵

| 检查 | 可观察判据 |
|---|---|
| 空库 Own 启动 | 启动前 public schema 为空；实际 Host 启动后 `/health/live`、`/health/ready` 均 200；已应用迁移并存在 `extraction_job`、`extraction_question`、`extraction_revision`、`mistake_item` |
| API key | 无 key 的 `/api/mistakes` 与 `/api/intake/extractions` 请求均 401 |
| 发布合同 | 匿名获取 `/contracts/emenda-extraction-v27.json`，包含 `/api/intake/extractions` 且不包含已移除的 `/api/intake/uploads`；`/contracts/mistake-http-v15.json` 包含 `/api/mistakes/presigned-url` |
| 真实图片整批受理 | 长度 36 的 studentId、grade 7 与两张不同有效 PNG 的 multipart 请求返回 202；轮询任务到 `Succeeded`，恰好两个来源、两道题、两个不同 item，均带一张题图，数据库 `mistake_item` 恰好 2 行 |
| 学生 ID 边界 | 长度 37 返回 400 且 `success=false`、`errorCode=invalid_request`，数据库行数不变 |
| 私有 S3 读取 | 通过 `GET /api/intake/extractions/{id}/sources/{sourceId}` 读取的字节等于上传 PNG；通过 `GET /api/mistakes/{itemId}/images/0` 读取的字节 SHA-256 等于返回的 `primaryImage.sha256`；对来源与题图对象做无签名 S3 GET 均返回 403；旧签名接口 `/api/mistakes/presigned-url` 对提取路径返回 403 `extraction_read_endpoint_required` |
| 同 key 重放 | 相同请求返回 202 且同一个任务 ID、相同 question/item 身份；`mistake_item` 与 `extraction_job` 行数不变 |
| 冲突 | 同 caller/key 更换学生、年级、图片顺序、图片字节或 media type 均返回 409 `source_conflict`，数据库行数不变 |
| caller 作用域 | 第二调用方使用相同 sourceKey、学生与内容可独立创建任务；不复用第一调用方的 item 身份；数据库各新增两行错题与一行任务 |
| 并发 | 六个同 caller/key 的相同请求全部 202 且返回同一任务 ID；最终仅新增两行错题与一行任务，重放稳定 |
| Review | 对两个待审核 item 中的一个调用 `POST /api/intake/extractions/{id}/questions/{questionId}/review` 确认；回执 `success=true`、`jobArchived=false`、`sourceUploadId=extract:<jobIdN>`；`GET /api/mistakes/{itemId}` 保留 `reviewStatus=2` 与 reviewer |
| Host restart | 重启同一 Host 容器，等待 readiness；重放首轮与并发任务 key 得到相同任务与 item 身份，数据库行数与已确认 review 状态不变 |
| S3 故障恢复 | 停止本任务 S3 容器，新 key 提交返回错误响应且不创建错题；恢复 S3 后用同一 key/内容提交，任务完成且恰好新增 2 行错题，重放稳定 |
| 分析故障恢复 | fixture 的 AI Tutor 返回 503 时任务进入 `Failed`、`errorCode=analysis_provider_unavailable` 且不创建错题；恢复确定性分析后调用 `POST /api/intake/extractions/{id}/retry`（`requestKey`）完成任务，恰好新增 2 行错题，同 key 重放稳定 |
| 第二分组入库故障 | 仅在本任务新库临时安装触发器，以非事务 sequence 在第二次错题 INSERT 抛错；任务进入 `Failed`、`errorCode=processing_failed`，`mistake_item` 与 `process_log` 数量与失败前完全相同；移除故障后对同一任务 `retry`，最终恰好新增两行错题，同 key 重放稳定 |

第二分组故障要求整批事务回滚：失败后 item 和 process_log 都不得留下部分提交；恢复后不能缺图或重复。S3 的确定性路径对象允许保留原内容以便原请求恢复，不要求数据库失败时回滚对象存储。触发器、函数和 sequence 在 `finally` 中删除；若进程被强制终止，直接清理整个 owner 的隔离依赖，不对其他库执行修复 DDL。

## 结果与故障诊断

正常输出只包含检查名和报告路径。`results.json`（0600）只包含脱敏的逐项结果、数量、时间、最终 success、`providers` 说明和固定诊断，不保存密钥、连接串、业务响应、Host 原始日志或活签名 URL。运行器失败返回非零；矩阵中未执行的检查不会被记为通过。

`run` 成功时删除该轮 Host 容器，失败时保留它供诊断；PG/S3/fixture 依赖均保留到显式 `cleanup`，失败也会尝试复位 fixture 控制状态。上传失败诊断只打印 HTTP 状态和有限集合内的 errorCode，不打印响应体。原始 Docker stderr 默认抑制，因为错误可能包含敏感配置。需要调查时只使用 fixture 指向的专用 daemon 和 owner 容器，私下查看，不把原始容器 inspect 或日志直接贴到公开报告。端口在准备时由系统分配；其他进程抢占端口会让准备/启动失败，应清理该 owner 并新建 fixture，而不是切到共享端口或修改全局配置。

本文件描述的是**入口覆盖和运行方式，不是已通过记录**。以对应运行生成的 `results.json`、构建/测试输出为准；依赖准备不等于自动检查、业务验收或部署完成。

## 清理

```bash
python3 script/verification/standalone.py cleanup --fixture "$FIXTURE"
```

仅处理 fixture 记录且 owner label 匹配的容器及网络，删除容器的匿名卷，不执行 `docker system prune`，不扫描/删除其他资源，不停止全局服务。自动创建的同 owner Colima profile 最后删除。若通过 `--colima-profile` 复用专用 profile，其生命周期由创建者负责（容器/网络仍由此入口清理）；不得清理 default profile。0600 fixture 与脱敏报告保留，便于对账，由创建者在不再需要后自行删除。

## 与历史记录的关系

[历史本地验收记录](StandaloneVerificationResult.md) 对应 2026-11-11 的旧同步上传入口与旧矩阵，不代表当前迁移后的入口已执行。迁移后的完整验收需要在具备 Docker 与 PostgreSQL 15 的独立环境中重新 `prepare` 并运行，再把新结果单独记录；没有新 `results.json` 之前，不得宣称本矩阵通过。
