import { createHash, createPrivateKey, createPublicKey, generateKeyPairSync, sign, verify,
  X509Certificate, type KeyObject } from "node:crypto";
import { AsnConvert } from "@peculiar/asn1-schema";
import { BasicConstraints, Certificate, id_ce_basicConstraints, id_ce_keyUsage, id_kp_codeSigning,
  KeyUsage, KeyUsageFlags, Version } from "@peculiar/asn1-x509";
import { open } from "node:fs/promises";
import { isAbsolute } from "node:path";
import { checkAuthor, checkIdentity, type Project } from "./project";

// Wire format shared with marketplace/internal/signing. The only trust anchor
// comes from the operator, never from a plugin or an enrollment response.
export const algorithm = "ML-DSA-87";
const oid = "2.16.840.1.101.3.4.3.19";
const marker = Buffer.from("\n// WTF-SIGNATURE-V1 ");
const maxTrailer = 96 * 1024;
const maxFile = 512 * 1024 * 1024;

export type Chain = { issuer: string; certificate: string };
export type Metadata = {
  id: string; name: string; version: string; format: string; runtime: string;
  permission: string; api: number; sha512: string;
};
type Envelope = Chain & { key: string; delegation: string; metadata: Metadata; signature: string };

export function sha512(data: Uint8Array | string) {
  return createHash("sha512").update(data).digest("hex");
}

export function decode(value: string) {
  if (!value || typeof value !== "string") throw Error("Missing signature data.");
  const bytes = Buffer.from(value, "base64");
  if (bytes.toString("base64") !== value) throw Error("Invalid signature encoding.");
  return bytes;
}

export function publicKey(key: KeyObject) {
  const pub = key.type === "public" ? key : createPublicKey(key);
  if (pub.asymmetricKeyType !== "ml-dsa-87") throw Error(`Expected an ${algorithm} key.`);
  return pub.export({ type: "spki", format: "der" }).toString("base64");
}

export function generateSecret() {
  const { privateKey } = generateKeyPairSync("ml-dsa-87");
  return privateKey.export({ type: "pkcs8", format: "der" }).toString("base64");
}

export function privateKey(secret: string) {
  const key = createPrivateKey({ key: decode(secret), type: "pkcs8", format: "der" });
  if (key.asymmetricKeyType !== "ml-dsa-87") throw Error(`Expected an ${algorithm} key.`);
  return key;
}

// node:crypto's keyUsage exposes only *extended* key usages. Read the
// authenticated X.509 extensions to check path length and the actual key role.
function checkProfile(cert: X509Certificate, depth: number) {
  const { tbsCertificate: tbs, signatureAlgorithm } = AsnConvert.parse(cert.raw, Certificate);
  const algorithms = [signatureAlgorithm, tbs.signature, tbs.subjectPublicKeyInfo.algorithm];
  if (tbs.version !== Version.v3 || algorithms.some(a => a.algorithm !== oid || a.parameters !== undefined))
    throw Error(`Expected an RFC 9881 ${algorithm} certificate.`);
  const extensions = tbs.extensions ?? [];
  const constraints = extensions.find(e => e.extnID === id_ce_basicConstraints);
  const usage = extensions.find(e => e.extnID === id_ce_keyUsage);
  if (!constraints?.critical || !usage?.critical || extensions.filter(e => e.critical).length !== 2 ||
      new Set(extensions.map(e => e.extnID)).size !== extensions.length)
    throw Error("Unexpected critical certificate extensions.");
  const ca = depth >= 0;
  const basic = AsnConvert.parse(constraints.extnValue, BasicConstraints);
  const flags = AsnConvert.parse(usage.extnValue, KeyUsage).toNumber();
  if (basic.cA !== ca || basic.pathLenConstraint !== (ca ? depth : undefined) ||
      flags !== (ca ? KeyUsageFlags.keyCertSign : KeyUsageFlags.digitalSignature))
    throw Error("Certificate constraints or key usage disagree with the signing role.");
}

function checkCertificate(cert: X509Certificate, subject: string, depth: number, parent: X509Certificate, now: number) {
  if (cert.subject !== `CN=${subject}` || cert.issuer !== parent.subject || cert.ca !== (depth >= 0) ||
      cert.publicKey.asymmetricKeyType !== "ml-dsa-87" || cert.signatureAlgorithmOid !== oid ||
      cert.keyUsage?.join() !== id_kp_codeSigning || !cert.checkIssued(parent) || !cert.verify(parent.publicKey))
    throw Error(`Invalid ${algorithm} certificate for ${subject}.`);
  if (!(cert.validFromDate.getTime() <= now && now < cert.validToDate.getTime() && cert.validToDate <= parent.validToDate))
    throw Error(`Certificate for ${subject} is expired or not yet valid.`);
  checkProfile(cert, depth);
}

export async function trustedRoot(path = process.env.WTF_MARKETPLACE_ROOT) {
  if (!path || !isAbsolute(path)) throw Error("Set WTF_MARKETPLACE_ROOT to the absolute path of the trusted root.pem.");
  const file = Bun.file(path);
  if (file.size > 32768) throw Error("Invalid marketplace root.");
  const pem = (await file.text()).trim().replaceAll("\r\n", "\n");
  const root = new X509Certificate(pem);
  if (root.toString().trim() !== pem) throw Error("Expected one PEM root certificate.");
  checkCertificate(root, "WTF Marketplace Root", 1, root, Date.now());
  return root;
}

export function checkChain(root: X509Certificate, id: string, chain: Chain, now = Date.now()) {
  checkAuthor(id);
  const issuer = new X509Certificate(decode(chain.issuer));
  const author = new X509Certificate(decode(chain.certificate));
  if (issuer.raw.toString("base64") !== chain.issuer || author.raw.toString("base64") !== chain.certificate)
    throw Error("Invalid certificate encoding.");
  checkCertificate(root, "WTF Marketplace Root", 1, root, now);
  checkCertificate(issuer, "WTF Marketplace Issuer", 0, root, now);
  checkCertificate(author, id, -1, issuer, now);
  if (new Set([root, issuer, author].map(c => publicKey(c.publicKey))).size !== 3)
    throw Error("Certificate roles must use separate keys.");
  return { issuer, author };
}

function signature(key: KeyObject, content: Buffer) {
  return sign(null, content, key).toString("base64");
}

export function enrollment(root: X509Certificate, id: string, author: KeyObject, otc: string) {
  checkAuthor(id);
  const key = publicKey(author);
  const message = Buffer.from(`WTF/1/certify\n${sha512(root.raw)}\n${id}\n${key}\n${otc}`);
  return { id, key, keyType: algorithm, proof: signature(author, message), otc };
}

function delegation(chain: Chain, id: string, key: string) {
  return Buffer.from(`WTF/1/delegation\n${sha512(decode(chain.issuer))}\n${sha512(decode(chain.certificate))}\n${id}\n${key}`);
}

function release(proof: string, metadata: Metadata) {
  return Buffer.from(`WTF/1/release\n${sha512(decode(proof))}\n${JSON.stringify(metadata)}`);
}

export function checkVersion(version: string) {
  if (typeof version !== "string" || !/^(?:0|[1-9]\d{0,8})(?:\.(?:0|[1-9]\d{0,8})){2}$/.test(version))
    throw Error("Use a numeric release version, e.g. 1.0.0.");
}

function validate(metadata: Metadata, payload: Buffer) {
  checkIdentity({ ...metadata, desktop: metadata.permission === "desktop" });
  const { version, format, runtime, permission, api, sha512: hash } = metadata;
  if (!Number.isInteger(api) || api < 1 || api > 1_000_000 || !["display", "desktop"].includes(permission) ||
      typeof hash !== "string" || !/^[0-9a-f]{128}$/.test(hash)) throw Error("Invalid signed metadata.");
  checkVersion(version);
  if (format === "mjs") {
    const header = Buffer.from(`#!/usr/bin/env ${runtime}\n`);
    if (permission !== "display" || !["node", "bun"].includes(runtime) ||
        payload.length <= header.length || !payload.subarray(0, header.length).equals(header))
      throw Error("Module header or permission disagrees with signed metadata.");
  } else {
    const offset = payload.length >= 64 ? payload.readUInt32LE(60) : 0;
    if (!["exe", "dll"].includes(format) || runtime !== "" || offset < 64 || offset + 26 > payload.length ||
        payload.readUInt16LE(0) !== 0x5a4d || payload.readUInt32LE(offset) !== 0x4550 ||
        !(payload.readUInt16LE(offset + 22) & 2) || !!(payload.readUInt16LE(offset + 22) & 0x2000) !== (format === "dll") ||
        ![0x10b, 0x20b].includes(payload.readUInt16LE(offset + 24)))
      throw Error("PE header disagrees with signed metadata.");
  }
}

export async function artifact(path: string) {
  const file = await open(path, "r");
  try {
    const info = await file.stat();
    if (!info.isFile() || !info.size || info.size > maxFile) throw Error("Expected a file of at most 512 MiB.");
    const bytes = Buffer.allocUnsafe(info.size);
    for (let offset = 0; offset < bytes.length;) {
      const { bytesRead } = await file.read(bytes, offset, bytes.length - offset, offset);
      if (!bytesRead) throw Error("File changed during verification.");
      offset += bytesRead;
    }
    if ((await file.stat()).size !== info.size) throw Error("File changed during verification.");
    return bytes;
  } finally { await file.close(); }
}

export function signRelease(root: X509Certificate, chain: Chain, author: KeyObject, plugin: KeyObject,
    project: Project, version: string, payload: Buffer) {
  if (payload.subarray(-maxTrailer * 2).includes(marker)) throw Error("Already signed. Use the unsigned build.");
  const metadata: Metadata = {
    id: project.id, name: project.name, version, format: project.output,
    runtime: project.language === "typescript" ? project.runtime ?? "node" : "",
    permission: project.desktop ? "desktop" : "display", api: 1, sha512: sha512(payload),
  };
  validate(metadata, payload);
  const { issuer, author: cert } = checkChain(root, metadata.id.split(".")[0], chain);
  if (publicKey(author) !== publicKey(cert.publicKey)) throw Error("Author key does not match the certificate.");
  const key = publicKey(plugin);
  if ([root, issuer, cert].some(c => key === publicKey(c.publicKey))) throw Error("Expected a separate plugin key.");
  const proof = signature(author, delegation(chain, metadata.id, key));
  const envelope: Envelope = { issuer: chain.issuer, certificate: chain.certificate, key, delegation: proof,
    metadata, signature: signature(plugin, release(proof, metadata)) };
  const trailer = Buffer.concat([marker, Buffer.from(Buffer.from(JSON.stringify(envelope)).toString("base64") + "\n")]);
  if (trailer.length > maxTrailer || payload.length + trailer.length > maxFile) throw Error("Signed file exceeds 512 MiB.");
  return trailer;
}

// Decode only the final bounded trailer. Require exactly the canonical fields
// and order, including the nested metadata, before checking signatures.
export function verifyRelease(root: X509Certificate, file: Buffer, now = Date.now()) {
  const tail = file.subarray(-maxTrailer * 2);
  const start = tail.lastIndexOf(marker);
  if (file.length > maxFile || start < 0 || tail.length - start > maxTrailer || tail.at(-1) !== 10 ||
      tail.subarray(0, start).includes(marker)) throw Error("Missing or ambiguous release signature.");
  const payload = file.subarray(0, file.length - (tail.length - start));
  const raw = decode(tail.subarray(start + marker.length, -1).toString("latin1"));
  let e: Envelope;
  try { e = JSON.parse(raw.toString("utf8")); } catch { throw Error("Invalid signature envelope."); }
  if (!e?.metadata || Object.keys(e).join() !== "issuer,certificate,key,delegation,metadata,signature" ||
      Object.keys(e.metadata).join() !== "id,name,version,format,runtime,permission,api,sha512" ||
      !raw.equals(Buffer.from(JSON.stringify(e)))) throw Error("Noncanonical signature envelope.");
  validate(e.metadata, payload);
  const id = e.metadata.id.split(".")[0];
  const { issuer, author } = checkChain(root, id, e, now);
  const key = createPublicKey({ key: decode(e.key), format: "der", type: "spki" });
  if (publicKey(key) !== e.key || [root, issuer, author].some(c => e.key === publicKey(c.publicKey)))
    throw Error("Invalid plugin key.");
  const content = delegation(e, e.metadata.id, e.key);
  if (!verify(null, content, author.publicKey, decode(e.delegation))) throw Error("Invalid plugin delegation.");
  if (!verify(null, release(e.delegation, e.metadata), key, decode(e.signature))) throw Error("Invalid release signature.");
  if (sha512(payload) !== e.metadata.sha512) throw Error("Plugin digest mismatch.");
  return { metadata: e.metadata, id, expires: author.validToDate, proof: {
    key: publicKey(author.publicKey), content: content.toString("base64"), signature: e.delegation,
  } };
}
