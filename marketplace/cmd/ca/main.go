// Command ca provisions the marketplace on the offline signing machine.
package main

import (
	"crypto/rand"
	"log"
	"os"
	"path/filepath"
	"time"

	"windows-tweaking-framework/marketplace/internal/signing"
)

func main() {
	var root, out string
	switch {
	case len(os.Args) == 4 && os.Args[1] == "export":
		dir := os.Args[2]
		ca, err := signing.Load(dir, time.Now())
		if err != nil {
			log.Fatal(err)
		}
		pin, err := os.ReadFile(filepath.Join(dir, "pin.key"))
		if err != nil {
			log.Fatal(err)
		}
		value, err := ca.EncodeCredentials(pin)
		if err != nil {
			log.Fatal(err)
		}
		writeNew(os.Args[3], []byte("MARKETPLACE_CREDENTIALS_BASE64="+value+"\n"))
		return
	case len(os.Args) == 3 && os.Args[1] == "pin":
		key := make([]byte, 32)
		rand.Read(key)
		writeNew(os.Args[2], key)
		return
	case len(os.Args) == 3 && os.Args[1] == "init":
		out = os.Args[2]
	case len(os.Args) == 4 && os.Args[1] == "issue":
		root, out = os.Args[2], os.Args[3]
	default:
		log.Fatal("usage: ca init <new-root-directory> | ca issue <root-directory> <new-issuer-directory> | ca pin <new-file> | ca export <issuer-directory> <new-env-file>")
	}
	if err := signing.Provision(root, out, time.Now()); err != nil {
		log.Fatal(err)
	}
	log.Printf("Created %s credentials in %s. Keep root.key offline.", signing.Algorithm, out)
}

func writeNew(path string, data []byte) {
	file, err := os.OpenFile(path, os.O_WRONLY|os.O_CREATE|os.O_EXCL, 0600)
	if err != nil {
		log.Fatal(err)
	}
	_, err = file.Write(data)
	if closeErr := file.Close(); err == nil {
		err = closeErr
	}
	if err != nil {
		os.Remove(path)
		log.Fatal(err)
	}
}
