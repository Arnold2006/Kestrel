package main

import (
	"bytes"
	"crypto/ed25519"
	"crypto/sha512"
	"encoding/hex"
	"math/big"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"strings"
	"testing"
	"time"
)

func testServerWithConfig(t *testing.T, edit func(*Config)) (*Server, *Store, *httptest.Server) {
	t.Helper()
	cfg := defaultConfig()
	cfg.DataDir = t.TempDir()
	if edit != nil {
		edit(&cfg)
	}
	if err := cfg.validate(); err != nil {
		t.Fatal(err)
	}
	store, err := NewStore(cfg.DataDir, time.Hour, cfg.MaxMessagesPerMailbox, cfg.MaxMailboxBytes)
	if err != nil {
		t.Fatal(err)
	}
	store.maxPacket = cfg.MaxPacketBytes
	srv := NewServer(cfg, store)
	ts := httptest.NewServer(srv.Handler())
	t.Cleanup(ts.Close)
	return srv, store, ts
}

func disableRateLimits(cfg *Config) {
	cfg.RateSenderMailboxPacketsPerMin = 0
	cfg.RateSenderMailboxBytesPerMin = 0
	cfg.RateSenderTotalPacketsPerMin = 0
	cfg.RateSenderTotalBytesPerMin = 0
	cfg.RateUnsignedMailboxPacketsPerMin = 0
	cfg.RateUnsignedMailboxBytesPerMin = 0
	cfg.RateGlobalPacketsPerMin = 0
	cfg.RateGlobalBytesPerMin = 0
}

type testRateKey struct {
	pub  ed25519.PublicKey
	priv ed25519.PrivateKey
}

func newTestRateKey(seed byte) testRateKey {
	priv := ed25519.NewKeyFromSeed(bytes.Repeat([]byte{seed}, ed25519.SeedSize))
	return testRateKey{pub: priv.Public().(ed25519.PublicKey), priv: priv}
}

func signedDepositHeaders(k testRateKey, id string, highPriority bool, body []byte) map[string]string {
	h := map[string]string{
		senderHeader:    hex.EncodeToString(k.pub),
		signatureHeader: hex.EncodeToString(ed25519.Sign(k.priv, depositSignText(id, highPriority, body))),
	}
	if highPriority {
		h[priorityHeader] = "high"
	}
	return h
}

func testMailboxID(seed byte) string {
	return hex.EncodeToString(bytes.Repeat([]byte{seed}, 32))
}

func useFakeLimiterClock(srv *Server) *time.Time {
	now := time.Unix(1700000000, 0).UTC()
	srv.limiter.now = func() time.Time { return now }
	return &now
}

func TestDepositSignTextFormat(t *testing.T) {
	id := strings.Repeat("ab", 32)
	const hashOfABC = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad"
	wantHigh := "kestrel-deposit-v1\n" + id + "\nhigh\n" + hashOfABC
	if got := string(depositSignText(id, true, []byte("abc"))); got != wantHigh {
		t.Fatalf("high sign text:\n got %q\nwant %q", got, wantHigh)
	}
	wantNormal := "kestrel-deposit-v1\n" + id + "\nnormal\n" + hashOfABC
	if got := string(depositSignText(id, false, []byte("abc"))); got != wantNormal {
		t.Fatalf("normal sign text:\n got %q\nwant %q", got, wantNormal)
	}
}

// This vector is also checked by the C# client test. It catches a mismatch
// between the Go and C# signed text or signature format.
func TestDepositSignTextVector(t *testing.T) {
	seed := make([]byte, ed25519.SeedSize)
	for i := range seed {
		seed[i] = byte(i + 1)
	}
	priv := ed25519.NewKeyFromSeed(seed)
	pub := hex.EncodeToString(priv.Public().(ed25519.PublicKey))
	if pub != "79b5562e8fe654f94078b112e8a98ba7901f853ae695bed7e0e3910bad049664" {
		t.Fatalf("unexpected test public key: %s", pub)
	}
	id := strings.Repeat("ab", 32)
	got := hex.EncodeToString(ed25519.Sign(priv, depositSignText(id, true, []byte("abc"))))
	const want = "1e1e03de4070161d680b2438eaca29a34c63a29370d6e3eb1fe783923835289bebc11257de87f7dffe5c76cc44186aa398389a9b4587512478f11c50758fc30b"
	if got != want {
		t.Fatalf("signature:\n got %s\nwant %s", got, want)
	}
}

func TestSignedDepositAndBadSignature(t *testing.T) {
	_, _, ts := testServer(t, time.Hour)
	id := testMailboxID(0x11)
	key := hex.EncodeToString(bytes.Repeat([]byte{0x91}, 32))
	createTestMailbox(t, ts, id, key)
	id2 := testMailboxID(0x12)
	createTestMailbox(t, ts, id2, hex.EncodeToString(bytes.Repeat([]byte{0x92}, 32)))

	sender := newTestRateKey(1)
	other := newTestRateKey(2)
	body := []byte("signed packet")
	url := ts.URL + "/v1/mailboxes/" + id + "/messages"

	resp, _ := doReq(t, "POST", url, body, signedDepositHeaders(sender, id, false, body))
	if resp.StatusCode != http.StatusCreated {
		t.Fatalf("signed deposit: got %d", resp.StatusCode)
	}

	// Changed body bytes with the old signature fail.
	resp, _ = doReq(t, "POST", url, []byte("signed packeT"), signedDepositHeaders(sender, id, false, body))
	if resp.StatusCode != http.StatusUnauthorized {
		t.Fatalf("tampered body: got %d, want 401", resp.StatusCode)
	}
	// A signature from another key under this sender key fails.
	h := signedDepositHeaders(other, id, false, body)
	h[senderHeader] = hex.EncodeToString(sender.pub)
	resp, _ = doReq(t, "POST", url, body, h)
	if resp.StatusCode != http.StatusUnauthorized {
		t.Fatalf("wrong key: got %d, want 401", resp.StatusCode)
	}
	// The signature covers the priority flag.
	h = signedDepositHeaders(sender, id, false, body)
	h[priorityHeader] = "high"
	resp, _ = doReq(t, "POST", url, body, h)
	if resp.StatusCode != http.StatusUnauthorized {
		t.Fatalf("changed priority: got %d, want 401", resp.StatusCode)
	}
	// The signature covers the mailbox ID.
	resp, _ = doReq(t, "POST", ts.URL+"/v1/mailboxes/"+id2+"/messages", body,
		signedDepositHeaders(sender, id, false, body))
	if resp.StatusCode != http.StatusUnauthorized {
		t.Fatalf("other mailbox: got %d, want 401", resp.StatusCode)
	}
	// One header alone or bad hex is an error, not an unsigned deposit.
	resp, _ = doReq(t, "POST", url, body, map[string]string{senderHeader: hex.EncodeToString(sender.pub)})
	if resp.StatusCode != http.StatusUnauthorized {
		t.Fatalf("sender without signature: got %d, want 401", resp.StatusCode)
	}
	resp, _ = doReq(t, "POST", url, body, map[string]string{senderHeader: "zz", signatureHeader: "zz"})
	if resp.StatusCode != http.StatusUnauthorized {
		t.Fatalf("bad hex headers: got %d, want 401", resp.StatusCode)
	}

	// Old clients send no headers. They are accepted by default.
	resp, out := doReq(t, "POST", url, body, nil)
	if resp.StatusCode != http.StatusCreated {
		t.Fatalf("unsigned deposit: got %d", resp.StatusCode)
	}
	if !bytes.Contains(out, []byte(`"created"`)) {
		t.Fatalf("unsigned deposit body: %s", out)
	}

	// Upper-case hex is accepted and maps to the same sender.
	h = signedDepositHeaders(sender, id, true, body)
	h[senderHeader] = strings.ToUpper(h[senderHeader])
	h[signatureHeader] = strings.ToUpper(h[signatureHeader])
	resp, _ = doReq(t, "POST", url, body, h)
	if resp.StatusCode != http.StatusCreated {
		t.Fatalf("upper-case signed high priority: got %d", resp.StatusCode)
	}
}

// identityRTestSignature builds a signature with R = identity and
// S = k*x mod L. It passes crypto/ed25519.Verify but must be rejected by the
// server because R is a small-order point.
func identityRTestSignature(k testRateKey, msg []byte) []byte {
	leBig := func(b []byte) *big.Int {
		rev := make([]byte, len(b))
		for i := range b {
			rev[len(b)-1-i] = b[i]
		}
		return new(big.Int).SetBytes(rev)
	}
	h := sha512.Sum512(k.priv[:ed25519.SeedSize])
	xBytes := append([]byte(nil), h[:32]...)
	xBytes[0] &= 248
	xBytes[31] &= 127
	xBytes[31] |= 64
	x := leBig(xBytes)

	R := make([]byte, 32)
	R[0] = 1
	kh := sha512.New()
	kh.Write(R)
	kh.Write(k.pub)
	kh.Write(msg)
	kScalar := leBig(kh.Sum(nil))
	order, _ := new(big.Int).SetString("7237005577332262213973186563042994240857116359379907606001950938285454250989", 10)
	kScalar.Mod(kScalar, order)
	S := new(big.Int).Mod(new(big.Int).Mul(kScalar, x), order)

	sig := make([]byte, ed25519.SignatureSize)
	copy(sig, R)
	sb := S.Bytes()
	for i := range sb {
		sig[32+i] = sb[len(sb)-1-i]
	}
	return sig
}

func TestSmallOrderSenderKeysAndSignaturesRejected(t *testing.T) {
	_, _, ts := testServer(t, time.Hour)
	id := strings.Repeat("ab", 32)
	auth := createTestMailbox(t, ts, id, hex.EncodeToString(bytes.Repeat([]byte{0x22}, 32)))
	url := ts.URL + "/v1/mailboxes/" + id + "/messages"
	body := []byte("x")

	// The eight points of order 1, 2, 4 and 8 on edwards25519, their sign-bit
	// variants, and non-canonical encodings that reduce to the same points.
	smallOrder := []string{
		"0000000000000000000000000000000000000000000000000000000000000000",
		"0000000000000000000000000000000000000000000000000000000000000080",
		"0100000000000000000000000000000000000000000000000000000000000000",
		"0100000000000000000000000000000000000000000000000000000000000080",
		"26e8958fc2b227b045c3f489f2ef98f0d5dfac05d3c63339b13802886d53fc05",
		"26e8958fc2b227b045c3f489f2ef98f0d5dfac05d3c63339b13802886d53fc85",
		"c7176a703d4dd84fba3c0b760d10670f2a2053fa2c39ccc64ec7fd7792ac037a",
		"c7176a703d4dd84fba3c0b760d10670f2a2053fa2c39ccc64ec7fd7792ac03fa",
		"ecffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f",
		"ecffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff",
		"edffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f",
		"edffffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff",
		"eeffffffffffffffffffffffffffffffffffffffffffffffffffffffffffff7f",
	}
	zeroSig := strings.Repeat("00", ed25519.SignatureSize)
	validSender := newTestRateKey(0x23)
	for _, enc := range smallOrder {
		raw, err := hex.DecodeString(enc)
		if err != nil || len(raw) != ed25519.PublicKeySize {
			t.Fatalf("bad test encoding %q", enc)
		}
		if !isSmallOrderEd25519(raw) {
			t.Fatalf("isSmallOrderEd25519(%s) = false, want true", enc)
		}

		// Small-order sender key with a correctly sized signature.
		h := map[string]string{senderHeader: enc, signatureHeader: zeroSig}
		resp, _ := doReq(t, "POST", url, body, h)
		if resp.StatusCode != http.StatusUnauthorized {
			t.Fatalf("small-order sender %s: got %d, want 401", enc, resp.StatusCode)
		}

		// Valid sender key with a small-order R in the signature.
		h = map[string]string{
			senderHeader:    hex.EncodeToString(validSender.pub),
			signatureHeader: enc + strings.Repeat("00", ed25519.SignatureSize/2),
		}
		resp, _ = doReq(t, "POST", url, body, h)
		if resp.StatusCode != http.StatusUnauthorized {
			t.Fatalf("small-order R %s: got %d, want 401", enc, resp.StatusCode)
		}
	}

	// A crafted signature with R = identity passes crypto/ed25519.Verify, but
	// the server must still reject the small-order R.
	rKey := newTestRateKey(0x25)
	signText := depositSignText(id, false, body)
	crafted := identityRTestSignature(rKey, signText)
	if !ed25519.Verify(rKey.pub, signText, crafted) {
		t.Fatal("identity-R test signature does not pass crypto/ed25519.Verify")
	}
	h := map[string]string{
		senderHeader:    hex.EncodeToString(rKey.pub),
		signatureHeader: hex.EncodeToString(crafted),
	}
	resp, _ := doReq(t, "POST", url, body, h)
	if resp.StatusCode != http.StatusUnauthorized {
		t.Fatalf("identity-R crafted signature: got %d, want 401", resp.StatusCode)
	}
	if got := fetchTestPackets(t, ts, id, auth); len(got) != 0 {
		t.Fatalf("small-order deposits were stored: got %d packets, want 0", len(got))
	}

	// A normal rate key is still accepted.
	key := newTestRateKey(0x24)
	if isSmallOrderEd25519(key.pub) {
		t.Fatal("normal rate key reported as small-order")
	}
	resp, _ = doReq(t, "POST", url, body, signedDepositHeaders(key, id, false, body))
	if resp.StatusCode != http.StatusCreated {
		t.Fatalf("normal signed deposit: got %d, want 201", resp.StatusCode)
	}
}

func TestUnsignedDepositsCanBeDisabled(t *testing.T) {
	_, _, ts := testServerWithConfig(t, func(c *Config) {
		c.AllowUnsignedDeposits = false
	})
	id := randHex64(t)
	createTestMailbox(t, ts, id, hex.EncodeToString(bytes.Repeat([]byte{0x31}, 32)))
	url := ts.URL + "/v1/mailboxes/" + id + "/messages"

	resp, _ := doReq(t, "POST", url, []byte("unsigned"), nil)
	if resp.StatusCode != http.StatusUnauthorized {
		t.Fatalf("unsigned with allow_unsigned_deposits=false: got %d, want 401", resp.StatusCode)
	}
	body := []byte("signed")
	resp, _ = doReq(t, "POST", url, body, signedDepositHeaders(newTestRateKey(4), id, false, body))
	if resp.StatusCode != http.StatusCreated {
		t.Fatalf("signed deposit: got %d", resp.StatusCode)
	}
}

func TestSenderMailboxRateLimit(t *testing.T) {
	srv, _, ts := testServerWithConfig(t, func(c *Config) {
		disableRateLimits(c)
		c.RateSenderMailboxPacketsPerMin = 2
	})
	now := useFakeLimiterClock(srv)
	id := randHex64(t)
	createTestMailbox(t, ts, id, hex.EncodeToString(bytes.Repeat([]byte{0x41}, 32)))
	url := ts.URL + "/v1/mailboxes/" + id + "/messages"
	sender := newTestRateKey(5)
	other := newTestRateKey(6)

	deposit := func(k testRateKey, body []byte) (*http.Response, []byte) {
		return doReq(t, "POST", url, body, signedDepositHeaders(k, id, false, body))
	}
	for i := 0; i < 2; i++ {
		resp, _ := deposit(sender, []byte("packet"))
		if resp.StatusCode != http.StatusCreated {
			t.Fatalf("deposit %d: got %d", i, resp.StatusCode)
		}
	}
	resp, out := deposit(sender, []byte("third"))
	if resp.StatusCode != http.StatusTooManyRequests {
		t.Fatalf("over limit: got %d, want 429", resp.StatusCode)
	}
	if got := resp.Header.Get("Retry-After"); got != "30" {
		t.Fatalf("Retry-After = %q, want 30", got)
	}
	if !bytes.Contains(out, []byte(`"rate limit exceeded"`)) {
		t.Fatalf("429 body: %s", out)
	}

	// Another sender has its own sender-mailbox bucket.
	resp, _ = deposit(other, []byte("packet"))
	if resp.StatusCode != http.StatusCreated {
		t.Fatalf("other sender: got %d", resp.StatusCode)
	}

	// After 29 seconds one packet is not back yet. After 30 seconds it is.
	*now = now.Add(29 * time.Second)
	resp, _ = deposit(sender, []byte("third"))
	if resp.StatusCode != http.StatusTooManyRequests || resp.Header.Get("Retry-After") != "1" {
		t.Fatalf("after 29s: got %d Retry-After=%q", resp.StatusCode, resp.Header.Get("Retry-After"))
	}
	*now = now.Add(time.Second)
	resp, _ = deposit(sender, []byte("third"))
	if resp.StatusCode != http.StatusCreated {
		t.Fatalf("after 30s: got %d", resp.StatusCode)
	}
	resp, _ = deposit(sender, []byte("fourth"))
	if resp.StatusCode != http.StatusTooManyRequests {
		t.Fatalf("after refill packet used: got %d, want 429", resp.StatusCode)
	}
}

func TestSenderTotalRateLimitAcrossMailboxes(t *testing.T) {
	srv, _, ts := testServerWithConfig(t, func(c *Config) {
		disableRateLimits(c)
		c.RateSenderTotalPacketsPerMin = 2
	})
	useFakeLimiterClock(srv)
	ids := []string{testMailboxID(0xC1), testMailboxID(0xC2), testMailboxID(0xC3)}
	for i, id := range ids {
		createTestMailbox(t, ts, id, hex.EncodeToString(bytes.Repeat([]byte{byte(0x50 + i)}, 32)))
	}
	sender := newTestRateKey(7)
	other := newTestRateKey(8)

	deposit := func(k testRateKey, id string) *http.Response {
		body := []byte("packet")
		resp, _ := doReq(t, "POST", ts.URL+"/v1/mailboxes/"+id+"/messages", body,
			signedDepositHeaders(k, id, false, body))
		return resp
	}
	for i := 0; i < 2; i++ {
		if resp := deposit(sender, ids[i]); resp.StatusCode != http.StatusCreated {
			t.Fatalf("deposit to mailbox %d: got %d", i, resp.StatusCode)
		}
	}
	resp := deposit(sender, ids[2])
	if resp.StatusCode != http.StatusTooManyRequests || resp.Header.Get("Retry-After") != "30" {
		t.Fatalf("sender total: got %d Retry-After=%q", resp.StatusCode, resp.Header.Get("Retry-After"))
	}
	if resp := deposit(other, ids[2]); resp.StatusCode != http.StatusCreated {
		t.Fatalf("other sender: got %d", resp.StatusCode)
	}
}

func TestUnsignedMailboxRateLimit(t *testing.T) {
	srv, _, ts := testServerWithConfig(t, func(c *Config) {
		disableRateLimits(c)
		c.RateUnsignedMailboxPacketsPerMin = 2
	})
	useFakeLimiterClock(srv)
	idA := testMailboxID(0xD1)
	idB := testMailboxID(0xD2)
	createTestMailbox(t, ts, idA, hex.EncodeToString(bytes.Repeat([]byte{0x61}, 32)))
	createTestMailbox(t, ts, idB, hex.EncodeToString(bytes.Repeat([]byte{0x62}, 32)))
	urlA := ts.URL + "/v1/mailboxes/" + idA + "/messages"

	for i := 0; i < 2; i++ {
		resp, _ := doReq(t, "POST", urlA, []byte("old client"), nil)
		if resp.StatusCode != http.StatusCreated {
			t.Fatalf("unsigned %d: got %d", i, resp.StatusCode)
		}
	}
	resp, _ := doReq(t, "POST", urlA, []byte("old client"), nil)
	if resp.StatusCode != http.StatusTooManyRequests || resp.Header.Get("Retry-After") != "30" {
		t.Fatalf("unsigned over limit: got %d Retry-After=%q", resp.StatusCode, resp.Header.Get("Retry-After"))
	}
	// The unsigned bucket is per mailbox.
	resp, _ = doReq(t, "POST", ts.URL+"/v1/mailboxes/"+idB+"/messages", []byte("old client"), nil)
	if resp.StatusCode != http.StatusCreated {
		t.Fatalf("other mailbox unsigned: got %d", resp.StatusCode)
	}
	// A signed deposit does not use the shared unsigned bucket.
	body := []byte("new client")
	resp, _ = doReq(t, "POST", urlA, body, signedDepositHeaders(newTestRateKey(9), idA, false, body))
	if resp.StatusCode != http.StatusCreated {
		t.Fatalf("signed on limited unsigned bucket: got %d", resp.StatusCode)
	}
}

func TestGlobalRateLimitBackstop(t *testing.T) {
	srv, _, ts := testServerWithConfig(t, func(c *Config) {
		disableRateLimits(c)
		c.RateGlobalPacketsPerMin = 2
	})
	useFakeLimiterClock(srv)
	ids := []string{testMailboxID(0xE1), testMailboxID(0xE2), testMailboxID(0xE3)}
	for i, id := range ids {
		createTestMailbox(t, ts, id, hex.EncodeToString(bytes.Repeat([]byte{byte(0x70 + i)}, 32)))
	}
	for i := 0; i < 2; i++ {
		resp, _ := doReq(t, "POST", ts.URL+"/v1/mailboxes/"+ids[i]+"/messages", []byte("packet"), nil)
		if resp.StatusCode != http.StatusCreated {
			t.Fatalf("global %d: got %d", i, resp.StatusCode)
		}
	}
	resp, _ := doReq(t, "POST", ts.URL+"/v1/mailboxes/"+ids[2]+"/messages", []byte("packet"), nil)
	if resp.StatusCode != http.StatusTooManyRequests || resp.Header.Get("Retry-After") != "30" {
		t.Fatalf("global over limit: got %d Retry-After=%q", resp.StatusCode, resp.Header.Get("Retry-After"))
	}
}

func TestByteRateLimitAndRefill(t *testing.T) {
	srv, _, ts := testServerWithConfig(t, func(c *Config) {
		disableRateLimits(c)
		c.RateSenderMailboxBytesPerMin = 1000
	})
	now := useFakeLimiterClock(srv)
	id := randHex64(t)
	createTestMailbox(t, ts, id, hex.EncodeToString(bytes.Repeat([]byte{0x81}, 32)))
	url := ts.URL + "/v1/mailboxes/" + id + "/messages"
	sender := newTestRateKey(10)
	body := bytes.Repeat([]byte("a"), 600)

	deposit := func() *http.Response {
		resp, _ := doReq(t, "POST", url, body, signedDepositHeaders(sender, id, false, body))
		return resp
	}
	if resp := deposit(); resp.StatusCode != http.StatusCreated {
		t.Fatalf("first 600 bytes: got %d", resp.StatusCode)
	}
	resp := deposit()
	if resp.StatusCode != http.StatusTooManyRequests || resp.Header.Get("Retry-After") != "12" {
		t.Fatalf("second 600 bytes: got %d Retry-After=%q", resp.StatusCode, resp.Header.Get("Retry-After"))
	}
	*now = now.Add(11 * time.Second)
	resp = deposit()
	if resp.StatusCode != http.StatusTooManyRequests || resp.Header.Get("Retry-After") != "1" {
		t.Fatalf("after 11s: got %d Retry-After=%q", resp.StatusCode, resp.Header.Get("Retry-After"))
	}
	*now = now.Add(time.Second)
	if resp := deposit(); resp.StatusCode != http.StatusCreated {
		t.Fatalf("after 12s: got %d", resp.StatusCode)
	}
}

func TestSenderTotalByteRateLimit(t *testing.T) {
	srv, _, ts := testServerWithConfig(t, func(c *Config) {
		disableRateLimits(c)
		c.RateSenderTotalBytesPerMin = 1000
	})
	useFakeLimiterClock(srv)
	ids := []string{testMailboxID(0xB1), testMailboxID(0xB2)}
	for i, id := range ids {
		createTestMailbox(t, ts, id, hex.EncodeToString(bytes.Repeat([]byte{byte(0x90 + i)}, 32)))
	}
	sender := newTestRateKey(13)
	other := newTestRateKey(14)
	body := bytes.Repeat([]byte("a"), 600)
	deposit := func(k testRateKey, id string) *http.Response {
		resp, _ := doReq(t, "POST", ts.URL+"/v1/mailboxes/"+id+"/messages", body,
			signedDepositHeaders(k, id, false, body))
		return resp
	}
	if resp := deposit(sender, ids[0]); resp.StatusCode != http.StatusCreated {
		t.Fatalf("first 600 bytes: got %d", resp.StatusCode)
	}
	if resp := deposit(sender, ids[1]); resp.StatusCode != http.StatusTooManyRequests || resp.Header.Get("Retry-After") != "12" {
		t.Fatalf("sender total bytes: got %d Retry-After=%q", resp.StatusCode, resp.Header.Get("Retry-After"))
	}
	if resp := deposit(other, ids[1]); resp.StatusCode != http.StatusCreated {
		t.Fatalf("other sender: got %d", resp.StatusCode)
	}
}

func TestGlobalByteRateLimit(t *testing.T) {
	srv, _, ts := testServerWithConfig(t, func(c *Config) {
		disableRateLimits(c)
		c.RateGlobalBytesPerMin = 1000
	})
	useFakeLimiterClock(srv)
	ids := []string{testMailboxID(0xB3), testMailboxID(0xB4)}
	for i, id := range ids {
		createTestMailbox(t, ts, id, hex.EncodeToString(bytes.Repeat([]byte{byte(0x94 + i)}, 32)))
	}
	body := bytes.Repeat([]byte("a"), 600)
	resp, _ := doReq(t, "POST", ts.URL+"/v1/mailboxes/"+ids[0]+"/messages", body, nil)
	if resp.StatusCode != http.StatusCreated {
		t.Fatalf("first 600 bytes: got %d", resp.StatusCode)
	}
	resp, _ = doReq(t, "POST", ts.URL+"/v1/mailboxes/"+ids[1]+"/messages", body, nil)
	if resp.StatusCode != http.StatusTooManyRequests || resp.Header.Get("Retry-After") != "12" {
		t.Fatalf("global bytes: got %d Retry-After=%q", resp.StatusCode, resp.Header.Get("Retry-After"))
	}
}

func TestFailedDepositDoesNotUseAllowance(t *testing.T) {
	srv, _, ts := testServerWithConfig(t, func(c *Config) {
		disableRateLimits(c)
		c.RateSenderMailboxPacketsPerMin = 1
	})
	useFakeLimiterClock(srv)
	id := randHex64(t)
	sender := newTestRateKey(11)
	body := []byte("packet")

	// The mailbox does not exist yet, so the store rejects the deposit.
	resp, _ := doReq(t, "POST", ts.URL+"/v1/mailboxes/"+id+"/messages", body,
		signedDepositHeaders(sender, id, false, body))
	if resp.StatusCode != http.StatusNotFound {
		t.Fatalf("missing mailbox: got %d, want 404", resp.StatusCode)
	}

	// The failed deposit did not use the one packet of allowance.
	createTestMailbox(t, ts, id, hex.EncodeToString(bytes.Repeat([]byte{0x82}, 32)))
	url := ts.URL + "/v1/mailboxes/" + id + "/messages"
	resp, _ = doReq(t, "POST", url, body, signedDepositHeaders(sender, id, false, body))
	if resp.StatusCode != http.StatusCreated {
		t.Fatalf("deposit after failed deposit: got %d", resp.StatusCode)
	}
	resp, _ = doReq(t, "POST", url, body, signedDepositHeaders(sender, id, false, body))
	if resp.StatusCode != http.StatusTooManyRequests {
		t.Fatalf("second stored deposit: got %d, want 429", resp.StatusCode)
	}
}

func TestRateLimiterIdleAndCap(t *testing.T) {
	cfg := defaultConfig()
	disableRateLimits(&cfg)
	cfg.RateSenderMailboxPacketsPerMin = 1

	l := newRateLimiter(cfg)
	now := time.Unix(1700000000, 0).UTC()
	l.now = func() time.Time { return now }

	res, wait := l.reserve("aa", "m1", 10)
	if res == nil || wait != 0 {
		t.Fatalf("first reserve: res=%v wait=%d", res, wait)
	}
	if len(l.entries) != 1 {
		t.Fatalf("entries = %d, want 1", len(l.entries))
	}
	// The same key is limited now. Rate is 1 per minute, so the full wait is 60s.
	res, wait = l.reserve("aa", "m1", 10)
	if res != nil || wait != 60 {
		t.Fatalf("limited reserve: res=%v wait=%d, want wait 60", res, wait)
	}
	now = now.Add(10*time.Minute + time.Second)
	res, wait = l.reserve("bb", "m2", 10)
	if res == nil || wait != 0 {
		t.Fatalf("reserve after idle: res=%v wait=%d", res, wait)
	}
	if len(l.entries) != 1 {
		t.Fatalf("idle entries not removed: %d entries", len(l.entries))
	}
	if _, ok := l.entries["sm:bb:m2"]; !ok {
		t.Fatal("new entry missing after idle sweep")
	}

	// At the table cap the oldest entry is evicted for a new key.
	l2 := newRateLimiter(cfg)
	l2.maxEntries = 1
	t0 := time.Unix(1700000000, 0).UTC()
	l2.now = func() time.Time { return t0 }
	if res, _ := l2.reserve("s1", "m1", 10); res == nil {
		t.Fatal("first capped reserve failed")
	}
	t0 = t0.Add(time.Second)
	if res, _ := l2.reserve("s2", "m2", 10); res == nil {
		t.Fatal("second capped reserve failed")
	}
	if len(l2.entries) != 1 {
		t.Fatalf("entries at cap = %d, want 1", len(l2.entries))
	}
	if _, ok := l2.entries["sm:s1:m1"]; ok {
		t.Fatal("oldest entry was not evicted")
	}
	if _, ok := l2.entries["sm:s2:m2"]; !ok {
		t.Fatal("new entry missing after eviction")
	}
}

func TestDefaultRateLimits(t *testing.T) {
	cfg := defaultConfig()
	const mib = int64(1024 * 1024)
	if cfg.RateSenderMailboxPacketsPerMin != 120 || cfg.RateSenderMailboxBytesPerMin != 64*mib {
		t.Fatalf("sender mailbox defaults: %d/%d", cfg.RateSenderMailboxPacketsPerMin, cfg.RateSenderMailboxBytesPerMin)
	}
	if cfg.RateSenderTotalPacketsPerMin != 360 || cfg.RateSenderTotalBytesPerMin != 192*mib {
		t.Fatalf("sender total defaults: %d/%d", cfg.RateSenderTotalPacketsPerMin, cfg.RateSenderTotalBytesPerMin)
	}
	if cfg.RateUnsignedMailboxPacketsPerMin != 120 || cfg.RateUnsignedMailboxBytesPerMin != 64*mib {
		t.Fatalf("unsigned mailbox defaults: %d/%d", cfg.RateUnsignedMailboxPacketsPerMin, cfg.RateUnsignedMailboxBytesPerMin)
	}
	if cfg.RateGlobalPacketsPerMin != 1200 || cfg.RateGlobalBytesPerMin != 512*mib {
		t.Fatalf("global defaults: %d/%d", cfg.RateGlobalPacketsPerMin, cfg.RateGlobalBytesPerMin)
	}
	if !cfg.AllowUnsignedDeposits {
		t.Fatal("allow_unsigned_deposits default is false, want true")
	}
}

func TestConfigRateKeys(t *testing.T) {
	dir := t.TempDir()
	p := filepath.Join(dir, "kestrel-server.conf")
	base := "listen = 127.0.0.1:8422\ndata_dir = " + dir + "/data\n"

	good := base +
		"rate_sender_mailbox_packets_per_min = 10\n" +
		"rate_sender_mailbox_bytes_per_min = 1000\n" +
		"rate_sender_total_packets_per_min = 20\n" +
		"rate_sender_total_bytes_per_min = 2000\n" +
		"rate_unsigned_mailbox_packets_per_min = 0\n" +
		"rate_unsigned_mailbox_bytes_per_min = 0\n" +
		"rate_global_packets_per_min = 30\n" +
		"rate_global_bytes_per_min = 3000\n" +
		"allow_unsigned_deposits = false\n"
	if err := os.WriteFile(p, []byte(good), 0o600); err != nil {
		t.Fatal(err)
	}
	cfg, err := loadConfig(p)
	if err != nil {
		t.Fatalf("good rate config: %v", err)
	}
	if cfg.RateSenderMailboxPacketsPerMin != 10 || cfg.RateSenderMailboxBytesPerMin != 1000 ||
		cfg.RateSenderTotalPacketsPerMin != 20 || cfg.RateSenderTotalBytesPerMin != 2000 ||
		cfg.RateUnsignedMailboxPacketsPerMin != 0 || cfg.RateUnsignedMailboxBytesPerMin != 0 ||
		cfg.RateGlobalPacketsPerMin != 30 || cfg.RateGlobalBytesPerMin != 3000 ||
		cfg.AllowUnsignedDeposits {
		t.Fatalf("unexpected rate config: %+v", cfg)
	}

	// Old configs without rate keys get the defaults.
	if err := os.WriteFile(p, []byte(base), 0o600); err != nil {
		t.Fatal(err)
	}
	old, err := loadConfig(p)
	if err != nil {
		t.Fatalf("old config without rate keys: %v", err)
	}
	def := defaultConfig()
	if old.RateSenderMailboxPacketsPerMin != def.RateSenderMailboxPacketsPerMin ||
		old.RateGlobalBytesPerMin != def.RateGlobalBytesPerMin ||
		old.AllowUnsignedDeposits != def.AllowUnsignedDeposits {
		t.Fatalf("old config did not get rate defaults: %+v", old)
	}

	badLines := []string{
		"rate_global_packets_per_min = -1\n",
		"rate_global_packets_per_min = many\n",
		"rate_sender_mailbox_bytes_per_min = 999999999999999999999\n",
		"allow_unsigned_deposits = yes\n",
	}
	for _, line := range badLines {
		if err := os.WriteFile(p, []byte(base+line), 0o600); err != nil {
			t.Fatal(err)
		}
		if _, err := loadConfig(p); err == nil {
			t.Fatalf("bad rate config accepted: %q", line)
		}
	}
}

func TestFullMailboxDoesNotUseAllowance(t *testing.T) {
	srv, _, ts := testServerWithConfig(t, func(c *Config) {
		disableRateLimits(c)
		c.RateSenderMailboxPacketsPerMin = 1
		c.MaxMessagesPerMailbox = 1
	})
	useFakeLimiterClock(srv)
	id := testMailboxID(0xF1)
	key := hex.EncodeToString(bytes.Repeat([]byte{0x83}, 32))
	auth := createTestMailbox(t, ts, id, key)
	url := ts.URL + "/v1/mailboxes/" + id + "/messages"

	// Fill the one packet slot with an unsigned deposit (unsigned limit off).
	resp, _ := doReq(t, "POST", url, []byte("filler"), nil)
	if resp.StatusCode != http.StatusCreated {
		t.Fatalf("filler: got %d", resp.StatusCode)
	}
	sender := newTestRateKey(12)
	body := []byte("signed packet")
	resp, _ = doReq(t, "POST", url, body, signedDepositHeaders(sender, id, false, body))
	if resp.StatusCode != http.StatusInsufficientStorage {
		t.Fatalf("full mailbox: got %d, want 507", resp.StatusCode)
	}
	if got := fetchTestPackets(t, ts, id, auth); len(got) != 1 {
		t.Fatalf("fetch: got %d packets, want 1", len(got))
	}

	// The failed 507 deposit did not use the one packet of allowance.
	resp, _ = doReq(t, "POST", url, body, signedDepositHeaders(sender, id, false, body))
	if resp.StatusCode != http.StatusCreated {
		t.Fatalf("deposit after 507: got %d", resp.StatusCode)
	}
	resp, _ = doReq(t, "POST", url, body, signedDepositHeaders(sender, id, false, body))
	if resp.StatusCode != http.StatusTooManyRequests {
		t.Fatalf("second stored deposit: got %d, want 429", resp.StatusCode)
	}
}

func TestGlobalRejectionDoesNotAddEntries(t *testing.T) {
	cfg := defaultConfig()
	disableRateLimits(&cfg)
	cfg.RateSenderMailboxPacketsPerMin = 10
	cfg.RateGlobalPacketsPerMin = 1
	l := newRateLimiter(cfg)
	now := time.Unix(1700000000, 0).UTC()
	l.now = func() time.Time { return now }

	res, wait := l.reserve("s1", "m1", 10)
	if res == nil || wait != 0 {
		t.Fatalf("first reserve: res=%v wait=%d", res, wait)
	}
	if len(l.entries) != 1 {
		t.Fatalf("entries = %d, want 1", len(l.entries))
	}
	res, wait = l.reserve("s2", "m2", 10)
	if res != nil || wait == 0 {
		t.Fatalf("global limited reserve: res=%v wait=%d", res, wait)
	}
	if len(l.entries) != 1 {
		t.Fatalf("global rejection changed entries: %d", len(l.entries))
	}
	if _, ok := l.entries["sm:s2:m2"]; ok {
		t.Fatal("rejected sender entry exists")
	}
}

func TestReserveWithAllRowsDisabled(t *testing.T) {
	cfg := defaultConfig()
	disableRateLimits(&cfg)
	l := newRateLimiter(cfg)
	res, wait := l.reserve("", "m1", 10)
	if res == nil || wait != 0 {
		t.Fatalf("all disabled: res=%v wait=%d", res, wait)
	}
	res.Refund()
	res.Refund()
}
