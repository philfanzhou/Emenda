# ruoyu.mistake 集成接口清单

> **管理入口变更。** Ruoyu.Admin 曾按 [ADR-0010](https://gitee.com/philfanzhou/Ruoyu.Study/blob/master/docs/adr/0010-extract-ruoyu-admin.md) 独立部署，后按 [ADR-0030](https://gitee.com/philfanzhou/Ruoyu.Study/blob/master/docs/adr/0030-portal-hosted-administration.md) 停用。下文涉及该应用的调用属于历史记录。现行错题查看与修改由[教师门户管理端](https://gitee.com/philfanzhou/Ruoyu.Study/blob/master/src/teacher_portal/docs/modules/AdminConsole.md#mistake-items)调用 Emenda，[学生门户管理端](https://gitee.com/philfanzhou/Ruoyu.Study/blob/master/src/user_portal/docs/modules/AdminConsole.md)的上传记录管理对接 Studia。变更接口时核对实际调用方和[版本化 HTTP 合同](../Integration/MachineHttpContract.md)。
>
> **协议描述已过期**：本文中以 gRPC 描述的交互在实际实现中已改为 HTTP/JSON，gRPC 已整体移除。这是迁出前就已存在的文档漂移，尚未逐条重新核对；当前实现事实以本服务的 `Controllers/` 与路由配置为准。


## 集成总表

| # | 交互点 | 接口类型 | 方向 | 对端系统 | 触发场景 |
|---|--------|----------|------|----------|----------|
| 1 | SubmitMistakeUpload | gRPC | 入 | ruoyu.student | 学生上传图片后自动分发创建错题 |
| 2 | GetMistakeItem | gRPC | 入 | Ruoyu.Admin, teacher_portal, user_portal | 按ID查询单条错题 |
| 3 | GetMistakeItemsByUpload | gRPC | 入 | Ruoyu.Admin, teacher_portal | 按上传批次查询错题列表 |
| 4 | GetMistakeItemList | gRPC | 入 | Ruoyu.Admin, teacher_portal, user_portal | 分页查询错题列表 |
| 6 | ReviewMistakeItem | gRPC | 入 | teacher_portal | 审核单条错题（确认/退回） |
| 7 | AddMistakeItem | gRPC | 入 | teacher_portal | 手动添加错题条目 |
| 8 | UpdateMistakeItem | gRPC | 入 | Ruoyu.Admin | 更新错题条目 |
| 9 | DeleteMistakeItem | gRPC | 入 | teacher_portal, user_portal | 删除错题条目 |
| 10 | CompleteUploadReview | gRPC | 入 | teacher_portal | ~~完成整批审核~~ **已废弃**，仅保留供 LegacyClean 运维兜底 |
| 13 | LogMistakeProcess | gRPC | 入 | — | 记录处理日志 |
| 14 | GetMistakeProcessHistory | gRPC | 入 | — | 查询处理历史 |
| 15 | GetAllReferencedImagePaths | gRPC | 入 | Ruoyu.Admin | 获取所有引用图片路径（OSS审计） |
| 16 | StudentLearningGrpcServiceClient.MigrateImagesToMistake | gRPC | 出 | ruoyu.student | 图片迁移：uploads/ → mistakes/（替代直接 OSS CopyObject+DeleteObject） |
| 17 | GetPresignedUrl | gRPC | 入 | user_portal, teacher_portal | 生成 mistakes/ 路径图片的预签名 URL；Mistake 恢复直连 OSS（oss-path-autonomy），直接调用 `IOssService` + `ThumbnailHelper`，不再代理到 Student gRPC；路径前缀校验仅允许 `mistakes/`；支持缩略图（统一规则见 [显示尺寸](../Integration/ImageVariants.md)）：尺寸只接受 `full`（`large`/`original` 为别名）、`medium`=800px、`small`=400px、`thumbnail`=200px，其他值 400；转正、白底、不放大，一次解码生成三种尺寸；缩略图与原图同目录，路径格式 `{dirname}/{stem}_{size}.jpg`（示例：原图 `mistakes/2025/06/14/def/image.jpg` → 缩略图 `mistakes/2025/06/14/def/image_small.jpg`）；缓存命中直接返回预签名 URL，未命中则下载原图生成并上传后签名；生成失败时返回错误，原图仅在请求原始尺寸时签发；`IOssService.DeleteAsync` 先删原图再清理关联缩略图 |
| 18 | StudentLearningGrpcServiceClient.RemoveImagesFromRecord | gRPC | 出 | ruoyu.student | 审核确认时从上传记录移除已迁移图片 |
| 19 | StudentLearningGrpcServiceClient.MarkUploadRecordAsReturned | gRPC | 出 | ruoyu.student | 上传记录下无待审核条目时标记为已退回 |
| 20 | EF Core (Npgsql) | 数据库 | 出 | PostgreSQL | 所有数据持久化操作 |

## 失败语义总结

本服务调用外部系统失败时的降级策略：

| 外部系统 | 失败场景 | 降级策略 | 影响范围 |
|----------|----------|----------|----------|
| **Student** (MigrateImagesToMistake) | ReviewMistakeItem 确认时迁移图片失败 | catch 后 log error，继续处理下一张图 | 该图片未迁移到 mistakes/，source_regions 路径未更新 |
| **Student** (RemoveImagesFromRecord) | ReviewMistakeItem 确认后调用失败 | catch 后 log error，审核状态已持久化不受影响 | 上传记录中仍保留已迁移图片引用，需人工或补偿任务清理 |
| **Student** (MarkUploadRecordAsReturned) | 无待审核条目时标记上传记录失败 | catch 后 log error，审核状态已持久化不受影响 | 上传记录状态未更新为已退回，需人工或补偿任务处理 |
| **PostgreSQL** | 数据库操作失败 | EF Core 抛异常，gRPC 返回 INTERNAL 状态码 | 整个请求失败，调用方可重试 |

### 关键风险：ReviewMistakeItem 的非事务性

ReviewMistakeItem 涉及多步外部操作（Student MigrateImagesToMistake → student RemoveImagesFromRecord → student MarkUploadRecordAsReturned），**不具备事务性**：

1. 部分图片迁移成功部分失败 → 已迁移图片路径已更新，未迁移图片路径未更新
2. 图片迁移成功但 student gRPC 调用失败 → 审核状态已持久化，但上传记录未更新（需补偿）

**设计原则**: 审核状态持久化是业务关键节点，不因外部依赖临时不可用而回滚。调用方需设计补偿机制。

### ~~CompleteUploadReview 的非事务性~~（已废弃）

> CompleteUploadReview 已废弃（标记 `[Obsolete]`），仅保留供 LegacyClean 运维兜底。原 CompleteUploadReview 的图片迁移和上传记录更新逻辑已由 ReviewMistakeItem 逐条审核时即时处理。
