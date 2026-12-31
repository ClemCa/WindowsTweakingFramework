package main

import (
	"bytes"
	"errors"
	"net/http/httptest"
	"os"
	"testing"
	"time"

	"github.com/joho/godotenv"
)

func TestTursoConfiguration(t *testing.T) {
	for _, address := range []string{"", "file:test.db", "http://example.test", "libsql://a:b@example.test",
		"libsql://example.test?tls=0", "https://example.test/token"} {
		if _, err := turso(address, "test"); err == nil {
			t.Errorf("accepted %q", address)
		}
	}
	if _, err := turso("libsql://example.test", ""); err == nil {
		t.Fatal("accepted empty token")
	}
}

// Explicit opt-in only. Run after --init-db. No test authorities, credentials
// or published releases are registered in the target database.
func TestTursoRollback(t *testing.T) {
	if os.Getenv("WTF_TEST_TURSO") != "1" {
		t.Skip("set WTF_TEST_TURSO=1 to test an initialized Turso database")
	}
	_ = godotenv.Load()
	db, err := turso(os.Getenv("DB_URL"), os.Getenv("DB_TOKEN"))
	if err != nil {
		t.Fatal(err)
	}
	defer db.Close()
	m := market{db: db, writer: make(chan struct{}, 1), now: time.Now}
	var tables int
	if err := db.QueryRowContext(t.Context(), `SELECT count(*) FROM sqlite_master WHERE type='table' AND
		name IN ('wtf_records','wtf_events','wtf_plugins','wtf_releases','wtf_identity','wtf_chunks')`).Scan(&tables); err != nil || tables != 6 {
		t.Fatal("missing marketplace schema")
	}
	id := token()
	rollback := errors.New("rollback test")
	err = m.write(t.Context(), func(tx *queries) error {
		payload := bytes.Repeat([]byte{0x00, 0x7f, 0x80, 0xff}, chunkSize/4)
		if err := tx.exec(`INSERT INTO wtf_chunks(upload,part,created,data) VALUES(?,0,?,?)`, id, m.now().Unix(), payload); err != nil {
			return errors.New("Turso chunk upload failed")
		}
		var got []byte
		if err := tx.row(`SELECT data FROM wtf_chunks WHERE upload=? AND part=0`, id).Scan(&got); err != nil || !bytes.Equal(got, payload) {
			return errors.New("Turso chunk read failed")
		}
		return rollback
	})
	if !errors.Is(err, rollback) {
		t.Fatalf("Turso transaction failed (%T)", err)
	}
	var count int
	if err := db.QueryRowContext(t.Context(), `SELECT count(*) FROM wtf_chunks WHERE upload=?`, id).Scan(&count); err != nil || count != 0 {
		t.Fatal("test chunk was not rolled back")
	}
	w := httptest.NewRecorder()
	m.routes().ServeHTTP(w, httptest.NewRequest("GET", "/plugin/list?filter="+id, nil))
	if w.Code != 200 {
		t.Fatalf("Turso catalog query: %d", w.Code)
	}
}
