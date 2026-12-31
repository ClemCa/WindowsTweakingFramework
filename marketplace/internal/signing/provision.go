package signing

import (
	"crypto/mldsa"
	"crypto/rand"
	"crypto/x509"
	"encoding/pem"
	"errors"
	"os"
	"path/filepath"
	"time"
)

// Provision writes a new directory and never overwrites an existing key.
// An empty rootDir creates an offline root. Otherwise issue a restricted CA.
func Provision(rootDir, out string, now time.Time) error {
	key, err := mldsa.GenerateKey(mldsa.MLDSA87())
	if err != nil {
		return err
	}
	name := "root"
	t := template(rootName, now, now.AddDate(10, 0, 0), 1)
	parent, signer := t, key
	if rootDir != "" {
		parent, signer, err = readPair(rootDir, "root")
		if err != nil {
			return err
		}
		if err := check(parent, rootName, 1, now); err != nil {
			return err
		}
		if err := parent.CheckSignatureFrom(parent); err != nil {
			return err
		}
		name = "issuer"
		t = template(issuerName, now, now.AddDate(2, 0, 0), 0)
		if t.NotAfter.After(parent.NotAfter) {
			return errors.New("root has less than two years of validity left")
		}
	}
	der, err := x509.CreateCertificate(rand.Reader, t, parent, key.Public(), signer)
	if err != nil {
		return err
	}
	private, err := x509.MarshalPKCS8PrivateKey(key)
	if err != nil {
		return err
	}
	if err := os.Mkdir(out, 0700); err != nil {
		return err
	}
	write := func(file, kind string, data []byte) error {
		return os.WriteFile(filepath.Join(out, file), pem.EncodeToMemory(&pem.Block{Type: kind, Bytes: data}), 0600)
	}
	if err := write(name+".key", "PRIVATE KEY", private); err != nil {
		return err
	}
	if err := write(name+".pem", "CERTIFICATE", der); err != nil {
		return err
	}
	if rootDir != "" {
		return write("root.pem", "CERTIFICATE", parent.Raw)
	}
	return nil
}
