# 试卷分析、建议与补图

现行机器契约为 [emenda-extraction-v12](emenda-extraction-v12.json)。以下为受信 BFF 的服务间接口；服务密钥留在后端。BFF 先验证学生及学科权限，过滤返回内容。管理员对应 `/admin/api/extractions`，写请求须有管理员会话及 CSRF。

## 版本与裁图

保留原图、已接受补图和题目/错题稳定 ID。当前判为 `incorrect`、判为 `unknown`（无法判断）或主动收录（`includedByRequest: true`）的题都算错题：识别完成时就有待审核条目和正式裁图（跨页题各部分按阅读顺序），用同样的「确认错题 / 不是错题 / 修改」处理，没有单独的「待判定」类型：AI 拿不准的题也是错题，计入总题数，同时截图并生成待审核条目，由人确认或用「不是错题」删除；漏掉的错题用「补充分析提示」补回，重复同一提示不会再建第二条。结果概览的 `incorrect` 计数只数判为 incorrect 的题，界面上的错题数取 `mistakeCount`，等于错题清单里的题数，包含主动收录的正确题。此规则上线前已完成的上传，无法判断的题要等下一次重建结果（单题调整、补充分析等）才生成裁图和条目；当时因改判为 unknown 而被系统自动驳回的条目，届时重新变为待审核（审核人驳回的不变）；「不是错题」原样重发其他题，不会给它们生成没有裁图的条目。其他正确、撤回、删除项没有正式裁图。主动收录只能用于判为 `correct` 的题：判定和依据保持不变，同样生成待审核条目，按正常流程确认；清单中计一道错题，原作答仍保留「正确」。为 false 时字段省略。当前题目的各部分按阅读顺序返回。

正式发布使旧几何退役：旧版本/裁图 GET 返回 `410 version_retired`。同键重放仍返回当次接受的版本号，但已过期时 `superseded=true`，题目为空/null；再读取当前任务。版本列表只留操作者、原因、模型、请求键和时间。禁止恢复旧版本几何。

局部裁图问题通过单题调整提交提示。整卷题数没有固定上限；保留图片数、尺寸、每题区域与字节预算。

## 自然语言建议

`POST /api/intake/extractions/{id}/proposals`：

```json
{
  "requestKey": "11111111-1111-4111-8111-111111111111",
  "expectedVersion": 4,
  "instruction": "本题的解答延续到第二张原图上方，请补全；其他题不动。",
  "scope": "questions",
  "questionIds": ["22222222-2222-4222-8222-222222222222"],
  "sourceIds": [],
  "regions": [],
  "previousProposalId": null
}
```

UUID 和版本必须换成当前读出的真实值，不可用示例写业务数据。`questions` 只替换指定题；`regions` 在指定原图查漏题，可用于零错题任务；`all` 才允许整卷重新分组，必须由用户明确选择。空 `sourceIds` 表示可用原图，最多 30 张；超过时先明确选择相关页面。多页在同一次模型请求中处理，并包含当前分组及稳定题 ID。模型不分配新 ID，服务端为新候选分配 ID。

生成只创建持久候选，不写正式裁图、不创建错题、不修改审核。`GET .../{id}/proposals` 列出未处理建议，`GET .../{id}/proposals/{proposalId}` 读候选或终态回执。`Generating` 进行中重发原请求不会重复推理；租约过期后同键可有限重试。新一轮使用新请求键和 `previousProposalId`，继承同范围的未处理候选。不同题目的候选可并存；正式版本变化后都失效。

`POST .../{id}/proposals/{proposalId}/adopt`：`{requestKey,expectedVersion}`。服务端读取已存储的候选结果。局部采纳由服务端合成全集，保持其他题和审核不变。返回接受版本回执；只有这一步生成正式裁图及错题，仍不代表教师确认。`POST .../discard` 丢弃并清空候选几何；重复丢弃幂等。过期、外部任务/题/原图、越范围 ID 和同键变载荷被拒绝。

## 单题调整（直接生效）

`POST .../{id}/questions/{questionId}/adjust`：`{requestKey,expectedVersion,itemId,instruction}`。对应门户「调整」：针对一道**待审核**错题，用一句话说明怎么改；AI 读取该任务全部原图，结果校验通过后直接发布，不经过建议/采纳。`instruction` 去除首尾空白后 1–2000 字。BFF 先校验学生及该题学科权限；调整不能改变学科，因此不会越出已授权范围。

成功返回 `200`，`data`  为 `{id,studentId,version,question}`。题目 ID、错题 ID 和年级不变，仍为 `PendingReview`；版本号加一。被替换且不再有引用的裁图进入回收队列；其他题、原图和共享图片不动。同键同载荷重放返回原回执，不重新推理、不重复写入，也不会冲掉之后的确认；同键不同载荷 `409 request_payload_conflict`。

推理前、发布时（与确认审核同一把任务锁、同一事务）都检查：目标题仍被收录，绑定的错题仍属于该学生、该任务、该题和学科，且仍为 `PendingReview`。确认审核不推进版本号，因此 AI 运行期间被确认、删除或换绑时返回 `409`，不发布调整；为此生成的新裁图立即回收。原图超过 30 张（补图累积）时，先发送该题所在原图，其余按顺序补足 30 张。

先校验 AI 的完整结果，任何一条不满足就整体拒绝，什么都不发布：

| 状态 | `errorCode` | 情况 |
|---|---|---|
| 422 | `adjustment_out_of_scope` | 结果不是恰好一道题、ID 不是所选题（涉及其他题、拆题、合并或新增/删除记录）；改了学科；改了判定；内容与另一题完全相同（合并） |
| 422 | `clarification_required` | 调整后全部区域合计覆盖另一题某个区域的面积，比调整前多出该区域面积的 20% 以上（多个小区域合并计算；原有重叠不计入），视为裁进了别的题，请用户说明 |
| 409 | `version_conflict` / `review_conflict` / `item_binding_conflict` | 版本过期；目标不是待审核错题；`itemId` 不匹配或错题已删除、换绑 |
| 404 | `not_found` | 任务不属于调用方，或题目不在当前版本 |
| 502 | `invalid_analysis_response` | 模型输出无效 |

## Withdraw a pending mistake or cancel requested collection

Use `POST .../{id}/questions/{questionId}/remove-mistake` with `{expectedVersion,itemId,expectedReviewStatus:1}` for both **不是错题** and **取消收录**. The BFF authorizes the student and subject. Under the confirmation lock Emenda checks the upload, question, bound item, version and live pending status.

Withdrawal deletes the pending item, its exclusive crops and unreferenced supplements. The recognized question, its ID, original judgment and source pages stay in the upload. A withdrawn mistake drops out of the detail cards. A cancelled correct answer returns to an ordinary recognized correct answer. A later hint can collect either again with a fresh item and crops.

Each group's `summary.total` counts distinct recognized questions. `summary.mistakeCount` counts the current cards, including unknown judgments and correct answers collected on request. The legacy `incorrect` field counts active incorrect judgments. For six questions with two cards, withdrawal gives 6/1 and restoration gives 6/2. Confirmation preserves both counts.

The success receipt is `{jobId,studentId,questionId,itemId,version,cleanupComplete:true}`. A confirmation committed first causes withdrawal to return `409 review_conflict`; withdrawal first causes stale confirmation to return `409 version_conflict`. Retries with the original version and item replay the original withdrawal and do not touch a later collection. Retry an identical request after `503 cleanup_pending`.

## 补充分析提示（整份重新分析）

The portal queues a single pending question through `POST .../{id}/questions/{questionId}/adjustment-requests`. The payload contains the request key, inspected version, item ID and instruction. HTTP 202 acknowledges durable admission with the job, student, question, item, request key and status. The same upload's `reanalysisStatus` tracks both kinds of correction. `reanalysisScope` identifies `question` or `upload`. Upgrade all Emenda writers to v12 before enabling queued question adjustments in the portal. Its questions are locked against confirmation, removal and further corrections until the worker reaches a terminal state. Other uploads remain independent.

The portal submits `POST .../{id}/reanalysis-requests` with the same validated instruction, expected version, authorized subjects and request key as the synchronous operation below. HTTP 202 returns `{success:true,data:{jobId,studentId,requestKey,status}}` once the command is persisted. Only one reanalysis can be active per upload. The original upload remains readable and its `reanalysisStatus` tracks Queued, Running, Succeeded or Failed. A failed attempt preserves the previous revision. Retrying an initial failed extraction still uses `POST .../{id}/retry` with just a request key.

`POST .../{id}/reanalyze`：`{requestKey,expectedVersion,instruction,allowedSubjects}`。对应门户「补充分析提示」：用户用一句话补充说明，例如「第二页是第一页的续答」「第 15 题也是错题」「刚才误点了，第 15 题实际是错题」「第 6 题做对了，我也想收录」。AI 读取该任务全部原图和当前识别结果，结果校验通过后直接发布到同一任务，不经过建议/采纳。`instruction` 去除首尾空白后 1–2000 字。`allowedSubjects` 是 BFF 校验后该操作者可以修改的学科（1–9，至少一个，顺序和重复不影响）。任务可以没有错题。

只改提示涉及的内容：

- AI 返回带原 ID 的题，视为修改这道题，题目 ID 和错题 ID 不变。之前判为正确或未知的题被改判为错题时，就在原题上创建待审核错题，不另建新题。
- AI 返回不带 ID 的题，视为新题：服务端分配新 ID，按它在原图上的起始位置插入阅读顺序；判为 incorrect、unknown 或主动收录时创建一道待审核条目。
- 「做对了也收录」：AI 给判为正确的题标记 `includedByRequest`，判定和依据不变，生成裁图和待审核条目。该题之前被改判为正确、条目被自动驳回过的，沿用原条目；审核人驳回过的不改。之后的结果即使没有再带这个标记，只要仍判为正确，就保持收录。给 incorrect 或 unknown 题的标记被忽略（它们本来就会收录）。
- AI 没有返回的题保持原样，不会因此被撤回。
- 已审核（确认或审核人驳回）的题、错题已被删除的题、不在 `allowedSubjects` 内的题只作为上下文发给 AI；AI 对它们的改动一律忽略。
- A hint restoring a withdrawn mistake targets the recognized question by its existing ID. Restoration produces fresh crops and a pending item while keeping the total stable.

没有任何变化时返回 `200`，版本号不变；有变化时版本号加一。`data` 为 `{jobId,studentId,requestKey,version}`；BFF 校验回执后重新读取同一任务。同键同载荷重放返回原回执（包括无变化的回执），不重新推理，也不会重复创建错题或裁图；同键不同载荷 `409 request_payload_conflict`。

推理在任务锁之外进行。发布时重新检查版本号，并与确认审核在同一把任务锁、同一事务内检查：每道将被修改的待审核错题仍属于该学生、该任务、该题，且仍为 `PendingReview`。AI 运行期间，要修改的错题被确认时返回 `409 review_conflict`，已确认的错题不受影响；期间有删除或其他修改时返回 `409 version_conflict`。为此生成的新裁图立即回收。原图超过 30 张（补图累积）时返回 `413 analysis_request_too_large`。

先校验 AI 的完整结果，任何一条不满足就整体拒绝，当前结果保持不变：

| 状态 | `errorCode` | 情况 |
|---|---|---|
| 400 | `invalid_request` | 缺字段、提示为空或超过 2000 字、`allowedSubjects` 为空或含 1–9 以外的值 |
| 422 | `reanalysis_out_of_scope` | 待审核条目会因此不再收录（撤回请用「不是错题」）；修改后或新增的题不在 `allowedSubjects` 内 |
| 422 | `clarification_required` | 新题覆盖某道现有题某个区域超过该区域面积的 20%（可能是同一道题被重复识别）；修改后的题新覆盖另一题区域超过 20%（规则同单题调整）；两道题内容完全相同 |
| 409 | `version_conflict` / `review_conflict` / `request_payload_conflict` / `processing_in_progress` | 版本过期或推理期间任务变化；任务正在识别中；要修改的错题已被确认；同键不同载荷 |
| 404 | `not_found` | 任务不属于调用方 |
| 413 | `analysis_request_too_large` | 原图超过 30 张 |
| 502 | `invalid_analysis_response` | 模型输出无效（未知或重复的题目 ID、无效区域等） |
| 503 | `extraction_disabled` | 识别功能未开启 |

## 原题补图

`POST .../{id}/questions/{questionId}/supplements`：`{requestKey,expectedVersion,itemId,note}`。只针对当前有效错题，将原条目置为 `PendingReview`，显示可读待补说明，发布新的内容版本。不会使用 `Rejected` 或创建新条目。

`POST .../{id}/questions/{questionId}/supplements/{supplementId}/images` 使用 multipart：`requestKey`、`expectedVersion`、`itemId` 和重复 `images`/`images[]` 文件。每次最多 30 张，JPEG/PNG、每张 15 MiB，遵循初次上传的像素与总字节限制。绑定原任务、原题及原错题；原始字节相同则复用，新增原图追加到任务来源。

上传中断后，用原请求键及完全相同的顺序/字节重发，恢复未完成对象，不新建题。接受后保留同一错题、清除待补提示并继续待审核；通过补充分析提示或 AI 建议更新分组。`GET .../supplements/{supplementId}` 可读补图请求/接受回执。不同操作者的准入由 BFF 校验真实学生/学科权限，不能因为客户端持有 ID 就放行。

## 运维迁移

schema v20 不可逆：清空旧版本几何、成功模型/版面检查点及日志旧框；保留原图、当前错题、练习及必要审核元数据。裁图写入前登记，未发布和退役对象经持久队列回收，失败退避后重试。S3 内容版本逐一删除；零字节删除标记不等于未回收图片内容。当前共享引用及独立练习有对象级并发保护。

`Emenda:Extraction:CleanupLegacyObjects=false` 默认不删除存量对象，但**不阻止数据库几何迁移**。测试/生产部署前须审查目标数据清单并取得相应授权；不能只打开开关当作验收。盘点和边界见 [存量裁图盘点](../operations/extraction-crop-inventory.md)。
