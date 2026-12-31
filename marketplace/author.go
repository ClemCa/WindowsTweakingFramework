package main

import (
	"crypto/mldsa"
	"crypto/x509"
	"encoding/json"
	"errors"
	"net/http"
	"slices"
	"time"

	"windows-tweaking-framework/marketplace/internal/signing"
)

type profile struct {
	ID           string        `json:"id"`
	Readme       string        `json:"readme"`
	Certificates []certificate `json:"certificates"`
}

type certificate struct {
	ID          string    `json:"id"`
	KeyType     string    `json:"keyType"`
	Key         []byte    `json:"key"`
	Issuer      []byte    `json:"issuer"`
	Certificate []byte    `json:"certificate"`
	Expires     time.Time `json:"expires_at"`
	Revoked     bool      `json:"revoked"`
}

type authorRecord struct {
	Readme       string
	Fingerprints []string
}

func (m *market) authorInfo(w http.ResponseWriter, r *http.Request) error {
	result := profile{ID: r.URL.Query().Get("id"), Certificates: []certificate{}}
	if result.ID == "" {
		i, err := m.current(r)
		if err != nil {
			return err
		}
		result.ID = i.account.Author
		if result.ID == "" {
			respond(w, 200, result)
			return nil
		}
	}
	a, err := load[authorRecord](m.read(r.Context()), authors, result.ID)
	if err != nil {
		return err
	}
	result.Readme = a.Readme
	// One indexed lookup per key in a single round trip, in enrollment order.
	fps, err := json.Marshal(a.Fingerprints)
	if err != nil {
		return err
	}
	rows, err := m.db.QueryContext(r.Context(), `SELECT c.data FROM json_each(?) AS fp
		JOIN wtf_records AS c ON c.kind=? AND c.id=fp.value ORDER BY fp.key`, string(fps), keys)
	if err != nil {
		return err
	}
	defer rows.Close()
	for rows.Next() {
		var raw []byte
		if err := rows.Scan(&raw); err != nil {
			return err
		}
		var c certificate
		if err := json.Unmarshal(raw, &c); err != nil {
			return err
		}
		result.Certificates = append(result.Certificates, c)
	}
	if err := rows.Err(); err != nil {
		return err
	}
	if len(result.Certificates) != len(a.Fingerprints) {
		return errors.New("missing author certificate")
	}
	respond(w, 200, result)
	return nil
}

func (m *market) editAuthor(w http.ResponseWriter, r *http.Request) error {
	var req struct {
		Readme string `json:"readme"`
	}
	if err := decode(r, &req); err != nil {
		return err
	}
	if len(req.Readme) > 32768 {
		return bad("readme too long")
	}
	err := m.write(r.Context(), func(tx *queries) error {
		i, err := m.authenticate(tx, bearer(r), false)
		if err != nil {
			return err
		}
		a, err := load[authorRecord](tx, authors, i.account.Author)
		if err != nil {
			return err
		}
		a.Readme = req.Readme
		if err := put(tx, authors, i.account.Author, a); err != nil {
			return err
		}
		return m.audit(tx, i.Account, r.URL.Path, i.account.Author)
	})
	if err != nil {
		return err
	}
	w.WriteHeader(204)
	return nil
}

func (m *market) certify(w http.ResponseWriter, r *http.Request) error {
	var req struct {
		ID      string `json:"id"`
		Key     []byte `json:"key"`
		KeyType string `json:"keyType"`
		Proof   []byte `json:"proof"`
		OTC     string `json:"otc"`
	}
	if err := decode(r, &req); err != nil {
		return err
	}
	key, err := signing.PublicKey(req.Key)
	if err != nil || req.KeyType != signing.Algorithm || !signing.ValidAuthor(req.ID) {
		return bad("expected a valid author namespace and ML-DSA-87 public key")
	}
	fp := signing.Fingerprint(req.Key)
	var result certificate
	err = m.change(r, req.OTC, func(tx *queries, i identity) error {
		msg := signing.Enrollment(m.ca.Root, req.ID, req.Key, req.OTC)
		if mldsa.Verify(key, msg, req.Proof, nil) != nil {
			return bad("invalid proof of key possession")
		}
		a, err := load[authorRecord](tx, authors, req.ID)
		if i.account.Author == "" {
			if err == nil {
				return conflict("author namespace already claimed")
			}
			if err != notFound {
				return err
			}
			i.account.Author = req.ID
			if err := put(tx, accounts, i.Account, i.account); err != nil {
				return err
			}
		} else if i.account.Author != req.ID {
			return forbidden
		} else if err != nil {
			return err
		}
		previous, err := load[certificate](tx, keys, fp)
		switch {
		case err == notFound:
			if len(a.Fingerprints) >= 128 {
				return conflict("author key limit reached")
			}
			a.Fingerprints = append(a.Fingerprints, fp)
		case err != nil:
			return err
		case previous.ID != req.ID || previous.Revoked || !slices.Contains(a.Fingerprints, fp):
			return conflict("key unavailable")
		}
		der, err := m.ca.Certify(req.ID, key, m.now())
		if err != nil {
			return err
		}
		cert, err := x509.ParseCertificate(der)
		if err != nil {
			return err
		}
		result = certificate{req.ID, signing.Algorithm, req.Key, m.ca.Issuer.Raw, der, cert.NotAfter, false}
		if err := put(tx, authors, req.ID, a); err != nil {
			return err
		}
		if err := put(tx, keys, fp, result); err != nil {
			return err
		}
		return m.audit(tx, i.Account, r.URL.Path, req.ID+":"+fp)
	})
	if err != nil {
		return err
	}
	respond(w, 201, result)
	return nil
}

func (m *market) revoke(w http.ResponseWriter, r *http.Request) error {
	var req struct {
		Key []byte `json:"key"`
		OTC string `json:"otc"`
	}
	if err := decode(r, &req); err != nil {
		return err
	}
	fp := signing.Fingerprint(req.Key)
	err := m.change(r, req.OTC, func(tx *queries, i identity) error {
		c, err := load[certificate](tx, keys, fp)
		if err != nil {
			return err
		}
		if c.ID != i.account.Author {
			return forbidden
		}
		c.Revoked = true
		if err := put(tx, keys, fp, c); err != nil {
			return err
		}
		if err := put(tx, revocations, fp, m.now().UTC()); err != nil {
			return err
		}
		return m.audit(tx, i.Account, r.URL.Path, fp)
	})
	if err != nil {
		return err
	}
	w.WriteHeader(204)
	return nil
}

func (m *market) verify(w http.ResponseWriter, r *http.Request) error {
	var req struct {
		Key       []byte `json:"key"`
		Content   []byte `json:"content"`
		Signature []byte `json:"signature"`
	}
	if err := decode(r, &req); err != nil {
		return err
	}
	key, err := signing.PublicKey(req.Key)
	if err != nil || req.Content == nil || len(req.Signature) != mldsa.MLDSA87SignatureSize {
		return bad("expected a public key, content and signature")
	}
	cert, err := load[certificate](m.read(r.Context()), keys, signing.Fingerprint(req.Key))
	if err != nil {
		return err
	}
	chain, err := signing.VerifyAuthor(m.ca.Root, cert.Issuer, cert.Certificate, m.now())
	valid := err == nil && !cert.Revoked && cert.ID == chain.Author.Subject.CommonName &&
		key.Equal(chain.Author.PublicKey) && mldsa.Verify(key, req.Content, req.Signature, nil) == nil
	respond(w, 200, map[string]any{"valid": valid, "author": cert.ID, "revoked": cert.Revoked, "expires_at": cert.Expires})
	return nil
}
