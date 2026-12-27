package tweakingframework

import (
	"context"
	"fmt"
)

// QueryBuilder runs on the display after the background search finishes.
type QueryBuilder func() *QueryResult

func QueryText(text string) QueryBuilder {
	return func() *QueryResult { return NewQueryResult(text) }
}

// UiBuilder constructs the loaded node on the display thread.
type UiBuilder func() *UiNode

type pendingCallback struct {
	Pending int `json:"pending"`
}

func deferred[T any, B ~func() T](process func(context.Context) (B, error)) pendingCallback {
	ctx, cancel := context.WithCancel(context.Background())
	var build B
	var err error
	ready := make(chan struct{})
	var id int
	id = save(func(cancelled bool) (result any) {
		mu.Lock()
		delete(callbacks, id)
		mu.Unlock()
		defer cancel()
		if cancelled {
			return nil
		}
		<-ready
		defer func() {
			if failure := recover(); failure != nil {
				result = map[string]string{"error": fmt.Sprint(failure)}
			}
		}()
		if err != nil {
			return map[string]string{"error": err.Error()}
		}
		return build()
	})
	go func() {
		defer func() {
			if failure := recover(); failure != nil {
				err = fmt.Errorf("%v", failure)
			}
			close(ready)
			if ctx.Err() == nil {
				send(map[string]int{"ready": id})
			}
		}()
		build, err = process(ctx)
	}()
	return pendingCallback{id}
}
