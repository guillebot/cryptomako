package s3_test

import (
	"bytes"
	"context"
	"errors"
	"fmt"
	"net/http"
	"strings"
	"testing"
	"time"

	"github.com/guillebot/cryptomako/linux/internal/s3"
	"github.com/guillebot/cryptomako/linux/internal/s3/s3test"
)

func newClient(t *testing.T, srv *s3test.Server) *s3.Client {
	t.Helper()
	c, err := s3.New(s3.Settings{Endpoint: srv.URL, Region: "us-east-1", Bucket: srv.Bucket, AccessKey: "AKTEST", SecretKey: "secret-test"})
	if err != nil {
		t.Fatal(err)
	}
	hc := srv.Client()
	hc.CheckRedirect = func(*http.Request, []*http.Request) error { return http.ErrUseLastResponse }
	hc.Timeout = 10 * time.Second
	c.SetHTTPClient(hc)
	return c
}

func TestNewValidatesSettings(t *testing.T) {
	cases := []struct {
		name string
		s    s3.Settings
		want string
	}{
		{"empty endpoint", s3.Settings{Bucket: "b"}, "empty endpoint"},
		{"plain http", s3.Settings{Endpoint: "http://minio:9000", Bucket: "b"}, "HTTPS required"},
		{"userinfo", s3.Settings{Endpoint: "https://user:pw@minio:9000", Bucket: "b"}, "userinfo"},
		{"empty bucket", s3.Settings{Endpoint: "https://minio:9000"}, "empty bucket"},
	}
	for _, tc := range cases {
		t.Run(tc.name, func(t *testing.T) {
			_, err := s3.New(tc.s)
			if err == nil || !strings.Contains(err.Error(), tc.want) {
				t.Fatalf("want error containing %q, got %v", tc.want, err)
			}
		})
	}
	if _, err := s3.New(s3.Settings{Endpoint: "HTTPS://minio:9000", Bucket: "b"}); err != nil {
		t.Fatalf("upper-case scheme should be accepted: %v", err)
	}
}

func TestPutGetHeadDeleteRoundTrip(t *testing.T) {
	srv := s3test.New("vault")
	defer srv.Close()
	c := newClient(t, srv)
	ctx := context.Background()

	if ok, err := c.HeadObject(ctx, "d/AB/x.c9r"); err != nil || ok {
		t.Fatalf("head missing: ok=%v err=%v", ok, err)
	}
	body := bytes.Repeat([]byte("ciphertext"), 1000)
	if err := c.PutObject(ctx, "/d/AB/x.c9r", body); err != nil {
		t.Fatal(err)
	}
	if _, ok := srv.Object("d/AB/x.c9r"); !ok {
		t.Fatalf("leading slash not trimmed; keys=%v", srv.Keys())
	}
	if !strings.HasPrefix(srv.LastAuth(), "AWS4-HMAC-SHA256 Credential=AKTEST/") || !strings.Contains(srv.LastAuth(), "/us-east-1/s3/aws4_request") {
		t.Fatalf("unexpected Authorization header %q", srv.LastAuth())
	}
	if ok, err := c.HeadObject(ctx, "d/AB/x.c9r"); err != nil || !ok {
		t.Fatalf("head present: ok=%v err=%v", ok, err)
	}
	got, err := c.GetObject(ctx, "d/AB/x.c9r")
	if err != nil || !bytes.Equal(got, body) {
		t.Fatalf("get: err=%v len=%d", err, len(got))
	}
	if err := c.PutObject(ctx, "empty.c9r", nil); err != nil {
		t.Fatalf("empty put: %v", err)
	}
	if got, err := c.GetObject(ctx, "empty.c9r"); err != nil || len(got) != 0 {
		t.Fatalf("empty get: %v %d", err, len(got))
	}
	if err := c.DeleteObject(ctx, "d/AB/x.c9r"); err != nil {
		t.Fatal(err)
	}
	if ok, _ := c.HeadObject(ctx, "d/AB/x.c9r"); ok {
		t.Fatal("object still there after delete")
	}
}

func TestGetMissingIsNotFoundHTTPError(t *testing.T) {
	srv := s3test.New("vault")
	defer srv.Close()
	c := newClient(t, srv)
	_, err := c.GetObject(context.Background(), "nope")
	var he *s3.HTTPError
	if !errors.As(err, &he) || he.Status != 404 || he.Code != "NoSuchKey" || !he.IsNotFound() || he.IsWrite() {
		t.Fatalf("want 404 NoSuchKey HTTPError, got %#v", err)
	}
	if !strings.Contains(err.Error(), "HTTP 404") {
		t.Fatalf("Error() lost HTTP status: %v", err)
	}
}

func TestWrongBucketIsNotObjectNotFound(t *testing.T) {
	srv := s3test.New("vault")
	defer srv.Close()
	c, _ := s3.New(s3.Settings{Endpoint: srv.URL, Region: "us-east-1", Bucket: "other", AccessKey: "a", SecretKey: "b"})
	c.SetHTTPClient(srv.Client())
	_, err := c.GetObject(context.Background(), "k")
	var he *s3.HTTPError
	if !errors.As(err, &he) || he.Code != "NoSuchBucket" || he.IsNotFound() {
		t.Fatalf("want NoSuchBucket (not 'object missing'), got %v", err)
	}
	if msg := s3.Explain(err, "other"); !strings.Contains(msg, "other") {
		t.Fatalf("explain should name the bucket: %q", msg)
	}
}

func TestWriteFailuresFailClosed(t *testing.T) {
	srv := s3test.New("vault")
	defer srv.Close()
	c := newClient(t, srv)
	srv.SetFail(func(r *http.Request) (int, string) {
		if r.Method == http.MethodPut || r.Method == http.MethodDelete {
			return 403, "<Error><Code>AccessDenied</Code><Message>Access Denied.</Message></Error>"
		}
		return 0, ""
	})
	err := c.PutObject(context.Background(), "k", []byte("x"))
	var he *s3.HTTPError
	if !errors.As(err, &he) || he.Status != 403 || !he.IsWrite() || he.Code != "AccessDenied" {
		t.Fatalf("put: want 403 AccessDenied write error, got %v", err)
	}
	if err := c.DeleteObject(context.Background(), "k"); err == nil {
		t.Fatal("delete must fail closed on 403")
	}
	if len(srv.Keys()) != 0 {
		t.Fatalf("nothing should be stored: %v", srv.Keys())
	}
	if msg := s3.Explain(err, "vault"); msg == "" || strings.Contains(msg, "<Error>") {
		t.Fatalf("explain should be plain language: %q", msg)
	}
}

func TestServerErrorsSurfaceForEveryVerb(t *testing.T) {
	srv := s3test.New("vault")
	defer srv.Close()
	c := newClient(t, srv)
	srv.SetFail(func(*http.Request) (int, string) {
		return 503, "<Error><Code>SlowDown</Code><Message>Please reduce your request rate.</Message></Error>"
	})
	ctx := context.Background()
	if _, err := c.GetObject(ctx, "k"); err == nil {
		t.Error("get should fail")
	}
	if _, err := c.HeadObject(ctx, "k"); err == nil {
		t.Error("head should fail on 503 (only 404 means missing)")
	}
	if _, err := c.ListObjectsV2(ctx, "", "/", ""); err == nil {
		t.Error("list should fail")
	}
	if err := c.PutObject(ctx, "k", []byte("x")); err == nil {
		t.Error("put should fail")
	}
}

func TestRedirectsAreNotFollowed(t *testing.T) {
	srv := s3test.New("vault")
	defer srv.Close()
	c := newClient(t, srv)
	srv.SetFail(func(r *http.Request) (int, string) {
		return http.StatusMovedPermanently, "<Error><Code>PermanentRedirect</Code><Message>use the other endpoint</Message></Error>"
	})
	before := srv.Requests("GET")
	_, err := c.GetObject(context.Background(), "k")
	var he *s3.HTTPError
	if !errors.As(err, &he) || he.Status != 301 {
		t.Fatalf("want 301 error (redirect not followed), got %v", err)
	}
	if srv.Requests("GET")-before != 1 {
		t.Fatalf("redirect was followed: %d GETs", srv.Requests("GET")-before)
	}
}

func TestDefaultClientRefusesRedirectsAndUntrustedTLS(t *testing.T) {
	srv := s3test.New("vault")
	defer srv.Close()
	// No SetHTTPClient: the built-in client must not trust the test CA.
	c, err := s3.New(s3.Settings{Endpoint: srv.URL, Region: "us-east-1", Bucket: "vault", AccessKey: "a", SecretKey: "b"})
	if err != nil {
		t.Fatal(err)
	}
	_, err = c.GetObject(context.Background(), "k")
	if err == nil {
		t.Fatal("self-signed certificate must be rejected")
	}
	if msg := s3.Explain(err, "vault"); !strings.Contains(strings.ToLower(msg), "certificate") {
		t.Fatalf("explain should mention the certificate: %q", msg)
	}
}

func TestListObjectsV2PaginatesAndGroupsPrefixes(t *testing.T) {
	srv := s3test.New("vault")
	defer srv.Close()
	srv.PageSize = 3
	c := newClient(t, srv)
	for i := 0; i < 7; i++ {
		srv.SetObject(fmt.Sprintf("d/AA/f%d.c9r", i), []byte("x"))
	}
	srv.SetObject("d/AA/sub.c9r/dir.c9r", []byte("id"))
	srv.SetObject("d/BB/other.c9r", []byte("y"))
	var objects, prefixes []string
	token := ""
	pages := 0
	for {
		page, err := c.ListObjectsV2(context.Background(), "d/AA/", "/", token)
		if err != nil {
			t.Fatal(err)
		}
		pages++
		for _, o := range page.Objects {
			objects = append(objects, o.Key)
			if o.ETag == "" || strings.Contains(o.ETag, "\"") || o.Size != 1 {
				t.Fatalf("object metadata not parsed: %+v", o)
			}
		}
		prefixes = append(prefixes, page.CommonPrefixes...)
		if !page.IsTruncated {
			break
		}
		token = page.NextContinuationToken
	}
	if len(objects) != 7 || len(prefixes) != 1 || prefixes[0] != "d/AA/sub.c9r/" || pages != 3 {
		t.Fatalf("objects=%v prefixes=%v pages=%d", objects, prefixes, pages)
	}
}

func TestListObjectsV2RejectsGarbage(t *testing.T) {
	srv := s3test.New("vault")
	defer srv.Close()
	c := newClient(t, srv)
	srv.SetFail(func(r *http.Request) (int, string) { return 200, "<html>captive portal</html>" })
	if _, err := c.ListObjectsV2(context.Background(), "", "", ""); err == nil {
		t.Fatal("non-S3 body must be an error")
	}
}

func TestContextCancelStopsRequest(t *testing.T) {
	srv := s3test.New("vault")
	defer srv.Close()
	c := newClient(t, srv)
	ctx, cancel := context.WithCancel(context.Background())
	cancel()
	if _, err := c.GetObject(ctx, "k"); err == nil || !errors.Is(err, context.Canceled) {
		t.Fatalf("want context.Canceled, got %v", err)
	}
}

func TestWipeCredentialsBreaksSigning(t *testing.T) {
	srv := s3test.New("vault")
	defer srv.Close()
	c := newClient(t, srv)
	c.WipeCredentials()
	c.WipeCredentials() // idempotent
	var nilClient *s3.Client
	nilClient.WipeCredentials() // nil-safe
	_ = c.PutObject(context.Background(), "k", []byte("x"))
	if !strings.Contains(srv.LastAuth(), "Credential=/") {
		t.Fatalf("access key still used after WipeCredentials: %q", srv.LastAuth())
	}
}

func TestPayloadSHA256(t *testing.T) {
	if got := s3.PayloadSHA256(nil); got != s3.EmptyPayloadSHA256 {
		t.Fatalf("empty payload hash %s", got)
	}
	if got := s3.PayloadSHA256([]byte("abc")); got != "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad" {
		t.Fatalf("sha256(abc) = %s", got)
	}
}
