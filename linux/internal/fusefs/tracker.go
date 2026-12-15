package fusefs

import "sync"

// Tracker follows uploads of one mount: writes in flight, buffers that have not
// reached the vault (never flushed, or the fail-closed Put failed), and every
// cached cleartext buffer, so "remove when locked" can wait, retry, keep unsynced
// data, and wipe what stays in memory. All methods are safe on a nil Tracker.
type Tracker struct {
	mu       sync.Mutex
	inFlight int
	dirty    map[*openFile]struct{}
	nodes    []*fileNode
}

// NewTracker returns an empty tracker.
func NewTracker() *Tracker { return &Tracker{dirty: map[*openFile]struct{}{}} }

func (t *Tracker) begin() {
	if t == nil {
		return
	}
	t.mu.Lock()
	t.inFlight++
	t.mu.Unlock()
}

func (t *Tracker) end() {
	if t == nil {
		return
	}
	t.mu.Lock()
	t.inFlight--
	t.mu.Unlock()
}

func (t *Tracker) markDirty(of *openFile) {
	if t == nil || of == nil {
		return
	}
	t.mu.Lock()
	t.dirty[of] = struct{}{}
	t.mu.Unlock()
}

func (t *Tracker) clearDirty(of *openFile) {
	if t == nil {
		return
	}
	t.mu.Lock()
	delete(t.dirty, of)
	t.mu.Unlock()
}

func (t *Tracker) addNode(n *fileNode) {
	if t == nil || n == nil {
		return
	}
	t.mu.Lock()
	t.nodes = append(t.nodes, n)
	t.mu.Unlock()
}

func (t *Tracker) dirtyList() []*openFile {
	t.mu.Lock()
	defer t.mu.Unlock()
	out := make([]*openFile, 0, len(t.dirty))
	for of := range t.dirty {
		out = append(out, of)
	}
	return out
}

// InFlight is the number of uploads running right now.
func (t *Tracker) InFlight() int {
	if t == nil {
		return 0
	}
	t.mu.Lock()
	defer t.mu.Unlock()
	return t.inFlight
}

// Pending counts changes that have not reached the vault yet (in flight + unsynced files).
func (t *Tracker) Pending() int {
	if t == nil {
		return 0
	}
	t.mu.Lock()
	defer t.mu.Unlock()
	return t.inFlight + len(t.dirty)
}

// RetryDirty pushes unsynced buffers again (fail-closed Put). Returns how many succeeded.
func (t *Tracker) RetryDirty() int {
	if t == nil {
		return 0
	}
	ok := 0
	for _, of := range t.dirtyList() {
		if of.node == nil {
			continue
		}
		if of.node.commit(of) == 0 {
			ok++
		}
	}
	return ok
}

// Unsynced returns a copy of every buffer that has not reached the vault, by
// cleartext vault path (the newest buffer wins when a file was opened twice).
func (t *Tracker) Unsynced() map[string][]byte {
	out := map[string][]byte{}
	if t == nil {
		return out
	}
	for _, of := range t.dirtyList() {
		of.mu.Lock()
		if of.dirty && of.node != nil {
			if p, ok := of.node.path(); ok {
				out[p] = append([]byte(nil), of.data...)
			}
		}
		of.mu.Unlock()
	}
	return out
}

// ForgetUnsynced drops the unsynced list (after its data was saved elsewhere).
func (t *Tracker) ForgetUnsynced() {
	if t == nil {
		return
	}
	t.mu.Lock()
	t.dirty = map[*openFile]struct{}{}
	t.mu.Unlock()
}

// WipeCaches zeroes and drops every cached cleartext buffer of this mount.
func (t *Tracker) WipeCaches() {
	if t == nil {
		return
	}
	t.mu.Lock()
	nodes := append([]*fileNode(nil), t.nodes...)
	dirty := make([]*openFile, 0, len(t.dirty))
	for of := range t.dirty {
		dirty = append(dirty, of)
	}
	t.nodes = nil
	t.mu.Unlock()
	for _, n := range nodes {
		n.mu.Lock()
		zero(n.data)
		n.data = nil
		n.loaded = false
		n.mu.Unlock()
	}
	for _, of := range dirty {
		of.mu.Lock()
		zero(of.data)
		of.data = nil
		of.mu.Unlock()
	}
}

func zero(b []byte) {
	for i := range b {
		b[i] = 0
	}
}
