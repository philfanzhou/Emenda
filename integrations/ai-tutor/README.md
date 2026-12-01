# AI Tutor paired image-analysis implementation

`analyze-images.patch` contains the complete paired provider implementation for Emenda's `IQuestionAnalysisClient`, including endpoint wiring, environment configuration, contract validation, tests, and API documentation. It is source delivery, not a deployment or a business-data export.

## Exact upstream baseline

- Repository: <https://github.com/kingus188/ai-tutor>
- Baseline commit: `27c615a44049f668d0154d4f3b86eef283a061a2`
- Patch paths are relative to the AI Tutor repository root. The patch contains no local checkout paths, real credentials, model output, or student business data. Image strings and keys in tests are synthetic fixtures.

The patch modifies `.env.example`, `docs/api.md`, `apps/server/src/app.ts`, `apps/server/src/config.ts`, `apps/server/src/index.ts`, and `apps/server/src/http/llm-rate-limit.ts`, and adds `apps/server/src/modules/problem/image-analysis.routes.ts` and `apps/server/test/image-analysis.test.ts`.

## Apply and check locally

Use a separate AI Tutor checkout at the exact baseline. Do not apply over unrelated local edits. Node must satisfy upstream's `>=22.19.0` requirement.

```bash
# Run from the AI Tutor checkout. Set this to your Emenda checkout location.
EMENDA_ROOT=/path/to/Emenda

git rev-parse HEAD
# Expected: 27c615a44049f668d0154d4f3b86eef283a061a2

git apply --check "$EMENDA_ROOT/integrations/ai-tutor/analyze-images.patch"
git apply "$EMENDA_ROOT/integrations/ai-tutor/analyze-images.patch"
npm ci
npm run typecheck
npm run build
cd apps/server
npx tsx --test test/image-analysis.test.ts
```

The worksheet-count and revision-context updates passed the exact-baseline apply check, typecheck, build and all 17 focused image-analysis tests using controlled models. `revision:{instruction,scope,questions}` preserves known group IDs and current context; automatic calls omit it. Emenda owns durable suggestions and explicit adoption. Real exam recognition quality requires validation with the configured vision model.

Collection on request (`includedByRequest` on a correct revision group) needs the upstream change in [kingus188/ai-tutor#39](https://github.com/kingus188/ai-tutor/pull/39), which this patch predates. Deploy that AI Tutor version before an Emenda release that sends the flag: the strict request schema rejects unknown group fields.

This historical baseline patch also predates the provider-side #41 encoded JPEG/PNG dimension check. It does not implement the newer `INVALID_ANALYSIS_IMAGE` / `ANALYSIS_IMAGE_DIMENSIONS_EXCEEDED` responses. The local #71 sender does not depend on those responses or a higher transport limit: it sends the preview's actual dimensions and retains the 8 MiB ceiling. Do not treat applying the historical patch as installing the newer provider changes.

## Runtime configuration

Inject provider secrets through runtime configuration, not source control or browser code:

- `EMENDA_ANALYSIS_KEY`: independent service key, 32–256 characters, sent by Emenda in `X-Emenda-Analysis-Key`. Do not reuse login keys.
- `QUESTION_INTAKE_MODEL`: ID of an existing enabled vision-capable model profile. This reuses AI Tutor's current router, model settings, quotas, call metadata, and rate limits; it introduces no model SDK or alternate-model fallback.

The feature remains unavailable unless both settings are configured and the selected model is currently enabled. Existing private-listener and compatibility-listener source restrictions remain in effect. Browser `Origin` and `Sec-Fetch-Site` requests are rejected. Do not expose the private endpoint directly to browsers or public networks. If using the compatibility listener, retain its explicit source allowlist and existing bind restrictions.

Configure the paired Emenda section `Emenda:Extraction`:

```json
{
  "Emenda": {
    "Extraction": {
      "Enabled": false,
      "TutorBaseUrl": "http://127.0.0.1:8787",
      "TutorApiKey": "",
      "OperationTimeoutSeconds": 300
    }
  }
}
```

Enable only when the operator has configured the paired service and injected the independent key. `TutorBaseUrl` is an operator-controlled HTTP(S) origin, never a caller-supplied URL; it cannot contain userinfo, path, query, or fragment. Restricted LAN HTTP is supported; use TLS over untrusted networks. Register the typed client with its redirect-disabled `CreateHandler()` and an infinite `HttpClient.Timeout`, allowing its own operation timeout to govern cancellation. Neither side logs the service key or analysis content.

## Wire contract and behavior

`POST /api/v1/problems/analyze-images` accepts up to 8 MiB JSON: grade 1–12 and 1–30 ordered, unique upright JPEG/PNG data-URL images, each with source UUID, display width/height, and normalized proposed regions. Dimensions are at most 8192 on each axis and 16 million pixels. Boxes must be nonzero, finite, within `[0,1]`, and belong to their enclosing source.

Emenda uses the full worksheet page count (including accepted supplements), not the selected subset or instruction length, to choose its JPEG preview profile. Worksheets of 1–4, 5–12, and 13+ pages use long-edge ceilings of 1600, 1536, and 1280 px with per-page caps of 1024, 384, and 144 KiB respectively. The encoded JPEG dimensions are sent; normalized regions, layout detection, and formal crops still refer to the upright original. Initial analysis, retries, suggestions, adjustments and reanalysis share a private job-local cache keyed by source SHA-256 and profile version/tier. Changing the worksheet across a tier boundary selects a new profile. Oversized serialized requests fail locally with `analysis_request_too_large`; Emenda does not silently reduce resolution to fit a longer instruction.

The response is `{model,questions:[draft]}`, at most 2 MiB. Each draft accepts optional nullable `questionNumber`: a printed label of 1–64 characters, with no leading/trailing whitespace or Unicode control characters. Missing/null means unknown; unreadable or absent labels should be returned as null, never inferred from array position. Preserve composite labels such as `三、2（1）`. Repeated labels are allowed: they are neither unique identities nor sufficient evidence for grouping. Emenda assigns stable question UUIDs distinct from printed labels after accepting the complete response.

Whole questions may span any supplied pages when wording, layout, diagrams or answer continuity establish they are the same question. All recognizable whole-question groups are returned in worksheet reading order, with at most 32 source-bound regions per group and no fixed worksheet group count. `regions` is authoritative reading order across photos, not source UUID or label order; Emenda crops/Images must follow it. UI part numbers are 1-based; API indices are zero-based. Subjects are 1–9 and outcomes are `correct|incorrect|unknown`. Correct/incorrect requires a visible actual student attempt, independently solved reference, and comparison evidence. Missing attempts, missing reliable references, unclear content or uncertain continuity remain unknown; no synthetic fallback fills those fields. Malformed labels or foreign-source output fail rather than being repaired.

The endpoint forwards cancellation into the existing model call and disables SDK automatic retries. The Emenda client likewise does not retry requests and bounds both request and response bodies. An incomplete generation (including a token cutoff) cannot publish a partial worksheet. Analysis still processes all pages together; verify that the configured `LLM_MAX_OUTPUT_TOKENS` and the selected model's output capacity are sufficient for a dense real worksheet before release. Tests cover a 40-group response, output cutoff, front/back grouping with composite labels and exact region order, missing/null/repeated labels without merging, invalid labels, unknown, missing attempt for confident judgment, foreign sources, malformed provider responses, auth/browser boundaries, disabled configuration, rate limits, and cancellation. No real student images or production model calls are needed for the focused tests.
