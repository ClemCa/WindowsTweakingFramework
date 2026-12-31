package main

import (
	"database/sql"
	"net/http"
	"strings"
	"time"
)

type listingMetadata struct {
	Description string `json:"description"`
	Readme      string `json:"readme"`
}

func (l listingMetadata) valid() bool {
	return len(l.Description) <= 512 && len(l.Readme) <= 32<<10
}

type listing struct {
	ID, Author   string
	Metadata     listingMetadata
	Total, Count int64
	Archived     bool
}

func (q *queries) listing(id string) (listing, error) {
	l := listing{ID: id}
	err := q.row(`SELECT author,description,readme,rating_sum,rating_count,archived FROM wtf_plugins WHERE id=?`, id).
		Scan(&l.Author, &l.Metadata.Description, &l.Metadata.Readme, &l.Total, &l.Count, &l.Archived)
	if err == sql.ErrNoRows {
		return l, notFound
	}
	return l, err
}

func owned(tx *queries, i identity, id string) (listing, error) {
	l, err := tx.listing(id)
	if err != nil {
		return l, err
	}
	if l.Author != i.account.Author {
		return l, forbidden
	}
	if l.Archived {
		return l, notFound
	}
	return l, nil
}

func (m *market) edit(w http.ResponseWriter, r *http.Request) error {
	var req struct {
		ID       string           `json:"id"`
		Metadata *listingMetadata `json:"metadata"`
		OTC      string           `json:"otc"`
	}
	if err := decode(r, &req); err != nil {
		return err
	}
	if req.Metadata == nil || !req.Metadata.valid() {
		return bad("invalid listing metadata")
	}
	err := m.change(r, req.OTC, func(tx *queries, i identity) error {
		l, err := owned(tx, i, req.ID)
		if err != nil {
			return err
		}
		if err := tx.exec(`UPDATE wtf_plugins SET description=?,readme=? WHERE id=?`,
			req.Metadata.Description, req.Metadata.Readme, l.ID); err != nil {
			return err
		}
		return m.audit(tx, i.Account, r.URL.Path, l.ID)
	})
	if err != nil {
		return err
	}
	w.WriteHeader(204)
	return nil
}

func (m *market) archive(w http.ResponseWriter, r *http.Request) error {
	var req struct {
		ID      string `json:"id"`
		Version string `json:"version"`
		Reason  string `json:"reason"`
		OTC     string `json:"otc"`
	}
	if err := decode(r, &req); err != nil {
		return err
	}
	if len(req.Reason) > 1024 {
		return bad("reason too long")
	}
	err := m.change(r, req.OTC, func(tx *queries, i identity) error {
		l, err := owned(tx, i, req.ID)
		if err != nil {
			return err
		}
		target := l.ID
		if req.Version == "" {
			if err := tx.exec(`UPDATE wtf_plugins SET archived=1 WHERE id=?`, l.ID); err != nil {
				return err
			}
		} else {
			target += "/" + req.Version
			var archived int
			err := tx.row(`UPDATE wtf_releases SET archived=1 WHERE plugin=? AND version=? RETURNING archived`,
				l.ID, req.Version).Scan(&archived)
			if err == sql.ErrNoRows {
				return notFound
			}
			if err != nil {
				return err
			}
		}
		return m.audit(tx, i.Account, r.URL.Path, target+":"+req.Reason)
	})
	if err != nil {
		return err
	}
	w.WriteHeader(204)
	return nil
}

type review struct {
	ID      string `json:"id"`
	Rating  int64  `json:"rating"`
	Comment string `json:"comment"`
}

func (m *market) rate(w http.ResponseWriter, r *http.Request) error {
	var req review
	if err := decode(r, &req); err != nil {
		return err
	}
	if req.Rating < 1 || req.Rating > 5 || len(req.Comment) > 4096 {
		return bad("expected a rating of 1 to 5 and a comment of at most 4096 bytes")
	}
	err := m.write(r.Context(), func(tx *queries) error {
		i, err := m.authenticate(tx, bearer(r), false)
		if err != nil {
			return err
		}
		l, err := tx.listing(req.ID)
		if err != nil {
			return err
		}
		if l.Archived {
			return notFound
		}
		if l.Author == i.account.Author {
			return forbidden
		}
		id := req.ID + "/" + i.Account
		prev, err := load[review](tx, ratings, id)
		if err == notFound {
			l.Count++
		} else if err != nil {
			return err
		}
		l.Total += req.Rating - prev.Rating
		if err := put(tx, ratings, id, req); err != nil {
			return err
		}
		return tx.exec(`UPDATE wtf_plugins SET rating_sum=?,rating_count=? WHERE id=?`, l.Total, l.Count, l.ID)
	})
	if err != nil {
		return err
	}
	w.WriteHeader(204)
	return nil
}

func (m *market) report(w http.ResponseWriter, r *http.Request) error {
	var req struct {
		ID     string `json:"id"`
		Reason string `json:"reason"`
	}
	if err := decode(r, &req); err != nil {
		return err
	}
	if strings.TrimSpace(req.Reason) == "" || len(req.Reason) > 4096 {
		return bad("give a reason of at most 4096 bytes")
	}
	err := m.write(r.Context(), func(tx *queries) error {
		i, err := m.authenticate(tx, bearer(r), false)
		if err != nil {
			return err
		}
		if _, err := tx.listing(req.ID); err != nil {
			return err
		}
		id := req.ID + "/" + i.Account
		return put(tx, reports, id, struct {
			At     time.Time
			Reason string
		}{m.now().UTC(), req.Reason})
	})
	if err != nil {
		return err
	}
	w.WriteHeader(204)
	return nil
}
