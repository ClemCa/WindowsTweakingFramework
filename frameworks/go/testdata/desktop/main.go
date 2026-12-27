package main

import (
	"os"
	tb "windows-tweaking-framework/frameworks/go"
)

func main() {
	tb.RunDesktop(func(p *tb.DesktopPlugin) {
		p.Keyboard().Listen(func(*tb.KeyEvent) {}).Dispose()
		p.Displays()
		p.ForegroundWindow()
		p.HideOverlay()
		called := false
		tb.NewMenuEntryAction("Test", func() { called = true }).InvokeRun()
		if !called {
			panic("nested desktop callback failed")
		}
		tb.Post(func() {
			if err := os.WriteFile("result", []byte(p.Id()), 0600); err != nil {
				panic(err)
			}
		})
	})
}
