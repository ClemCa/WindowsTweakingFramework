# Plugin signing

The [CLI](../cli/README.md#verify-a-download) can verify an individual plugin without an installed framework or a network connection. The only trust anchor is the marketplace root certificate that the user or distributor supplies independently. The [marketplace](../marketplace/README.md) never receives the author's or plugin's private key.

## Trust and algorithm choice

| Key | Where it lives | What it signs |
| --- | --- | --- |
| Marketplace root | Offline | Issuing CA certificates |
| Marketplace issuer | Server | Author certificates after ClemSSO, PIN approval and proof of key possession |
| Author | Author's device | Delegation of one plugin ID to one plugin public key |
| Plugin | Author's device | Release metadata containing the file digest |

Version 1 uses **ML-DSA-87** throughout and **SHA-512** for release digests and fingerprints. ML-DSA is standardized in [NIST FIPS 204](https://csrc.nist.gov/pubs/fips/204/final). The choice of parameter set follows the software-signing guidance in the [December 2026 NSA advisory](https://media.defense.gov/2026/Dec/01/2004039413/-1/-1/0/CSA_Immediate_Actions_Push_Toward_PQC.PDF). See also [NIST's transition guidance](https://csrc.nist.gov/pubs/ir/8547/final). This is an algorithm choice, without a claim of module validation or government certification.

The Go service uses `crypto/mldsa` and `crypto/x509`, the Bun CLI uses `node:crypto`, and TaskbarHost uses Bouncy Castle for Windows versions without native ML-DSA support. All use pure ML-DSA with the empty native context and explicit message prefixes. Version 1 accepts a single algorithm. Adding another algorithm requires a new profile with an explicit verification policy. The release format is independent of HTTPS and the algorithms used by ClemSSO.

### Certificates

Certificates and SubjectPublicKeyInfo use [RFC 9881](https://www.rfc-editor.org/rfc/rfc9881.html), OID `2.16.840.1.101.3.4.3.19` with absent parameters. The root is a single PEM certificate. The embedded chain contains exactly two DER certificates. All four keys must be distinct. The X.509 v3 certificates have exactly two critical extensions, Basic Constraints and Key Usage. The only extended key usage is code signing. Each subject contains only the specified common name.

| Subject | Basic constraints | Key usage | Lifetime from issuance |
| --- | --- | --- | --- |
| `WTF Marketplace Root` | CA, path length 1 | Certificate signing | 10 years |
| `WTF Marketplace Issuer` | CA, path length 0 | Certificate signing | 2 years |
| Author namespace, e.g. `example` | End entity | Digital signature | 1 year, capped by issuer expiry |

The issuer is signed directly by the pinned root, and the author certificate directly by the issuer. The author namespace is the first component of the plugin ID: `example` can sign `example.weather` and `example.tools.clock`. A namespace starts with a lowercase ASCII letter, uses lowercase letters, digits or hyphens, and is at most 63 characters. `core`, `wtf`, `marketplace` and Windows device names are reserved.

An ID has at least two dot-separated components. Each starts with a lowercase ASCII letter and contains only lowercase ASCII letters, digits and hyphens. The complete ID is at most 128 characters for display plugins and 64 for desktop plugins, matching the desktop host's registration limit. Plugin names use 1–64 ASCII letters, digits, spaces, underscores or hyphens, start with a letter, end with a letter or digit and exclude Windows device names.

## Version 1 wire format

In the formulas below `H` means lowercase hex SHA-512 of the indicated **bytes**, `B` means standard padded base64 without line breaks, and `\n` means one LF byte. Sign each UTF-8 message exactly as written, with no trailing newline. Public keys are DER SubjectPublicKeyInfo; certificates are DER. Signatures are the raw ML-DSA-87 signature bytes.

**Enrollment.** The CLI signs this message with the author key. `otc` is the single-use PIN approval for `/author/certify`. The issuer checks the proof before binding the namespace.

```text
WTF/1/certify\nH(root)\nauthorID\nB(authorPublicKey)\notc
```

**Delegation.** The author signs the following message. The two certificate fingerprints bind this authorization to a specific chain. The plugin key can be replaced by issuing a new delegation.

```text
WTF/1/delegation\nH(issuer)\nH(authorCertificate)\npluginID\nB(pluginPublicKey)
```

**Release.** The plugin key signs the following message. `metadata` is compact UTF-8 JSON with exactly these fields in this order. The example uses a placeholder digest.

```text
WTF/1/release\nH(delegationSignature)\nmetadata
```

```json
{"id":"example.weather","name":"Weather","version":"1.0.0","format":"exe","runtime":"","permission":"display","api":1,"sha512":"<128 lowercase hex digits>"}
```

`sha512` covers every original byte, including existing PE overlays. `version` has three decimal components of 1–9 digits each, with no leading zeroes except `0`. `api` is an integer from 1 to 1,000,000. `permission` is `display` or `desktop`. For `exe` and `dll`, `runtime` is empty. A bundled `mjs` release is display-only, has `runtime` set to `node` or `bun`, and begins with `#!/usr/bin/env <runtime>` followed by LF. The CLI requires a bundled release because the signature covers a single file.

**Envelope.** Serialize the following object using compact JSON, in this order, with the metadata object in place of `…`:

```text
{"issuer":"B(issuer)","certificate":"B(authorCertificate)","key":"B(pluginPublicKey)","delegation":"B(delegationSignature)","metadata":…,"signature":"B(releaseSignature)"}
```

Append these bytes to the original file:

```text
\n// WTF-SIGNATURE-V1 B(envelopeJSON)\n
```

The two LF bytes are part of the trailer. The trailer is bounded to 96 KiB, and the complete file to 512 MiB. It is an overlay on a Windows PE or a trailing comment in a module. A verifier rejects a second marker in the final 192 KiB, noncanonical base64 or JSON, missing fields and trailing data. The [Go service](../marketplace/internal/signing/release.go), [Bun CLI](../cli/src/signing.ts) and [host verifier](../TaskbarHost/PluginSignature.cs) share [an integration test](../cli/src/marketplace.test.ts).

## Publishing

The marketplace stages uploads privately. It verifies the certificate chain, delegation for the exact plugin ID, release signature and payload digest without running the plugin. These checks apply even when a publisher sends the file directly to the API.

Before making a release available, the [publish transaction](../marketplace/publish.go) rechecks the session and one-time PIN approval. The signed plugin ID must be in the account’s namespace, and the verified author key must match an active key registered to that account. Both the embedded certificate and the registration must be unexpired. For example, Bob cannot publish Alice’s signed `alice.weather` with his own account. Alice can publish a file she signed offline before renewing the same key, while its original certificate is still valid.

## Installation and updates

[TaskbarHost](UsingTaskbarHost.md#install-and-update-plugins) verifies a release before probing an independent executable, inspecting a managed declaration or loading a plugin. It checks the ID, name, API and permission against the plugin declaration. The signed version is authoritative. A C# bundle passes its original EXE to the installer; the installer extracts the entry assembly from the verified bytes. Marketplace and file installations use the same flow.

The installer compares the complete SHA-512 fingerprints of both public keys against the accepted build for that ID. A changed author key, plugin key or both require confirmation with the old and new fingerprint prefixes. Renewing a certificate on the same key preserves continuity. A changed permission to Desktop requires desktop approval. A declined or failed activation leaves the previous trust record in place.

The standard-user host records the verified identity and SHA-256 of the installed entry in `App\Installed`. The runtime’s settings only select installed IDs and whether to start them. Startup and re-enabling check the installed bytes against the recorded hash; they do not contact the marketplace or repeat certificate expiry checks. Revocation affects future online installs and downloads. Disable an already installed plugin if its key becomes untrustworthy.

## What verification establishes

`wtf verify` checks the current validity of the chain, namespace, author delegation, signed metadata, file header and full payload digest without loading the plugin. It also checks the filename extension. The signed permission and identity are the author's declarations. Signing does not inspect the program's behavior, approve desktop access or replace Windows Authenticode. Modifying a file after signing, including adding a different signature, can invalidate it. Verify the exact file you intend to run.

`wtf verify --online` additionally asks the marketplace to verify the delegation against the registered author key and its current status. It sends the public key, delegation message and signature. This checks key revocation, independently of whether that particular version is listed. Offline verification has no current revocation information.

There is no trusted timestamp in version 1. Each certificate must be valid at verification time. Renewing a certificate leaves old signed bytes and their original expiry unchanged. Publish a new version before expiry to keep a download available. Replacing an author key leaves old keys valid until revoked or expired. Revoking a key withdraws all releases that depend on it. If the root or issuer is compromised, stop issuance and distribute replacement trust information through an independent channel; offline clients cannot learn of such a compromise from a plugin alone.
