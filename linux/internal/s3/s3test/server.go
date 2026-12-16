// Package s3test is an in-memory, path-style S3 server for tests (httptest over TLS).
// It is never linked into the cryptomako binary: only _test.go files import it.
package s3test

import (
	"crypto/md5"
	"encoding/hex"
	"encoding/xml"
	"io"
	"net/http"
	"net/http/httptest"
	"net/url"
	"sort"
	"strconv"
	"strings"
	"sync"
	"time"
)

// Server is a fake S3 endpoint holding one bucket in memory.
type Server struct {
	*httptest.Server
	Bucket string

	mu      sync.Mutex
	objects map[string][]byte
	mtimes  map[string]time.Time
	// NoConditional makes PUT ignore If-Match / If-None-Match (providers
	// without conditional writes).
	NoConditional bool
	// RejectConditional answers 501 NotImplemented to a conditional PUT.
	RejectConditional bool
	// NoCopy answers 501 to x-amz-copy-source (forces the get+put fallback).
	NoCopy   bool
	PageSize int // ListObjectsV2 page size (default 1000)
	fail     func(r *http.Request) (int, string)
	requests map[string]int
	lastAuth string
}

// SetFail installs a hook that may answer a request instead of the fake
// (status, body); returning status 0 lets the request through. nil clears it.
func (s *Server) SetFail(f func(r *http.Request) (int, string)) {
	s.mu.Lock()
	s.fail = f
	s.mu.Unlock()
}

// Requests returns how many requests with method the server has seen.
func (s *Server) Requests(method string) int {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.requests[method]
}

// LastAuth returns the last Authorization header seen.
func (s *Server) LastAuth() string {
	s.mu.Lock()
	defer s.mu.Unlock()
	return s.lastAuth
}

// New starts a TLS server for bucket. Close it with Server.Close.
func New(bucket string) *Server {
	s := &Server{Bucket: bucket, objects: map[string][]byte{}, mtimes: map[string]time.Time{}, requests: map[string]int{}}
	s.Server = httptest.NewTLSServer(http.HandlerFunc(s.handle))
	return s
}

// Keys returns every stored key, sorted.
func (s *Server) Keys() []string {
	s.mu.Lock()
	defer s.mu.Unlock()
	out := make([]string, 0, len(s.objects))
	for k := range s.objects {
		out = append(out, k)
	}
	sort.Strings(out)
	return out
}

// Object returns a stored object.
func (s *Server) Object(key string) ([]byte, bool) {
	s.mu.Lock()
	defer s.mu.Unlock()
	b, ok := s.objects[key]
	return append([]byte(nil), b...), ok
}

// SetObject stores an object directly.
func (s *Server) SetObject(key string, data []byte) {
	s.mu.Lock()
	s.objects[key] = append([]byte(nil), data...)
	s.mtimes[key] = time.Now().UTC()
	s.mu.Unlock()
}

func etag(b []byte) string {
	sum := md5.Sum(b)
	return "\"" + hex.EncodeToString(sum[:]) + "\""
}

func writeErr(w http.ResponseWriter, status int, code, msg string) {
	w.Header().Set("Content-Type", "application/xml")
	w.WriteHeader(status)
	_, _ = io.WriteString(w, "<?xml version=\"1.0\" encoding=\"UTF-8\"?><Error><Code>"+code+"</Code><Message>"+msg+"</Message></Error>")
}

func (s *Server) handle(w http.ResponseWriter, r *http.Request) {
	s.mu.Lock()
	s.requests[r.Method]++
	s.lastAuth = r.Header.Get("Authorization")
	auth := s.lastAuth
	fail := s.fail
	s.mu.Unlock()
	if fail != nil {
		if status, body := fail(r); status != 0 {
			w.WriteHeader(status)
			_, _ = io.WriteString(w, body)
			return
		}
	}
	if !strings.HasPrefix(auth, "AWS4-HMAC-SHA256 ") {
		writeErr(w, http.StatusForbidden, "AccessDenied", "missing SigV4 authorization")
		return
	}
	path := strings.TrimPrefix(r.URL.Path, "/")
	bucket, key, _ := strings.Cut(path, "/")
	if bucket != s.Bucket {
		writeErr(w, http.StatusNotFound, "NoSuchBucket", "The specified bucket does not exist")
		return
	}
	if key == "" && r.Method == http.MethodGet && r.URL.Query().Get("list-type") == "2" {
		s.list(w, r)
		return
	}
	s.mu.Lock()
	defer s.mu.Unlock()
	switch r.Method {
	case http.MethodGet, http.MethodHead:
		b, ok := s.objects[key]
		if !ok {
			if r.Method == http.MethodHead {
				w.WriteHeader(http.StatusNotFound)
				return
			}
			writeErr(w, http.StatusNotFound, "NoSuchKey", "The specified key does not exist.")
			return
		}
		w.Header().Set("ETag", etag(b))
		w.Header().Set("Content-Length", strconv.Itoa(len(b)))
		w.Header().Set("Last-Modified", s.mtimes[key].Format(http.TimeFormat))
		w.WriteHeader(http.StatusOK)
		if r.Method == http.MethodGet {
			_, _ = w.Write(b)
		}
	case http.MethodPut:
		b, err := io.ReadAll(r.Body)
		if err != nil {
			writeErr(w, http.StatusBadRequest, "IncompleteBody", err.Error())
			return
		}
		if want := r.Header.Get("X-Amz-Content-Sha256"); want == "" {
			writeErr(w, http.StatusBadRequest, "InvalidRequest", "missing x-amz-content-sha256")
			return
		}
		if src := r.Header.Get("X-Amz-Copy-Source"); src != "" {
			if s.NoCopy {
				writeErr(w, http.StatusNotImplemented, "NotImplemented", "copy")
				return
			}
			if !strings.Contains(auth, "x-amz-copy-source") {
				writeErr(w, http.StatusForbidden, "AccessDenied", "x-amz-copy-source not signed")
				return
			}
			raw, err := url.PathUnescape(strings.TrimPrefix(src, "/"+s.Bucket+"/"))
			if err != nil {
				writeErr(w, http.StatusBadRequest, "InvalidArgument", "copy source")
				return
			}
			cur, ok := s.objects[raw]
			if !ok {
				writeErr(w, http.StatusNotFound, "NoSuchKey", "The specified key does not exist.")
				return
			}
			s.objects[key] = append([]byte(nil), cur...)
			s.mtimes[key] = time.Now().UTC()
			w.WriteHeader(http.StatusOK)
			_, _ = io.WriteString(w, "<CopyObjectResult><ETag>"+etag(cur)+"</ETag></CopyObjectResult>")
			return
		}
		if s.RejectConditional && (r.Header.Get("If-Match") != "" || r.Header.Get("If-None-Match") != "") {
			writeErr(w, http.StatusNotImplemented, "NotImplemented", "A header you provided implies functionality that is not implemented")
			return
		}
		if !s.NoConditional {
			cur, exists := s.objects[key]
			if inm := r.Header.Get("If-None-Match"); inm == "*" && exists {
				writeErr(w, http.StatusPreconditionFailed, "PreconditionFailed", "At least one of the pre-conditions you specified did not hold")
				return
			}
			if im := r.Header.Get("If-Match"); im != "" && (!exists || strings.Trim(im, "\"") != strings.Trim(etag(cur), "\"")) {
				writeErr(w, http.StatusPreconditionFailed, "PreconditionFailed", "At least one of the pre-conditions you specified did not hold")
				return
			}
		}
		s.objects[key] = b
		s.mtimes[key] = time.Now().UTC()
		w.Header().Set("ETag", etag(b))
		w.WriteHeader(http.StatusOK)
	case http.MethodDelete:
		delete(s.objects, key)
		delete(s.mtimes, key)
		w.WriteHeader(http.StatusNoContent)
	default:
		writeErr(w, http.StatusMethodNotAllowed, "MethodNotAllowed", r.Method)
	}
}

type listResult struct {
	XMLName               xml.Name `xml:"ListBucketResult"`
	IsTruncated           bool     `xml:"IsTruncated"`
	NextContinuationToken string   `xml:"NextContinuationToken,omitempty"`
	Contents              []struct {
		Key          string `xml:"Key"`
		LastModified string `xml:"LastModified"`
		Size         int64  `xml:"Size"`
		ETag         string `xml:"ETag"`
	} `xml:"Contents"`
	CommonPrefixes []struct {
		Prefix string `xml:"Prefix"`
	} `xml:"CommonPrefixes"`
}

func (s *Server) list(w http.ResponseWriter, r *http.Request) {
	q := r.URL.Query()
	prefix, delim := q.Get("prefix"), q.Get("delimiter")
	start := 0
	if tok := q.Get("continuation-token"); tok != "" {
		start, _ = strconv.Atoi(tok)
	}
	page := s.PageSize
	if page <= 0 {
		page = 1000
	}
	s.mu.Lock()
	type entry struct {
		key, prefix string
		size        int64
		etag        string
		mtime       time.Time
	}
	seen := map[string]bool{}
	var entries []entry
	keys := make([]string, 0, len(s.objects))
	for k := range s.objects {
		keys = append(keys, k)
	}
	sort.Strings(keys)
	for _, k := range keys {
		if !strings.HasPrefix(k, prefix) {
			continue
		}
		rest := k[len(prefix):]
		if delim != "" {
			if i := strings.Index(rest, delim); i >= 0 {
				p := prefix + rest[:i+len(delim)]
				if !seen[p] {
					seen[p] = true
					entries = append(entries, entry{prefix: p})
				}
				continue
			}
		}
		entries = append(entries, entry{key: k, size: int64(len(s.objects[k])), etag: etag(s.objects[k]), mtime: s.mtimes[k]})
	}
	s.mu.Unlock()
	var res listResult
	end := start + page
	if end < len(entries) {
		res.IsTruncated = true
		res.NextContinuationToken = strconv.Itoa(end)
	} else {
		end = len(entries)
	}
	if start > len(entries) {
		start = len(entries)
	}
	for _, e := range entries[start:end] {
		if e.prefix != "" {
			res.CommonPrefixes = append(res.CommonPrefixes, struct {
				Prefix string `xml:"Prefix"`
			}{e.prefix})
			continue
		}
		res.Contents = append(res.Contents, struct {
			Key          string `xml:"Key"`
			LastModified string `xml:"LastModified"`
			Size         int64  `xml:"Size"`
			ETag         string `xml:"ETag"`
		}{e.key, e.mtime.Format(time.RFC3339Nano), e.size, e.etag})
	}
	w.Header().Set("Content-Type", "application/xml")
	_ = xml.NewEncoder(w).Encode(res)
}
