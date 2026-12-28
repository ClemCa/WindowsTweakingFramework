package main

import (
	"cmp"
	"crypto/ecdsa"
	"encoding/base64"
	"fmt"
	"log"
	"net/http"
	"os"
	"path/filepath"
	"sync"
	"time"

	"windows-tweaking-framework/update-server/internal/release"
)

func loadKey() (*ecdsa.PublicKey, error) {
	var data []byte
	var err error
	if encoded := os.Getenv("UPDATE_PUBLIC_KEY_BASE64"); encoded != "" {
		data, err = base64.StdEncoding.DecodeString(encoded)
	} else {
		data, err = os.ReadFile(cmp.Or(os.Getenv("UPDATE_PUBLIC_KEY"), "public.pem"))
	}
	if err != nil {
		return nil, fmt.Errorf("load update public key: %w", err)
	}
	return release.PublicKey(data)
}

func main() {
	key, err := loadKey()
	if err != nil {
		log.Fatal(err)
	}
	handler, err := server(cmp.Or(os.Getenv("UPDATE_ROOT"), "releases"), key, os.Getenv("UPDATE_UPLOAD_SECRET"))
	if err != nil {
		log.Fatal(err)
	}
	s := http.Server{
		Addr:              cmp.Or(os.Getenv("UPDATE_ADDR"), "127.0.0.1:8080"),
		Handler:           handler,
		ReadHeaderTimeout: 5 * time.Second,
		ReadTimeout:       10 * time.Minute,
		IdleTimeout:       time.Minute,
		WriteTimeout:      15 * time.Minute,
	}
	log.Printf("Serving updates on %s", s.Addr)
	log.Fatal(s.ListenAndServe())
}

func server(root string, key *ecdsa.PublicKey, secret string) (http.Handler, error) {
	if secret != "" {
		if err := os.MkdirAll(root, 0755); err != nil {
			return nil, err
		}
	}
	versions, err := os.ReadDir(root)
	if err != nil {
		return nil, err
	}
	mux := http.NewServeMux()
	mux.HandleFunc("GET /healthz", func(w http.ResponseWriter, _ *http.Request) {
		w.WriteHeader(http.StatusOK)
	})
	latest := make(map[string]string)
	catalog := make(map[string]release.Release)
	var mu sync.RWMutex
	add := func(r release.Release) {
		mu.Lock()
		defer mu.Unlock()
		catalog[r.Download] = r
		if release.Newer(r.Version, latest[r.Arch]) {
			latest[r.Arch] = r.Version
		}
	}
	if secret != "" {
		mux.HandleFunc("PUT /v1/releases/{version}/{arch}", uploader(root, key, secret, add))
	}
	for _, v := range versions {
		if !v.IsDir() || v.Name()[0] == '.' {
			continue
		}
		arches, err := os.ReadDir(filepath.Join(root, v.Name()))
		if err != nil {
			return nil, err
		}
		for _, a := range arches {
			if !a.IsDir() || a.Name()[0] == '.' {
				continue
			}
			r, err := release.Load(root, v.Name(), a.Name(), key)
			if err != nil {
				return nil, fmt.Errorf("%s/%s: %w", v.Name(), a.Name(), err)
			}
			add(r)
		}
	}
	mux.HandleFunc("GET /v1/downloads/{version}/{arch}", func(w http.ResponseWriter, req *http.Request) {
		mu.RLock()
		r, ok := catalog[req.URL.Path]
		mu.RUnlock()
		if !ok {
			http.NotFound(w, req)
			return
		}
		w.Header().Set("Content-Type", "application/zip")
		w.Header().Set("ETag", `"`+r.SHA256+`"`)
		http.ServeFile(w, req, r.Archive)
	})
	mux.HandleFunc("GET /v1/releases/{version}", func(w http.ResponseWriter, req *http.Request) {
		arch := req.URL.Query().Get("arch")
		if !release.ValidArch(arch) {
			http.Error(w, "arch must be x64 or arm64", http.StatusBadRequest)
			return
		}
		v := req.PathValue("version")
		mu.RLock()
		if v == "latest" {
			v = latest[arch]
		}
		r, ok := catalog[release.Download(v, arch)]
		mu.RUnlock()
		if !ok {
			http.NotFound(w, req)
			return
		}
		w.Header().Set("Content-Type", "application/json")
		w.Header().Set("Cache-Control", "no-store")
		w.Header().Set("X-Manifest-Signature", base64.StdEncoding.EncodeToString(r.Signature))
		w.Write(r.Body)
	})
	return mux, nil
}
