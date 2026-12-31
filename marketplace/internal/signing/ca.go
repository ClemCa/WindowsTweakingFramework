// Package signing implements the marketplace certificate profile and signed plugin format.
package signing

import (
	"bytes"
	"crypto/mldsa"
	"crypto/rand"
	"crypto/sha512"
	"crypto/x509"
	"crypto/x509/pkix"
	"encoding/hex"
	"encoding/pem"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"regexp"
	"time"
)

const (
	Algorithm  = "ML-DSA-87"
	rootName   = "WTF Marketplace Root"
	issuerName = "WTF Marketplace Issuer"
)

var namespace = regexp.MustCompile(`^[a-z][a-z0-9-]{0,62}$`)
var deviceName = regexp.MustCompile(`(?i)^(con|prn|aux|nul|com\d|lpt\d)$`)

func ValidAuthor(id string) bool {
	return namespace.MatchString(id) && !deviceName.MatchString(id) && id != "core" && id != "wtf" && id != "marketplace"
}

func Fingerprint(der []byte) string {
	h := sha512.Sum512(der)
	return hex.EncodeToString(h[:])
}

// All keys on the wire use DER SubjectPublicKeyInfo (RFC 9881).
func PublicKey(der []byte) (*mldsa.PublicKey, error) {
	k, err := x509.ParsePKIXPublicKey(der)
	key, ok := k.(*mldsa.PublicKey)
	if err != nil || !ok || key.Parameters() != mldsa.MLDSA87() {
		return nil, errors.New("expected a DER ML-DSA-87 public key")
	}
	canonical, err := x509.MarshalPKIXPublicKey(key)
	if err != nil || !bytes.Equal(der, canonical) {
		return nil, errors.New("invalid public key encoding")
	}
	return key, nil
}

// The service holds an issuing key only. Clients pin the root independently.
type Authority struct {
	Root, Issuer *x509.Certificate
	key          *mldsa.PrivateKey
}

func template(name string, now, end time.Time, depth int) *x509.Certificate {
	cert := &x509.Certificate{
		Subject:               pkix.Name{CommonName: name},
		NotBefore:             now.Add(-time.Minute),
		NotAfter:              end,
		BasicConstraintsValid: true,
		ExtKeyUsage:           []x509.ExtKeyUsage{x509.ExtKeyUsageCodeSigning},
		KeyUsage:              x509.KeyUsageDigitalSignature,
	}
	if depth >= 0 {
		cert.IsCA = true
		cert.KeyUsage = x509.KeyUsageCertSign
		cert.MaxPathLen = depth
		cert.MaxPathLenZero = depth == 0
	}
	return cert
}

func check(cert *x509.Certificate, name string, depth int, now time.Time) error {
	key, ok := cert.PublicKey.(*mldsa.PublicKey)
	usage := x509.KeyUsageDigitalSignature
	if depth >= 0 {
		usage = x509.KeyUsageCertSign
	}
	if cert.Version != 3 || !ok || key.Parameters() != mldsa.MLDSA87() || cert.SignatureAlgorithm != x509.MLDSA87 ||
		cert.Subject.CommonName != name || len(cert.Subject.Names) != 1 ||
		!cert.BasicConstraintsValid || cert.IsCA != (depth >= 0) || cert.MaxPathLen != depth || cert.KeyUsage != usage ||
		len(cert.ExtKeyUsage) != 1 || cert.ExtKeyUsage[0] != x509.ExtKeyUsageCodeSigning ||
		len(cert.UnknownExtKeyUsage) != 0 || len(cert.UnhandledCriticalExtensions) != 0 ||
		now.Before(cert.NotBefore) || !now.Before(cert.NotAfter) {
		return errors.New("invalid or expired marketplace certificate")
	}
	// This fixed profile processes exactly two critical extensions. Reject
	// additional constraints even when the general X.509 parser knows them.
	for _, ext := range cert.Extensions {
		id := ext.Id.String()
		if ext.Critical != (id == "2.5.29.15" || id == "2.5.29.19") {
			return errors.New("unexpected critical extension profile")
		}
	}
	return nil
}

func checkIssuer(root, issuer *x509.Certificate, now time.Time) error {
	if err := check(root, rootName, 1, now); err != nil {
		return err
	}
	if err := check(issuer, issuerName, 0, now); err != nil {
		return err
	}
	if !bytes.Equal(issuer.RawIssuer, root.RawSubject) || issuer.NotAfter.After(root.NotAfter) ||
		bytes.Equal(root.RawSubjectPublicKeyInfo, issuer.RawSubjectPublicKeyInfo) {
		return errors.New("invalid issuer")
	}
	return issuer.CheckSignatureFrom(root)
}

func (a *Authority) Certify(id string, key *mldsa.PublicKey, now time.Time) ([]byte, error) {
	if !ValidAuthor(id) || key.Parameters() != mldsa.MLDSA87() ||
		key.Equal(a.Root.PublicKey) || key.Equal(a.Issuer.PublicKey) {
		return nil, errors.New("invalid author or key")
	}
	if err := checkIssuer(a.Root, a.Issuer, now); err != nil {
		return nil, err
	}
	end := now.AddDate(1, 0, 0)
	if end.After(a.Issuer.NotAfter) {
		end = a.Issuer.NotAfter
	}
	return x509.CreateCertificate(rand.Reader, template(id, now, end, -1), a.Issuer, key, a.key)
}

type Chain struct {
	Issuer, Author *x509.Certificate
}

func VerifyAuthor(root *x509.Certificate, issuerDER, authorDER []byte, now time.Time) (*Chain, error) {
	issuer, err := x509.ParseCertificate(issuerDER)
	if err != nil {
		return nil, err
	}
	if err := checkIssuer(root, issuer, now); err != nil {
		return nil, err
	}
	author, err := x509.ParseCertificate(authorDER)
	if err != nil {
		return nil, err
	}
	id := author.Subject.CommonName
	if !ValidAuthor(id) || !bytes.Equal(author.RawIssuer, issuer.RawSubject) || author.NotAfter.After(issuer.NotAfter) ||
		bytes.Equal(author.RawSubjectPublicKeyInfo, root.RawSubjectPublicKeyInfo) ||
		bytes.Equal(author.RawSubjectPublicKeyInfo, issuer.RawSubjectPublicKeyInfo) {
		return nil, errors.New("invalid author certificate")
	}
	if err := check(author, id, -1, now); err != nil {
		return nil, err
	}
	if err := author.CheckSignatureFrom(issuer); err != nil {
		return nil, err
	}
	return &Chain{Issuer: issuer, Author: author}, nil
}

func readPEM(dir, file, kind string) ([]byte, error) {
	data, err := os.ReadFile(filepath.Join(dir, file))
	if err != nil {
		return nil, err
	}
	block, rest := pem.Decode(data)
	if block == nil || block.Type != kind || len(bytes.TrimSpace(rest)) != 0 {
		return nil, fmt.Errorf("invalid %s", file)
	}
	return block.Bytes, nil
}

func readPair(dir, name string) (*x509.Certificate, *mldsa.PrivateKey, error) {
	der, err := readPEM(dir, name+".pem", "CERTIFICATE")
	if err != nil {
		return nil, nil, err
	}
	secret, err := readPEM(dir, name+".key", "PRIVATE KEY")
	if err != nil {
		return nil, nil, err
	}
	return parsePair(name, der, secret)
}

func parsePair(name string, der, secret []byte) (*x509.Certificate, *mldsa.PrivateKey, error) {
	cert, err := x509.ParseCertificate(der)
	if err != nil {
		return nil, nil, err
	}
	k, err := x509.ParsePKCS8PrivateKey(secret)
	key, ok := k.(*mldsa.PrivateKey)
	if err != nil || !ok || !key.PublicKey().Equal(cert.PublicKey) {
		return nil, nil, fmt.Errorf("missing or mismatched %s signing key", name)
	}
	return cert, key, nil
}

func Load(dir string, now time.Time) (*Authority, error) {
	if _, err := os.Stat(filepath.Join(dir, "root.key")); !errors.Is(err, os.ErrNotExist) {
		return nil, errors.New("keep root.key offline and outside the server directory")
	}
	der, err := readPEM(dir, "root.pem", "CERTIFICATE")
	if err != nil {
		return nil, err
	}
	issuer, key, err := readPair(dir, "issuer")
	if err != nil {
		return nil, err
	}
	return authority(der, issuer, key, now)
}

func authority(der []byte, issuer *x509.Certificate, key *mldsa.PrivateKey, now time.Time) (*Authority, error) {
	root, err := x509.ParseCertificate(der)
	if err != nil {
		return nil, err
	}
	if err := checkIssuer(root, issuer, now); err != nil {
		return nil, err
	}
	if err := root.CheckSignatureFrom(root); err != nil {
		return nil, err
	}
	return &Authority{root, issuer, key}, nil
}
