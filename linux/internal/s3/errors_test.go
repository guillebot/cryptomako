package s3

import (
	"errors"
	"fmt"
	"net"
	"strings"
	"testing"
)

func TestParseErrorBody(t *testing.T) {
	code, msg := ParseErrorBody([]byte(`<?xml version="1.0" encoding="UTF-8"?>
<Error><Code>AccessDenied</Code><Message>Access Denied.</Message><Key>a/b</Key></Error>`))
	if code != "AccessDenied" || msg != "Access Denied." {
		t.Fatalf("got %q %q", code, msg)
	}
	if c, m := ParseErrorBody([]byte("not xml")); c != "" || m != "" {
		t.Fatalf("plain text parsed as %q %q", c, m)
	}
	if c, _ := ParseErrorBody([]byte("<Error><Code>Trunc")); c != "" {
		t.Fatalf("truncated body parsed as %q", c)
	}
}

func TestHTTPErrorKeepsHTTPStatusText(t *testing.T) {
	e := newHTTPError(404, "GET", "vault.cryptomator", []byte("<Error><Code>NoSuchKey</Code><Message>nope</Message></Error>"))
	if !strings.Contains(e.Error(), "HTTP 404") || !strings.Contains(e.Error(), "NoSuchKey") {
		t.Fatalf("message %q", e.Error())
	}
	if !e.IsNotFound() {
		t.Fatal("NoSuchKey must be not-found")
	}
	nb := newHTTPError(404, "GET", "vault.cryptomator", []byte("<Error><Code>NoSuchBucket</Code></Error>"))
	if nb.IsNotFound() {
		t.Fatal("NoSuchBucket must not look like a missing object")
	}
}

func TestExplainSentences(t *testing.T) {
	cases := []struct {
		err  *HTTPError
		want string
	}{
		{&HTTPError{Status: 403, Method: "GET", Key: "k", Code: "AccessDenied"}, "isn't allowed to read bucket \u201cb\u201d"},
		{&HTTPError{Status: 403, Method: "PUT", Key: "k", Code: "AccessDenied"}, "can read bucket \u201cb\u201d but isn't allowed to write"},
		{&HTTPError{Status: 403, Method: "DELETE", Key: "k", Code: "AccessDenied"}, "isn't allowed to delete"},
		{&HTTPError{Status: 403, Method: "PUT", Key: "k"}, "isn't allowed to write"},
		{&HTTPError{Status: 403, Method: "GET", Code: "SignatureDoesNotMatch"}, "secret key doesn't match this access key ID"},
		{&HTTPError{Status: 403, Method: "GET", Code: "InvalidAccessKeyId"}, "doesn't recognize this access key ID"},
		{&HTTPError{Status: 404, Method: "GET", Code: "NoSuchBucket"}, "doesn't exist on this server"},
		{&HTTPError{Status: 403, Method: "GET", Code: "RequestTimeTooSkewed"}, "clock"},
		{&HTTPError{Status: 500, Method: "GET", Key: "k", Code: "InternalError", Message: "boom."}, "returned HTTP 500 for GET k: InternalError: boom."},
	}
	for _, c := range cases {
		got := Explain(fmt.Errorf("wrapped: %w", c.err), "b")
		if !strings.Contains(got, c.want) {
			t.Errorf("%s/%s: %q lacks %q", c.err.Method, c.err.Code, got, c.want)
		}
	}
}

func TestExplainPassesOtherErrorsThrough(t *testing.T) {
	if got := Explain(errors.New("vault: unlock failed"), "b"); got != "vault: unlock failed" {
		t.Fatalf("got %q", got)
	}
	dns := &net.DNSError{Name: "s3.example", Err: "no such host"}
	if got := Explain(fmt.Errorf("get: %w", dns), ""); !strings.Contains(got, "s3.example") {
		t.Fatalf("dns: %q", got)
	}
}

func TestIsTransient(t *testing.T) {
	if IsTransient(&HTTPError{Status: 403, Code: "AccessDenied"}) {
		t.Fatal("403 is not transient")
	}
	if !IsTransient(&HTTPError{Status: 503}) {
		t.Fatal("503 is transient")
	}
	if !IsTransient(fmt.Errorf("x: %w", &net.OpError{Op: "dial", Err: errors.New("connection refused")})) {
		t.Fatal("dial error is transient")
	}
	if IsTransient(errors.New("vault: unlock failed")) {
		t.Fatal("unlock failure is not transient")
	}
}
