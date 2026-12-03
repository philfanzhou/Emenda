# AI Tutor worksheet integration

Deploy the AI Tutor changes in [PR #65](https://github.com/kingus188/ai-tutor/pull/65) and configure the proxy before enabling this Emenda version. Allow 64 MiB worksheet JSON at the proxy. Earlier senders remain within the new pixel budgets. Roll back Emenda first if the server needs to revert to 8 MiB.

## Paired source patch

`analyze-images.patch` is the incremental provider update for AI Tutor baseline `9cf8886ac610ef8eaa69855f1f68b8ced67d61d3` in the paired PR. This baseline already includes the 16 MiB transport and inference-time changes. The patch raises the worksheet transport limit to 64 MiB and adds total-pixel validation and boundary tests. Apply to that exact baseline in a clean checkout:

```sh
git apply --check "$EMENDA_ROOT/integrations/ai-tutor/analyze-images.patch"
git apply "$EMENDA_ROOT/integrations/ai-tutor/analyze-images.patch"
npm ci
npm test
npm run typecheck
npm run build
npm run verify:public-api
```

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
      "OperationTimeoutSeconds": 600
    }
  }
}
```

Enable only when the operator has configured the paired service and injected the independent key. `TutorBaseUrl` is an operator-controlled HTTP(S) origin, never a caller-supplied URL; it cannot contain userinfo, path, query, or fragment. Restricted LAN HTTP is supported; use TLS over untrusted networks. Register the typed client with its redirect-disabled `CreateHandler()` and an infinite `HttpClient.Timeout`, allowing its own operation timeout to govern cancellation. Neither side logs the service key or analysis content.

## Wire contract and behavior

`POST /api/v1/problems/analyze-images` accepts up to 64 MiB JSON: grade 1–12 and 1–30 ordered, unique upright JPEG/PNG data-URL images, each with source UUID, display width/height, and normalized proposed regions. Dimensions are at most 8192 on each axis and 16 million pixels. Boxes must be nonzero, finite, within `[0,1]`, and belong to their enclosing source.

The worksheet has a total budget of 147,456,000 pixels (30 × 1920 × 2560), calibrated using exact reads of fine decimals, stacked fractions and exponents in a 30-page paired test. Emenda computes the budget from the full job. A supplemented job can select any 30 pages, so use the largest 30 source areas for the calculation. Starting with the smallest of those pages, assign its native area if it fits its equal share; each untouched small page leaves more room for the remaining large pages. If all native areas fit, retain original dimensions. Above the final share P, multiply both upright dimensions by sqrt(P / area) and floor them (minimum 1). No upscaling. The server validates the actual submitted areas against the same aggregate budget and the existing per-image safety bounds.

Keep the JPEG scan or plain PNG when possible. Strip private metadata, preserve PNG format and encode JPEG at quality 85 when a raster transform is required. Initial analysis, suggestions, adjustments and reanalysis use the same job-local v2 cache keyed by original SHA-256 and effective pixel budget. V1 objects remain recognizable for cleanup. Actual UTF-8 JSON bytes, including Base64, regions and revision context, independently enforce the transport limit. Emenda reports `analysis_request_too_large` for an oversized request without reducing pixels or dropping pages. The server shares a 64 MiB in-flight body allowance across both listeners and returns 429 with Retry-After when it is occupied.

The response is `{model,questions:[draft]}`, at most 2 MiB. Each draft accepts optional nullable `questionNumber`: a printed label of 1–64 characters, with no leading/trailing whitespace or Unicode control characters. Missing/null means unknown; unreadable or absent labels should be returned as null, never inferred from array position. Preserve composite labels such as `三、2（1）`. Repeated labels are allowed: they are neither unique identities nor sufficient evidence for grouping. Emenda assigns stable question UUIDs distinct from printed labels after accepting the complete response.

Whole questions may span any supplied pages when wording, layout, diagrams or answer continuity establish they are the same question. All recognizable whole-question groups are returned in worksheet reading order, with at most 32 source-bound regions per group and no fixed worksheet group count. `regions` is authoritative reading order across photos, not source UUID or label order; Emenda crops/Images must follow it. UI part numbers are 1-based; API indices are zero-based. Subjects are 1–9 and outcomes are `correct|incorrect|unknown`. Correct/incorrect requires a visible actual student attempt, independently solved reference, and comparison evidence. Missing attempts, missing reliable references, unclear content or uncertain continuity remain unknown; no synthetic fallback fills those fields. Malformed labels or foreign-source output fail rather than being repaired.

The endpoint forwards cancellation into the existing model call and disables SDK automatic retries. The Emenda client likewise does not retry requests and bounds both request and response bodies. An incomplete generation (including a token cutoff) cannot publish a partial worksheet. Analysis still processes all pages together; verify that the configured `LLM_MAX_OUTPUT_TOKENS` and the selected model's output capacity are sufficient for a dense real worksheet before release. Tests cover a 40-group response, output cutoff, front/back grouping with composite labels and exact region order, missing/null/repeated labels without merging, invalid labels, unknown, missing attempt for confident judgment, foreign sources, malformed provider responses, auth/browser boundaries, disabled configuration, rate limits, and cancellation. No real student images or production model calls are needed for the focused tests.
