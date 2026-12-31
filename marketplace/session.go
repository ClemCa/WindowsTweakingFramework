package main

import (
	"bytes"
	"crypto/hmac"
	"crypto/rand"
	"crypto/sha512"
	"database/sql"
	"encoding/json"
	"net/http"
	"regexp"
	"strings"
	"time"

	"golang.org/x/crypto/argon2"
)

type accountRecord struct {
	Author      string
	Salt, PIN   []byte
	Attempts    int
	LockedUntil int64
	Epoch       uint64
}

type session struct {
	ID, Account, AccessHash, RefreshHash string
	AccessUntil, Expires                 int64
	Epoch                                uint64
	OTCHash, Operation                   string
	OTCUntil                             int64
}

type tokens struct {
	Status   string `json:"status"`
	Access   string `json:"access_token"`
	Refresh  string `json:"refresh_token"`
	Expires  int64  `json:"expires_in"`
	Author   string `json:"author"`
	NeedsPIN bool   `json:"needs_pin"`
}

func (s *session) rotate(now time.Time, a accountRecord) tokens {
	access, refresh := s.ID+"."+token(), s.ID+"."+token()
	s.AccessHash, s.RefreshHash = digest(access), digest(refresh)
	s.AccessUntil = min(now.Add(15*time.Minute).Unix(), s.Expires)
	s.OTCHash, s.Operation, s.OTCUntil = "", "", 0
	return tokens{"approved", access, refresh, s.AccessUntil - now.Unix(), a.Author, len(a.PIN) == 0}
}

type identity struct {
	session
	account accountRecord
}

func (m *market) authenticate(tx *queries, t string, refresh bool) (identity, error) {
	id, _, ok := strings.Cut(t, ".")
	if !ok || len(t) != 87 {
		return identity{}, unauthorized
	}
	var s session
	var a accountRecord
	var sessionData, accountData []byte
	err := tx.row(`SELECT s.data,a.data FROM wtf_records s
		JOIN wtf_records a ON a.kind=? AND a.id=json_extract(s.data,'$.Account')
		WHERE s.kind=? AND s.id=?`, accounts, sessions, id).Scan(&sessionData, &accountData)
	if err == sql.ErrNoRows {
		return identity{}, unauthorized
	}
	if err != nil {
		return identity{}, err
	}
	if err := json.Unmarshal(sessionData, &s); err != nil {
		return identity{}, err
	}
	if err := json.Unmarshal(accountData, &a); err != nil {
		return identity{}, err
	}
	now := m.now().Unix()
	want := s.AccessHash
	if refresh {
		want = s.RefreshHash
	}
	if s.Expires <= now || (!refresh && s.AccessUntil <= now) || !hmac.Equal([]byte(digest(t)), []byte(want)) {
		return identity{}, unauthorized
	}
	if s.ID != id || s.Epoch != a.Epoch {
		return identity{}, unauthorized
	}
	return identity{s, a}, nil
}

func (m *market) refresh(w http.ResponseWriter, r *http.Request) error {
	var req struct {
		Token string `json:"refresh_token"`
	}
	if err := decode(r, &req); err != nil {
		return err
	}
	var result tokens
	err := m.write(r.Context(), func(tx *queries) error {
		i, err := m.authenticate(tx, req.Token, true)
		if err != nil {
			return err
		}
		result = i.rotate(m.now(), i.account)
		return put(tx, sessions, i.ID, i.session)
	})
	if err != nil {
		return err
	}
	respond(w, 200, result)
	return nil
}

func (m *market) logout(w http.ResponseWriter, r *http.Request) error {
	var req struct {
		Token string `json:"refresh_token"`
	}
	if err := decode(r, &req); err != nil {
		return err
	}
	err := m.write(r.Context(), func(tx *queries) error {
		i, err := m.authenticate(tx, req.Token, true)
		if err != nil {
			return err
		}
		if err := tx.exec(`DELETE FROM wtf_records WHERE kind=? AND id=?`, sessions, i.ID); err != nil {
			return err
		}
		return m.audit(tx, i.Account, "logout", "")
	})
	if err != nil {
		return err
	}
	w.WriteHeader(204)
	return nil
}

func (m *market) checkOTC(i identity, operation, code string) error {
	if code == "" || i.Operation != operation || i.OTCUntil <= m.now().Unix() ||
		!hmac.Equal([]byte(digest(code)), []byte(i.OTCHash)) {
		return apiError{403, "fresh PIN approval required for " + operation}
	}
	return nil
}

// The operation and consumption of its approval commit in the same transaction.
func (m *market) change(r *http.Request, code string, fn func(*queries, identity) error) error {
	return m.write(r.Context(), func(tx *queries) error {
		i, err := m.authenticate(tx, bearer(r), false)
		if err != nil {
			return err
		}
		if err := m.checkOTC(i, r.URL.Path, code); err != nil {
			return err
		}
		i.OTCHash, i.Operation, i.OTCUntil = "", "", 0
		if err := put(tx, sessions, i.ID, i.session); err != nil {
			return err
		}
		return fn(tx, i)
	})
}

func (m *market) current(r *http.Request) (identity, error) {
	return m.authenticate(m.read(r.Context()), bearer(r), false)
}

var pinPattern = regexp.MustCompile(`^[0-9]{6,12}$`)

func (m *market) derive(pin string, salt []byte) ([]byte, error) {
	select {
	case m.pins <- struct{}{}:
		defer func() { <-m.pins }()
	default:
		return nil, tooMany
	}
	h := hmac.New(sha512.New, m.pepper)
	h.Write([]byte(pin))
	return argon2.IDKey(h.Sum(nil), salt, 3, 64*1024, 1, 32), nil
}

func (m *market) setPIN(w http.ResponseWriter, r *http.Request) error {
	var req struct {
		PIN string `json:"pin"`
		OTC string `json:"otc"`
	}
	if err := decode(r, &req); err != nil {
		return err
	}
	if !pinPattern.MatchString(req.PIN) {
		return bad("use a 6 to 12 digit security PIN")
	}
	i, err := m.current(r)
	if err != nil {
		return err
	}
	initial := len(i.account.PIN) == 0
	if !initial {
		if err := m.checkOTC(i, r.URL.Path, req.OTC); err != nil {
			return err
		}
	}
	salt := make([]byte, 16)
	rand.Read(salt)
	hash, err := m.derive(req.PIN, salt)
	if err != nil {
		return err
	}
	err = m.write(r.Context(), func(tx *queries) error {
		i, err := m.authenticate(tx, bearer(r), false)
		if err != nil {
			return err
		}
		if len(i.account.PIN) != 0 {
			if err := m.checkOTC(i, r.URL.Path, req.OTC); err != nil {
				return err
			}
		}
		i.account.PIN, i.account.Salt = hash, salt
		i.account.Attempts, i.account.LockedUntil = 0, 0
		i.account.Epoch++
		i.Epoch = i.account.Epoch // invalidate other sessions and their approvals
		i.OTCHash, i.Operation, i.OTCUntil = "", "", 0
		if err := put(tx, sessions, i.ID, i.session); err != nil {
			return err
		}
		if err := put(tx, accounts, i.Account, i.account); err != nil {
			return err
		}
		return m.audit(tx, i.Account, r.URL.Path, "")
	})
	if err != nil {
		return err
	}
	w.WriteHeader(204)
	return nil
}

func (m *market) otc(w http.ResponseWriter, r *http.Request) error {
	var req struct {
		PIN       string `json:"pin"`
		Operation string `json:"operation"`
	}
	if err := decode(r, &req); err != nil {
		return err
	}
	switch req.Operation {
	case "/auth/pin", "/author/certify", "/author/revoke", "/plugin/publish", "/plugin/edit", "/plugin/delete":
	default:
		return bad("unknown operation")
	}
	i, err := m.current(r)
	if err != nil {
		return err
	}
	if len(i.account.PIN) == 0 || !pinPattern.MatchString(req.PIN) {
		return forbidden
	}
	if i.account.LockedUntil > m.now().Unix() {
		return tooMany
	}
	// Do the memory-hard step outside the transaction, then re-check
	// the credentials, salt and counter before committing a decision.
	hash, err := m.derive(req.PIN, i.account.Salt)
	if err != nil {
		return err
	}
	var code string
	err = m.write(r.Context(), func(tx *queries) error {
		current, err := m.authenticate(tx, bearer(r), false)
		if err != nil {
			return err
		}
		a := current.account
		now := m.now()
		if a.LockedUntil > now.Unix() {
			return tooMany
		}
		if !bytes.Equal(a.Salt, i.account.Salt) {
			return forbidden
		}
		if !hmac.Equal(hash, a.PIN) {
			a.Attempts++
			if a.Attempts >= 5 {
				a.Attempts = 0
				a.LockedUntil = now.Add(15 * time.Minute).Unix()
			}
			return put(tx, accounts, current.Account, a)
		}
		a.Attempts, a.LockedUntil = 0, 0
		if err := put(tx, accounts, current.Account, a); err != nil {
			return err
		}
		code = token()
		current.OTCHash, current.Operation = digest(code), req.Operation
		current.OTCUntil = now.Add(5 * time.Minute).Unix()
		return put(tx, sessions, current.ID, current.session)
	})
	if err != nil {
		return err
	}
	if code == "" {
		return forbidden
	}
	respond(w, 200, map[string]any{"otc": code, "expires_in": 300})
	return nil
}
