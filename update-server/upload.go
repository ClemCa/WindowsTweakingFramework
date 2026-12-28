package main

import (
	"crypto/ecdsa"
	"crypto/sha256"
	"crypto/subtle"
	"errors"
	"io"
	"net/http"
	"os"
	"path/filepath"

	"windows-tweaking-framework/update-server/internal/release"
)

const maxArchive = 512 << 20

func uploader(root string, key *ecdsa.PublicKey, secret string, add func(release.Release)) http.HandlerFunc {
	expected := sha256.Sum256([]byte("Bearer " + secret))
	return func(w http.ResponseWriter, req *http.Request) {
		got := sha256.Sum256([]byte(req.Header.Get("Authorization")))
		if subtle.ConstantTimeCompare(got[:], expected[:]) != 1 {
			w.Header().Set("WWW-Authenticate", "Bearer")
			http.Error(w, "unauthorized", 401)
			return
		}
		v, a := req.PathValue("version"), req.PathValue("arch")
		if !release.Valid(v, a) {
			http.Error(w, "invalid version or architecture", 400)
			return
		}
		stage, err := os.MkdirTemp(root, ".upload-")
		if err != nil {
			http.Error(w, "cannot stage upload", 500)
			return
		}
		defer os.RemoveAll(stage)
		dir := filepath.Join(stage, v, a)
		if err := os.MkdirAll(dir, 0755); err != nil {
			http.Error(w, "cannot stage upload", 500)
			return
		}
		if err := receive(w, req, dir); err != nil {
			var limit *http.MaxBytesError
			var disk *os.PathError
			switch {
			case errors.As(err, &limit):
				http.Error(w, "upload too large", 413)
			case errors.As(err, &disk):
				http.Error(w, "cannot store upload", 500)
			default:
				http.Error(w, "invalid multipart upload", 400)
			}
			return
		}
		r, err := release.Load(stage, v, a, key)
		if err != nil {
			http.Error(w, "release verification failed", 422)
			return
		}
		target := filepath.Join(root, v, a)
		if err := os.MkdirAll(filepath.Dir(target), 0755); err != nil {
			http.Error(w, "cannot create release directory", 500)
			return
		}
		// Rename on the same filesystem. Existing release directories cannot be replaced.
		if err := os.Rename(dir, target); err != nil {
			if _, err := os.Stat(target); err == nil {
				http.Error(w, "release already exists", 409)
				return
			}
			http.Error(w, "cannot publish release", 500)
			return
		}
		r.Archive = filepath.Join(target, "core.zip")
		add(r)
		w.Header().Set("Location", "/v1/releases/"+v+"?arch="+a)
		w.WriteHeader(http.StatusCreated)
	}
}

func receive(w http.ResponseWriter, req *http.Request, dir string) error {
	req.Body = http.MaxBytesReader(w, req.Body, maxArchive+(2<<20))
	reader, err := req.MultipartReader()
	if err != nil {
		return err
	}
	remaining := map[string]int64{"manifest.json": 1 << 20, "manifest.sig": 128, "core.zip": maxArchive}
	for {
		part, err := reader.NextPart()
		if err == io.EOF && len(remaining) == 0 {
			return nil
		}
		if err != nil {
			return err
		}
		name := part.FormName()
		limit, ok := remaining[name]
		if !ok {
			return errors.New("unknown or duplicate field")
		}
		delete(remaining, name)
		f, err := os.Create(filepath.Join(dir, name))
		if err != nil {
			return err
		}
		n, err := io.Copy(f, io.LimitReader(part, limit+1))
		if err := errors.Join(err, f.Close()); err != nil {
			return err
		}
		if n > limit {
			return &http.MaxBytesError{Limit: limit}
		}
	}
}
