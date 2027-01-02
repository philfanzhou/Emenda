# ruoyu.mistake 系统上下文

Emenda 是独立的错题管理服务。当前服务边界见[领域说明](../../CONTEXT.md)，调用约定见[版本化 HTTP 合同](../Integration/MachineHttpContract.md)。

> **历史架构。** 下图及后文保留迁出前的服务名和 gRPC 调用关系。Ruoyu.Admin 已按 [ADR-0030](https://gitee.com/philfanzhou/Ruoyu.Study/blob/master/docs/adr/0030-portal-hosted-administration.md) 停用。当前[教师门户管理端](https://gitee.com/philfanzhou/Ruoyu.Study/blob/master/src/teacher_portal/docs/modules/AdminConsole.md#mistake-items)通过服务凭据访问 Emenda，[学生门户管理端](https://gitee.com/philfanzhou/Ruoyu.Study/blob/master/src/user_portal/docs/modules/AdminConsole.md)向 Studia 查询上传记录。

## 系统上下文图

```
                          ┌──────────────────┐
                          │  Ruoyu.Admin    │
                          │  (管理后台)       │
                          └────────┬─────────┘
                                   │ gRPC :5006
                                   │ GetMistakeItemList, GetMistakeItem,
                                   │ GetMistakeItemsByUpload, UpdateMistakeItem,
                                   │ GetAllReferencedImagePaths
                                   ▼
┌──────────────┐  轮询 gRPC  ┌──────────────────────────────┐     S3 API    ┌──────────────┐
│              │◀────────────│                              │─────────────▶│              │
│  ruoyu.      │  :5005      │       ruoyu.mistake          │              │  MinIO /     │
│  student     │             │    (错题本 HTTP 服务)         │              │  SeaweedFS   │
│              │             │                              │◀─────────────│  (S3 兼容)   │
└──────────────┘             │       HTTP 端口: 5007         │              └──────────────┘
  GetProcessing              │                              │        ┌──────────────┐
  UploadRecords              │              │               │        │  VL Provider │
  RemoveProcessed            │              │ EF Core       │        │ OpenAI API   │
  Images                     │              ▼               │        │ compatible   │
  CreateReturned                 │       ┌──────────────┐       │        └──────────────┘
  Record                     │       │ PostgreSQL   │       │              ▲
                             │       └──────────────┘       │              │ HTTP
│              │             │                               │              │
│teacher_portal│─────────────│                               │──────────────┘
│  (教师端)    │  gRPC :5006 │                               │  VL 图片分析
└──────────────┘             │                               │
  ReviewMistakeItem,         │                               │
  CompleteUploadReview,      │                               │
  AddMistakeItem,            │                               │
  DeleteMistakeItem,         │                               │
  GetMistakeItemsByUpload    │                               │
                             │                               │
┌──────────────┐             │                               │
│  user_portal │─────────────│                               │
│  (学生端)    │  gRPC :5006 │                               │
└──────────────┘             │                               │
  GetMistakeItemList,        │                               │
  GetMistakeItem,            │                               │
  DeleteMistakeItem          │                               │
                             └──────────────────────────────┘
```

## 上游调用方

### ruoyu.student（被动查询）

- **协议**: gRPC (HTTP/2)，目标端口 5005
- **调用方组件**: `UploadPollingWorker`（Mistake 服务内的 BackgroundService）
- **调用接口**: `GetProcessingUploadRecords`（轮询）、`RemoveProcessedImages`（处理完成通知）、`CreateReturnedUploadRecord`（退回）
- **典型用途**: Mistake 每 60 秒轮询 Student 的 Processing 状态上传记录，获取标记为 "mistake" 的图片进行 VL 分析和错题创建

### Ruoyu.Admin

- **协议**: gRPC (HTTP/2)，目标端口 5006
- **调用接口**: `GetMistakeItemList`, `GetMistakeItem`, `GetMistakeItemsByUpload`, `UpdateMistakeItem`, `GetAllReferencedImagePaths`
- **典型用途**: 管理后台查看/编辑错题数据；`OssAuditWorker` 调用 `GetAllReferencedImagePaths` 进行 OSS 垃圾清理审计

### teacher_portal

- **协议**: gRPC (HTTP/2)，目标端口 5006
- **调用接口**: `GetMistakeItemsByUpload`, `ReviewMistakeItem`, `CompleteUploadReview`, `AddMistakeItem`, `DeleteMistakeItem`, `GetMistakeItemList`
- **典型用途**: 教师审核流程的核心消费者——查看待审核列表、逐条审核错题、完成整批审核

### user_portal

- **协议**: gRPC (HTTP/2)，目标端口 5006
- **调用接口**: `GetMistakeItemList`, `GetMistakeItem`, `DeleteMistakeItem`
- **典型用途**: 学生端查看自己的错题列表和详情，可删除自己的错题记录

## 下游依赖

### ruoyu.student（主动调用）

- **协议**: gRPC (HTTP/2)，目标端口 5005
- **调用接口**: `GetProcessingUploadRecords`（轮询采集）、`RemoveProcessedImages`（处理完成通知）、`CreateReturnedUploadRecord`（退回创建记录）
- **调用场景**: `UploadPollingWorker` 轮询 Processing 记录；审核退回时创建 Returned 记录

### VL Provider (OpenAI 兼容 Chat Completions)

- **协议**: HTTP/HTTPS，OpenAI 兼容 API（`/v1/chat/completions`）
- **接口**: `{BaseUrl}/chat/completions`
- **调用场景**: `VlUploadAnalyzer` 对错题图片进行视觉语言分析，按学科/年级分组（`AnalyzeAsync`）或对单条错题重新生成根因（`ReAnalyzeAsync`）；HTTP 调用由共享库 `Ruoyu.Study.Ai.Shared` 的 `OpenAiCompatibleClient` 统一处理（鉴权、超时、重试）
- **配置**: `VlAnalyzer` 配置段（ApiKey、BaseUrl、Model、Temperature、TimeoutSeconds、MaxRetries、RetryDelayMs）
- **start.sh 环境变量约定**: `start.sh` 显式映射以下 3 个最关键的配置（其余如 `Temperature` / `TimeoutSeconds` / `MaxRetries` / `RetryDelayMs` 走 `appsettings.json` 默认值）：

  | 启动脚本变量 | 环境变量 | 配置键 | 默认 | 必填 |
  |---|---|---|---|---|
  | `VL_API_KEY` | `VlAnalyzer__ApiKey` | `VlAnalyzer:ApiKey` | 空 | 是（生产） |
  | `VL_API_BASE_URL` | `VlAnalyzer__BaseUrl` | `VlAnalyzer:BaseUrl` | `https://api.stepfun.com/v1`（部署脚本） | 否 |
  | `VL_MODEL` | `VlAnalyzer__Model` | `VlAnalyzer:Model` | `step-3.7-flash`（部署脚本） | 否 |
- **请求体约定**: 请求体**不发送** `max_tokens` 字段，让 API provider 使用自身的默认输出限制。当前使用的模型（mimo 1M 上下文、stepfun 256K 上下文）均无需显式指定输出上限。同理，不设置总上下文长度限制——该值是 provider 端模型的固有能力，API 调用中设置不会让超长输入自动截断，超限时 provider 会直接返回错误
- **响应格式兼容**: 部分 provider（如 stepfun）的 `content` 字段会被 markdown 代码块包裹（` ```json ... ``` `），现有解析逻辑通过 `IndexOf('[')` + `LastIndexOf(']')` 提取 JSON 子串，能稳定处理
- **失败策略**: HTTP 失败自动重试（`MaxRetries`）；4xx（除 429）立即抛错；解析失败（content 为空 / JSON 解析失败）不重试，由 `ReanalyzeJobHostedService` 标记 Job 为 `Failed`、由 `UploadPollingWorker` 走默认 "Mistake upload (VL skipped)" 兜底分组

### OSS (MinIO / SeaweedFS)

- **协议**: S3 兼容 API
- **接口**: `IOssService`（生产: `S3OssService`，开发: `LocalFileOssService`）
- **允许前缀**: `mistakes/`、`uploads/`（轮询期间需要读取 uploads/ 下的图片）
- **调用场景**: `UploadPollingWorker` 中图片迁移（uploads/ → mistakes/）；`ReviewMistakeItem` 退回时反向迁移（mistakes/ → uploads/）；缩略图生成
- **失败策略**: 单图迁移失败不阻塞整体流程，catch 后 log error 继续

### PostgreSQL

- **协议**: Npgsql (PostgreSQL)
- **访问方式**: EF Core
- **数据库**: `ruoyu_study_mistake`

## 服务边界

| 边界规则 | 说明 |
|----------|------|
| 数据权威 | mistake 是 `mistake_item`、`process_log` 两张表的唯一写入者 |
| 只读引用 | `student_id`、`source_upload_id`、`reviewer_id` 为外部引用字段，mistake 不校验其存在性 |
| 主动调用 Student | 通过 `UploadPollingWorker` 轮询 Student 的 Processing 记录；审核退回时调用 `CreateReturnedUploadRecord` |
| 不调用其他业务服务 | 不调用 Homework、Quaestura（原 QuestionBank，已迁出为独立仓库，ADR-0011）等其他业务微服务 |
| 不做认证鉴权 | 认证在 portal 层完成，mistake 信任调用方传入的身份参数 |
| OSS 路径归属 | `mistakes/` 前缀由 mistake 主责；`uploads/` 前缀由 student 主责；轮询期间 mistake 可读写两个前缀 |
