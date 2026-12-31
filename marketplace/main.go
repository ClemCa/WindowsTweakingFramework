package main

import (
	"cmp"
	"context"
	"crypto/rand"
	"crypto/sha256"
	"database/sql"
	_ "embed"
	"encoding/base64"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"log"
	"net"
	"net/http"
	"net/url"
	"os"
	"os/signal"
	"path/filepath"
	"strings"
	"syscall"
	"time"

	"github.com/joho/godotenv"
	"windows-tweaking-framework/marketplace/internal/signing"
)

// Shared at build time with TaskbarHost and the CLI.
//
//go:embed origin.txt
var defaultOrigin string

type config struct {
	address, origin, provider string
	clientID, clientSecret    string
	ca                        *signing.Authority
	pepper                    []byte
}

func originOK(s string) bool {
	u, err := url.Parse(s)
	return err == nil && u.Hostname() != "" && u.User == nil && u.Path == "" && u.RawQuery == "" &&
		!u.ForceQuery && u.Fragment == "" && (u.Scheme == "https" ||
		u.Scheme == "http" && (u.Hostname() == "127.0.0.1" || u.Hostname() == "::1" || u.Hostname() == "localhost"))
}

func settings() (config, error) {
	dir := cmp.Or(os.Getenv("MARKETPLACE_CA"), "private")
	c := config{
		address:      cmp.Or(os.Getenv("MARKETPLACE_ADDR"), "127.0.0.1:8081"),
		clientID:     os.Getenv("CLEMSSO_CLIENT_ID"),
		clientSecret: os.Getenv("CLEMSSO_CLIENT_SECRET"),
		origin:       cmp.Or(os.Getenv("MARKETPLACE_ORIGIN"), strings.TrimSpace(defaultOrigin)),
		provider:     cmp.Or(os.Getenv("CLEMSSO_ORIGIN"), "https://sso.clemcastuff.com"),
	}
	if strings.TrimSpace(c.clientID) == "" {
		return c, errors.New("set CLEMSSO_CLIENT_ID to the confidential OAuth client ID")
	}
	if strings.TrimSpace(c.clientSecret) == "" {
		return c, errors.New("set CLEMSSO_CLIENT_SECRET for the confidential OAuth client")
	}
	if !originOK(c.origin) || !originOK(c.provider) {
		return c, errors.New("set valid HTTPS origins (HTTP allowed on loopback only)")
	}
	if strings.HasPrefix(c.origin, "https:") && !strings.HasPrefix(c.provider, "https:") {
		return c, errors.New("HTTPS marketplace requires HTTPS ClemSSO")
	}
	var err error
	if value, ok := os.LookupEnv("MARKETPLACE_CREDENTIALS_BASE64"); ok {
		c.ca, c.pepper, err = signing.DecodeCredentials(value, time.Now())
		if err != nil {
			return c, errors.New("invalid or expired MARKETPLACE_CREDENTIALS_BASE64; re-export with ca export")
		}
		return c, nil
	}
	c.ca, err = signing.Load(dir, time.Now())
	if err != nil {
		return c, fmt.Errorf("set MARKETPLACE_CREDENTIALS_BASE64 or mount issuer files: %w", err)
	}
	c.pepper, err = os.ReadFile(cmp.Or(os.Getenv("MARKETPLACE_PIN_KEY"), filepath.Join(dir, "pin.key")))
	if err != nil || len(c.pepper) != 32 {
		return c, errors.New("MARKETPLACE_PIN_KEY must point to a 32-byte PIN secret")
	}
	return c, nil
}

func main() {
	if err := run(); err != nil {
		log.Fatal(err)
	}
}

func run() error {
	if err := godotenv.Load(); err != nil && !errors.Is(err, os.ErrNotExist) {
		return errors.New("could not read marketplace .env")
	}
	db, err := turso(os.Getenv("DB_URL"), os.Getenv("DB_TOKEN"))
	if err != nil {
		return err
	}
	defer db.Close()
	if len(os.Args) == 2 && os.Args[1] == "--init-db" {
		return createSchema(db)
	}
	if len(os.Args) != 1 {
		return errors.New("usage: marketplace [--init-db]")
	}
	return serve(db)
}

func serve(db *sql.DB) error {
	c, err := settings()
	if err != nil {
		return err
	}
	m, err := openMarket(c, db)
	if err != nil {
		return err
	}
	s := http.Server{
		Addr: c.address, Handler: m.routes(),
		ReadHeaderTimeout: 5 * time.Second, ReadTimeout: 5 * time.Minute,
		WriteTimeout: 10 * time.Minute, IdleTimeout: time.Minute, MaxHeaderBytes: 32 << 10,
	}
	ctx, stop := signal.NotifyContext(context.Background(), os.Interrupt, syscall.SIGTERM)
	defer stop()
	go m.collectUploads(ctx)
	listener, err := net.Listen("tcp", s.Addr)
	if err != nil {
		return err
	}
	log.Printf("Serving marketplace on %s", listener.Addr())
	done := make(chan error, 1)
	go func() {
		done <- s.Serve(listener)
	}()
	select {
	case err := <-done:
		return err
	case <-ctx.Done():
		shutdown, cancel := context.WithTimeout(context.Background(), 20*time.Second)
		defer cancel()
		return s.Shutdown(shutdown)
	}
}

type market struct {
	config
	db                    *sql.DB
	now                   func() time.Time
	logins                pendingLogins
	pins, uploads, writer chan struct{}
}

type apiError struct {
	status  int
	message string
}

func (e apiError) Error() string    { return e.message }
func bad(message string) error      { return apiError{400, message} }
func conflict(message string) error { return apiError{409, message} }

var (
	unauthorized = apiError{401, "invalid or expired credentials"}
	forbidden    = apiError{403, "permission denied"}
	notFound     = apiError{404, "not found"}
	tooMany      = apiError{429, "try again later"}
	tooLarge     = apiError{413, "request too large"}
)

func respond(w http.ResponseWriter, status int, v any) {
	w.Header().Set("Content-Type", "application/json")
	w.WriteHeader(status)
	json.NewEncoder(w).Encode(v)
}

func decode(r *http.Request, dest any) error {
	d := json.NewDecoder(r.Body)
	d.DisallowUnknownFields()
	if err := d.Decode(dest); err != nil {
		if _, ok := errors.AsType[*http.MaxBytesError](err); ok {
			return tooLarge
		}
		return bad("invalid JSON request")
	}
	if d.Decode(new(any)) != io.EOF {
		return bad("expected one JSON object")
	}
	return nil
}

func token() string {
	var b [32]byte
	rand.Read(b[:])
	return base64.RawURLEncoding.EncodeToString(b[:])
}

func digest(s string) string {
	h := sha256.Sum256([]byte(s))
	return base64.RawURLEncoding.EncodeToString(h[:])
}

func bearer(r *http.Request) string {
	if len(r.Header.Values("Authorization")) == 1 {
		scheme, t, ok := strings.Cut(r.Header.Get("Authorization"), " ")
		if ok && strings.EqualFold(scheme, "Bearer") {
			return t
		}
	}
	return ""
}

type handler func(http.ResponseWriter, *http.Request) error

func (m *market) routes() http.Handler {
	mux := http.NewServeMux()
	add := func(pattern string, fn handler) {
		mux.HandleFunc(pattern, func(w http.ResponseWriter, r *http.Request) {
			// A HEAD probe must never complete a pending login or callback.
			if r.Method == "HEAD" && strings.HasPrefix(r.URL.Path, "/auth/") {
				w.WriteHeader(405)
				return
			}
			limit := int64(256 << 10)
			if pattern == "POST /plugin/publish" {
				limit = signing.MaxFile + 256<<10
			}
			if r.ContentLength > limit {
				respond(w, 413, map[string]string{"error": tooLarge.message})
				return
			}
			r.Body = http.MaxBytesReader(w, r.Body, limit)
			if err := fn(w, r); err != nil {
				e, ok := errors.AsType[apiError](err)
				if !ok {
					log.Printf("%s: internal error (%T)", pattern, err)
					e = apiError{500, "internal server error"}
				}
				respond(w, e.status, map[string]string{"error": e.message})
			}
		})
	}
	mux.HandleFunc("GET /healthz", func(w http.ResponseWriter, _ *http.Request) { w.WriteHeader(200) })
	add("POST /auth/login", m.login)
	add("GET /auth/status", m.status)
	add("GET /auth/callback", m.callback)
	add("POST /auth/callback", m.approve)
	add("POST /auth/pin", m.setPIN)
	add("POST /auth/refresh", m.refresh)
	add("POST /auth/logout", m.logout)
	add("POST /auth/otc", m.otc)
	add("GET /author/info", m.authorInfo)
	add("POST /author/info", m.editAuthor)
	add("POST /author/certify", m.certify)
	add("POST /author/revoke", m.revoke)
	add("POST /author/verify", m.verify)
	add("POST /plugin/publish", m.publish)
	add("GET /plugin/list", m.list)
	add("GET /plugin/get", m.getPlugin)
	add("GET /plugin/versions", m.versions)
	add("GET /plugin/download", m.download)
	add("POST /plugin/rate", m.rate)
	add("POST /plugin/edit", m.edit)
	add("POST /plugin/report", m.report)
	add("POST /plugin/delete", m.archive)
	return http.HandlerFunc(func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Cache-Control", "no-store")
		w.Header().Set("X-Content-Type-Options", "nosniff")
		w.Header().Set("Referrer-Policy", "no-referrer")
		w.Header().Set("Content-Security-Policy", "default-src 'none'; form-action 'self'; frame-ancestors 'none'; base-uri 'none'")
		mux.ServeHTTP(w, r)
	})
}
