package vault

import (
	"context"
	"errors"
	"strings"
	"sync/atomic"

	"github.com/guillebot/cryptomako/linux/internal/s3"
)

// s3Store adapts the SigV4 HTTPS client to objectStore.
// Keys passed to Get/ListImmediate are vault-relative (no bucket prefix).
type s3Store struct {
	client *s3.Client
	prefix string // e.g. "vault/" — slash-normalized or empty
	ctx    context.Context
	// noConditional: the provider rejected If-Match / If-None-Match once.
	noConditional atomic.Bool
}

func newS3StoreFrom(client *s3.Client, prefix string) *s3Store {
	prefix = strings.TrimSpace(prefix)
	if prefix != "" && !strings.HasSuffix(prefix, "/") {
		prefix += "/"
	}
	return &s3Store{
		client: client,
		prefix: prefix,
		ctx:    context.Background(),
	}
}

func (s *s3Store) fullKey(rel string) string {
	rel = strings.TrimPrefix(rel, "/")
	return s.prefix + rel
}

func (s *s3Store) strip(key string) string {
	if s.prefix != "" && strings.HasPrefix(key, s.prefix) {
		return strings.TrimPrefix(key, s.prefix)
	}
	return key
}

func (s *s3Store) Get(key string) ([]byte, error) {
	data, err := s.client.GetObject(s.ctx, s.fullKey(key))
	if err != nil {
		if isNotFound(err) {
			return nil, errNotFound
		}
		return nil, err
	}
	return data, nil
}

func (s *s3Store) Exists(key string) bool {
	ok, err := s.client.HeadObject(s.ctx, s.fullKey(key))
	return err == nil && ok
}

func (s *s3Store) ListImmediate(prefix string) (objects []string, prefixes []string, err error) {
	if prefix != "" && !strings.HasSuffix(prefix, "/") {
		prefix += "/"
	}
	full := s.fullKey(prefix)
	var token string
	for {
		page, err := s.client.ListObjectsV2(s.ctx, full, "/", token)
		if err != nil {
			return nil, nil, err
		}
		for _, o := range page.Objects {
			rel := s.strip(o.Key)
			if rel == "" || strings.HasSuffix(rel, "/") {
				continue
			}
			// Only immediate children (no extra slash after prefix).
			rest := strings.TrimPrefix(rel, prefix)
			if rest == "" || strings.Contains(rest, "/") {
				continue
			}
			objects = append(objects, rel)
		}
		for _, p := range page.CommonPrefixes {
			rel := s.strip(p)
			if rel == "" {
				continue
			}
			if !strings.HasSuffix(rel, "/") {
				rel += "/"
			}
			prefixes = append(prefixes, rel)
		}
		if !page.IsTruncated || page.NextContinuationToken == "" {
			break
		}
		token = page.NextContinuationToken
	}
	return objects, prefixes, nil
}

// ListImmediateInfo is ListImmediate with sizes and modification times.
func (s *s3Store) ListImmediateInfo(prefix string) ([]ObjectInfo, []string, error) {
	if prefix != "" && !strings.HasSuffix(prefix, "/") {
		prefix += "/"
	}
	full := s.fullKey(prefix)
	var objects []ObjectInfo
	var prefixes []string
	var token string
	for {
		page, err := s.client.ListObjectsV2(s.ctx, full, "/", token)
		if err != nil {
			return nil, nil, err
		}
		for _, o := range page.Objects {
			rel := s.strip(o.Key)
			if rel == "" || strings.HasSuffix(rel, "/") {
				continue
			}
			rest := strings.TrimPrefix(rel, prefix)
			if rest == "" || strings.Contains(rest, "/") {
				continue
			}
			objects = append(objects, ObjectInfo{Key: rel, Size: o.Size, ModTime: o.LastModified, ETag: strings.Trim(o.ETag, "\"")})
		}
		for _, p := range page.CommonPrefixes {
			rel := s.strip(p)
			if rel == "" {
				continue
			}
			if !strings.HasSuffix(rel, "/") {
				rel += "/"
			}
			prefixes = append(prefixes, rel)
		}
		if !page.IsTruncated || page.NextContinuationToken == "" {
			break
		}
		token = page.NextContinuationToken
	}
	return objects, prefixes, nil
}

// Stat is a HEAD request (size and Last-Modified, no download).
func (s *s3Store) Stat(key string) (ObjectInfo, error) {
	meta, ok, err := s.client.HeadObjectInfo(s.ctx, s.fullKey(key))
	if err != nil {
		return ObjectInfo{}, err
	}
	if !ok {
		return ObjectInfo{}, errNotFound
	}
	return ObjectInfo{Key: key, Size: meta.Size, ModTime: meta.LastModified, ETag: meta.ETag}, nil
}

func isNotFound(err error) bool {
	if err == nil {
		return false
	}
	var he *s3.HTTPError
	if errors.As(err, &he) {
		return he.IsNotFound()
	}
	msg := err.Error()
	return strings.Contains(msg, "HTTP 404") || strings.Contains(msg, "NoSuchKey")
}

func (s *s3Store) Put(key string, data []byte) error {
	// Fail-closed: Client.PutObject only succeeds on HTTP 2xx.
	return s.client.PutObject(s.ctx, s.fullKey(key), data)
}

func (s *s3Store) Delete(key string) error {
	// Fail-closed: Client.DeleteObject only succeeds on HTTP 2xx.
	return s.client.DeleteObject(s.ctx, s.fullKey(key))
}

func (s *s3Store) WipeSecrets() {
	if s == nil || s.client == nil {
		return
	}
	s.client.WipeCredentials()
}
