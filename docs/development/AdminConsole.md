# Admin Console

The built-in console uses ASP.NET Core OpenID Connect with SignaCore or another configured issuer.
Administrators enter at `/admin`. The three navigation entries share an administrator session.

| Page | Operations |
|---|---|
| `/admin` | Browse uploaded worksheets by student ID, open a task to inspect its results and submit analysis hints, delete a task and inspect its cleanup receipt. Confirmed mistakes survive task deletion. |
| `/admin/mistakes` | Search mistakes across callers, inspect answers, reviewer, evidence and images, and delete a mistake with its process logs. |
| `/admin/callers` | Manage caller credentials and extraction-operation grants. |

In **上传任务 → 详情**, **重新分析** reads the complete original worksheet with an empty hint and preserves confirmed records. **修改这道题** takes an instruction for a selected pending record. It can correct the answer, judgment and crops, and retains a correctly answered question in the collection when requested. Both actions reload the published result.
Proposal adoption publishes the stored AI result and accepts only the request key and expected version.

Both registries use exact student IDs, a newest-first order and 20 rows per page.
In a mistake detail, expand **记录信息** to see identifiers and review metadata.
Select a question image, crop or source page to preview it. **查看原图** loads
the original at its native size. Drag with the mouse or swipe to pan. Select **适应窗口**
to fit it again, or use **关闭预览** or Escape to return to the same record.
**返回上传任务** restores the selected student and list page. Bookmarks to `/admin/extractions` redirect to `/admin` with their existing query parameters. On narrow screens, caller credentials are displayed as labeled records.

## Configuration

All keys live under `Emenda:Admin` (environment form `Emenda__Admin__*`,
wired through `start.sh`):

| Key | Required | Purpose |
|---|---|---|
| `Emenda:Admin:Oidc:RoleClaim` | no | ID-token role claim name, such as `role` (default) or `roles`. |
| `Emenda:Admin:Oidc:Authority` | yes | Provider issuer URL, including its tenant or realm path where applicable |
| `Emenda:Admin:Oidc:ClientId` | yes | Confidential web application's registered client ID |
| `Emenda:Admin:Oidc:ClientSecret` | yes | The application's client secret |
| `Emenda:Admin:Oidc:RedirectUri` | yes | Exact callback, `<origin>/admin/auth/oidc/callback` |
| `Emenda:Admin:RequiredRole` | no | Case-sensitive ID-token role value. Defaults to `admin`. |
| `Emenda:Security:DynamicCallers:Path` | no | Legacy import path (the official image sets `/app/data/emenda-callers.json`) |

Emenda accepts HTTP and HTTPS URLs. `Authority` determines whether discovery requires
HTTPS. `RedirectUri` determines the `Secure` flag on the session, correlation and nonce
cookies. Existing trusted LAN installations can keep their HTTP URLs. HTTP traffic is
unencrypted, so use HTTPS outside a trusted network.

Register `<origin>/admin/auth/oidc/logout/return` at the provider. Emenda derives it from
the configured callback origin, including any non-default port. `start.sh` rejects incomplete
OIDC credentials. When OIDC is omitted the public API keeps running, `GET /admin`
shows the not-configured card and every `/admin/auth/oidc/*` endpoint answers a
fixed 503.

### Registering a standard OIDC provider

Register a confidential web client with authorization code,
PKCE S256, and the `openid profile` scopes. Configure its issuer, client ID and
secret. Register the exact login and logout URLs, including scheme and port. Configure the provider
to emit the required administrator role in the signed ID token for this client.
Set `EMENDA_ADMIN_OIDC_ROLE_CLAIM=roles` if the issuer emits a `roles` array.
When terminating HTTPS at a reverse proxy with `start.sh`, set
`EMENDA_FORWARDED_HEADERS=true`. Have the proxy overwrite `X-Forwarded-Proto`
and restrict direct access to the HTTP listener so the host sees the public
HTTPS scheme when issuing the antiforgery cookie.

The ASP.NET Core OIDC handler validates the provider response. Emenda checks the role
before issuing a 30-minute server-side session. Logout ends that session and uses
the discovered end-session endpoint with the saved ID token hint and registered return URI
when the provider offers RP-initiated logout.

### Registering SignaCore

Register in this order (see the [SignaCore hosted-login guide]):

1. Create a **Confidential** application (`POST /api/admin/apps`); keep the
   one-time secret.
2. Set the application's access-token audience mode to `PerApplication`.
3. Register `RedirectUri` and the derived logout return URL.
4. Enable the authorization code flow and grant `openid profile`.
5. Verify the required role in this client's signed ID token. SignaCore includes
   `role=admin` for a bootstrap administrator signing in with a password.

**Upgrading from the SignaCore SDK.** Existing application credentials and registered
URLs still apply. Users sign in again after the host restarts. A role supplied only
in an access token no longer grants console access. Check the ID-token role name
and value before rollout. The standard end-session redirect carries an ID token hint
through the browser. Keep query strings out of access logs for this route.

[SignaCore hosted-login guide]: https://github.com/philfanzhou/SignaCore/blob/main/docs/integrations/HostedLogin.md

## Scoped product callers

Emenda registers the named ServiceMantle.ApiKey scheme. Accept exactly one X-Api-Key or X-Emenda-Api-Key header on the existing product surface. Authentication uses the same effective registry, expiry, disable and revocation state with either header. Requests with duplicate credentials, expired or disabled keys, or the same key assigned to multiple identities are rejected (401). Missing operation grants return 403. Store outages fail closed (503). Use TLS in transit and suppress credential headers at proxies.

The existing admin session and CSRF protection apply. POST /admin/api/callers accepts a unique name, optional note, scopes array and optional expiresAt (ISO 8601 timestamp with offset). New entries default to zero grants. A duplicate live name returns 409. Use the rotate operation for an existing identity. PUT /admin/api/callers/{name} accepts a complete scopes array or an expiration update. Omission preserves the field, an empty scopes array revokes all grants, and a null expiresAt clears expiry. The UI exposes these operations under caller permissions. Rotation preserves grants, expiry and enabled state.

| Grant | Access |
|---|---|
| product.access | Existing product surface, excluding the dedicated review adapter and privileged extraction operations |
| extraction.operate | Cross-caller extraction operations, requires product.access |
| review.read | Review context, list, page and admission lookup |
| review.write | Native review save |
| review.tasks | Review tasks, lease and feedback operations |
| mistake.collect / mistake.recrop / mistake.sync | Admit, replace the crop or synchronize the existing question, respectively |

Use a separate review adapter application. Never give the shared portal product key review privileges. The reserved compatibility grant cannot be assigned. Static configuration entries use the existing Name and ApiKey plus optional Enabled (default true), Scopes and ExpiresAt. Keep caller names unique, including case variants. A static credential rotated into the dynamic registry preserves its enabled state and expiry. Omitted scopes on a preexisting caller retain its legacy behavior including the separate X-Material-Review check. The explicitly selected adapter requires scopes and cannot use product.access. See [target binding and rollout](../Integration/Marking.md#credential-rollout).

The existing registry document stays at version 3 until it contains granular grants or an expiry. Such writes use version 4, in the same JSONB column and revision transaction. A v3-only reader refuses this document. Upgrade all readers and writers before enabling scoped entries. For application rollback, keep the new Emenda reader with the old client credentials and turn off the new client path. Never reinstall a v3-only reader against v4 or restore an obsolete authorization snapshot. MCP credentials remain separate and require an active product owner. Student assertion checks are unchanged. Remove duplicate key assignments before enabling the new reader.

## Caller credentials

Caller names are case-insensitive. When a dynamic store is configured, its
records override same-name static configuration, including disabled records
and deletion tombstones. This covers every configured key under the same name.
A stale rotation cannot recreate a deleted caller or replace a newer credential. Without a configured dynamic path, authentication
continues to use static configuration only.

- **Static configuration** — `Emenda:Security:Callers` (appsettings/env).
  The console lists untouched entries as configuration-sourced and does not
  reveal their keys. Disable/delete of an untouched configuration entry
  returns **409**: change deployment configuration, or rotate it into a
  dynamic credential first. Rotation immediately replaces the static key.
- **Dynamic registry** — PostgreSQL `emenda_security.registry` in the configured Emenda database. Dynamic overrides include disabled entries and durable deletion tombstones. Explicit creation can reuse a deleted name with a fresh key and no operations grant. A deletion also revokes all standalone MCP keys for that caller.

### First bootstrap and recovery

The official image sets `Emenda:Security:DynamicCallers:Path` to `/app/data/emenda-callers.json`. Keep this setting after migration. Empty means static-only on installations that have never enabled the registry. The service refuses to ignore an existing registry.

1. Stop previous writers. Mount the original version 1 or 2 file for the first start. Only a **new installation** should use `./start.sh --init-callers`. Invalid or missing input blocks the initial import, including authentication with static keys. The database role needs schema creation rights on first start.
2. Startup takes a transaction-scoped lock and imports all overrides, operations grants, creator and timestamps, tombstones and MCP bindings together. The singleton JSONB document (version 3 for legacy grants, version 4 for explicit scopes or expiry) and its revision form the atomic write boundary. Subsequent starts ignore the file even when every credential has been revoked. Inspect the console and test one permitted and one denied request. Keep the original plaintext file private during rollback validation. It receives no updates. Retire it after acceptance.
3. Back up the **whole database**, including `emenda_security`, with object storage. Protect the database as sensitive data. Never restore only public tables. In a recovery, isolate traffic and restore both stores before starting Emenda. Verify the registry exists. Read `SELECT configured_names FROM emenda_security.registry` before startup to recover the last configured static names. Recreate deployment credentials under those exact names and replace database, object store, OIDC and service credentials, assertion trust pairs and upstream secrets. Configure the same issuer role policy. Refresh matching clients. No original caller file or application encryption key is required.
4. Dynamic credentials and standalone MCP tokens are stored as SHA-256 digests. Existing clients can still authenticate with retained tokens. When lost, rotate each credential in the console and securely distribute the one-time result. Rotation retains the caller name, enabled state and extraction operations grant. Standalone MCP rotation retains its ID, caller, student and label. Gateway-only installations manage device grants in the User Portal. Reconcile any revocations after the snapshot before reopening traffic.
5. Rolling back to a file-backed binary requires a matching pre-cutover snapshot and reconciliation of subsequent rotations and revocations. Never use stale credentials for a live rollback.

### Runtime operations

Each read checks the committed registry. Conditional updates reject concurrent changes instead of overwriting revocations. Reload before retrying a failed write. A missing row or invalid registry blocks access. Never initialize over damaged state.

Console operations (unsafe methods require CSRF; the fixed session cookie
never leaves the browser's cookie jar):

| Action | Endpoint | Effect |
|---|---|---|
| List (masked keys) | `GET /admin/api/callers` | effective, non-deleted callers: name, masked key, source, state, `canOperateExtractions`, note |
| Create | `POST /admin/api/callers` | generates a 64-character random hexadecimal key, shown **once**; explicitly recreates a deleted name with a new key |
| Reveal | `GET /admin/api/callers/{name}/secret` | 409 for digest-only and configuration entries. Rotate instead |
| Rotate | `POST /admin/api/callers/{name}/rotate` | existing caller only; new key revokes the previous one; static entries become dynamic overrides; disabled entries stay disabled |
| Enable/disable | `PUT /admin/api/callers/{name}` | dynamic entries only; disabling never reactivates their static predecessor |
| Grant/revoke extraction operations | `PUT /admin/api/callers/{name}` | dynamic entries only; send `{"canOperateExtractions":true}` or `{"canOperateExtractions":false}` |
| Delete | `DELETE /admin/api/callers/{name}` | dynamic entries only; persists a tombstone so neither the removed key nor its static predecessor matches |

A failed persistence operation returns 503 and does **not** publish the
requested credential change. The last successfully committed state stays
active; do not treat a failed rotate/disable/delete response as revocation.

In the caller console, use **更多** → **授予试卷运维权限** / **撤销试卷运维权限**.
Granting allows the key to list and delete extraction jobs across callers through
the machine operations routes. Static callers must first be rotated into dynamic
credentials. Grant changes apply on the next request; disabling a caller blocks
its key, rotation preserves its grant, and recreating a deleted caller starts
without a grant. A key shared by multiple effective callers never confers
operations access.

## Remote agent access

Open **MCP 密钥** for an enabled, unexpired product caller. Issuance, standalone MCP access and pairing require current product access. A review adapter cannot act as a product even if a legacy or product grant is configured for its reserved name. Confirm the exact student ID and label before
issuing a key. Copy it immediately. The console can revoke this key independently.
Share the public `/setup` link separately from the key. Never include a credential in
the link or a chat message. The public page cannot issue, accept or recover a key.
The [MCP integration guide](../Integration/MCP.md) covers access scope and client setup.

| Action | Endpoint | Result |
|---|---|---|
| List | `GET /admin/api/callers` | Each caller's `mcpKeys` includes ID, label, student ID and creation time. A missing dynamic store makes key management unavailable. |
| Issue | `POST /admin/api/mcp-keys` | Submit `caller`, `studentId` and `label`. Returns `data.id` and the one-time `data.token`. |
| Rotate | `POST /admin/api/mcp-keys/{id}/rotate` | Replaces the token, retaining its grant. Returns the new token once. |
| Revoke | `DELETE /admin/api/mcp-keys/{id}` | Returns 204 on success. The key stops working on the next request. |

All mutations require the admin session and CSRF protection. The registry stores only a digest of each random MCP key alongside its grant.

## Student search in the admin workspace

Set `EMENDA_STUDIA_BASE_URL` to the internal Studia HTTP(S) origin and `EMENDA_STUDIA_ADMIN_DIRECTORY_KEY` to the dedicated random secret provisioned by Studia (`STUDIA_ADMIN_DIRECTORY_EMENDA_API_KEY`). Use a 32–4096 character printable ASCII token without spaces. The corresponding settings are `Emenda:Admin:StudentDirectory:BaseUrl` and `ApiKey` under the same section. Use HTTPS on untrusted networks.

The signed-in console searches names via `GET /admin/api/students/search?q=…&page=1`. Emenda sends the key only to the configured Studia management integration endpoint. Each page contains up to 20 IDs, names and grades. Choose a student to load uploads or mistakes. The exact-ID option also works for historical IDs and when the directory is unavailable. Existing student-filtered links open directly.

## Security properties

- The opaque `emendaAdminSession` cookie identifies a server-side session. The client
  secret stays on the host and administrators enter their password at the issuer.
- Emenda requires the configured role in the signed ID token before creating a session.
- Session-authenticated unsafe methods require the antiforgery pair
  (`emendaAdminCsrf` cookie + `X-CSRF-TOKEN` header); a missing pair answers
  a fixed 403, an expired session a fixed 401.
- The console page sends `Cache-Control: no-store`; created keys are shown
  once and never persisted in the browser.

The admin pages call logout with `fetch`. The host clears its local session and
returns `200 {"logoutUrl":"..."}` so the browser can navigate to the issuer's
end-session endpoint at the top level. The issuer returns the browser to the
registered `/admin/auth/oidc/logout/return` callback. A one-time return from the
initiating browser lands on
`/admin?authResult=signedOut`. If provider logout is unavailable, the host
returns `200 {"outcome":"local_only","logoutUrl":null}`.

The extraction workspace generates UUID v4 request keys with
`crypto.getRandomValues`, which also works over HTTP on a trusted LAN. No insecure random source is used.


## Testing

With Node.js, `playwright-core` on the Node module search path and its Chromium
installed (or `CHROMIUM_PATH` pointing to a Chromium executable), run
`node --test script/verification/admin-preview.cjs script/verification/admin-student-picker.cjs`. The browser regression
exercises original-image load failure and retry, scrolling, fit-to-window,
both dismissal controls and focus restoration at desktop and phone widths.

`AdminConsoleEndpointTests`, `DynamicCallerStoreTests` and
`ProductCallerAuthenticationTests` cover the unconfigured console, real
session/CSRF boundary with seeded tickets, product API activation/revocation,
version 1 override compatibility, rotation/disable/deletion across fresh store
and host instances, deletion tombstones, failed-write consistency, and explicit
503 responses without static fallback for missing/corrupt state. Missing-file
and complete-volume loss tests also assert that management cannot bootstrap
over lost revocations. Tests pin direct-edit/repair restart requirements.
OIDC tests use local discovery, signing keys and a token endpoint
to exercise the authorization code exchange, role gate, CSRF enforcement and
logout with an ID token hint over both HTTPS and trusted-LAN HTTP.
