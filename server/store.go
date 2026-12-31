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
	highPrefix         = "h-"
	fetchBatchMessages = 8
	// Space kept free for text and control packets when normal file chunks fill a mailbox.
	priorityReserveMessages = 500
	priorityReserveBytes    = 8 << 20
)

type Message struct {
	Created time.Time
	Data    []byte
}

// Store keeps opaque messages in one folder per mailbox directly under dir.
// The server only stores a SHA-256 hash of each mailbox read key.
type Store struct {
	dir               string
	ttl               time.Duration
	maxMessages       int
	maxBytes          int64
	normalMaxMessages int
	normalMaxBytes    int64
	maxPacket         int64
	now               func() time.Time

	mu sync.Mutex
}

// normalMailboxLimits leaves a small reserve inside the mailbox limits for
// high-priority messages. Normal file chunks cannot use this reserve.
func normalMailboxLimits(maxMessages int, maxBytes int64) (int, int64) {
	normalMessages := maxMessages
	if maxMessages >= 10 {
		reserve := priorityReserveMessages
		if reserve > maxMessages/10 {
			reserve = maxMessages / 10
		}
		normalMessages = maxMessages - reserve
	}
	normalBytes := maxBytes
	if maxBytes >= 1<<20 {
		reserve := int64(priorityReserveBytes)
		if reserve > maxBytes/10 {
			reserve = maxBytes / 10
		}
		normalBytes = maxBytes - reserve
	}
	if normalMessages < 1 {
		normalMessages = maxMessages
	}
	if normalBytes < 1 {
		normalBytes = maxBytes
	}
	return normalMessages, normalBytes
}

func isMessageName(name string) bool {
	return strings.HasPrefix(name, msgPrefix) || strings.HasPrefix(name, highPrefix)
}

func messageSortKey(name string) string {
	if len(name) > 2 && isMessageName(name) {
		return name[2:]
	}
	return name
}

func NewStore(dir string, ttl time.Duration, maxMessages int, maxBytes int64) (*Store, error) {
	oldRoot := filepath.Join(dir, "mailboxes")
	if st, err := os.Stat(oldRoot); err == nil && st.IsDir() {
		return nil, fmt.Errorf("%s has an old mailboxes folder; move its folders into %s or run install.sh", oldRoot, dir)
	}
	if err := os.MkdirAll(dir, 0o700); err != nil {
		return nil, err
	}
	normalMessages, normalBytes := normalMailboxLimits(maxMessages, maxBytes)
	return &Store{
		dir:               dir,
		ttl:               ttl,
		maxMessages:       maxMessages,
		maxBytes:          maxBytes,
		normalMaxMessages: normalMessages,
		normalMaxBytes:    normalBytes,
		now:               time.Now,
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

// Deposit stores one opaque normal-priority packet. Anyone who knows the mailbox ID may deposit.
func (s *Store) Deposit(id string, data []byte) (time.Time, error) {
	return s.DepositWithPriority(id, data, false)
}

// DepositWithPriority stores one opaque packet. High-priority packets can use
// the mailbox reserve that normal file chunks cannot use.
func (s *Store) DepositWithPriority(id string, data []byte, highPriority bool) (time.Time, error) {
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
		if !isMessageName(e.Name()) {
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
	limitMessages := s.normalMaxMessages
	limitBytes := s.normalMaxBytes
	if highPriority {
		limitMessages = s.maxMessages
		limitBytes = s.maxBytes
	}
	if count >= limitMessages || total+int64(len(data)) > limitBytes {
		return time.Time{}, errFull
	}
	var r [4]byte
	if _, err := rand.Read(r[:]); err != nil {
		return time.Time{}, err
	}
	prefix := msgPrefix
	if highPriority {
		prefix = highPrefix
	}
	name := fmt.Sprintf("%s%d-%s.bin", prefix, now.UnixNano(), hex.EncodeToString(r[:]))
	if err := writeFileAtomic(filepath.Join(dir, name), data); err != nil {
		return time.Time{}, err
	}
	return now, nil
}

// Fetch returns all unexpired messages in arrival order and deletes them.
func (s *Store) Fetch(id string, readKey []byte) ([]Message, error) {
	return s.FetchWithPriority(id, readKey, false)
}

// FetchWithPriority returns all unexpired messages for a mailbox and deletes
// them. With prioritize set, high-priority packets come first. Without it,
// packets keep arrival order so older clients stay compatible.
func (s *Store) FetchWithPriority(id string, readKey []byte, prioritize bool) ([]Message, error) {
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
	sort.Slice(entries, func(i, j int) bool {
		ni, nj := entries[i].Name(), entries[j].Name()
		if prioritize {
			hi := strings.HasPrefix(ni, highPrefix)
			hj := strings.HasPrefix(nj, highPrefix)
			if hi != hj {
				return hi
			}
		}
		return messageSortKey(ni) < messageSortKey(nj)
	})
	out := []Message{}
	for _, e := range entries {
		if !isMessageName(e.Name()) {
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
			if !isMessageName(e.Name()) {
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
