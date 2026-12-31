package main

import (
	"cmp"
	"database/sql"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"net/http"
	"strconv"
	"strings"
)

type detail struct {
	release
	Author      string          `json:"author"`
	Listing     listingMetadata `json:"metadata"`
	Rating      float64         `json:"rating"`
	RatingCount int64           `json:"rating_count"`
}

// Keep revocation, archiving, and certificate expiry in every read, including
// version-specific downloads and the choice of latest compatible version.
const visible = `r.archived=0 AND r.expires>? AND NOT EXISTS (
	SELECT 1 FROM wtf_records k WHERE k.kind='revocations' AND k.id=r.author_key)`

func (m *market) lookup(r *http.Request) (detail, string, error) {
	q := r.URL.Query()
	version := q.Get("version")
	var d detail
	var raw []byte
	var upload string
	var total int64
	err := m.db.QueryRowContext(r.Context(), `SELECT r.data,r.upload,p.author,p.description,p.readme,p.rating_sum,p.rating_count
		FROM wtf_plugins p JOIN wtf_releases r ON p.id=r.plugin WHERE p.id=? AND p.archived=0
		AND (?='' OR r.version=?) AND `+visible+` ORDER BY r.sort_version DESC LIMIT 1`,
		q.Get("id"), version, version, m.now().Unix()).Scan(&raw, &upload, &d.Author, &d.Listing.Description, &d.Listing.Readme, &total, &d.RatingCount)
	if err == sql.ErrNoRows {
		return d, "", notFound
	}
	if err != nil {
		return d, "", err
	}
	if d.RatingCount > 0 {
		d.Rating = float64(total) / float64(d.RatingCount)
	}
	err = json.Unmarshal(raw, &d.release)
	return d, upload, err
}

func (m *market) getPlugin(w http.ResponseWriter, r *http.Request) error {
	d, _, err := m.lookup(r)
	if err != nil {
		return err
	}
	respond(w, 200, d)
	return nil
}

func (m *market) download(w http.ResponseWriter, r *http.Request) error {
	d, upload, err := m.lookup(r)
	if err != nil {
		return err
	}
	file := &artifact{q: m.read(r.Context()), upload: upload, size: d.Size}
	raw, err := hex.DecodeString(d.Digest)
	if err != nil {
		return err
	}
	name := d.ID + "-" + d.Version + "." + d.Format
	w.Header().Set("Content-Type", "application/octet-stream")
	w.Header().Set("Content-Disposition", `attachment; filename="`+name+`"`)
	w.Header().Set("Repr-Digest", "sha-512=:"+base64.StdEncoding.EncodeToString(raw)+":")
	w.Header().Set("ETag", `"`+d.Digest+`"`)
	http.ServeContent(w, r, name, d.Published, file)
	return nil
}

func (m *market) versions(w http.ResponseWriter, r *http.Request) error {
	var items []release
	rows, err := m.db.QueryContext(r.Context(), `SELECT r.data FROM wtf_releases r
		JOIN wtf_plugins p ON p.id=r.plugin WHERE p.id=? AND p.archived=0 AND `+visible+`
		ORDER BY r.sort_version DESC`, r.URL.Query().Get("id"), m.now().Unix())
	if err != nil {
		return err
	}
	defer rows.Close()
	for rows.Next() {
		var raw []byte
		if err := rows.Scan(&raw); err != nil {
			return err
		}
		var v release
		if err := json.Unmarshal(raw, &v); err != nil {
			return err
		}
		items = append(items, v)
	}
	if err := rows.Err(); err != nil {
		return err
	}
	if len(items) == 0 {
		return notFound
	}
	respond(w, 200, items)
	return nil
}

func (m *market) list(w http.ResponseWriter, r *http.Request) error {
	q := r.URL.Query()
	number := func(key string, fallback, maxValue int) (int, error) {
		if q.Get(key) == "" {
			return fallback, nil
		}
		n, err := strconv.Atoi(q.Get(key))
		if err != nil || n < 1 || n > maxValue {
			return 0, bad(fmt.Sprintf("invalid %s", key))
		}
		return n, nil
	}
	page, err := number("page", 1, 1_000_000)
	if err != nil {
		return err
	}
	per, err := number("per_page", 20, 100)
	if err != nil {
		return err
	}
	api, err := number("api", 0, 1_000_000)
	if err != nil {
		return err
	}
	order := cmp.Or(q.Get("sort_order"), "asc")
	if order != "asc" && order != "desc" {
		return bad("sort_order must be asc or desc")
	}
	sortBy := map[string]string{"id": "id", "name": "name", "rating": "rating", "published_at": "published"}[cmp.Or(q.Get("sort_by"), "name")]
	if sortBy == "" {
		return bad("unknown sort field")
	}
	// Select one visible release per plugin in the database, then paginate.
	// Only the whitelisted column and direction above enter the SQL string.
	const filtered = `WITH latest AS (
		SELECT p.id,p.author,p.description,p.rating_count,COALESCE(1.0*p.rating_sum/p.rating_count,0) AS rating,
			lower(json_extract(v.data,'$.name')) AS name,v.data,v.published
		FROM wtf_plugins p JOIN wtf_releases v ON v.rowid=(
			SELECT r.rowid FROM wtf_releases r WHERE r.plugin=p.id AND ` + visible + ` AND (?=0 OR r.api=?)
			ORDER BY r.sort_version DESC LIMIT 1)
		WHERE p.archived=0 AND (?='' OR p.author=?)
	), matches AS (SELECT * FROM latest WHERE instr(lower(id||' '||name||' '||description),?)>0) `
	author := q.Get("author")
	args := []any{m.now().Unix(), api, api, author, author, strings.ToLower(q.Get("filter"))}
	rows, err := m.db.QueryContext(r.Context(), filtered+`SELECT data,author,description,rating,rating_count,count(*) OVER()
		FROM matches ORDER BY `+sortBy+" "+order+", id "+order+` LIMIT ? OFFSET ?`, append(args, per, (page-1)*per)...)
	if err != nil {
		return err
	}
	defer rows.Close()
	total := 0
	items := []detail{}
	for rows.Next() {
		var d detail
		var raw []byte
		if err := rows.Scan(&raw, &d.Author, &d.Listing.Description, &d.Rating, &d.RatingCount, &total); err != nil {
			return err
		}
		if err := json.Unmarshal(raw, &d.release); err != nil {
			return err
		}
		items = append(items, d)
	}
	if err := rows.Err(); err != nil {
		return err
	}
	if page > 1 && len(items) == 0 {
		if err := m.db.QueryRowContext(r.Context(), filtered+`SELECT count(*) FROM matches`, args...).Scan(&total); err != nil {
			return err
		}
	}
	respond(w, 200, map[string]any{"items": items, "total": total, "page": page, "per_page": per})
	return nil
}
