// Package fusefs exposes an unlocked vault as a cleartext FUSE tree.
// Default is read-only; Options.ReadWrite enables create/write/rename/unlink/mkdir
// with fail-closed remote semantics (store Put/Delete must succeed).
package fusefs

import (
	"context"
	"errors"
	"log"
	"os"
	"strings"
	"sync"
	"syscall"
	"time"

	"github.com/guillebot/cryptomako/linux/internal/vault"
	"github.com/hanwen/go-fuse/v2/fs"
	"github.com/hanwen/go-fuse/v2/fuse"
)

// Options for Mount.
type Options struct {
	// AllowOther passes allow_other to the kernel (requires fuse.conf).
	AllowOther bool
	// ReadWrite enables create/write/rename/unlink/mkdir. When false, the
	// kernel mount is "ro" and mutating ops return EROFS.
	ReadWrite bool
}

// Logf reports problems the user must see (failed uploads). Mount logs to stderr.
var Logf = log.Printf

// NewCleartextRoot returns the FUSE root inode embedder for an unlocked session.
// Useful for tests that exercise the tree without a live /dev/fuse mount.
func NewCleartextRoot(session *vault.Session, readWrite bool) fs.InodeEmbedder {
	return NewCleartextRootTracked(session, readWrite, nil)
}

// NewCleartextRootTracked is NewCleartextRoot with an upload Tracker (pending
// uploads, unsynced buffers, cache wipe) for "remove when locked".
func NewCleartextRootTracked(session *vault.Session, readWrite bool, t *Tracker) fs.InodeEmbedder {
	m := &mountInfo{session: session, rw: readWrite, tracker: t, uid: uint32(os.Getuid()), gid: uint32(os.Getgid()), started: time.Now()}
	return &dirNode{m: m, isRoot: true}
}

// mountInfo is shared by every node of one mount.
type mountInfo struct {
	session *vault.Session
	rw      bool
	tracker *Tracker
	uid     uint32
	gid     uint32
	started time.Time
}

// Mounted is a live mount started with Start.
type Mounted struct {
	server  *fuse.Server
	Tracker *Tracker
	done    chan struct{}
}

// Start mounts session at mountpoint and returns at once. Mounted.Done closes
// when the kernel unmounts (Unmount, fusermount -u, or umount).
func Start(mountpoint string, session *vault.Session, opts Options) (*Mounted, error) {
	t := NewTracker()
	root := NewCleartextRootTracked(session, opts.ReadWrite, t)
	server, err := fs.Mount(mountpoint, root, &fs.Options{MountOptions: mountOptions(opts)})
	if err != nil {
		return nil, err
	}
	m := &Mounted{server: server, Tracker: t, done: make(chan struct{})}
	go func() {
		server.Wait()
		close(m.done)
	}()
	return m, nil
}

func mountOptions(opts Options) fuse.MountOptions {
	mountOpts := fuse.MountOptions{
		FsName:     "cryptomako",
		Name:       "cryptomako",
		AllowOther: opts.AllowOther,
	}
	if !opts.ReadWrite {
		mountOpts.Options = []string{"ro"}
	}
	return mountOpts
}

// Done closes after the filesystem is unmounted.
func (m *Mounted) Done() <-chan struct{} { return m.done }

// Unmount asks the kernel to unmount and waits until it has.
func (m *Mounted) Unmount() error {
	err := m.server.Unmount()
	if err == nil {
		<-m.done
	}
	return err
}

// Mount mounts session at mountpoint. Blocks until unmount unless ctx is cancelled.
func Mount(ctx context.Context, mountpoint string, session *vault.Session, opts Options) error {
	root := NewCleartextRoot(session, opts.ReadWrite)
	server, err := fs.Mount(mountpoint, root, &fs.Options{MountOptions: mountOptions(opts)})
	if err != nil {
		return err
	}
	go func() {
		<-ctx.Done()
		_ = server.Unmount()
	}()
	server.Wait()
	return nil
}

// errno maps vault errors to POSIX error numbers.
func errno(err error) syscall.Errno {
	switch {
	case err == nil:
		return 0
	case errors.Is(err, vault.ErrNotFound):
		return syscall.ENOENT
	case errors.Is(err, vault.ErrExists):
		return syscall.EEXIST
	case errors.Is(err, vault.ErrNotEmpty):
		return syscall.ENOTEMPTY
	case errors.Is(err, vault.ErrIsDir):
		return syscall.EISDIR
	case errors.Is(err, vault.ErrNotDir):
		return syscall.ENOTDIR
	case errors.Is(err, vault.ErrInvalid):
		return syscall.EINVAL
	default:
		return syscall.EIO
	}
}

// inodePath is the cleartext path of an inode from the live tree, so renames
// (of the node or any parent) are always reflected. ok=false for a node that is
// no longer reachable from the root (deleted while open).
func inodePath(n *fs.Inode) (string, bool) {
	var parts []string
	for {
		if d, ok := n.Operations().(*dirNode); ok && d.isRoot {
			break
		}
		name, parent := n.Parent()
		if parent == nil {
			return "", false
		}
		parts = append(parts, name)
		n = parent
	}
	if len(parts) == 0 {
		return "/", true
	}
	for i, j := 0, len(parts)-1; i < j; i, j = i+1, j-1 {
		parts[i], parts[j] = parts[j], parts[i]
	}
	return "/" + strings.Join(parts, "/"), true
}

func setTimes(a *fuse.Attr, t time.Time) {
	a.SetTimes(&t, &t, &t)
}

type dirNode struct {
	fs.Inode
	m      *mountInfo
	isRoot bool
}

var _ fs.NodeReaddirer = (*dirNode)(nil)
var _ fs.NodeLookuper = (*dirNode)(nil)
var _ fs.NodeGetattrer = (*dirNode)(nil)
var _ fs.NodeCreater = (*dirNode)(nil)
var _ fs.NodeMkdirer = (*dirNode)(nil)
var _ fs.NodeUnlinker = (*dirNode)(nil)
var _ fs.NodeRmdirer = (*dirNode)(nil)
var _ fs.NodeRenamer = (*dirNode)(nil)

func (d *dirNode) path() (string, bool) {
	if d.isRoot {
		return "/", true
	}
	return inodePath(&d.Inode)
}

func (d *dirNode) child(name string) (string, syscall.Errno) {
	p, ok := d.path()
	if !ok {
		return "", syscall.ENOENT
	}
	return join(p, name), 0
}

func dirMode(rw bool) uint32 {
	if rw {
		return 0755 | fuse.S_IFDIR
	}
	return 0555 | fuse.S_IFDIR
}

func (m *mountInfo) fillDir(a *fuse.Attr) {
	a.Mode = dirMode(m.rw)
	a.Uid, a.Gid = m.uid, m.gid
	a.Nlink = 2
	setTimes(a, m.started)
}

func (d *dirNode) Getattr(ctx context.Context, f fs.FileHandle, out *fuse.AttrOut) syscall.Errno {
	d.m.fillDir(&out.Attr)
	return 0
}

func (d *dirNode) Readdir(ctx context.Context) (fs.DirStream, syscall.Errno) {
	p, ok := d.path()
	if !ok {
		return nil, syscall.ENOENT
	}
	entries, err := d.m.session.List(p, false)
	if err != nil {
		return nil, errno(err)
	}
	var list []fuse.DirEntry
	for _, e := range entries {
		mode := uint32(fuse.S_IFREG)
		if e.IsDir {
			mode = fuse.S_IFDIR
		}
		list = append(list, fuse.DirEntry{Name: baseName(e.Name), Mode: mode})
	}
	return fs.NewListDirStream(list), 0
}

func (d *dirNode) Lookup(ctx context.Context, name string, out *fuse.EntryOut) (*fs.Inode, syscall.Errno) {
	childPath, en := d.child(name)
	if en != 0 {
		return nil, en
	}
	// Served from the session's listing cache: no per-name re-list, no download.
	e, err := d.m.session.Stat(childPath)
	if err != nil {
		return nil, errno(err)
	}
	// Reuse the inode the kernel already knows so open handles and renames
	// keep pointing at one node per name.
	if ch := d.GetChild(name); ch != nil {
		switch ops := ch.Operations().(type) {
		case *dirNode:
			if e.IsDir {
				d.m.fillDir(&out.Attr)
				return ch, 0
			}
		case *fileNode:
			if !e.IsDir {
				ops.refresh(e)
				ops.fill(&out.Attr, nil)
				return ch, 0
			}
		}
	}
	if e.IsDir {
		child := &dirNode{m: d.m}
		d.m.fillDir(&out.Attr)
		return d.NewInode(ctx, child, fs.StableAttr{Mode: fuse.S_IFDIR}), 0
	}
	fn := &fileNode{m: d.m, size: e.Size, mtime: e.ModTime, etag: e.ETag}
	d.m.tracker.addNode(fn)
	fn.fill(&out.Attr, nil)
	return d.NewInode(ctx, fn, fs.StableAttr{Mode: fuse.S_IFREG}), 0
}

func (d *dirNode) Create(ctx context.Context, name string, flags uint32, mode uint32, out *fuse.EntryOut) (*fs.Inode, fs.FileHandle, uint32, syscall.Errno) {
	if !d.m.rw {
		return nil, nil, 0, syscall.EROFS
	}
	childPath, en := d.child(name)
	if en != 0 {
		return nil, nil, 0, en
	}
	// Fail-closed: empty ciphertext must land in the store before we report success.
	// If-None-Match: a file another device created meanwhile is never overwritten;
	// ours then goes to a conflict copy.
	fn := &fileNode{m: d.m, loaded: true, size: 0, mtime: time.Now()}
	etag, err := d.m.session.PutFileIf(childPath, nil, vault.PutCondition{IfNoneMatch: true})
	if errors.Is(err, vault.ErrConflict) {
		cp, cpTag, cerr := d.m.session.SaveConflictCopy(childPath, nil, vault.DeviceName(), time.Now())
		if cerr != nil {
			err = cerr
		} else {
			err = nil
			fn.redirect, fn.redirectETag = cp, cpTag
			Logf("cryptomako: %s was created on another device meanwhile; your new file is saved as %s", childPath, cp)
		}
	}
	if err != nil {
		Logf("cryptomako: could not create %s: %v", childPath, err)
		return nil, nil, 0, syscall.EIO
	}
	fn.etag = etag
	d.m.tracker.addNode(fn)
	fn.fill(&out.Attr, nil)
	inode := d.NewInode(ctx, fn, fs.StableAttr{Mode: fuse.S_IFREG})
	fh := &openFile{node: fn, append: flags&syscall.O_APPEND != 0}
	return inode, fh, 0, 0
}

func (d *dirNode) Mkdir(ctx context.Context, name string, mode uint32, out *fuse.EntryOut) (*fs.Inode, syscall.Errno) {
	if !d.m.rw {
		return nil, syscall.EROFS
	}
	childPath, en := d.child(name)
	if en != 0 {
		return nil, en
	}
	if _, err := d.m.session.Stat(childPath); err == nil {
		return nil, syscall.EEXIST
	}
	if err := d.m.session.EnsureDir(childPath); err != nil {
		return nil, errno(err)
	}
	child := &dirNode{m: d.m}
	d.m.fillDir(&out.Attr)
	return d.NewInode(ctx, child, fs.StableAttr{Mode: fuse.S_IFDIR}), 0
}

func (d *dirNode) Unlink(ctx context.Context, name string) syscall.Errno {
	if !d.m.rw {
		return syscall.EROFS
	}
	childPath, en := d.child(name)
	if en != 0 {
		return en
	}
	return errno(d.m.session.DeleteFile(childPath))
}

// Rmdir removes an empty folder only. A folder with entries gets ENOTEMPTY and
// nothing is deleted.
func (d *dirNode) Rmdir(ctx context.Context, name string) syscall.Errno {
	if !d.m.rw {
		return syscall.EROFS
	}
	childPath, en := d.child(name)
	if en != 0 {
		return en
	}
	return errno(d.m.session.RemoveDir(childPath))
}

const (
	renameNoReplace = 0x1 // RENAME_NOREPLACE
	renameExchange  = 0x2 // RENAME_EXCHANGE
)

// Rename moves a file or folder, replacing an existing file (or empty folder) at
// the target like rename(2). go-fuse moves the inode in its tree afterwards, so
// open handles follow the new path.
func (d *dirNode) Rename(ctx context.Context, name string, newParent fs.InodeEmbedder, newName string, flags uint32) syscall.Errno {
	if !d.m.rw {
		return syscall.EROFS
	}
	if flags&renameExchange != 0 {
		return syscall.EINVAL
	}
	np, ok := newParent.(*dirNode)
	if !ok {
		return syscall.EIO
	}
	oldPath, en := d.child(name)
	if en != 0 {
		return en
	}
	newPath, en := np.child(newName)
	if en != 0 {
		return en
	}
	// Push unsaved edits of the source first so the moved object is current.
	if ch := d.GetChild(name); ch != nil {
		if fn, ok := ch.Operations().(*fileNode); ok {
			if e := fn.flushAll(); e != 0 {
				return e
			}
		}
	}
	var err error
	if flags&renameNoReplace != 0 {
		err = d.m.session.RenameNoReplace(oldPath, newPath)
	} else {
		err = d.m.session.Rename(oldPath, newPath)
	}
	if err != nil {
		if errno(err) == syscall.EIO {
			Logf("cryptomako: could not rename %s to %s: %v", oldPath, newPath, err)
		}
		return errno(err)
	}
	// The moved ciphertext is a new object (new ETag): later edits through open
	// handles are conditional on it, not on the old name's version.
	if ch := d.GetChild(name); ch != nil {
		if fn, ok := ch.Operations().(*fileNode); ok {
			if e, err := d.m.session.Stat(newPath); err == nil {
				fn.mu.Lock()
				fn.etag = e.ETag
				fn.mu.Unlock()
			}
		}
	}
	return 0
}

type fileNode struct {
	fs.Inode
	m *mountInfo

	mu     sync.Mutex
	data   []byte
	loaded bool
	size   int64 // cleartext size from the listing (-1 unknown)
	mtime  time.Time
	opens  map[*openFile]struct{}
	// etag of the version the cached data came from: uploads are If-Match on it.
	etag string
	// redirect: after a conflict our writes go to this conflict copy instead.
	redirect     string
	redirectETag string
	// fixedPath stands in for the tree path when the node is not attached to a
	// mount (unit tests).
	fixedPath string
}

var _ fs.NodeOpener = (*fileNode)(nil)
var _ fs.NodeGetattrer = (*fileNode)(nil)
var _ fs.NodeReader = (*fileNode)(nil)
var _ fs.NodeWriter = (*fileNode)(nil)
var _ fs.NodeFlusher = (*fileNode)(nil)
var _ fs.NodeFsyncer = (*fileNode)(nil)
var _ fs.NodeSetattrer = (*fileNode)(nil)
var _ fs.NodeReleaser = (*fileNode)(nil)

func (f *fileNode) mode() uint32 {
	if f.m.rw {
		return 0644 | fuse.S_IFREG
	}
	return 0444 | fuse.S_IFREG
}

func (f *fileNode) path() (string, bool) {
	if f.fixedPath != "" {
		return f.fixedPath, true
	}
	return inodePath(&f.Inode)
}

// fill sets attributes. Size comes from an open buffer, the loaded copy, or the
// listing (ciphertext length) — never from a download just to stat.
func (f *fileNode) fill(a *fuse.Attr, of *openFile) {
	a.Mode = f.mode()
	a.Uid, a.Gid = f.m.uid, f.m.gid
	a.Nlink = 1
	f.mu.Lock()
	size := f.size
	if f.loaded {
		size = int64(len(f.data))
	}
	mt := f.mtime
	f.mu.Unlock()
	if of != nil {
		of.mu.Lock()
		size = int64(len(of.data))
		of.mu.Unlock()
	}
	if size < 0 {
		size = 0
	}
	a.Size = uint64(size)
	a.Blocks = (a.Size + 511) / 512
	if mt.IsZero() {
		mt = f.m.started
	}
	setTimes(a, mt)
}

// refresh takes size and mtime from a new listing when nothing local is newer.
func (f *fileNode) refresh(e vault.Entry) {
	f.mu.Lock()
	defer f.mu.Unlock()
	if len(f.opens) > 0 {
		return
	}
	if !e.ModTime.IsZero() && !e.ModTime.Equal(f.mtime) && f.loaded {
		// Changed in the vault since we cached it: drop the cached copy.
		zero(f.data)
		f.data = nil
		f.loaded = false
	}
	if !f.loaded {
		f.size = e.Size
		f.etag = e.ETag
	}
	if !e.ModTime.IsZero() {
		f.mtime = e.ModTime
	}
}

func (f *fileNode) load() syscall.Errno {
	f.mu.Lock()
	defer f.mu.Unlock()
	if f.loaded {
		return 0
	}
	p, ok := f.path()
	if !ok {
		return syscall.ENOENT
	}
	data, etag, err := f.m.session.ReadFileETag(p)
	if err != nil {
		return errno(err)
	}
	f.etag = etag
	f.data = data
	f.loaded = true
	f.size = int64(len(data))
	return 0
}

func (f *fileNode) Getattr(ctx context.Context, fh fs.FileHandle, out *fuse.AttrOut) syscall.Errno {
	of, _ := fh.(*openFile)
	f.mu.Lock()
	unknown := f.size < 0 && !f.loaded
	f.mu.Unlock()
	if of == nil && unknown {
		// Store without sizes in listings: fall back to reading the file once.
		if e := f.load(); e != 0 {
			return e
		}
	}
	f.fill(&out.Attr, of)
	return 0
}

func (f *fileNode) Open(ctx context.Context, flags uint32) (fs.FileHandle, uint32, syscall.Errno) {
	wantWrite := flags&(syscall.O_WRONLY|syscall.O_RDWR|syscall.O_APPEND|syscall.O_TRUNC) != 0
	if wantWrite && !f.m.rw {
		return nil, 0, syscall.EROFS
	}
	of := &openFile{node: f, append: flags&syscall.O_APPEND != 0}
	if flags&syscall.O_TRUNC != 0 && f.m.rw {
		// Truncate in the buffer only; the empty (or new) content is uploaded
		// on flush, so a failed write never leaves an empty file in the vault.
		of.dirty = true
		f.m.tracker.markDirty(of)
	} else {
		if e := f.load(); e != 0 {
			return nil, 0, e
		}
		f.mu.Lock()
		of.data = append([]byte(nil), f.data...)
		f.mu.Unlock()
	}
	f.mu.Lock()
	if f.opens == nil {
		f.opens = map[*openFile]struct{}{}
	}
	f.opens[of] = struct{}{}
	f.mu.Unlock()
	if !wantWrite {
		return of, fuse.FOPEN_KEEP_CACHE, 0
	}
	return of, fuse.FOPEN_DIRECT_IO, 0
}

func (f *fileNode) Release(ctx context.Context, fh fs.FileHandle) syscall.Errno {
	of, ok := fh.(*openFile)
	if !ok {
		return 0
	}
	e := f.commit(of)
	f.mu.Lock()
	delete(f.opens, of)
	f.mu.Unlock()
	return e
}

// flushAll commits every open buffer (used before a rename).
func (f *fileNode) flushAll() syscall.Errno {
	f.mu.Lock()
	opens := make([]*openFile, 0, len(f.opens))
	for of := range f.opens {
		opens = append(opens, of)
	}
	f.mu.Unlock()
	for _, of := range opens {
		if e := f.commit(of); e != 0 {
			return e
		}
	}
	return 0
}

func readAt(data []byte, dest []byte, off int64) fuse.ReadResult {
	if off >= int64(len(data)) {
		return fuse.ReadResultData(nil)
	}
	end := int(off) + len(dest)
	if end > len(data) {
		end = len(data)
	}
	return fuse.ReadResultData(append([]byte(nil), data[off:end]...))
}

func (f *fileNode) Read(ctx context.Context, fh fs.FileHandle, dest []byte, off int64) (fuse.ReadResult, syscall.Errno) {
	if of, ok := fh.(*openFile); ok {
		of.mu.Lock()
		defer of.mu.Unlock()
		return readAt(of.data, dest, off), 0
	}
	if e := f.load(); e != 0 {
		return nil, e
	}
	f.mu.Lock()
	defer f.mu.Unlock()
	return readAt(f.data, dest, off), 0
}

func (f *fileNode) Write(ctx context.Context, fh fs.FileHandle, data []byte, off int64) (uint32, syscall.Errno) {
	if !f.m.rw {
		return 0, syscall.EROFS
	}
	of, ok := fh.(*openFile)
	if !ok {
		return 0, syscall.EIO
	}
	of.mu.Lock()
	defer of.mu.Unlock()
	if of.append {
		// O_APPEND: every write goes to the current end, whatever the offset.
		off = int64(len(of.data))
	}
	end := int(off) + len(data)
	if end > len(of.data) {
		grown := make([]byte, end)
		copy(grown, of.data)
		of.data = grown
	}
	copy(of.data[off:], data)
	of.dirty = true
	f.m.tracker.markDirty(of)
	return uint32(len(data)), 0
}

func (f *fileNode) Flush(ctx context.Context, fh fs.FileHandle) syscall.Errno {
	of, _ := fh.(*openFile)
	return f.commit(of)
}

func (f *fileNode) Fsync(ctx context.Context, fh fs.FileHandle, flags uint32) syscall.Errno {
	of, _ := fh.(*openFile)
	return f.commit(of)
}

func (f *fileNode) commit(of *openFile) syscall.Errno {
	if of == nil {
		return 0
	}
	of.mu.Lock()
	defer of.mu.Unlock()
	if !of.dirty {
		return 0
	}
	p, ok := f.path()
	if !ok {
		// Deleted while open: like a local filesystem, the data goes nowhere.
		of.dirty = false
		f.m.tracker.clearDirty(of)
		return 0
	}
	// Fail-closed: cleartext write only succeeds after store Put.
	f.m.tracker.begin()
	err := f.upload(p, of.data)
	f.m.tracker.end()
	if err != nil {
		f.m.tracker.markDirty(of) // kept until a retry succeeds or it is preserved at unmount
		Logf("cryptomako: upload of %s failed: %v. Your changes are kept in memory and retried; if the vault is locked first they are saved to the unsynced folder.", p, err)
		return syscall.EIO
	}
	of.dirty = false
	f.m.tracker.clearDirty(of)
	f.mu.Lock()
	f.data = append([]byte(nil), of.data...)
	f.loaded = true
	f.size = int64(len(of.data))
	f.mtime = time.Now()
	f.mu.Unlock()
	return 0
}

func (f *fileNode) Setattr(ctx context.Context, fh fs.FileHandle, in *fuse.SetAttrIn, out *fuse.AttrOut) syscall.Errno {
	sz, hasSize := in.GetSize()
	if hasSize && !f.m.rw {
		return syscall.EROFS
	}
	of, isOpen := fh.(*openFile)
	if hasSize {
		if isOpen {
			// Resize the buffer; it is uploaded on flush.
			of.mu.Lock()
			of.data = resize(of.data, sz)
			of.dirty = true
			of.mu.Unlock()
			f.m.tracker.markDirty(of)
		} else if opens := f.openHandles(); len(opens) > 0 {
			// open(O_TRUNC) without atomic truncation arrives as a path truncate
			// after the open: truncate the open buffers and let their flush upload,
			// so the remote file is never left empty when the write then fails.
			for _, h := range opens {
				h.mu.Lock()
				h.data = resize(h.data, sz)
				h.dirty = true
				h.mu.Unlock()
				f.m.tracker.markDirty(h)
			}
		} else {
			// truncate(2) on a path: no flush follows, so upload now.
			var data []byte
			if sz > 0 {
				if e := f.load(); e != 0 {
					return e
				}
				f.mu.Lock()
				data = resize(append([]byte(nil), f.data...), sz)
				f.mu.Unlock()
			}
			p, ok := f.path()
			if !ok {
				return syscall.ENOENT
			}
			if err := f.upload(p, data); err != nil {
				Logf("cryptomako: upload of %s failed: %v", p, err)
				return syscall.EIO
			}
			f.mu.Lock()
			f.data = data
			f.loaded = true
			f.size = int64(len(data))
			f.mtime = time.Now()
			f.mu.Unlock()
		}
	}
	if !isOpen {
		of = nil
	}
	f.fill(&out.Attr, of)
	return 0
}

// upload writes data for path p, If-Match on the version we read (If-None-Match
// for a file we never saw on the server). On a conflict the server copy stays and
// ours is saved as "name (Conflict from <device> YYYY-MM-DD HHmm).ext"; later
// writes through this node go to that copy.
func (f *fileNode) upload(p string, data []byte) error {
	f.mu.Lock()
	target, tag := p, f.etag
	if f.redirect != "" {
		target, tag = f.redirect, f.redirectETag
	}
	f.mu.Unlock()
	cond := vault.PutCondition{IfMatch: tag}
	etag, err := f.m.session.PutFileIf(target, data, cond)
	if errors.Is(err, vault.ErrConflict) {
		cp, cpTag, cerr := f.m.session.SaveConflictCopy(p, data, vault.DeviceName(), time.Now())
		if cerr != nil {
			return cerr
		}
		Logf("cryptomako: %s changed on another device; kept that version and saved yours as %s", p, cp)
		f.mu.Lock()
		f.redirect, f.redirectETag = cp, cpTag
		f.mu.Unlock()
		return nil
	}
	if err != nil {
		return err
	}
	f.mu.Lock()
	if target == p {
		f.etag = etag
	} else {
		f.redirectETag = etag
	}
	f.mu.Unlock()
	return nil
}

func (f *fileNode) openHandles() []*openFile {
	f.mu.Lock()
	defer f.mu.Unlock()
	out := make([]*openFile, 0, len(f.opens))
	for of := range f.opens {
		out = append(out, of)
	}
	return out
}

func resize(b []byte, sz uint64) []byte {
	if int(sz) <= len(b) {
		return b[:sz]
	}
	grown := make([]byte, sz)
	copy(grown, b)
	return grown
}

// openFile is the per-open buffer; Flush/Fsync/Release push ciphertext via PutFile.
type openFile struct {
	node   *fileNode
	mu     sync.Mutex
	data   []byte
	dirty  bool
	append bool
}

func baseName(p string) string {
	if i := strings.LastIndexByte(p, '/'); i >= 0 {
		return p[i+1:]
	}
	return p
}

func join(parent, name string) string {
	if parent == "/" {
		return "/" + name
	}
	return strings.TrimSuffix(parent, "/") + "/" + name
}
