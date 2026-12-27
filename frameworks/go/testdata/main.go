package main

import (
	"context"
	"errors"
	"fmt"
	"os"
	"time"
	tb "windows-tweaking-framework/frameworks/go"
)

func main() {
	tb.Run(tb.Metadata{ID: "probe"}, func(p *tb.Plugin) {
		if _, err := os.Stat("fail-initialization"); err == nil {
			for {
				if _, err := os.Stat("allow-init-failure"); !os.IsNotExist(err) {
					break
				}
				time.Sleep(10 * time.Millisecond)
			}
			panic("broken init")
		} else if !os.IsNotExist(err) {
			panic(err)
		}
		if _, err := os.Stat("failure-probe"); err == nil {
			registerFailureProbe(p)
			return
		} else if !os.IsNotExist(err) {
			panic(err)
		}
		p.QueryProcessor("probe.query", func(text string) *tb.QueryPlan {
			return tb.NewQueryPlan(1, func() *tb.QueryResult {
				return tb.NewQueryResultDynamic(text, func(area *tb.DrawContext) {
					area.Pixels(func(canvas *tb.PixelCanvas) {
						canvas.SetPixel(0, 0, tb.NewColor(1, 2, 3))
					})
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
		tb.NewQueryPlanAsync(1, func(context.Context) (tb.QueryBuilder, error) {
			return nil, errors.New("lookup failed")
		}).InvokeProcess(func(_ *tb.QueryResult, err error) {
			if err != nil {
				bus.Set(tb.NewBusContract("failure", tb.BusShapeString()), err.Error())
			}
		})
		cancelled := make(chan struct{})
		p.QueryProcessor("probe.async", func(text string) *tb.QueryPlan {
			return tb.NewQueryPlanAsync(1, func(ctx context.Context) (tb.QueryBuilder, error) {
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

func registerFailureProbe(p *tb.Plugin) {
	bus := p.Bus()
	fault := tb.NewBusContract("fault", tb.BusShapeString())
	reply := tb.NewBusContract("reply", tb.BusShapeAny())
	entered := tb.NewBusContract("entered-fault", tb.BusShapeInteger())
	ready := tb.NewBusContract("ready", tb.BusShapeInteger())
	bus.Handle(fault, reply, func(data any) any {
		tb.Post(func() {
			bus.Set(entered, os.Getpid())
			switch data {
			case "exit":
				os.Exit(42)
			case "malformed":
				fmt.Println("not JSON")
			case "stall":
				time.Sleep(30 * time.Second)
			default:
				panic("unexpected fault")
			}
		})
		return true
	})
	p.Desktop().WhenAvailable("bar", func(bar *tb.IBar) {
		bar.SetOrder(42)
		bus.Set(ready, 7)
	})
}
