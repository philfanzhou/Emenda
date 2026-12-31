# Mistake Learning

Mistake Learning owns the original question, the learner’s answer at the time, the evidence of the error, its analysis and review. 可复用题目内容属于 Question Catalog。

## Language

**Mistake Item**:
某个 Student 在学习中产生并需要追踪的错误记录。
_Avoid_: Question、Upload Record

**Material Origin**:
A student's worksheet upload, exam or submitted homework and the question within that material. The original question ID is separate from both a catalog question ID and a processing job. Re-practice is homework.

**Source Upload**:
Mistake Item 所依据的来源引用（自动提取为 `extract:{jobId}`）。
_Avoid_: Upload Record Ownership、Document File

**Review**:
对 Mistake Item 内容和有效性作出的确认或退回决定。
_Avoid_: Homework Review、Storage Resolution

**Root Cause**:
对 Student 产生该 Mistake Item 原因的领域描述。
_Avoid_: Error Type、Process Log

**Extraction Job**:
调用方提交的一组有序原图经 StructaDoc 版面分析与 AI Tutor 判错后的持久任务。调用方可选择手动开始：原图保存后任务处于 AwaitingStart，调用方明确开始前不进入识别队列。确认或撤回后若已无待审核题，任务归档，学生端隐藏，后台保留任务与现有原图。每道错题只保存一张题图：按区域阅读顺序从原图裁出并拼接，区域只作为来源几何保留，不再逐区域存图。错题按条目读取题图；每次撤回都会为管理端保留当时的题目、题图和操作记录。只有当前 incorrect 且未删除的题目生成正式题图及待审核 Mistake Item。修订发布后旧版本只保留操作回执，不保留旧框和旧题图快照；失败的物理回收由持久任务继续处理。

**Extraction Proposal**:
基于当前版本、原图和人工说明生成的待采纳建议。可以继续说明、微调或丢弃；生成建议不生成正式题图、不创建错题、不改变审核。明确采纳且版本校验通过后才发布正式结果。

**Extraction Supplement**:
绑定原 Extraction Job、原题和原 Mistake Item 的补图请求及接收回执。使用 PendingReview 和可读说明表示待补资料；接受补图不新增错题，也不自动确认审核。

**Worksheet Archive**

An ordered set of stored photos for one student and authenticated caller. The upload has a stable identity and timestamp independent of any extraction job. A job may provide a reviewable result or retained counts. Job cleanup leaves the archive readable. A worksheet has no exam metadata or teacher sharing rule.

**Exam Score**:
An optional overall earned score and maximum, or separately recorded A and B sections. In section mode each overall value is known only when both corresponding section values are known. Zero is a recorded result. Scoring does not grade individual questions or change review state.

**Exam Annotation**:
A shared, editable set of teacher marks on one archived exam page. The current document is independent of the original image, score and analysis. Clearing the last mark retains the page's concurrency token.

**Exam Archive**:
A learner's dated paper, optional score and ordered immutable worksheet pages. Emenda owns the page registry, private originals and display variants. Saving an exam does not start extraction. An explicit analysis binds the paper to an extraction job; the bound job waits in AwaitingStart until the caller starts it. Job cleanup preserves the archive and its originals.

A mistake generated from an archived exam retains its student-scoped source exam ID and extraction job identity. Each exam admits its own analysis even when another exam has identical pages. The exam title and current confirmed mistakes are read from their respective records.

**Exam Analysis Report** (target):

An authored assessment of one archived exam that explains performance, corrections and suggested practice. It is distinct from an extraction summary, a page annotation and a longitudinal learning assessment.

**Exam Report Revision** (target):

An immutable edition of an exam analysis report. Publication identifies the edition and the evidence used for learner-facing reading and printing.

**Learner Activity** (target):
One learner's archived exam attempt as recorded by the private exam record. It reuses the existing Exam Archive identity of the archived paper and is not a record revision, a response position or an analysis. Only evidenced learner work creates a new learner activity.
_Avoid_: Attempt Record、Analysis Run

**Record Revision** (target):
One immutable snapshot of the whole private exam record body. A later revision, re-analysis, review, regrade or correction is a new revision of the same learner activity, never a new attempt.
_Avoid_: Attempt、Version Snapshot

**Question** (target):
One printed exam item bound to one paper section, with its subparts, response positions, reference answer, marking and scoring containers in a private exam record.
_Avoid_: Mistake Item、Catalog Question

**Subpart** (target):
A printed subdivision of one question, identified by its printed path within that question. A subpart owns response positions but is not itself a unit of capture.
_Avoid_: Sub-question、Part

**Response Position** (target):
The unit at which one learner response is captured, bound to evidence and included in scoring membership. A shared mark may cover several response positions without merging them.
_Avoid_: Answer Slot、Blank

**Shared Mark** (target):
One mark awarded across two or more response positions of the same question and counted once for scoring. The positions remain separate. A `sharedMark` with only one response position is a degenerate form allowed by the formatVersion 1 schema and is not a shared mark.
_Avoid_: Group Mark、Combined Mark

**Scoring Group** (target):
A container that reconciles response positions and shared marks of one question under a recorded, direct, reconstructed or estimated score. Membership does not merge positions.
_Avoid_: Score Bucket、Total Group

**Verified External Link** (target):
A service-verified link from a record container to an existing paper, extraction question, mistake candidate, confirmed mistake or catalog identity. A catalog link is optional and never collapses distinct learner activities.
_Avoid_: Catalog Match、Binding

**Marking Question** is the complete question in a particular submitted material, including all its responses. One such question can yield one mistake item. Its identity is distinct from reusable catalog content. Feedback can update the item without initiating a second review.
