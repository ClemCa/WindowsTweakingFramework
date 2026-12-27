package main

import (
	"fmt"
	tb "windows-tweaking-framework/frameworks/go"
)

func main() {
	tb.Run(tb.Metadata{ID: "sample.go", Name: "Go counter"}, func(p *tb.Plugin) {
		count := tb.NewSignal(0)
		p.Desktop().WhenAvailableWithRegionId("taskbar", "tray", func(region *tb.IRegion) {
			label := tb.TextDynamic(func() string { return fmt.Sprintf("Go: %v", count.Value()) })
			region.Widget("counter", tb.Button(label, func() {
				count.SetValue(count.Value().(float64) + 1)
			}))
		})
		p.Settings().Widget("reset", tb.Button(tb.Text("Reset Go counter"), func() { count.SetValue(0) }))
	})
}
