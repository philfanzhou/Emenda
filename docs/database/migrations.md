# 迁移历史

## 20261228000000_PaperRecordRevisions

Schema 50 adds `paper_record_revision`: one scoped JSONB table for complete formatVersion 1 private exam record snapshots. Rows are identified by `(student_id, exam_id, revision)` with a foreign key to `student_exam(student_id, id)` `ON DELETE CASCADE`, and a unique `(student_id, exam_id, request_key)` index backs idempotency. `format_version`, `request_digest`, `actor` and `created_at` are audit columns; revision, format, digest and actor checks and a JSON-object check on `body` run in the database. There is no GIN index and no per-question table. The upgrade is additive and backfills nothing. Deleting an archived exam cascades to every revision; mistake links, catalog links, candidates, operation receipts and source pages never touch them. The down migration refuses while any revision exists (`Retain private paper revisions during recovery`) and drops the empty table otherwise. Back up the database, restore into an isolated copy, verify the schema-50 history and the rehearsal tests, and never drop stored revisions to downgrade. See [storage and sizing](./paper-record-revision.md) for the indexes, backup, restore, safe rollback, retention and the sizing report. Regression coverage: `ExamRecordPostgresTests`; dump and restore: `BackupRestorePostgresTests`.

## 20261227000000_ExamReports

Schema 45 adds `exam_report` and `exam_report_revision`. There is one stable report per student and exam. Each accepted save appends a complete UTF-8 Markdown document with its format version, SHA-256, author, reason, subject, time and request key. The latest draft pointer advances in the same transaction. The published pointer starts empty. No existing exam, mark, score or mistake is backfilled. Deleting an exam cascades to its report and revisions.

Run the normal schema upgrade with a verified database backup. Check the schema history, compare existing paper counts and verify a test draft with `ExamReportPostgresTests` on an isolated database. Back up both tables together with the archive. Earlier binaries verify an exact schema and cannot start on schema 45. Keep a compatible reader for recovery. Disable draft writes and reconcile committed request keys before restoring. The down migration refuses populated reports. Never drop saved revisions to recover an older application.

## 20261220110000_ExamSectionScores

Schema 44 adds four nullable numeric columns to student_exam and a non-null UUID score_token with a per-row random default. Existing overall scores remain unchanged. No grades are inferred from page marks. Down migration discards section details and tokens.

## 20261211080000_FlatExamImages

v39 将试卷原图和三档缩略图直接存入每套试卷目录。从 v37 及更早版本升级时，后台直接从旧源复制到新路径。已经运行 v38 的环境会自动续迁，已发布的图片从 `pages/` 读取，待发布的图片继续从原来的有效源读取。后台校验归档文件后清理旧对象及其版本。历史分析任务中的读图地址继续有效。

## 20261211070000_ImageLayout

v38 启动时从试卷页序、分析任务、错题和保留文件的引用登记迁移清单。服务启动后按图复制、校验和切换。试卷的每一页归入该套试卷的目录，同一页属于多套试卷时各套独立保存；题图使用独立的学生和图片标识。上传回执、页序、任务 ID、错题 ID 和原有读图入口继续有效。

升级时停止使用旧版的 Emenda 实例后启动新版，避免旧实例继续向已迁移的位置写文件。部署账号需要能读写 `emenda/`、读取旧图，并对 Emenda 所有的旧对象列出和删除版本。对象存储故障或内容不符时，待迁移的记录继续从源文件读取，后台延迟重试。共享旧平台图在新位置发布后保留旧键，供其他服务使用。Student 服务管理的原图继续通过其持有关系读取。配置独立旧题私有桶的部署在原私有桶内迁移。v38 是单向升级；需要回退版本时，使用同一时间点的数据库与对象存储备份。

用下列只读查询区分待复制、待清理和已完成的工作。旧源消失或目标内容不一致可在日志中按目标键定位。

```sql
SELECT count(*) FILTER (WHERE NOT ready) AS awaiting_copy,
       count(*) FILTER (WHERE ready AND next_attempt IS NOT NULL) AS awaiting_cleanup,
       count(*) FILTER (WHERE ready AND next_attempt IS NULL) AS complete
FROM image_location;

SELECT count(*) AS private_images_pending
FROM managed_legacy_image WHERE next_attempt IS NOT NULL;
```

## 20261206000000_FinalRemovalReceipt

v34 在任务删除回执中增加可空的 `final_removal`。最后一题移出时，它记录回执所需的标识与版本，供同一调用方在原图清理失败或响应丢失后重试。其他删除操作与历史回执的该字段为空。

## 20261205000000_SeparateCatalogQuestionId

v33 将提取错题的提取题目 ID 保存在 `source_detail.questionId`。迁移用现存任务的题目绑定或错题保留的提取明细核对旧值，相符时清空 `mistake_item.question_id`，供题库回写。其他来源的题库关联保留。

## 20261204000000_ManagedLegacyImages

Schema v32 新增 `managed_legacy_image` 和错题引用触发器。已有题目及其共享桶路径保持原样。迁移前会检查既有区域是否已经使用新保留的 `emenda-image:` 标识前缀，发现冲突会回滚升级。v32 沿用 v31 的单向升级约定。EF 按迁移分别提交事务，降级请求会在 v32 拒绝，保留登记表、历史和引用触发器。需要回退时，使用配套的升级前备份。部署和验收步骤见[旧题图片托管与回收](../operations/legacy-image-ownership.md)。

## 20260514051544_InitialCreate

**日期**: 2026-05-14
**类型**: 初始创建

### 创建的表

1. **mistake_item** — 包含所有字段及 6 个索引
2. **mistake_practice** — 包含外键 CASCADE 约束及 4 个索引
3. **process_log** — 包含外键 CASCADE 约束及 3 个索引

### 启动时自动升级

Host 正常启动时自动把数据库升级到当前目标结构（35 条 EF 历史，最后一条为 `20261206010000_ArchiveReviewedExtractions`；第 16 条为自动提取迁移）。整个过程在一个 `READ COMMITTED` 事务内：先取 advisory transaction lock，再读取 PostgreSQL catalog 与迁移历史，核对关系、列、类型、空值性、默认值、索引、约束、函数、触发器及历史记录，按下表处理，最后整体核验目标结构后提交。已部署实例升级前应备份完整数据库、对象和凭据卷；备份不是由 Host 自动完成。v20 会不可逆地退役旧提取几何，部署前须按 [存量盘点](../operations/extraction-crop-inventory.md) 确认范围，不能因关闭物理删除而跳过确认。

| 启动时数据库状态 | 结果 |
|---|---|
| 空库（public 下无对象） | 应用全部迁移并核验，继续启动 |
| 已知 1–18 条历史，含下述两种三历史误盖章形态和旧运行时已改名的 `root_cause` | 按历史升级到目标，条目、练习、日志、重分析任务及来源／提取相关表的行与 ID 保留，继续启动 |
| 2026-05-14 至 2026-09-29 版本自动维护留下的旧结构（见[旧版自动维护结构的收敛](#旧版自动维护结构的收敛)） | 同一事务内先收敛到已知形态，被移除或改写的旧数据写入 `legacy_archive`，再升级到目标，继续启动 |
| 已是精确目标（19 条历史及完整结构） | 不写入，继续启动；只读账号也可启动 |
| 2026-04-19 至 2026-05-13 版本留下的精确 `public.mistake`（见[旧表转换](#旧表-mistake-的转换)） | 保留旧条目与关系，同事务转换、归档并升级，继续启动 |
| 其他未知或矛盾结构 | 拒绝启动，数据库原样保留 |

空库或已知旧版本升级需要相应的 DDL 与迁移历史写入权限；旧结构收敛还需要其数据写入权限。13 条历史的库仍须删除 StorageReferences 快照表；14 条历史的 Emenda 库还须创建产品入库请求表；15 条再增加提取表，16 条再增加结构化分析表和作业输入列。18 条历史再删除已退役的受管来源结构（见版本 19）。只有历史和完整结构均精确符合版本 19 时，启动才保持零写入。

For the recognized migration chain, `ProductVersion` accepts the original `8.0.11` stamp and the current EF Core `10.0.13` stamp, including a mixture after upgrading an existing database. Existing stamps are preserved; only newly applied migrations receive the current EF version. Other versions remain unsupported, and the complete schema checks still apply. The provider-defined history table is created inside the advisory-lock transaction before EF 10 probes applied migrations; rollback and final catalog verification cover the whole upgrade.

升级事务内的命令（含等待 advisory lock）不受连接串 `Command Timeout`（Npgsql 默认 30 秒）限制，大库首次升级不会因命令超时回滚；宿主停止或取消仍会中断并回滚。没有新增配置项。

升级失败、取消、连接中断或权限不足时整个事务回滚，数据库保持升级前状态，启动失败；诊断只给出版本、本服务自身的核验结论或 SQLSTATE，不输出连接串、密码或业务行内容。下次启动重新分类再试；COMMIT 确认丢失时，下次启动看到已提交的目标结构直接启动。多个实例同时启动时共用同一把锁：一个升级，其余等锁后看到目标结构直接启动，不重复写历史。日志记录升级前版本、执行步骤和目标版本。

已知历史的升级路径：InitialCreate（1 条）、前两条历史及前三条历史的 `review_comment` 先迁移到第四条（列重命名），再迁移到目标；前三条历史但已由旧运行时重命名为 `root_cause` 的库，在 catalog 精确核验后补第四条历史再迁移到目标；4–18 条历史直接迁移到目标版本 19。此处的版本 14 特指 Emenda 的删除引用快照迁移链，不包括相邻 Ruoyu.Study 已分叉的会话错题迁移链。

**精确三历史误盖章形态**：`root_cause` 已重命名，`process_log.student_id` 及索引和 `reanalyze_job` 已存在，但 `mistake_practice.image_paths` 仍为 `text`，其余完整指纹与该历史运行时一致。升级先锁定练习表并核验每行均为 JSON 字符串数组，保存 ID 与路径序列清单，在同一事务中用 `USING image_paths::jsonb` 转换、复核每行语义，再补第四条历史并迁移到目标。空数组、中文、大小写、顺序与重复字符串保留。

**非法练习路径**：`image_paths` 仍为 `text` 的库（InitialCreate 一条历史、上述误盖章形态及收敛后的旧结构）在转换前逐行校验；不是 JSON 字符串数组的行，原文先写入 `legacy_archive`（`kind=invalid_value`），该行改为 `[]`，日志给出条数，不再拒绝启动，也不打印原始路径。

同一形态还有一个精确变体：`process_log.student_id` 索引名为小写 `ix_process_log_student_id`，完整定义必须是 `CREATE INDEX ix_process_log_student_id ON public.process_log USING btree (student_id)`，其他 catalog 和历史完全一致。升级时先将索引改名为 `IX_process_log_student_id`，再执行上述转换；失败或取消连同改名一起回滚。大小写双索引、缺失索引、表达式、部分索引、唯一索引、INCLUDE、其他访问方法均拒绝；不全局忽略索引名大小写。

旧库中同一学生、同一来源、相同区域的重复条目照常升级，所有行保留；现行设计不对旧行加唯一约束，对该来源的新受管入库仍返回 `legacy_source_conflict`。

自动升级只支持上述形态。不受支持的旧表、历史表独存、部分对象、额外对象、其他误盖章、不受支持的 `ProductVersion` 或历史/结构矛盾一律拒绝，不能仅以 `student_id` 列存在推断第二条迁移已完成。旧表转换的精确边界见下节。

### 旧表 `mistake` 的转换

仍保有 `public.mistake` 的 2026-04-19 至 2026-05-13 旧库，在外层升级事务和 advisory lock 内先只读识别；识别发生在任何表锁、DDL 和数据写入之前。旧表须完整符合 0501 的十列类型/空值性、主键及六个非唯一 btree 索引，练习、日志、明细和可选指纹表须符合 0501 列集。指向旧表的外键只允许历史四种已验证的 `mistake_id → mistake(id)` CASCADE 约束；旧表没有额外索引、约束、触发器、规则、策略或默认值。陌生结构原状拒绝，不进行转换。获取表锁后再次核验，随后先暂存旧条目整行。

| 形态 | 历史与结构 | 结果 |
|---|---|---|
| P0 / P0f | 没有历史表；0501 无指纹表 / 含完整指纹表 | 创建标准历史表，转换并升级 |
| P1 / P1x | 只有 0501 历史；0501 含指纹表 / 缺指纹表 | 转换并升级 |
| P2 / P2f | 0501、0503 历史；0503 无指纹表 / 仍含指纹表 | 转换并升级 |
| M-da / M-05 / M-e0 | P2 或 P2f 加 05-10 至 05-13 三种 `mistake_item` 布局，两表并存 | 先去除现表旧列，再转换；现表已有 ID 优先 |

0501 指纹表包含 `IX_mistake_image_fingerprint_oss_path`。旧历史的 `ProductVersion` 为 `8.0.4`；收敛后的正规历史按上文保留 `8.0.11` 或由当前 EF 写入 `10.0.13`。

没有 `mistake_item` 时按 InitialCreate 建立十三列。只移除四种已知的旧外键，把旧列处理提前到插入旧条目之前，再在孤儿判定和新外键之前写入旧条目：ID、学生、学科、年级、题目 ID、创建/更新时间保留，`status → review_status`，`source_upload_id=''`、`source_regions=[]`，其他审核字段为空。同 ID 已存在时保留现条目，旧整行按 `legacy_mistake_superseded` 归档；新增条目的旧整行按 `legacy_mistake_converted` 归档。转换合成的值不归档。旧练习和日志 ID、父子关系保留；旧日志动作 1/2 保留，3/4 分别改为 5/6，改前原值按 `legacy_action_renumbered` 归档。

明细图片按下节回填，现条目已有区域不覆盖；每条明细只有实际影响 UPDATE 的那行标为已回填。明细与指纹整行归档后删除，最后删除已经没有依赖的 `mistake`（不使用 CASCADE），沿现有收敛和正规迁移链到十二条历史并整体核验。归档条数为旧条目数 + 改号日志数 + 下节既有归档规则的条数，例如 P2（两条旧条目、一条明细、动作 1/3/4 各一条）为历史 2 + 旧条目 2 + 明细 1 + 改号 2 = 7。

重复启动零写入，并发启动只转换、归档一次。SQL 失败、核验失败、取消、断连、只读或无 DDL 权限均整体回滚，旧表及其数据、索引、约束、历史原样；诊断不含行内容或连接串。归档按业务数据保护，不通过 HTTP 暴露。转换后与普通目标库使用同一结构，无新增迁移；归档非空不能 Down 到第十条。

转换条目没有来源记录，不进入受管入库或受管退回，教师退回走既有旧退回流程，见来源退回；该流程的恢复保证由 [IKIZY3](https://gitee.com/philfanzhou/Ruoyu.Study/issues/IKIZY3) 决定。已经由 05-14 及以后版本转换过的库中，旧、新编号可能混在一起，动作不再改号。04-19 之前模型、旧代码已经删除的数据及旧实例仍写入时的滚动升级不在保证范围。首次转换需 DDL 与写历史权限，大库启动等待按部署说明放宽。

### 旧版自动维护结构的收敛

2026-05-14 至 2026-09-29 的版本在启动时直接执行 DDL 维护数据库，留下与正规迁移不一致的结构。现在启动时在同一事务和锁内、分类之前识别并收敛这些结构，旧数据保留可用。

**进入条件**：旧表已通过上节识别并进入转换，或没有 `public.mistake`；迁移历史只含 `20260501042151_InitialCreate`、`20260503021905_RemoveImageFingerprint`、`20260514051544_InitialCreate`、`20260612030015_AddStudentIdToProcessLog`、`20260626000000_AddReanalyzeJob` 中的记录；并出现至少一个旧代码标志：0501/0503 历史、`mistake_detail`、`mistake_image_fingerprint`、`PK_mistake`/`pk_mistake_item`、小写 `fk_*` 外键、小写 `ix_mistake_item_*` 或 `IX_mistake_*` 旧索引名、`IX_mistake_practice_mistake_id`、`IX_process_log_mistake_id_created_at`、`mistake_item` 上的旧列、`mistake_practice.mistake_id`/`process_log.mistake_id`。不满足时不做任何收敛，已在目标的库仍零写入。

**收敛规则**（先暂存、后改动）：

| 对象 | 处理 |
|---|---|
| 0501/0503 历史行 | 整行归档后删除 |
| `mistake_practice.mistake_id`、`process_log.mistake_id` | 改名为 `mistake_item_id` |
| 父条目已不存在的练习/日志行（旧代码 `DROP TABLE mistake CASCADE` 留下） | 整行归档后删除，再补外键 |
| `PK_mistake`、`pk_mistake_item`、小写 `fk_*` | 定义与目标相同时改为目标名；缺外键时补建 |
| `mistake_item.source_regions` 缺失（da97cc6d 布局） | 补列，按 `source_image_path` 与四个 bbox 值（都有值时）折成一个区域 |
| `mistake_item` 旧列 `type`、`source_image_path`、`bbox_x1..y2`、`question_number`、`question_text`、`student_answer`、`ai_confidence` | 每条目的非空列值归档后删列 |
| `source_upload_id`、`source_regions` 的旧默认值 | 删除 |
| `mistake_detail` | 整行归档；`original_images` 为 JSON 字符串数组且条目 `source_regions` 为 `[]` 时写成全图区域 `{"sourceImagePath": ..., "boundingBox": null}`；随后删表 |
| `mistake_image_fingerprint` | 整行归档后删表 |
| 旧索引名 | 目标名缺失时把定义相同的旧名改为目标名；同列重复的旧名删除；仍缺的目标索引补建 |
| 历史只剩 0501/0503（旧代码加外键失败、每次启动停在同一步的库） | 删除旧代码加的 `process_log.student_id`（非空值先归档）及其索引，`root_cause` 改回 `review_comment`，写入 InitialCreate 历史，再由正规迁移链重新执行这两步 |

收敛后交给现有分类器：结构必须与版本 1–4 的精确结构或上面两种误盖章/旧运行时形态之一完全一致，否则整体回滚并拒绝，诊断只给对象名。旧版自动维护形态（首次由 05-14 至 06-24 或 06-24 之后的代码启动的 05-01/05-03 库、含指纹表的 05-01 库、05-14 至 06-24 代码新建的库、05-10 至 05-13 新旧两表并存后的三种 `mistake_item` 布局、加外键失败停在同一步的库）收敛为“三条历史 + text 路径 + 小写索引”形态或版本 1，再沿迁移链升级到目标；用例见 `src/Tests/Ruoyu.Study.Mistake.Service.Tests/LegacySchemaConvergencePostgresTests.cs`。

不在收敛规则内的对象（陌生表、列、索引、约束、函数、触发器，或旧表上附加的陌生索引/约束/触发器，或旧列上的陌生索引/约束）不自动处理，拒绝启动并原样保留数据库。已被旧代码删除的数据（旧自动升级删掉的 `date`、`image_paths`、`fingerprint` 列，05-14 代码 `DROP TABLE mistake CASCADE` 删掉的旧条目）无法找回；孤儿练习/日志行移出业务表、只在归档表。旧实例仍在写入时的滚动升级不保证。

### 归档规则

被移除或改写的旧数据在同一事务内先写入事务临时表，迁移到目标后一次写入 [`legacy_archive`](./tables/legacy_archive.md) 并核对条数；失败则整体回滚。归档行按 `source_table` + `source_key`（行 ID 或 MigrationId）查找：

| `kind` | 内容 | `reason` |
|---|---|---|
| `history_row` | 被删除的历史行 | `legacy_history_removed` |
| `row` | 被删除的整行（旧表、孤儿行） | `legacy_table_dropped`、`legacy_table_dropped_images_backfilled`、`orphan_row_removed` |
| `column_values` | 被删列的非空值，以列名为键 | `legacy_column_dropped` |
| `row` | 转换或被现条目替代的旧 `mistake` 整行 | `legacy_mistake_converted`、`legacy_mistake_superseded` |
| `column_values` | 改号前旧日志的 `{"action": 原值}` | `legacy_action_renumbered` |
| `invalid_value` | 非法 `image_paths` 原文 | `invalid_image_paths_reset` |

并发启动时 advisory lock 保证只收敛和归档一次。业务代码不读归档表。

`--upgrade-empty-db` 与 `--upgrade-known-db` 两个命令为兼容现有脚本保留：执行与启动相同的升级后退出 0。`--writes-stopped`、`--backup-verified` 仍可传但不再必需；显式传了 `--database` 且与实际库名不同则拒绝。备份恢复演练是建议做法，不是升级前置，见[演练说明](../development/BackupRestoreDrill.md)。操作和故障恢复见部署说明。

### 列重命名

| 旧列名 | 新列名 | 所在表 |
|--------|--------|--------|
| `status` | `review_status` | mistake_item |
| `mistake_id` | `mistake_item_id` | process_log, mistake_practice |

### 新增列

| 列名 | 类型 | 所在表 |
|------|------|--------|
| `source_upload_id` | `VARCHAR(64)` | mistake_item |
| `source_regions` | `JSONB` | mistake_item |
| `reviewer_id` | `VARCHAR(36)` | mistake_item |
| `reviewed_at` | `TIMESTAMPTZ` | mistake_item |
| `review_comment` | `TEXT` | mistake_item |
| `type` | `INT` | mistake_item |
| `question_id` | `VARCHAR(36)` | mistake_item |

旧表中的 `date`、`image_paths`、`fingerprint` 等字段由本保护原样保留；不可把启动拒绝当成已完成的数据迁移。

## 20260612030015_AddStudentIdToProcessLog

**日期**: 2026-06-12
**类型**: 增量迁移

### 变更内容

1. **process_log** — 新增 `student_id` 列 (`VARCHAR(36)`, NULL) 及索引 `IX_process_log_student_id`
2. **mistake_practice** — `image_paths` 列类型从 `text` 改为 `jsonb`

对于尚未应用本迁移的正规 EF 历史链，类型变更显式使用 `USING image_paths::jsonb`；回退到 InitialCreate 使用 `USING image_paths::text`。仅承诺 JSON 数组的路径字符串语义保留，不承诺 JSON 文本空白字节一致。已经真实应用本迁移的数据库不会重执行。非法 JSON 会使启动时的升级事务失败并回滚新增列、索引和历史记录，原始文本保持不变。遇到失败或不一致结构，保留诊断；不要用 `EnsureCreated`、手工添加 `student_id` 或手工 stamp 绕过拒绝。

### 历史兼容边界

旧版本可能在启动时直接添加 `student_id`。已知的旧形态按[旧版自动维护结构的收敛](#旧版自动维护结构的收敛)在启动时自动处理；只有 InitialCreate 历史、多出 `student_id` 且没有其他旧代码标志的结构不属于已知形态，当前启动拒绝且不会自动 stamp。不要手工补写历史记录。

### 新增列

| 列名 | 类型 | 所在表 |
|------|------|--------|
| `student_id` | `VARCHAR(36)` NULL | process_log |

### 类型变更

| 列名 | 旧类型 | 新类型 | 所在表 |
|------|--------|--------|--------|
| `image_paths` | `text` | `jsonb` | mistake_practice |

## 20260929000001_RenameReviewCommentToRootCause

**类型**：版本化列重命名。新建空库及受支持带数据历史库按迁移链将 `mistake_item.review_comment` 重命名为 `root_cause`，并写入第四条 EF 历史记录。此前运行时已重命名且只有前三条历史记录的已知结构在启动时精确核验后补第四条历史再迁移到目标，不重复重命名。目标字段为纯文本，保存错题根因。

## 相关文档

- [表结构文档](./tables/)
- [实体关系](./relations.md)
- [总览](./README.md)

## 20260930000001_LeaseReanalyzeJobs

第五条版本化迁移在 `reanalyze_job` 添加 `owner_id`、`lease_until`、`fencing_version`、`attempt`、`execution_root_cause`、`execution_input_digest`。旧无租约 Running 在同一事务转 Failed，原因码为 `upgrade_interrupted`；关联 Item 存在时写一条 jobId 日志。Pending 与已有终态不变。升级前应先停掉旧实例（单实例替换即可满足），否则旧 worker 仍可能写入；这不是启动校验项。未知形态拒绝且不写。升级与回退操作见部署说明。

## 20261002120000_AddSourceIntake

第六条迁移新增来源入库数据及同来源序列化、immutable/result完整性 guards。五历史目标现在是已知可升级状态；此前正规历史及支持的 misstamp 先沿已有修复收敛再继续迁移，整个升级同事务，最后严格核验目标完整 catalog；未知 public.mistake/额外对象/坏函数或 trigger 一律拒绝。

允许所有 intake 表无数据时受控 Down；只要来源 intake 非空就禁止 Down 或旧二进制回退，不删除已创建结果或 Student pins。回退只能停新领取并保留新 binary/schema/guards，或停写后按真实备份恢复流程恢复隔离验证过的完整数据库。pg_dump/restore 验证 manifest、模式、fence/lease、item/practice/log/refs、请求 ID 重放及数据库保护；来源提供方数据库和 pin 也须保留。

## 20261003000001_AddSourceTargets

在当前已知六历史（AddSourceIntake）后增加来源目标 object/attempt、restrict 关系、每图唯一映射/每尝试独立键与永久 guards，保留已有 item/practice/log/source/group/replay 的 ID 和数据。启动时升级后核验目标精确 catalog；未知 schema、函数/trigger/FK 变化保持失败关闭。目标数据结构见来源表。非空目标关系 Down 拒绝；恢复须使用包含来源、候选、选定映射及所有 guards 的完整备份。启动升级与两个兼容命令复用同一全局升级锁与事务。

## 20261003010000_AddSourceReturns

第八条版本化迁移新增持久 item 操作、按 group 原顺序去重的 object 与每次独立随机键 attempt，显式 CopySettled 与选定证明、固定 callback payload/digest、原历史receipt和原子 Completed/Rejected/单条日志。新增 writer 与 deferred integrity guards 同时保护 item/practice/log/job；事实永久保留、非空 Down 拒绝。数据关系见来源表，业务与可信回执模型见SourceReturns。

空库与精确 known 1–8（含此前明确支持的 misstamp）在启动时同一事务/锁内升级，最后核验完整目标 catalog；不修复漂移。恢复必须含 source_return/source_return_object/source_return_attempt、所有既有业务/来源/目标表与函数/trigger/FK。真实 dump/restore 后核对稳定 ID/载荷/选定/lease/阶段，再续同 operation；来源提供方历史receipt、snapshot/pins与对象均须保留。

## 20261003020001_AddSourceHandoffs

第九条正规迁移新增source_handoff固定完整group/target/payload与原历史receipt；替换source/newrevision、group/seal、request/pending materialization、item/terminal和handoff最终guards。known1–8保持精确catalog识别，version8仍验证原returns对象/完整函数和guards；启动时不修复漂移，也不宽松stamp。未知/缺失/额外表、函数、trigger、FK/history原状拒绝。

空库与已知历史在启动时同一advisory事务内升级；原rows/requests/targets/return candidates/IDs不可改。非空handoff禁止Down/旧binary回退；恢复完整全部业务/来源/目标/退回/交接表与guards，核对原op/state/receipt后同fixedpayload继续。两服务与原对象桶一并保留。

## 20261008000001_AddLegacyArchive

第十一条迁移新增只追加的 [`legacy_archive`](./tables/legacy_archive.md)，承载旧结构收敛时被移除或改写的数据（见[归档规则](#归档规则)）。表上的触发器拒绝 UPDATE/DELETE/TRUNCATE。Down 在归档表为空时删除表和触发器函数，非空时拒绝。收敛过的库回到只认识十条迁移的版本会因历史不匹配拒绝启动，回退须使用包含本迁移的版本。

## 20261010000001_AddLegacyReturns

第十二条迁移完整增加旧错题退回日志、条件租约和同条目最后写入/延期完成保护。原来源真实外键和原业务数据不放宽、不迁改；新表不回填旧操作。完整引用快照覆盖新原图与全部候选，保持 v1 合同。空库和精确已知1–11版本同锁同事务升级，坏或部分结构拒绝；已有操作时 Down 拒绝，使用当前 binary/schema 停止推进。整库备份恢复须包含全部新状态、历史和 guards。

## 20261025000000_AddLayoutJobs

第十三条迁移完整增加版面检测作业数据：`layout_job`（租约/fence/attempt、retained manifest、非秘密处理配置与 credential 引用）、`layout_job_image`（保留字节身份与每图有界进度）、`layout_result`/`layout_result_region`（每代每图唯一接受结果，自包含绑定来源/版本/快照/字节身份/相关旋转/attempt/配置）与 `layout_request`（请求键重放）。结果、区域与重放记录由 `guard_layout_immutable`/`guard_layout_truncate` 触发器保护为只插入事实。数据语义、安全停用与恢复见该表文档与部署说明。

空库和精确已知 1–12 版本同锁同事务升级并核验完整 catalog（含新表/列/索引/RESTRICT FK/函数体/触发器条件）；未知结构拒绝不修。任意 layout 表非空时 Down 拒绝；空 layout 集可 Down 干净移除全部五表与两个保护函数。回退保留认识当前 schema 的 binary 或按完整备份恢复流程处理。

## 20261107000001_DropStorageReferenceSnapshots

第十四条迁移随 [ADR-0030](../../../../../docs/adr/0030-portal-hosted-administration.md) 第 4 步删除 StorageReferences v1：删除 `storage_reference_snapshot` 表与 `guard_storage_reference_snapshot` 函数。快照会过期、不是业务数据，表非空也直接删除。版本 10–13 的精确 schema 检查仍要求该表，版本 14 要求它不存在（`StorageReferenceRemovalSchema.Present`）。Down 重建空表与保护函数。部署镜像不带 `dotnet ef`，Host 也没有降级命令，所以与前几条迁移相同：回退时保留认识当前 schema 的 binary，或按完整备份恢复流程处理；不认识第十四条历史的旧 binary 会因历史不匹配拒绝启动。`LegacySchemaConvergencePostgresTests.VersionThirteenDropsTheRetiredReferenceTableAndDowngradeRecreatesIt` 覆盖升级与 Down。

## 20261111000000_AddProductIntakeRequests

独立产品第十五条迁移创建 `product_intake_request`，以 caller-scoped request ID 为主键，保存可信调用方、最长 36 字符的学生引用、固定请求摘要、原始完成响应及创建时间。它不修改已有错题、练习、日志或对象路径。

请求摘要绑定学生与有序图片字节/规范化媒体类型；文件名不参与身份。请求绑定先独立提交，图片使用确定性产品对象键；全部分组条目、Created 日志及完成响应随后在同一事务提交。进程失败或取消不留下部分已提交的题目；完成响应丢失后，同 key 原载荷重放读取同一回执。未完成请求的图片保留供恢复，不做自动物理清理。

Down 在该表非空时以 `product_intake_requests_present` 拒绝，避免丢失幂等与重放事实。已有 v14 产品上传没有可信请求摘要，不能伪造或自动补建绑定；原条目保持可读。独立部署边界及恢复规则以 [Deployment](../development/Deployment.md) 为准，真实 PostgreSQL 回归见 `ProductIntakePostgresTests`。

## 20261116000000_AddExtractions

Schema version 16 adds `extraction_job`, `extraction_question` and immutable `extraction_revision` records, including retained image manifests, caller-bound replay and worker fencing. Their original migration and data-retention guards remain unchanged when schema version 17 is added. Existing originals, crops, task IDs and historical request receipts are not rewritten by the analysis upgrade. See [Automatic extraction](../modules/AutomaticExtraction.md).

## 20261117000000_AddMistakeAnalysis

Schema version 17 appends `mistake_analysis` and nullable `reanalyze_job.analysis_input` after extraction version 16. It retains the latest draft, last confirmed report and ordered teacher feedback; existing jobs with null input continue through the text-analysis path. `DatabaseInitializer` recognizes exact version 15 and 16 catalogs before upgrading, then verifies the combined version-17 model. No released extraction migration is renumbered or replaced.

Analysis rows reference their mistake through a cascading foreign key. Down refuses while analysis rows exist, preserving teacher work. Shared/read-only startup requires the complete target schema and performs no migration. See Structured analysis.

## 20261122000000_DropManagedSourceTables

Schema version 19 retires the platform-era managed source structures after Emenda became a
standalone-only product. In one statement batch inside the startup upgrade transaction it:

1. takes `ACCESS EXCLUSIVE` locks on `source_intake`, `source_intake_group`,
   `source_intake_request`, `source_target_object`, `source_target_attempt`, `source_return`,
   `source_return_object`, `source_return_attempt`, `source_handoff`, `legacy_return`,
   `legacy_return_object`, `legacy_return_attempt`, `layout_job`, `layout_job_image`,
   `layout_request`, `layout_result` and `layout_result_region`;
2. raises `retired_source_table_not_empty: <table>` if any of them holds a row — the whole
   upgrade rolls back and the database stays at its previous version;
3. drops the guard triggers those structures had installed on `mistake_item`,
   `mistake_practice`, `process_log` and `reanalyze_job`, then the 17 tables, then their
   guard/helper functions (without `CASCADE`, so an unexpected dependent object fails the
   upgrade instead of being dropped).

Mistakes, practices, process logs, extraction jobs/questions/revisions, conversation data,
`legacy_archive`, `mistake_analysis`, `reanalyze_job` and `product_intake_request` are not
touched (v27 and v28 later remove the last three). The remaining public routines are `guard_extraction_retention`,
`guard_extraction_revision` and `guard_legacy_archive`.

In a standalone deployment these tables could not be written (they required the removed
platform strict/resource authorization), so they are expected to be empty. A database that
still carries platform-era managed source data must not be upgraded: keep the previous
release and export that data first.

`mistake_analysis` and `reanalyze_job` are kept as data only (v27 later drops the empty `mistake_analysis`
and `reanalyze_job.analysis_input`): the VL structured analysis and
reanalysis features were removed with v19, so no code reads or writes them. Reports stay
queryable in the database but are no longer served, a review may now set `root_cause` freely
even where an analysis report exists, and jobs left Pending/Running stay in that state
(they are not resumed or cleaned up). Export or drop them deliberately in a later release.

Down raises `retired_source_schema_irreversible`; v19 is forward-only. Downgrade tests of
earlier migrations therefore start from an explicit v18 migration instead of the target.
Regression coverage: `RetiredSourceSchemaPostgresTests`.

## 20261126000000_UnifiedMistakeSource

Schema v24. Every mistake gets one source-independent shape next to its source-specific columns:
`source_kind` (`extraction`, `conversation`, `legacy`), `source_caller`, `content` (the question as
one JSON shape whose `images` list matches `source_regions` one to one and in order) and
`source_detail` (an extraction's task and retained-file manifest, or a conversation's evidence
snapshot byte for byte). See [docs/design/UnifiedMistakeIntake.md](../design/UnifiedMistakeIntake.md).

In this version the existing columns (`analysis_snapshot`, `conversation_*`, `source_upload_id`,
`source_regions`) stay authoritative. The trigger `trg_mistake_item_source` (function
`derive_mistake_item_source`) derives the new columns on every insert and update, so every writer,
including raw SQL, keeps them consistent and a value written to a derived column directly is
replaced. The upgrade fills existing rows through the same trigger without touching `updated_at`,
attempts to resolve the caller of an extraction whose task was already deleted from its deletion receipt's
owner hash (with the wrong hash form; v25 corrects it), and refuses to commit if any row's images disagree with its `source_regions`.

Down raises `unified_mistake_source_irreversible`; v24 is forward-only. A manual rollback only has
to drop the trigger, the function and the four columns and remove the history row, because the
derived columns hold no data of their own. Regression coverage: `UnifiedMistakeSchemaPostgresTests`.

## 20261127000000_ExtractionCallerRecovery

Schema v25, data only. A deletion receipt's `owner_hash` is the SHA-256 of the JSON string the application
serializes (`"caller:<name>"`, quotes included), but v24 resolved deleted-task callers against the hash of the
bare text, so every extraction mistake whose task had been deleted before v24 kept a NULL `source_caller`.
Visibility was not affected, because the caller scope matches the receipt directly. v25 repeats the lookup with
the stored form against every caller name the database knows (extraction tasks, conversation rows, conversation
collection jobs and already resolved `source_caller` values).

System.Text.Json escapes non-ASCII characters, the backslash, the backtick and `" & ' + < >`, which plain SQL
concatenation does not reproduce, so names containing them are not compared and their rows keep NULL. This also rules
out handing a row to a different caller whose literal name equals another name's escaped form. The derivation
trigger keeps a recovered caller on later writes because the task no longer exists.

Down raises `extraction_caller_recovery_irreversible`; v25 is forward-only. A manual rollback only removes the
history row. Regression coverage: `ExtractionCallerRecoveryPostgresTests`.

## 20261128000000_DropSourceSpecificMistakeColumns

Schema v26 (unified intake phase C). The unified columns become the record: the migration drops
`analysis_snapshot`, `conversation_source` and `conversation_caller` together with the v24 trigger
`trg_mistake_item_source` and its function `derive_mistake_item_source`. `conversation_active` stays.

No value is lost. Before dropping anything the migration checks every row and raises
`unified_mistake_contraction_mismatch` (nothing changes, the upgrade transaction rolls back) unless:

- a conversation row's `source_detail` equals its `conversation_source` and its `source_caller` its
  `conversation_caller`, and no other row has either;
- an extraction row's `analysis_snapshot` is an object with only the known members (`statement`,
  `studentAnswer`, `referenceAnswer`, `explanation`, `evidence`, a numeric `sourceVersion`, `retainedFiles`),
  whose text members equal `content`'s and whose `sourceVersion`/`retainedFiles` equal `source_detail`'s; an
  extraction without a snapshot has none of these; no other row has a snapshot.

From v26 the pipelines write a mistake's source through `MistakeSource` (`SetConversation`, `SetAnalysis`,
`SetRetainedFiles`) and `MistakeMaterializer` completes the rest on every EF save, with the v24 trigger's
rules (`MistakeMaterializerParityPostgresTests` compares the two on a v26 and a v25 database).

Down raises `unified_mistake_contraction_irreversible`; v26 is forward-only, and the previous application
cannot run on it. **Take a backup before upgrading**: recovery to rc.20 or earlier is restoring that backup
(see the design document). Regression coverage: `UnifiedSourceContractionPostgresTests`.

## 20261129000000_DropIdleMistakeAnalysis

Schema v27 drops `mistake_analysis` and `reanalyze_job.analysis_input` (schema v17). The VL structured analysis
that used them was retired in v19, and no code has read or written them since. `reanalyze_job` itself and
`product_intake_request` stay until v28.

The migration raises `idle_mistake_analysis_present` (nothing changes, the upgrade transaction rolls back) while
`mistake_analysis` has a row or any `reanalyze_job.analysis_input` is not NULL (a JSON `null` counts). Both
deployed environments had neither. Down raises `idle_mistake_analysis_irreversible`: v27 is forward-only like
v26. EF runs each migration in its own transaction, so a reversible step here would let a downgrade attempt change
the database before v26 refused it. Regression coverage: `IdleAnalysisRemovalPostgresTests`.

## 20261130000000_DropRetiredReanalyzeAndIntakeTables

Schema v28 drops `reanalyze_job` (VL reanalysis, v3/v5) and `product_intake_request` (receipts of the retired
`/api/intake/uploads`, v15). Both features were removed in v19, and no code has read or written the tables since.

`reanalyze_job` belongs to the oldest schemas, so older databases can still carry reanalysis history. Instead of
refusing such a database, the migration locks both tables and copies every row unchanged into `legacy_archive`
(`kind` `row`, `payload` `to_jsonb` of the row, `source_key` the `id` or `request_id`, `reason`
`reanalyze_job_retired` or `product_intake_request_retired`), then drops the tables with their keys and indexes.
Both deployed environments had no rows, so nothing was archived there.

Down raises `retired_intake_tables_irreversible`; v28 is forward-only like v26 and v27. The strict classifier
expects `reanalyze_job` only from v3 to v27 and `product_intake_request` only from v15 to v27. Regression coverage:
`RetiredIntakeTablesPostgresTests`.

## Schema v29

The forward-only migration retires `mistake_practice` and its image-reference trigger. The item trigger continues to protect original images, supplements and crops referenced by mistake items.

## Schema v30

The extraction question keeps its ID when a pending item is withdrawn. The retention trigger allows the withdrawal transaction to clear exactly the verified item binding after the item is deleted. Other binding and identity edits remain guarded. Recollection creates a new pending item on the same recognized question. Existing tasks require no data rewrite.

## 20261203000000_RetireConversationCollection

Schema v31 retires AI Tutor conversation collection (schema v18): Emenda no longer pulls conversations from AI Tutor.
The migration locks `mistake_item`, `process_log`, `conversation_collection_job`, `conversation_mistake_receipt` and
`image_variant_task`, then copies every collection job, every receipt, every mistake with `source_kind` `conversation`
and every process log of those mistakes unchanged into `legacy_archive` (`kind` `row`, `payload` `to_jsonb` of the row,
`source_key` the row id or `event_id`, `reason` `conversation_collection_retired`, `conversation_receipt_retired`,
`conversation_mistake_retired` or `conversation_mistake_log_retired`). It then removes the display-variant tasks of
`mistakes/conversation/` images, deletes the conversation mistakes (their logs follow through the cascading key), drops
both tables and `mistake_item.conversation_active`, and recreates `CK_mistake_item_source_kind` to allow only
`extraction` and `legacy`. Extraction and legacy rows are untouched. A database that never enabled the feature has no
such rows, so nothing is archived.

The storage objects under `mistakes/conversation/` are not deleted: no row references them any more and no route reads or
signs them, so the operator removes that prefix from the bucket once the archive is no longer needed.

Down raises `conversation_collection_retirement_irreversible`; v31 is forward-only like v26-v30. The strict classifier
expects the conversation tables, column, default, indexes and constraints only from v18 to v30
(`ConversationRemovalSchema.Present`). Regression coverage: `ConversationRemovalPostgresTests`.

## Schema 42 — archive page uses

`archive_page_use` has a primary key on `(student_id, page_id, scope)` and stores the representative archive UUID and one-based position. Scope is `exam` or `worksheet:` followed by the exact stored caller. Each transaction that saves an archive or recovers a historical upload also inserts its page uses. Analysis cleanup never removes them.

`archive_page_cursor` holds one keyset cursor per archive kind until backfill completes. On startup each transaction reads at most 200 ordered archives, inserts all their positions in a single statement and advances its cursor. The first committed use wins. Overlapping pages in older archives keep all their references. The migration never reads objects, changes manifests, regenerates admission hashes or merges archives. See [rollout](../development/Deployment.md#archive-page-index).

### Published report snapshots

Schema 46 adds `exam_publication` and an idempotency index. A published revision references one existing draft revision. Archive deletion cascades through the report and revisions. The upgrade creates no publications. Back up the archive, referenced images, report tables and publication table together. Run the normal upgrade, verify schema 46, then check a zero-mistake paper and historical reads on an isolated copy with `ExamReportPostgresTests`. Disable the report adapter before recovery. Keep the compatible schema 46 binary and reconcile request keys after restoring the consistent backup. The down migration refuses to discard publications.

## Schema 47 — extraction image reconciliation

The additive migration creates an empty `image_reconciliation` table. It performs no storage operations.
Back up the database and bucket before upgrade. Verify schema 47 and review [operating modes and recovery](../operations/extraction-image-reconciliation.md).
Verify migration history and inventory on an isolated copy. A downgrade refuses to drop recovery bytes.
Use a matching database and binary for rollback, preserving recovery receipts and subsequent writes.

## Schema 48 — exam operation staging and receipts

The additive migration creates empty `exam_operation` and `exam_operation_part` tables. Pending bytes are private student data. Back up the database and private storage together. Check migration history, the inventory gate and `ExamOperationPostgresTests` on a disposable copy. Enable the gateway adapter only after upgrade. Disable writes during recovery, preserve receipts and reconcile committed IDs before resuming. The down migration refuses to drop existing rows. Exam deletion cascades to both tables. See [transport and retry](../Integration/ExamAnalysisProvider.md#private-submission-transport) for retention.

## Schema 51 — material annotations

`20261230000000_MaterialAnnotations` adds one private overlay table, keyed by student, product caller, source kind, native ID and one-based position. Keep the original identity, hash, edit token, actor and timestamp in columns. The JSONB document carries marks, evidence and coverage. Deleting a worksheet or mistake clears its overlays in the same transaction. The catalog checks both trigger definitions and the exact function body. Downgrade to 50 refuses nonempty overlay storage. Back up and rehearse restoration of each product database before upgrade.

The private POST endpoint `/api/repractice/review/{operation}` accepts list, context, page and save. It requires product authentication plus an independent matching `MaterialReview__Key` on Exercita and Emenda. Rotate the shared secret out of band. The portal supplies teacher, student and teaching subjects via Exercita. Only confirmed mistakes, caller-owned worksheets and authorized exams are eligible. Worksheet access requires explicit unclassified material consent at the portal. Resolve paths server-side. A save locks the parent, compares revision, page tokens, source hashes and closed coverage, writes changed pages and verifies all writes before commit. Exams reuse student_exam_annotation. No exam scores, mistake statuses, reports or analysis records change. This endpoint is independent of the published mistake HTTP contract.


Schema v52 adds review_task and data_feedback. See [material feedback](../Integration/Feedback.md).

## Schema 54 (20261231010000_MaterialOnlySignals)

Replace the review signal function to remove initial review dispatch for mistake items. Preserve change notifications, exam and worksheet dispatch, extraction wakeups and existing feedback. Downgrade restores the schema 53 function. No table or column is added. See [admission](../Integration/Marking.md).

## Schema 58 — owner-published image normalization

The additive migration 20270102010000_ImageOrientation verifies deferred current-file
references from the preceding upgrade before changing the table. It records status,
operation, attempt, expiry, retry deadline, error class, result and file retirement.
No existing handles are scheduled. See [the operating guide](../operations/image-orientation.md).

## Schema 59 — archive readiness

Migration 20270102020000_ArchiveReadiness preserves the original upload digest and
pending owner image on worksheet_page. The worksheet_pending index supports
publication recovery. student_exam and student_worksheet retain review_pending
until the last required page is published. The updated ruoyu_signal routine
queues only complete material and invalidates obsolete initial work.
Drain pending uploads before downgrade. See [operations](../operations/image-orientation.md).

## Schema 60 — mistake analysis fields

Migration 20270102030000_MistakeAnalysisFields adds three nullable jsonb columns to mistake_item: review_verdict (analysis verdict: verdict/expected/observed/reason/decision/decided_at/decided_by/source/note), crop_verdict (crop quality: ok/issues/note/needs_recrop/checked_by/checked_at) and crop_recipe (composed crop parts: version/unit/parts/imageId/rect/source). Each column is NULL until analyzed and carries a JSON-object check constraint. The upgrade is additive and backfills nothing; existing rows and HTTP contracts are unchanged. Down drops the three columns (their contents are lost). Backfill scripts and field shapes are described in [mistake analysis fields](../operations/mistake-analysis-fields.md).

## Schema 61 — exam upload time

Migration 20270102040000_ExamUploadTime adds `student_exam.created_at timestamptz NOT NULL` and the btree index `student_exam_created_idx (student_id, created_at, id)`. The column defaults to `clock_timestamp()`; existing rows backfill from their earliest `paper_record_revision.created_at` when one exists and otherwise keep that migration-time clock value. New exams set `created_at` from the database `clock_timestamp()` on first insert; idempotent replays (`ON CONFLICT DO NOTHING`) keep the original upload time. `GET /api/intake/extractions/collection/{student}/exams` now orders by `createdAt` descending then `id` ascending (after applying the optional `subject` filter before pagination) and returns `createdAt` on each item and detail; `examDate` is never used for ordering. Down drops the `created_at` column (and its index) while keeping all exam rows and pages; rolling back to a pre-61 binary therefore restores or downgrades schema cleanly before restart because earlier binaries refuse a database above their target version. Back up `ruoyu_emenda` before upgrade.
