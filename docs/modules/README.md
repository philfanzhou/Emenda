# 功能索引

错题只通过 AI Tutor 自动提取（[AutomaticExtraction](./AutomaticExtraction.md)）进入 Emenda（对话采集已在 schema v31 下线）；以下是入库之后的生命周期功能。

| 业务域 | 功能点入口 |
|--------|------------|
| Intake | [AutomaticExtraction](./AutomaticExtraction.md) |
| ImagePathQuery | [GetAllReferencedImagePaths](./ImagePathQuery/GetAllReferencedImagePaths/01-FEATURE.md) |
| MistakeManagement | [DeleteMistakeItem](./MistakeManagement/DeleteMistakeItem/01-FEATURE.md), [GetMistakeItem](./MistakeManagement/GetMistakeItem/01-FEATURE.md), [GetMistakeItemList](./MistakeManagement/GetMistakeItemList/01-FEATURE.md), [GetMistakeItemsByUpload](./MistakeManagement/GetMistakeItemsByUpload/01-FEATURE.md), [UpdateMistakeItem](./MistakeManagement/UpdateMistakeItem/01-FEATURE.md) |
| MistakeReview | [Version-bound review](./AutomaticExtraction.md#pre-merge-isolation-and-version-bound-review) |

旧的上传入口（`/api/mistakes/upload`、`POST /api/mistakes`、`/api/intake/uploads`）、UploadPollingWorker、VL 分组与结构化重分析、CompleteUploadReview 以及受管来源入库/目标/退回/交接/对账/版面作业均已移除（schema v19）。旧的按条目审核 `POST /api/mistakes/{id}/review` 与处理日志读写 `POST/GET /api/mistakes/{id}/process-logs` 已在 mistake-http-v12 移除；处理日志仍由审核与修订在内部写入。
