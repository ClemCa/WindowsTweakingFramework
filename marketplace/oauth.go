package main

import (
	_ "embed"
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
// OAuth state binds the browser callback to the device that started login.
// Only that CLI holds the separate credential used to collect the session.
type pendingLogins struct {
	sync.Mutex
	devices map[string]*pending
	states  map[string]*pending
}

type pending struct {
	state, verifier, account, status string
	expires, deadline                int64
}

const loginTime = 10 * time.Minute
const linkTime = time.Minute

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
		}
	}
	if len(p.devices) >= 4096 {
		p.Unlock()
		return tooMany
	}
	code, link := token(), token()
	d := &pending{state: "link:" + digest(link), status: "pending",
		expires: now.Add(linkTime).Unix(), deadline: now.Add(loginTime).Unix()}
	p.devices[digest(code)] = d
	p.states[d.state] = d
	p.Unlock()
	respond(w, 200, map[string]any{
		"login_url":   m.origin + "/auth/start?ticket=" + link,
		"device_code": code, "expires_in": int(loginTime.Seconds()), "interval": 2,
	})
	return nil
}

func (m *market) browserCookie(state, value string, age int) *http.Cookie {
	return &http.Cookie{Name: "wtf-login-" + state, Value: value, MaxAge: age,
		Path: "/auth/callback", Secure: strings.HasPrefix(m.origin, "https://"),
		HttpOnly: true, SameSite: http.SameSiteLaxMode}
}

func (m *market) startLogin(w http.ResponseWriter, r *http.Request) error {
	p := &m.logins
	key := "link:" + digest(r.URL.Query().Get("ticket"))
	p.Lock()
	d := p.states[key]
	if d == nil || d.expires <= m.now().Unix() {
		p.Unlock()
		return apiError{http.StatusGone, "Sign-in link used or expired. Restart wtf login."}
	}
	// Replace the ticket atomically, before returning the provider redirect.
	// The callback state is a commitment to a secret held only by this browser.
	delete(p.states, key)
	browser, verifier := token(), token()
	state := digest(browser)
	d.state, d.verifier, d.expires = state, verifier, d.deadline
	p.states[state] = d
	p.Unlock()
	http.SetCookie(w, m.browserCookie(state, browser, int(loginTime.Seconds())))
	params := url.Values{
		"client_id": {m.clientID}, "response_type": {"code"}, "scope": {"openid"},
		"state": {state}, "redirect_uri": {m.origin + "/auth/callback"}, "prompt": {"select_account"},
		"code_challenge": {digest(verifier)}, "code_challenge_method": {"S256"},
	}
	http.Redirect(w, r, m.provider+"/api/oauth/authorize?"+params.Encode(), http.StatusFound)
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

//go:embed signin.html
var signInHTML string
var signInPage = template.Must(template.New("signin").Parse(signInHTML))

func renderSignIn(w http.ResponseWriter, success bool) error {
	nonce := token()
	w.Header().Set("Content-Security-Policy", "default-src 'none'; style-src 'nonce-"+nonce+"'; form-action 'none'; frame-ancestors 'none'; base-uri 'none'")
	w.Header().Set("Content-Type", "text/html; charset=utf-8")
	return signInPage.Execute(w, struct {
		Nonce   string
		Success bool
	}{nonce, success})
}

func (m *market) callback(w http.ResponseWriter, r *http.Request) error {
	q := r.URL.Query()
	state := q.Get("state")
	cookie, err := r.Cookie("wtf-login-" + state)
	if err != nil || digest(cookie.Value) != state {
		return bad("Return to the original browser or restart wtf login.")
	}
	p := &m.logins
	p.Lock()
	d := p.states[state]
	if d == nil || d.expires <= m.now().Unix() {
		p.Unlock()
		return bad("unknown or expired sign-in")
	}
	delete(p.states, d.state)
	p.Unlock()
	http.SetCookie(w, m.browserCookie(state, "", -1))
	if q.Get("error") != "" || q.Get("code") == "" {
		p.Lock()
		d.status = "denied"
		p.Unlock()
		return renderSignIn(w, false)
	}
	account, err := m.exchange(r, q.Get("code"), d.verifier)
	p.Lock()
	if err != nil || d.expires <= m.now().Unix() {
		d.status = "denied"
		p.Unlock()
		return apiError{502, "ClemSSO sign-in failed. Restart wtf login."}
	}
	d.account, d.verifier, d.status = account, "", "approved"
	p.Unlock()
	return renderSignIn(w, true)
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
