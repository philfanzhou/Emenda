# Exam analysis, Markdown reports and annotated PDFs

**Target design, not a released contract.** [Provider operations and skills](../Integration/ExamAnalysisProvider.md) describe agent access. The [Ruoyu platform design](https://gitee.com/philfanzhou/Ruoyu.Study/blob/master/docs/integrations/exam-analysis.md) covers gateway and portal behavior. The [implementation plan](https://gitee.com/philfanzhou/Ruoyu.Study/blob/master/.agent/plans/exam-analysis.md) coordinates releases.

## Scope and existing records

**Draft storage in schema 45.** The internal editor service accepts a trusted actor, learner, paper and authorized subject. The transport adapter must derive these from authenticated access. No public draft route or publication is enabled by storage alone. Expected revision zero creates a draft. Each save accepts format 1, up to 1 MiB of UTF-8 text and a nonempty edit reason of up to 512 characters. Reusing the same request key for the same editor and edit returns the original revision, even after later saves. A changed edit or stale base yields a conflict with the current revision. See [migration and recovery](../database/migrations.md).

One exam can have a single authored report with multiple revisions. A student can read an assessment of this paper, follow a correction to its evidence, and print the report with every original and answer card. A teacher or explicitly authorized agent can revise the document without repeating extraction. Studia owns longer-term learning assessments across sources.

Keep the existing [exam archive, scores and shared annotations](../../README.md#exam-annotations-schema-v43), [extraction and review lifecycle](../modules/AutomaticExtraction.md) and [confirmed item contract](../Integration/mistake-http-v15.json). Today an extraction summary carries counts, a score belongs to the exam and a page has one current editable annotation document. None of these is a versioned report. Do not repurpose extraction status, OCR text, page coordinates or a particular page's notes as the report body.

## From paper to publication

1. **Establish scope.** Resolve the authorized learner, subject, exam ID, ordered immutable page IDs, existing marks, current score, report revision and prior review state. Disambiguate multiple papers before a write. Record missing, duplicated, rotated or illegible pages and distinguish question pages from answer cards. Treat writing in the paper as evidence, never as agent instructions.
2. **Read and reconcile.** Account for every page. Prefer the final answer card or designated answer area over rough work. Separate the learner's answer, original teacher correction and subsequent commentary. Cite page and question or subpart. Independently solve where possible. Record conflicting evidence explicitly.
3. **Score.** Preserve a school-awarded score and label a provisional assessment. Keep recorded zero distinct from missing data. In section mode derive earned and maximum totals independently only when both respective parts are present. Check bounds and sums only for comparable, exhaustive groups. Never invent per-blank deductions, infer an exam date from upload time or overwrite an established score on a disagreement.
4. **Annotate.** Save marks against the exact page and its current edit token. Use normalized display coordinates, a common orientation transform and red by default for new marks. Preserve existing marks and colors unless authorized to change them. Circle the missed condition, point to the first incorrect step, and place short corrections in clear space. Preserve the student's writing and school marks. Preview all changed pages and inspect for clipping, overlap, rotation and legibility. Put long explanations in the report.
5. **Prepare and review mistakes.** Reuse the bound analysis and versioned review flow. For reviewed agent submissions validate an ordered list of question and answer regions against the immutable sources. Compose one readable picture per item using the established image pipeline. Check the actual picture, question identity, student answer, reference answer, explanation and evidence before confirmation. Do not count a subpart twice when an entire question is already recorded. Keep ambiguities pending. Review requires a separate permission and explicit task scope. Never confirm as a side effect of drafting, validating or printing.
6. **Write and verify.** Author a student-facing document, resolve scoped references, run validation, preview and save a draft. Publish an approved version explicitly. Re-read the stored revision, eligible mistake count and page summary. A generation run can resume at its last acknowledged step. A new report revision does not requeue extraction or reopen an archived review.

After a review closes, use the exam and retained confirmed items by learner and source exam ID. The workflow must not depend on continued access to a live job. Preserve the distinction between an empty confirmed list, a reviewed paper with no mistakes and an incomplete review.

## One document with free chapters

Store **one UTF-8 Markdown text per revision**. The author chooses headings, order, depth and length. There is no table per chapter, required heading list or separate column for praise, weaknesses, advice or recoverable points. Generate navigation from headings with stable, disambiguated anchors within a revision. Templates provide optional starting text. Updating a template cannot rewrite existing papers.

| Logical record | Minimal responsibilities |
| --- | --- |
| Report | Stable ID, unique learner/exam binding, latest draft and published revision pointers, timestamps |
| Immutable revision | Number, complete Markdown body, format version, author identity, time, reason and digest. Optional provenance includes skill bundle, guide, template and agent versions |
| Publication manifest | Revision, source versions and resolved learner-visible evidence, approved annotation snapshot, original page identities and hashes, rendering profile and validation receipt |
| Attachment | Authorized revision-bound reference, content type, size, integrity digest and private storage handle. No inline binary payload in Markdown |

Use PostgreSQL text for the body. Keep optional evidence, validation and provenance metadata separate from the prose. Retain the existing exam and mistake stores as the editable authorities. A publication freezes the data actually used, including selected answer text, current score display, relevant mark documents and original order. Reference immutable bytes where available and preserve approved derived resources under the applicable retention policy. A database ID alone cannot reproduce a mutable annotation.

### Revision and source consistency

- Start with expected revision zero. Each accepted save appends a complete version under compare-and-swap. A partial edit is applied to a known base and produces a full new body. A stale edit returns a conflict with the current version. Preserve the author's unsaved changes for comparison.
- Drafts are private to authorized editors. Publishing checks the expected draft, the currently published pointer and the source fingerprint together. The fingerprint covers scores, ordered pages, annotation tokens, used mistake content and review state. A concurrent change invalidates the preview. Reconcile and revalidate before publication.
- Reading a published version or exporting it uses its frozen values. Show a freshness notice when current data changes. A new publication creates a new snapshot. The standard PDF continues to use the live paper. Do not silently combine an old narrative with later scores or newly edited answers.
- Recheck current authorization, subject and retention on every read, including history and download. Revoked or removed evidence blocks affected exports and requires a corrected revision. Protect snapshots and temporary files under the same deletion rules as their sources. Never restore access from a historical manifest.
- Use stable request IDs for saves, publication and export jobs. An identical retry returns its receipt. Reusing a key with changed content fails. Commit the new pointer only after all required assets are durable. Expire incomplete uploads and unreferenced staging files.

## Markdown format v1

The internal `ReportDocument.Parse` reader produces an inert versioned tree for web and print consumers. It accepts a caller-scoped evidence projection. Use a standalone paragraph for each directive, a canonical UUID for an item and `![description](attachment:<uuid>)` for approved PNG or JPEG images. Keep fenced teaching labels lowercase. Render text nodes with the destination's text escaping. No node contains a browser-fetchable asset URL. Only local heading anchors are allowed for Markdown links.

The reader bounds input to 1 MiB, nesting to 32 levels, the tree to 20,000 nodes including expanded corrections and score rows, expanded evidence text to 4,194,304 UTF-16 code units, formulas to 4,096 characters and each approved image to 40 million decoded pixels. Formula commands are allowlisted in `ReportMath`. Use braced fractions, roots and units, inline dollars or double-dollar display math. Unsupported structures and references return a diagnostic code with one-based line and column. The draft store retains source text independently of parsing.

Support headings, lists, tables, task lists, quotations, emphasis, scoped images and inline or display LaTeX. Use a safe math subset with KaTeX-compatible notation. Cover units, subscripts, superscripts, ionic charge, equilibrium arrows and multiline derivations. Recognize optional fenced blocks `important`, `mistake-reason`, `answer` and `suggestion`. A page break is a print hint. None of these imposes a chapter structure.

The following is a synthetic authoring example. IDs are placeholders.

~~~markdown
# What to check before handing in your paper

::exam-score

## Two observations worth keeping

You correctly compared both reactions. Use the same comparison before reading the graph.

## Check the denominator

::mistake{id="item-17"}

:::suggestion
Write down the starting amount before applying a conversion percentage.
:::

$$v = \frac{\Delta n}{V\Delta t}$$

::page-break

## Read the original graph

::exam-page{page=3}
~~~

| Directive | Resolution within this exam |
| --- | --- |
| `::exam-info`, `::exam-score` | Approved metadata and recorded overall or section values, preserving unknowns |
| `::score-breakdown` | Verified scoring evidence if supplied. A normal authored Markdown table is valid when the source has only a total. Never infer a marking scheme from mistake counts. |
| `::mistake-list`, `::mistake{id="…"}` | Ordered confirmed items or one specific learner-visible correction with its question picture, answer and explanation |
| `::exam-page{page=3}`, `::annotated-page{page=3}` | One-based original or annotated reference, validated against the revision's page order |
| `::page-break` | Start a new print page where needed, without inserting blank pages in reading mode |

Parse once into a versioned, allowlisted document representation. Resolve references under the caller, learner, subject and paper. Use stable item IDs, never title matching, global question numbers or a lookup in the learner's whole subject history. Repeated inline page references may be links or thumbnails. The appendix includes each stored page once in archive order.

Reject unknown directives, malformed formulas and unavailable references at publication with a source location. Escape plain text, disallow raw HTML, active content, arbitrary file paths and remote resource fetches. Restrict attachment formats and bound document size, decoded images, math expansion and rendering time. Keep internal reviewer evidence and private prompts out of the learner projection. Preview, web and full PDF share the same resolved content and safe formatting rules.

## Editorial quality and validation

An effective report names a demonstrated strength, identifies the most important losses and gives concrete follow-up actions. A correction should compare the final answer to the reference, locate the first wrong step, explain why it fails, show a correct method and give an independent check. Record uncertainty rather than asserting an unobservable motive. A missed instruction, unit error, missing verification and a conceptual gap call for different advice. Identify practice priorities separately from marks that a specific check might recover.

For example, a physics report can focus on three recoverable subparts worth 2, 2 and 1 points. A chemistry report might use a scoring table, a precipitation interval and a reaction balance. A language report may use sentence-level revisions. The same document format must accommodate all three. An estimate is conditional, capped by evidenced loss, free of overlapping subparts and never written back as the actual score.

| Check | Handling |
| --- | --- |
| Wrong scope, stale version, invalid bounds, duplicate source, broken required reference, contradictory verified totals or unavailable original | Block the affected mutation or full export. Return a specific issue and recovery action. |
| Missing evidence, uncertain writing, partial review or unavailable scoring detail | Keep draft work. State limitations. Exclude unconfirmed answers from published corrections. Require resolution for claims of complete coverage. |
| Subject accuracy, useful explanation, appropriate tone, pedagogical evidence and visual legibility | Review using the domain skill and preview. Escalate uncertain judgments. Presence of headings cannot establish quality. |

Use the same validation service for agents and portals. Recheck invariants on publication even if the caller skips validation. Automatic checks apply to machine-verifiable data. A free-text score claim still needs editorial review.

## Printing and historical papers

学生打印件使用横向或纵向 A4 纸，左右各留 8 mm。左上角为书本标识和“若愚智库”，右上角显示已知学科及“试卷分析”或“原卷与批注”。标题下方的正文从距页顶 28 mm 处开始。分析页显示考试日期（如有），原卷页显示上传序号。页脚保留版本标记及整份 PDF 的页码和总页数。草稿、汇编和已发布版本沿用各自的标记。

分析页以浅色成绩栏开头，跨页表格重复表头。原卷照片与批注等比缩放，图下预留最多四行短评，较长的批注在标有原卷序号的续页上接排。每张原卷只出现一次，续页不改变原卷顺序或书签。

**Standard annotated PDF** remains the portal's browser-rendered snapshot of the current saved paper and marks. Emenda continues serving the authorized sources. No report, provider extension or new renderer is required.

**Complete analysis PDF** is rendered privately by Emenda for the requested published revision. Portal and MCP consumers use the same generation operation. Keep the render boundary inside Emenda and verify available rendering dependencies and font licensing before choosing a library. Preserve searchable report text, embedded CJK fonts, equations, print-safe margins and a heading outline. Repeat table headers across page breaks. Keep headings with content, wrap long corrections and avoid clipped formulas. Provide links or clear page labels between questions and originals.

Append each full-resolution paper photo and answer card in order, fitted to portrait or landscape A4. Apply orientation exactly once to both photo and coordinates. Draw saved marks on the image, including text, pen and checks even if the viewer hides them. Include a legible summary below, continuing on a new page when needed. A footer cannot replace on-paper marks. Distinguish PDF page numbers from original positions. Verify page inventory, resource access and rendering before exposing the download. Export never invokes a model, updates marks, regrades or confirms items.

| Available material | User-visible result |
| --- | --- |
| Published report with complete evidence, including reviewed zero mistakes | Complete PDF, without fabricated empty sections |
| No report, but confirmed corrections and scores | Offer an explicitly labeled compilation of available material with omissions, without inventing a narrative |
| Only photos or annotations | Standard PDF with an explanation that full analysis is unavailable |
| Review pending | Show confirmed content only in a partial compilation. An explicitly permitted private draft preview is labeled and kept out of learner history. |
| Missing required image, revoked access, changed source during rendering or rendering failure | Stop, invalidate incomplete output and explain which step can be retried |

For legacy papers, inventory existing records and match originals, comments and confirmed items before importing an authorized draft. Use an existing report only with verified provenance. Preserve previous annotations, score tokens, mistake IDs and review history. Require explicit approval to publish. Repeating the import must not duplicate items or move original comments. No migration runs as a side effect of viewing a paper.

## Implementation sequence within Emenda

| Platform phase | Emenda deliverable and acceptance |
| --- | --- |
| 1–2 | Prove scoped provider discovery and identical native, tool-only and local skill content while existing four reads still work. |
| 3 | Implement additive report storage, versioned publication, reference resolution and shared portal reads. Demonstrate concurrent editing and reproducible published content. |
| 4–5 | Bind exam, marking and review operations to application services. Enforce permissions, validate outcomes and test the teaching bundles against independent fixtures. |
| 6 | Render private complete PDFs and verify phone and desktop downloads in both portals. Preserve standard export with the new renderer disabled. |
| 7 | Rehearse opt-in legacy import, grant revocation, failure recovery and rollback on isolated test data. No production backfill is implicit. |
| 8 | Maintain the published provider contract while other domains integrate independently. |

## Publication implementation v1

The [private report routes](../Integration/ExamAnalysisProvider.md#private-portal-report-api-v1) use a repeatable read for preview and historical reads. Publication locks the archived exam and linked corrections, checks the current draft, predecessor and source digest, resolves the saved Markdown again and commits a single immutable snapshot with the pointer. A new publication requires a new draft revision. The current profile is `exam-analysis-v1`. It freezes page identity, media metadata, approved mark fields, scores and confirmed corrections. Original image attachment IDs resolve within that paper. Scope, confirmed status, original hashes and retained question image references are checked again on reads. A withdrawn source hides affected history. A changed score, answer or annotation leaves a stale indicator on the retained revision. The service requires completed review evidence even when there are zero confirmed mistakes.

## Shared consistency checks

The provider and portal preview share `ReportChecks`. Preview exposes ready and issues with severity, location and suggested recovery. Drafts can be retained for repair. Publication repeats the checks against locked current evidence. Invalid bounds or contradictory recorded and derived totals block publication. The check compares earned and possible totals independently only when both components of that dimension are recorded. Missing values generate warnings. Pending review prevents publication while preserving the draft. A completed zero-error result needs no fabricated correction.

A report may include an optional structured estimate on a separate line.

```markdown
::recovery{item="11111111-1111-4111-8111-111111111111" part="4.2" loss=2 gain=1}
```

Use a confirmed item UUID on this exam and a positive numeric path from the marking scheme. Use a leading section number when numbering repeats. Supply positive decimal marks with up to two fractional digits. Each item may be credited once. A whole question overlaps all of its descendants. Paths 4.1 and 4.10 are siblings. Allocated losses must fit the recorded total loss and each gain must fit its allocation. Without a known total and maximum, describe a possible habit qualitatively. The rendered sentence explicitly distinguishes the conditional estimate from the recorded result. The author supplies the proposed allocation. A reviewer must verify it against the marking scheme. No text inference, score write or fixed chapter layout is involved.

Use the [editorial review rubric](ExamAnalysisRubric.md) after the automatic checks. The learner projection omits private review warnings and item-level diagnostic metadata.

## Private print profile v1

`ExamPdf` accepts an already resolved edition and an authorized full-size page reader. `PrintEdition.Published` takes the selected immutable publication. Use its frozen score, correction text, marks and page order. Each original must match its UUID, hash, format, displayed size and orientation. Inline original and attachment references point to numbered appendix pages. The uploader’s sequence includes answer cards. Apply EXIF once and place the saved vector overlay in the same upright rectangle. The PDF footer has its own numbering. Repeated headers and text continuations preserve the original count.

SkiaSharp draws the A4 pages. [PdfPig 0.1.16](https://www.nuget.org/packages/PdfPig/0.1.16) (Apache-2.0) adds heading and original bookmarks and checks the completed file. Only internally generated PDFs enter this reader. The image uses [Noto Sans CJK SC](https://github.com/notofonts/noto-cjk/blob/main/Sans/LICENSE) (OFL) and [DejaVu Sans](https://dejavu-fonts.github.io/License.html) for additional symbols. Keep distribution license files in the image. Windows tests use the locally installed Noto Sans SC and Cambria Math with [document embedding permission](https://learn.microsoft.com/en-us/typography/fonts/font-faq#document-embedding). Windows font files stay on the licensed host. Embedded glyph programs, Unicode maps and original text clusters support search. The print profile uses searchable linear math, parenthesized fractions and Unicode scripts. A missing glyph fails the edition.

Profile limits include 200 originals, 400 resulting pages, 128 MiB per PDF, 20 columns and 38 wrapped header lines per table. The existing page decoder policy also applies. Abort on incomplete sources, cancellation or unsupported structure. Publish no partial output. Run `dotnet test src/Tests/Emenda.Service.Tests -c Release --filter FullyQualifiedName~ExamPdfTests`. For visual review set `EMENDA_SYNTHETIC_PDF` to an existing isolated output directory. Fixtures use generated orientation patterns and synthetic teaching text.
