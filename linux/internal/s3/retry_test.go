package s3_test

import (
	"context"
	"errors"
	"net/http"
	"strings"
	"sync/atomic"
	"testing"
	"time"

	"github.com/guillebot/cryptomako/linux/internal/s3"
	"github.com/guillebot/cryptomako/linux/internal/s3/s3test"
)

func fastPolicy(c *s3.Client, stall time.Duration) {
	c.SetRetryPolicy(s3.RetryPolicy{Attempts: 3, BaseDelay: 10 * time.Millisecond, Stall: stall})
}

func TestRetriesTransient5xxThenSucceeds(t *testing.T) {
	srv := s3test.New("vault")
	defer srv.Close()
	c := newClient(t, srv)
	fastPolicy(c, 5*time.Second)
	var n atomic.Int32
	srv.SetFail(func(r *http.Request) (int, string) {
		if r.Method == http.MethodPut && n.Add(1) <= 2 {
			return http.StatusServiceUnavailable, "<Error><Code>SlowDown</Code></Error>"
		}
		return 0, ""
	})
	if err := c.PutObject(context.Background(), "k", []byte("v")); err != nil {
		t.Fatalf("third try should succeed: %v", err)
	}
	if got, _ := srv.Object("k"); string(got) != "v" {
		t.Fatalf("object = %q", got)
	}
	if n.Load() != 3 {
		t.Fatalf("PUT tries = %d, want 3", n.Load())
	}
}

func TestDoesNotRetryClientErrors(t *testing.T) {
	srv := s3test.New("vault")
	defer srv.Close()
	c := newClient(t, srv)
	fastPolicy(c, 5*time.Second)
	var n atomic.Int32
	srv.SetFail(func(r *http.Request) (int, string) {
		n.Add(1)
		return http.StatusForbidden, "<Error><Code>AccessDenied</Code></Error>"
	})
	if err := c.PutObject(context.Background(), "k", []byte("v")); err == nil {
		t.Fatal("403 must fail")
	}
	if n.Load() != 1 {
		t.Fatalf("403 was retried: %d tries", n.Load())
	}
}

func TestGivesUpAfterAttemptsOn5xx(t *testing.T) {
	srv := s3test.New("vault")
	defer srv.Close()
	c := newClient(t, srv)
	fastPolicy(c, 5*time.Second)
	var n atomic.Int32
	srv.SetFail(func(r *http.Request) (int, string) {
		n.Add(1)
		return http.StatusInternalServerError, "<Error><Code>InternalError</Code></Error>"
	})
	if _, err := c.GetObject(context.Background(), "k"); err == nil {
		t.Fatal("500 must fail")
	}
	if n.Load() != 3 {
		t.Fatalf("tries = %d, want 3", n.Load())
	}
}

func TestStalledServerTimesOutAndRetries(t *testing.T) {
	srv := s3test.New("vault")
	defer srv.Close()
	c := newClient(t, srv)
	fastPolicy(c, 200*time.Millisecond)
	var n atomic.Int32
	release := make(chan struct{})
	defer close(release)
	srv.SetFail(func(r *http.Request) (int, string) {
		n.Add(1)
		select { // hang far longer than the stall timeout
		case <-release:
		case <-time.After(3 * time.Second):
		}
		return http.StatusServiceUnavailable, ""
	})
	start := time.Now()
	err := c.PutObject(context.Background(), "k", []byte("v"))
	if err == nil {
		t.Fatal("stalled server must fail")
	}
	if !errors.Is(err, s3.ErrStalled) || !strings.Contains(err.Error(), "3 tries") {
		t.Fatalf("error = %v", err)
	}
	if took := time.Since(start); took > 2*time.Second {
		t.Fatalf("took %s; the stall timeout did not fire", took)
	}
	if n.Load() != 3 {
		t.Fatalf("tries = %d", n.Load())
	}
}

func TestCancelledContextStopsRetrying(t *testing.T) {
	srv := s3test.New("vault")
	defer srv.Close()
	c := newClient(t, srv)
	c.SetRetryPolicy(s3.RetryPolicy{Attempts: 5, BaseDelay: time.Second, Stall: time.Second})
	srv.SetFail(func(r *http.Request) (int, string) { return http.StatusServiceUnavailable, "" })
	ctx, cancel := context.WithTimeout(context.Background(), 100*time.Millisecond)
	defer cancel()
	start := time.Now()
	if err := c.DeleteObject(ctx, "k"); err == nil {
		t.Fatal("want error")
	}
	if time.Since(start) > 900*time.Millisecond {
		t.Fatal("backoff ignored the cancelled context")
	}
}

func TestHeadObjectInfoAndListModTimes(t *testing.T) {
	srv := s3test.New("vault")
	defer srv.Close()
	c := newClient(t, srv)
	if err := c.PutObject(context.Background(), "dir/a", []byte("12345")); err != nil {
		t.Fatal(err)
	}
	meta, ok, err := c.HeadObjectInfo(context.Background(), "dir/a")
	if err != nil || !ok || meta.Size != 5 {
		t.Fatalf("head: %+v %v %v", meta, ok, err)
	}
	if _, ok, err := c.HeadObjectInfo(context.Background(), "dir/missing"); ok || err != nil {
		t.Fatalf("missing: %v %v", ok, err)
	}
	res, err := c.ListObjectsV2(context.Background(), "dir/", "/", "")
	if err != nil || len(res.Objects) != 1 || res.Objects[0].Size != 5 {
		t.Fatalf("list: %+v %v", res, err)
	}
}
