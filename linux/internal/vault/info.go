package vault

import (
	"errors"
	"log"
	"os"
	"strconv"
	"strings"
	"sync"
	"time"
)

// Exported errors so callers (FUSE, CLI) can map them to errno / messages.
var (
	ErrNotFound = errNotFound
	ErrExists   = errors.New("vault: already exists")
	ErrNotEmpty = errors.New("vault: directory not empty")
	ErrIsDir    = errors.New("vault: is a directory")
	ErrNotDir   = errors.New("vault: not a directory")
	ErrInvalid  = errors.New("vault: invalid operation")
)

// ObjectInfo is a listed ciphertext object with its size and modification time.
type ObjectInfo struct {
	Key     string
	Size    int64 // -1 when unknown
	ModTime time.Time
	ETag    string // unquoted; "" when unknown
}

// infoLister is implemented by stores that report sizes in listings
// (S3 ListObjectsV2, local directories) so stat never downloads content.
type infoLister interface {
	ListImmediateInfo(prefix string) (objects []ObjectInfo, prefixes []string, err error)
}

// statter is implemented by stores that can stat one object (S3 HEAD, os.Stat).
type statter interface {
	Stat(key string) (ObjectInfo, error)
}

func listInfo(st objectStore, prefix string) ([]ObjectInfo, []string, error) {
	if il, ok := st.(infoLister); ok {
		return il.ListImmediateInfo(prefix)
	}
	keys, prefixes, err := st.ListImmediate(prefix)
	if err != nil {
		return nil, nil, err
	}
	out := make([]ObjectInfo, len(keys))
	for i, k := range keys {
		out[i] = ObjectInfo{Key: k, Size: -1}
	}
	return out, prefixes, nil
}

func (s *Session) statKey(key string) (ObjectInfo, bool) {
	if st, ok := s.store.(statter); ok {
		info, err := st.Stat(key)
		if err != nil {
			return ObjectInfo{}, false
		}
		return info, true
	}
	if s.store.Exists(key) {
		return ObjectInfo{Key: key, Size: -1}, true
	}
	return ObjectInfo{}, false
}

// CleartextSize is the plaintext length of a format-8 SIV_GCM file of
// ciphertextSize bytes (68-byte header, then 32 KiB chunks + 28 bytes each).
// Returns -1 when ciphertextSize is unknown (negative).
func CleartextSize(ciphertextSize int64) int64 {
	if ciphertextSize < 0 {
		return -1
	}
	if ciphertextSize <= headerSize {
		return 0
	}
	body := ciphertextSize - headerSize
	full := body / maxChunkCipherSize
	rem := body % maxChunkCipherSize
	clear := full * chunkClearSize
	if rem > chunkOverhead {
		clear += rem - chunkOverhead
	}
	return clear
}

// Listing cache: FUSE lookups and stats hit the same folder many times a second.
// Entries live for ListCacheTTL and are dropped on every write through this session.
type dirCacheEntry struct {
	nodes  []node
	at     time.Time
	prefix string // ciphertext prefix of the folder; writes under it invalidate the entry
}

type listCache struct {
	mu   sync.Mutex
	dirs map[string]dirCacheEntry
}

// DefaultListCacheTTL is how long a folder listing is reused (other devices'
// changes show up after at most this long).
const DefaultListCacheTTL = 2 * time.Second

func (s *Session) cachedDir(dirID string) ([]node, bool) {
	if s.ListCacheTTL <= 0 {
		return nil, false
	}
	s.cache.mu.Lock()
	defer s.cache.mu.Unlock()
	e, ok := s.cache.dirs[dirID]
	if !ok || time.Since(e.at) > s.ListCacheTTL {
		return nil, false
	}
	return append([]node(nil), e.nodes...), true
}

func (s *Session) rememberDir(dirID string, nodes []node) {
	if s.ListCacheTTL <= 0 {
		return
	}
	s.cache.mu.Lock()
	defer s.cache.mu.Unlock()
	if s.cache.dirs == nil {
		s.cache.dirs = map[string]dirCacheEntry{}
	}
	prefix, _ := s.cryptor.dirPrefix(dirID)
	if prefix != "" && !strings.HasSuffix(prefix, "/") {
		prefix += "/"
	}
	s.cache.dirs[dirID] = dirCacheEntry{nodes: append([]node(nil), nodes...), at: time.Now(), prefix: prefix}
}

// InvalidateCache drops every cached folder listing.
func (s *Session) InvalidateCache() {
	s.cache.mu.Lock()
	s.cache.dirs = nil
	s.cache.mu.Unlock()
}

// invalidateKey drops cached listings of folders that contain key.
func (s *Session) invalidateKey(key string) {
	s.cache.mu.Lock()
	defer s.cache.mu.Unlock()
	for id, e := range s.cache.dirs {
		if e.prefix == "" || strings.HasPrefix(key, e.prefix) {
			delete(s.cache.dirs, id)
		}
	}
}

func (s *Session) put(key string, data []byte) error {
	defer s.invalidateKey(key)
	return s.store.Put(key, data)
}

func (s *Session) del(key string) error {
	defer s.invalidateKey(key)
	return s.store.Delete(key)
}

// Stat describes one cleartext path without downloading it.
func (s *Session) Stat(cleartextPath string) (Entry, error) {
	p := normalizePath(cleartextPath)
	if p == "/" {
		return Entry{Name: "/", IsDir: true, Size: -1}, nil
	}
	n, err := s.resolve(p)
	if err != nil {
		return Entry{}, err
	}
	return n.entry(p), nil
}

func (n node) entry(p string) Entry {
	e := Entry{Name: p, IsDir: n.kind == nodeDir, Size: -1, ModTime: n.modTime, ETag: n.etag}
	if n.kind == nodeFile {
		e.Size = CleartextSize(n.size)
	}
	return e
}

// ListImmediateInfo / Stat for the local directory store.
func (s *localStore) ListImmediateInfo(prefix string) ([]ObjectInfo, []string, error) {
	if prefix != "" && !strings.HasSuffix(prefix, "/") {
		prefix += "/"
	}
	dir, err := s.resolve(prefix)
	if err != nil {
		return nil, nil, err
	}
	entries, err := os.ReadDir(dir)
	if err != nil {
		if os.IsNotExist(err) {
			return nil, nil, nil
		}
		return nil, nil, err
	}
	var objects []ObjectInfo
	var prefixes []string
	for _, e := range entries {
		name := e.Name()
		if e.IsDir() {
			prefixes = append(prefixes, prefix+name+"/")
			continue
		}
		if strings.HasSuffix(name, ".tmp") {
			continue
		}
		info := ObjectInfo{Key: prefix + name, Size: -1}
		if fi, err := e.Info(); err == nil {
			info.Size = fi.Size()
			info.ModTime = fi.ModTime()
			info.ETag = localETag(fi)
		}
		objects = append(objects, info)
	}
	return objects, prefixes, nil
}

func (s *localStore) Stat(key string) (ObjectInfo, error) {
	path, err := s.resolve(key)
	if err != nil {
		return ObjectInfo{}, err
	}
	fi, err := os.Stat(path)
	if err != nil {
		if os.IsNotExist(err) {
			return ObjectInfo{}, errNotFound
		}
		return ObjectInfo{}, err
	}
	if fi.IsDir() {
		return ObjectInfo{}, errNotFound
	}
	return ObjectInfo{Key: key, Size: fi.Size(), ModTime: fi.ModTime(), ETag: localETag(fi)}, nil
}

// Logf reports vault oddities worth a log line (duplicate encrypted names).
var Logf = defaultLogf

var defaultLogf = log.Printf

// Encrypted names are base64url. CryptoMako writes them padded with "=", but
// Windows CryptoMako before 1.2.7 wrote them without padding. Readers accept
// both (DecryptFileName re-pads); writers keep padding.

// twinKey is the other spelling (padded <-> unpadded) of a stored "<name>.c9r"
// object key, or "" when both spellings are the same.
func twinKey(key string) string {
	if !strings.HasSuffix(key, ".c9r") {
		return ""
	}
	dir, file := "", key
	if i := strings.LastIndexByte(key, '/'); i >= 0 {
		dir, file = key[:i+1], key[i+1:]
	}
	bare := strings.TrimSuffix(file, ".c9r")
	other := padBase64(bare)
	if strings.HasSuffix(bare, "=") {
		other = strings.TrimRight(bare, "=")
	}
	if other == bare {
		return ""
	}
	return dir + other + ".c9r"
}

// dedupeTwins keeps one node when two entries of the same kind decrypt to the
// same name (padded and unpadded spellings): the most recently modified one (the
// first listed on a tie). The others are kept as its shadows, so a delete or a
// rename removes every spelling.
func dedupeTwins(nodes []node) []node {
	index := make(map[string]int, len(nodes))
	out := nodes[:0:0]
	for _, n := range nodes {
		k := strconv.Itoa(int(n.kind)) + "/" + n.clearName
		i, seen := index[k]
		if !seen {
			index[k] = len(out)
			out = append(out, n)
			continue
		}
		keep, drop := out[i], n
		if n.modTime.After(out[i].modTime) {
			keep, drop = n, out[i]
		}
		sh := append(append([]node(nil), keep.shadows...), drop.shadows...)
		drop.shadows = nil
		keep.shadows = append(sh, drop)
		out[i] = keep
		Logf("cryptomako: two encrypted names for %q (padded and unpadded); showing %s, hiding %s", n.clearName, keep.ciphertextKey, drop.ciphertextKey)
	}
	return out
}
