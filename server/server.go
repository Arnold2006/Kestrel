package main

import (
	"crypto/ed25519"
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"errors"
	"io"
	"math/big"
	"net/http"
	"strconv"
	"strings"
	"time"
)

const (
	readKeyHeader   = "X-Kestrel-Read-Key"
	priorityHeader  = "X-Kestrel-Priority"
	senderHeader    = "X-Kestrel-Sender"
	signatureHeader = "X-Kestrel-Signature"
	onlineWindow    = 120 * time.Second
	maxCreateBody   = 1024
)

type Server struct {
	cfg     Config
	store   *Store
	limiter *rateLimiter
}

func NewServer(cfg Config, store *Store) *Server {
	return &Server{cfg: cfg, store: store, limiter: newRateLimiter(cfg)}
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

// depositSignText is the exact text a client signs for one deposit. The
// client builds the same text with its rate key.
func depositSignText(id string, highPriority bool, body []byte) []byte {
	priority := "normal"
	if highPriority {
		priority = "high"
	}
	sum := sha256.Sum256(body)
	return []byte("kestrel-deposit-v1\n" + id + "\n" + priority + "\n" + hex.EncodeToString(sum[:]))
}

// ed25519P is the field prime 2^255 - 19.
var ed25519P = func() *big.Int {
	p := new(big.Int).Lsh(big.NewInt(1), 255)
	return p.Sub(p, big.NewInt(19))
}()

// ed25519SmallOrderY holds the y-coordinates modulo p of the eight points
// with order 1, 2, 4 or 8 on edwards25519. The values are little-endian
// encodings with the sign bit clear.
var ed25519SmallOrderY = func() [5]*big.Int {
	le := []string{
		"0000000000000000000000000000000000000000000000000000000000000000",
		"0100000000000000000000000000000000000000000000000000000000000000",
		"26e8958fc2b227b045c3f489f2ef98f0d5dfac05d3c63339b13802886d53fc05",
		"c7176a703d4dd84fba3c0b760d10670f2a2053fa2c39ccc64ec7fd7792ac037a",
		"ecffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f",
	}
	var out [5]*big.Int
	for i, s := range le {
		b, err := hex.DecodeString(s)
		if err != nil {
			panic(err)
		}
		for j, k := 0, len(b)-1; j < k; j, k = j+1, k-1 {
			b[j], b[k] = b[k], b[j]
		}
		out[i] = new(big.Int).SetBytes(b)
	}
	return out
}()

// isSmallOrderEd25519 reports whether enc is the encoding of a small-order
// point. Go's crypto/ed25519.Verify accepts such points in some signatures,
// for example an all-zero sender key and signature, so the server rejects
// them before calling Verify. The sign bit does not change the order, and
// non-canonical y values are reduced modulo p as crypto/ed25519 does.
func isSmallOrderEd25519(enc []byte) bool {
	if len(enc) != ed25519.PublicKeySize {
		return false
	}
	var be [32]byte
	for i := 0; i < 32; i++ {
		be[31-i] = enc[i]
	}
	be[0] &= 0x7f
	y := new(big.Int).SetBytes(be[:])
	y.Mod(y, ed25519P)
	for _, sy := range ed25519SmallOrderY {
		if y.Cmp(sy) == 0 {
			return true
		}
	}
	return false
}

// verifySender checks the optional deposit signature headers. It returns the
// sender rate public key as lowercase hex, or "" for an unsigned deposit.
// ok is false when the headers are present but not valid.
func verifySender(r *http.Request, id string, highPriority bool, body []byte) (senderHex string, ok bool) {
	sender := strings.TrimSpace(r.Header.Get(senderHeader))
	sigHex := strings.TrimSpace(r.Header.Get(signatureHeader))
	if sender == "" && sigHex == "" {
		return "", true
	}
	if len(sender) != 64 || len(sigHex) != 128 {
		return "", false
	}
	pub, err := hex.DecodeString(sender)
	if err != nil || len(pub) != ed25519.PublicKeySize {
		return "", false
	}
	sig, err := hex.DecodeString(sigHex)
	if err != nil || len(sig) != ed25519.SignatureSize {
		return "", false
	}
	if isSmallOrderEd25519(pub) || isSmallOrderEd25519(sig[:ed25519.PublicKeySize]) {
		return "", false
	}
	if !ed25519.Verify(ed25519.PublicKey(pub), depositSignText(id, highPriority, body), sig) {
		return "", false
	}
	return hex.EncodeToString(pub), true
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
	senderHex, sigOK := verifySender(r, id, highPriority, data)
	if !sigOK {
		writeErr(w, http.StatusUnauthorized, "bad sender signature")
		return
	}
	if senderHex == "" && !s.cfg.AllowUnsignedDeposits {
		writeErr(w, http.StatusUnauthorized, "sender signature required")
		return
	}
	reservation, retryAfter := s.limiter.reserve(senderHex, id, int64(len(data)))
	if reservation == nil {
		w.Header().Set("Retry-After", strconv.FormatInt(retryAfter, 10))
		writeErr(w, http.StatusTooManyRequests, "rate limit exceeded")
		return
	}
	created, err := s.store.DepositWithPriority(id, data, highPriority)
	if err != nil {
		reservation.Refund()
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
