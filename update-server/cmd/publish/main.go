// publish runs on the release machine, separate from the HTTP service.
package main

import (
	"archive/zip"
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/rand"
	"crypto/sha256"
	"crypto/x509"
	"encoding/json"
	"encoding/pem"
	"errors"
	"io"
	"log"
	"os"
	"path/filepath"

	"windows-tweaking-framework/update-server/internal/release"
)

func main() {
	args := os.Args[1:]
	var err error
	switch {
	case len(args) == 3 && args[0] == "keygen":
		err = generate(args[1], args[2])
	case len(args) == 6:
		err = publish(args[0], args[1], args[2], args[3], args[4], args[5])
	default:
		log.Fatal("usage: publish keygen PRIVATE PUBLIC | publish PRIVATE ROOT VERSION ARCH ZIP NOTES")
	}
	if err != nil {
		log.Fatal(err)
	}
}

func generate(private, public string) error {
	key, err := ecdsa.GenerateKey(elliptic.P256(), rand.Reader)
	if err != nil {
		return err
	}
	priv, err := x509.MarshalPKCS8PrivateKey(key)
	if err != nil {
		return err
	}
	pub, err := x509.MarshalPKIXPublicKey(&key.PublicKey)
	if err != nil {
		return err
	}
	for _, file := range []struct {
		path, kind string
		data       []byte
	}{
		{private, "PRIVATE KEY", priv}, {public, "PUBLIC KEY", pub},
	} {
		f, err := os.OpenFile(file.path, os.O_CREATE|os.O_EXCL|os.O_WRONLY, 0600)
		if err != nil {
			return err
		}
		err = pem.Encode(f, &pem.Block{Type: file.kind, Bytes: file.data})
		if err := errors.Join(err, f.Close()); err != nil {
			return err
		}
	}
	return nil
}

func publish(private, root, version, arch, archive, notes string) error {
	if !release.Valid(version, arch) {
		return errors.New("expected MAJOR.MINOR.PATCH and x64 or arm64")
	}
	data, err := os.ReadFile(private)
	if err != nil {
		return err
	}
	block, _ := pem.Decode(data)
	if block == nil {
		return errors.New("expected PEM private key")
	}
	raw, err := x509.ParsePKCS8PrivateKey(block.Bytes)
	if err != nil {
		return err
	}
	key, ok := raw.(*ecdsa.PrivateKey)
	if !ok || key.Curve != elliptic.P256() {
		return errors.New("expected ECDSA P-256 private key")
	}
	text, err := os.ReadFile(notes)
	if err != nil {
		return err
	}
	parent := filepath.Join(root, version)
	if err := os.MkdirAll(parent, 0755); err != nil {
		return err
	}
	dir, err := os.MkdirTemp(parent, ".publish-")
	if err != nil {
		return err
	}
	defer os.RemoveAll(dir)
	src, err := os.Open(archive)
	if err != nil {
		return err
	}
	defer src.Close()
	dst, err := os.Create(filepath.Join(dir, "core.zip"))
	if err != nil {
		return err
	}
	digest, size, err := release.Digest(io.TeeReader(src, dst))
	if err := errors.Join(err, dst.Close()); err != nil {
		return err
	}
	z, err := zip.OpenReader(filepath.Join(dir, "core.zip"))
	if err != nil {
		return err
	}
	host, err := z.Open("TaskbarHost.exe")
	if err == nil {
		err = host.Close()
	}
	z.Close()
	if err != nil {
		return errors.New("ZIP must contain TaskbarHost.exe at its root")
	}
	body, err := json.Marshal(release.Manifest{Version: version, Arch: arch, Notes: string(text), Size: size, SHA256: digest, Download: release.Download(version, arch)})
	if err != nil {
		return err
	}
	hash := sha256.Sum256(body)
	sig, err := ecdsa.SignASN1(rand.Reader, key, hash[:])
	if err != nil {
		return err
	}
	if err := os.WriteFile(filepath.Join(dir, "manifest.json"), body, 0644); err != nil {
		return err
	}
	if err := os.WriteFile(filepath.Join(dir, "manifest.sig"), sig, 0644); err != nil {
		return err
	}
	if err := os.Chmod(dir, 0755); err != nil {
		return err
	}
	return os.Rename(dir, filepath.Join(parent, arch))
}
