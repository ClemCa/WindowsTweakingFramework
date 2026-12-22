package main

import (
	"context"
	"errors"
	tb "windows-taskbar-framework/frameworks/go"
)

func main() {
	tb.Run(func(p *tb.Plugin) {
		p.QueryProcessorWithCancellation("probe.query", func(string) float64 { return 1 }, func(text string, cancelled bool) *tb.QueryResult {
			return tb.NewQueryResultDynamic(text, func(area *tb.DrawContext) {
				area.Pixels(func(canvas *tb.PixelCanvas) {
					canvas.SetPixel(0, 0, tb.NewColor(1, 2, 3))
				})
			})
		})
		p.Contribute("echo", func(v any) any { return v })
		p.ContributionType("echo").Get()[0].TryInvoke(func(echo func(any) any) {
			if echo("test") != "test" {
				panic("echo failed")
			}
		})
		bus := p.Bus()
		tb.PluginMatchAsync(1, func(context.Context) (tb.QueryBuilder, error) {
			return nil, errors.New("lookup failed")
		}).InvokeProcess(func(_ *tb.QueryResult, err error) {
			if err != nil {
				bus.Set(tb.NewBusContract("failure", tb.BusShapeString()), err.Error())
			}
		})
		cancelled := make(chan struct{})
		p.QueryProcessorAsync("probe.async", func(string) float64 { return 1 }, func(ctx context.Context, text string) (tb.QueryBuilder, error) {
			if text == "old" {
				tb.Post(func() { bus.Set(tb.NewBusContract("started", tb.BusShapeBoolean()), true) })
				<-ctx.Done()
				close(cancelled)
				return tb.QueryText("stale"), nil
			}
			<-cancelled
			var owner string
			if err := <-tb.PostAsync(func() { owner = p.Id() }); err != nil {
				return nil, err
			}
			return func() *tb.QueryResult { return tb.NewQueryResult(owner + ":" + text) }, nil
		})
		p.RunAsync(func() (any, error) { return 9, nil }, func(value any) {
			bus.Set(tb.NewBusContract("computed", tb.BusShapeInteger()), value)
		}, func(err error) {
			if err != nil {
				panic(err)
			}
		})
		request := tb.NewBusContract("request", tb.BusShapeAny())
		reply := tb.NewBusContract("reply", tb.BusShapeAny())
		bus.Handle(request, reply, func(data any) any {
			return map[string]any{"owner": p.Id(), "payload": data}
		})
		p.Desktop().WhenAvailable("bar", func(bar *tb.IBar) {
			bar.SetOrder(42)
			bus.Set(reply, bus.Send(request, reply, []any{"nested", 1}))
		})
		p.Config().ReadAsync("test", 7, func(value any, err error) {
			if err != nil {
				panic(err)
			}
			tb.Post(func() { bus.Set(tb.NewBusContract("ready", tb.BusShapeInteger()), value) })
		})
	})
}
