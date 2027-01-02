package main

import (
	"bytes"
	"context"
	"crypto/mldsa"
	"crypto/x509"
	"encoding/base64"
	"encoding/json"
	"mime/multipart"
	"net/http/httptest"
	"path/filepath"
	"strings"
	"testing"
	"time"

	"windows-tweaking-framework/marketplace/internal/signing"
)

func keypair(t *testing.T) (*mldsa.PrivateKey, []byte) {
	t.Helper()
	key, err := mldsa.GenerateKey(mldsa.MLDSA87())
	if err != nil {
		t.Fatal(err)
	}
	pub, err := x509.MarshalPKIXPublicKey(key.Public())
	if err != nil {
		t.Fatal(err)
	}
	return key, pub
}

func (f *fixture) enrollment(s tokens, id string, key *mldsa.PrivateKey) map[string]any {
	f.t.Helper()
	otc := f.approval(s, "/author/certify")
	pub, _ := x509.MarshalPKIXPublicKey(key.Public())
	proof, err := key.Sign(nil, signing.Enrollment(f.ca.Root, id, pub, otc), nil)
	if err != nil {
		f.t.Fatal(err)
	}
	return map[string]any{"id": id, "keyType": signing.Algorithm, "key": pub, "proof": proof, "otc": otc}
}

func (f *fixture) certify(s tokens, id string, key *mldsa.PrivateKey) certificate {
	f.t.Helper()
	req := f.enrollment(s, id, key)
	return decoded[certificate](f.t, f.call("POST", "/author/certify", s.Access, req, 201))
}

func TestAuthorCertification(t *testing.T) {
	f := newFixture(t)
	a, b := f.signin("alice"), f.signin("bob")
	author, pub := keypair(t)
	req := f.enrollment(a, "ada", author)
	req["id"] = "core"
	f.call("POST", "/author/certify", a.Access, req, 400)
	req["id"] = "adelaide"
	f.call("POST", "/author/certify", a.Access, req, 400)
	f.call("GET", "/author/info?id=adelaide", "", nil, 404)
	req["id"] = "ada"
	c := decoded[certificate](t, f.call("POST", "/author/certify", a.Access, req, 201))
	f.call("POST", "/author/certify", a.Access, req, 403)
	if !bytes.Equal(c.Key, pub) || c.KeyType != signing.Algorithm || c.ID != "ada" || c.Revoked {
		t.Fatal("wrong certified identity")
	}
	chain, err := signing.VerifyAuthor(f.ca.Root, c.Issuer, c.Certificate, f.clock)
	if err != nil || chain.Author.Subject.CommonName != "ada" || !bytes.Equal(chain.Author.RawSubjectPublicKeyInfo, pub) {
		t.Fatal("wrong CA, key or namespace")
	}
	f.call("POST", "/author/info", a.Access, map[string]string{"readme": "Test profile"}, 204)
	f.call("POST", "/author/info", b.Access, map[string]string{"readme": "Other profile"}, 404)
	other, _ := keypair(t)
	f.call("POST", "/author/certify", b.Access, f.enrollment(b, "ada", other), 409)
	f.call("POST", "/author/certify", b.Access, f.enrollment(b, "bob", author), 409)
	f.call("GET", "/author/info?id=bob", "", nil, 404)
	f.call("POST", "/author/certify", a.Access, f.enrollment(a, "bob", other), 403)
	f.call("POST", "/author/revoke", b.Access, map[string]any{"key": pub, "otc": f.approval(b, "/author/revoke")}, 403)
	renewed := f.certify(a, "ada", author)
	if bytes.Equal(c.Certificate, renewed.Certificate) {
		t.Fatal("missing renewal")
	}
	f.certify(a, "ada", other)
	p := decoded[profile](t, f.call("GET", "/author/info?id=ada", "", nil, 200))
	if len(p.Certificates) != 2 || p.Readme != "Test profile" {
		t.Fatal("unexpected public profile")
	}
	content := []byte("public statement")
	sig, _ := author.Sign(nil, content, nil)
	check := func(body []byte, valid, revoked bool) {
		t.Helper()
		info := decoded[struct {
			Author         string
			Valid, Revoked bool
		}](t, f.call("POST", "/author/verify", "", map[string]any{"key": pub, "content": body, "signature": sig}, 200))
		if info.Author != "ada" || info.Valid != valid || info.Revoked != revoked {
			t.Fatalf("author verification: %+v", info)
		}
	}
	check(content, true, false)
	check([]byte("other statement"), false, false)
	f.call("POST", "/author/revoke", a.Access, map[string]any{"key": pub, "otc": f.approval(a, "/author/revoke")}, 204)
	check(content, false, true)
	f.call("POST", "/author/certify", a.Access, f.enrollment(a, "ada", author), 409)
}

func TestConcurrentCertificationConsumesApprovalOnce(t *testing.T) {
	f := newFixture(t)
	s := f.signin("alice")
	key, _ := keypair(t)
	req := f.enrollment(s, "ada", key)
	status := make(chan int, 2)
	for range 2 {
		go func() { status <- f.request("POST", "/author/certify", s.Access, req).Code }()
	}
	first, second := <-status, <-status
	if min(first, second) != 201 || max(first, second) != 403 {
		t.Fatalf("concurrent use of one PIN approval: %d and %d", first, second)
	}
}

func signedModule(t *testing.T, c certificate, author *mldsa.PrivateKey, id, version string, padding ...string) []byte {
	t.Helper()
	plugin, key := keypair(t)
	payload := "#!/usr/bin/env bun\nthrow Error('must never be run');" + strings.Join(padding, "")
	e := signing.Envelope{
		Issuer: c.Issuer, Certificate: c.Certificate, Key: key,
		Metadata: signing.Metadata{ID: id, Name: "Weather", Version: version, Format: "mjs", Runtime: "bun",
			Permission: "display", API: 1, SHA512: signing.Fingerprint([]byte(payload))},
	}
	e.Delegation, _ = author.Sign(nil, e.DelegationMessage(), nil)
	e.Signature, _ = plugin.Sign(nil, e.ReleaseMessage(), nil)
	raw, err := json.Marshal(e)
	if err != nil {
		t.Fatal(err)
	}
	return []byte(payload + "\n// WTF-SIGNATURE-V1 " + base64.StdEncoding.EncodeToString(raw) + "\n")
}

func (f *fixture) upload(s tokens, otc string, file []byte, metadata string, status int) []byte {
	f.t.Helper()
	var body bytes.Buffer
	writer := multipart.NewWriter(&body)
	writer.WriteField("otc", otc)
	if metadata != "" {
		writer.WriteField("metadata", metadata)
	}
	p, _ := writer.CreateFormFile("plugin", "ignored-name.exe")
	p.Write(file)
	writer.Close()
	r := httptest.NewRequest("POST", "/plugin/publish", &body)
	r.Header.Set("Authorization", "Bearer "+s.Access)
	r.Header.Set("Content-Type", writer.FormDataContentType())
	w := httptest.NewRecorder()
	f.handler.ServeHTTP(w, r)
	if w.Code != status {
		f.t.Fatalf("publish: got %d (%s), want %d", w.Code, w.Body, status)
	}
	return w.Body.Bytes()
}

func TestPublishBindsSignerToAccount(t *testing.T) {
	f := newFixture(t)
	alice := f.signin("alice")
	key, _ := keypair(t)
	c := f.certify(alice, "ada", key)
	file := signedModule(t, c, key, "ada.weather", "1.0.0")
	renewed := f.certify(alice, "ada", key)
	otc := f.approval(alice, "/plugin/publish")

	// Issue valid chains independently of the registry, as could happen if
	// two marketplace databases shared a trust root.
	issue := func(namespace string, signer *mldsa.PrivateKey) []byte {
		t.Helper()
		der, err := f.ca.Certify(namespace, signer.PublicKey(), f.clock)
		if err != nil {
			t.Fatal(err)
		}
		chain := certificate{Issuer: f.ca.Issuer.Raw, Certificate: der}
		return signedModule(t, chain, signer, namespace+".weather", "1.1.0")
	}
	other, pub := keypair(t)
	wrongKey := issue("ada", other)
	f.upload(alice, otc, wrongKey, "", 403) // Unregistered key.
	f.certify(f.signin("bob"), "adam", other)
	f.upload(alice, otc, wrongKey, "", 403) // Registered to another account.
	f.upload(alice, otc, issue("adam", key), "", 403)

	// A mismatched key record must also fail closed.
	if err := f.write(t.Context(), func(tx *queries) error {
		return put(tx, keys, signing.Fingerprint(pub), c)
	}); err != nil {
		t.Fatal(err)
	}
	f.upload(alice, otc, wrongKey, "", 403)
	f.call("GET", "/plugin/download?id=adam.weather", "", nil, 404)
	f.call("GET", "/plugin/download?id=ada.weather", "", nil, 404)
	f.upload(alice, otc, file, "", 201) // Renewal preserves earlier signatures on this key.

	// A separately issued certificate cannot extend the local registration.
	f.clock = renewed.Expires
	alice = f.signin("alice")
	f.upload(alice, f.approval(alice, "/plugin/publish"), issue("ada", key), "", 403)
}

func TestPublishingAndCatalog(t *testing.T) {
	f := newFixture(t)
	a, b := f.signin("alice"), f.signin("bob")
	author, pub := keypair(t)
	c := f.certify(a, "ada", author)
	other, _ := keypair(t)
	f.certify(b, "bob", other)
	const id = "ada.weather"
	const query = "?id=" + id
	const metadata = `{"description":"Today","readme":"Weather report"}`
	v1 := signedModule(t, c, author, id, "1.2.0")
	otc := f.approval(a, "/plugin/publish")
	f.upload(b, f.approval(b, "/plugin/publish"), v1, "", 403)
	f.upload(a, otc, signedModule(t, c, author, "bob.weather", "1.0.0"), "", 400)
	f.upload(a, otc, []byte("unsigned"), "", 400)
	modified := bytes.Clone(v1)
	modified[23] ^= 1
	f.upload(a, otc, modified, "", 400)
	f.upload(a, otc, v1, `{"permission":"desktop"}`, 400)
	var count int
	if err := f.db.QueryRow(`SELECT count(*) FROM wtf_chunks`).Scan(&count); err != nil || count != 0 {
		t.Fatal("upload staging chunks leaked")
	}
	item := decoded[release](t, f.upload(a, otc, v1, metadata, 201))
	if item.Digest != signing.Fingerprint(v1) || item.AuthorKey != signing.Fingerprint(pub) || item.Size != int64(len(v1)) {
		t.Fatal("wrong file metadata")
	}
	f.upload(a, otc, v1, metadata, 403)
	otc = f.approval(a, "/plugin/publish")
	f.upload(a, otc, v1, "", 409)
	v2 := signedModule(t, c, author, id, "1.10.0")
	f.upload(a, otc, v2, `{"description":"Other"}`, 409)
	f.upload(a, otc, v2, "", 201)
	v := decoded[[]release](t, f.call("GET", "/plugin/versions"+query, "", nil, 200))
	if len(v) != 2 || v[0].Version != "1.10.0" || v[1].Version != "1.2.0" || v[0].PluginKey == v[1].PluginKey {
		t.Fatal("wrong version order or delegation")
	}
	w := f.request("GET", "/plugin/download"+query, "", nil)
	if !bytes.Equal(v2, w.Body.Bytes()) || w.Header().Get("Repr-Digest") == "" ||
		!strings.Contains(w.Header().Get("Content-Disposition"), "ada.weather-1.10.0.mjs") {
		t.Fatal("incorrect download")
	}
	if !bytes.Equal(f.call("GET", "/plugin/download"+query+"&version=1.2.0", "", nil, 200), v1) {
		t.Fatal("version-specific download")
	}
	f.call("GET", "/plugin/list?page=0", "", nil, 400)
	f.call("GET", "/plugin/list?per_page=101", "", nil, 400)
	f.call("GET", "/plugin/list?sort_by=bogus", "", nil, 400)
	f.call("GET", "/plugin/list?sort_order=bogus", "", nil, 400)
	for query, want := range map[string]int{
		"author=ada&filter=TODAY&api=1&sort_by=rating&sort_order=desc": 1,
		"api=2": 0, "filter=none": 0, "author=bob": 0, "page=2": 0,
	} {
		results := decoded[struct{ Items []detail }](t, f.call("GET", "/plugin/list?"+query, "", nil, 200))
		if len(results.Items) != want || want == 1 && results.Items[0].Listing.Readme != "" {
			t.Fatalf("list: %s", query)
		}
	}
	f.call("POST", "/plugin/rate", a.Access, review{ID: id, Rating: 5}, 403)
	f.call("POST", "/plugin/rate", b.Access, review{ID: id, Rating: 6}, 400)
	for _, stars := range []int64{5, 3} {
		f.call("POST", "/plugin/rate", b.Access, review{ID: id, Rating: stars}, 204)
	}
	f.call("POST", "/plugin/report", b.Access, map[string]string{"id": id, "reason": "Misleading title"}, 204)
	d := decoded[detail](t, f.call("GET", "/plugin/get"+query, "", nil, 200))
	if d.RatingCount != 1 || d.Rating != 3 || d.Listing.Readme != "Weather report" || d.Version != "1.10.0" {
		t.Fatal("unexpected detail or rating")
	}
	for _, s := range []tokens{b, a} {
		want := 403
		if s == a {
			want = 204
		}
		f.call("POST", "/plugin/edit", s.Access, map[string]any{"id": id, "otc": f.approval(s, "/plugin/edit"),
			"metadata": listingMetadata{Description: "Forecast"}}, want)
		f.call("POST", "/plugin/delete", s.Access, map[string]string{"id": id, "version": "1.10.0",
			"otc": f.approval(s, "/plugin/delete")}, want)
	}
	f.call("GET", "/plugin/download"+query+"&version=1.10.0", "", nil, 404)
	d = decoded[detail](t, f.call("GET", "/plugin/get"+query, "", nil, 200))
	if d.Listing.Description != "Forecast" || d.Version != "1.2.0" {
		t.Fatal("failed to withdraw one version")
	}
	f.upload(a, f.approval(a, "/plugin/publish"), v2, "", 409)
	f.call("POST", "/author/revoke", a.Access, map[string]any{"otc": f.approval(a, "/author/revoke"), "key": pub}, 204)
	f.upload(a, f.approval(a, "/plugin/publish"), signedModule(t, c, author, id, "2.0.0"), "", 403)
	for _, path := range []string{"get", "versions", "download"} {
		f.call("GET", "/plugin/"+path+query, "", nil, 404)
	}
	f.call("POST", "/plugin/delete", a.Access, map[string]string{"id": id, "otc": f.approval(a, "/plugin/delete")}, 204)
	replacement, _ := keypair(t)
	c = f.certify(a, "ada", replacement)
	f.upload(a, f.approval(a, "/plugin/publish"), signedModule(t, c, replacement, id, "2.0.0"), "", 403)
}

func TestPersistenceAndCleanup(t *testing.T) {
	f := newFixture(t)
	a := f.signin("alice")
	key, _ := keypair(t)
	c := f.certify(a, "ada", key)
	file := signedModule(t, c, key, "ada.test", "1.0.0", strings.Repeat("X", chunkSize*2-100))
	f.upload(a, f.approval(a, "/plugin/publish"), file, "", 201)
	var raw []byte
	if err := f.db.QueryRow(`SELECT data FROM wtf_records WHERE kind=? AND id=?`, sessions, strings.Split(a.Access, ".")[0]).Scan(&raw); err != nil || len(raw) == 0 || bytes.Contains(raw, []byte(a.Access)) || bytes.Contains(raw, []byte(a.Refresh)) {
		t.Fatal("session storage")
	}
	r := httptest.NewRequest("GET", "/plugin/download?id=ada.test", nil)
	r.Header.Set("Range", "bytes=524285-524291")
	w := httptest.NewRecorder()
	f.handler.ServeHTTP(w, r)
	if w.Code != 206 || !bytes.Equal(w.Body.Bytes(), file[chunkSize-3:chunkSize+4]) {
		t.Fatal("broken cross-chunk range")
	}
	if _, err := f.db.Exec(`INSERT INTO wtf_chunks VALUES('interrupted',0,?,x'AA'),('pending',0,?,x'BB')`,
		f.clock.Add(-2*time.Hour).Unix(), f.clock.Unix()); err != nil {
		t.Fatal(err)
	}
	var upload string
	if err := f.db.QueryRow(`SELECT upload FROM wtf_releases`).Scan(&upload); err != nil {
		t.Fatal(err)
	}
	if err := f.discard(context.Background(), upload); err != nil {
		t.Fatal(err)
	}
	if err := f.db.Close(); err != nil {
		t.Fatal(err)
	}
	m, err := openMarket(f.config, testDB(t, filepath.Join(f.dir, "test.db")))
	if err != nil {
		t.Fatal(err)
	}
	f.market, f.handler = m, m.routes()
	if err := m.sweep(context.Background()); err != nil {
		t.Fatal(err)
	}
	var left string
	if err := m.db.QueryRow(`SELECT group_concat(upload) FROM wtf_chunks WHERE upload<>?`, upload).Scan(&left); err != nil || left != "pending" {
		t.Fatal("interrupted upload cleanup failed")
	}
	f.call("GET", "/author/info", a.Access, nil, 200)
	if !bytes.Equal(f.call("GET", "/plugin/download?id=ada.test", "", nil, 200), file) {
		t.Fatal("release lost on restart")
	}
	m.now = func() time.Time { return c.Expires.Add(time.Second) }
	f.call("GET", "/plugin/download?id=ada.test", "", nil, 404)
}

func TestMissingIdentityPreservesReleases(t *testing.T) {
	f := newFixture(t)
	if _, err := f.db.Exec(`DELETE FROM wtf_identity; INSERT INTO wtf_chunks VALUES('existing',0,1,x'CAFE')`); err != nil {
		t.Fatal(err)
	}
	for range 2 {
		if _, err := openMarket(f.config, f.db); err == nil {
			t.Fatal("initialized an empty identity alongside existing files")
		}
		var data []byte
		if err := f.db.QueryRow(`SELECT data FROM wtf_chunks WHERE upload='existing'`).Scan(&data); err != nil || !bytes.Equal(data, []byte{0xca, 0xfe}) {
			t.Fatal("lost existing release after identity failure")
		}
	}
}
