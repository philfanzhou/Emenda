# PostgreSQL 存储集成

Emenda 使用 Npgsql/EF Core 访问自有的独立 PostgreSQL 数据库，连接串只来自 `ConnectionStrings:Emenda`（详见[部署说明](../development/Deployment.md)）。表、字段和关系的权威说明见[数据库文档](../database/README.md)。

## 启动时自动升级

Host 在映射 HTTP 端点和启动后台 worker 前，在一个持有 advisory lock 的事务中检查 public schema 的关系、列、类型、默认值、索引、约束和 `__EFMigrationsHistory`：空库、已知 EF 历史的旧库和旧版自动维护留下的已知结构（先收敛，被移除或改写的数据归档到 `legacy_archive`）升级到目标结构并核验后提交，已是目标时不写入；陌生 `public.mistake`、不完整或未知结构及矛盾历史直接拒绝且不写库；其他 schema 的同名表不触发 public schema 检查。升级失败整体回滚。核验期间应避免外部并发 DDL。

支持的形态与边界见[迁移历史](../database/migrations.md)。`--upgrade-empty-db` 与 `--upgrade-known-db` 为兼容现有脚本保留，执行同一升级后退出。受支持 `public.mistake` 在启动时转换，保留旧条目、关系和图片，原行与动作改号前值归档；同 ID 现表优先，见[旧表转换](../database/migrations.md#旧表-mistake-的转换)。操作见[部署说明](../development/Deployment.md)。JSONB 序列化和级联删除见[表文档](../database/README.md)。

## Student-managed extraction originals

仅 `/api/intake/extractions/images` 验签取得的学生，且在本地试点名单中，新建任务时才建立 `emenda-job` 持有关系。既有任务、可传 `studentId` 的旧上传接口和未试点学生继续走原存储。补图由已授权调用方在既有任务、题目和错题下提交，使用任务已绑定的学生，不接收外传的 `imageId` 或学生 ID。原有图片 API 和显示链接不变；`ExtractionSource.path` 对新图是逻辑引用，不是可下载的 OSS 路径。请使用带权限的 `links` 或 `/{jobId}/sources/{sourceId}`。

Emenda 每次调用都签发有效期 60 秒的 `originals.hold` 令牌。`iss` 固定为 `urn:ruoyu:mistake`，`aud` 固定为 `urn:ruoyu:student-integration`，`sub` 固定为 `ruoyu.mistake`。Studia 的 `Student:Integration:Mistake` 应匹配这三个值。Portal 传入的学生断言仍按独立配置校验。

Student 服务端接口基址为 `/api/students/{studentId}/emenda-jobs/{jobId}/originals`。`POST` 接收原始 JPEG/PNG（每张 ≤ 15 MiB）；Emenda sends the source UUID as `Idempotency-Key` and verifies the image ID, type, byte count and SHA-256. The application never reconstructs or requires a Studia storage key. 随后 `GET /{imageId}` 读取精确任务持有的字节，校验后才发布。读取原图、检测版面、裁图及按需渲染显示尺寸都走该引用，不向 Student 桶写缩略图。首次生成分析图时同样校验原图；命中缓存后只读 Emenda 自己的派生 JPEG。分析图按任务、原图 SHA-256 和档位隔离，不提供展示链接，随任务或失效的补图回收。裁图及其缩略图仍由 Emenda 管理。无需两边 OSS 指向同一个桶。

接收失败保留 `Staging`。用相同学生、原始字节和原请求键重试，不能改传 Student 图片 ID。若 POST 结果不明或读回失败，使用原载荷重放；不能判定持有关系时删除返回 `409 original_attach_pending`，不伪报成功。若补图已经过期且结果不明，需按 job 和学生与 Student 管理方人工对账，不能从对象名推测归属。通过验证后，任务删除与待释放引用在同一 Emenda 数据库事务提交；后台只调用 `DELETE /{imageId}` 解除精确关系，失败保留回执并退避重试。删除后保留的已确认错题仍读取 Emenda 裁图。Emenda 不释放聊天或上传记录持有关系，不移动或物理删除 Student 原图。

此路径不重新引入历史 Student polling/handoff，不消费或删除上游上传记录，不迁移历史，也不把两个独立部署的旧图宣称为已去重。配置及回退要求见[部署说明](../development/Deployment.md#optional-student-managed-originals)。

## 验证与运维

`ReadOnlyStartupPostgresTests` 与 `LegacySchemaGuardPostgresTests` 使用独立 PostgreSQL 测试库覆盖空库与已知结构的启动自动升级、目标结构零写入、受限账号、冲突结构、历史一致性、并发、回滚及陌生旧表拒绝；`LegacySchemaConvergencePostgresTests` 覆盖精确旧表转换与归档。分别设置 `MISTAKE_READONLY_TEST_CONNECTION` 与 `MISTAKE_LEGACY_GUARD_TEST_CONNECTION` 为专用 PostgreSQL 管理连接串后，在 `src/services/ruoyu.mistake/src` 运行 `dotnet test Ruoyu.Study.Mistake.sln --configuration Release`。生产旧库建议升级前保留备份，不通过旧版本或手工 stamp 绕过检查。
