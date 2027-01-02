package main

import (
	"bytes"
	"context"
	"encoding/json"
	"fmt"
	"io"
	"net/http"
	"strings"
	"time"

	"windows-tweaking-framework/marketplace/internal/signing"
)

type release struct {
	signing.Metadata
	Digest    string    `json:"file_sha512"`
	Size      int64     `json:"size"`
	AuthorKey string    `json:"author_key"`
	PluginKey string    `json:"plugin_key"`
	Expires   time.Time `json:"expires_at"`
	Published time.Time `json:"published_at"`
	Archived  bool      `json:"archived"`
}

func (m *market) publish(w http.ResponseWriter, r *http.Request) error {
	i, err := m.current(r)
	if err != nil {
		return err
	}
	if i.account.Author == "" {
		return forbidden
	}
	select {
	case m.uploads <- struct{}{}:
		defer func() { <-m.uploads }()
	default:
		return tooMany
	}
	reader, err := r.MultipartReader()
	if err != nil {
		return bad("expected multipart form data")
	}
	var otc string
	var metadata *listingMetadata
	for {
		part, err := reader.NextRawPart()
		if err != nil {
			return bad("expected otc, optional metadata and plugin")
		}
		switch part.FormName() {
		case "otc":
			data, err := io.ReadAll(io.LimitReader(part, 64))
			if err != nil || otc != "" || len(data) != 43 {
				return bad("invalid approval code")
			}
			otc = string(data)
		case "metadata":
			if otc == "" {
				return bad("send the approval code first")
			}
			data, err := io.ReadAll(io.LimitReader(part, (64<<10)+1))
			if err != nil || len(data) > 64<<10 {
				return bad("invalid listing metadata")
			}
			d := json.NewDecoder(bytes.NewReader(data))
			d.DisallowUnknownFields()
			if metadata != nil || d.Decode(&metadata) != nil || metadata == nil || !metadata.valid() || d.Decode(new(any)) != io.EOF {
				return bad("invalid listing metadata")
			}
		case "plugin":
			if err := m.checkOTC(i, r.URL.Path, otc); err != nil {
				return err
			}
			upload := token()
			published := false
			defer func() {
				if !published {
					ctx, cancel := context.WithTimeout(context.Background(), 5*time.Second)
					defer cancel()
					_ = m.discard(ctx, upload) // the periodic sweep retries on failure
				}
			}()
			item, err := m.stage(r.Context(), upload, part)
			if err != nil {
				return err
			}
			if _, err := reader.NextRawPart(); err != io.EOF {
				return bad("plugin must be the last part")
			}
			err = m.change(r, otc, func(tx *queries, i identity) error {
				if err := m.publishRelease(tx, i.account.Author, item, upload, metadata); err != nil {
					return err
				}
				return m.audit(tx, i.Account, r.URL.Path, item.ID+"/"+item.Version)
			})
			if err != nil {
				return err
			}
			published = true
			respond(w, 201, item)
			return nil
		default:
			return bad("unexpected upload field")
		}
	}
}

func (m *market) publishRelease(tx *queries, author string, item release, upload string, metadata *listingMetadata) error {
	// The verifier checked the signed ID against the embedded certificate.
	// Check the namespace against the session independently of the key lookup.
	if !strings.HasPrefix(item.ID, author+".") {
		return forbidden
	}
	cert, err := load[certificate](tx, keys, item.AuthorKey)
	if err != nil && err != notFound {
		return err
	}
	now := m.now()
	if err == notFound || cert.ID != author || cert.Revoked || signing.Fingerprint(cert.Key) != item.AuthorKey ||
		!now.Before(cert.Expires) || !now.Before(item.Expires) {
		return forbidden
	}
	l, err := tx.listing(item.ID)
	switch {
	case err == notFound:
		if metadata == nil {
			metadata = &listingMetadata{}
		}
		if err := tx.exec(`INSERT INTO wtf_plugins VALUES(?,?,?,?,0,0,0)`,
			item.ID, author, metadata.Description, metadata.Readme); err != nil {
			return err
		}
	case err != nil:
		return err
	case l.Author != author || l.Archived:
		return forbidden
	case metadata != nil && *metadata != l.Metadata:
		return conflict("change listing metadata through /plugin/edit")
	}
	raw, err := json.Marshal(item)
	if err != nil {
		return err
	}
	// All three validated components have at most nine digits.
	v := strings.Split(item.Version, ".")
	order := fmt.Sprintf("%09s%09s%09s", v[0], v[1], v[2])
	result, err := tx.db.ExecContext(tx.ctx, `INSERT INTO wtf_releases
		(plugin,version,sort_version,api,author_key,expires,published,upload,data) VALUES(?,?,?,?,?,?,?,?,?)
		ON CONFLICT(plugin,version) DO NOTHING`, item.ID, item.Version, order, item.API, item.AuthorKey,
		item.Expires.Unix(), item.Published.UnixNano(), upload, string(raw))
	if err != nil {
		return err
	}
	if n, err := result.RowsAffected(); err != nil {
		return err
	} else if n == 0 {
		return conflict("version already published")
	}
	return nil
}
