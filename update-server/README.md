# Core update server

Go 1.26 service for Windows Tweaking Framework core updates. It uses
the standard library and a directory of signed releases. There is one stable
stream per architecture (`x64`, `arm64`). The host decides when to check,
prompt and restart. The publishing tool is for release maintainers only.

## Deploy with ClemPloy

Connect the GitHub project with these settings:

| Setting | Value |
| --- | --- |
| Repository / branch | `ClemCa/WindowsTweakingFramework` / `main` |
| Dockerfile path | `update-server/Dockerfile` |
| Build context | `update-server` (also the default for this Dockerfile) |
| Container port | `8080` (HTTP behind ClemPloy's HTTPS domain) |
| Health check | `/healthz` (200 even before the first upload) |

Set these project secrets before starting the container:

- `UPDATE_PUBLIC_KEY_BASE64` (required): Base64 of the entire public PEM file,
  including its header and footer. This takes precedence over `UPDATE_PUBLIC_KEY`.
- `UPDATE_UPLOAD_SECRET` (optional): a random bearer token shared with the
  publishing job. Leave it unset for read-only operation.

On the signing machine, run this from `update-server` to create a **new**
production key pair once. If you already have one, run only the last line
with your existing public key path.

```powershell
go run ./cmd/publish keygen "$HOME/wtf-signing.key" "$HOME/wtf-public.pem"
[Convert]::ToBase64String([IO.File]::ReadAllBytes("$HOME/wtf-public.pem"))
```

Paste the printed value into `UPDATE_PUBLIC_KEY_BASE64`. Keep the private
key on the signing machine. Use the same key across deployments: the server
verifies all existing releases on startup.

ClemPloy maps the image's `/data/releases` volume to persistent project
storage. Keep that mount and the default container `UPDATE_ROOT` unchanged.
Back up this volume separately. Deploying a new image updates the service;
use [authenticated uploads](#optional-authenticated-uploads) to publish core builds.

## Try it locally

From the repository root on Windows, with Go 1.26 and the .NET 10 SDK:

```powershell
dotnet publish TaskbarHost -c Release
$build = (Resolve-Path TaskbarHost\bin\Release\net10.0\publish).Path
Set-Location update-server
go vet ./...

$demo = New-Item -ItemType Directory -Path (Join-Path $env:TEMP ([guid]::NewGuid().ToString()))
$env:UPDATE_ROOT = "$demo\releases"
$env:UPDATE_PUBLIC_KEY = "$demo\public.pem"
go run ./cmd/publish keygen "$demo\private.key" $env:UPDATE_PUBLIC_KEY
Compress-Archive -Path "$build\*" -DestinationPath "$demo\core.zip"
'Local test build' | Set-Content "$demo\notes.txt" -Encoding ASCII
go run ./cmd/publish "$demo\private.key" $env:UPDATE_ROOT 1.0.0 x64 "$demo\core.zip" "$demo\notes.txt"
go run .
```

In another terminal:

```powershell
curl.exe -i "http://127.0.0.1:8080/v1/releases/latest?arch=x64"
curl.exe -I "http://127.0.0.1:8080/v1/downloads/1.0.0/x64"
```

The example assumes an x64 build at version 1.0.0. Use the actual build's
architecture and version when publishing. Stop the service with Ctrl+C.
The demo key is disposable; keep it separate from production keys.

## Publishing and deployment

To support **Settings → CLI** downloads, include `wtf.exe` at the root of
the signed ZIP. Build the matching [CLI](../cli/README.md) with `bun run compile`
in `cli/`, then run `dotnet publish TaskbarHost -c Release -p:IncludeCli=true`
from the repository root before packaging. Use a clean publish directory.
The host can extract just the CLI from this archive without activating a core
update. Core updates that bundle it also refresh an existing managed CLI.

1. On a protected signing machine, run `go run ./cmd/publish keygen PRIVATE PUBLIC`
   once. Keep the unencrypted PKCS#8 private key outside the repository and
   web server, with restricted filesystem permissions. Pin the public key
   (PEM SubjectPublicKeyInfo) in the host and give the server a copy.
2. Run `go run ./cmd/publish PRIVATE ROOT VERSION ARCH ZIP NOTES` for each
   build. Use `major.minor.patch`, a ZIP with `TaskbarHost.exe` at its root,
   and a UTF-8 release notes file. The publisher checks the host entry exists;
   the release pipeline is responsible for matching the build to its label.
   The publisher stages the files and renames the completed directory into
   `ROOT/<version>/<arch>/`. It refuses to overwrite a release.
3. For manual deployment, copy complete release directories to the server. Give the service read-only
   access. Build with `go build .` and run behind an HTTPS reverse proxy.
   Defaults: `UPDATE_ADDR=127.0.0.1:8080`, `UPDATE_ROOT=releases`,
   `UPDATE_PUBLIC_KEY=public.pem`. Relative paths use the working directory.
4. Restart after manual copies. At startup the service checks every manifest
   signature, path, archive size and SHA-256 digest. A failed check prevents
   startup. It indexes metadata in memory and streams ZIPs from disk on demand.
   Keep published files immutable and retain older versions for pending downloads.

## Optional authenticated uploads

Set `UPDATE_UPLOAD_SECRET` in the server environment before starting the service
and grant it write access to `UPDATE_ROOT`. An absent or empty secret disables
the route. Use a random secret (e.g. 32 random bytes encoded as hex), separate
from the signing key. Supply it to the publishing job through a secret store.
Use HTTPS, redact Authorization headers in logs and configure the reverse proxy
to allow PUT requests up to 514 MiB. Use one server process per release root.

After signing locally as above, send the three files to
`PUT /v1/releases/{version}/{arch}` as multipart form data. Example with
PowerShell 7 on the publishing machine:

```powershell
$release = Join-Path $env:UPDATE_ROOT '1.0.0/x64'
$form = @{
    'manifest.json' = Get-Item "$release/manifest.json"
    'manifest.sig'  = Get-Item "$release/manifest.sig"
    'core.zip'      = Get-Item "$release/core.zip"
}
Invoke-WebRequest -Method Put -Uri 'https://updates.example.com/v1/releases/1.0.0/x64' `
    -Headers @{ Authorization = "Bearer $env:UPDATE_UPLOAD_SECRET" } -Form $form
```

The server stages uploads, verifies the signature, version, architecture,
ZIP length and digest, then publishes the release immediately (201). Older
versions remain available without lowering `latest`. Limits: 512 MiB ZIP,
1 MiB manifest, 128-byte signature, 10 minutes per request. Errors: 400 invalid
request, 401 missing or incorrect secret, 409 already published, 413 too large,
422 verification failed. Public downloads and checks require no secret.

## HTTP contract

| GET or HEAD | Result |
| --- | --- |
| `/v1/releases/latest?arch=x64` | Highest numeric stable version for this architecture |
| `/v1/releases/1.0.0?arch=x64` | Specific signed manifest |
| `/v1/downloads/1.0.0/x64` | ZIP, with byte-range support |

Missing or unsupported manifest architecture returns 400. An unpublished
release or architecture with no builds returns 404.

Manifest fields (illustrative values):

```json
{
  "version": "1.0.0",
  "arch": "x64",
  "notes": "Local test build",
  "size": 12345678,
  "sha256": "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef",
  "download": "/v1/downloads/1.0.0/x64"
}
```

The client must verify `X-Manifest-Signature` (standard Base64, ECDSA P-256,
SHA-256, DER) against the **exact response body bytes** with its pinned key
before interpreting the JSON. In .NET use `ECDsa.VerifyData` with
`DSASignatureFormat.Rfc3279DerSequence`. Preserve that header and body through
the proxy. Reject mismatched architectures, versions at or below the installed
version and unexpected download paths. Fetch from the same HTTPS origin and
verify both byte count and SHA-256 before extraction.
