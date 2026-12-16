# AI Tutor worksheet integration

Deploy the AI Tutor provider with streamed worksheet originals before this sender. Requests use authenticated UTF-8 NDJSON: one manifest carrying grade, revision and ordered page dimensions, followed by one JSON object per original page. Allow up to 30 JPEG/PNG pages of 15 MiB each plus their base64 and metadata on this private route. AI Tutor orients images and allocates the worksheet model pixel budget. Retrying, revising and reanalyzing read the same verified source bytes. Existing private preview objects remain eligible for cleanup. For rollback, revert the sender first.

## Runtime configuration

Inject provider secrets through runtime configuration, not source control or browser code:

- `EMENDA_ANALYSIS_KEY`: independent service key, 32–256 characters, sent by Emenda in `X-Emenda-Analysis-Key`. Do not reuse login keys.
- `QUESTION_INTAKE_MODEL`: ID of an existing enabled vision-capable model profile. This reuses AI Tutor's current router, model settings, quotas, call metadata, and rate limits; it introduces no model SDK or alternate-model fallback.

The feature remains unavailable unless both settings are configured and the selected model is currently enabled. Existing private-listener and compatibility-listener source restrictions remain in effect. Browser `Origin` and `Sec-Fetch-Site` requests are rejected. Do not expose the private endpoint directly to browsers or public networks. If using the compatibility listener, retain its explicit source allowlist and existing bind restrictions.

Configure both upstreams on Emenda. Inject the two credentials at deployment time.

```json
{
  "Emenda": {
    "Extraction": {
      "TutorBaseUrl": "http://127.0.0.1:8787",
      "TutorApiKey": "<injected AI Tutor key, 32 to 256 characters>",
      "OperationTimeoutSeconds": 600
    }
  },
  "Mistake": {
    "Layout": {
      "BaseUrl": "https://layout.example.internal",
      "ApiKey": "<injected layout key>"
    }
  }
}
```

Omit all four upstream inputs for a deployment without analysis. Partial configuration fails startup. `TutorBaseUrl` is an operator-controlled HTTP(S) origin, never a caller-supplied URL; it cannot contain userinfo, path, query, or fragment. Restricted LAN HTTP is supported; use TLS over untrusted networks. Register the typed client with its redirect-disabled `CreateHandler()` and an infinite `HttpClient.Timeout`, allowing its own operation timeout to govern cancellation. Neither side logs the service key or analysis content.

## Wire contract and behavior

The manifest gives the original page sizes in submission order. Each following JSON line carries one source UUID, JPEG/PNG data URL, original width and height, and normalized proposed regions. AI Tutor verifies the encoded images, applies EXIF orientation and the 147,456,000-pixel model budget to this selection, and passes the prepared sizes and unchanged region coordinates to the model. A new revision reads the selected originals again. Response JSON is limited to 2 MiB.

The response is `{model,questions:[draft]}`, at most 2 MiB. Emenda assigns stable question UUIDs after accepting the complete response.

Whole questions may span any supplied pages when wording, layout, diagrams or answer continuity establish they are the same question. All recognizable whole-question groups are returned in worksheet reading order, with at most 32 source-bound regions per group and no fixed worksheet group count. `regions` is authoritative reading order across photos, independent of source UUID order; Emenda cuts the question's one picture in this order. UI part numbers are 1-based; API indices are zero-based. Subjects are 1–9 and outcomes are `correct|incorrect|unknown`. Correct/incorrect requires a visible actual student attempt, independently solved reference, and comparison evidence. Missing attempts, missing reliable references, unclear content or uncertain continuity remain unknown; no synthetic fallback fills those fields. Foreign-source output fails rather than being repaired.

A question may include `composition: { "rows": [[0], [1, 2]] }`: these zero-based indices address this question's `regions` and must cover each region exactly once. Omit the field for vertical reading order. The optional layout controls only the question's one stored picture, never the source geometry or region order.

The endpoint forwards cancellation into the existing model call and disables SDK automatic retries. The Emenda client likewise does not retry requests and bounds both request and response bodies. An incomplete generation (including a token cutoff) cannot publish a partial worksheet. Analysis still processes all pages together; verify that the configured `LLM_MAX_OUTPUT_TOKENS` and the selected model's output capacity are sufficient for a dense real worksheet before release. Tests cover a 40-group response, output cutoff, front/back grouping with exact region order, unknown, missing attempt for confident judgment, foreign sources, malformed provider responses, auth/browser boundaries, disabled configuration, rate limits, and cancellation. No real student images or production model calls are needed for the focused tests.
