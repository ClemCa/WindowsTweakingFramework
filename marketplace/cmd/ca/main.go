// Command ca provisions the marketplace on the offline signing machine.
package main

import (
	"crypto/rand"
	"log"
	"os"
	"time"

	"windows-tweaking-framework/marketplace/internal/signing"
)

func main() {
	var root, out string
	switch {
	case len(os.Args) == 3 && os.Args[1] == "pin":
		key := make([]byte, 32)
		rand.Read(key)
		file, err := os.OpenFile(os.Args[2], os.O_WRONLY|os.O_CREATE|os.O_EXCL, 0600)
		if err != nil {
			log.Fatal(err)
		}
		if _, err := file.Write(key); err != nil {
			log.Fatal(err)
		}
		if err := file.Close(); err != nil {
			log.Fatal(err)
		}
		return
	case len(os.Args) == 3 && os.Args[1] == "init":
		out = os.Args[2]
	case len(os.Args) == 4 && os.Args[1] == "issue":
		root, out = os.Args[2], os.Args[3]
	default:
		log.Fatal("usage: ca init <new-root-directory> | ca issue <root-directory> <new-issuer-directory> | ca pin <new-file>")
	}
	if err := signing.Provision(root, out, time.Now()); err != nil {
		log.Fatal(err)
	}
	log.Printf("Created %s credentials in %s. Keep root.key offline.", signing.Algorithm, out)
}
