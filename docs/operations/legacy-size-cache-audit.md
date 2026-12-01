# 旧尺寸缓存：按对象核查（#75）

本流程只处理历史缓存，不替代删题、换图时的回收（#74）。已有盘点的 **33、35** 是两个环境分别按名称筛出的候选数，不是可删除数，也不是当前库存。旧版 `ThumbnailHelper.GenerateThumbnailAsync` 对未知尺寸使用 800px，但仍用请求的尺寸名构造键（见 `92b81e9^:vendor/Emenda.Common/Oss/ThumbnailHelper.cs`）。当前 `ImageVariants.Normalize` 将 `large` 当作原图，拒绝未知尺寸；两点都不足以证明某个 `_large.jpg` 是缓存。

## 逐环境核对

1. 在受限位置保存带时间戳的对象清单（桶、完整键、版本 ID、长度）。按历史命名发现候选，原样保存键，区分大小写。不要按后缀直接删除。同目录 `a.png` 和 `a.jpg` 可推导出相同的 `a_large.jpg`，仅从 stem 不能还原唯一来源。
2. 查该候选**本身**是否被当作业务图片，而不是只查预想的父图。下面的 `psql` 片段使用单个候选的精确对象键（变量 `object_key`）；只返回当前错题引用数，不输出错题、学生或图片。查询必须在与该桶配套的一致性只读库上运行。用多个桶时不能跨桶合并同名键。

   ```sql
   BEGIN TRANSACTION ISOLATION LEVEL REPEATABLE READ READ ONLY;
   SELECT count(*) AS referencing_mistakes
   FROM mistake_item AS m
   WHERE EXISTS (SELECT 1 FROM jsonb_array_elements(m.source_regions) AS r
                 WHERE r->>'sourceImagePath' = :'object_key')
      OR EXISTS (SELECT 1 FROM jsonb_array_elements(m.content->'images') AS i
                 WHERE i->>'path' = :'object_key');
   ROLLBACK;
   ```

   有引用则保留，**零只表明这两个字段没有命中**。再核对提取源、补图、保留文件、会被读取的历史记录，以及使用同一桶的学生上传、原图登记和其他消费者。历史地址若有不同表示，需按该版本读路径还原为同一个桶和键。读不到任一引用来源、JSON 结构异常或不能排除别名，记为待判定，不当作零引用。
3. 对无已知引用的候选，核实历史生成记录与父对象版本，或用对应历史编码器从已确认的父版本复现并比对内容摘要。缩略图尺寸相似、存在同 stem 原图、或 ETag 看似匹配都不是独立的生成证据。候选本身后来被上传或覆盖时，以当前版本重新判定。
4. 分别统计 `已确认旧缓存且无引用`、`有引用/非缓存`、`待判定` 的对象数及字节；三组加总应与候选清单对账。保留逐键依据、父图和三个现行尺寸（thumbnail/small/medium）的读取基线。不要在工单、Git 或聊天中贴含学生信息的清单。

## 批准后才清理

只申请处理指定环境、桶、键和版本的已确认清单。避免清单生成后新增引用或对象被覆盖：停写或使用能阻断相关写入的维护窗口，重新核对引用和对象版本；无法阻断时不执行。按批准清单处理，不做前缀删除。复查原图和三种缩略图实际可读，记录候选前后数量、消失的键及逻辑字节；开启版本控制时，删除标记不代表磁盘空间已释放，物理释放量单列。缺少证据的对象继续保留。
