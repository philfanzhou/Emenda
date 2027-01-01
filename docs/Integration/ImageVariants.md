# Image display sizes

Schema 57 assigns separate UUIDs to an image and its files. A generated display file links to the exact source file through `source_file_id`. The serving adapter preserves the existing size names and cache layout below. See [image references](ImageReferences.md) for the database transition.

错题服务里所有界面上显示的图片使用同一套尺寸、同一种生成方式和同一条清理规则。代码中的唯一定义是 `Emenda.Common.Oss.ImageVariants`。

## 图片种类

下表是 schema v39 的对象存储键。接口和历史任务清单中保留的逻辑路径由 Emenda 解析到实际文件。

| 图片 | 存储键 | 归属 |
|---|---|---|
| 试卷页 | `emenda/exam-papers/{学生键}/{试卷ID前两位}/{试卷ID}/{页ID}.{jpg,png}` | 每套试卷独立保存。页序记录在 `student_exam.pages` |
| 任务专属原图、旋转副本 | `emenda/analysis-jobs/{任务ID}/originals/{图ID}.{jpg,png}` | 分析任务 |
| 任务补图 | `emenda/analysis-jobs/{任务ID}/supplements/{补图ID}/{图ID}.{jpg,png}` | 分析任务 |
| 错题图 | `emenda/mistake-images/{学生键}/{错题图ID}/original.png` | 通过错题或修订引用保留。历史图片沿用入库格式 |
| 尚未归档的上传回执 | `emenda/pending-pages/{学生键}/{SHA256}.{jpg,png}` | 可用于重试、归档或提交分析；唯一持有它的任务被删除时，仍可重用上传回执 |

三档 JPEG 缩略图与各自原图同目录。试卷 ID、页 ID 和错题图 ID 均使用无连字符的标识。运行中使用的私有旧题托管桶保留独立的访问边界，详见[升级说明](../database/migrations.md#20261211070000_imagelayout)。

后台任务详情的“撤回记录”按撤回前的顺序展示裁图，使用管理员图片接口 `GET /admin/api/extractions/{id}/withdrawals/{key}/images/{index}`。

## 尺寸

| `size` | 长边 | 格式 | 用途 |
|---|---|---|---|
| `full`（默认；`large`、`original` 为别名） | 原始 | 存储的原格式 | 全屏后点击“查看原图” |
| `medium` | 800 px | JPEG | 点击放大后的全屏预览 |
| `small` | 400 px | JPEG | 详情主图、纠偏参照图 |
| `thumbnail` | 200 px | JPEG | 错题列表、切题任务封面、缩略图条、原图列表 |

其他取值一律返回 `400 invalid_size`，不会生成任何对象。缩略图按显示方向转正（EXIF），透明背景铺白，去掉元数据，**不放大**。一次解码同时生成三个尺寸。

缩略图与原图同目录，命名为 `{stem}_{size}.jpg`。这条规则不能变更：所有删除逻辑都按它推导出缩略图路径。缩略图只是缓存，不是事实来源：切题图片先校验原图的长度和 SHA-256，再从校验过的字节生成缩略图；缩略图本身不记录摘要。

## 错题列表和详情的图片字段

`GET /api/mistakes` 和 `GET /api/mistakes/by-upload/{sourceUploadId}` 返回的每个 `content.images[i].displayUrl` 选用 `thumbnail`。单题详情及更新响应选用 `small`。详情的缩略图条使用 `thumbnailUrl`，点击放大时使用 `fullscreenUrl`，在全屏预览中再次点击“查看原图”时使用 `originalUrl`。

切题任务的 `sources[].links` 和 `questions[].images[].links` 提供相同的显示字段。列表直接展开详情时可取 `detailUrl`（400 px），`displayUrl` 的默认尺寸见 `displaySize`。任务列表的 `displayUrl` 为 200 px，详情、当前版本、重试、修订、单题纠偏和已接收补图的响应选用 400 px。任务卡片可取第一张来源页的 `links.thumbnailUrl`。按学科汇总的 `groups[].mistakes[].images[]` 是 200 px 地址，`imageLinks[]` 按相同下标提供各预览入口。纠偏建议的区域按 `sourceId` 对应任务来源页。管理端使用管理会话下的地址，产品调用方使用调用方授权的地址。

Portal 负责浏览器访问入口和学生、教师的权限检查。旧图沿用临时签名时，Portal 可以将该图片的 `path` 与后端选定的 `displaySize` 交给预签名接口。缩略图签名或生成失败时返回错误，只有请求原图时才签发原图链接。切题图通过受保护的图片接口读取。列表和详情响应不需要提前向对象存储申请签名。

## Concurrent reads

On a cache miss, requests for the same stored parent share one render flight across sizes: the first caller renders and stores every size, and the waiters receive the same rendered variants instead of rendering again. Unrelated parents do not serialize on a global lock, but a bounded set of render flights (parent read, decode, encode and cache store) runs per process, limited by processor count, so a burst of distinct parents cannot start unbounded concurrent downloads and renders. Cache hits bypass the flights. Up to four display image decodes can run per process, limited by processor count. Private images still use their original publication and ownership rules.

## Immutable image revalidation

Versioned crops, withdrawal snapshot images and retained confirmed crops answer with a strong `ETag` derived from the immutable object address and the display size. The tag is computed after authorization and before any object storage read, so `If-None-Match` (weak tag, list and `*` accepted) answers an empty `304` without reading storage. These responses keep `Cache-Control: private, max-age=86400`. Mutable picture addresses keep `private, no-store` and carry no `ETag`.

## 何时生成

1. **写入时登记**：原图入库、补图接受、裁图发布时，在同一事务里把原图路径写入 `image_variant_task`。
2. **后台补齐**：`ImageVariantWorker` 持续处理 `image_variant_task`。缺哪个生成哪个，多实例用 `FOR UPDATE SKIP LOCKED` 加 10 分钟租约分工，对象存储暂时不可用时退避重试，最多 8 次。只有仍持有该次租约的进程才能完成任务或安排重试。原图已删除、摘要不符或无法解码时放弃，并记录 warning。
3. **读取时兜底**：带 `size` 读取时，如果缩略图不存在，就从校验过的原图当场生成并保存，再返回。正确性不依赖后台补齐。

schema v23 升级会把现有任务的原图（含已接受补图）、当前版本裁图，以及所有错题 `source_regions` 里的图片写入 `image_variant_task`，部署后自动补齐历史数据，不需要人工操作。后台固定每批处理 8 条任务。读取时仍会按需生成缺失的图片。

## 清理

删除原图时一定连带删除它的所有缩略图，且先删原图、后删缩略图：

- 切题裁图与未接受补图：回收队列调用 `DeleteDerivedAsync`，删除对象及三种缩略图的全部 S3 内容版本。
- 删除任务（管理员 `DELETE /admin/api/extractions/{id}`，或获授 `canOperateExtractions` 的 `DELETE /api/ops/extractions/{id}`）：原图经 `DeleteExtractionOriginalAsync` 连同缩略图一起回收；未确认错题的裁图经 `DeleteDerivedAsync` 回收。回收按对象组（对象本身加三种缩略图）复查引用，所以**已确认错题的保留裁图及其缩略图一起保留**，删除后仍可用 `GET .../retained/{itemId}/images/{index}?size=` 或 `GET /api/mistakes/{id}/images/{index}?size=` 读取。
- 任务盘点只登记原图和裁图本身（缩略图命名不满足任务对象路径校验），缩略图从不单独回收，只随父对象整组删除。
- 旧图：`S3OssService.DeleteAsync` 同样先删原图再删缩略图。

并发安全：生成方上传缩略图后会复查原图是否还存在，不存在就删掉刚写入的缩略图。删除方先删原图、再删缩略图。所以要么删除方的清扫看到了缩略图，要么生成方的复查发现原图已经没了，缩略图不会比原图活得更久。后台补齐遇到已删除任务的原图会直接放弃，不会生成。

## 合同

- [mistake-http-v7](mistake-http-v7.json)（v8 沿用）：错题新增 `content.images[i].role`（`question` 题目图 / `source` 原图），与 `/images/{i}` 的下标一一对应；图片接口本身不变。
- [mistake-http-v6](mistake-http-v6.json)：新增 `GET /api/mistakes/{id}/images/{index}?size=`（按错题读取，统一覆盖切题、对话和旧错题，任务删除后的保留错题也可读；`no-store`）；签名接口统一尺寸词表（v11 起对话采集下线，`mistakes/conversation/` 不再读取或签名）。
- Source, crop and retained crop reads accept `size`. Source links survive orientation repairs and use `Cache-Control: private, no-store`. Versioned and retained crops use `private, max-age=86400`. See the [extraction contract](emenda-extraction-v2.json).

两份合同都是增量修改（新增路由和可选参数），沿用上游在 #37 中原地演进 v6/v2 的做法。
