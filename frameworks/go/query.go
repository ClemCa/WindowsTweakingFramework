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

type pendingQuery struct {
	Pending int `json:"pending"`
}

func asyncQuery(process func(context.Context) (QueryBuilder, error)) pendingQuery {
	ctx, cancel := context.WithCancel(context.Background())
	var build QueryBuilder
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
				send(map[string]int{"queryReady": id})
			}
		}()
		build, err = process(ctx)
	}()
	return pendingQuery{id}
}
