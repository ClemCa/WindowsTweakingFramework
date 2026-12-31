package main

import (
	"bytes"
	"database/sql"
	"encoding/json"
	"io"
	"net/http"
	"net/http/httptest"
	"net/url"
	"os"
	"path/filepath"
	"regexp"
	"strings"
	"sync"
	"testing"
	"time"

	"github.com/joho/godotenv"
	_ "modernc.org/sqlite"
	"windows-tweaking-framework/marketplace/internal/signing"
)

const (
	testOrigin = "https://market.example"
	testPIN    = "069213"
)

type fixture struct {
	*market
	t       *testing.T
	handler http.Handler
	clock   time.Time
	dir     string
}

// Exercise the actual schema and handlers without production credentials.
// The SQLite driver is linked only into the test binary.
func testDB(t *testing.T, path string) *sql.DB {
	t.Helper()
	db, err := sql.Open("sqlite", path)
	if err != nil {
		t.Fatal(err)
	}
	db.SetMaxOpenConns(1)
	t.Cleanup(func() { db.Close() })
	return db
}

func TestCLIService(t *testing.T) {
	if os.Getenv("WTF_TEST_MARKET_SERVICE") != "1" {
		t.Skip("started by the CLI integration test")
	}
	if !strings.HasPrefix(os.Getenv("MARKETPLACE_ADDR"), "127.0.0.1:") {
		t.Fatal("expected a loopback test server")
	}
	if err := godotenv.Load(); err != nil {
		t.Fatal("could not load generated test .env")
	}
	if err := serve(testDB(t, ":memory:")); err != nil {
		t.Fatal(err)
	}
}

func TestProjectCredentials(t *testing.T) {
	f := newFixture(t)
	t.Setenv("CLEMSSO_CLIENT_ID", "test")
	t.Setenv("CLEMSSO_CLIENT_SECRET", "test-secret")
	t.Setenv("CLEMSSO_ORIGIN", "https://login.example")
	t.Setenv("MARKETPLACE_ORIGIN", testOrigin)
	t.Setenv("MARKETPLACE_CA", filepath.Join(f.dir, "unmounted"))
	value, err := f.ca.EncodeCredentials(f.pepper)
	if err != nil {
		t.Fatal(err)
	}
	t.Setenv("MARKETPLACE_CREDENTIALS_BASE64", value)
	cfg, err := settings()
	if err != nil || cfg.clientSecret != "test-secret" || !cfg.ca.Root.Equal(f.ca.Root) || !cfg.ca.Issuer.Equal(f.ca.Issuer) || !bytes.Equal(cfg.pepper, f.pepper) {
		t.Fatal("project credentials did not preserve the marketplace identity")
	}
	if _, _, err := signing.DecodeCredentials(value, f.ca.Issuer.NotAfter); err == nil {
		t.Fatal("accepted expired credentials")
	}
	if _, err := f.ca.EncodeCredentials(f.pepper[:31]); err == nil {
		t.Fatal("exported short PIN secret")
	}
	t.Setenv("MARKETPLACE_CA", filepath.Join(f.dir, "issuer"))
	for _, invalid := range []string{"", "do-not-log-this", value[:len(value)/2]} {
		t.Setenv("MARKETPLACE_CREDENTIALS_BASE64", invalid)
		if _, err := settings(); err == nil || !strings.Contains(err.Error(), "MARKETPLACE_CREDENTIALS_BASE64") ||
			(invalid != "" && strings.Contains(err.Error(), invalid)) {
			t.Fatal("invalid credentials must fail without disclosure or file fallback")
		}
	}
}

func newFixture(t *testing.T) *fixture {
	t.Helper()
	// The provider accepts synthetic codes of the form subject:challenge.
	// It independently checks the verifier sent to the token endpoint.
	sso := httptest.NewServer(http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		switch r.Method + " " + r.URL.Path {
		case "POST /api/oauth/token":
			sub, challenge, _ := strings.Cut(r.PostFormValue("code"), ":")
			if sub == "" || challenge != digest(r.PostFormValue("code_verifier")) ||
				r.PostFormValue("grant_type") != "authorization_code" || r.PostFormValue("client_id") != "test" ||
				r.PostFormValue("client_secret") != "test-secret+&=" || r.URL.RawQuery != "" ||
				r.PostFormValue("redirect_uri") != testOrigin+"/auth/callback" {
				w.WriteHeader(400)
				return
			}
			respond(w, 200, map[string]string{"access_token": "provider-" + sub})
		case "GET /api/oauth/userinfo":
			sub, ok := strings.CutPrefix(bearer(r), "provider-")
			if !ok {
				w.WriteHeader(401)
				return
			}
			respond(w, 200, map[string]string{"sub": sub})
		default:
			w.WriteHeader(404)
		}
	}))
	t.Cleanup(sso.Close)
	dir := t.TempDir()
	root, issuer := filepath.Join(dir, "root"), filepath.Join(dir, "issuer")
	now := time.Now().UTC().Truncate(time.Second)
	if err := signing.Provision("", root, now); err != nil {
		t.Fatal(err)
	}
	if err := signing.Provision(root, issuer, now); err != nil {
		t.Fatal(err)
	}
	ca, err := signing.Load(issuer, now)
	if err != nil {
		t.Fatal(err)
	}
	m, err := openMarket(config{ca: ca, pepper: bytes.Repeat([]byte{7}, 32),
		clientID: "test", clientSecret: "test-secret+&=", provider: sso.URL, origin: testOrigin}, testDB(t, filepath.Join(dir, "test.db")))
	if err != nil {
		t.Fatal(err)
	}
	f := &fixture{market: m, t: t, clock: now, handler: m.routes(), dir: dir}
	m.now = func() time.Time { return f.clock }
	return f
}

func (f *fixture) request(method, path, auth string, body any) *httptest.ResponseRecorder {
	var data io.Reader
	contentType := "application/json"
	switch v := body.(type) {
	case url.Values:
		contentType, data = "application/x-www-form-urlencoded", strings.NewReader(v.Encode())
	case nil:
	default:
		raw, err := json.Marshal(v)
		if err != nil {
			panic(err)
		}
		data = bytes.NewReader(raw)
	}
	r := httptest.NewRequest(method, path, data)
	r.Header.Set("Content-Type", contentType)
	r.Header.Set("Origin", testOrigin)
	if auth != "" {
		r.Header.Set("Authorization", "Bearer "+auth)
	}
	w := httptest.NewRecorder()
	f.handler.ServeHTTP(w, r)
	return w
}

func (f *fixture) call(method, path, auth string, body any, status int) []byte {
	f.t.Helper()
	w := f.request(method, path, auth, body)
	if w.Code != status || w.Header().Get("Cache-Control") != "no-store" {
		f.t.Fatalf("%s %s: got %d (%s), want %d with no-store", method, path, w.Code, w.Body, status)
	}
	return w.Body.Bytes()
}

func decoded[T any](t *testing.T, data []byte) T {
	t.Helper()
	var v T
	if err := json.Unmarshal(data, &v); err != nil {
		t.Fatal(err)
	}
	return v
}

type device struct {
	URL    string `json:"login_url"`
	Code   string `json:"device_code"`
	User   string `json:"user_code"`
	params url.Values
}

func (f *fixture) begin() device {
	f.t.Helper()
	d := decoded[device](f.t, f.call("POST", "/auth/login", "", nil, 200))
	u, err := url.Parse(d.URL)
	if err != nil {
		f.t.Fatal(err)
	}
	d.params = u.Query()
	if !strings.HasPrefix(d.URL, f.provider+"/api/oauth/authorize?") || d.params.Get("redirect_uri") != f.origin+"/auth/callback" ||
		d.params.Get("code_challenge_method") != "S256" || d.params.Has("client_secret") || strings.Contains(d.URL, "test-secret") ||
		d.params.Get("scope") != "openid" || d.params.Get("response_type") != "code" || len(d.Code) != 43 || len(d.User) != 8 ||
		strings.Contains(d.URL, d.Code) || strings.Contains(d.URL, d.User) {
		f.t.Fatal("wrong login URL or credentials")
	}
	return d
}

func (f *fixture) form(d device, sub string) url.Values {
	f.t.Helper()
	callback := "/auth/callback?state=" + d.params.Get("state") + "&code=" + sub + ":" + d.params.Get("code_challenge")
	w := f.request("GET", callback, "", nil)
	match := regexp.MustCompile(`name="confirmation" value="([^"]+)"`).FindStringSubmatch(w.Body.String())
	if w.Code != 200 || len(match) != 2 || strings.Contains(w.Body.String(), d.User) ||
		w.Header().Get("Referrer-Policy") != "origin" {
		f.t.Fatal("missing or unsafe approval form")
	}
	f.call("GET", callback, "", nil, 400)
	return url.Values{"decision": {"allow"}, "user_code": {d.User}, "confirmation": {match[1]}}
}

func (f *fixture) poll(d device) tokens {
	f.t.Helper()
	return decoded[tokens](f.t, f.call("GET", "/auth/status", d.Code, nil, 200))
}

func (f *fixture) signin(sub string) tokens {
	f.t.Helper()
	d := f.begin()
	f.call("POST", "/auth/callback", "", f.form(d, sub), 200)
	s := f.poll(d)
	if s.Status != "approved" || s.Refresh == "" || s.Access == "" || s.Refresh == s.Access || s.Expires != 900 {
		f.t.Fatal("no session")
	}
	if s.NeedsPIN {
		f.call("POST", "/auth/pin", s.Access, map[string]string{"pin": testPIN}, 204)
	}
	return s
}

func (f *fixture) approval(s tokens, operation string) string {
	f.t.Helper()
	return decoded[struct{ OTC string }](f.t, f.call("POST", "/auth/otc", s.Access,
		map[string]string{"pin": testPIN, "operation": operation}, 200)).OTC
}

func TestDeviceLogin(t *testing.T) {
	f := newFixture(t)
	d := f.begin()
	f.call("GET", "/auth/status?device_code="+d.Code, "", nil, 401)
	f.call("GET", "/auth/status?other=1", d.Code, nil, 401)
	f.call("POST", "/auth/status", d.Code, nil, 405)
	f.call("GET", "/auth/callback?state=unknown&code=123", "", nil, 400)
	if f.poll(d).Status != "pending" {
		t.Fatal("login was not pending")
	}
	form := f.form(d, "ada")
	r := httptest.NewRequest("POST", "/auth/callback", strings.NewReader(form.Encode()))
	r.Header.Set("Content-Type", "application/x-www-form-urlencoded")
	r.Header.Set("Origin", "https://elsewhere.example")
	w := httptest.NewRecorder()
	f.handler.ServeHTTP(w, r)
	if w.Code != 403 || f.poll(d).Status != "pending" {
		t.Fatal("accepted foreign origin or authorized before user approval")
	}
	f.call("POST", "/auth/callback", "", form, 200)
	f.call("POST", "/auth/callback", "", form, 400)
	f.call("HEAD", "/auth/status", d.Code, nil, 405)
	var wg sync.WaitGroup
	results := make(chan string, 8)
	for range cap(results) {
		wg.Go(func() {
			w := f.request("GET", "/auth/status", d.Code, nil)
			var s tokens
			json.Unmarshal(w.Body.Bytes(), &s)
			results <- s.Status
		})
	}
	wg.Wait()
	close(results)
	counts := map[string]int{}
	for status := range results {
		counts[status]++
	}
	if counts["approved"] != 1 || counts["expired"] != 7 {
		t.Fatalf("device authorization reused: %v", counts)
	}
	d = f.begin()
	form = f.form(d, "ada")
	form.Set("user_code", "wrong")
	f.call("POST", "/auth/callback", "", form, 200)
	if f.poll(d).Status != "denied" {
		t.Fatal("wrong confirmation code")
	}
	d = f.begin()
	f.call("GET", "/auth/callback?state="+d.params.Get("state")+"&error=access_denied", "", nil, 200)
	if f.poll(d).Status != "denied" {
		t.Fatal("SSO denial was ignored")
	}
	d = f.begin()
	f.call("GET", "/auth/callback?state="+d.params.Get("state")+"&code=bogus", "", nil, 502)
	if f.poll(d).Status != "denied" {
		t.Fatal("provider exchange failure was ignored")
	}
	d = f.begin()
	f.clock = f.clock.Add(loginTime)
	if f.poll(d).Status != "expired" {
		t.Fatal("expired login")
	}
}

func TestSessionPINAndApprovals(t *testing.T) {
	f := newFixture(t)
	a, b := f.signin("ada"), f.signin("ada")
	if !a.NeedsPIN || b.NeedsPIN {
		t.Fatal("PIN enrollment")
	}
	f.call("POST", "/auth/pin", a.Access, map[string]string{"pin": "1234"}, 400)
	f.call("POST", "/auth/pin", a.Access, map[string]string{"pin": testPIN}, 403)
	f.call("POST", "/auth/otc", a.Access, map[string]string{"operation": "/auth/logout", "pin": testPIN}, 400)
	change := map[string]string{"pin": "891245", "otc": f.approval(a, "/author/certify")}
	f.call("POST", "/auth/pin", a.Access, change, 403)
	change["otc"] = f.approval(a, "/auth/pin")
	f.call("POST", "/auth/pin", b.Access, change, 403)
	f.clock = f.clock.Add(5 * time.Minute)
	f.call("POST", "/auth/pin", a.Access, change, 403)
	change["otc"] = f.approval(a, "/auth/pin")
	f.call("POST", "/auth/pin", a.Access, change, 204)
	f.call("POST", "/auth/pin", a.Access, change, 403)
	f.call("GET", "/author/info", b.Access, nil, 401)
	refresh := func(tkn tokens, status int) []byte {
		return f.call("POST", "/auth/refresh", "", map[string]string{"refresh_token": tkn.Refresh}, status)
	}
	refresh(b, 401)
	f.call("GET", "/author/info", a.Refresh, nil, 401)
	for range 5 {
		f.call("POST", "/auth/otc", a.Access, map[string]string{"operation": "/plugin/publish", "pin": testPIN}, 403)
	}
	valid := map[string]string{"operation": "/auth/pin", "pin": change["pin"]}
	f.call("POST", "/auth/otc", a.Access, valid, 429)
	f.clock = f.clock.Add(15 * time.Minute)
	f.call("GET", "/author/info", a.Access, nil, 401)
	newSession := decoded[tokens](t, refresh(a, 200))
	refresh(a, 401)
	f.call("POST", "/auth/otc", newSession.Access, valid, 200)
	f.call("POST", "/auth/logout", "", map[string]string{"refresh_token": newSession.Refresh}, 204)
	refresh(newSession, 401)
	f.call("GET", "/author/info", newSession.Access, nil, 401)
	b = f.signin("ada")
	f.clock = f.clock.Add(30 * 24 * time.Hour)
	refresh(b, 401)
}

func TestConfigurationBinding(t *testing.T) {
	f := newFixture(t)
	c := f.config
	if err := f.db.Close(); err != nil {
		t.Fatal(err)
	}
	c.pepper = make([]byte, 32)
	if m, err := openMarket(c, testDB(t, filepath.Join(f.dir, "test.db"))); err == nil {
		m.db.Close()
		t.Fatal("changed PIN key unnoticed")
	}
	for _, s := range []string{"http://somewhere.example", "https://a:b@host", "https://server/", "https://server?test"} {
		if originOK(s) {
			t.Errorf("accepted origin %s", s)
		}
	}
	for _, s := range []string{testOrigin, "http://127.0.0.1:8081", "http://[::1]:8081"} {
		if !originOK(s) {
			t.Errorf("rejected origin %s", s)
		}
	}
	dir := f.dir
	t.Setenv("MARKETPLACE_CA", filepath.Join(dir, "issuer"))
	t.Setenv("MARKETPLACE_PIN_KEY", filepath.Join(dir, "pin.key"))
	t.Setenv("CLEMSSO_CLIENT_ID", "test")
	t.Setenv("CLEMSSO_CLIENT_SECRET", " ")
	if _, err := settings(); err == nil || !strings.Contains(err.Error(), "CLEMSSO_CLIENT_SECRET") {
		t.Fatal("accepted a blank client secret")
	}
	t.Setenv("CLEMSSO_CLIENT_SECRET", "test-secret")
	t.Setenv("MARKETPLACE_ORIGIN", testOrigin)
	t.Setenv("CLEMSSO_ORIGIN", "https://login.example")
	if err := os.WriteFile(filepath.Join(dir, "pin.key"), c.pepper, 0600); err != nil {
		t.Fatal(err)
	}
	if cfg, err := settings(); err != nil || cfg.origin != testOrigin {
		t.Fatalf("marketplace origin override: %q, %v", cfg.origin, err)
	}
	t.Setenv("MARKETPLACE_ORIGIN", "")
	if cfg, err := settings(); err != nil || cfg.origin != "https://wtf-marketplace.clemcastuff.com" {
		t.Fatalf("default marketplace origin: %q, %v", cfg.origin, err)
	}
	t.Setenv("CLEMSSO_ORIGIN", "http://localhost")
	if _, err := settings(); err == nil {
		t.Fatal("accepted insecure issuer")
	}
}
