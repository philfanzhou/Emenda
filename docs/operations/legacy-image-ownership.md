# 旧错题删题、换图后的图片归属（#74）

## 2026-12-01 只读核对

以各环境 Emenda 库中 `source_kind='legacy'` 的错题为起点，展开 `source_regions[].sourceImagePath`，按完整对象键区分大小写、去重，再对全部错题查引用。下表统计当前错题正在使用的原图路径。盘点范围不包括已经从所有错题消失的对象，也不能用来估算整桶孤儿数。

| 环境 | 旧错题 | 不同原图路径 | 恰有一道错题精确引用 | 有错题引用同名其他扩展或现行缩略图 | 命中旧 intake 成功回执 |
| --- | ---: | ---: | ---: | ---: | ---: |
| 测试环境一 | 68 | 73 | 73 | 0 | 0 |
| 测试环境二 | 69 | 74 | 74 | 0 | 0 |
| 生产 | 68 | 73 | 73 | 0 | 0 |

三套环境的路径都符合旧平台 `mistakes/{GUID}/年/月/日/{GUID}/{文件名}` 的格式。对照学生库的上传记录和指纹，精确路径以及换成 `uploads/`、`homework/` 后的同后缀路径均为零命中。上传记录的 `image_paths` 是文本，核查涵盖对象数组、字符串数组和单路径。对照作业详情、日常提交、附件、批注和图片清理记录，含可还原对象键的 URL，精确引用也为零。跨库结果分别取自只读查询；应用可以在查询结束后继续建立引用。

## 谁写入对象，谁能新增引用

| 来源 | 已核实的行为 | 回收时的影响 |
| --- | --- | --- |
| 旧 Ruoyu.Study | 在 `33c57ad4` 的 `UploadPollingWorker` 和 `CompleteUploadReview` 中，平台把上传对象复制到 `mistakes/` 下的相同后缀，再改写错题引用。Emenda 的 `LegacyMistakeConverter` 迁移数据库记录。 | 这些代码解释了现有键的形状。迁移没有给每个 S3 对象版本登记删除权。 |
| 旧 Emenda intake | `28d9341` 的 `ProductIntakeService.StoreImagesAsync` 使用 `mistakes/intake/{请求摘要}/{序号}`。目标已存在且内容校验通过时也能成功。 | 即使有匹配的历史回执，也只能证明当时接受过该内容。 |
| 当前 Emenda | 普通更新接口接受调用方提供的 `sourceRegions`，旧题可直接换图。公开和管理端删题都调用 `DeleteMistakeItemAsync`。提取任务另有自己的生成、归档和回收流程。 | 普通写入可在回收检查之后建立引用。只在回收端获取路径锁不能阻止这一写入。仅调整裁剪框或审核状态时，原图仍有引用。 |
| Studia | `ValidateAndUpdateFingerprintAsync` 在记录的对象消失后尝试其他前缀，将仍存在的对象写回 `image_fingerprint.oss_path`。后台指纹清理也会触发这段逻辑。 | 核对时要保留相同后缀的潜在引用。实施自动回收时须处理指纹改指与删除的并发。 |
| Exercita | 已核对生产版本 `21800a80` 的普通作业创建入口。它将 `request.ImagePaths` 传入 `CreateHomeworkAsync`，保存到作业详情；这个字段可填旧路径。 | 仅靠 Emenda 事务无法阻止作业在另一库开始引用旧图。创建作业和学生提交作业使用不同的校验。 |
| 缩略图 | Emenda 按需读取与后台任务均可生成三种尺寸。Studia 的预签名地址入口也能调用缩略图生成器。相同目录的 `page.jpg` 与 `page.png` 会生成同一组缩略图。 | 单独确认每个父对象和衍生键的使用者。衍生键本身也可能出现在业务引用中。 |

跨仓库实现可从历史平台、学生服务和生产作业服务的对应版本复核。[旧平台迁移代码](https://gitee.com/philfanzhou/Ruoyu.Study/blob/33c57ad468363276198f0d61e0ba6a041f1f2f71/src/services/ruoyu.mistake/src/Host/Services/UploadPollingWorker.cs) · [Studia 指纹修复](https://github.com/philfanzhou/Studia/blob/bf9e7312679415c44cda9b8e0fb4ed179bdc0ddb/src/Domain/Services/ImageUploadDomainService.cs) · [Exercita 作业创建](https://github.com/philfanzhou/Exercita/blob/21800a80b6c349e68ae6d7380c06a93017bd151a/src/Domain/Services/HomeworkDomainService.cs)

## 如何复查单个父图

在与目标桶配套的 Emenda 库运行只读查询，传入规范的完整父对象键。脚本按错题 ID 去重。[核查 SQL](../../script/verification/legacy-image-evidence.sql)

```sh
psql -X -v ON_ERROR_STOP=1 -v image_path='mistakes/example/page.jpg' -f script/verification/legacy-image-evidence.sql
```

- `historical_intake_receipt_matches` 表示该路径命中过往 intake 的成功回执。
- `current_exact_mistake_items` 统计原图键在错题区域、内容图片或提取归档保留文件中的精确引用。
- `current_related_mistake_items` 统计引用同目录同主文件名其他路径、或直接引用三种现行缩略图键的错题。同一道题可同时命中两列，两列不能相加求题数。

对象版本、桶内其他同名父图、学生指纹别名、作业引用和正在执行的写入均需另外核对。三列全零仍不足以放行 S3 删除。

## 2026-12-02 测试环境二 升级后实测

在正在运行的 Emenda `0.1.1-rc.32`（`ca7ac8a`）上跑了两批用例。每批用随机前缀上传三张合成 PNG，以数据库夹具创建旧题。换图、裁剪框更新、删题以及四种尺寸的读取都走部署实例的 HTTP 接口。逐键对比 S3 内容摘要，并核对已提交的数据库引用数。

| 场景 | 观察结果 |
| --- | --- |
| 删除一条共享引用，或仅调整裁剪框 | 剩余错题可读原图和三种缩略图，文件内容一致。 |
| A、B 换为 B、C，另一题仍引用 A | A、B、C 各剩一道题引用，三个原图和九个缩略图均可读。 |
| 唯一引用 A 的一题从 A、B 换为 B、C | A 的引用归零，原图和三个缩略图依然存在，内容未变。B、C 可正常读取。 |
| 删除最后几道题 | 错题接口返回 404。三张原图的数据库引用均为零，40 秒后 S3 的 12 个对象仍在，摘要一致。 |

测试工具直接上传的旧图没有 Emenda 托管记录。rc.32也没有为普通旧题登记托管和排队回收的流程，因此这次实测不能验收托管旧图的故障重试和重启续跑。测试工具已清理两批合成数据，逐批复核错题、S3 对象及缩略图任务均为零。测试环境二 的旧题及原图路径数回到 69 和 74。

另跑了 15 项自动化回归，全部通过。数据库用例使用 测试环境二 上的临时 PostgreSQL，S3 故障由测试替身模拟。覆盖普通旧题的事务回滚和并发新增引用，以及提取任务的退役路径保护、部分删除失败和恢复清理。临时数据库容器已移除。

## Schema v32 的托管与回收

部署时为每个 Emenda 数据库预先创建并配置一个独占的 S3 桶（`Oss__LegacyImageBucket`，使用 `start.sh` 时为 `OSS_LEGACY_IMAGE_BUCKET`）。该桶使用已配置的 S3 端点及 Emenda 凭据，需要读、写、列出版本和删除版本的权限。学生服务和作业服务继续使用原有共享桶。托管记录绑定到写入时的端点和桶，备份或恢复时应与数据库配套。专用桶尚未配置或不可访问时，上传接口返回 503。

对已有旧题的指定图片位置调用 `PUT /api/mistakes/{id}/images/{index}`，请求体为 PNG 或 JPEG 文件，最大 15 MiB，限单帧、每边最多 8192 像素、总计最多 1600 万像素，索引从 0 开始。接口沿用产品调用方鉴权。成功后返回 `sourceImagePath`，格式为 `emenda-image:{32位标识}`。同位置重复上传相同字节返回同一标识。另一道旧题可以通过已有的 `PUT /api/mistakes/{id}` 引用该标识。取图使用错题详情返回的图片 URL，支持原图及三种显示尺寸。历史共享键继续按原方式读取；接管需要显式上传图片内容，原共享对象予以保留。

`managed_legacy_image` 在同一事务记录原始字节、SHA-256 和错题引用；后台进程将原图及三个尺寸写入专用桶，成功后释放数据库暂存字节。引用数按题去重。失去最后引用时，同一事务将该标识退役并登记清理；数据库会拒绝重新引用退役标识（HTTP 409）。后台进程逐个清理该图片的四个对象键及所有版本，失败后持久登记重试。可以用以下只读查询观察进度。

```sql
SELECT count(*) FILTER (WHERE item_count > 0 AND original IS NOT NULL) AS awaiting_upload,
       count(*) FILTER (WHERE item_count > 0 AND original IS NULL) AS stored,
       count(*) FILTER (WHERE item_count < 0) AS awaiting_deletion
FROM managed_legacy_image;
```

升级回归使用独立 PostgreSQL 和启用版本控制的 MinIO，覆盖共享、换图、并发、回滚及服务中断。`python3 script/verification/managed-legacy-images.py <待测镜像> <schema-v31镜像>` 可重跑。历史非标准尺寸缓存另见 [#75 运维流程](legacy-size-cache-audit.md)。

CI 的 `Container image build` 作业用本次构建的 `emenda:ci` 运行上述回归，升级起点固定为已发布的 rc.32 镜像摘要。复现同一 MinIO 环境可先运行 `docker build -f script/verification/Dockerfile.minio -t emenda-minio:ci script/verification`，再用环境变量 `EMENDA_TEST_MINIO_IMAGE=emenda-minio:ci` 运行脚本。

2026-12-02 在 测试环境二 的隔离实例中，从含历史错题的 rc.32 数据库升级成功。已验证重复上传、同图裁剪、共享图片四种尺寸可读、最后一题删除、A/B 换 B/C，以及最后引用移除与新增引用并发。故障用例预先移除一个文件、制造额外版本及删除标记，然后停用 MinIO；退役标识返回 409。重启 Emenda、恢复 MinIO 后，专用桶内测试文件的所有版本和登记行均归零，历史共享原图仍可读取。
