package main

import (
	"context"
	"database/sql"
	"database/sql/driver"
	_ "embed"
	"encoding/json"
	"errors"
	"net/url"
	"strings"
	"time"

	"github.com/tursodatabase/libsql-client-go/libsql"
	"windows-tweaking-framework/marketplace/internal/signing"
)

//go:embed schema.sql
var schema string

const (
	accounts    = "accounts"
	sessions    = "sessions"
	authors     = "authors"
	keys        = "keys"
	revocations = "revocations"
	ratings     = "ratings"
	reports     = "reports"
)

func turso(address, secret string) (*sql.DB, error) {
	u, err := url.Parse(address)
	if err != nil || (u.Scheme != "libsql" && u.Scheme != "https") || u.Hostname() == "" ||
		u.User != nil || u.RawQuery != "" || u.ForceQuery || u.Fragment != "" ||
		(u.Path != "" && u.Path != "/") || strings.TrimSpace(secret) == "" {
		return nil, errors.New("set DB_URL to the Turso libsql:// database URL and DB_TOKEN to its access token")
	}
	// Pass the token separately: it must never be in a URL or error message.
	connector, err := libsql.NewConnector(strings.TrimSuffix(address, "/"), libsql.WithAuthToken(secret))
	if err != nil {
		return nil, errors.New("invalid Turso connection settings")
	}
	db := sql.OpenDB(connector)
	db.SetMaxOpenConns(16)
	// Turso can end a stream immediately after an autocommit query. Do not
	// reuse it for BEGIN IMMEDIATE on a pinned connection. The libSQL driver
	// still pools the underlying HTTPS connections via net/http.
	db.SetMaxIdleConns(0)
	return db, nil
}

func createSchema(db *sql.DB) error {
	ctx, cancel := context.WithTimeout(context.Background(), 20*time.Second)
	defer cancel()
	if _, err := db.ExecContext(ctx, schema); err != nil {
		return errors.New("could not initialize the marketplace schema; check Turso connectivity and DB_TOKEN write access")
	}
	return nil
}

func openMarket(c config, db *sql.DB) (*market, error) {
	if err := createSchema(db); err != nil {
		return nil, err
	}
	m := &market{config: c, db: db, now: time.Now, pins: make(chan struct{}, 4),
		uploads: make(chan struct{}, 4), writer: make(chan struct{}, 1)}
	err := m.write(context.Background(), func(tx *queries) error {
		root, pin := signing.Fingerprint(c.ca.Root.Raw), digest(string(c.pepper))
		var savedRoot, savedPin, provider string
		err := tx.row(`SELECT root,pin_key,provider FROM wtf_identity WHERE singleton=1`).
			Scan(&savedRoot, &savedPin, &provider)
		if err == sql.ErrNoRows {
			// A partial restore must not silently bind existing data to new secrets.
			var populated int
			if err := tx.row(`SELECT EXISTS(SELECT 1 FROM wtf_records) OR EXISTS(SELECT 1 FROM wtf_releases)
				OR EXISTS(SELECT 1 FROM wtf_plugins) OR EXISTS(SELECT 1 FROM wtf_events)
				OR EXISTS(SELECT 1 FROM wtf_chunks)`).Scan(&populated); err != nil {
				return err
			}
			if populated != 0 {
				return errors.New("missing marketplace identity; restore a consistent database")
			}
			return tx.exec(`INSERT INTO wtf_identity VALUES(1,?,?,?)`, root, pin, c.provider)
		}
		if err != nil {
			return err
		}
		if savedRoot != root || savedPin != pin || provider != c.provider {
			return errors.New("marketplace root, PIN secret or identity provider differs from stored configuration")
		}
		return nil
	})
	if err != nil {
		return nil, err
	}
	return m, nil
}

type executor interface {
	QueryRowContext(context.Context, string, ...any) *sql.Row
	QueryContext(context.Context, string, ...any) (*sql.Rows, error)
	ExecContext(context.Context, string, ...any) (sql.Result, error)
}

type queries struct {
	ctx context.Context
	db  executor
}

func (m *market) read(ctx context.Context) *queries { return &queries{ctx, m.db} }
func (q *queries) row(stmt string, args ...any) *sql.Row {
	return q.db.QueryRowContext(q.ctx, stmt, args...)
}
func (q *queries) exec(stmt string, args ...any) error {
	_, err := q.db.ExecContext(q.ctx, stmt, args...)
	return err
}

// Acquire the write lock before reading any state used for an authorization
// decision. Use one pinned connection for the entire interactive transaction.
// Slow uploads, Argon2 and provider requests stay outside Turso's 5s window.
func (m *market) write(parent context.Context, fn func(*queries) error) error {
	select {
	case m.writer <- struct{}{}:
		defer func() { <-m.writer }()
	case <-parent.Done():
		return parent.Err()
	}
	ctx, cancel := context.WithTimeout(parent, 5*time.Second)
	defer cancel()
	conn, err := m.db.Conn(ctx)
	if err != nil {
		return err
	}
	defer conn.Close()
	tx := &queries{ctx, conn}
	if err := tx.exec("BEGIN IMMEDIATE"); err != nil {
		return err
	}
	committed := false
	defer func() {
		if !committed {
			cleanup, stop := context.WithTimeout(context.Background(), 2*time.Second)
			defer stop()
			if _, err := conn.ExecContext(cleanup, "ROLLBACK"); err != nil {
				// Don't put a connection with uncertain transaction state back in the pool.
				conn.Raw(func(any) error { return driver.ErrBadConn })
			}
		}
	}()
	if err := fn(tx); err != nil {
		return err
	}
	err = tx.exec("COMMIT")
	committed = err == nil
	return err
}

func load[T any](q *queries, kind, id string) (T, error) {
	var value T
	var raw []byte
	err := q.row(`SELECT data FROM wtf_records WHERE kind=? AND id=?`, kind, id).Scan(&raw)
	if err == sql.ErrNoRows {
		return value, notFound
	}
	if err == nil {
		err = json.Unmarshal(raw, &value)
	}
	return value, err
}

func put(q *queries, kind, id string, value any) error {
	b, err := json.Marshal(value)
	if err != nil {
		return err
	}
	return q.exec(`INSERT INTO wtf_records(kind,id,data) VALUES(?,?,?)
		ON CONFLICT(kind,id) DO UPDATE SET data=excluded.data`, kind, id, string(b))
}

func (m *market) audit(q *queries, actor, action, target string) error {
	return q.exec(`INSERT INTO wtf_events(at,account,action,target) VALUES(?,?,?,?)`, m.now().Unix(), actor, action, target)
}
