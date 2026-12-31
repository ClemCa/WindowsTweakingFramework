package signing

import (
	"crypto/x509"
	"encoding/base64"
	"encoding/json"
	"errors"
	"time"
)

// Only the online key can be exported. Re-encode validated objects instead
// of copying files that could contain additional PEM blocks or comments.
type credentials struct {
	Root, Issuer, IssuerKey, PIN []byte
}

func (a *Authority) EncodeCredentials(pin []byte) (string, error) {
	if len(pin) != 32 {
		return "", errors.New("expected a 32-byte PIN secret")
	}
	key, err := x509.MarshalPKCS8PrivateKey(a.key)
	if err != nil {
		return "", err
	}
	data, err := json.Marshal(credentials{a.Root.Raw, a.Issuer.Raw, key, pin})
	if err != nil {
		return "", err
	}
	return base64.StdEncoding.EncodeToString(data), nil
}

func DecodeCredentials(value string, now time.Time) (*Authority, []byte, error) {
	var c credentials
	data, err := base64.StdEncoding.Strict().DecodeString(value)
	if err != nil || json.Unmarshal(data, &c) != nil || len(c.PIN) != 32 {
		return nil, nil, errors.New("invalid marketplace credentials")
	}
	issuer, key, err := parsePair("issuer", c.Issuer, c.IssuerKey)
	if err != nil {
		return nil, nil, err
	}
	ca, err := authority(c.Root, issuer, key, now)
	if err != nil {
		return nil, nil, err
	}
	return ca, c.PIN, nil
}
