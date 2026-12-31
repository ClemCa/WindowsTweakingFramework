package signing

import (
	"bytes"
	"crypto/mldsa"
	"crypto/rand"
	"crypto/x509"
	"crypto/x509/pkix"
	"encoding/asn1"
	"encoding/base64"
	"encoding/binary"
	"encoding/json"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func testCA(t *testing.T, now time.Time) *Authority {
	t.Helper()
	dir := t.TempDir()
	root, issuer := filepath.Join(dir, "root"), filepath.Join(dir, "issuer")
	if err := Provision("", root, now); err != nil {
		t.Fatal(err)
	}
	if err := Provision(root, issuer, now); err != nil {
		t.Fatal(err)
	}
	if err := Provision("", root, now); err == nil {
		t.Fatal("overwrote the existing root")
	}
	if _, err := os.Stat(filepath.Join(issuer, "root.key")); !os.IsNotExist(err) {
		t.Fatal("root private key found on the issuer")
	}
	ca, err := Load(issuer, now)
	if err != nil {
		t.Fatal(err)
	}
	return ca
}

func TestChain(t *testing.T) {
	now := time.Now()
	ca := testCA(t, now)
	author, _ := mldsa.GenerateKey(mldsa.MLDSA87())
	plugin, _ := mldsa.GenerateKey(mldsa.MLDSA87())
	key, _ := x509.MarshalPKIXPublicKey(plugin.Public())
	if _, err := ca.Certify("core", author.PublicKey(), now); err == nil {
		t.Fatal("reserved author")
	}
	cert, err := ca.Certify("cleme", author.PublicKey(), now)
	if err != nil {
		t.Fatal(err)
	}
	payload := make([]byte, 128)
	copy(payload, "MZ")
	binary.LittleEndian.PutUint32(payload[60:], 64)
	copy(payload[64:], "PE\x00\x00")
	binary.LittleEndian.PutUint16(payload[86:], 2)
	binary.LittleEndian.PutUint16(payload[88:], 0x20b)
	e := Envelope{
		Issuer: ca.Issuer.Raw, Certificate: cert, Key: key,
		Metadata: Metadata{"cleme.weather", "Weather", "1.0.0", "exe", "", "display", 1, Fingerprint(payload)},
	}
	sign := func() {
		e.Delegation, _ = author.Sign(nil, e.DelegationMessage(), nil)
		e.Signature, _ = plugin.Sign(nil, e.ReleaseMessage(), nil)
	}
	sign()
	makeFile := func(e Envelope) []byte {
		raw, _ := json.Marshal(e)
		return []byte(string(payload) + marker + base64.StdEncoding.EncodeToString(raw) + "\n")
	}
	verify := func(file []byte, root *x509.Certificate, at time.Time) error {
		var verifier Verifier
		for len(file) > 0 {
			n := min(37, len(file))
			verifier.Append(file[:n])
			file = file[n:]
		}
		_, _, err := verifier.Verify(root, at)
		return err
	}
	file := makeFile(e)
	if err := verify(file, ca.Root, now); err != nil {
		t.Fatal(err)
	}
	if err := verify(file, ca.Root, now.AddDate(1, 0, 1)); err == nil {
		t.Fatal("expired author")
	}
	if err := verify(file, testCA(t, now).Root, now); err == nil {
		t.Fatal("untrusted marketplace root")
	}
	for _, invalid := range [][]byte{payload, file[:len(file)-1], append(bytes.Clone(file), 0), append(bytes.Clone(file), file...)} {
		if err := verify(invalid, ca.Root, now); err == nil {
			t.Fatal("accepted invalid framing")
		}
	}
	file[3] ^= 1
	if err := verify(file, ca.Root, now); err == nil {
		t.Fatal("accepted changed payload")
	}
	for _, field := range [][]byte{e.Issuer, e.Certificate, e.Key, e.Delegation, e.Signature} {
		field[len(field)-1] ^= 1
		if err := verify(makeFile(e), ca.Root, now); err == nil {
			t.Fatal("accepted changed credentials")
		}
		field[len(field)-1] ^= 1
	}
	e.Metadata.Permission = "desktop"
	if err := verify(makeFile(e), ca.Root, now); err == nil {
		t.Fatal("accepted changed permissions")
	}
	e.Metadata.Format = "dll"
	sign()
	if err := verify(makeFile(e), ca.Root, now); err == nil {
		t.Fatal("accepted executable as a DLL")
	}
	e.Metadata.Format = "exe"
	e.Metadata.ID = "cleme2.weather"
	sign()
	if err := verify(makeFile(e), ca.Root, now); err == nil {
		t.Fatal("accepted a valid signature outside the certified namespace")
	}
	e.Metadata.ID = "cleme.weather"
	for _, reused := range []*mldsa.PrivateKey{author, ca.key} {
		e.Key, _ = x509.MarshalPKIXPublicKey(reused.Public())
		e.Delegation, _ = author.Sign(nil, e.DelegationMessage(), nil)
		e.Signature, _ = reused.Sign(nil, e.ReleaseMessage(), nil)
		if err := verify(makeFile(e), ca.Root, now); err == nil {
			t.Fatal("allowed a certificate key to double as the plugin key")
		}
	}
}

func TestReleaseIdentity(t *testing.T) {
	m := Metadata{Name: "Gauge", Format: "dll", Version: "1.0.0", API: 1}
	for mode, limit := range map[string]int{"desktop": 64, "display": 128} {
		m.Permission = mode
		m.ID = "ada." + strings.Repeat("x", limit-4)
		if !m.Valid("ada") {
			t.Fatalf("rejected %d-character %s ID", limit, mode)
		}
		m.ID += "x"
		if m.Valid("ada") {
			t.Fatalf("oversized %s ID", mode)
		}
	}
	m.ID = "ada.gauge"
	for _, name := range []string{"CON", "lpt9", "Nul", "COM1"} {
		m.Name = name
		if m.Valid("ada") || ValidAuthor(strings.ToLower(name)) {
			t.Fatalf("accepted reserved name %s", name)
		}
	}
}

func TestKeyProfile(t *testing.T) {
	now := time.Now()
	ca := testCA(t, now)
	key, _ := mldsa.GenerateKey(mldsa.MLDSA65())
	pub, _ := x509.MarshalPKIXPublicKey(key.Public())
	if _, err := PublicKey(pub); err == nil {
		t.Fatal("accepted an unconfigured signature algorithm")
	}
	if _, err := ca.Certify("cleme", key.PublicKey(), now); err == nil {
		t.Fatal("certified an unconfigured signature algorithm")
	}
	for _, cert := range []*x509.Certificate{ca.Root, ca.Issuer} {
		if _, err := ca.Certify("cleme", cert.PublicKey.(*mldsa.PublicKey), now); err == nil {
			t.Fatal("certified a CA key as an author")
		}
	}
}

func TestAuthorProfile(t *testing.T) {
	now := time.Now()
	ca := testCA(t, now)
	key, err := mldsa.GenerateKey(mldsa.MLDSA87())
	if err != nil {
		t.Fatal(err)
	}
	// Issue real, correctly signed certificates with one incorrect attribute.
	for name, change := range map[string]func(*x509.Certificate){
		"another name": func(c *x509.Certificate) { c.Subject.Organization = []string{"Other"} },
		"extra usage":  func(c *x509.Certificate) { c.KeyUsage |= x509.KeyUsageCertSign },
		"wrong EKU":    func(c *x509.Certificate) { c.ExtKeyUsage = []x509.ExtKeyUsage{x509.ExtKeyUsageClientAuth} },
		"CA":           func(c *x509.Certificate) { c.IsCA = true },
		"future":       func(c *x509.Certificate) { c.NotBefore = now.Add(time.Hour) },
		"outlives CA":  func(c *x509.Certificate) { c.NotAfter = ca.Issuer.NotAfter.Add(time.Hour) },
		"critical SAN": func(c *x509.Certificate) {
			c.ExtraExtensions = []pkix.Extension{{Id: asn1.ObjectIdentifier{2, 5, 29, 17}, Critical: true,
				Value: []byte{0x30, 0x03, 0x82, 0x01, 'a'}}}
		},
	} {
		t.Run(name, func(t *testing.T) {
			c := template("cleme", now, now.AddDate(1, 0, 0), -1)
			change(c)
			der, err := x509.CreateCertificate(rand.Reader, c, ca.Issuer, key.Public(), ca.key)
			if err != nil {
				t.Fatal(err)
			}
			if _, err := VerifyAuthor(ca.Root, ca.Issuer.Raw, der, now); err == nil {
				t.Error("accepted a certificate outside the author profile")
			}
		})
	}
}

func TestIssuerRollover(t *testing.T) {
	now := time.Now().UTC().Truncate(time.Second)
	dir := t.TempDir()
	root := filepath.Join(dir, "root")
	if err := Provision("", root, now); err != nil {
		t.Fatal(err)
	}
	issue := func(name string, at time.Time) *Authority {
		t.Helper()
		out := filepath.Join(dir, name)
		if err := Provision(root, out, at); err != nil {
			t.Fatal(err)
		}
		ca, err := Load(out, at)
		if err != nil {
			t.Fatal(err)
		}
		return ca
	}
	first := issue("first", now)
	renewal := first.Issuer.NotAfter.Add(-24 * time.Hour)
	next := issue("next", renewal)
	key, _ := mldsa.GenerateKey(mldsa.MLDSA87())
	der, err := first.Certify("cleme", key.PublicKey(), renewal)
	if err != nil {
		t.Fatal(err)
	}
	chain, err := VerifyAuthor(next.Root, first.Issuer.Raw, der, renewal)
	if err != nil || !chain.Author.NotAfter.Equal(first.Issuer.NotAfter) {
		t.Fatal("old chain must verify until the issuing CA expires")
	}
	if _, err := VerifyAuthor(next.Root, next.Issuer.Raw, der, renewal); err == nil {
		t.Fatal("accepted the wrong issuer with a matching common name")
	}
	if _, err := VerifyAuthor(next.Root, first.Issuer.Raw, der, first.Issuer.NotAfter); err == nil {
		t.Fatal("accepted a chain after issuer expiry")
	}
	if _, err := first.Certify("cleme", key.PublicKey(), first.Issuer.NotAfter); err == nil {
		t.Fatal("expired issuer certified an author")
	}
	if err := os.WriteFile(filepath.Join(dir, "next", "root.key"), []byte("misplaced"), 0600); err != nil {
		t.Fatal(err)
	}
	if _, err := Load(filepath.Join(dir, "next"), renewal); err == nil {
		t.Fatal("server allowed a root private key in the online directory")
	}
}
