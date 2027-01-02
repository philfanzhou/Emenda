# 数据库文档

Schema 19 (`20261122000000_DropManagedSourceTables`) removes the platform-era managed source tables (`source_*`, `legacy_return*`, `layout_job*`) and their guard triggers; the upgrade refuses to run while any of them holds a row. Schema 27 (`20261129000000_DropIdleMistakeAnalysis`) drops the unused `mistake_analysis` table and `reanalyze_job.analysis_input`, refusing while either holds data. Schema 28 (`20261130000000_DropRetiredReanalyzeAndIntakeTables`) drops `reanalyze_job` and `product_intake_request` after copying any remaining rows into `legacy_archive`. Schema 29 removes the practice table and keeps the image reference guard for mistake items. Schema 31 (`20261203000000_RetireConversationCollection`) retires conversation collection: it copies `conversation_collection_job`, `conversation_mistake_receipt`, every conversation mistake and its process logs unchanged into `legacy_archive`, then drops both tables and `mistake_item.conversation_active` and limits `source_kind` to `extraction` and `legacy`. See [migration history](./migrations.md).

Schema 18 added `20261118000000_AddConversationMistakes` after the preserved schema-17 structured-analysis migration (conversation jobs, permanent receipts and mistake evidence snapshots); schema 31 retired it.

> **本目录是 ruoyu.mistake 数据库结构的唯一事实源。**

## 表清单

| 表名 | 说明 | 详细文档 |
|------|------|----------|
| `mistake_item` | 错题条目，核心业务表 | [tables/mistake_item.md](./tables/mistake_item.md) |
| `process_log` | 处理日志，记录错题生命周期 | [tables/process_log.md](./tables/process_log.md) |
| `legacy_archive` | 旧结构收敛时被移除或改写数据的只追加归档 | [tables/legacy_archive.md](./tables/legacy_archive.md) |

## 实体关系

```
mistake_item (1) ────< (N) process_log       [CASCADE]
```

详见 [relations.md](./relations.md)

## 枚举值

### ReviewStatus（mistake_item.review_status）

| 值 | 名称 | 说明 |
|----|------|------|
| 0 | UNSPECIFIED | 未指定 |
| 1 | PendingReview | 待审核 |
| 2 | Confirmed | 已确认 |
| 3 | Rejected | 已退回 |

### ProcessAction（process_log.action）

| 值 | 名称 | 说明 |
|----|------|------|
| 0 | UNSPECIFIED | 未指定 |
| 1 | Created | 创建错题 |
| 2 | Analyzed | 分析 |
| 3 | ReviewConfirmed | 审核确认 |
| 4 | ReviewRejected | 审核退回 |

## 迁移历史

- `20260514051544_InitialCreate`：初始业务表与索引
- `20260612030015_AddStudentIdToProcessLog`：日志 student_id 与练习路径 jsonb
- `20260626000000_AddReanalyzeJob`：再分析任务
- `20260929000001_RenameReviewCommentToRootCause`：版本化根因列重命名
- `20260930000001_LeaseReanalyzeJobs`：全局领取租约与终态栅栏
- `20261008000001_AddLegacyArchive`：旧结构收敛归档表（其余迁移见[迁移历史](./migrations.md)）

服务启动时自动把空库、已知 EF 历史的旧库和旧版自动维护留下的已知结构升级到当前结构，已是目标时不写入；不支持的结构拒绝启动且不修改。详见[迁移历史](./migrations.md)和[部署说明](../development/Deployment.md)。

## 数据库类型

PostgreSQL（Npgsql 提供程序）。


StorageReferences v1 已按 [ADR-0030](https://gitee.com/philfanzhou/Ruoyu.Study/blob/master/docs/adr/0030-portal-hosted-administration.md) 第 4 步删除：迁移 `20261107000001_DropStorageReferenceSnapshots` 删除 `storage_reference_snapshot` 表与 `guard_storage_reference_snapshot` 函数（快照会过期、不是业务数据，非空也直接删除；Down 重建空表），它是 schema 版本 14；版本 10–13 的精确 schema 检查仍要求该表。
