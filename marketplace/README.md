# Plugin marketplace

Go 1.26 service for the [WTF CLI](../cli/README.md). Only the health check is implemented. The interface, API contracts and storage design are open.

## Run locally

From `marketplace/`:

```powershell
go test ./...
go vet ./...
go run .
```

`curl.exe -i http://127.0.0.1:8081/healthz` returns `200 OK`. Set `MARKETPLACE_ADDR` to override the listener. Port 8081 leaves 8080 available for the [core update server](../update-server/README.md).

## Deploy with ClemPloy

| Setting | Value |
| --- | --- |
| Dockerfile | `marketplace/Dockerfile` |
| Build context | `marketplace` |
| Container port | `8080` behind HTTPS |
| Health check | `/healthz` |

The skeleton needs no secrets or persistent volume.

## Feature checklist

### Accounts and authors

- [ ] `wtf login`: open ClemSSO in the browser, bind approval to the initiating CLI session, and handle denial, expiry and cancellation.
- [ ] Create and confirm a security PIN in the CLI on first use. Require fresh PIN confirmation for publishing, key changes and recovery. Limit retries and keep PINs and tokens out of logs.
- [ ] Support session renewal, sign-out and revocation.
- [ ] Claim a unique author namespace, enforce reserved names and check ownership of plugin IDs.
- [ ] Verify control of the author's public key and certify its association with the namespace. Support renewal, key rotation, revocation and account recovery.

### Publishing and distribution

- [ ] Register plugin metadata, permissions, runtime requirements and compatible framework versions.
- [ ] `wtf publish`: stage a signed artifact, check publisher authorization, verify the certificate chain and payload integrity without executing the plugin, then confirm publication with the PIN.
- [ ] Publish immutable versioned artifacts and metadata together. Reject conflicting uploads, bound upload sizes and clean up interrupted transfers.
- [ ] Support catalog search, author and plugin details, release history, compatibility filtering and downloads with integrity information.
- [ ] Handle abuse reports, withdrawn releases and compromised keys. Record administrative and publishing actions.
- [ ] Protect signing credentials, back up persistent data and test recovery.

### Offline CLI responsibilities

- [ ] `wtf sign`: the author delegates a plugin key and signs releases locally. Keep both private keys with the author. The marketplace certifies the author only.
- [ ] `wtf verify`: verify the embedded author certificate, plugin delegation and release signature offline using only the cached marketplace root. Define how clients learn about revocations when online.
