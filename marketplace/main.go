package main

import (
	"cmp"
	"log"
	"net/http"
	"os"
	"time"
)

func main() {
	s := http.Server{
		Addr:              cmp.Or(os.Getenv("MARKETPLACE_ADDR"), "127.0.0.1:8081"),
		Handler:           server(),
		ReadHeaderTimeout: 5 * time.Second,
		ReadTimeout:       30 * time.Second,
		WriteTimeout:      30 * time.Second,
		IdleTimeout:       time.Minute,
	}
	log.Printf("Serving marketplace on %s", s.Addr)
	log.Fatal(s.ListenAndServe())
}

func server() http.Handler {
	mux := http.NewServeMux()
	mux.HandleFunc("GET /healthz", func(w http.ResponseWriter, _ *http.Request) {
		w.WriteHeader(http.StatusOK)
	})
	return mux
}
