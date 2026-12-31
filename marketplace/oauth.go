package main

import (
	"encoding/json"
	"errors"
	"html/template"
	"io"
	"net/http"
	"net/url"
	"strings"
	"sync"
	"time"
)

// Pending PKCE state is intentionally short-lived and never written to disk.
// The user must confirm the code displayed in their local CLI in the browser;
// following somebody else's sign-in link alone cannot authorize their CLI.
type pendingLogins struct {
	sync.Mutex
	devices map[string]*pending
	states  map[string]*pending
}

type pending struct {
	state, verifier, userCode, confirmation, account, status string
	expires                                                  int64
}

const loginTime = 10 * time.Minute

func (m *market) login(w http.ResponseWriter, _ *http.Request) error {
	p := &m.logins
	p.Lock()
	if p.devices == nil {
		p.devices = make(map[string]*pending)
		p.states = make(map[string]*pending)
	}
	now := m.now()
	for id, d := range p.devices {
		if d.expires <= now.Unix() {
			delete(p.devices, id)
			delete(p.states, d.state)
			delete(p.states, d.confirmation)
		}
	}
	if len(p.devices) >= 4096 {
		p.Unlock()
		return tooMany
	}
	code := token()
	d := &pending{state: token(), verifier: token(), userCode: strings.ToUpper(token()[:8]),
		status: "pending", expires: now.Add(loginTime).Unix()}
	p.devices[digest(code)] = d
	p.states[d.state] = d
	p.Unlock()
	params := url.Values{
		"client_id": {m.clientID}, "response_type": {"code"}, "scope": {"openid"},
		"state": {d.state}, "redirect_uri": {m.origin + "/auth/callback"}, "prompt": {"select_account"},
		"code_challenge": {digest(d.verifier)}, "code_challenge_method": {"S256"},
	}
	respond(w, 200, map[string]any{
		"login_url":   m.provider + "/api/oauth/authorize?" + params.Encode(),
		"device_code": code, "user_code": d.userCode, "expires_in": int(loginTime.Seconds()), "interval": 2,
	})
	return nil
}

var providerClient = http.Client{
	Timeout:       10 * time.Second,
	CheckRedirect: func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse },
}

func providerJSON(req *http.Request, dst any) error {
	res, err := providerClient.Do(req)
	if err != nil {
		return err
	}
	defer res.Body.Close()
	if res.StatusCode != 200 {
		return errors.New("ClemSSO rejected login")
	}
	return json.NewDecoder(io.LimitReader(res.Body, 64<<10)).Decode(dst)
}

func (m *market) exchange(r *http.Request, code, verifier string) (string, error) {
	params := url.Values{
		"client_id": {m.clientID}, "client_secret": {m.clientSecret},
		"redirect_uri": {m.origin + "/auth/callback"},
		"grant_type":   {"authorization_code"}, "code": {code}, "code_verifier": {verifier},
	}
	req, err := http.NewRequestWithContext(r.Context(), "POST", m.provider+"/api/oauth/token", strings.NewReader(params.Encode()))
	if err != nil {
		return "", err
	}
	req.Header.Set("Content-Type", "application/x-www-form-urlencoded")
	var t struct {
		Access string `json:"access_token"`
	}
	if err := providerJSON(req, &t); err != nil || t.Access == "" {
		return "", errors.New("ClemSSO token exchange failed")
	}
	req, err = http.NewRequestWithContext(r.Context(), "GET", m.provider+"/api/oauth/userinfo", nil)
	if err != nil {
		return "", err
	}
	req.Header.Set("Authorization", "Bearer "+t.Access)
	var user struct {
		Sub string `json:"sub"`
	}
	if err := providerJSON(req, &user); err != nil || user.Sub == "" {
		return "", errors.New("ClemSSO identity unavailable")
	}
	return digest(m.provider + "\x00" + user.Sub), nil
}

var approval = template.Must(template.New("approval").Parse(`<!doctype html>
<meta charset="utf-8"><title>WTF CLI sign-in</title>
<h1>Authorize the WTF CLI?</h1>
<p>Only continue if you started this sign-in. Enter the code shown in your terminal. Keep your security PIN in the CLI.</p>
<form action="/auth/callback" method="post" autocomplete="off">
<input type="hidden" name="confirmation" value="{{.}}">
<label>Sign-in code <input name="user_code" maxlength="8" autofocus></label>
<button name="decision" value="allow">Authorize</button>
<button name="decision" value="deny">Cancel</button></form>`))

func (m *market) callback(w http.ResponseWriter, r *http.Request) error {
	q := r.URL.Query()
	p := &m.logins
	p.Lock()
	d := p.states[q.Get("state")]
	if d == nil || d.expires <= m.now().Unix() || d.confirmation != "" {
		p.Unlock()
		return bad("unknown or expired sign-in")
	}
	delete(p.states, d.state)
	p.Unlock()
	if q.Get("error") != "" || q.Get("code") == "" {
		p.Lock()
		d.status = "denied"
		p.Unlock()
		io.WriteString(w, "Sign-in cancelled. You can close this tab.")
		return nil
	}
	account, err := m.exchange(r, q.Get("code"), d.verifier)
	p.Lock()
	if err != nil || d.expires <= m.now().Unix() {
		d.status = "denied"
		p.Unlock()
		return apiError{502, "ClemSSO sign-in failed. Restart wtf login."}
	}
	d.account, d.confirmation, d.verifier = account, token(), ""
	p.states[d.confirmation] = d
	p.Unlock()
	// Browsers can send a null Origin for a form with no-referrer. Send
	// only the origin; keep the callback code and state out of Referer.
	w.Header().Set("Referrer-Policy", "origin")
	w.Header().Set("Content-Type", "text/html; charset=utf-8")
	return approval.Execute(w, d.confirmation)
}

func (m *market) approve(w http.ResponseWriter, r *http.Request) error {
	if r.Header.Get("Origin") != m.origin || r.ParseForm() != nil {
		return forbidden
	}
	p := &m.logins
	p.Lock()
	code := r.PostForm.Get("confirmation")
	d := p.states[code]
	if d == nil || d.confirmation == "" || d.confirmation != code || d.expires <= m.now().Unix() {
		p.Unlock()
		return bad("unknown or expired sign-in")
	}
	delete(p.states, code)
	if r.PostForm.Get("decision") != "allow" || strings.ToUpper(strings.TrimSpace(r.PostForm.Get("user_code"))) != d.userCode {
		d.status = "denied"
		p.Unlock()
		io.WriteString(w, "Sign-in denied. Restart wtf login to try again.")
		return nil
	}
	d.status = "approved"
	p.Unlock()
	io.WriteString(w, "WTF CLI authorized. You can close this tab.")
	return nil
}

func (p *pendingLogins) poll(code string, now int64) (string, string) {
	p.Lock()
	defer p.Unlock()
	k := digest(code)
	d := p.devices[k]
	if d == nil {
		return "expired", ""
	}
	if d.expires <= now {
		d.status = "expired"
	}
	if d.status != "pending" {
		delete(p.devices, k)
		delete(p.states, d.state)
		delete(p.states, d.confirmation)
	}
	return d.status, d.account
}

func (m *market) status(w http.ResponseWriter, r *http.Request) error {
	if bearer(r) == "" || r.URL.RawQuery != "" {
		return unauthorized
	}
	status, account := m.logins.poll(bearer(r), m.now().Unix())
	if status != "approved" {
		respond(w, 200, map[string]string{"status": status})
		return nil
	}
	var result tokens
	err := m.write(r.Context(), func(tx *queries) error {
		a, err := load[accountRecord](tx, accounts, account)
		if err == notFound {
			err = put(tx, accounts, account, a)
		}
		if err != nil {
			return err
		}
		now := m.now()
		s := session{ID: token(), Account: account, Epoch: a.Epoch, Expires: now.Add(30 * 24 * time.Hour).Unix()}
		result = s.rotate(now, a)
		if err := put(tx, sessions, s.ID, s); err != nil {
			return err
		}
		return m.audit(tx, account, "login", "")
	})
	if err != nil {
		return err
	}
	respond(w, 200, result)
	return nil
}
