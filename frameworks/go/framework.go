// Package tweakingframework provides screen-scoped bindings to TaskbarHost.
package tweakingframework

import (
	"context"
	"encoding/json"
	"errors"
	"fmt"
	"io"
	"os"
	"reflect"
	"runtime"
	"sync"
)

var input = json.NewDecoder(os.Stdin)
var output = json.NewEncoder(os.Stdout)
var writes sync.Mutex
var mu sync.Mutex
var callbacks = map[int]reflect.Value{}
var next int
var release []int

// Reference is embedded in generated proxies. The host owns the referenced object.
type Reference struct {
	Ref int `json:"ref"`
}

func (r *Reference) UnmarshalJSON(data []byte) error {
	type plain Reference
	if err := json.Unmarshal(data, (*plain)(r)); err != nil {
		return err
	}
	runtime.AddCleanup(r, func(id int) {
		mu.Lock()
		release = append(release, id)
		mu.Unlock()
	}, r.Ref)
	return nil
}

type frame struct {
	Release  []int             `json:"release"`
	Callback *int              `json:"callback"`
	Args     []json.RawMessage `json:"args"`
	Error    string            `json:"error"`
	Value    json.RawMessage   `json:"value"`
}

func send(message any) {
	writes.Lock()
	defer writes.Unlock()
	if err := output.Encode(message); err != nil {
		panic(err)
	}
}

func save(fn any) int {
	mu.Lock()
	defer mu.Unlock()
	next++
	callbacks[next] = reflect.ValueOf(fn)
	return next
}

func once(fn func()) int {
	var id int
	id = save(func() {
		mu.Lock()
		delete(callbacks, id)
		mu.Unlock()
		fn()
	})
	return id
}

// Post schedules a screen callback from a background goroutine.
func Post(fn func()) { send(map[string]int{"post": once(fn)}) }

// PostAsync reports completion to a background goroutine. Never wait for it
// from a screen callback.
func PostAsync(fn func()) <-chan error {
	done := make(chan error, 1)
	Post(func() {
		defer close(done)
		defer func() {
			if failure := recover(); failure != nil {
				done <- fmt.Errorf("%v", failure)
			}
		}()
		fn()
		done <- nil
	})
	return done
}

type Metadata struct {
	ID          string `json:"id"`
	Name        string `json:"name,omitempty"`
	Author      string `json:"author,omitempty"`
	Description string `json:"description,omitempty"`
	Version     string `json:"version,omitempty"`
	Website     string `json:"website,omitempty"`
}

// Run answers registration requests or serves one display until the host closes the pipe.
func Run(metadata Metadata, initialize func(*Plugin)) {
	if len(os.Args) == 2 && os.Args[1] == "--taskbar-describe" {
		send(struct {
			Metadata
			API int `json:"apiVersion"`
		}{metadata, ApiVersion})
		return
	}
	listen(initialize)
}

// RunDesktop initializes one desktop instance inside an approved SDK package.
func RunDesktop(initialize func(*DesktopPlugin)) {
	listen(initialize)
}

func listen(initialize any) {
	callbacks[0] = reflect.ValueOf(initialize)
	send(map[string]int{"apiVersion": ApiVersion})
	for {
		var m frame
		if err := input.Decode(&m); err == io.EOF {
			return
		} else if err != nil {
			panic(err)
		}
		dispatch(m)
	}
}

func dispatch(m frame) {
	defer func() {
		if err := recover(); err != nil {
			send(map[string]string{"error": fmt.Sprint(err)})
		}
	}()
	mu.Lock()
	for _, id := range m.Release {
		delete(callbacks, id)
	}
	fn := callbacks[*m.Callback]
	mu.Unlock()
	args := make([]reflect.Value, len(m.Args))
	for i, raw := range m.Args {
		arg := reflect.New(fn.Type().In(i))
		if arg.Elem().Kind() == reflect.Func {
			var ref Reference
			unmarshal(raw, &ref)
			arg.Elem().Set(reflect.ValueOf(func(data any) any {
				return get[any](&ref, "invoke", []any{data})
			}))
		} else {
			unmarshal(raw, arg.Interface())
		}
		args[i] = arg.Elem()
	}
	var result any
	if values := fn.Call(args); len(values) != 0 {
		result = values[0].Interface()
	}
	send(map[string]any{"value": result})
}

func unmarshal(data json.RawMessage, value any) {
	if err := json.Unmarshal(data, value); err != nil {
		panic(err)
	}
}

func get[T any](target *Reference, name string, args []any) T {
	var result T
	unmarshal(invoke(target, name, args), &result)
	return result
}

func invoke(target *Reference, name string, args []any) json.RawMessage {
	return request(target, name, args, 0)
}

func start(target *Reference, name string, args []any, ctx context.Context, done any) {
	fn := reflect.ValueOf(done)
	var id int
	var stop func() bool
	var cancel context.CancelFunc
	finish := func(value json.RawMessage, failure *string) {
		if stop != nil {
			stop()
		}
		if cancel != nil {
			cancel()
		}
		mu.Lock()
		delete(callbacks, id)
		mu.Unlock()
		var err error
		if ctx.Err() != nil && failure != nil {
			err = ctx.Err()
		} else if failure != nil {
			err = errors.New(*failure)
		}
		values := []reflect.Value{reflect.ValueOf(&err).Elem()}
		if fn.Type().NumIn() == 2 {
			v := reflect.New(fn.Type().In(0))
			unmarshal(value, v.Interface())
			values = append([]reflect.Value{v.Elem()}, values...)
		}
		fn.Call(values)
	}
	id = save(finish)
	if ctx.Err() != nil {
		message := ctx.Err().Error()
		finish(json.RawMessage("null"), &message)
		return
	}
	if len(args) > 0 {
		if fn, ok := args[0].(func(context.Context) (any, error)); ok {
			args[0] = id
			request(target, name, args, id)
			var worker context.Context
			worker, cancel = context.WithCancel(ctx)
			go computeAsync(id, func() (any, error) { return fn(worker) })
			return
		}
	}
	request(target, name, args, id)
	stop = context.AfterFunc(ctx, func() { send(map[string]int{"cancel": id}) })
}

func computeAsync(id int, compute func() (any, error)) {
	defer func() {
		if failure := recover(); failure != nil {
			send(map[string]any{"computed": id, "error": fmt.Sprint(failure)})
		}
	}()
	value, err := compute()
	if err != nil {
		send(map[string]any{"computed": id, "error": err.Error()})
		return
	}
	send(map[string]any{"computed": id, "value": value})
}

func request(target *Reference, name string, args []any, complete int) json.RawMessage {
	var receiver int
	if target != nil {
		receiver = target.Ref
	}
	for i, arg := range args {
		v := reflect.ValueOf(arg)
		if v.Kind() == reflect.Func {
			if v.IsNil() {
				args[i] = nil
			} else {
				args[i] = save(arg)
			}
		}
	}
	mu.Lock()
	free := release
	release = nil
	mu.Unlock()
	send(map[string]any{"call": name, "target": receiver, "args": args, "complete": complete, "release": free})
	runtime.KeepAlive(target)
	for {
		var m frame
		if err := input.Decode(&m); err != nil {
			panic(err)
		}
		if m.Callback != nil {
			dispatch(m)
			continue
		}
		if m.Error != "" {
			panic(m.Error)
		}
		return m.Value
	}
}
