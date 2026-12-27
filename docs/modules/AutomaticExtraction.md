# 自动提取与判错

该能力对应需求确认稿 V2：独立上传一张或多张照片，经 StructaDoc 版面分析、AI Tutor 多图组题与判错后，只有具有学生实际作答及错误证据的题目创建待审核错题。结果为 `correct`、`incorrect` 或 `unknown`。模型答案是参考解答，不是已确认的错因；不自动填写 `RootCause`。

## 默认规则

- 以完整题目组为粒度，支持一图多题、多图一题和公共题干引用。
- 每批按卷面顺序上传，最多 30 张 JPEG/PNG，每张 15 MiB、单维 8192 像素、总像素 1600 万、单帧。重复字节照片保留第一次的来源，不重复传输推理。
- 缺实际作答、读不清、材料不足或无法判断时，不自动创建错题。
- 原图不修改；所有框使用 EXIF 转正后的显示帧 `[0,1]` 坐标。题图从原图裁出，不通过生成式模型重绘；超出 8192 像素/1600 万像素时整体等比缩小（见下文“One picture per question”）。
- 撤回时保存该版本的识别结果、区域和题图（旧记录为有序裁图），管理端可在任务详情的“撤回记录”中查看。其余版本沿用现有回收规则；原图及接受的补图长期保留。保留删除墓碑，重放不得重新建题。
- 纠偏修改当前内容版本；日志只留必要审核/错因元数据，不保存旧几何或图片地址。内容变化后的错误题重新待审核，学生撤回后，从学生端移除该错题。确认或撤回后若已无待审核题，上传任务转为 Archived；退回和分析完成均不触发归档。错题图片通过 `/api/mistakes/{id}/images/{index}` 读取。

### 逐页上传

门户可以先向 Studia 逐张保存照片，再向签名的 `POST /api/intake/extractions/images?start=manual` 提交 JSON 页序清单 `{"pages":["<imageId>"]}`。Emenda 使用自己的 Studia 服务凭据读取当前学生的页描述并建立任务持有关系。相同有序内容沿用既有任务；待分析、手动启动、核对和确认操作与原流程一致。门户先发布支持清单的 Studia 和 Emenda 服务，再切换客户端。

考试档案最多 60 页，超过 30 页时识别服务分批处理。相邻批次共享边界页，按题目最早引用的页面归入一批。每次模型调用最多 30 页。

### 跨页题目与编号

同一题可同时引用任意试卷页面中的多个区域。模型依据题干、图形和作答的连续性组题，不按相同题号强行合并；无法确认的内容保留为 `unknown`，可补充提示请 AI 重新分析。

- `question.id` 是提取任务中的稳定 UUID，`itemId` 关联生成的错题。
- `question.regions` 数组是阅读顺序的唯一来源，支持先背面再正面，不被照片上传顺序覆盖。每道题只保存一张题图（`primaryImage`）：按此顺序从原图裁出各区域并自上而下拼接，不再为每个区域单独存图，新结果的 `images` 为 `[]`。页面显示“第 1、2 部分”，区域与图片 API 的 `index` 仍从 0 开始；原图、区域坐标和内容摘要均保留。
- 待审核错题可用单题提示调整内容和裁图；漏题或跨页归属问题可对整次上传补充提示。版本历史记录操作者、时间和原因。

提取结果逐题记录内容 `grade`（1–12）；缺失表示未知。错题记录使用题目年级，未知用 `0`，不会用上传时的学生年级代替。单题 AI 调整保留已有题目的年级。

Subject IDs retain the Portal/Student taxonomy: 1 Chinese, 2 Mathematics, 3 English, 4 Physics, 5 Chemistry, 6 Biology, 7 History, 8 Geography, 9 Politics. Grouped responses pair those IDs with the corresponding Chinese names, including 历史/地理/政治 for 7/8/9. The AI provider must emit the same IDs; Emenda persists them without renumbering. A label or classifier correction does not automatically rewrite old task snapshots, confirmed mistakes or reviews. Historical classification corrections require inspecting their source content first.

## 启用

这是唯一的图片入库入口（旧的 `/api/intake/uploads` 同步入口已移除）。同时配置 AI Tutor 和 StructaDoc 的地址与密钥即可使用自动提取。四项均未填写时仍可查询历史数据，缺少部分依赖时启动失败。

| 配置 | 要求 |
|---|---|
| `Emenda__Extraction__TutorBaseUrl` | 运维配置的 AI Tutor HTTP(S) origin，无路径、凭据、query 或 fragment |
| `Emenda__Extraction__TutorApiKey` | 独立服务密钥，32–256 字符，与 AI Tutor 配置一致 |
| `Emenda__Extraction__OperationTimeoutSeconds` | AI 分析预算，默认 600 秒，范围 1–1800 |
| `Mistake__Layout__BaseUrl` | StructaDoc HTTP(S) 根地址 |
| `Mistake__Layout__ApiKey` | 具备 `layout:detect` 权限的独立密钥 |

AI Tutor 配套实现新增 `POST /api/v1/problems/analyze-images`。需配置 `EMENDA_ANALYSIS_KEY` 和 `QUESTION_INTAKE_MODEL`，后者必须是已有启用模型配置，不硬编码供应商或模型名称。运行在来源受限后端网络，浏览器不得持有服务密钥。部署顺序为先升级 AI Tutor 并验证能力，再启用 Emenda；不对旧供应商回退，不把聊天自由文本解析为判错合同。

AI Tutor 配套源码通过 [基线与完整补丁](../../integrations/ai-tutor/README.md) 持久交付，已经在任务自有 checkout 实现并检查；Emenda 镜像不会包含或自动部署它。

### Portal 的 30 页接入条件

Emenda 已发布的 `v0.1.1-rc.5` 仍限 9 页。首个兼容版本应同时包含本次 Emenda 上传改动，并搭配接受 30 张图的 AI Tutor。发布后以实际 Git 标签和镜像摘要锁定版本。

- 30 张满额原图共 450 MiB，Emenda 再允许 64 KiB 表单开销。上传路径每层反向代理应允许至少 451 MiB。ASP.NET Core 会把大表单分片暂存到磁盘，服务受理时还会持有全部原图字节；按并发上传数预留临时空间和内存。
- 上传完成即返回任务，Portal 轮询结果。版面检测逐页执行并保存进度；AI 分析的默认 300 秒从整卷分析调用开始计算。部署时按慢速上传、逐页版面检测和模型响应分别验证超时。
- Admission validates and stores the uploaded bytes and returns a queued job. Before the first layout call, the worker checks the stored pages in EXIF display orientation with local Tesseract OSD. Uploads can finish while both orientation slots are occupied. A correction of 90°, 180° or 270° requires a confidence score of at least 8. Upright or uncertain pages keep their original bytes. A confident correction produces the full-resolution stored original and its display variants. Emenda preserves the color profile and prefers PNG. If PNG exceeds 15 MiB it tries JPEG at decreasing quality without resizing. Emenda verifies the corrected object, refreshes its display variants and switches the source under its stable ID. It retires the superseded Emenda-owned original and its variants, including their S3 versions, before sending pages to StructaDoc.
- Emenda sends the canonical image to StructaDoc for layout and then sends the verified pages and regions to AI Tutor. Full-image links, thumbnails and question crops all use the same orientation. The background detector tolerates missing OSD, insufficient text and detector timeouts.
- Supplement uploads return their normal acceptance receipt after storage. Their own durable background step checks new pages before further AI analysis. Queued jobs from earlier releases also use the pre-layout check. Completed jobs can be repaired individually with the [maintenance command](../development/Deployment.md#repair-a-stored-worksheet). The repair keeps question and item identities, decisions and reviews, transforms existing regions, and regenerates their retained crops.
- A teacher's whole-upload reanalysis and pending-question adjustment recheck the current stored images selected for inference, including previously checked or corrected pages during automatic orientation. A correction publishes a geometry-only revision, preserving review decisions and transforming existing crops. The worker then obtains fresh StructaDoc regions for each inference page before calling AI Tutor. StructaDoc's `orientation` describes how EXIF maps stored pixels to display coordinates. It does not identify sideways or upside-down text.
- Emenda sends the verified page bytes in worksheet order for initial analysis, retry, adjustment and revision. AI Tutor prepares model images and keeps normalized regions aligned after orientation and resizing. The response limit is 2 MiB, with up to 32 regions per group. A partial model answer cannot publish a partial worksheet. See the [provider contract](../../integrations/ai-tutor/README.md).

## 接口

服务调用方使用原有 `X-Emenda-Api-Key`；来源键按调用方隔离，学生授权仍由受信任调用方负责。管理员使用管理端的 OIDC 会话和 CSRF，不在浏览器输入服务密钥。

| 方法 | `/api/intake/extractions` 下路径 | 语义 |
|---|---|---|
| POST | 空路径 | multipart `studentId`、`grade`、必填 `sourceKey`、重复 `images` 或 `images[]`；返回 202 和任务 |
| POST | `/images` | 仅接受有序 `images`/`images[]`；受信 Portal 在后端校验学生后提供短时签名凭据。返回 202 和分组任务视图；不切换旧客户端。可选查询 `start=manual`：原图保存后任务停在 `AwaitingStart`，Worker 不领取，直到调用 `/{id}/start`；不带该参数时立即排队；其他取值返回 400。重放返回已有任务的当前状态 |
| GET | 空路径 | 可选 `studentId`、`page`；每页 20 条 |
| GET | `/{id}` | 来源、状态、当前结果和版本列表 |
| GET | `/{id}/summary` | 调用方自有任务，按学科（带名称）与内容年级分组；`total` 含正确、错误和无法判断，`incorrect` 只计判错；只有错题有明细和当前版题图链接 |
| POST | `/{id}/start` | 无请求体；把 `AwaitingStart` 任务转为 `Queued` 并返回任务。已开始的任务（Queued、Running、Succeeded、Failed）原样返回，可安全重复调用；仍在 `Staging` 返回 409 `start_not_available`；未配置提取依赖时返回 503 且不改状态。管理端 `/admin/api/extractions/{id}/start` 语义相同 |
| POST | `/{id}/retry` | `{requestKey}`；仅失败且未完成任务，用户自助最多累计 5 次尝试（含首次）；达到上限后，管理员可在管理后台手动追加一次，沿用原任务、原图与检查点。重复提交同一请求键只受理一次，超限后租约过期不会自动追加尝试 |
| GET | `/{id}/sources/{sourceId}` | 校验摘要后读取精确原图 |
| GET | `/{id}/versions/{version}` | 只读历史快照 |
| GET | `/{id}/questions/{questionId}/images/{version}/{index}` | 零基 index：先是旧记录的各区域裁图，`images.length` 处为题图（新结果即 0） |
| GET | `/retained/{itemId}/images/{index}` | 删除任务后，由原调用方按错题 ID 与零基序号读取保留的确认题 PNG；仍由业务后端核验学生权限 |
| POST | `/{id}/questions/{questionId}/adjust` | 提交提示，重新分析一条待审核错题 |
| POST | `/{id}/questions/{questionId}/adjustment-requests` | Queue an instruction for one pending question, keeping all questions in that upload locked for review and corrections until the worker finishes. |
| POST | `/{id}/reanalysis-requests` | Queue a completed upload with a required instruction. HTTP 202 acknowledges durable admission. The same upload exposes the latest reanalysis status. |
| POST | `/{id}/reanalyze` | 从原图重新分析整卷，可选填本次提示 |

管理员在 `/admin` 管理所有试卷任务。摘要查询为 `GET /admin/api/extractions/summary?page=1`；删除为 `DELETE /admin/api/extractions/{id}`（会话和 CSRF），回执为 `GET /admin/api/extractions/{id}/deletion`。获授 `canOperateExtractions` 的机器调用方使用相同语义的 `/api/ops/extractions`：例如用 `X-Emenda-Api-Key` 请求 `GET /api/ops/extractions?page=1`，再对目标执行 `DELETE /api/ops/extractions/{id}`。撤销权限后旧密钥的后续请求返回 403。

提取后台服务启动时直接处理队列中的任务。列表中仍保留的已完成审核或识别出零道错题的上传任务，由管理员在 `/admin` 查看并按需手动删除。

任务从列表消失代表数据库清理已提交，不代表文件都已清除。回执区分 `Pending`、`Failed` 与 `Completed`，并返回删除及保留错题数。请求中断后先查询 `GET .../{id}/deletion`；重复 DELETE 不会再次删除错题，可请求继续清理。保留的已确认错题继续按原 ID 读取分析和裁图。门户在任务删除后可按原顺序重新上传同一组图片，生成新的任务 ID 并重新分析。新任务存在时，重复提交返回该任务。显式传入 `sourceKey` 的调用方应换用新键重新建单，重放已删除任务的原键和原图返回 `410 job_deleted`，原键更换内容或年级返回 `409 source_conflict`。升级前仅存图片内容摘要的历史删除回执无法区分仅年级变化，仍返回 `410 job_deleted`。

通用错题详情、列表及日志同样按原调用方隔离；归档后仍禁止通过通用更新修改学生、来源、提取题目绑定与裁图。删除事务在清除任务清单前，把保留文件的精确路径、媒体类型、长度和 SHA-256 写入错题分析 JSON 的内部 `retainedFiles` 成员，公开分析 DTO 不暴露该成员。旧版裁图路径继续按原完整摘要读取。已经由 rc.12 删除的任务没有这份文件清单：裁图按文件名中的完整或历史 16 位摘要校验，补图只能保证精确授权引用，无法补回已经丢失的原始摘要。


删除及回执读取在任务存储锁内盘点该任务的精确对象键，补登升级前中断写入留下的裁图；仅校验通过的本任务路径进入既有回收队列，不执行前缀删除。盘点失败不会返回清理完成；引用复查仍保护确认题引用的图片。已有 rc.12 回执在读取或重复删除时补盘点，不对全部历史回执持续扫桶。

历史对象盘点与清理使用 `AWSSDK.S3 4.0.102.1` 的版本分页接口，同时处理版本标记和删除标记；避免 MinIO 7.0.0 枚举器漏页。其余对象操作仍用原 MinIO 适配器。沿用现有 endpoint、密钥与 path-style 配置，并查询桶实际 region 后签名；不新增部署配置。枚举失败或分页不完整不返回成功，删除仍逐精确键、逐版本进行。

业务后端按任务实际关联的 `studentId` 和目标题学科校验权限。单题提示请求包含 `requestKey`、`expectedVersion`、`itemId` 和 `instruction`。确认审核时使用返回的新版本。

schema v20 实现 #21：仅当前错题产正式图，持久登记上传和回收任务，清除旧快照、日志几何与成功检查点，回收失败退避重试；S3 删除全部内容版本以释放图片字节。对象锁和数据库触发器保护共享练习/条目引用，已回收对象不能被重新引用。后台回收跳过标记为 `legacy=true` 的存量对象；数据库几何退役本身不可逆，部署前仍须针对盘点清单确认。见 [纠偏与补图契约](../Integration/extraction-corrections-v2.md) 和 [存量盘点](../operations/extraction-crop-inventory.md)。

在「上传任务」按学生查询，打开任务详情后可对照原图、裁图和版本回执核对结果。任务完成后，在管理页直接点击「重新分析」会以空提示提交到 `POST /{id}/reanalysis-requests`。对于待审核错题，在「修改这道题」中输入说明并提交到 `POST /{id}/questions/{questionId}/adjustment-requests`。页面显示后台处理状态，完成后读取结果。

采纳建议时仅提交 `requestKey` 和 `expectedVersion`，服务端发布已存储的 AI 候选结果。

同键同内容上传不会重复建题；同键不同学生、年级或有序图片内容返回 409 `source_conflict`。修订同 requestKey 同载荷重放接受版本，不同载荷 409 `request_payload_conflict`；版本过期 409 `version_conflict`。失败重试 UUID 持久保留，重复该 UUID 不增加任务。

响应统一 `{success:true,data:...}`，错误 `{success:false,errorCode:...}`。处理和恢复状态可见，不能把上传成功或 HTTP 202 当作业务入库完成。

## 缩略图

列表和缩略图条用 `thumbnail`（200 px），详情和纠偏参照用 `small`（400 px）。点击放大时使用 `medium`（800 px），在全屏预览中选择“查看原图”时读取原图。原图、裁图和保留裁图的读取接口都接受 `size`。缩略图在写入原图、补图、裁图时登记到 `image_variant_task`，由后台补齐，缺失时读取兜底生成，并随父对象一起回收；删除任务时已确认错题的裁图连同缩略图保留。schema v23 升级会把现有任务和错题的图片全部登记，自动补齐历史数据。详见 [显示尺寸](../Integration/ImageVariants.md)。

## 持久化与恢复

迁移 `20261116000000_AddExtractions` 为 schema v16，新增 `extraction_job`、`extraction_question`、`extraction_revision`。启动时由严格升级器升级。非空 Down 拒绝，备份包含三表及原图和历史裁图。

先持久绑定上传载荷，再写入并回读校验原图；存储失败可以用原 sourceKey 和原字节重新提交。后台以数据库时钟、租约、心跳、owner 和 fence 领取任务；进程中断后过期任务可重新领取，迟到 worker 不能发布。已接受布局与模型结果保存为检查点，裁剪或入库失败后重试不重新调用已经接受的模型。上游响应丢失仍可能重复推理，不承诺跨服务 exactly-once。

最终错题、过程日志、题目映射、版本和任务状态在一个 PostgreSQL 事务提交。对象写入前持久登记；未发布对象由回收任务重试清理，正常重试可重建同一内容键。AI 调整和建议采纳使用 expectedVersion、requestKey 和短事务发布。共享区域按几何与内容摘要复用；补图与审核使用同一版本锁。

## 验证边界

使用任务自有 PostgreSQL 15 数据库验证 schema 升级、不可变历史、并发领取、载荷重放、裁剪失败恢复、AI 调整与建议采纳、旧图读取和删除墓碑。使用受控模型验证两端 JSON 合同，不代表真实模型质量验收。实际上线还需按学科和题型人工标注，测量误收、漏收、无法判断比例、组题完整率、裁剪质量、耗时和成本。

## 历史版本的本地验证记录

- Release 构建通过，0 警告、0 错误。
- 新能力 40 项定向测试通过：PostgreSQL 15.19 的迁移与不可变历史、异步任务与 fencing、并发重放、裁剪失败检查点恢复、纠偏与历史图片、删除墓碑、真实 Host 认证及 CSRF、客户端 wire 校验、EXIF 和整批图片预算。
- 配套 AI Tutor 补丁在干净的精确基线上 `git apply --check` 成功，应用后类型检查、构建和 8 项分析接口测试通过，包含分钟限流回归。
- 浏览器使用真实 Kestrel Host、PostgreSQL 15 和管理员服务端会话，走通合成图片上传、异步完成、数值区域编辑、保存 v2 和读取 v1 历史。历史原图与裁图均成功解码；375px 布局未发现横向溢出。外部 AI 和对象存储使用受控适配器，不代表真实服务商验收。截图工具超时，未完成截图视觉复核。
- 相关既有回归中，同步上传、管理员控制台、旧审核、模型快照等 51 项通过；旧启动测试在专用 PG15 上 45 项通过。凭据拒绝用例改用实际 SCRAM 密码认证后通过。`LocalHttpPortUsesEnvironmentBeforeFileAndRestartAppliesNewValueAsync` 的非目标端口应拒绝连接断言失败，未修改与本功能无关的端口逻辑，不能将该启动套件报告为全部通过。
- 未调用真实模型处理学生图片；未部署、未执行业务数据库迁移、未做真实判错准确率验收。本地测试使用临时数据库，配套服务需分别发布后才能在实际环境启用。

### 2026-11-17 跨页题号与分片顺序验收

- 本地 PostgreSQL 15.19 独占实例：原提取专项及新增题号测试共 50 项通过，另补充旧版无题号修订回执兼容测试 1 项通过；均未跳过。覆盖跨图组题、重复题号不强行合并、题号边界、改号保留审核、重排后的精确裁图字节、人工合并/拆分、稳定 UUID 和历史读取。
- 配套 AI Tutor 完整补丁在精确基线 `27c615a44049f668d0154d4f3b86eef283a061a2` 上应用检查、类型检查、构建及 10 项分析接口测试通过。模型使用受控测试适配器，不代表真实照片识别准确率。
- 浏览器使用真实 Kestrel、独占 PostgreSQL 和合成管理员会话：两张合成原图归属一个题目，完成题号去空白保存、正反面片段重排、拆分再合并、历史 v1 题号和两幅裁图读取。UUID 不变；合并/拆分判定重置为未知。HTML 形式题号按文字显示，清空题号显示未知；375px 布局 `scrollWidth=375`，截图已检查，未发现横向溢出。
- 浏览器的模型、版面分析和文件存储使用现有受控测试适配器；未调用真实 AI Tutor / StructaDoc / S3，也未走真实 SignaCore 登录。本次未升级服务器上已部署的 `emenda-biztest`，未提交或推送代码。

### Pre-merge isolation and version-bound review

Extraction upload ownership uses disjoint persisted namespaces: administrator uploads and named service callers cannot collide, even when a configured caller is named `admin` or includes a namespace delimiter. Source-key replay is scoped to this typed owner. This is the initial, unreleased extraction representation; no ambiguous legacy-owner alias is accepted.

Originals and retained crops are read only through the authenticated extraction byte endpoints. The legacy `/api/mistakes/presigned-url` endpoint refuses extraction paths and normalized aliases, including derived thumbnails, before requesting an OSS signature. Existing non-extraction image signing remains unchanged.

`POST /api/intake/extractions/{id}/questions/{questionId}/review` accepts `expectedVersion`, `itemId`, `reviewStatus`, `reviewerId` and optional `returnReason`. Review preserves the stored root cause. A single-question adjustment updates the recognized content and preserves any separately recorded cause as well. Older callers may still send a cause, which the service ignores. The trusted BFF supplies the authenticated reviewer (maximum 36 characters, matching the existing schema) and inspected positive version; administrators use their session actor. A shared job advisory lock and the domain database transaction bind the version check, question/item membership and review mutation to one revision. Stale versions return `409 version_conflict`; only pending items may transition once to confirmed or rejected. Rejection reasons are retained in that transaction's review log. The route is also available under the existing admin session/CSRF boundary and returns the complete existing review response DTO. The legacy per-item lifecycle review route (`POST /api/mistakes/{id}/review`) was removed in mistake-http-v12, so this conditional route is the only review entry.

Multipart parsing permits three required text fields plus 30 ordered image parts. A 31st image is rejected before a job is created.

Pre-merge validation: all 60 focused extraction/client/HTTP tests passed against an owned disposable PostgreSQL 15 instance, with no skips or compiler warnings. Coverage includes arbitrary caller-name collisions, foreign/admin originals and crops, denied legacy signatures and aliases, valid eight/nine-image upload admission, rejected ten-image requests, stale-version review and legacy-route bypass refusal, terminal-state conflicts, reviewer schema limits, persisted rejection reasons and the complete response consumed by the Portal client. The instance was stopped and its data removed. No production database or service was changed.

## One picture per question

Each new collected question stores exactly one PNG picture (`primaryImage`) and its normal display-size variants. Emenda cuts the ordered regions from the verified originals in memory and stacks them top to bottom on white, 16 px apart, which works across pages without a layout from AI Tutor; an optional `composition` (rows of zero-based region indices) can place regions side by side. A single region is stored as its crop. No object is written per region: `images` is `[]` for new results, and the source ids and normalized boxes stay in `question.regions` while the task exists, so the picture can be redrawn from the originals. The pending task, the pending mistake (`sourceRegions` holds the one picture) and the confirmed mistake show the same object; confirmation, archive and retained-item cleanup keep it, and a task deletion retains it for confirmed items.

A revision that changes a question's boxes, their order or the layout draws a new picture; a question whose boxes, layout and original bytes are unchanged keeps its picture. Correcting a page's orientation redraws the pictures cut from that page. A picture that exceeds the image bounds (8192 px per side, 16 MP) is scaled down uniformly to fit. Below half of the original resolution (`MinPictureScale`) it may not be legible: it is still published as the one picture with its mistake, and the question carries `imageWarning: "question_image_reduced"`, which the admin page shows with a prompt to recrop the boxes or re-upload clearer pages; Emenda never falls back to a gallery. A recrop that fits draws a legible picture on the same mistake. Planning uses the recorded page sizes, so nothing is decoded before the layout is known; each original is decoded once and its parts are cut straight out and reduced to their final size, so memory stays within one decoded original plus one full-resolution part, whatever the page count. A layout that cannot be drawn at all (not reachable within the upload bounds) is refused as `crop_too_large` (413), as before. If an original decodes to a size other than its recorded page size, the picture is planned again from the decoded size: it is never stretched, and the worksheet still publishes. Parts stay at least 2 px apart however far a picture is reduced. Orientation correction redraws the pictures cut from a turned page the same way; an older item's per-region bounding boxes are not carried into the redrawn picture.

Records published earlier keep their per-region `images` (with or without the #120 composite) exactly as stored and stay readable through the same routes; no DDL, rewrite, deletion or backfill is involved. When such a record's boxes change, it is redrawn as one picture. Contract `emenda-extraction-v17` documents the shape; see [Deployment](../development/Deployment.md) for the Portal release order.

## Worksheet archives

Schema 41 introduces `student_worksheet`. The [v25 contract](../Integration/emenda-extraction-v25.json) uses the existing signed collection routes under `/api/intake/extractions/collection/{student}`. Every request verifies caller, student, HTTP method and route.

1. PUT each page to `worksheet-pages`. PUT `{"pages":[...]}` to `worksheets/{id}` with 1–30 ordered receipts and a fresh UUID. Repeating the manifest returns the same group. Changing it returns 409. Neither saving nor reading admits an extraction.
2. GET `worksheets?page=1` for up to 20 recent groups and `hasMore`. GET `worksheets/{id}` or its one-based `pages/{position}` with the existing optional display size. The page registry and relocation worker preserve access before and after copying to private archive storage.
3. GET `worksheets/{id}/analysis` for optional counts and a reviewable job ID. A trusted caller can POST on that path to bind a task in `AwaitingStart`. Replays return the existing live job. Starting it is a separate trusted request. The family upload flow never calls either operation.
4. Published counts survive job removal. Only a successful active job exposes a review link. Confirmation, withdrawal and cleanup preserve the saved group. See [deployment and recovery](../development/Deployment.md#worksheet-recovery).

### Exact duplicates in worksheets and exams

The signed collection API accepts an optional `POST worksheet-pages/check` with `{"destination":"exam","hashes":[null,"<lowercase SHA-256>"]}`. Supply at most 30 positions for `worksheet` or 60 for `exam`. Null skips a position. Emenda verifies the full digest of the prepared image and restricts hits to the student’s exams and the authenticated caller’s worksheets. A page receipt alone never reserves an archive slot. The result is advisory and only contains authorized matches.

Save both archive types with the original ordered receipts and a UUID. A replay of the same admission returns the original result even for historical duplicates. An incompatible UUID still returns its original conflict. A new save locks the page rows in ID order, checks committed uses, then inserts the archive uses and file placement plan in the same transaction. A conflict rolls back the whole save and returns HTTP 409 with `errorCode` set to `DUPLICATE_PAGES` and a `matches` array. Preflight returns the same array in `data`.

* `draft` identifies a repeated position in this selection. `position` and `sourcePosition` are one-based.
* `existing` includes the representative `archiveId` and position in the same destination. Reordering, renaming and a new archive UUID do not bypass the rule.
* `reuse` includes the other destination’s `archiveId` and `imageId`. After user confirmation, include each pair in an optional `reuse` array alongside `pages`. Emenda rechecks the pair during save. Confirmation does not change admission identity, metadata, subject sharing or analysis. Save request bodies allow 16 KiB.

Exactness is defined on stored bytes. Distinct encodings can produce different receipts. No similarity or question matching is performed. See [schema 42 rollout](../development/Deployment.md#archive-page-index).

## Worksheet page upload policy

The signed collection GET `worksheet-pages/policy` returns the effective input and storage targets in the data envelope. The fixed limits are 15 MiB for MaxUploadBytes, 16384 for MaxInputEdge, 48 million for MaxInputPixels, 8192 for TargetEdge and 16 million for TargetPixels. Each target must fit its input ceiling. Existing consumers can continue sending JPEG/PNG bytes directly.

On a page PUT the service inspects the image before raster decoding. Within target bounds it preserves the supplied bytes. Larger accepted images are oriented, scaled proportionally and stored as JPEG. The receipt, image hash, archive viewer and analysis refer to the stored page. A replay of the same bytes under the same policy produces the same page. Invalid image data returns 400, oversized bodies 413 and an input dimension violation 422. These rules apply to worksheet page registration only.

## Exam-linked mistakes

Schema 40 stores an optional student-scoped exam foreign key on each extracted mistake and the job status on new deletion receipts. The migration links existing items only when the student and job identify a single archive. Ambiguous or unrelated items keep a null source. Old receipts have unknown review completion.

Exam admission uses a distinct key per student and exam. Repeating admission resumes the same task. Creating an exam analysis (`POST /api/intake/extractions/collection/{student}/exams/{id}/analysis`) binds that task without starting it: the task stays in `AwaitingStart` and no worker claims it until the caller sends `POST /api/intake/extractions/{id}/start`. Replaying the exam route returns the bound task's current state, so a task already started elsewhere is never queued twice. The confirmed list and total accept an optional `examId` filter (mistake-http-v15) and the response echoes that filter. Detail returns a nullable `sourceExam` with the archive ID and its current nullable title. Both reads continue to work for retained mistakes after job deletion. A closed exam analysis (emenda-extraction-v22) reports nullable `reviewed` and `statusBeforeDeletion`. Archival indicates completed review. Removal during any earlier state preserves that distinction.

### Delegated exam candidate submission

The [exam submission adapter](../Integration/ExamAnalysisProvider.md#mistake-submissions-and-confirmed-reads) calls the existing composition and revision publisher under the operation receipt transaction. It serializes exam, job, storage and admission changes. The first job binds ordered originals to the archive in the same transaction as its first revision. Later additions preserve earlier questions and decisions. A busy lock returns a conflict.

Before the first transaction commits, an independent cleanup receipt tracks each derived object under a staging key derived from its job ID. The job storage lock prevents reclamation during publication. A rollback leaves no job or items. Cleanup only reclaims matching pending staging paths after checking retained references and validating the generated path. Ordinary orphan paths remain outside this exception. Run `ExamCandidatesPostgresTests` on an isolated database to exercise rollback, cleanup, retry, cross-page composition, confirmation and scoped reads.
