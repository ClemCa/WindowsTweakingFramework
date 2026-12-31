package main

import (
	"context"
	"crypto/sha512"
	"encoding/hex"
	"errors"
	"io"
	"log"
	"time"

	"windows-tweaking-framework/marketplace/internal/signing"
)

// Keep even the base64-encoded libSQL request below 1 MiB. Never keep a
// transaction open while the user is sending or receiving the file.
const chunkSize = 512 << 10

func (m *market) stage(ctx context.Context, upload string, src io.Reader) (release, error) {
	var item release
	var verifier signing.Verifier
	h := sha512.New()
	buf := make([]byte, chunkSize)
	created := m.now().Unix()
	for part := 0; ; part++ {
		n, err := io.ReadFull(src, buf)
		if err == io.EOF {
			break
		}
		if err != nil && err != io.ErrUnexpectedEOF {
			return item, bad("incomplete plugin upload")
		}
		item.Size += int64(n)
		if item.Size > signing.MaxFile {
			return item, tooLarge
		}
		h.Write(buf[:n])
		verifier.Append(buf[:n])
		_, err = m.db.ExecContext(ctx, `INSERT INTO wtf_chunks(upload,part,created,data) VALUES(?,?,?,?)`,
			upload, part, created, buf[:n])
		if err != nil {
			return item, err
		}
		if n < len(buf) {
			break
		}
	}
	item.Published = m.now().UTC()
	e, cert, err := verifier.Verify(m.ca.Root, item.Published)
	if err != nil {
		return item, bad("invalid or expired signed plugin")
	}
	item.Metadata = e.Metadata
	item.AuthorKey = signing.Fingerprint(cert.RawSubjectPublicKeyInfo)
	item.PluginKey = signing.Fingerprint(e.Key)
	item.Digest = hex.EncodeToString(h.Sum(nil))
	item.Expires = cert.NotAfter
	return item, nil
}

// A lost response to COMMIT is ambiguous. Delete only chunks which are still
// unreachable, even when the publishing client disconnected.
func (m *market) discard(ctx context.Context, upload string) error {
	_, err := m.db.ExecContext(ctx, `DELETE FROM wtf_chunks WHERE upload=?
		AND NOT EXISTS(SELECT 1 FROM wtf_releases WHERE upload=?)`, upload, upload)
	return err
}

func (m *market) sweep(ctx context.Context) error {
	// Part zero is always staged first. The grace period is longer than the
	// maximum request lifetime, including on another service instance.
	rows, err := m.db.QueryContext(ctx, `SELECT c.upload FROM wtf_chunks c
		WHERE part=0 AND created<? AND NOT EXISTS(SELECT 1 FROM wtf_releases r WHERE r.upload=c.upload)
		LIMIT 100`, m.now().Add(-time.Hour).Unix())
	if err != nil {
		return err
	}
	defer rows.Close()
	var stale []string
	for rows.Next() {
		var id string
		if err := rows.Scan(&id); err != nil {
			return err
		}
		stale = append(stale, id)
	}
	if err := rows.Err(); err != nil {
		return err
	}
	for _, id := range stale {
		if err := m.discard(ctx, id); err != nil {
			return err
		}
	}
	return nil
}

func (m *market) collectUploads(ctx context.Context) {
	tick := time.NewTicker(time.Hour)
	defer tick.Stop()
	for {
		deadline, cancel := context.WithTimeout(ctx, time.Minute)
		if err := m.sweep(deadline); err != nil && ctx.Err() == nil {
			log.Print("could not clean up interrupted uploads")
		}
		cancel()
		select {
		case <-ctx.Done():
			return
		case <-tick.C:
		}
	}
}

// ServeContent can seek directly to a requested range. Keep at most one
// chunk per download and never expose the internal upload ID to clients.
type artifact struct {
	q                *queries
	upload           string
	pos, size, start int64
	data             []byte
}

func (a *artifact) Seek(offset int64, whence int) (int64, error) {
	switch whence {
	case io.SeekStart:
	case io.SeekCurrent:
		offset += a.pos
	case io.SeekEnd:
		offset += a.size
	default:
		return 0, errors.New("invalid seek")
	}
	if offset < 0 || offset > a.size {
		return 0, errors.New("invalid offset")
	}
	a.pos = offset
	return offset, nil
}

func (a *artifact) Read(dest []byte) (int, error) {
	if a.pos >= a.size {
		return 0, io.EOF
	}
	if a.pos < a.start || a.pos >= a.start+int64(len(a.data)) {
		part := a.pos / chunkSize
		var data []byte
		if err := a.q.row(`SELECT data FROM wtf_chunks WHERE upload=? AND part=?`, a.upload, part).Scan(&data); err != nil {
			return 0, err
		}
		if int64(len(data)) != min(chunkSize, a.size-part*chunkSize) {
			return 0, io.ErrUnexpectedEOF
		}
		a.start, a.data = part*chunkSize, data
	}
	n := copy(dest, a.data[a.pos-a.start:])
	a.pos += int64(n)
	return n, nil
}
