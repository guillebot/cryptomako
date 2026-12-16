package vault

import (
	"crypto/md5"
	"encoding/hex"
	"errors"
	"fmt"
	"os"
	"strconv"
	"strings"
	"sync"
	"time"

	"github.com/guillebot/cryptomako/linux/internal/s3"
)

// ErrConflict: the file changed on the server since it was read (ETag mismatch),
// or a new file's name was taken meanwhile. Nothing was written.
var ErrConflict = errors.New("vault: changed on the server (conflict)")

// PutCondition makes an upload conditional: IfMatch = only over that ETag,
// IfNoneMatch = only when nothing is stored under the key yet.
type PutCondition = s3.PutCondition

// conditionalPutter stores that can upload conditionally and report the new ETag.
type conditionalPutter interface {
	PutIf(key string, data []byte, cond PutCondition) (etag string, err error)
}

// copier stores that can copy an object without downloading it.
type copier interface {
	Copy(src, dst string) error
}

// etagGetter stores that return the ETag of what they downloaded.
type etagGetter interface {
	GetETag(key string) ([]byte, string, error)
}

// putIf uploads under a condition. Stores without conditional writes (or a
// provider that rejected them) get a HEAD check right before the upload.
func (s *Session) putIf(key string, data []byte, cond PutCondition) (string, error) {
	defer s.invalidateKey(key)
	if cp, ok := s.store.(conditionalPutter); ok {
		etag, err := cp.PutIf(key, data, cond)
		if errors.Is(err, s3.ErrPreconditionFailed) {
			return "", ErrConflict
		}
		return etag, err
	}
	if err := checkByHead(s.store, key, cond); err != nil {
		return "", err
	}
	if err := s.store.Put(key, data); err != nil {
		return "", err
	}
	if st, ok := s.store.(statter); ok {
		if info, err := st.Stat(key); err == nil {
			return info.ETag, nil
		}
	}
	return "", nil
}

// checkByHead is the fallback for providers without conditional PUT: compare the
// stored ETag right before uploading (a small race window remains).
func checkByHead(st objectStore, key string, cond PutCondition) error {
	if !cond.IfNoneMatch && cond.IfMatch == "" {
		return nil
	}
	var info ObjectInfo
	exists := false
	if sx, ok := st.(statter); ok {
		i, err := sx.Stat(key)
		switch {
		case err == nil:
			info, exists = i, true
		case errors.Is(err, errNotFound):
		default:
			return err
		}
	} else {
		exists = st.Exists(key)
	}
	if cond.IfNoneMatch {
		if exists {
			return ErrConflict
		}
		return nil
	}
	if !exists {
		return ErrConflict
	}
	if info.ETag != "" && normalizeETag(info.ETag) != normalizeETag(cond.IfMatch) {
		return ErrConflict
	}
	return nil
}

func normalizeETag(t string) string {
	return strings.Trim(strings.TrimPrefix(strings.TrimSpace(t), "W/"), "\"")
}

// copyKey copies ciphertext to a new key (server-side when the store can).
func (s *Session) copyKey(src, dst string) error {
	defer s.invalidateKey(dst)
	if c, ok := s.store.(copier); ok {
		if err := c.Copy(src, dst); err == nil {
			return nil
		}
	}
	data, err := s.store.Get(src)
	if err != nil {
		return err
	}
	return s.store.Put(dst, data)
}

// ---- s3Store ----

// PutIf sends If-Match / If-None-Match; when the provider rejects those headers
// it remembers that and falls back to a HEAD check before each upload.
func (s *s3Store) PutIf(key string, data []byte, cond PutCondition) (string, error) {
	conditional := cond.IfNoneMatch || cond.IfMatch != ""
	if conditional && !s.noConditional.Load() {
		etag, err := s.client.PutObjectIf(s.ctx, s.fullKey(key), data, cond)
		if !errors.Is(err, s3.ErrConditionalUnsupported) {
			return etag, err
		}
		s.noConditional.Store(true)
		Logf("cryptomako: the S3 provider rejected conditional uploads; checking ETags with HEAD before each upload instead")
	}
	if err := checkByHead(s, key, cond); err != nil {
		return "", err
	}
	return s.client.PutObjectIf(s.ctx, s.fullKey(key), data, PutCondition{})
}

func (s *s3Store) Copy(src, dst string) error {
	return s.client.CopyObject(s.ctx, s.fullKey(src), s.fullKey(dst))
}

func (s *s3Store) GetETag(key string) ([]byte, string, error) {
	data, etag, err := s.client.GetObjectETag(s.ctx, s.fullKey(key))
	if err != nil {
		if isNotFound(err) {
			return nil, "", errNotFound
		}
		return nil, "", err
	}
	return data, etag, nil
}

// ---- localStore (ETag = size + mtime) ----

var localPutMu sync.Mutex

func localETag(fi os.FileInfo) string {
	return "local-" + strconv.FormatInt(fi.Size(), 10) + "-" + strconv.FormatInt(fi.ModTime().UnixNano(), 10)
}

func (s *localStore) PutIf(key string, data []byte, cond PutCondition) (string, error) {
	localPutMu.Lock()
	defer localPutMu.Unlock()
	if err := checkByHead(s, key, cond); err != nil {
		return "", err
	}
	if err := s.Put(key, data); err != nil {
		return "", err
	}
	info, err := s.Stat(key)
	if err != nil {
		return "", err
	}
	return info.ETag, nil
}

func (s *localStore) Copy(src, dst string) error {
	data, err := s.Get(src)
	if err != nil {
		return err
	}
	return s.Put(dst, data)
}

func (s *localStore) GetETag(key string) ([]byte, string, error) {
	localPutMu.Lock()
	defer localPutMu.Unlock()
	info, err := s.Stat(key)
	if err != nil {
		return nil, "", err
	}
	data, err := s.Get(key)
	return data, info.ETag, err
}

// ---- memStore (ETag = MD5, like S3) ----

func memETag(b []byte) string {
	sum := md5.Sum(b)
	return hex.EncodeToString(sum[:])
}

func (m *memStore) Stat(key string) (ObjectInfo, error) {
	m.mu.Lock()
	defer m.mu.Unlock()
	b, ok := m.objects[key]
	if !ok {
		return ObjectInfo{}, errNotFound
	}
	return ObjectInfo{Key: key, Size: int64(len(b)), ETag: memETag(b)}, nil
}

func (m *memStore) PutIf(key string, data []byte, cond PutCondition) (string, error) {
	m.mu.Lock()
	cur, exists := m.objects[key]
	m.mu.Unlock()
	if cond.IfNoneMatch && exists {
		return "", ErrConflict
	}
	if cond.IfMatch != "" && (!exists || memETag(cur) != normalizeETag(cond.IfMatch)) {
		return "", ErrConflict
	}
	if err := m.Put(key, data); err != nil {
		return "", err
	}
	return memETag(data), nil
}

// ---- conflict copies ----

// ConflictName is the name our losing version gets:
// "name (Conflict from <device> YYYY-MM-DD HHmm).ext", local time; n > 1 adds " n".
func ConflictName(name, device string, t time.Time, n int) string {
	tag := "Conflict from " + CleanDeviceName(device) + " " + t.Format("2006-01-02 1504")
	if n > 1 {
		tag += " " + strconv.Itoa(n)
	}
	base, ext := splitExt(name)
	return base + " (" + tag + ")" + ext
}

// NumberedName is "name 2.ext".
func NumberedName(name string, n int) string {
	base, ext := splitExt(name)
	return base + " " + strconv.Itoa(n) + ext
}

func splitExt(name string) (string, string) {
	i := strings.LastIndexByte(name, '.')
	if i <= 0 || i == len(name)-1 {
		return name, ""
	}
	return name[:i], name[i:]
}

// CleanDeviceName drops "/" and ":" from a device name.
func CleanDeviceName(device string) string {
	d := strings.TrimSpace(strings.NewReplacer("/", "", ":", "").Replace(device))
	if d == "" {
		return "unknown device"
	}
	return d
}

// DeviceName is this machine's name (hostname without the domain).
func DeviceName() string {
	h, err := os.Hostname()
	if err != nil || h == "" {
		return "linux"
	}
	if i := strings.IndexByte(h, '.'); i > 0 {
		h = h[:i]
	}
	return h
}

// PutFileIf is PutFile with a condition; it returns the new ETag, or ErrConflict.
func (s *Session) PutFileIf(cleartextPath string, clear []byte, cond PutCondition) (string, error) {
	parts := splitPath(cleartextPath)
	if len(parts) == 0 {
		return "", fmt.Errorf("vault: invalid path %q", cleartextPath)
	}
	parentID, err := s.ensureDirPath(parts[:len(parts)-1])
	if err != nil {
		return "", err
	}
	return s.putFileInDirIf(parentID, parts[len(parts)-1], clear, cond)
}

// SaveConflictCopy stores clear next to cleartextPath under ConflictName and
// returns the copy's path and ETag. The server's version is left alone.
func (s *Session) SaveConflictCopy(cleartextPath string, clear []byte, device string, now time.Time) (string, string, error) {
	p := normalizePath(cleartextPath)
	parent, name := "/", baseOf(p)
	if i := strings.LastIndexByte(p, '/'); i > 0 {
		parent = p[:i]
	}
	for n := 1; n <= 20; n++ {
		cp := joinClear(parent, ConflictName(name, device, now, n))
		etag, err := s.PutFileIf(cp, clear, PutCondition{IfNoneMatch: true})
		if errors.Is(err, ErrConflict) {
			continue
		}
		if err != nil {
			return "", "", err
		}
		return cp, etag, nil
	}
	return "", "", fmt.Errorf("%w: no free conflict name for %s", ErrExists, p)
}

func baseOf(p string) string {
	if i := strings.LastIndexByte(p, '/'); i >= 0 {
		return p[i+1:]
	}
	return p
}

// ReadFileETag reads a whole file and the ETag of the ciphertext it read.
func (s *Session) ReadFileETag(cleartextPath string) ([]byte, string, error) {
	n, err := s.resolve(cleartextPath)
	if err != nil {
		return nil, "", err
	}
	if n.kind != nodeFile {
		return nil, "", fmt.Errorf("%w: %s", errNotAFile, cleartextPath)
	}
	var ct []byte
	etag := n.etag
	if g, ok := s.store.(etagGetter); ok {
		ct, etag, err = g.GetETag(n.ciphertextKey)
	} else {
		ct, err = s.store.Get(n.ciphertextKey)
	}
	if err != nil {
		return nil, "", err
	}
	clear, err := s.cryptor.DecryptContent(ct)
	if err != nil {
		return nil, "", err
	}
	return clear, etag, nil
}

// ---- dirid.c9r ----

// ReadDirIDBackup reads a dirid.c9r (recovery only; listings ignore it). It
// accepts the encrypted form Cryptomator writes (and CryptoMako from 1.2.8), the
// plaintext ID older CryptoMako wrote, and an empty file (root).
func (s *Session) ReadDirIDBackup(data []byte) (string, bool) {
	if len(data) == 0 {
		return "", true
	}
	if len(data) >= headerSize {
		if clear, err := s.cryptor.DecryptContent(data); err == nil && len(clear) <= 36 && isDirIDText(string(clear)) {
			return string(clear), true
		}
	}
	if len(data) <= 36 && isDirIDText(string(data)) {
		return string(data), true
	}
	return "", false
}

func isDirIDText(s string) bool {
	for _, r := range s {
		if !(r == '-' || (r >= '0' && r <= '9') || (r >= 'a' && r <= 'z') || (r >= 'A' && r <= 'Z')) {
			return false
		}
	}
	return true
}
