package main

import (
	"net/http"
	"net/http/httptest"
	"testing"
)

func TestHealth(t *testing.T) {
	handler := new(market).routes()
	for method, want := range map[string]int{
		"GET":  http.StatusOK,
		"HEAD": http.StatusOK,
		"POST": http.StatusMethodNotAllowed,
	} {
		w := httptest.NewRecorder()
		handler.ServeHTTP(w, httptest.NewRequest(method, "/healthz", nil))
		if w.Code != want {
			t.Errorf("%s /healthz: got %d, want %d", method, w.Code, want)
		}
	}
}
