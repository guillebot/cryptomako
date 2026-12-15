package s3

import (
	"bytes"
	"encoding/xml"
	"errors"
	"fmt"
	"net"
	"net/url"
	"strings"
	"unicode"
	"unicode/utf8"
)

// HTTPError is a non-2xx S3 reply with the parsed <Error><Code>/<Message> body.
// Error() keeps the "HTTP nnn" text older callers match on.
type HTTPError struct {
	Status  int
	Method  string
	Key     string
	Code    string
	Message string
}

func (e *HTTPError) Error() string {
	s := fmt.Sprintf("s3 %s %s: HTTP %d", e.Method, e.Key, e.Status)
	switch {
	case e.Code != "" && e.Message != "":
		s += " " + e.Code + ": " + e.Message
	case e.Code != "":
		s += " " + e.Code
	case e.Message != "":
		s += " " + e.Message
	}
	return s
}

// IsWrite reports a PUT/DELETE/POST request.
func (e *HTTPError) IsWrite() bool {
	return e.Method == "PUT" || e.Method == "DELETE" || e.Method == "POST"
}

// IsNotFound is a missing object (404 that is not a missing or invalid bucket).
func (e *HTTPError) IsNotFound() bool {
	return e.Status == 404 && e.Code != "NoSuchBucket" && e.Code != "InvalidBucketName"
}

type errorBody struct {
	XMLName xml.Name `xml:"Error"`
	Code    string   `xml:"Code"`
	Message string   `xml:"Message"`
}

// ParseErrorBody extracts Code/Message from an S3 XML error body. Empty when absent.
// encoding/xml never resolves external entities, so hostile bodies can't reach files.
func ParseErrorBody(body []byte) (code, message string) {
	body = bytes.TrimSpace(body)
	if len(body) == 0 || body[0] != '<' {
		return "", ""
	}
	var eb errorBody
	if err := xml.Unmarshal(body, &eb); err != nil {
		return "", ""
	}
	return strings.TrimSpace(eb.Code), strings.TrimSpace(eb.Message)
}

func newHTTPError(status int, method, key string, body []byte) *HTTPError {
	code, msg := ParseErrorBody(body)
	if code == "" && msg == "" {
		msg = strings.TrimSpace(string(body))
		if len(msg) > 200 {
			msg = msg[:200] + "…"
		}
		if strings.HasPrefix(msg, "<") {
			msg = "" // HTML or other markup: not useful on one line
		}
	}
	return &HTTPError{Status: status, Method: method, Key: key, Code: code, Message: msg}
}

// Explain turns any error into a plain-language sentence (same wording as the
// macOS and Windows apps). Errors that are not about S3 keep their own message.
func Explain(err error, bucket string) string {
	if err == nil {
		return ""
	}
	var he *HTTPError
	if errors.As(err, &he) {
		return explainHTTP(he, bucket)
	}
	if t := explainTransport(err); t != "" {
		return t
	}
	return err.Error()
}

func explainHTTP(d *HTTPError, bucket string) string {
	name := "this bucket"
	if bucket != "" {
		name = "\u201c" + bucket + "\u201d"
	}
	what := strings.TrimSpace(d.Method + " " + d.Key)
	ref := " (S3 "
	if d.Code != "" {
		ref += d.Code
	} else {
		ref += fmt.Sprintf("HTTP %d", d.Status)
	}
	if what != "" {
		ref += " on " + what
	}
	ref += ")"
	code := d.Code
	if code == "" && d.Status == 403 {
		code = "AccessDenied"
	}
	arnBucket := bucket
	if arnBucket == "" {
		arnBucket = "BUCKET"
	}
	switch code {
	case "AccessDenied":
		if d.Method == "DELETE" {
			return "This access key can write to bucket " + name + " but isn't allowed to delete from it" + ref + ". " +
				"A vault needs s3:DeleteObject as well as s3:PutObject (renames and moves delete the old copy). " +
				"On MinIO (TrueNAS), give the key the readwrite policy."
		}
		if d.IsWrite() {
			return "This access key can read bucket " + name + " but isn't allowed to write to it" + ref + ". " +
				"Creating and using a vault needs s3:PutObject and s3:DeleteObject on the bucket. " +
				"On MinIO (TrueNAS), give the key the readwrite policy, or a policy that allows those actions on arn:aws:s3:::" + arnBucket + "/*."
		}
		return "This access key isn't allowed to read bucket " + name + ref + ". " +
			"It needs s3:ListBucket and s3:GetObject (and s3:PutObject / s3:DeleteObject to write). " +
			"On MinIO (TrueNAS), give the key the readwrite policy. If the key should have access, re-check the secret key."
	case "SignatureDoesNotMatch":
		return "The secret key doesn't match this access key ID" + ref + ". Paste the secret key again (watch for spaces at either end) and check the region."
	case "InvalidAccessKeyId":
		return "The server doesn't recognize this access key ID" + ref + ". Check it for typos, make sure it still exists and is enabled, and that the endpoint points at the right server."
	case "NoSuchBucket":
		return "Bucket " + name + " doesn't exist on this server" + ref + ". Bucket names are case-sensitive; check the name or create the bucket first."
	case "RequestTimeTooSkewed":
		return "The server rejected the request because this computer's clock and the server's clock differ too much" + ref + ". Fix the date and time on either side."
	case "InvalidBucketName":
		return upperFirst(name) + " isn't a valid bucket name" + ref + "."
	}
	summary := strings.TrimRight(strings.Trim(d.Code+": "+d.Message, ": "), ".")
	s := fmt.Sprintf("The S3 server returned HTTP %d", d.Status)
	if what != "" {
		s += " for " + what
	}
	if summary != "" {
		s += ": " + summary
	}
	return s + "."
}

func explainTransport(err error) string {
	msg := err.Error()
	var dnsErr *net.DNSError
	var urlErr *url.Error
	switch {
	case errors.As(err, &dnsErr):
		return "Can't find the S3 server " + dnsErr.Name + " (DNS lookup failed). Check the endpoint address and your network or VPN."
	case strings.Contains(msg, "x509:") || strings.Contains(msg, "certificate"):
		return "The S3 server's HTTPS certificate isn't trusted (" + lastPart(msg) + "). Use the server's real hostname, or install its certificate authority."
	case strings.Contains(msg, "connection refused"):
		return "The S3 server refused the connection. Check the endpoint port and that the S3 service is running."
	case strings.Contains(msg, "i/o timeout") || strings.Contains(msg, "deadline exceeded") || strings.Contains(msg, "Client.Timeout"):
		return "The S3 server didn't answer in time. Check the endpoint, your network or VPN, and the proxy setting."
	case errors.As(err, &urlErr) && urlErr.Err != nil:
		return "Can't reach the S3 server: " + lastPart(msg) + "."
	}
	return ""
}

// IsTransient reports network failures worth retrying (not auth or bucket errors).
func IsTransient(err error) bool {
	if err == nil {
		return false
	}
	var he *HTTPError
	if errors.As(err, &he) {
		return he.Status >= 500 || he.Status == 429
	}
	var ne net.Error
	if errors.As(err, &ne) {
		return true
	}
	msg := err.Error()
	return strings.Contains(msg, "connection refused") || strings.Contains(msg, "no such host") ||
		strings.Contains(msg, "network is unreachable") || strings.Contains(msg, "i/o timeout") ||
		strings.Contains(msg, "connection reset")
}

func lastPart(msg string) string {
	if i := strings.LastIndex(msg, ": "); i >= 0 && i+2 < len(msg) {
		return msg[i+2:]
	}
	return msg
}

func upperFirst(s string) string {
	r, n := utf8.DecodeRuneInString(s)
	if r == utf8.RuneError {
		return s
	}
	return string(unicode.ToUpper(r)) + s[n:]
}
