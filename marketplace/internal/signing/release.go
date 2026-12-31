package signing

import (
	"bytes"
	"crypto/mldsa"
	"crypto/sha512"
	"crypto/x509"
	"encoding/base64"
	"encoding/binary"
	"encoding/hex"
	"encoding/json"
	"errors"
	"hash"
	"regexp"
	"strings"
	"time"
)

const (
	marker     = "\n// WTF-SIGNATURE-V1 "
	maxTrailer = 96 << 10
	MaxFile    = 512 << 20
)

var (
	pluginID = regexp.MustCompile(`^[a-z][a-z0-9-]*(\.[a-z][a-z0-9-]*)+$`)
	version  = regexp.MustCompile(`^(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})\.(0|[1-9][0-9]{0,8})$`)
	name     = regexp.MustCompile(`^[A-Za-z]([A-Za-z0-9 _-]{0,62}[A-Za-z0-9])?$`)
)

// Metadata is signed as compact JSON in this field order. The restricted
// ASCII fields have the same serialization in Go and JavaScript.
type Metadata struct {
	ID         string `json:"id"`
	Name       string `json:"name"`
	Version    string `json:"version"`
	Format     string `json:"format"`
	Runtime    string `json:"runtime"`
	Permission string `json:"permission"`
	API        int    `json:"api"`
	SHA512     string `json:"sha512"`
}

func (m Metadata) Valid(author string) bool {
	if !ValidAuthor(author) || !strings.HasPrefix(m.ID, author+".") || !pluginID.MatchString(m.ID) ||
		len(m.ID) > 128 || !version.MatchString(m.Version) || !name.MatchString(m.Name) || deviceName.MatchString(m.Name) ||
		m.API < 1 || m.API > 1_000_000 || m.Permission != "display" && (m.Permission != "desktop" || len(m.ID) > 64) {
		return false
	}
	switch m.Format {
	case "exe", "dll":
		return m.Runtime == ""
	case "mjs":
		return m.Permission == "display" && (m.Runtime == "node" || m.Runtime == "bun")
	}
	return false
}

// The pinned root is never supplied by a release. The other two certificates
// are X.509 DER and the plugin key is DER SubjectPublicKeyInfo.
type Envelope struct {
	Issuer      []byte   `json:"issuer"`
	Certificate []byte   `json:"certificate"`
	Key         []byte   `json:"key"`
	Delegation  []byte   `json:"delegation"`
	Metadata    Metadata `json:"metadata"`
	Signature   []byte   `json:"signature"`
}

func Enrollment(root *x509.Certificate, id string, key []byte, otc string) []byte {
	return []byte("WTF/1/certify\n" + Fingerprint(root.Raw) + "\n" + id + "\n" +
		base64.StdEncoding.EncodeToString(key) + "\n" + otc)
}

func (e *Envelope) DelegationMessage() []byte {
	return []byte("WTF/1/delegation\n" + Fingerprint(e.Issuer) + "\n" + Fingerprint(e.Certificate) +
		"\n" + e.Metadata.ID + "\n" + base64.StdEncoding.EncodeToString(e.Key))
}

func (e *Envelope) ReleaseMessage() []byte {
	data, _ := json.Marshal(e.Metadata)
	return []byte("WTF/1/release\n" + Fingerprint(e.Delegation) + "\n" + string(data))
}

// Stream the signed file once. Only the two possible header ranges and a
// bounded trailer stay in memory while the caller stages chunks remotely.
type Verifier struct {
	size    int64
	dos     [64]byte
	pe      [26]byte
	tail    []byte
	payload hash.Hash
}

func (v *Verifier) Append(data []byte) {
	if v.payload == nil {
		v.payload = sha512.New()
	}
	if v.size < int64(len(v.dos)) {
		copy(v.dos[v.size:], data)
	}
	offset := int64(binary.LittleEndian.Uint32(v.dos[60:]))
	end := v.size + int64(len(data))
	if offset >= 64 && offset < end && v.size < offset+int64(len(v.pe)) {
		copy(v.pe[max(0, v.size-offset):], data[max(0, offset-v.size):])
	}
	v.size = end
	if n := len(v.tail) + len(data) - 2*maxTrailer; n > 0 {
		trim := min(n, len(v.tail))
		v.payload.Write(v.tail[:trim])
		v.payload.Write(data[:n-trim])
		v.tail = v.tail[:copy(v.tail, v.tail[trim:])]
		data = data[n-trim:]
	}
	v.tail = append(v.tail, data...)
}

// Check the declared file kind without loading code or resolving imports.
func (v *Verifier) matchesFormat(m Metadata, length int64) bool {
	if m.Format == "mjs" {
		header := []byte("#!/usr/bin/env " + m.Runtime + "\n")
		return length > int64(len(header)) && bytes.HasPrefix(v.dos[:], header)
	}
	if string(v.dos[:2]) != "MZ" {
		return false
	}
	offset := int64(binary.LittleEndian.Uint32(v.dos[60:]))
	header := v.pe
	if offset < 64 || offset+int64(len(header)) > length {
		return false
	}
	if string(header[:4]) != "PE\x00\x00" {
		return false
	}
	flags := binary.LittleEndian.Uint16(header[22:])
	magic := binary.LittleEndian.Uint16(header[24:])
	return flags&2 != 0 && (flags&0x2000 != 0) == (m.Format == "dll") && (magic == 0x10b || magic == 0x20b)
}

// Verify never executes or loads the plugin. Hash the entire original payload,
// including any existing PE overlay, and reject ambiguous or partial trailers.
func (v *Verifier) Verify(root *x509.Certificate, now time.Time) (*Envelope, *x509.Certificate, error) {
	size, tail := v.size, v.tail
	if size <= 0 || size > MaxFile {
		return nil, nil, errors.New("invalid plugin size")
	}
	i := bytes.LastIndex(tail, []byte(marker))
	if i < 0 || len(tail)-i > maxTrailer || tail[len(tail)-1] != '\n' ||
		bytes.Contains(tail[:i], []byte(marker)) {
		return nil, nil, errors.New("missing or ambiguous release signature")
	}
	length := size - int64(len(tail)-i)
	input := tail[i+len(marker) : len(tail)-1]
	var e Envelope
	raw, err := base64.StdEncoding.DecodeString(string(input))
	if err != nil || json.Unmarshal(raw, &e) != nil {
		return nil, nil, errors.New("invalid release envelope")
	}
	canonical, _ := json.Marshal(e)
	if base64.StdEncoding.EncodeToString(canonical) != string(input) {
		return nil, nil, errors.New("noncanonical release envelope")
	}
	chain, err := VerifyAuthor(root, e.Issuer, e.Certificate, now)
	if err != nil {
		return nil, nil, err
	}
	author := chain.Author
	if !e.Metadata.Valid(author.Subject.CommonName) {
		return nil, nil, errors.New("invalid release metadata or namespace")
	}
	plugin, err := PublicKey(e.Key)
	if err != nil || plugin.Equal(author.PublicKey) || plugin.Equal(chain.Issuer.PublicKey) || plugin.Equal(root.PublicKey) {
		return nil, nil, errors.New("invalid plugin key")
	}
	if err := mldsa.Verify(author.PublicKey.(*mldsa.PublicKey), e.DelegationMessage(), e.Delegation, nil); err != nil {
		return nil, nil, errors.New("invalid plugin delegation")
	}
	if err := mldsa.Verify(plugin, e.ReleaseMessage(), e.Signature, nil); err != nil {
		return nil, nil, errors.New("invalid release signature")
	}
	if !v.matchesFormat(e.Metadata, length) {
		return nil, nil, errors.New("plugin header disagrees with metadata")
	}
	v.payload.Write(tail[:i])
	if e.Metadata.SHA512 != hex.EncodeToString(v.payload.Sum(nil)) {
		return nil, nil, errors.New("plugin digest mismatch")
	}
	return &e, author, nil
}
