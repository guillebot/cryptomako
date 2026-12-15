// Package s3 is a minimal SigV4 HTTPS client for S3-compatible APIs.
//
// No AWS SDK: requests are signed in-process and sent with net/http.
// Product lock: HTTPS only; remote put/delete fail closed on non-2xx.
//
// Every request has a stall timeout (no bytes moving for RetryPolicy.Stall)
// and is retried with exponential backoff on network errors, timeouts, HTTP 5xx
// and 429. Other 4xx answers are never retried.
package s3

import (
	"bytes"
	"context"
	"errors"
	"fmt"
	"io"
	"math/rand/v2"
	"net/http"
	"net/url"
	"strconv"
	"strings"
	"sync"
	"time"
)

// Settings for an S3-compatible endpoint (path-style by default).
type Settings struct {
	Endpoint  string // e.g. https://minio.example:9000
	Region    string
	Bucket    string
	AccessKey string
	SecretKey string
	PathStyle bool // true for MinIO / custom endpoints (CryptoMako default)
}

// RetryPolicy controls timeouts and retries for every request.
type RetryPolicy struct {
	// Attempts is the total number of tries (1 = no retry).
	Attempts int
	// BaseDelay is the first backoff; each retry doubles it (plus up to 25% jitter).
	BaseDelay time.Duration
	// Stall aborts an attempt when no response or body bytes move for this long.
	Stall time.Duration
}

// DefaultRetryPolicy: 3 tries, 0.5 s then 1 s backoff, 30 s stall timeout.
var DefaultRetryPolicy = RetryPolicy{Attempts: 3, BaseDelay: 500 * time.Millisecond, Stall: 30 * time.Second}

// Client talks to S3 over HTTPS with hand-rolled SigV4.
type Client struct {
	settings Settings
	http     *http.Client
	policy   RetryPolicy
}

// New builds a path-style HTTPS client. Endpoint must be https://.
func New(settings Settings) (*Client, error) {
	if settings.Endpoint == "" {
		return nil, fmt.Errorf("s3: empty endpoint")
	}
	if !strings.HasPrefix(strings.ToLower(settings.Endpoint), "https://") {
		return nil, fmt.Errorf("s3: HTTPS required (got %q)", settings.Endpoint)
	}
	if u, err := url.Parse(settings.Endpoint); err == nil && u.User != nil {
		return nil, fmt.Errorf("s3: endpoint must not include userinfo")
	}
	if settings.Bucket == "" {
		return nil, fmt.Errorf("s3: empty bucket")
	}
	settings.PathStyle = true
	return &Client{
		settings: settings,
		policy:   DefaultRetryPolicy,
		http: &http.Client{
			Timeout: 10 * time.Minute,
			CheckRedirect: func(req *http.Request, via []*http.Request) error {
				return http.ErrUseLastResponse
			},
		},
	}, nil
}

// SetRetryPolicy replaces the timeout/retry policy (zero fields keep defaults).
func (c *Client) SetRetryPolicy(p RetryPolicy) {
	if p.Attempts <= 0 {
		p.Attempts = DefaultRetryPolicy.Attempts
	}
	if p.BaseDelay <= 0 {
		p.BaseDelay = DefaultRetryPolicy.BaseDelay
	}
	if p.Stall <= 0 {
		p.Stall = DefaultRetryPolicy.Stall
	}
	c.policy = p
}

// Object is a listed S3 object.
type Object struct {
	Key          string
	Size         int64
	ETag         string
	LastModified time.Time
}

// ObjectMeta is what HEAD reports about one object.
type ObjectMeta struct {
	Size         int64
	ETag         string
	LastModified time.Time
}

// ListResult is a ListObjectsV2 page.
type ListResult struct {
	Objects               []Object
	CommonPrefixes        []string
	IsTruncated           bool
	NextContinuationToken string
}

// ErrStalled is wrapped in errors from requests that stopped making progress.
var ErrStalled = errors.New("s3: server stopped responding")

// GetObject downloads an object body.
func (c *Client) GetObject(ctx context.Context, key string) ([]byte, error) {
	resp, body, err := c.do(ctx, http.MethodGet, key, nil, nil)
	if err != nil {
		return nil, fmt.Errorf("s3 get %s: %w", key, err)
	}
	if err := checkStatus(resp, key, body); err != nil {
		return nil, err
	}
	return body, nil
}

// HeadObject reports whether an object exists (HTTP 200). 404 → false, nil.
func (c *Client) HeadObject(ctx context.Context, key string) (bool, error) {
	_, ok, err := c.HeadObjectInfo(ctx, key)
	return ok, err
}

// HeadObjectInfo returns size, ETag and Last-Modified. 404 → found=false, nil error.
func (c *Client) HeadObjectInfo(ctx context.Context, key string) (ObjectMeta, bool, error) {
	resp, body, err := c.do(ctx, http.MethodHead, key, nil, nil)
	if err != nil {
		return ObjectMeta{}, false, fmt.Errorf("s3 head %s: %w", key, err)
	}
	if resp.StatusCode == http.StatusNotFound {
		return ObjectMeta{}, false, nil
	}
	if err := checkStatus(resp, key, body); err != nil {
		return ObjectMeta{}, false, err
	}
	meta := ObjectMeta{Size: -1, ETag: strings.Trim(resp.Header.Get("ETag"), "\"")}
	if n, err := strconv.ParseInt(resp.Header.Get("Content-Length"), 10, 64); err == nil {
		meta.Size = n
	}
	if t, err := http.ParseTime(resp.Header.Get("Last-Modified")); err == nil {
		meta.LastModified = t
	}
	return meta, true, nil
}

// PutObject uploads data. Fail-closed: only 2xx is success.
func (c *Client) PutObject(ctx context.Context, key string, data []byte) error {
	if data == nil {
		data = []byte{}
	}
	resp, body, err := c.do(ctx, http.MethodPut, key, nil, data)
	if err != nil {
		return fmt.Errorf("s3 put %s: %w", key, err)
	}
	return checkStatus(resp, key, body)
}

// DeleteObject removes an object. Fail-closed: only 2xx is success.
func (c *Client) DeleteObject(ctx context.Context, key string) error {
	resp, body, err := c.do(ctx, http.MethodDelete, key, nil, nil)
	if err != nil {
		return fmt.Errorf("s3 delete %s: %w", key, err)
	}
	return checkStatus(resp, key, body)
}

// ListObjectsV2 lists objects under prefix (optional delimiter).
func (c *Client) ListObjectsV2(ctx context.Context, prefix, delimiter, continuationToken string) (ListResult, error) {
	q := url.Values{}
	q.Set("list-type", "2")
	q.Set("max-keys", "1000")
	if prefix != "" {
		q.Set("prefix", prefix)
	}
	if delimiter != "" {
		q.Set("delimiter", delimiter)
	}
	if continuationToken != "" {
		q.Set("continuation-token", continuationToken)
	}
	resp, body, err := c.do(ctx, http.MethodGet, "", q, nil)
	if err != nil {
		return ListResult{}, fmt.Errorf("s3 list: %w", err)
	}
	if err := checkStatus(resp, prefix, body); err != nil {
		return ListResult{}, err
	}
	return ParseListObjectsV2(body)
}

// SetHTTPClient replaces the underlying HTTP client (tests / custom TLS).
func (c *Client) SetHTTPClient(h *http.Client) {
	if h != nil {
		c.http = h
	}
}

// WipeCredentials blanks SecretKey (and AccessKey) held on the client.
func (c *Client) WipeCredentials() {
	if c == nil {
		return
	}
	c.settings.SecretKey = ""
	c.settings.AccessKey = ""
}

func (c *Client) creds() Credentials {
	return Credentials{
		AccessKey: c.settings.AccessKey,
		SecretKey: c.settings.SecretKey,
		Region:    c.settings.Region,
	}
}

// do sends one request with stall timeout and retries. body nil = no payload.
// The returned response body has already been read into the byte slice.
func (c *Client) do(ctx context.Context, method, key string, query url.Values, body []byte) (*http.Response, []byte, error) {
	p := c.policy
	if p.Attempts <= 0 {
		p = DefaultRetryPolicy
	}
	hash := EmptyPayloadSHA256
	if body != nil {
		hash = PayloadSHA256(body)
	}
	var lastErr error
	for attempt := 0; attempt < p.Attempts; attempt++ {
		if attempt > 0 {
			delay := p.BaseDelay << (attempt - 1)
			delay += time.Duration(rand.Int64N(int64(delay)/4 + 1))
			select {
			case <-ctx.Done():
				return nil, nil, ctx.Err()
			case <-time.After(delay):
			}
		}
		resp, data, err := c.attempt(ctx, method, key, query, body, hash, p.Stall)
		if err != nil {
			if ctx.Err() != nil {
				return nil, nil, ctx.Err()
			}
			lastErr = err
			continue
		}
		if resp.StatusCode >= 500 || resp.StatusCode == http.StatusTooManyRequests {
			lastErr = checkStatus(resp, key, data)
			if attempt == p.Attempts-1 {
				return resp, data, nil
			}
			continue
		}
		return resp, data, nil
	}
	return nil, nil, fmt.Errorf("%w (gave up after %d tries)", lastErr, p.Attempts)
}

func (c *Client) attempt(ctx context.Context, method, key string, query url.Values, body []byte, hash string, stall time.Duration) (*http.Response, []byte, error) {
	actx, cancel := context.WithCancel(ctx)
	defer cancel()
	guard := newStallGuard(stall, cancel)
	defer guard.stop()

	var rdr io.Reader
	if body != nil {
		rdr = &progressReader{r: bytes.NewReader(body), g: guard}
	}
	req, err := c.newRequest(actx, method, key, query, rdr)
	if err != nil {
		return nil, nil, err
	}
	if body != nil {
		req.ContentLength = int64(len(body))
		req.Header.Set("Content-Length", strconv.Itoa(len(body)))
		req.GetBody = func() (io.ReadCloser, error) {
			return io.NopCloser(&progressReader{r: bytes.NewReader(body), g: guard}), nil
		}
	}
	if err := SignRequest(req, c.creds(), hash, time.Time{}); err != nil {
		return nil, nil, err
	}
	resp, err := c.http.Do(req)
	if err != nil {
		if guard.fired() {
			return nil, nil, fmt.Errorf("%w: no progress for %s", ErrStalled, stall)
		}
		return nil, nil, err
	}
	defer resp.Body.Close()
	guard.touch()
	data, err := io.ReadAll(&progressReader{r: resp.Body, g: guard})
	if err != nil {
		if guard.fired() {
			return nil, nil, fmt.Errorf("%w: no progress for %s", ErrStalled, stall)
		}
		return nil, nil, err
	}
	return resp, data, nil
}

// stallGuard cancels a request when touch() is not called for d.
type stallGuard struct {
	mu     sync.Mutex
	timer  *time.Timer
	d      time.Duration
	isDone bool
	hit    bool
}

func newStallGuard(d time.Duration, cancel context.CancelFunc) *stallGuard {
	g := &stallGuard{d: d}
	g.timer = time.AfterFunc(d, func() {
		g.mu.Lock()
		if !g.isDone {
			g.hit = true
		}
		g.mu.Unlock()
		cancel()
	})
	return g
}

func (g *stallGuard) touch() {
	g.mu.Lock()
	defer g.mu.Unlock()
	if !g.isDone && !g.hit {
		g.timer.Reset(g.d)
	}
}

func (g *stallGuard) fired() bool {
	g.mu.Lock()
	defer g.mu.Unlock()
	return g.hit
}

func (g *stallGuard) stop() {
	g.mu.Lock()
	g.isDone = true
	g.mu.Unlock()
	g.timer.Stop()
}

type progressReader struct {
	r io.Reader
	g *stallGuard
}

func (p *progressReader) Read(b []byte) (int, error) {
	n, err := p.r.Read(b)
	if n > 0 {
		p.g.touch()
	}
	return n, err
}

func (c *Client) newRequest(ctx context.Context, method, key string, query url.Values, body io.Reader) (*http.Request, error) {
	u, err := url.Parse(c.settings.Endpoint)
	if err != nil {
		return nil, err
	}
	// Path-style: https://endpoint/bucket/key — trailing slash kept for bucket-level list.
	path := "/" + c.settings.Bucket
	key = strings.TrimPrefix(key, "/")
	if key != "" {
		path += "/" + key
	} else if query != nil {
		path += "/"
	}
	u.Path = path
	u.RawPath = ""
	if query != nil {
		// Wire query must match SigV4 canonical form (slash → %2F).
		u.RawQuery = CanonicalQueryFromValues(query)
	}
	return http.NewRequestWithContext(ctx, method, u.String(), body)
}

func checkStatus(resp *http.Response, key string, body []byte) error {
	if resp.StatusCode >= 200 && resp.StatusCode < 300 {
		return nil
	}
	method := ""
	if resp.Request != nil {
		method = resp.Request.Method
	}
	return newHTTPError(resp.StatusCode, method, key, body)
}
