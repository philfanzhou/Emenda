# Learning operations API

User Portal terminates public MCP and checks consent, tenant membership, subject and learner. Ruoyu.Automation owns all teaching resources, tool discovery and tool execution. Emenda exposes only domain operations. Remove public proxies to this service. Retire standalone pairing, setup links and agent keys. Old registry digests are preserved for rollback and confer no access.

## Private contract

POST `/api/learning/operations` with application/json, a product caller key and `X-Emenda-Student-Assertion`. The request object contains exactly `name` and `arguments`. Use the [read](../../src/Host/Learning/emenda.v1.json), [exam](../../src/Host/Learning/emenda.exam.v1.json) and [record](../../src/Host/Learning/emenda.exam-record.v1.json) operation schemas. The response has `data` and optional base64 `image` and `mimeType`. Origin-bearing requests, unknown fields and duplicate properties are rejected. The input limit is 64 KiB.

- Bind the assertion to the authenticated caller, learner, POST and the exact API path. Use purpose `mcp-read:<name>` for read operations and catalog capability lookup (`tools/list`). Generic read assertions cannot be reused.
- For exams include `X-Emenda-Mcp-Delegation`. Sign `mcp-exam:<name>:<delegation>`. Existing delegation encoding and the Emenda:Mcp:ExamOperations, ExamCaller, ExamRecords and ExamRecordWrites settings remain compatibility inputs. The service checks the delegation, subject, operation, identity and revision at execution.
- Keep request IDs and arguments stable across ambiguous responses. Verify receipts against the stored scope and version. See [exam operations](ExamAnalysisProvider.md) and [first-admission audit](Marking.md#first-admission-audit).

## Rollout

Pause the worker and deploy together with the matching gateway and Automation host. Keep Emenda on a private network. The legacy EMENDA_MCP_GATEWAY_ONLY setting still restricts host binding in start.sh. Remove EMENDA_MCP_PORTAL_URL and EMENDA_MCP_PUBLIC_ORIGIN. Verify an authorized read, a mismatched assertion, a repeated write, unavailable legacy endpoints and a scoped audit before resuming policies. Roll back all three builds together and retain the database, grants and delivery checkpoints.
