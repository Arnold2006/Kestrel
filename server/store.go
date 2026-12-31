package main

import (
	"crypto/rand"
	"crypto/sha256"
	"crypto/subtle"
	"encoding/hex"
	"errors"
	"fmt"
	"os"
	"path/filepath"
	"sort"
	"strconv"
	"strings"
	"sync"
	"time"
)

var (
	errExists     = errors.New("mailbox exists")
	errNotFound   = errors.New("mailbox not found")
	errBadAuth    = errors.New("bad read key")
	errFull       = errors.New("mailbox is full")
	errTooBig     = errors.New("message too big")
	errEmpty      = errors.New("empty message")
	errBadRequest = errors.New("bad request")
)

const (
	authFile           = "read_key.sha256"
	heartbeatFile      = "heartbeat"
	msgPrefix          = "m-"
	fetchBatchMessages = 8
)

type Message struct {
	Created time.Time
	Data    []byte
}

// Store keeps opaque messages in one folder per mailbox directly under dir.
// The server only stores a SHA-256 hash of each mailbox read key.
type Store struct {
	dir         string
	ttl         time.Duration
	maxMessages int
	maxBytes    int64
	maxPacket   int64
	now         func() time.Time

	mu sync.Mutex
}

func NewStore(dir string, ttl time.Duration, maxMessages int, maxBytes int64) (*Store, error) {
	oldRoot := filepath.Join(dir, "mailboxes")
	if st, err := os.Stat(oldRoot); err == nil && st.IsDir() {
		return nil, fmt.Errorf("%s has an old mailboxes folder; move its folders into %s or run install.sh", oldRoot, dir)
	}
	if err := os.MkdirAll(dir, 0o700); err != nil {
		return nil, err
	}
	return &Store{
		dir:         dir,
		ttl:         ttl,
		maxMessages: maxMessages,
		maxBytes:    maxBytes,
		now:         time.Now,
	}, nil
}

func (s *Store) mailboxDir(id string) string {
	return filepath.Join(s.dir, id)
}

func (s *Store) mailboxExists(id string) bool {
	st, err := os.Stat(s.mailboxDir(id))
	return err == nil && st.IsDir()
}

func writeFileAtomic(path string, data []byte) error {
	dir := filepath.Dir(path)
	f, err := os.CreateTemp(dir, ".tmp-*")
	if err != nil {
		return err
	}
	tmp := f.Name()
	ok := false
	defer func() {
		if !ok {
			f.Close()
			os.Remove(tmp)
		}
	}()
	if err := f.Chmod(0o600); err != nil {
		return err
	}
	if _, err := f.Write(data); err != nil {
		return err
	}
	if err := f.Close(); err != nil {
		return err
	}
	if err := os.Rename(tmp, path); err != nil {
		return err
	}
	ok = true
	return nil
}

// CreateMailbox creates a mailbox. readKeyHash is SHA-256(readKey).
func (s *Store) CreateMailbox(id string, readKeyHash [32]byte) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	if s.mailboxExists(id) {
		return errExists
	}
	dir := s.mailboxDir(id)
	if err := os.MkdirAll(dir, 0o700); err != nil {
		return err
	}
	return writeFileAtomic(filepath.Join(dir, authFile), []byte(hex.EncodeToString(readKeyHash[:])+"\n"))
}

func (s *Store) checkAuth(id string, readKey []byte) error {
	b, err := os.ReadFile(filepath.Join(s.mailboxDir(id), authFile))
	if err != nil {
		return err
	}
	want, err := hex.DecodeString(strings.TrimSpace(string(b)))
	if err != nil || len(want) != sha256.Size {
		return errBadAuth
	}
	got := sha256.Sum256(readKey)
	if subtle.ConstantTimeCompare(want, got[:]) != 1 {
		return errBadAuth
	}
	return nil
}

// Deposit stores one opaque packet. Anyone who knows the mailbox ID may deposit.
func (s *Store) Deposit(id string, data []byte) (time.Time, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if !s.mailboxExists(id) {
		return time.Time{}, errNotFound
	}
	if len(data) == 0 {
		return time.Time{}, errEmpty
	}
	if s.maxPacket > 0 && int64(len(data)) > s.maxPacket {
		return time.Time{}, errTooBig
	}
	dir := s.mailboxDir(id)
	now := s.now()
	entries, err := os.ReadDir(dir)
	if err != nil {
		return time.Time{}, err
	}
	count := 0
	var total int64
	for _, e := range entries {
		if !strings.HasPrefix(e.Name(), msgPrefix) {
			continue
		}
		info, err := e.Info()
		if err != nil {
			continue
		}
		if now.Sub(info.ModTime()) > s.ttl {
			_ = os.Remove(filepath.Join(dir, e.Name()))
			continue
		}
		count++
		total += info.Size()
	}
	if count >= s.maxMessages || total+int64(len(data)) > s.maxBytes {
		return time.Time{}, errFull
	}
	var r [4]byte
	if _, err := rand.Read(r[:]); err != nil {
		return time.Time{}, err
	}
	name := fmt.Sprintf("%s%d-%s.bin", msgPrefix, now.UnixNano(), hex.EncodeToString(r[:]))
	if err := writeFileAtomic(filepath.Join(dir, name), data); err != nil {
		return time.Time{}, err
	}
	return now, nil
}

// Fetch returns all unexpired messages for a mailbox and deletes them.
func (s *Store) Fetch(id string, readKey []byte) ([]Message, error) {
	s.mu.Lock()
	defer s.mu.Unlock()
	if !s.mailboxExists(id) {
		return nil, errNotFound
	}
	if err := s.checkAuth(id, readKey); err != nil {
		return nil, err
	}
	dir := s.mailboxDir(id)
	entries, err := os.ReadDir(dir)
	if err != nil {
		return nil, err
	}
	now := s.now()
	sort.Slice(entries, func(i, j int) bool { return entries[i].Name() < entries[j].Name() })
	out := []Message{}
	for _, e := range entries {
		if !strings.HasPrefix(e.Name(), msgPrefix) {
			continue
		}
		p := filepath.Join(dir, e.Name())
		info, err := e.Info()
		if err != nil {
			continue
		}
		if now.Sub(info.ModTime()) > s.ttl {
			_ = os.Remove(p)
			continue
		}
		data, err := os.ReadFile(p)
		if err != nil {
			continue
		}
		if err := os.Remove(p); err != nil {
			return nil, err
		}
		out = append(out, Message{Created: info.ModTime(), Data: data})
		if len(out) >= fetchBatchMessages {
			break
		}
	}
	return out, nil
}

// Heartbeat records that the mailbox owner was online now.
func (s *Store) Heartbeat(id string, readKey []byte) error {
	s.mu.Lock()
	defer s.mu.Unlock()
	if !s.mailboxExists(id) {
		return errNotFound
	}
	if err := s.checkAuth(id, readKey); err != nil {
		return err
	}
	ts := strconv.FormatInt(s.now().Unix(), 10) + "\n"
	return writeFileAtomic(filepath.Join(s.mailboxDir(id), heartbeatFile), []byte(ts))
}

// LastSeen returns the last heartbeat time, if any.
func (s *Store) LastSeen(id string) (time.Time, bool, error) {
	if !s.mailboxExists(id) {
		return time.Time{}, false, errNotFound
	}
	b, err := os.ReadFile(filepath.Join(s.mailboxDir(id), heartbeatFile))
	if err != nil {
		if os.IsNotExist(err) {
			return time.Time{}, false, nil
		}
		return time.Time{}, false, err
	}
	n, err := strconv.ParseInt(strings.TrimSpace(string(b)), 10, 64)
	if err != nil {
		return time.Time{}, false, nil
	}
	return time.Unix(n, 0).UTC(), true, nil
}

// Cleanup removes expired messages from all mailboxes.
func (s *Store) Cleanup() {
	s.mu.Lock()
	defer s.mu.Unlock()
	root := s.dir
	boxes, err := os.ReadDir(root)
	if err != nil {
		return
	}
	now := s.now()
	for _, b := range boxes {
		if !b.IsDir() {
			continue
		}
		dir := filepath.Join(root, b.Name())
		entries, err := os.ReadDir(dir)
		if err != nil {
			continue
		}
		for _, e := range entries {
			if !strings.HasPrefix(e.Name(), msgPrefix) {
				continue
			}
			info, err := e.Info()
			if err != nil {
				continue
			}
			if now.Sub(info.ModTime()) > s.ttl {
				_ = os.Remove(filepath.Join(dir, e.Name()))
			}
		}
	}
}
