//go:build darwin

package helperwire

import (
	"bufio"
	"bytes"
	"context"
	"errors"
	"fmt"
	"io"
	"os"
	"os/exec"
	"strings"
	"sync"
	"syscall"
	"testing"
	"time"

	"golang.org/x/sys/unix"
)

const j8Diagnostic = `{"type":"session_error","code":"queue_full"}`

// Observe the real nonblocking callback without replacing its poller or writes.
type j8ObservedRaw struct {
	syscall.RawConn
	blocked   func()
	completed func()
}

func (r j8ObservedRaw) Write(attempt func(uintptr) bool) error {
	return r.RawConn.Write(func(fd uintptr) bool {
		complete := attempt(fd)
		if !complete && r.blocked != nil {
			r.blocked()
		}
		if complete && r.completed != nil {
			r.completed()
		}
		return complete
	})
}

func TestJ8DarwinStdoutPipes(t *testing.T) {
	const marker = "WGSLIRP_J8_DARWIN_PIPE_CHILD"
	if mode := os.Getenv(marker); mode != "" {
		j8StdoutChild(t, mode)
		os.Exit(0) // Never mix the test runner's PASS text into protocol stdout.
	}
	for _, mode := range []string{"zero-bytes", "after-lf", "partial-frame", "timeout"} {
		t.Run(mode, func(t *testing.T) {
			ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
			defer cancel()
			cmd := exec.CommandContext(ctx, os.Args[0], "-test.run=^TestJ8DarwinStdoutPipes$")
			cmd.Env = append(os.Environ(), marker+"="+mode)
			input, err := cmd.StdinPipe()
			if err != nil {
				t.Fatal(err)
			}
			defer input.Close()
			diagnostics, err := cmd.StderrPipe()
			if err != nil {
				t.Fatal(err)
			}
			if err := diagnostics.(*os.File).SetReadDeadline(time.Now().Add(9 * time.Second)); err != nil {
				t.Fatal(err)
			}
			reader, writer, err := os.Pipe()
			if err != nil {
				t.Fatal(err)
			}
			defer reader.Close()
			defer writer.Close()
			if err := reader.SetReadDeadline(time.Now().Add(9 * time.Second)); err != nil {
				t.Fatal(err)
			}
			prefix := 0
			if mode != "after-lf" {
				prefix = j8FillPipe(t, writer)
				if mode != "zero-bytes" {
					// Leave known room for a genuine partial write, with filler still queued.
					drain := prefix / 2
					if drain > 4096 {
						drain = 4096
					}
					removed := make([]byte, drain)
					if _, err := io.ReadFull(reader, removed); err != nil {
						t.Fatal(err)
					}
					prefix -= drain
				}
			}
			cmd.Stdout = writer
			if err := cmd.Start(); err != nil {
				t.Fatal(err)
			}
			defer func() {
				cancel()
				if cmd.ProcessState == nil {
					_ = cmd.Wait()
				}
			}()
			_ = writer.Close()
			stderr := bufio.NewReader(diagnostics)
			expect := func(want string) {
				t.Helper()
				if got, err := stderr.ReadString('\n'); err != nil || got != want {
					t.Fatalf("expected %q, got %q (%v)", want, got, err)
				}
			}
			if mode != "after-lf" {
				// A real unix.Write EAGAIN must be observed before cancellation. No sleeps.
				expect("stdout EAGAIN\n")
				if mode != "timeout" {
					if _, err := input.Write([]byte{1}); err != nil {
						t.Fatal(err)
					}
				}
			}
			if mode == "zero-bytes" || mode == "after-lf" {
				expect("boundary preserved\n")
				fill := make([]byte, prefix)
				if _, err := io.ReadFull(reader, fill); err != nil || !bytes.Equal(fill, bytes.Repeat([]byte{'x'}, prefix)) {
					t.Fatalf("cancelled write changed prefilled bytes: %v", err)
				}
				// Permit the diagnostic only after zero-byte cancellation has returned.
				if err := input.Close(); err != nil {
					t.Fatal(err)
				}
				got, err := io.ReadAll(reader)
				want := j8Diagnostic + "\n"
				if mode == "after-lf" {
					want = "{}\n" + want
				}
				if err != nil || string(got) != want {
					t.Fatalf("diagnostic stream = %q (%v)", got, err)
				}
			} else {
				expect("partial stream retired\n")
				// The child stays alive waiting for stdin EOF. This EOF must come from
				// output retirement, not process exit, and no terminal frame may follow.
				got, err := io.ReadAll(reader)
				if err != nil {
					t.Fatal(err)
				}
				if len(got) <= prefix || len(got)-prefix >= MaxFrameBytes+1 || bytes.ContainsRune(got, '\n') {
					t.Fatalf("expected truncated frame without LF: filler=%d bytes=%d", prefix, len(got))
				}
				if !bytes.Equal(got[:prefix], bytes.Repeat([]byte{'x'}, prefix)) || !bytes.Equal(got[prefix:], j8Payload()[:len(got)-prefix]) {
					t.Fatal("partial response bytes changed")
				}
				_ = input.Close()
			}
			if err := cmd.Wait(); err != nil {
				t.Fatal(err)
			}
		})
	}
}

func j8Payload() []byte {
	return []byte(`{"padding":"` + strings.Repeat("p", MaxFrameBytes-len(`{"padding":""}`)) + `"}`)
}

// Darwin has no Linux F_SETPIPE_SZ. Fill its actual pipe capacity, down to the
// final byte, using nonblocking writes. Never assume that 4096-byte EAGAIN means
// a three-byte response cannot fit.
func j8FillPipe(t *testing.T, writer *os.File) int {
	t.Helper()
	fd := int(writer.Fd())
	if err := unix.SetNonblock(fd, true); err != nil {
		t.Fatal(err)
	}
	defer func() {
		if err := unix.SetNonblock(fd, false); err != nil {
			t.Error(err)
		}
	}()
	total := 0
	for _, size := range []int{4096, 1} {
		data := bytes.Repeat([]byte{'x'}, size)
		for {
			n, err := unix.Write(fd, data)
			if n > 0 {
				total += n
			}
			if err == unix.EAGAIN {
				break
			}
			if err == unix.EINTR {
				continue
			}
			if err != nil || n == 0 {
				t.Fatalf("pipe fill: %d (%v)", n, err)
			}
			if total > 16*MaxFrameBytes {
				t.Fatal("pipe unexpectedly unbounded")
			}
		}
	}
	if total < 2 {
		t.Fatal("pipe capacity too small")
	}
	return total
}

func j8StdoutChild(t *testing.T, mode string) {
	out, err := NewStdoutOutput()
	if err != nil {
		t.Fatal(err)
	}
	writer := out.writer.(*stdoutWriter)
	raw := writer.raw
	ctx, cancel := context.WithCancel(context.Background())
	defer cancel()
	var once sync.Once
	observed := j8ObservedRaw{RawConn: raw, blocked: func() { once.Do(func() { fmt.Fprintln(os.Stderr, "stdout EAGAIN") }) }}
	if mode == "after-lf" {
		observed.completed = cancel // Runs after the real callback writes the LF.
	} else if mode != "timeout" {
		go func() {
			if _, err := io.ReadFull(os.Stdin, make([]byte, 1)); err != nil {
				return
			}
			cancel()
		}()
	}
	writer.raw = observed
	payload := []byte("{}")
	if mode == "partial-frame" || mode == "timeout" {
		payload = j8Payload()
	}
	start := time.Now()
	err = out.WriteFrame(ctx, payload)
	writer.raw = raw
	if mode == "zero-bytes" {
		if !errors.Is(err, context.Canceled) || !out.Usable() {
			t.Fatalf("zero-byte cancellation: %v usable=%v", err, out.Usable())
		}
	} else if mode == "after-lf" {
		if err != nil || !errors.Is(ctx.Err(), context.Canceled) || !out.Usable() {
			t.Fatalf("after-LF cancellation: %v", err)
		}
	} else {
		want := context.Canceled
		if mode == "timeout" {
			want = context.DeadlineExceeded
			if time.Since(start) < 4*time.Second {
				t.Fatal("write timed out before its five-second budget")
			}
		}
		if !errors.Is(err, want) || out.Usable() {
			t.Fatalf("partial cancellation: %v usable=%v", err, out.Usable())
		}
		if err := out.WriteFrame(context.Background(), []byte(j8Diagnostic)); !errors.Is(err, ErrOutputClosed) {
			t.Fatalf("retired diagnostic: %v", err)
		}
		fmt.Fprintln(os.Stderr, "partial stream retired")
		_, _ = io.ReadAll(os.Stdin)
		return
	}
	fmt.Fprintln(os.Stderr, "boundary preserved")
	if _, err := io.ReadAll(os.Stdin); err != nil {
		t.Fatal(err)
	}
	if err := out.WriteFrame(context.Background(), []byte(j8Diagnostic)); err != nil {
		t.Fatal(err)
	}
}
