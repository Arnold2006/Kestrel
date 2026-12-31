package main

import (
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"errors"
	"io"
	"net/http"
	"strings"
	"time"
)

const (
	readKeyHeader  = "X-Kestrel-Read-Key"
	priorityHeader = "X-Kestrel-Priority"
	onlineWindow   = 120 * time.Second
	maxCreateBody  = 1024
)

type Server struct {
	cfg   Config
	store *Store
}

func NewServer(cfg Config, store *Store) *Server {
	return &Server{cfg: cfg, store: store}
}

func (s *Server) Handler() http.Handler {
	mux := http.NewServeMux()
	mux.HandleFunc("GET /healthz", func(w http.ResponseWriter, r *http.Request) {
		w.Header().Set("Content-Type", "text/plain; charset=utf-8")
		_, _ = io.WriteString(w, "ok\n")
	})
	mux.HandleFunc("PUT /v1/mailboxes/{id}", s.handleCreateMailbox)
	mux.HandleFunc("POST /v1/mailboxes/{id}/messages", s.handleDeposit)
	mux.HandleFunc("GET /v1/mailboxes/{id}/messages", s.handleFetch)
	mux.HandleFunc("POST /v1/mailboxes/{id}/heartbeat", s.handleHeartbeat)
	mux.HandleFunc("GET /v1/mailboxes/{id}/status", s.handleStatus)
	return mux
}

func writeJSON(w http.ResponseWriter, code int, v any) {
	w.Header().Set("Content-Type", "application/json")
	w.Header().Set("Cache-Control", "no-store")
	w.WriteHeader(code)
	_ = json.NewEncoder(w).Encode(v)
}

func writeErr(w http.ResponseWriter, code int, msg string) {
	writeJSON(w, code, map[string]string{"error": msg})
}

func normID(s string) (string, bool) {
	if len(s) != 64 {
		return "", false
	}
	s = strings.ToLower(s)
	if _, err := hex.DecodeString(s); err != nil {
		return "", false
	}
	return s, true
}

func parseReadKey(s string) ([]byte, bool) {
	s = strings.TrimSpace(s)
	if len(s) != 64 {
		return nil, false
	}
	key, err := hex.DecodeString(s)
	if err != nil || len(key) != 32 {
		return nil, false
	}
	return key, true
}

func readKeyFromRequest(r *http.Request) ([]byte, bool) {
	return parseReadKey(r.Header.Get(readKeyHeader))
}

func writeStoreErr(w http.ResponseWriter, err error) {
	switch {
	case errors.Is(err, errNotFound):
		writeErr(w, http.StatusNotFound, "mailbox not found")
	case errors.Is(err, errExists):
		writeErr(w, http.StatusConflict, "mailbox exists")
	case errors.Is(err, errBadAuth):
		writeErr(w, http.StatusUnauthorized, "bad read key")
	case errors.Is(err, errFull):
		writeErr(w, http.StatusInsufficientStorage, "mailbox is full")
	case errors.Is(err, errTooBig):
		writeErr(w, http.StatusRequestEntityTooLarge, "message too big")
	case errors.Is(err, errEmpty):
		writeErr(w, http.StatusBadRequest, "empty message")
	default:
		writeErr(w, http.StatusInternalServerError, "internal error")
	}
}

func (s *Server) handleCreateMailbox(w http.ResponseWriter, r *http.Request) {
	id, ok := normID(r.PathValue("id"))
	if !ok {
		writeErr(w, http.StatusBadRequest, "id must be 64 hex characters")
		return
	}
	r.Body = http.MaxBytesReader(w, r.Body, maxCreateBody)
	var body struct {
		ReadKey string `json:"read_key"`
	}
	if err := json.NewDecoder(r.Body).Decode(&body); err != nil {
		writeErr(w, http.StatusBadRequest, "bad json")
		return
	}
	key, ok := parseReadKey(body.ReadKey)
	if !ok {
		writeErr(w, http.StatusBadRequest, "read_key must be 64 hex characters")
		return
	}
	hash := sha256.Sum256(key)
	if err := s.store.CreateMailbox(id, hash); err != nil {
		writeStoreErr(w, err)
		return
	}
	writeJSON(w, http.StatusCreated, map[string]bool{"ok": true})
}

func (s *Server) handleDeposit(w http.ResponseWriter, r *http.Request) {
	id, ok := normID(r.PathValue("id"))
	if !ok {
		writeErr(w, http.StatusBadRequest, "id must be 64 hex characters")
		return
	}
	limit := s.cfg.MaxPacketBytes + 1
	data, err := io.ReadAll(http.MaxBytesReader(w, r.Body, limit))
	if err != nil {
		var mbe *http.MaxBytesError
		if errors.As(err, &mbe) {
			writeErr(w, http.StatusRequestEntityTooLarge, "message too big")
			return
		}
		writeErr(w, http.StatusBadRequest, "cannot read body")
		return
	}
	highPriority := strings.EqualFold(strings.TrimSpace(r.Header.Get(priorityHeader)), "high")
	created, err := s.store.DepositWithPriority(id, data, highPriority)
	if err != nil {
		writeStoreErr(w, err)
		return
	}
	writeJSON(w, http.StatusCreated, map[string]int64{"created": created.Unix()})
}

func (s *Server) handleFetch(w http.ResponseWriter, r *http.Request) {
	id, ok := normID(r.PathValue("id"))
	if !ok {
		writeErr(w, http.StatusBadRequest, "id must be 64 hex characters")
		return
	}
	key, ok := readKeyFromRequest(r)
	if !ok {
		writeErr(w, http.StatusUnauthorized, "bad read key")
		return
	}
	prioritize := strings.EqualFold(strings.TrimSpace(r.Header.Get(priorityHeader)), "high")
	msgs, err := s.store.FetchWithPriority(id, key, prioritize)
	if err != nil {
		writeStoreErr(w, err)
		return
	}
	type outMsg struct {
		Created int64  `json:"created"`
		Data    string `json:"data"`
	}
	resp := struct {
		Messages []outMsg `json:"messages"`
	}{Messages: make([]outMsg, 0, len(msgs))}
	for _, m := range msgs {
		resp.Messages = append(resp.Messages, outMsg{
			Created: m.Created.Unix(),
			Data:    base64.StdEncoding.EncodeToString(m.Data),
		})
	}
	writeJSON(w, http.StatusOK, resp)
}

func (s *Server) handleHeartbeat(w http.ResponseWriter, r *http.Request) {
	id, ok := normID(r.PathValue("id"))
	if !ok {
		writeErr(w, http.StatusBadRequest, "id must be 64 hex characters")
		return
	}
	key, ok := readKeyFromRequest(r)
	if !ok {
		writeErr(w, http.StatusUnauthorized, "bad read key")
		return
	}
	if err := s.store.Heartbeat(id, key); err != nil {
		writeStoreErr(w, err)
		return
	}
	w.WriteHeader(http.StatusNoContent)
}

func (s *Server) handleStatus(w http.ResponseWriter, r *http.Request) {
	id, ok := normID(r.PathValue("id"))
	if !ok {
		writeErr(w, http.StatusBadRequest, "id must be 64 hex characters")
		return
	}
	last, has, err := s.store.LastSeen(id)
	if err != nil {
		writeStoreErr(w, err)
		return
	}
	resp := map[string]any{"online": false}
	if has {
		resp["last_seen"] = last.Unix()
		resp["online"] = s.store.now().Sub(last) <= onlineWindow
	}
	writeJSON(w, http.StatusOK, resp)
}
