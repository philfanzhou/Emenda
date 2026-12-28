# Emenda exam analysis provider

**Proposed integration surface.** No new operation below is enabled by this document. See [current MCP access](MCP.md), [domain behavior and publication rules](../design/ExamAnalysis.md) and the [Ruoyu gateway contract](https://gitee.com/philfanzhou/Ruoyu.Study/blob/master/docs/integrations/exam-analysis.md).

## Integration boundary

In Ruoyu gateway mode the User Portal is the public server. Emenda serves its private provider through the existing internal transport. Preserve standalone operation and the four existing read tools. Do not grant new actions to standalone keys or previously paired devices. Portal HTTP routes and MCP tools must use the same application services. Neither path requires an agent to access a database, object key or service credential.

The provider advertises versioned schemas, required permissions, side effects, limits and skill compatibility. The gateway registers the provider, admits contracts and prefixes new names with `emenda_`. For example, `get_exam` becomes `emenda_get_exam`. Route by exact operation. Scope every request, cursor, artifact, draft and receipt to authenticated caller and learner. Verify the current paper, subject, actor and purpose before processing. A read assertion cannot authorize a grade, mark, draft, review or publication. Bind writes to a trusted actor and record delegation separately from any teacher identity. The model cannot choose a reviewer identity.

## Operation families

The names below are proposed local names. Final machine-readable contracts require their own version and compatibility tests. Permission labels describe independent capabilities. Each operation also checks its underlying resource access.

| Capability | Proposed operations | Minimum input and observable result |
| --- | --- | --- |
| Exam read | `list_exams`, `get_exam`, `get_exam_page`, `get_exam_annotations` | Scoped paginated discovery, then exam ID and one-based position where applicable. Return authorized metadata, original or saved document, score and edit tokens. |
| Analysis context | `get_exam_analysis_context` | Exam ID. Return page inventory, current source fingerprint, applicable skill/guide versions, permitted actions, report revision, existing analysis state and outstanding checks. Hide fields outside the caller's grants. |
| Score write | `save_exam_score` | Exam ID, score token and overall or A/B values. Return authoritative totals, provenance and new token. |
| Annotation read and write | `preview_exam_annotations`, `save_exam_annotations` | Preview authorized saved marks or an editor's candidate on the original. Saving needs write permission, position, base edit token and complete validated document. Return new token. |
| Candidate submission | `submit_exam_mistakes` | Bound analysis, expected version, source IDs, ordered normalized regions, question identity, evidence and content. Use the extraction lifecycle to create attributable pending items and retained pictures. Never insert storage paths from a caller. |
| Scoped inspection | `list_exam_mistakes` | Exam ID and cursor. Return confirmed items by default. Pending records and candidate images require a separate review scope. Check source exam ID on all pages. |
| Review | `review_exam_mistake`, `confirm_exam_mistakes` | Exact expected version and question/item pairs. Require explicit review authority. Reject stale pairs. Return per-item receipts and final status, including closure after the last decision. |
| Report read | `get_exam_report` | Exam ID and optional revision. Return authorized Markdown, resolved resource references, provenance allowed for the audience and publication state. Draft access is separate. |
| Draft write | `save_exam_report`, `update_exam_report` | Body or completed upload, expected base revision, format version and change reason. Return revision, digest and validation findings. |
| Validate and publish | `validate_exam_analysis`, `publish_exam_report` | Validate the candidate and source fingerprint. Publication separately requires publish permission and the expected revision. Return the published revision or actionable conflicts. |
| Export | `export_exam_pdf`, `get_exam_export`, `cancel_exam_export` | Complete report revision or explicitly selected compilation. Return a scoped operation ID, status, progress, expiry and an authorized artifact handle. The standard browser download stays independent. |

An agent may submit and review only with both capabilities and the requested review scope. Check all candidate mappings and image readiness before a batch. Apply the established [version-bound decisions](../modules/AutomaticExtraction.md#pre-merge-isolation-and-version-bound-review) and return any completed subset. On interruption, re-read receipts before resuming. Do not silently recreate an archived task or repeat decisions after a concurrent change. A report write never authorizes a review.

### Transport and retries

- Keep the gateway's current 64 KiB request ceiling, including the protocol envelope. For larger Markdown, annotation or candidate submissions, negotiate an upload session bound to operation, learner, exam, actor, expected version, size, expiry and whole-body digest. Send numbered bounded parts with per-part digests. Identical parts replay safely. Reject conflicting, missing or oversized parts. A final commit verifies the complete body and authorization again before any business write. Discard expired staging data.
- Use authorized page and image reads for evidence. Return large reports and PDFs via bounded private resource reads or authenticated downloads through Ruoyu. Do not put PDFs into tool arguments, publish bucket URLs or expose provider credentials. Cancel or expire unused exports. Authorize again before serving bytes.
- Every mutation accepts a request ID. Bind the receipt to operation, actor, scope and payload digest. Return the same outcome on replay, reject changed payloads and distinguish version conflicts from temporary failures. Never retry an unknown write under a new ID without checking its result.
- Return stable issue codes, severity, affected page or item, expected/current revision when permitted and a safe recovery action. For example, `page_missing` asks for a source check, `edit_conflict` for a refreshed base, and `review_incomplete` for pending decisions. Do not include private prompt or credential data.

## Teaching skills

Maintain the authoritative packages in Emenda. Publish a versioned manifest for each reviewed `SKILL.md` with its allowed files, digests, minimum compatible contract and capabilities. The gateway handles native [Skills over MCP](https://modelcontextprotocol.io/extensions/skills/overview), ordinary tool fallback and local package access from the same release. No live learner material belongs in these bundles.

| Package | Instruction set and references |
| --- | --- |
| `emenda-exam-analysis` | Main workflow, scope selection, task recovery, sample reports, optional chapter templates, validation checklist and final read-back |
| `emenda-exam-grading` | Final answer versus rough work, official versus provisional scoring, partial credit, A/B totals and unresolved evidence |
| `emenda-exam-annotation` | Red marks, normalized positions, page orientation, protected writing areas and visual review |
| `emenda-mistake-analysis` | Student answer, first wrong step, reason, reference solution, prevention and an independent check |
| `emenda-mistake-review` | Source alignment, joined crops, duplicates, ambiguity, version-bound confirmation and post-review checks |

Load supporting guides on demand. Physics checks units, diagrams, circuit states and reverse substitution. Chemistry checks ionic state, charge and atom balance, table headings and denominators. Mathematics checks domain, cases and verification. English checks textual evidence, phrasing and revision alternatives. Keep estimation guidance and example layouts editable independently of the storage schema.

The main skill guides the agent through context, paper inspection, grading, annotation, review, report preparation, validation, authorized publication and read-back. Record completed work and outstanding issues. Respect requested scope. A preview-only task stops before publication. If a capability is missing, report the omitted operation and preserve already authorized work. Cross-domain workflows belong to Ruoyu.Study.

## Provider verification

Replay de-identified papers under native skills, tool-only and local package clients. Compare evidence coverage, total and section reconciliation, question identity, crop readability, grading uncertainties, usable corrections and final receipts rather than literal prose. Include a caller that skips the skill and submits invalid input. Domain validation must still reject it. Test spoofed actor fields, expired uploads, conflicting retries, subject changes, lost responses, withdrawn items and cross-learner resource access. Verify that a student cannot retrieve a teacher preview or a stale artifact after revocation.

## Private portal report API v1

These routes use product caller authentication and a fresh portal student assertion per request. Configure `Emenda:ExamReports:ReaderCaller` for the learner BFF, `EditorCaller` for the staff BFF and `EvidenceCaller` for the single archive owner whose confirmed items are shared with these two trusted adapters. Use distinct reader and editor credentials. Both adapters must check current portal permissions before signing. Missing role or archive configuration denies that operation. Keep this mapping stable for the lifetime of the archive.

Use `/api/exam-reports/{student:guid}/{exam:guid}/{subject:int}` and the suffix below. Sign the exact path without query parameters and purpose `exam-report:<UPPERCASE_METHOD>:<actor>`. Send the identical actor in `X-Emenda-Report-Actor`. The teacher identity is a canonical lowercase GUID derived from the authenticated session. The learner value is `family`. The adapter returns `X-Emenda-Report-Version: 1` after authorization, disables caching and wraps successful results in `{success:true,data}`.

| Method and suffix | Role | Contract |
| --- | --- | --- |
| GET `/draft?revision=N` | Editor | Full source and reason. Omit the revision for the latest draft. |
| PUT `/draft` | Editor | Send expectedRevision, requestKey (UUID), formatVersion (1), body and reason. |
| GET `/preview` | Editor | Resolve the latest saved revision. Return revision, nullable published, fingerprint, document, sources and profile. |
| POST `/publish` | Editor | Send expectedRevision, expectedPublished, fingerprint from preview and a fresh requestKey. Reuse the key and identical input on transport retry. Returns revision, publishedAt and fingerprint. |
| GET `/published?revision=N` | Both | Frozen learner content, profile, digest and publication metadata with a stale flag. Omit the revision for the current publication. |
| GET `/history` | Both | Authorized retained revisions in descending order with publication time and freshness. |

Handle 403 for denied access, 404 for a missing paper or revision, 409 for stale versions, removed evidence or pending review, 413 for oversize input, 422 for diagnostics with line and column and 503 for unavailable storage. A revision conflict supplies currentRevision. Preserve unsaved text and fetch a new preview before requesting a new publication. Treat an absent version header on a success as incompatible.

## Private submission transport

Use gateway-only mode, `Emenda:Mcp:ExamOperations=true` and `Emenda:Mcp:ExamCaller` set to the trusted product caller. The default is off. Discovery advertises registered handlers only. Each invocation including retries requires a fresh gateway check and the signed purpose `mcp-exam:<operation>:<delegation>`. The delegation joins v1, grant, actor, exam (zero for listing), subject, request, invocation and lower-case SHA-256 of the UTF-8 payload with dots. It travels in `X-Emenda-Mcp-Delegation`. Use UUIDs in D format. The gateway supplies identities. A legacy read assertion can access only the original four tools.

Send the same examId and requestId across the entire logical write. The payload is a JSON object encoded as a string (48,000 characters at most). Keep encoded arguments under 60,000 bytes and the complete message within 64 KiB. Small writes can send the domain object directly. For handlers with staging, encode the complete domain object as UTF-8 once. The examples below show decoded payloads.

1. `{"stage":"begin","baseVersion":"1","length":30000,"sha256":"<whole>"}` allocates a session for up to 4 MiB. Use the operation's current version. Up to eight active sessions per paper are allowed.
2. `{"stage":"part","part":0,"data":"<base64>","sha256":"<part>"}` sends 24,576 raw bytes except for the shorter final part. Prefer unpadded Base64URL to bound JSON escaping. Standard Base64 is accepted. Use zero-based indices in any order. Hash raw bytes. Each digest is 64 lower-case hex characters.
3. `{"stage":"commit","sha256":"<whole>"}` rechecks the version, complete digest, byte length and scope. The mutation, compact receipt and part deletion commit together.
4. After a timeout, submit `{"stage":"receipt","sha256":"<whole>"}` with the original identity and operation, or repeat the identical write. A pending result permits resending identical parts. A committed result returns the original receipt. Never switch request IDs to work around an ambiguous result.

Treat denied access as terminal. For 409 parts_missing resend absent parts. For request_conflict, part_conflict, digest_mismatch or base_version_changed inspect the original input and reload current state before preparing a new submission. A 429 means the active upload limit was reached. Unfinished sessions expire after 30 minutes and a five-minute sweep removes them even when the adapter is disabled. An expired upload returns 410 before cleanup and 404 afterwards. Verify current state and scope before restarting. Completed receipts survive the sweep and remain scoped to the same caller, actor, grant, learner, exam, subject, operation, request and content digest until the exam is deleted.

## Archive tools

The following payloads use the [private submission transport](#private-submission-transport). The gateway adds the public `emenda_` prefix.

- `list_exams` takes a subject and a payload such as `{"page":1}` for 20 papers per page. Use the returned exam ID for subsequent requests.
- `get_exam` and `get_exam_analysis_context` take `{}`. Both include ordered page IDs, displayed dimensions, original hashes, orientation, annotation tokens and counts, score token and source fingerprint. Context adds current and published revisions, analysis state, checks and contract versions. An unavailable teaching package has null skill and guide versions. The private provider can attest only the signed action. Discover all other permitted actions from Ruoyu tools/list.
- `get_exam_page` and `get_exam_annotations` take `{"position":1,"pageId":"<uuid>"}`. Match both fields against the inventory. The former returns original image bytes as an MCP image. The latter returns the normalized document and editToken.
- `save_exam_score` takes scoreToken, provenance (`school` or `provisional`) and numeric score and maxScore, or scoreA, maxScoreA, scoreB and maxScoreB. Omitted values are unknown. Section sums are derived independently. A conflicting total or out-of-range value is invalid. A recorded value cannot be silently changed or erased. A disagreement needs teacher reconciliation in the portal. The durable receipt links provenance to the new token. Subsequent portal changes invalidate this link.
- `preview_exam_annotations` and `save_exam_annotations` take position, pageId, baseEditToken (null for the first edit) and the complete version 1 document. To preview saved marks pass null for document. Include all existing marks in order and append new marks. For large saves use the inventory fingerprint as baseVersion. Before committing, invoke preview with a fresh request ID and `{"uploadRequestId":"<save request UUID>","sha256":"<whole>"}` under the same grant. Read back the token and preview again after saving. Reload after a 409.

Coordinates refer to the upright page with top-left origin. Normalize x by displayed width and y by displayed height. Normalize stroke width, check size and text size by displayed width. New marks default to #ff0000. Each needs id, batchId, type and width. Pen marks have at least two points, checks have x, y and size, and text has x, y, text and fontSize. Limit documents to 2,000 marks and 1,000,000 characters and each text to 200 characters. Previews render to a separate PNG. The server uses the existing image policy for decoding and SkiaSharp for the overlay. Linux hosts require fontconfig and Noto CJK as installed in the image. Inspect placement, clipping and legibility before publication.

## Mistake submissions and confirmed reads

Call `submit_exam_mistakes` using the [private submission transport](#private-submission-transport). Supply expectedVersion from the context analysisVersion (zero for a new paper), the current exam fingerprint, and questions in reading order. Use that same fingerprint as baseVersion when staging. A submission adds new question UUIDs to an idle version. Reload the inventory after each batch. An archived task cannot be reopened.

Each question has questionId, statement, studentAnswer (the final answer on the paper), referenceAnswer, explanation, evidence, outcome, optional grade and regions. Use `incorrect`, `unknown` or `correct`. Include correct questions for coverage. Include the evidence and reasoning even for an uncertain judgment. Use explicit null for an unreadable studentAnswer with unknown outcome. Supply 1–200 questions per request. Each region uses a sourceId equal to an inventory page UUID, followed by x0, y0, x1 and y1 in the upright unit rectangle. Send at most 32 regions per question, in page order and then desired stacking order. The server resolves internal source IDs and all storage addresses.

The compact result contains version, submitted and pending counts. Incorrect and uncertain judgments enter review with one verified picture and display variants. No pending item IDs or image bytes are returned on submission. Retry a busy analysis with the same request after checking the receipt. Reload the version after a conflict and inspect the original when a crop is too small to preserve detail.

### Optional record association

For a whole question or multiple positions use the [scoped record reference](../design/CandidateRecordScopes.md). Supply a revision, questionStableId and positions. A single direct submission can link the question while leaving positions pending. The receipt then returns `partial`. The provider keeps link identity separate from transcript agreement. The following single-position rules apply to the original form.

The same string payload accepts one optional top-level `"recordReference":{"stableId":"<position>","revision":1}` for **one direct candidate**. The outer descriptor and candidate-only result are unchanged. The gateway must check both `emenda_submit_exam_mistakes` and `emenda_save_exam_record` in the same current grant before signing the direct payload. Enable this feature only with that gateway. Emenda binds the signed operation, learner, subject and exam, applies both write fences and checks the current private revision under the exam lock. Neither write grants private read. Staged requests are still supported without references. A staged commit carrying a reference and a staged lookup of a compound receipt are denied.

Use `emenda-mistake-analysis` 1.2.0 with the optional shared record guide. Capture only observed parts, preserving correct siblings and unknown areas. A whole-question outcome establishes no unobserved blank, attempt or coverage. Record capture can finish without any candidate. Submission never performs review or confirmation.

The additional `recordAssociation` contains only `state`, plus `code: "record_reference_rejected"` on rejection. A malformed, foreign, retired or stale target gets the same rejection and creates no candidate. A valid selection with conflicting readings, ambiguous support, missing evidence or unresolved alignment stays `pending` in the submission receipt without a link. Otherwise the service verifies the candidate against the current source, resolves the extraction question to a pending business item (`candidate`) or confirmed item (`mistake`) and appends one evidence-backed link in a new immutable revision, returning `linked`. The link targets the item UUID and records the observed extraction version. No answer, marking, catalog target or coverage is rewritten. Initial and subsequent delegated submissions and association retries require no AI Tutor configuration.

The authorized `get_exam_record` questions view keeps the stored slice intact. An optional top-level `linkDrift` array marks historical associations whose target has changed state or disappeared, with entries such as `{"pointer":"/slice/0/responsePositions/0/externalLinks/0","state":"superseded"}`. Never present these as current associations. A later authorized capture matching that position records a service-authored correction with `supersedes` and the previous value. Confirmation changes the link kind to `mistake`. Rejection, withdrawal or disappearance retires the link with status `superseded`. A read or review by itself cannot change any private revision.

| Situation | Action |
| --- | --- |
| Candidate already pending or confirmed in an open job | Refresh the fingerprint and both versions. Reuse the question UUID, exact regions, outcome and answer content. A validated link-only retry submits zero new questions. An existing equivalent link adds no revision. |
| Lost reply or interrupted publication | Reissue the identical direct request with the original request ID. The operation receipt, candidate and new link commit together. If capture already succeeded, retry only submission. If legacy submission already succeeded, capture independently and retry only the association. |
| Fresh ID from another agent | Check pending and reviewed questions under the same lock. A region set covered by near-identical regions on the same sources (intersection at least 80% of the larger rectangle for each pair) raises a duplicate conflict even after rewording. Geometry can block a duplicate and never grants a link. |
| Rejected, withdrawn, deleted or archived | Retain historical evidence and the revision-pinned business identity. Do not restore the business item or treat the link as current approval. Retained withdrawal receipts also block reintroduction. An archived job cannot be reopened. |
| Split, relinked, changed catalog or retired source | Never copy an old position link to split children or transfer it to a new business ID. Recheck current evidence and resolve the new target explicitly. A catalog change cannot change a recorded answer or review. Only independently authorized retained evidence survives removal. |

Use `list_exam_mistakes` with `{}` and then `{"cursor":"<nextCursor>"}`. It returns up to 20 confirmed records scoped to the paper, including evidence and the final answer. It remains available after task archival. A cursor outside this set is invalid.

## Scoped review and recovery

Review has two independent gates. Ruoyu must sign the exact operation for the current teacher, learner and subject. Configure an array of approved private names at `Emenda:Mcp:Reviewers:<actor UUID>:<subject number>` for each reviewer. Default deny applies to unknown actors, missing subjects and unlisted operations, including receipt retries. An operator may allow picture inspection alone. A submission grant cannot review.

1. Call `get_exam_review` with `{"page":1}` to see the version, pending count, archive status and up to 20 live questionId/itemId pairs with their statuses. Repeat with expectedVersion, questionId and itemId to inspect the pending composed picture, statement, final student answer, reference answer, explanation and evidence. Check source alignment and legibility. Carry forward the returned pictureSha256.
2. Use `review_exam_mistake` for exactly one selection. Supply `{"scope":"selected","expectedVersion":1,"decisionType":"confirm","pairs":[{"questionId":"<uuid>","itemId":"<uuid>","pictureSha256":"<digest>"}]}`. To return an item choose reject and supply reason (1–500 characters). Ambiguous answers, unresolved supplements and incomplete evidence stay pending.
3. For explicit batch approval use `confirm_exam_mistakes` with the same structure, confirm only, and up to 100 distinct pairs. All selected mappings and image bytes must pass preflight. A chunk commits up to limit eligible decisions (default 10, range 1–20) and its receipt atomically. The result lists per-pair outcomes, completed item IDs, remaining pending count and whether the task closed. The last decision preserves the paper, counts and confirmed items.
4. After interruption replay the identical request or check its receipt. Re-read the current version and remaining pairs. Send only outstanding approvals in a new request, excluding completed and ambiguous items. If a version, mapping or digest differs, inspect the replacement before requesting a new decision. Never carry approval to an unseen replacement. A missing picture blocks the chunk. Restore verified evidence before retrying.

## Report actions

Use the evidence owner as the gateway caller (`Emenda:Mcp:ExamCaller` must match `Emenda:ExamReports:EvidenceCaller`). The signed action is checked independently on every call. The report adapter and portal share the draft store and immutable publication service.

| Action | Decoded payload | Result |
| --- | --- | --- |
| get_exam_report | Optional revision | Published Markdown, version, digest, freshness and published page and confirmed-item handles |
| get_exam_report_draft | Optional revision | Authorized draft body, reason, revision, digest and current inventory handles |
| save_exam_report | expectedRevision 0, formatVersion 1, body and reason | First private revision and findings |
| update_exam_report | Positive expectedRevision, formatVersion 1, reason and either body or replace | New complete private revision and findings |
| validate_exam_analysis | expectedRevision and optional fingerprint | Saved draft validation, current publication pointer, readiness, findings and source fingerprint |
| publish_exam_report | expectedRevision, expectedPublished (null before the first publication) and fingerprint | Immutable published revision, timestamp and fingerprint |

Use `{"replace":{"before":"old paragraph","after":"revised paragraph"}}` as the replacement member of an edit. The anchor must appear exactly once in the expected revision. Preserve the original line endings. For staged writes set baseVersion to the decimal expected revision as a string. A request receipt and the complete draft or publication commit atomically. See [transport recovery](#private-submission-transport).

Drafts may have unresolved references. Correct findings using their code, severity, field, line, column and recovery guidance. Re-read the current draft after a conflict and explicitly reapply intended changes. Only publication makes the new version visible to learners. Publication checks the same domain rules even when the client omitted validation. Resource handles always require fresh permissions for the corresponding read.

## Exam teaching packages

The five existing exam packages and the optional private record guide target contract v1. Emenda authored the examples from synthetic problems. No uploaded papers, student identifiers, executable files or credentials are included. Chapter order and titles are suggestions only. The four subject guides live with the mistake analysis skill. Each guide carries version 1.0.0.

| Package | Minimum visible gateway permissions | Manifest SHA-256 |
| --- | --- | --- |
| [emenda-exam-analysis](../../src/Host/Mcp/Skills/emenda-exam-analysis/SKILL.md) 1.1.0 | `emenda_get_exam_analysis_context`, `emenda_get_exam_page` | `19cc69ebeaea38324b8f451a00333485e14697ab2c667aa19a3d889037dd2f28` |
| [emenda-exam-grading](../../src/Host/Mcp/Skills/emenda-exam-grading/SKILL.md) | `emenda_get_exam` | `8f5f0bc3d51c75a38c3a7fe970afcb276a1fd6a8b79a4627abbc350eb3cd0702` |
| [emenda-exam-annotation](../../src/Host/Mcp/Skills/emenda-exam-annotation/SKILL.md) | `emenda_get_exam_annotations`, `emenda_preview_exam_annotations` | `2d3bd9a9a030e95b7106bbae8eca73913cef49dde66cdc6ffa712210aeeb6a6e` |
| [emenda-mistake-analysis](../../src/Host/Mcp/Skills/emenda-mistake-analysis/SKILL.md) | `emenda_get_exam_page` | `9b11f0a90ca2603f0ae8a37687b11fcdb7a7619cf7421ecff4357589686a1ba4` |
| [emenda-mistake-review](../../src/Host/Mcp/Skills/emenda-mistake-review/SKILL.md) | `emenda_get_exam_review` | `d19d0c44e4bdc1410ae3231d37fa1ff7100d5aede1a18ff8a42463cc87850024` |
| [emenda-exam-records](../../src/Host/Mcp/Skills/emenda-exam-records/SKILL.md) | `emenda_get_exam_record` | `3a1e683d3480dc74f4d3d73f9bb440adf5b62e0c426f3ae5c48ff1a2ff34ee42` |

The private resource directory serves the exam set only to the enabled exam caller. Each package is pinned in `ExamTeaching`. A damaged package is omitted independently. The legacy analysis context reports the availability of its original set, without disclosing whether private guidance is present. Minimum permissions control discovery. Every further action requires its own current grant and the requested task scope.

After publishing the Host, copy the complete selected folder under `Mcp/Skills/` for local use. Preserve LF, UTF-8 and names. Verify the manifest against the table, then verify each listed file. Reject extra paths and unsupported actions. Native and tool-only transports use the same gateway package reader and release digest. Update the gateway admission list in a separately reviewed change when releasing new versions. A local copy never supplies credentials or bypasses the gateway.

For release verification run `TeachingBundleTests`, `ExamRecordGuideTests` and `PrivateCatalogTests`. Compare the published directory to the resource inventory. Exercise client discovery, entry and reference reads, denied grants and stale pins in Ruoyu.Study.

During the coordinated release, keep the 1.0.0 exam and mistake workflow manifests and changing files embedded under `Mcp/LegacyTeaching`. List their verified digest URIs alongside current files. Shared bytes appear once. Unchanged references must still match the earlier manifest. A gateway with an old policy can fetch the original version by exact URI. The current local installation directory contains only the active version. The private guide additionally requires the provider's exam record capability to be enabled.

### Private record release inputs

The exam workflow 1.1.0 adds optional record read, validate and save actions without changing the minimum grants. The previous 1.0.0 manifest remains available at `71aa8c672718e626e7bcd85486e6e361604a97417cebc307ffe8d736cb455a4f`. The legacy context availability version remains 1.0.0. Clients select each workflow by its published manifest version and digest. Follow the [full-paper checklist](../../src/Host/Mcp/Skills/emenda-exam-analysis/references/checklist.md) to collect once, verify individual outcomes and hand off any incomplete work.

The [manifest](../../src/Host/Mcp/Skills/emenda-exam-records/manifest.json) pins the capture guide, protocol, examples and [rule index](../../src/Host/Mcp/Skills/emenda-exam-records/references/rules.md). The document uses [format 1](../design/ExamRecords.v1.schema.json). Check its independent [catalogue version and digest](../design/ExamRecordRuleCatalogue.md) against the executable catalogue. Each entry names the responsible layer, trigger, evidence, expected finding, repair and contrasting fixtures. `ExamRecordGuideTests` verifies every entry and the consumer policy fixture.

For gateway admission pin the manifest above as `emenda-exam-records` 1.1.0. Its only required capability is `emenda_get_exam_record`. Optional `emenda_validate_exam_record` and `emenda_save_exam_record` retain their own grants. Validation also requires private read. Do not add any of these as a prerequisite of an existing workflow. R06 coordinates the final gateway policy and rollout after the individual workflow releases.

| Client situation | Expected behavior |
| --- | --- |
| Native Skills, fallback tools or a local package | Verify the same manifest and listed file bytes. Tool-only clients use `list_skills`, `get_skill` and `get_skill_reference`. Look up a result by its full rule ID in `references/rules.md`. |
| Compatible text update | Increment the package version and refresh the file and manifest pins on both sides. Older records retain their recorded guidance. No revision is created solely for a guide update. |
| Supported catalogue and omitted guide pin | Read the available version in `versions.guidanceBundle`. If the optional package cannot be verified the offer is null. The provider still applies the rules. |
| Unsupported catalogue or stale explicit pin | Stop on `incompatible_rules` or `incompatible_guidance` and refresh the affected compatibility input. Explicit null requests a missing offer. Never remove a failing pin as a workaround. |
| Legacy client without record grants | Keep grading, intake and reporting on their existing paths. Do not probe the private record, stage a write or infer its existence. |

## Validation findings

Draft receipts, portal preview and `validate_exam_analysis` share the [consistency rules](../design/ExamAnalysis.md#shared-consistency-checks). Preview and validation expose ready and issues. Each issue has code, severity, location and recovery. For pending decisions, the MCP report adapter returns the first affected page when it can match the archived source. Inspect pending item IDs and pictures only with the separate review permission. Review the [editorial rubric](../design/ExamAnalysisRubric.md) before publishing.

## Private PDF jobs

Apply additive migration 49 (the `ExamExports` migration, part of the current schema 50 chain) before enabling `Emenda:ExamExports:Enabled`. The default is off. An optional `Emenda:ExamExports:Students` array limits access to exact learner IDs. Set `Emenda:ExamExports:DraftPreview` separately for trusted portal editors. Standard browser export is independent.

Use the signed report prefix and append `/exports/{binding:guid}`. The BFF derives a nonempty binding from the authenticated account or session and signs the entire path. Never accept a binding from the browser. Verify the current family link or teacher assignment again on every request. The binding is additional isolation inside a caller and learner scope.

| Method | Suffix | Purpose |
| --- | --- | --- |
| GET | /options | Published revision, allowed draft number, compilation eligibility and omissions |
| POST | empty | Submit `{mode,revision,requestKey}` with a stable UUID. Returns jobId, mode and revision |
| GET | /{jobId} | State, page progress, total, expiresAt, failure, retryable, length and sha256 |
| DELETE | /{jobId} | Cancel and discard any ready bytes |
| GET | /{jobId}/file | Freshly authorized PDF. Reject any response other than a successful application/pdf |

Use `published` with an exact published revision, including reviewed papers with zero mistakes. Use `compilation` with null revision only after an explicit choice, when the exam has confirmed material and a recorded score but no report. The label and omissions are part of the PDF. Use `draft` with the current private revision in an authorized portal preview. Preview never creates a publication.

MCP calls share the service and use the signed request and grant as their idempotency key and binding. Call `export_exam_pdf` with mode and revision (published or compilation only). Poll `get_exam_export` with jobId. For ready jobs also supply offset starting at zero for base64 content, status and nextOffset in bytes. Recheck length and SHA-256 after assembling chunks of up to 256 KiB. `cancel_exam_export` takes jobId. No storage URL or credential leaves Emenda.

State transitions are queued, rendering and ready, or failed, cancelled and expired. Check receipts after network loss. For retryable failures inspect the source or renderer before submitting a new request key. A changed draft, removed evidence or changed compilation requires a fresh selection. Never silently substitute another edition. The worker has a five-minute budget. Timed-out claims fail after six minutes. Jobs expire 30 minutes after acceptance. The one-minute sweep erases expired artifacts even when export is disabled and removes metadata after one more day. Deleting the exam cascades immediately. PostgreSQL stores only complete artifacts in a private bytea column. Include that temporary capacity in storage planning and treat backup copies as sensitive learner data.

## Selective historical draft import

This private maintenance operation is off by default. Use synthetic data for rehearsal. Obtain separate authorization for each real paper before enabling even the inventory. Use the signed report prefix and trusted editor identity. No portal route, agent tool, ordinary read or export invokes the importer.

1. Set `Emenda:ExamImport:Enabled` only for the exact `Student`, `Exam`, `Subject` and `Actor` under the same section. Keep the existing report caller and evidence-owner checks. GET `/legacy/inventory` returns page identities, verified original hashes, ordered mark and comment evidence digests, score and token, confirmed IDs, review count and history hash. Handle this response as private evidence.
2. Verify the paper and prior Markdown against an independent archive. Stop for duplicate originals, a second paper containing the same originals in any order, unresolved reviews, unclear item identity, inconsistent scores, missing resources or competing drafts. A page note is never a source document. Record a separate approval UUID, original document UUID, exact UTF-8 SHA-256 and inventory fingerprint in the authorized maintenance record.
3. Pin `Approval`, `SourceReference`, `SourceKind=verified-markdown`, `BodySha256` and `Fingerprint` in that section. POST `/legacy/import` with approval, fingerprint and body. The service checks provenance pins, parses the Markdown and creates only the first draft. It records the originating reference and approval in revision history. A difference in any evidence before commit rolls back the draft. Keep external verification records for audit.
4. After interruption retry the identical input under the original approval and compare receipt and inventory. Reconcile a conflict manually. Disable import and remove its pins. Confirm the original reader and standard PDF still work. Publication is a distinct decision and operation.

The PostgreSQL gate exercises a disposable database with a deliberate in-transaction evidence change, retry and replay. The portal standard browser suite separately checks hidden marks, page count and the original filename while private jobs are unavailable.

## Isolated pilot and rollback

Stage the extra restrictions **before** enabling callers. Supply `Emenda:ExamPilot:Students` as a list of canonical lowercase student UUIDs and explicitly set these child switches under `Emenda:ExamPilot` to false first. Any populated pilot section activates the restrictions. Missing, malformed or false switches deny new operations and an empty audience allows nobody. Keep the section populated throughout rollback. Removing the section restores the prior caller and feature policies. The switches never grant access.

| Switch | Additional restriction |
| --- | --- |
| Prepare | Delegated score, annotation and candidate writes |
| Draft | New report revisions from portal, delegated tools or approved import |
| Review | Single and batch delegated review decisions |
| Publish | Portal and delegated publication |
| Export | New full export jobs, worker claims, progress, download and cancellation subject to the existing export settings |

Leave legacy archive routes and existing review workflows under their current policies. These switches do not replace gateway grants, actor review permissions, per-paper import approval, teacher and family scope checks or the export allowlist. If cancellation is needed, cancel queued jobs while still authorized. To stop rendering, disable Export or the master export flag. Jobs remain private and expire on schedule. Re-enabling before expiry can resume queued work. Drain in-flight requests and inspect counts before declaring the fence effective. Use the same authorized operation, original request key and identical payload for a committed receipt, or the delegated receipt stage with its original digest. Preserve the grant for reconciliation only while safe. Revocation takes priority. Do not generate a fresh request ID to investigate a lost reply. Keep populated tables, publication history, reviewed items, assets and receipt records intact.

Observe meter `Emenda.Exams`, counter `emenda.exam.events`, single tag `outcome`. Denied and Conflict count rejections in delegated dispatch and the private report group. Ready, RenderFailed and Incomplete count worker completion attempts. Abandoned jobs may have no worker event. Independently reconcile with `SELECT state,count(*) FROM exam_export GROUP BY state` on an authorized isolated database. Never export actor, student, request keys, input, report text, digests or artifact data as metric labels.

Run BackupRestorePostgresTests for the schema 44 upgrade, pg_dump and fresh restore with a separately copied synthetic original, draft and publication replay under a write fence and rendering against restored bytes. Run ExamReviewPostgresTests and ExamExportPostgresTests for accepted review replay, injected render failure, queued work, cohort withdrawal and recovery. Verify real object-store backup and retention separately before any live pilot.
## Optional private exam records

With the existing exam caller and exam operations enabled, `Emenda:Mcp:ExamRecords` opts the private provider into the additive record handlers. Leave it off until matching gateway admission is ready. The legacy context has no private record fields. `get_exam_record` follows [the record contract](https://gitee.com/philfanzhou/Ruoyu.Study/blob/master/docs/integrations/exam-record.md). Use an independent read grant. A summary reports the archive baseline, declared coverage and outstanding work. An empty archive record creates no state.

The validation step in the read work plan includes a static question fragment for an individually awarded mark. For page-only evidence, save the positions and read back resolved identities before submitting scores. Keep the printed anchors, insert the observed `originalMarking` array on its position and the matching `scoreGroups` array on its question. Use `value` for the mark and `earned` for the group. They describe one contribution. Never copy the sample IDs or values as defaults. A joint award has one shared membership and cannot be split by this example.

Use `view=questions` and `view=pages` with the returned revision and opaque cursor. The page slice also carries record context, times and the evidence descriptors that correspond to those pages. Their availability and approximation fields are projections. Page source versions bind the archive position, pixels, orientation, score token, annotation token and extraction result version. Refresh changed material before further capture. Reads keep stored rules and coverage pinned to their original snapshot.

### Private record preflight

For `delta.locations` and `delta.scoringRules`, see the [format 1 projections](../design/ExamRecords.md#optional-service-projections), [score allocation](../design/ScoreNormalization.md) and [capture example](../../src/Host/Mcp/Skills/emenda-exam-records/references/capture.md#locations-and-marks). Preview and commit share the same matching and arithmetic. The record guide 1.1.0 and mistake workflow 1.2.0 supersede 1.0.0 and 1.1.0 respectively. Previous resources remain available by exact digest under their original read gates.

The independently delegated `validate_exam_record` operation requires a gateway grant for both private read and validation. It accepts `expectedRevision`, `baselineDigest`, `formatVersion`, `delta` and optional `compatibility`. Keep previews within the direct envelope and split long inputs at complete question boundaries. No staging occurs. A rejected preview reports versioned findings without a proposed snapshot. Successful previews include scoped changes, provisional reference outcomes, group suggestions and remaining gaps. The next commit must re-read its sources. Arbitrary crop identifiers cannot establish verified evidence.

### Saving a scoped record

After admitting all three record operations, enable `Emenda:Mcp:ExamRecordWrites` separately for writes. If an exam pilot section is configured it must also enable `Records` for the selected learners. An authorized actor can look up its own completed receipt while new writes are fenced. Switching off the entire capability also disables lookup.

Send a direct preflight-shaped change with a unique `requestKey`. Preserve that key and envelope request ID across all dispatches. A direct retry must have the identical payload digest. The exam lock covers source verification, the shared proposal, storage and the receipt. The response includes the submitted scope and reference mapping, scoped score reconciliation, gap information and redacted diagnostics. It contains no answer text. Use an authorized read to inspect the full result.

For staged capture, begin with the expected revision, format, baseline digest, total UTF-8 byte length, SHA-256 and optional compatibility. Send indexed parts of the delta object alone (24,576 raw bytes except the last). Commit with the complete digest. The stored session pins the request, rule and package versions and material baseline. Commit checks current access and repeats reconciliation after checking every byte. A denied commit at the provider discards its pending upload. A revoked gateway grant cannot reach the provider. Any stranded upload remains bound to that grant until expiry and cleanup. Do not send model credentials, call extraction or modify an official grade to save a response.

Run the isolated PostgreSQL suites matching `ExamRecordCommitPostgresTests`, `ExamRecordPreflightPostgresTests` and `ExamRecordReadPostgresTests`. To roll back admission, disable new gateway writes, reconcile lost replies while authorized, disable gateway record discovery, then turn off provider record serving. Leave the immutable history in place.

## Evidence reconciliation

The private record guide 1.2.0 and mistake guide 1.3.0 use [targeted corrections](../design/ExamRecords.md#evidence-corrections-and-review), [annotation score sources](../design/ScoreNormalization.md#evidence-controls-since-record-guide-120) and [focus suggestions](../design/CandidateRecordScopes.md#version-2-focus-suggestions). Previous pinned guides remain discoverable under their original grants. Callers must supply literal, bounded pricing evidence for new deterministic unit rules.
