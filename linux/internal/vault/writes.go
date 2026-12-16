package vault

import (
	"context"
	"errors"
	"fmt"
	"os"
	"path"
	"path/filepath"
	"strings"
	"sync"
	"time"

	"github.com/google/uuid"
	"github.com/guillebot/cryptomako/linux/internal/config"
)

// PutFile encrypts cleartext bytes and stores them under cleartextPath (absolute).
// Creates parent directories as needed. Fail-closed on store.Put errors.
func (s *Session) PutFile(cleartextPath string, clear []byte) error {
	parts := splitPath(cleartextPath)
	if len(parts) == 0 {
		return fmt.Errorf("vault: invalid path %q", cleartextPath)
	}
	parentID, err := s.ensureDirPath(parts[:len(parts)-1])
	if err != nil {
		return err
	}
	name := parts[len(parts)-1]
	return s.putFileInDir(parentID, name, clear)
}

// EnsureDir creates cleartextPath as a directory (mkdir -p semantics).
func (s *Session) EnsureDir(cleartextPath string) error {
	parts := splitPath(cleartextPath)
	_, err := s.ensureDirPath(parts)
	return err
}

func (s *Session) ensureDirPath(parts []string) (string, error) {
	dirID := ""
	for _, part := range parts {
		nodes, err := s.listDir(dirID)
		if err != nil {
			return "", err
		}
		found := false
		for _, n := range nodes {
			if n.clearName == part && n.kind == nodeDir && n.dirID != "" {
				dirID = n.dirID
				found = true
				break
			}
		}
		if found {
			continue
		}
		childID, err := s.createDirectory(dirID, part)
		if err != nil {
			return "", err
		}
		dirID = childID
	}
	return dirID, nil
}

func (s *Session) createDirectory(parentDirID, name string) (string, error) {
	encName, err := s.cryptor.EncryptFileName(name, parentDirID)
	if err != nil {
		return "", err
	}
	parentPrefix, err := s.cryptor.dirPrefix(parentDirID)
	if err != nil {
		return "", err
	}
	display := encName
	shortened := len(encName) > s.shorteningThresh
	if shortened {
		display = ShortenedName(encName)
	}
	folder := parentPrefix + display + "/"
	childDirID := uuid.NewString()
	idData := []byte(childDirID)

	if shortened {
		if err := s.put(folder+"name.c9s", []byte(encName)); err != nil {
			return "", err
		}
	}
	if err := s.put(folder+"dir.c9r", idData); err != nil {
		return "", err
	}
	childPrefix, err := s.cryptor.dirPrefix(childDirID)
	if err != nil {
		return "", err
	}
	// dirid.c9r is the folder ID encrypted like file content, as Cryptomator
	// writes it (recovery aid; listings ignore it). dir.c9r stays plaintext.
	backup, err := s.cryptor.EncryptContent(idData)
	if err != nil {
		return "", err
	}
	if err := s.put(childPrefix+"dirid.c9r", backup); err != nil {
		return "", err
	}
	return childDirID, nil
}

func (s *Session) putFileInDir(parentDirID, name string, clear []byte) error {
	_, err := s.putFileInDirIf(parentDirID, name, clear, PutCondition{})
	return err
}

func (s *Session) putFileInDirIf(parentDirID, name string, clear []byte, cond PutCondition) (string, error) {
	ct, err := s.cryptor.EncryptContent(clear)
	if err != nil {
		return "", err
	}
	// Overwrite the object that is actually stored (it may use an unpadded name
	// written by an older build) instead of creating a padded twin.
	// Uses the cached listing when there is one, so bulk uploads never re-list a
	// folder per file; otherwise one HEAD checks the other spelling.
	if nodes, ok := s.cachedDir(parentDirID); ok {
		for _, n := range nodes {
			if n.clearName == name && n.kind == nodeFile {
				return s.putIf(n.ciphertextKey, ct, cond)
			}
		}
	}
	loc, err := s.locate(parentDirID, name)
	if err != nil {
		return "", err
	}
	if other := otherSpelling(loc); other != "" {
		if _, ok := s.statKey(other); ok {
			return s.putIf(other, ct, cond)
		}
	}
	key := loc.fileKey()
	if loc.shortened {
		// Content first (it carries the condition), then the name.
		etag, err := s.putIf(key, ct, cond)
		if err != nil {
			return "", err
		}
		return etag, s.put(loc.folder+"name.c9s", []byte(loc.encName))
	}
	return s.putIf(key, ct, cond)
}

// otherSpelling is the stored-key spelling an older build may have used for loc
// (unpadded .c9s folder, or the unpadded/padded twin of a .c9r name).
func otherSpelling(loc cipherLoc) string {
	if loc.shortened {
		folder := strings.TrimSuffix(loc.folder, "/")
		i := strings.LastIndexByte(folder, '/')
		hash := strings.TrimSuffix(folder[i+1:], ".c9s")
		bare := strings.TrimRight(hash, "=")
		if bare == hash {
			return ""
		}
		return folder[:i+1] + bare + ".c9s/contents.c9r"
	}
	return twinKey(loc.fileKey())
}

// Size tiers match macOS / Windows BackupSyncEngine (cleartext bytes).
const (
	MediumFileBytes = 256 * 1024
	LargeFileBytes  = 32 * 1024 * 1024
)

type pendingUpload struct {
	absPath   string
	clearPath string
	relPath   string
	size      int64
	mtime     time.Time
}

// SyncCleartextTree walks localRoot and encrypts every file into the vault
// under destPrefix (absolute cleartext path, default "/").
// Excludes honor macOS BackupSyncExcludes (directoryNames / fileNames / fileExtensions).
// Pass a zero value or DefaultBackupSyncExcludes(); nil pointer uses defaults.
// prefs nil → DefaultAppPreferences (size-tiered concurrency + optional bandwidth pacing).
//
// Fingerprints (mtime + size) come from BackupSyncState (macOS BackupSyncState.swift).
// Unchanged files are skipped; fingerprints update only after a successful put
// (fail-closed). statePath empty → ~/.config/cryptomako/backup-sync-state.json.
// Index save is best-effort and never fails the sync.
// vaultFolderName empty → basename of localRoot (macOS BackupSource default);
// multi-source sync passes BackupSource.vaultFolderName explicitly.
//
// Transfer mode (prefs.backupTransferMode / --mode):
//   - backup (default): put/update only; never deletes local source or vault extras.
//   - sync: same puts, then delete vault ciphertext orphans under destPrefix only
//     (macOS Backups/<folder>/). Refuses destPrefix "/". Never deletes local source.
//     Remote deletes fail closed.
//
// ctx cancellation (e.g. SIGINT/SIGTERM via signal.NotifyContext) stops scheduling
// new puts; in-flight workers exit after their current file. Fail-closed remote
// writes are unchanged; OS secret store is untouched.
func (s *Session) SyncCleartextTree(ctx context.Context, localRoot, destPrefix string, excludes *config.BackupSyncExcludes, prefs *config.AppPreferences, statePath, vaultFolderName string) (uploaded, deleted int, err error) {
	return s.SyncCleartextTreeWithLimiter(ctx, localRoot, destPrefix, excludes, prefs, statePath, vaultFolderName, nil)
}

// SyncCleartextTreeWithLimiter is SyncCleartextTree with a caller-owned live
// bandwidth limiter (shared across sources and hot-reloaded by the caller, e.g.
// config.WatchBandwidthCap). limiter nil → a live limiter built from prefs.
func (s *Session) SyncCleartextTreeWithLimiter(ctx context.Context, localRoot, destPrefix string, excludes *config.BackupSyncExcludes, prefs *config.AppPreferences, statePath, vaultFolderName string, limiter *config.UploadBandwidthLimiter) (uploaded, deleted int, err error) {
	if ctx == nil {
		ctx = context.Background()
	}
	ex := config.DefaultBackupSyncExcludes()
	if excludes != nil {
		ex = *excludes
	}
	p := config.DefaultAppPreferences()
	if prefs != nil {
		p = *prefs
	}
	p.ClampSyncWorkers()
	p.BackupTransferMode = config.NormalizeBackupTransferMode(p.BackupTransferMode)

	destPrefix = normalizePath(destPrefix)
	localRoot, err = filepath.Abs(localRoot)
	if err != nil {
		return 0, 0, err
	}
	vaultFolder := strings.TrimSpace(vaultFolderName)
	if vaultFolder == "" {
		vaultFolder = config.VaultFolderNameForSource(localRoot)
	}
	state := config.LoadBackupSyncState(statePath)
	var stateMu sync.Mutex
	defer func() {
		stateMu.Lock()
		state.Save(statePath)
		stateMu.Unlock()
	}()

	var (
		jobs       []pendingUpload
		localFiles = map[string]struct{}{}
	)
	// Sync: walk excluded/hidden trees so nested files stay in the prune allow-set.
	// Backup: skip those trees (no prune).
	rememberLocalPaths := p.IsSyncTransferMode()
	err = filepath.WalkDir(localRoot, func(path string, d os.DirEntry, walkErr error) error {
		if err := ctx.Err(); err != nil {
			return err
		}
		if walkErr != nil {
			return walkErr
		}
		rel, err := config.RelativeUnderRoot(path, localRoot)
		if err != nil {
			return err
		}
		if rel == "" {
			return nil
		}
		base := filepath.Base(path)
		isHidden := strings.HasPrefix(base, ".")
		if d.IsDir() {
			dirExcluded := ex.ShouldSkipDirectory(base)
			if (isHidden || dirExcluded) && !rememberLocalPaths {
				return filepath.SkipDir
			}
			// No vault EnsureDir on the walk (macOS scan-then-upload: local
			// enumeration only). Parents are created before puts below.
			return nil
		}
		if d.Type()&os.ModeSymlink != 0 {
			return nil
		}
		info, err := d.Info()
		if err != nil {
			return err
		}
		if !info.Mode().IsRegular() {
			return nil
		}
		isExcluded := ex.ShouldSkipFile(base) || ex.ShouldSkipRelativePath(rel)
		disposition := config.Disposition(isHidden, isExcluded)
		if config.RetainInPruneAllowSet(rememberLocalPaths, true) {
			localFiles[rel] = struct{}{}
		}
		// Excluded / hidden: present for prune, never uploaded.
		if disposition != config.PresentUploadEligible {
			return nil
		}
		clearPath := destPrefix
		if clearPath == "/" {
			clearPath = "/" + rel
		} else {
			clearPath = strings.TrimSuffix(clearPath, "/") + "/" + rel
		}
		mtime := info.ModTime()
		size := info.Size()
		// Local fingerprint only — no vault LIST and no mid-scan index save
		// (macOS BackupWalkSkipPolicy / scan-then-upload).
		stateKey := config.BackupSyncStateKey(vaultFolder, rel)
		if fp, ok := state.Get(stateKey); ok && fp.Matches(size, mtime) {
			return nil
		}
		jobs = append(jobs, pendingUpload{
			absPath:   path,
			clearPath: clearPath,
			relPath:   rel,
			size:      size,
			mtime:     mtime,
		})
		return nil
	})
	if err != nil {
		// Failed scan: no uploads, no prune.
		return 0, 0, err
	}

	if len(jobs) > 0 {
		// Ensure destination + unique parents sequentially so parallel PutFile
		// workers do not race createDirectory on the same cleartext folder.
		if destPrefix != "/" {
			if err := s.EnsureDir(destPrefix); err != nil {
				return 0, 0, err
			}
		}
		seenParents := map[string]struct{}{}
		for _, job := range jobs {
			if err := ctx.Err(); err != nil {
				return uploaded, 0, err
			}
			parent := path.Dir(job.clearPath)
			if parent == "/" || parent == "." || parent == "" {
				continue
			}
			if _, ok := seenParents[parent]; ok {
				continue
			}
			seenParents[parent] = struct{}{}
			if err := s.EnsureDir(parent); err != nil {
				return 0, 0, err
			}
		}

		// Always live (rate 0 = unlimited) so the cap can change mid-Sync.
		if limiter == nil {
			limiter = config.LiveUploadBandwidthLimiter(p)
		}
		smallCh := make(chan pendingUpload, len(jobs))
		mediumCh := make(chan pendingUpload, len(jobs))
		largeCh := make(chan pendingUpload, len(jobs))

		ctx, cancel := context.WithCancel(ctx)
		defer cancel()

		var (
			mu       sync.Mutex
			firstErr error
		)
		setErr := func(e error) {
			if e == nil {
				return
			}
			mu.Lock()
			if firstErr == nil {
				firstErr = e
				cancel()
			}
			mu.Unlock()
		}

		worker := func(ch <-chan pendingUpload) {
			for job := range ch {
				if ctx.Err() != nil {
					continue
				}
				// No-op when unlimited; re-reads the live rate while waiting.
				limiter.AcquireContext(ctx, job.size)
				if ctx.Err() != nil {
					continue
				}
				data, err := os.ReadFile(job.absPath)
				if err != nil {
					setErr(err)
					continue
				}
				if err := s.PutFile(job.clearPath, data); err != nil {
					setErr(err)
					continue
				}
				key := config.BackupSyncStateKey(vaultFolder, job.relPath)
				fp := config.NewBackupFileFingerprint(job.size, job.mtime)
				stateMu.Lock()
				state.Set(key, fp)
				stateMu.Unlock()
				mu.Lock()
				uploaded++
				mu.Unlock()
			}
		}

		var wg sync.WaitGroup
		start := func(n int, ch <-chan pendingUpload) {
			for i := 0; i < n; i++ {
				wg.Add(1)
				go func() {
					defer wg.Done()
					worker(ch)
				}()
			}
		}
		start(p.ClampedSmallPutConcurrency(), smallCh)
		start(p.ClampedMediumPutConcurrency(), mediumCh)
		start(p.ClampedLargePutConcurrency(), largeCh)

		for _, job := range jobs {
			if ctx.Err() != nil {
				break
			}
			switch {
			case job.size >= LargeFileBytes:
				largeCh <- job
			case job.size >= MediumFileBytes:
				mediumCh <- job
			default:
				smallCh <- job
			}
		}
		close(smallCh)
		close(mediumCh)
		close(largeCh)
		wg.Wait()

		mu.Lock()
		ferr := firstErr
		mu.Unlock()
		if ferr != nil {
			return uploaded, 0, ferr
		}
		if err := ctx.Err(); err != nil {
			return uploaded, 0, err
		}
	} else if err := ctx.Err(); err != nil {
		return 0, 0, err
	}

	// Sync mode: delete vault ciphertext orphans under this source's dest folder
	// only (macOS Backups/<folder>/). Never deletes the local source. Fail-closed.
	if p.IsSyncTransferMode() {
		n, err := s.deleteVaultOrphans(ctx, destPrefix, localFiles, vaultFolder, &state, &stateMu)
		if err != nil {
			return uploaded, n, err
		}
		deleted = n
	}
	return uploaded, deleted, nil
}

// deleteVaultOrphans removes remote ciphertext under destPrefix that has no
// matching eligible local file. Scope is that backup's vault folder only —
// refuses vault root "/" (macOS scopes to Backups/<folder>/). Never touches
// the local source tree. Fail-closed on ObjectStore deletes.
func (s *Session) deleteVaultOrphans(ctx context.Context, destPrefix string, localFiles map[string]struct{}, vaultFolder string, state *config.BackupSyncState, stateMu *sync.Mutex) (int, error) {
	destPrefix = normalizePath(destPrefix)
	if destPrefix == "/" {
		return 0, fmt.Errorf("vault: sync mode orphan prune refuses vault root; use --dest /Backups/<folder>/ (macOS Backup Sync scope)")
	}
	if err := ctx.Err(); err != nil {
		return 0, err
	}

	hasLocalUnder := func(relDir string) bool {
		if relDir == "" {
			return true
		}
		if _, ok := localFiles[relDir]; ok {
			return true
		}
		prefix := relDir + "/"
		for p := range localFiles {
			if strings.HasPrefix(p, prefix) {
				return true
			}
		}
		return false
	}

	removeState := func(rel string, isDirectory bool) {
		stateMu.Lock()
		state.RemoveUnder(vaultFolder, rel, isDirectory)
		stateMu.Unlock()
	}

	var prune func(dirClear, relPrefix string) (int, error)
	prune = func(dirClear, relPrefix string) (int, error) {
		if err := ctx.Err(); err != nil {
			return 0, err
		}
		children, err := s.List(dirClear, false)
		if err != nil {
			// Missing dest folder → nothing to prune (first sync).
			if _, rerr := s.resolve(dirClear); rerr != nil {
				return 0, nil
			}
			return 0, err
		}
		deleted := 0
		for _, child := range children {
			if err := ctx.Err(); err != nil {
				return deleted, err
			}
			base := path.Base(child.Name)
			childRel := base
			if relPrefix != "" {
				childRel = relPrefix + "/" + base
			}
			childClear := child.Name
			if child.IsDir {
				if !hasLocalUnder(childRel) {
					if err := s.DeletePath(childClear); err != nil {
						return deleted, err
					}
					removeState(childRel, true)
					deleted++
				} else {
					n, err := prune(childClear, childRel)
					deleted += n
					if err != nil {
						return deleted, err
					}
				}
			} else {
				if _, ok := localFiles[childRel]; !ok {
					if err := s.DeleteFile(childClear); err != nil {
						return deleted, err
					}
					removeState(childRel, false)
					deleted++
				}
			}
		}
		return deleted, nil
	}

	return prune(destPrefix, "")
}

// DeleteFile removes a cleartext file's ciphertext from the store. Fail-closed.
func (s *Session) DeleteFile(cleartextPath string) error {
	n, err := s.resolve(cleartextPath)
	if err != nil {
		return err
	}
	if n.kind == nodeDir {
		return fmt.Errorf("%w: %s", ErrIsDir, cleartextPath)
	}
	if n.kind != nodeFile {
		return fmt.Errorf("%w: %s", errNotAFile, cleartextPath)
	}
	return s.deleteFileNode(n)
}

func (s *Session) deleteFileNode(n node) error {
	if err := s.deleteEntryObjects(n); err != nil {
		return err
	}
	// Other spellings of the same name would reappear after the delete.
	for _, sh := range n.shadows {
		if sh.kind != nodeDir {
			_ = s.deleteEntryObjects(sh)
		}
	}
	if len(n.shadows) == 0 {
		if twin := twinKey(n.ciphertextKey); twin != "" {
			_ = s.del(twin)
		}
	}
	return nil
}

// deleteEntryObjects deletes an entry's own objects (file, symlink or dir.c9r
// plus a .c9s folder's name.c9s), never a folder's contents.
func (s *Session) deleteEntryObjects(n node) error {
	if err := s.del(n.ciphertextKey); err != nil {
		return err
	}
	if strings.HasSuffix(n.cipherName, ".c9s") {
		folder := n.ciphertextKey[:strings.LastIndexByte(n.ciphertextKey, '/')+1]
		_ = s.del(folder + "name.c9s") // best-effort companion
	}
	return nil
}

// RemoveDir removes an empty cleartext directory. A directory that still has
// entries is refused with ErrNotEmpty and nothing is deleted (rmdir semantics).
func (s *Session) RemoveDir(cleartextPath string) error {
	n, err := s.resolve(cleartextPath)
	if err != nil {
		return err
	}
	if n.kind != nodeDir {
		return fmt.Errorf("%w: %s", ErrNotDir, cleartextPath)
	}
	return s.deleteDirectory(n, false)
}

// DeletePath removes a file or directory (directories recursively). Fail-closed
// on required remote deletes.
func (s *Session) DeletePath(cleartextPath string) error {
	n, err := s.resolve(cleartextPath)
	if err != nil {
		return err
	}
	switch n.kind {
	case nodeFile, nodeSymlink:
		return s.DeleteFile(cleartextPath)
	case nodeDir:
		return s.deleteDirectory(n, true)
	default:
		return fmt.Errorf("vault: cannot delete %s", cleartextPath)
	}
}

func (s *Session) deleteDirectory(n node, recursive bool) error {
	if n.kind != nodeDir || n.dirID == "" {
		return fmt.Errorf("vault: not a directory")
	}
	children, err := s.listDir(n.dirID)
	if err != nil {
		return err
	}
	if len(children) > 0 {
		if !recursive {
			return ErrNotEmpty
		}
		for _, ch := range children {
			switch ch.kind {
			case nodeDir:
				if err := s.deleteDirectory(ch, true); err != nil {
					return err
				}
			default:
				if strings.HasSuffix(ch.cipherName, ".c9s") {
					folder := strings.TrimSuffix(ch.ciphertextKey, "contents.c9r")
					if ch.kind == nodeSymlink {
						folder = strings.TrimSuffix(ch.ciphertextKey, "symlink.c9r")
					}
					_ = s.del(folder + "name.c9s")
				}
				if err := s.del(ch.ciphertextKey); err != nil {
					return err
				}
			}
		}
	}
	// Parent dir marker
	if n.ciphertextKey != "" {
		if err := s.del(n.ciphertextKey); err != nil {
			return err
		}
		if strings.HasSuffix(n.cipherName, ".c9s") {
			folder := strings.TrimSuffix(n.ciphertextKey, "dir.c9r")
			_ = s.del(folder + "name.c9s")
		}
	}
	childPrefix, err := s.cryptor.dirPrefix(n.dirID)
	if err != nil {
		return err
	}
	_ = s.del(childPrefix + "dirid.c9r")
	// Other spellings of the same folder name: the same folder ID loses only its
	// marker; a different folder hidden under the name goes too when recursive.
	for _, sh := range n.shadows {
		switch {
		case sh.kind != nodeDir:
		case sh.dirID == n.dirID:
			_ = s.deleteEntryObjects(sh)
		case recursive:
			sh.shadows = nil
			if err := s.deleteDirectory(sh, true); err != nil {
				return err
			}
		}
	}
	return nil
}

// Rename moves a cleartext file or directory, replacing an existing target file
// (or empty target directory) like rename(2). Files are moved by copying their
// ciphertext to the new encrypted name (content encryption does not depend on the
// name), directories by moving only their dir.c9r, so children are untouched.
// Fail-closed: the new object is written before the old one is deleted.
func (s *Session) Rename(oldPath, newPath string) error {
	return s.rename(oldPath, newPath, false)
}

// RenameNoReplace is Rename that fails with ErrExists when newPath exists.
func (s *Session) RenameNoReplace(oldPath, newPath string) error {
	return s.rename(oldPath, newPath, true)
}

type cipherLoc struct {
	encName      string
	shortened    bool
	parentPrefix string
	folder       string // <parent>/<name>.c9r/ or <parent>/<hash>.c9s/
}

func (l cipherLoc) fileKey() string {
	if l.shortened {
		return l.folder + "contents.c9r"
	}
	return l.parentPrefix + l.encName
}

func (s *Session) locate(parentDirID, name string) (cipherLoc, error) {
	encName, err := s.cryptor.EncryptFileName(name, parentDirID)
	if err != nil {
		return cipherLoc{}, err
	}
	parentPrefix, err := s.cryptor.dirPrefix(parentDirID)
	if err != nil {
		return cipherLoc{}, err
	}
	loc := cipherLoc{encName: encName, parentPrefix: parentPrefix}
	display := encName
	if len(encName) > s.shorteningThresh {
		loc.shortened = true
		display = ShortenedName(encName)
	}
	loc.folder = parentPrefix + display + "/"
	return loc, nil
}

// dirIDOf resolves an existing directory path to its dir ID ("" is the root).
func (s *Session) dirIDOf(parts []string) (string, error) {
	if len(parts) == 0 {
		return "", nil
	}
	p := "/" + strings.Join(parts, "/")
	n, err := s.resolve(p)
	if err != nil {
		return "", err
	}
	if n.kind != nodeDir || n.dirID == "" {
		return "", fmt.Errorf("%w: %s", ErrNotDir, p)
	}
	return n.dirID, nil
}

func (s *Session) rename(oldPath, newPath string, noReplace bool) error {
	oldPath = normalizePath(oldPath)
	newPath = normalizePath(newPath)
	if oldPath == "/" || newPath == "/" {
		return fmt.Errorf("%w: cannot rename the root", ErrInvalid)
	}
	if oldPath == newPath {
		return nil
	}
	if strings.HasPrefix(newPath, oldPath+"/") {
		return fmt.Errorf("%w: cannot move %s into itself", ErrInvalid, oldPath)
	}
	src, err := s.resolve(oldPath)
	if err != nil {
		return err
	}
	newParts := splitPath(newPath)
	newName := newParts[len(newParts)-1]
	newParentID, err := s.dirIDOf(newParts[:len(newParts)-1])
	if err != nil {
		return err
	}
	dst, derr := s.resolve(newPath)
	exists := derr == nil
	if derr != nil && !errors.Is(derr, errNotFound) {
		return derr
	}
	if exists {
		if noReplace {
			return fmt.Errorf("%w: %s", ErrExists, newPath)
		}
		switch {
		case src.kind == nodeDir && dst.kind != nodeDir:
			return fmt.Errorf("%w: %s", ErrNotDir, newPath)
		case src.kind != nodeDir && dst.kind == nodeDir:
			return fmt.Errorf("%w: %s", ErrIsDir, newPath)
		case src.kind == nodeDir:
			children, err := s.listDir(dst.dirID)
			if err != nil {
				return err
			}
			if len(children) > 0 {
				return fmt.Errorf("%w: %s", ErrNotEmpty, newPath)
			}
		}
	}
	loc, err := s.locate(newParentID, newName)
	if err != nil {
		return err
	}
	switch src.kind {
	case nodeFile:
		target := loc.fileKey()
		if exists {
			target = dst.ciphertextKey // the stored key (padded or not)
		} else if loc.shortened {
			if err := s.put(loc.folder+"name.c9s", []byte(loc.encName)); err != nil {
				return err
			}
		}
		if target == src.ciphertextKey {
			return nil
		}
		// Server-side copy when the store can (one PUT, atomic on S3), else get+put.
		if err := s.copyKey(src.ciphertextKey, target); err != nil {
			return err
		}
		if exists {
			for _, sh := range dst.shadows {
				if sh.kind != nodeDir {
					_ = s.deleteEntryObjects(sh)
				}
			}
		}
		src.shadows = filterShadows(src.shadows, func(sh node) bool { return sh.ciphertextKey != target })
		return s.deleteFileNode(src)
	case nodeDir:
		if exists {
			if err := s.deleteDirectory(dst, false); err != nil {
				return err
			}
		}
		dirData, err := s.store.Get(src.ciphertextKey)
		if err != nil {
			return err
		}
		if loc.shortened {
			if err := s.put(loc.folder+"name.c9s", []byte(loc.encName)); err != nil {
				return err
			}
		}
		if err := s.put(loc.folder+"dir.c9r", dirData); err != nil {
			return err
		}
		if loc.folder+"dir.c9r" == src.ciphertextKey {
			return nil
		}
		if err := s.deleteEntryObjects(src); err != nil {
			return err
		}
		// The same folder under its other spelling moves along; a different
		// folder hidden under the same name stays where it was.
		for _, sh := range src.shadows {
			if sh.kind == nodeDir && sh.dirID == src.dirID && sh.ciphertextKey != loc.folder+"dir.c9r" {
				_ = s.deleteEntryObjects(sh)
			}
		}
		return nil
	default:
		return fmt.Errorf("%w: cannot rename %s", ErrInvalid, oldPath)
	}
}

func filterShadows(in []node, keep func(node) bool) []node {
	var out []node
	for _, n := range in {
		if keep(n) {
			out = append(out, n)
		}
	}
	return out
}
