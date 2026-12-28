// Package release defines the signed Windows core release format.
package release

import (
	"crypto/ecdsa"
	"crypto/elliptic"
	"crypto/sha256"
	"crypto/x509"
	"encoding/hex"
	"encoding/json"
	"encoding/pem"
	"errors"
	"fmt"
	"io"
	"os"
	"path/filepath"
	"regexp"
	"strings"
)

type Manifest struct {
	Version  string `json:"version"`
	Arch     string `json:"arch"`
	Notes    string `json:"notes"`
	Size     int64  `json:"size"`
	SHA256   string `json:"sha256"`
	Download string `json:"download"`
}

var stable = regexp.MustCompile(`^(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)\.(0|[1-9][0-9]*)$`)

func ValidArch(arch string) bool {
	return arch == "x64" || arch == "arm64"
}

func Valid(version, arch string) bool {
	return stable.MatchString(version) && ValidArch(arch)
}

// Newer compares canonical decimal components without integer overflow.
func Newer(version, current string) bool {
	if current == "" {
		return true
	}
	a, b := strings.Split(version, "."), strings.Split(current, ".")
	for i := range a {
		if len(a[i]) != len(b[i]) {
			return len(a[i]) > len(b[i])
		}
		if a[i] != b[i] {
			return a[i] > b[i]
		}
	}
	return false
}

func Download(version, arch string) string {
	return "/v1/downloads/" + version + "/" + arch
}

func Digest(r io.Reader) (string, int64, error) {
	h := sha256.New()
	n, err := io.Copy(h, r)
	return hex.EncodeToString(h.Sum(nil)), n, err
}

func PublicKey(data []byte) (*ecdsa.PublicKey, error) {
	block, _ := pem.Decode(data)
	if block == nil {
		return nil, errors.New("expected PEM public key")
	}
	k, err := x509.ParsePKIXPublicKey(block.Bytes)
	if err != nil {
		return nil, err
	}
	key, ok := k.(*ecdsa.PublicKey)
	if !ok || key.Curve != elliptic.P256() {
		return nil, errors.New("expected ECDSA P-256 public key")
	}
	return key, nil
}

type Release struct {
	Manifest
	Body      []byte
	Signature []byte
	Archive   string
}

func Load(root, version, arch string, key *ecdsa.PublicKey) (Release, error) {
	var r Release
	if !Valid(version, arch) {
		return r, fmt.Errorf("invalid release %q/%q", version, arch)
	}
	dir := filepath.Join(root, version, arch)
	body, err := os.ReadFile(filepath.Join(dir, "manifest.json"))
	if err != nil {
		return r, err
	}
	sig, err := os.ReadFile(filepath.Join(dir, "manifest.sig"))
	if err != nil {
		return r, err
	}
	hash := sha256.Sum256(body)
	if !ecdsa.VerifyASN1(key, hash[:], sig) {
		return r, errors.New("invalid manifest signature")
	}
	if err := json.Unmarshal(body, &r.Manifest); err != nil {
		return r, err
	}
	if r.Version != version || r.Arch != arch || r.Download != Download(version, arch) {
		return r, errors.New("manifest does not match release path")
	}
	r.Archive = filepath.Join(dir, "core.zip")
	f, err := os.Open(r.Archive)
	if err != nil {
		return r, err
	}
	defer f.Close()
	digest, size, err := Digest(f)
	if err != nil {
		return r, err
	}
	if size == 0 || size != r.Size || digest != r.SHA256 {
		return r, errors.New("archive does not match manifest")
	}
	r.Body, r.Signature = body, sig
	return r, nil
}
