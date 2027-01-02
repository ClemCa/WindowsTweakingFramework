# Plugin marketplace

The [WTF CLI](../cli/README.md) uses this Go service for ClemSSO sign-in, author certificates, publishing and discovery. An offline root certifies an online issuer. The issuer binds an author namespace to a public key. Authors keep their private keys, delegate a separate key per plugin and sign releases locally. See [the signing profile](../docs/PluginSigning.md) for the exact bytes, validation rules and trust boundaries.

## Run locally

Use Go 1.27.5 or a compatible later toolchain. From `marketplace/`, run the tests without credentials:

```powershell
go mod verify
go vet ./...
go test ./...
```

The service uses a remote **Turso** database. Put `DB_URL=libsql://…` and `DB_TOKEN=…` on separate lines in `marketplace/.env`, or supply them in the process environment. Keep the token out of URLs. The service loads `.env` from the working directory; existing environment variables take precedence. Git and the Docker build both exclude this file.

`go run . --init-db` creates the [tables and indexes](schema.sql) without setting the marketplace identity. Startup also runs this idempotent step. You can check the connection, schema, binary uploads and transaction rollback with `$env:WTF_TEST_TURSO='1'` and `go test -run '^TestTursoRollback$' -count=1 .` The normal Go and CLI tests use temporary SQLite databases and never load `.env`.

For a **disposable local instance**, use a separate development database. The first server start binds it to the root, PIN secret and identity provider. Register a confidential ClemSSO OAuth client with `openid`, authorization code + PKCE (S256), and the exact callback `http://127.0.0.1:8081/auth/callback`. Set `CLEMSSO_CLIENT_ID` and `CLEMSSO_CLIENT_SECRET` in the local `.env`. Generate the following files once. The commands require new output paths and refuse to overwrite existing keys.

```powershell
go run ./cmd/ca init offline
go run ./cmd/ca issue offline private
go run ./cmd/ca pin private/pin.key
$env:MARKETPLACE_ORIGIN = 'http://127.0.0.1:8081'
go run .
```

`curl.exe -i http://127.0.0.1:8081/healthz` returns `200 OK`. To point the CLI at this instance, set `WTF_MARKETPLACE_URL=http://127.0.0.1:8081` and `WTF_MARKETPLACE_ROOT` to the absolute path of `private/root.pem`. Use separate trust roots for development and production.

## Deploy with ClemPloy

Route `https://wtf-marketplace.clemcastuff.com` to the container. Register `https://wtf-marketplace.clemcastuff.com/auth/callback` as the exact redirect URI for the confidential ClemSSO client with `openid` and PKCE (S256).

Set **five project secrets**: `DB_URL`, `DB_TOKEN`, `CLEMSSO_CLIENT_ID`, `CLEMSSO_CLIENT_SECRET` and `MARKETPLACE_CREDENTIALS_BASE64`. ClemPloy writes `/app/.env` and injects the environment. No file mount is needed with this configuration.

Build `go build -o ca.exe ./cmd/ca` from `marketplace/`. On a protected offline machine, use these commands for a **new** marketplace:

```powershell
.\ca.exe init offline
.\ca.exe issue offline private
.\ca.exe pin private/pin.key
.\ca.exe export private private/.env
```

For an existing deployment run only `export` with the original issuer directory containing `root.pem`, `issuer.pem`, `issuer.key` and `pin.key`, choosing a new output file. In **Projects → Secrets → Import from .env → From File**, select the exported `private/.env` and click **Import .env**. It merges one secret with the other four. Treat the export as a private key: Base64 is reversible. Keep `offline/root.key` off the server and back it up separately. Restrict access to the project and its builders, which also receive project secrets. The Dockerfile does not copy them into the image.

Deploy a fresh container after changing secrets. The server validates configuration, certificates and Turso **before** listening. If ClemPloy reports `connection refused`, check the candidate's startup stderr for missing settings, invalid credentials or a database error. Success logs `Serving marketplace on ...:8080`; verify `GET /healthz` returns 200 and `/plugin/list` returns JSON. `/` is not a health endpoint.

| Setting | Value |
| --- | --- |
| Dockerfile / build context | `marketplace/Dockerfile` / `marketplace` |
| Container port / health check | `8080` behind HTTPS / `GET /healthz` |
| `MARKETPLACE_ORIGIN` | Defaults to `https://wtf-marketplace.clemcastuff.com`. Override with an HTTPS origin without a path or trailing slash. |
| `CLEMSSO_CLIENT_ID` | Confidential client with `${MARKETPLACE_ORIGIN}/auth/callback` registered exactly |
| `CLEMSSO_CLIENT_SECRET` | Required matching ClemSSO secret. Only the server sends it in the token request alongside the PKCE verifier. |
| `CLEMSSO_ORIGIN` | Defaults to `https://sso.clemcastuff.com` |
| `MARKETPLACE_ADDR` | Container `:8080`; local `127.0.0.1:8081` |
| `MARKETPLACE_CREDENTIALS_BASE64` | Single-line `ca export` value. Takes precedence over both file settings; invalid values stop startup. |
| `MARKETPLACE_CA` | File alternative: read-only secret directory, container `/run/secrets/marketplace`; local `private` |
| `MARKETPLACE_PIN_KEY` | File alternative: defaults to `pin.key` under `MARKETPLACE_CA` |
| `DB_URL` | Turso database URL (`libsql://` or HTTPS, without credentials or query parameters) |
| `DB_TOKEN` | Secret with read/write and schema creation access to that database |

The service, CLI and TaskbarHost embed [origin.txt](origin.txt) at build time. To move domains, update that file and the ClemSSO callback, then rebuild. Existing clients can use `WTF_MARKETPLACE_URL` to select the new origin. CLI sessions are scoped to the origin, so users sign in again after a move.

1. If your platform supports read-only secret mounts, you can omit the Base64 setting and mount the four issuer directory files instead. The service refuses to load a directory containing `root.key`.
2. Restrict access with OS permissions or ACLs. The container runs as UID/GID `10001:10001` and needs read access to the secrets and outbound HTTPS to Turso and ClemSSO. No writable data volume is required.
3. Give users the **public** `root.pem` through a trusted distribution channel. Publish its fingerprint independently, e.g. `Get-FileHash -Algorithm SHA512 .\root.pem` over the exact distributed PEM file. Never derive trust from a downloaded plugin.
4. Run one instance so in-memory browser challenges and CLI polls reach the same server. Terminate HTTPS at the proxy, forward `Authorization`, `Cookie`, `Set-Cookie` and `Origin`, disable request/response buffering to disk and allow up to 512 MiB plus 256 KiB for uploads. Apply request rate limits, especially on login and upload routes. Exclude credentials, cookies, request bodies and query strings for `/auth/start` and `/auth/callback` from proxy logs. Keep server time accurate.
5. To rotate the issuer, run `ca issue` into a fresh directory using the same offline root, copy the existing `pin.key` there and re-export the credentials or replace the mounted files. Redeploy. Existing signatures carry their own issuer certificate and continue to verify until expiry.

### Storage and recovery

Turso stores accounts keyed by a digest of the provider and `sub`, session token hashes, PIN verifiers, certificates, revocations, listings, releases, ratings, reports and audit events. The server stages signed files in 512 KiB BLOBs under random upload IDs while hashing the stream. Only the final transaction, after verification, publishes a version and consumes its approval. Failed uploads are discarded; an hourly sweep removes interrupted uploads older than an hour. Range downloads read only the required chunks. Archived files still count toward Turso storage, and downloads consume database reads and transfer.

Back up the whole Turso database, including the chunks. Back up the PIN secret and issuer credentials separately. Restore the data and matching secrets together before starting. The service refuses a different root, PIN secret or identity provider for an existing database. Restoring stale data can resurrect old sessions or lose revocations; reconcile those before reopening access. The service has no automated PIN reset, root migration or moderator UI. Reports are recorded for operator review.

## HTTP interface

Use JSON for requests and responses unless noted. Binary JSON values use standard padded base64. Errors carry `{"error":"…"}`. The server sends `Cache-Control: no-store`. **Session** means `Authorization: Bearer <access_token>`. **PIN** means a session plus an `otc` from `/auth/otc` for the exact route. Input is limited to 256 KiB per request except uploads. Treat readmes, descriptions and reviews as untrusted text.

### Authentication

| Method and path | Request and result |
| --- | --- |
| `POST /auth/login` | `{}` → `login_url`, `device_code`, `expires_in`, `interval`. Open the URL in the browser. Keep the polling credential `device_code` in the CLI. |
| `GET /auth/start?ticket=…` | The first GET within 60 seconds consumes the link, sets an HttpOnly browser cookie and redirects to ClemSSO. Used or expired links return 410. The ten-minute overall login deadline still runs from issuance. |
| `GET /auth/callback` | ClemSSO redirects here with `state` and `code` or denial. The original browser must present its cookie. A successful PKCE exchange and userinfo lookup complete the pending login for the initiating CLI. The browser only displays the result. |
| `GET /auth/status` | `Authorization: Bearer <device_code>` with no query parameters. Poll at the returned interval. Status is `pending`, `denied`, `expired` or `approved`. Only the first successful poll returns credentials. |
| `POST /auth/refresh` | `{"refresh_token":"…"}` → rotated access and refresh tokens. Both previous tokens and any outstanding approval are invalidated. |
| `POST /auth/logout` | `{"refresh_token":"…"}` → end that session. |
| `POST /auth/pin` | Session. `{"pin":"012345"}` on first use; include an `otc` for changes. Invalidates other sessions. |
| `POST /auth/otc` | Session. `{"pin":"012345","operation":"/plugin/publish"}` → `otc`, `expires_in`. |

Approval and refresh responses include `status`, `access_token`, `refresh_token`, `expires_in` (access lifetime in seconds), `author` and `needs_pin`. A login challenge lasts 10 minutes, an access token up to 15 minutes and a session 30 days. Each session has one outstanding approval, valid for five minutes and consumed atomically with the successful change. The PIN is a string of 6–12 digits. Its verifier uses HMAC-SHA-512 with a server secret followed by Argon2id with a random salt. Five failures lock PIN approval across the account for 15 minutes.

### Authors

| Method and path | Request and result |
| --- | --- |
| `GET /author/info?id=example` | Public `id`, `readme`, `certificates`. Omit `id` and use a session to fetch your own profile. |
| `POST /author/info` | Session. Replace your profile `readme` (32 KiB maximum). |
| `POST /author/certify` | PIN. `id`, `keyType: "ML-DSA-87"`, `key`, `proof`, `otc` → `201` with the certificate record. First certification claims the namespace. Repeat with the same key to renew, or a new key to rotate. |
| `POST /author/revoke` | PIN. `key`, `otc` → permanently revoke this author key and withdraw releases signed under it. |
| `POST /author/verify` | Public. `key`, `content`, `signature` → `valid`, `author`, `revoked`, `expires_at`. Checks an author signature against its recorded key and certificate. The CLI sends only the signed delegation for `verify --online`. |

A certificate record contains `id`, `keyType`, `key` (DER SubjectPublicKeyInfo), `issuer` and `certificate` (DER X.509), `expires_at` and `revoked`. The profile holds the latest certificate per key. A maximum of 128 distinct keys, including revoked keys, can be registered per namespace.

### Plugins

| Method and path | Request and result |
| --- | --- |
| `POST /plugin/publish` | PIN. Multipart form: `otc`, optional JSON `metadata` for a new listing, then `plugin` as the last part. The server [verifies the file, namespace and signing key against the publishing account](../docs/PluginSigning.md#publishing). Returns `201` and the release record. |
| `GET /plugin/list` | Public. Optional `filter`, `author`, `api`, `sort_by` (`name`, `id`, `rating`, `published_at`), `sort_order` (`asc`, `desc`), `page` (1-based), `per_page` (default 20, max 100). Returns `items`, `page`, `per_page`, `total`. |
| `GET /plugin/get?id=example.weather` | Public. Latest available release, author, listing metadata and aggregate rating. Optional `version`. |
| `GET /plugin/versions?id=example.weather` | Public. Available releases in descending numeric version order. |
| `GET /plugin/download?id=example.weather` | Public. Signed bytes with `Repr-Digest`, `ETag` and range support. Optional `version`. Verify the downloaded file locally. |
| `POST /plugin/edit` | PIN. `id`, `metadata`, `otc` → replace the listing description and readme. |
| `POST /plugin/delete` | PIN. `id`, `otc`, optional `reason` and `version` → permanently archive a release or the entire listing. |
| `POST /plugin/rate` | Session. `id`, integer `rating` (1–5), optional `comment` (4 KiB). One editable review per account. Authors cannot rate their own plugins. |
| `POST /plugin/report` | Session. `id`, `reason` (1–4096 bytes). The latest report per account and plugin is kept. |

Listing `metadata` contains a `description` (512 bytes) and `readme` (32 KiB). Release records contain the signed metadata plus `file_sha512`, `size`, `author_key` and `plugin_key` fingerprints, `expires_at`, `published_at` and `archived`. Archived, expired and revoked releases are unavailable for download. Reusing an ID/version pair returns `409`, including after withdrawal.
