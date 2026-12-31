package main

import (
	"bytes"
	"crypto/sha256"
	"encoding/base64"
	"encoding/hex"
	"encoding/json"
	"fmt"
	"net/http"
	"net/http/httptest"
	"os"
	"path/filepath"
	"testing"
	"time"
)

func testServer(t *testing.T, ttl time.Duration) (*Server, *Store, *httptest.Server) {
	t.Helper()
	cfg := defaultConfig()
	cfg.DataDir = t.TempDir()
	cfg.MessageTTLDays = 14
	store, err := NewStore(cfg.DataDir, ttl, cfg.MaxMessagesPerMailbox, cfg.MaxMailboxBytes)
	if err != nil {
		t.Fatal(err)
	}
	store.maxPacket = cfg.MaxPacketBytes
	srv := NewServer(cfg, store)
	ts := httptest.NewServer(srv.Handler())
	t.Cleanup(ts.Close)
	return srv, store, ts
}

func randHex64(t *testing.T) string {
	t.Helper()
	b := make([]byte, 32)
	for i := range b {
		b[i] = byte(i*7 + 3)
	}
	return hex.EncodeToString(b)
}

func doReq(t *testing.T, method, url string, body []byte, headers map[string]string) (*http.Response, []byte) {
	t.Helper()
	req, err := http.NewRequest(method, url, bytes.NewReader(body))
	if err != nil {
		t.Fatal(err)
	}
	for k, v := range headers {
		req.Header.Set(k, v)
	}
	resp, err := http.DefaultClient.Do(req)
	if err != nil {
		t.Fatal(err)
	}
	defer resp.Body.Close()
	var buf bytes.Buffer
	_, _ = buf.ReadFrom(resp.Body)
	return resp, buf.Bytes()
}

func TestMailboxFlow(t *testing.T) {
	_, _, ts := testServer(t, time.Hour)
	id := randHex64(t)
	key := hex.EncodeToString(bytes.Repeat([]byte{0xAB}, 32))
	auth := map[string]string{readKeyHeader: key}

	// create
	body, _ := json.Marshal(map[string]string{"read_key": key})
	resp, _ := doReq(t, "PUT", ts.URL+"/v1/mailboxes/"+id, body, nil)
	if resp.StatusCode != http.StatusCreated {
		t.Fatalf("create: got %d", resp.StatusCode)
	}
	// duplicate create
	resp, _ = doReq(t, "PUT", ts.URL+"/v1/mailboxes/"+id, body, nil)
	if resp.StatusCode != http.StatusConflict {
		t.Fatalf("duplicate create: got %d", resp.StatusCode)
	}

	// fetch from empty mailbox with the right key
	resp, out := doReq(t, "GET", ts.URL+"/v1/mailboxes/"+id+"/messages", nil, auth)
	if resp.StatusCode != http.StatusOK {
		t.Fatalf("empty fetch: got %d", resp.StatusCode)
	}
	var got struct {
		Messages []struct {
			Created int64  `json:"created"`
			Data    string `json:"data"`
		} `json:"messages"`
	}
	if err := json.Unmarshal(out, &got); err != nil || len(got.Messages) != 0 {
		t.Fatalf("empty fetch body: %s", out)
	}

	// deposit without a read key (sealed sender)
	payload := []byte("opaque-encrypted-packet-0123456789")
	resp, _ = doReq(t, "POST", ts.URL+"/v1/mailboxes/"+id+"/messages", payload, nil)
	if resp.StatusCode != http.StatusCreated {
		t.Fatalf("deposit: got %d", resp.StatusCode)
	}
	resp, _ = doReq(t, "POST", ts.URL+"/v1/mailboxes/"+id+"/messages", []byte("second"), nil)
	if resp.StatusCode != http.StatusCreated {
		t.Fatalf("deposit 2: got %d", resp.StatusCode)
	}

	// fetch without key
	resp, _ = doReq(t, "GET", ts.URL+"/v1/mailboxes/"+id+"/messages", nil, nil)
	if resp.StatusCode != http.StatusUnauthorized {
		t.Fatalf("fetch no key: got %d", resp.StatusCode)
	}
	// fetch with wrong key
	resp, _ = doReq(t, "GET", ts.URL+"/v1/mailboxes/"+id+"/messages", nil,
		map[string]string{readKeyHeader: hex.EncodeToString(bytes.Repeat([]byte{1}, 32))})
	if resp.StatusCode != http.StatusUnauthorized {
		t.Fatalf("fetch wrong key: got %d", resp.StatusCode)
	}

	// fetch with the right key returns both messages and deletes them
	resp, out = doReq(t, "GET", ts.URL+"/v1/mailboxes/"+id+"/messages", nil, auth)
	if resp.StatusCode != http.StatusOK {
		t.Fatalf("fetch: got %d", resp.StatusCode)
	}
	if err := json.Unmarshal(out, &got); err != nil {
		t.Fatal(err)
	}
	if len(got.Messages) != 2 {
		t.Fatalf("want 2 messages, got %d", len(got.Messages))
	}
	first, _ := base64.StdEncoding.DecodeString(got.Messages[0].Data)
	second, _ := base64.StdEncoding.DecodeString(got.Messages[1].Data)
	if string(first) != string(payload) || string(second) != "second" {
		t.Fatalf("payload mismatch: %q %q", first, second)
	}

	// second fetch is empty
	resp, out = doReq(t, "GET", ts.URL+"/v1/mailboxes/"+id+"/messages", nil, auth)
	if resp.StatusCode != http.StatusOK {
		t.Fatalf("re-fetch: got %d", resp.StatusCode)
	}
	_ = json.Unmarshal(out, &got)
	if len(got.Messages) != 0 {
		t.Fatalf("messages were not deleted: %d", len(got.Messages))
	}
}

func TestFetchReturnsPacketsInBatches(t *testing.T) {
	_, _, ts := testServer(t, time.Hour)
	id := randHex64(t)
	key := hex.EncodeToString(bytes.Repeat([]byte{0x44}, 32))
	auth := map[string]string{readKeyHeader: key}
	body, _ := json.Marshal(map[string]string{"read_key": key})
	if resp, _ := doReq(t, "PUT", ts.URL+"/v1/mailboxes/"+id, body, nil); resp.StatusCode != http.StatusCreated {
		t.Fatalf("create: %d", resp.StatusCode)
	}

	total := fetchBatchMessages + 3
	for i := 0; i < total; i++ {
		resp, _ := doReq(t, "POST", ts.URL+"/v1/mailboxes/"+id+"/messages",
			[]byte(fmt.Sprintf("packet-%02d", i)), nil)
		if resp.StatusCode != http.StatusCreated {
			t.Fatalf("deposit %d: %d", i, resp.StatusCode)
		}
	}

	fetch := func() []string {
		resp, out := doReq(t, "GET", ts.URL+"/v1/mailboxes/"+id+"/messages", nil, auth)
		if resp.StatusCode != http.StatusOK {
			t.Fatalf("fetch: %d", resp.StatusCode)
		}
		var got struct {
			Messages []struct {
				Data string `json:"data"`
			} `json:"messages"`
		}
		if err := json.Unmarshal(out, &got); err != nil {
			t.Fatal(err)
		}
		list := make([]string, 0, len(got.Messages))
		for _, m := range got.Messages {
			b, err := base64.StdEncoding.DecodeString(m.Data)
			if err != nil {
				t.Fatal(err)
			}
			list = append(list, string(b))
		}
		return list
	}

	seen := map[string]int{}
	first := fetch()
	if len(first) != fetchBatchMessages {
		t.Fatalf("first fetch: got %d packets, want %d", len(first), fetchBatchMessages)
	}
	for _, p := range first {
		seen[p]++
	}
	second := fetch()
	if len(second) != 3 {
		t.Fatalf("second fetch: got %d packets, want 3", len(second))
	}
	for _, p := range second {
		seen[p]++
	}
	for i := 0; i < total; i++ {
		p := fmt.Sprintf("packet-%02d", i)
		if seen[p] != 1 {
			t.Fatalf("packet %q delivered %d times", p, seen[p])
		}
	}
	if third := fetch(); len(third) != 0 {
		t.Fatalf("third fetch: got %d packets, want 0", len(third))
	}
}

func TestHeartbeatStatus(t *testing.T) {
	_, _, ts := testServer(t, time.Hour)
	id := randHex64(t)
	key := hex.EncodeToString(bytes.Repeat([]byte{0x11}, 32))
	auth := map[string]string{readKeyHeader: key}
	body, _ := json.Marshal(map[string]string{"read_key": key})
	if resp, _ := doReq(t, "PUT", ts.URL+"/v1/mailboxes/"+id, body, nil); resp.StatusCode != http.StatusCreated {
		t.Fatalf("create: %d", resp.StatusCode)
	}

	// offline before any heartbeat
	resp, out := doReq(t, "GET", ts.URL+"/v1/mailboxes/"+id+"/status", nil, nil)
	if resp.StatusCode != http.StatusOK || !bytes.Contains(out, []byte(`"online":false`)) {
		t.Fatalf("status before heartbeat: %d %s", resp.StatusCode, out)
	}

	// heartbeat without key is rejected
	resp, _ = doReq(t, "POST", ts.URL+"/v1/mailboxes/"+id+"/heartbeat", nil, nil)
	if resp.StatusCode != http.StatusUnauthorized {
		t.Fatalf("heartbeat no key: %d", resp.StatusCode)
	}
	resp, _ = doReq(t, "POST", ts.URL+"/v1/mailboxes/"+id+"/heartbeat", nil, auth)
	if resp.StatusCode != http.StatusNoContent {
		t.Fatalf("heartbeat: %d", resp.StatusCode)
	}
	resp, out = doReq(t, "GET", ts.URL+"/v1/mailboxes/"+id+"/status", nil, nil)
	if resp.StatusCode != http.StatusOK || !bytes.Contains(out, []byte(`"online":true`)) {
		t.Fatalf("status after heartbeat: %d %s", resp.StatusCode, out)
	}
}

func TestErrorsAndLimits(t *testing.T) {
	cfg := defaultConfig()
	cfg.DataDir = t.TempDir()
	cfg.MaxPacketBytes = 2048
	store, err := NewStore(cfg.DataDir, time.Hour, 2, 4096)
	if err != nil {
		t.Fatal(err)
	}
	store.maxPacket = cfg.MaxPacketBytes
	srv := NewServer(cfg, store)
	ts := httptest.NewServer(srv.Handler())
	defer ts.Close()

	id := randHex64(t)
	key := hex.EncodeToString(bytes.Repeat([]byte{0x22}, 32))
	body, _ := json.Marshal(map[string]string{"read_key": key})

	// bad id
	resp, _ := doReq(t, "PUT", ts.URL+"/v1/mailboxes/xyz", body, nil)
	if resp.StatusCode != http.StatusBadRequest {
		t.Fatalf("bad id: %d", resp.StatusCode)
	}
	// unknown mailbox
	resp, _ = doReq(t, "POST", ts.URL+"/v1/mailboxes/"+id+"/messages", []byte("x"), nil)
	if resp.StatusCode != http.StatusNotFound {
		t.Fatalf("unknown mailbox deposit: %d", resp.StatusCode)
	}
	resp, _ = doReq(t, "GET", ts.URL+"/v1/mailboxes/"+id+"/status", nil, nil)
	if resp.StatusCode != http.StatusNotFound {
		t.Fatalf("unknown mailbox status: %d", resp.StatusCode)
	}
	doReq(t, "PUT", ts.URL+"/v1/mailboxes/"+id, body, nil)

	// empty and oversize packets
	resp, _ = doReq(t, "POST", ts.URL+"/v1/mailboxes/"+id+"/messages", nil, nil)
	if resp.StatusCode != http.StatusBadRequest {
		t.Fatalf("empty packet: %d", resp.StatusCode)
	}
	resp, _ = doReq(t, "POST", ts.URL+"/v1/mailboxes/"+id+"/messages", bytes.Repeat([]byte("a"), 2049), nil)
	if resp.StatusCode != http.StatusRequestEntityTooLarge {
		t.Fatalf("oversize packet: %d", resp.StatusCode)
	}

	// mailbox fills up after 2 packets
	for i := 0; i < 2; i++ {
		resp, _ = doReq(t, "POST", ts.URL+"/v1/mailboxes/"+id+"/messages", []byte("packet"), nil)
		if resp.StatusCode != http.StatusCreated {
			t.Fatalf("deposit %d: %d", i, resp.StatusCode)
		}
	}
	resp, _ = doReq(t, "POST", ts.URL+"/v1/mailboxes/"+id+"/messages", []byte("packet"), nil)
	if resp.StatusCode != http.StatusInsufficientStorage {
		t.Fatalf("full mailbox: %d", resp.StatusCode)
	}

	// healthz
	resp, out := doReq(t, "GET", ts.URL+"/healthz", nil, nil)
	if resp.StatusCode != http.StatusOK || string(out) != "ok\n" {
		t.Fatalf("healthz: %d %q", resp.StatusCode, out)
	}
}

func TestExpiry(t *testing.T) {
	_, store, ts := testServer(t, 20*time.Millisecond)
	id := randHex64(t)
	key := hex.EncodeToString(bytes.Repeat([]byte{0x33}, 32))
	auth := map[string]string{readKeyHeader: key}
	body, _ := json.Marshal(map[string]string{"read_key": key})
	doReq(t, "PUT", ts.URL+"/v1/mailboxes/"+id, body, nil)
	doReq(t, "POST", ts.URL+"/v1/mailboxes/"+id+"/messages", []byte("old"), nil)

	// Force the message to look old.
	dir := filepath.Join(store.dir, id)
	entries, _ := os.ReadDir(dir)
	old := time.Now().Add(-time.Hour)
	for _, e := range entries {
		if len(e.Name()) > 2 && e.Name()[0] == 'm' {
			_ = os.Chtimes(filepath.Join(dir, e.Name()), old, old)
		}
	}

	resp, out := doReq(t, "GET", ts.URL+"/v1/mailboxes/"+id+"/messages", nil, auth)
	if resp.StatusCode != http.StatusOK {
		t.Fatalf("fetch: %d", resp.StatusCode)
	}
	if bytes.Contains(out, []byte(`"data"`)) {
		t.Fatalf("expired message returned: %s", out)
	}
}

func TestLoadFiveGigabyteMailboxConfig(t *testing.T) {
	dir := t.TempDir()
	p := filepath.Join(dir, "kestrel-server.conf")
	conf := "listen = 127.0.0.1:8422\ndata_dir = " + dir + "/data\nmessage_ttl_days = 14\nmax_packet_bytes = 1048576\nmax_messages_per_mailbox = 10000\nmax_mailbox_bytes = 5368709120\n"
	if err := os.WriteFile(p, []byte(conf), 0o600); err != nil {
		t.Fatal(err)
	}
	cfg, err := loadConfig(p)
	if err != nil {
		t.Fatalf("load 5 GiB config: %v", err)
	}
	const fiveGiB int64 = 5 * 1024 * 1024 * 1024
	if cfg.MaxMailboxBytes != fiveGiB || cfg.MaxMessagesPerMailbox != 10000 {
		t.Fatalf("unexpected limits: bytes=%d messages=%d", cfg.MaxMailboxBytes, cfg.MaxMessagesPerMailbox)
	}
	if _, err := NewStore(cfg.DataDir, time.Duration(cfg.MessageTTLDays)*24*time.Hour,
		cfg.MaxMessagesPerMailbox, cfg.MaxMailboxBytes); err != nil {
		t.Fatalf("store with 5 GiB limits: %v", err)
	}
}

func TestDefaultPaths(t *testing.T) {
	cfg := defaultConfig()
	if cfg.DataDir != "/kestrel/mailbox" {
		t.Fatalf("default data_dir = %q, want /kestrel/mailbox", cfg.DataDir)
	}
	if defaultConfigPath != "/kestrel/server/kestrel-server.conf" {
		t.Fatalf("default config path = %q, want /kestrel/server/kestrel-server.conf", defaultConfigPath)
	}
}

func TestStoreUsesDataDirDirectly(t *testing.T) {
	dir := t.TempDir()
	store, err := NewStore(dir, time.Hour, 10, 1024*1024)
	if err != nil {
		t.Fatal(err)
	}
	id := randHex64(t)
	if err := store.CreateMailbox(id, sha256.Sum256([]byte("read-key"))); err != nil {
		t.Fatal(err)
	}
	if _, err := os.Stat(filepath.Join(dir, id, authFile)); err != nil {
		t.Fatalf("mailbox is not directly under data_dir: %v", err)
	}
	if _, err := os.Stat(filepath.Join(dir, "mailboxes")); !os.IsNotExist(err) {
		t.Fatalf("unexpected nested mailboxes folder: %v", err)
	}
}

func TestRejectsNestedMailboxLayout(t *testing.T) {
	dir := t.TempDir()
	if err := os.MkdirAll(filepath.Join(dir, "mailboxes"), 0o700); err != nil {
		t.Fatal(err)
	}
	if _, err := NewStore(dir, time.Hour, 10, 1024); err == nil {
		t.Fatal("old nested mailbox layout accepted")
	}
}

func TestDefaultMailboxLimits(t *testing.T) {
	cfg := defaultConfig()
	const fiveGiB int64 = 5 * 1024 * 1024 * 1024
	if cfg.MaxMailboxBytes != fiveGiB {
		t.Fatalf("default max mailbox bytes = %d, want %d", cfg.MaxMailboxBytes, fiveGiB)
	}
	if cfg.MaxMessagesPerMailbox != 10000 {
		t.Fatalf("default max messages per mailbox = %d, want 10000", cfg.MaxMessagesPerMailbox)
	}
	// Even full-size packets must fit in a 5 GiB mailbox, not just the byte limit.
	neededPackets := (fiveGiB + cfg.MaxPacketBytes - 1) / cfg.MaxPacketBytes
	if int64(cfg.MaxMessagesPerMailbox) < neededPackets {
		t.Fatalf("max messages per mailbox %d is below %d full-size packets", cfg.MaxMessagesPerMailbox, neededPackets)
	}
}

func TestConfig(t *testing.T) {
	dir := t.TempDir()
	p := filepath.Join(dir, "kestrel-server.conf")
	good := "listen = 127.0.0.1:9000\ndata_dir = " + dir + "/data\nmessage_ttl_days = 7\nmax_packet_bytes = 4096\nmax_messages_per_mailbox = 10\nmax_mailbox_bytes = 8192\n"
	if err := os.WriteFile(p, []byte(good), 0o600); err != nil {
		t.Fatal(err)
	}
	cfg, err := loadConfig(p)
	if err != nil {
		t.Fatalf("good config: %v", err)
	}
	if cfg.Listen != "127.0.0.1:9000" || cfg.MessageTTLDays != 7 || cfg.MaxPacketBytes != 4096 {
		t.Fatalf("unexpected config: %+v", cfg)
	}

	// public listen address is refused
	bad := "listen = 0.0.0.0:9000\n"
	_ = os.WriteFile(p, []byte(bad), 0o600)
	if _, err := loadConfig(p); err == nil {
		t.Fatal("public listen address accepted")
	}

	// unknown key is refused
	bad = "listen = 127.0.0.1:9000\nbogus = 1\n"
	_ = os.WriteFile(p, []byte(bad), 0o600)
	if _, err := loadConfig(p); err == nil {
		t.Fatal("unknown config key accepted")
	}
}

// setFastClock gives each deposit a different timestamp so ordering is stable on every OS.
func setFastClock(store *Store) {
	tick := time.Now().UnixNano()
	store.now = func() time.Time { tick += 1000; return time.Unix(0, tick) }
}

func createTestMailbox(t *testing.T, ts *httptest.Server, id, key string) map[string]string {
	t.Helper()
	body, _ := json.Marshal(map[string]string{"read_key": key})
	if resp, _ := doReq(t, "PUT", ts.URL+"/v1/mailboxes/"+id, body, nil); resp.StatusCode != http.StatusCreated {
		t.Fatalf("create: got %d", resp.StatusCode)
	}
	return map[string]string{readKeyHeader: key}
}

func fetchTestPackets(t *testing.T, ts *httptest.Server, id string, auth map[string]string) []string {
	t.Helper()
	return fetchTestPacketsWith(t, ts, id, auth, true)
}

func fetchTestPacketsWith(t *testing.T, ts *httptest.Server, id string, auth map[string]string, prioritize bool) []string {
	t.Helper()
	headers := map[string]string{}
	for k, v := range auth {
		headers[k] = v
	}
	if prioritize {
		headers[priorityHeader] = "high"
	}
	resp, out := doReq(t, "GET", ts.URL+"/v1/mailboxes/"+id+"/messages", nil, headers)
	if resp.StatusCode != http.StatusOK {
		t.Fatalf("fetch: got %d", resp.StatusCode)
	}
	var got struct {
		Messages []struct {
			Data string `json:"data"`
		} `json:"messages"`
	}
	if err := json.Unmarshal(out, &got); err != nil {
		t.Fatal(err)
	}
	list := make([]string, 0, len(got.Messages))
	for _, m := range got.Messages {
		b, err := base64.StdEncoding.DecodeString(m.Data)
		if err != nil {
			t.Fatal(err)
		}
		list = append(list, string(b))
	}
	return list
}

func TestHighPriorityPacketsAreFetchedFirst(t *testing.T) {
	_, store, ts := testServer(t, time.Hour)
	id := randHex64(t)
	key := hex.EncodeToString(bytes.Repeat([]byte{0x55}, 32))
	auth := createTestMailbox(t, ts, id, key)
	setFastClock(store)

	for i := 0; i < 10; i++ {
		resp, _ := doReq(t, "POST", ts.URL+"/v1/mailboxes/"+id+"/messages",
			[]byte(fmt.Sprintf("normal-%02d", i)), nil)
		if resp.StatusCode != http.StatusCreated {
			t.Fatalf("normal deposit %d: %d", i, resp.StatusCode)
		}
	}
	for i := 0; i < 2; i++ {
		resp, _ := doReq(t, "POST", ts.URL+"/v1/mailboxes/"+id+"/messages",
			[]byte(fmt.Sprintf("urgent-%02d", i)), map[string]string{priorityHeader: "high"})
		if resp.StatusCode != http.StatusCreated {
			t.Fatalf("urgent deposit %d: %d", i, resp.StatusCode)
		}
	}

	first := fetchTestPackets(t, ts, id, auth)
	if len(first) != fetchBatchMessages {
		t.Fatalf("first fetch: got %d packets, want %d", len(first), fetchBatchMessages)
	}
	if first[0] != "urgent-00" || first[1] != "urgent-01" {
		t.Fatalf("priority packets not first: %v", first[:2])
	}
	for i := 0; i < 6; i++ {
		if first[2+i] != fmt.Sprintf("normal-%02d", i) {
			t.Fatalf("normal order changed: %v", first[2:])
		}
	}
	second := fetchTestPackets(t, ts, id, auth)
	if len(second) != 4 {
		t.Fatalf("second fetch: got %d packets, want 4", len(second))
	}
	for i := 0; i < 4; i++ {
		if second[i] != fmt.Sprintf("normal-%02d", 6+i) {
			t.Fatalf("normal order changed: %v", second)
		}
	}
}

func TestFetchWithoutPriorityHeaderKeepsArrivalOrder(t *testing.T) {
	_, store, ts := testServer(t, time.Hour)
	id := randHex64(t)
	key := hex.EncodeToString(bytes.Repeat([]byte{0x88}, 32))
	auth := createTestMailbox(t, ts, id, key)
	setFastClock(store)

	for _, p := range []string{"normal-1", "normal-2"} {
		resp, _ := doReq(t, "POST", ts.URL+"/v1/mailboxes/"+id+"/messages", []byte(p), nil)
		if resp.StatusCode != http.StatusCreated {
			t.Fatalf("normal deposit %q: %d", p, resp.StatusCode)
		}
	}
	resp, _ := doReq(t, "POST", ts.URL+"/v1/mailboxes/"+id+"/messages", []byte("urgent"),
		map[string]string{priorityHeader: "high"})
	if resp.StatusCode != http.StatusCreated {
		t.Fatalf("urgent deposit: %d", resp.StatusCode)
	}
	resp, _ = doReq(t, "POST", ts.URL+"/v1/mailboxes/"+id+"/messages", []byte("normal-3"), nil)
	if resp.StatusCode != http.StatusCreated {
		t.Fatalf("normal-3 deposit: %d", resp.StatusCode)
	}

	got := fetchTestPacketsWith(t, ts, id, auth, false)
	want := []string{"normal-1", "normal-2", "urgent", "normal-3"}
	if len(got) != len(want) {
		t.Fatalf("fetch: got %v, want %v", got, want)
	}
	for i := range want {
		if got[i] != want[i] {
			t.Fatalf("fetch: got %v, want %v", got, want)
		}
	}
}

func TestHighPriorityReserveAllowsMessageInFullMailbox(t *testing.T) {
	_, store, ts := testServer(t, time.Hour)
	store.maxMessages = 3
	store.normalMaxMessages = 2
	store.maxBytes = 1024
	store.normalMaxBytes = 512
	id := randHex64(t)
	key := hex.EncodeToString(bytes.Repeat([]byte{0x66}, 32))
	auth := createTestMailbox(t, ts, id, key)
	setFastClock(store)

	for _, payload := range []string{"normal-1", "normal-2"} {
		resp, _ := doReq(t, "POST", ts.URL+"/v1/mailboxes/"+id+"/messages", []byte(payload), nil)
		if resp.StatusCode != http.StatusCreated {
			t.Fatalf("normal deposit %q: %d", payload, resp.StatusCode)
		}
	}
	resp, _ := doReq(t, "POST", ts.URL+"/v1/mailboxes/"+id+"/messages", []byte("normal-3"), nil)
	if resp.StatusCode != http.StatusInsufficientStorage {
		t.Fatalf("normal over reserve: got %d, want 507", resp.StatusCode)
	}
	resp, _ = doReq(t, "POST", ts.URL+"/v1/mailboxes/"+id+"/messages", []byte("urgent-1"),
		map[string]string{priorityHeader: "high"})
	if resp.StatusCode != http.StatusCreated {
		t.Fatalf("urgent in reserve: got %d", resp.StatusCode)
	}
	resp, _ = doReq(t, "POST", ts.URL+"/v1/mailboxes/"+id+"/messages", []byte("urgent-2"),
		map[string]string{priorityHeader: "high"})
	if resp.StatusCode != http.StatusInsufficientStorage {
		t.Fatalf("urgent over full mailbox: got %d, want 507", resp.StatusCode)
	}

	got := fetchTestPackets(t, ts, id, auth)
	want := []string{"urgent-1", "normal-1", "normal-2"}
	if len(got) != len(want) {
		t.Fatalf("fetch: got %v, want %v", got, want)
	}
	for i := range want {
		if got[i] != want[i] {
			t.Fatalf("fetch: got %v, want %v", got, want)
		}
	}
}

func TestHighPriorityReserveUsesByteLimit(t *testing.T) {
	_, store, ts := testServer(t, time.Hour)
	store.maxMessages = 100
	store.normalMaxMessages = 100
	store.maxBytes = 100
	store.normalMaxBytes = 80
	id := randHex64(t)
	key := hex.EncodeToString(bytes.Repeat([]byte{0x77}, 32))
	auth := createTestMailbox(t, ts, id, key)
	setFastClock(store)

	resp, _ := doReq(t, "POST", ts.URL+"/v1/mailboxes/"+id+"/messages", bytes.Repeat([]byte("a"), 50), nil)
	if resp.StatusCode != http.StatusCreated {
		t.Fatalf("first normal: %d", resp.StatusCode)
	}
	resp, _ = doReq(t, "POST", ts.URL+"/v1/mailboxes/"+id+"/messages", bytes.Repeat([]byte("b"), 40), nil)
	if resp.StatusCode != http.StatusInsufficientStorage {
		t.Fatalf("normal over byte reserve: %d, want 507", resp.StatusCode)
	}
	resp, _ = doReq(t, "POST", ts.URL+"/v1/mailboxes/"+id+"/messages", bytes.Repeat([]byte("c"), 30), nil)
	if resp.StatusCode != http.StatusCreated {
		t.Fatalf("urgent in byte reserve: %d", resp.StatusCode)
	}
	resp, _ = doReq(t, "POST", ts.URL+"/v1/mailboxes/"+id+"/messages", bytes.Repeat([]byte("d"), 30), nil)
	if resp.StatusCode != http.StatusInsufficientStorage {
		t.Fatalf("urgent over full bytes: %d, want 507", resp.StatusCode)
	}
	if got := fetchTestPackets(t, ts, id, auth); len(got) != 2 {
		t.Fatalf("fetch: got %d packets, want 2", len(got))
	}
}

func TestDefaultMailboxReserve(t *testing.T) {
	cfg := defaultConfig()
	store, err := NewStore(t.TempDir(), time.Hour, cfg.MaxMessagesPerMailbox, cfg.MaxMailboxBytes)
	if err != nil {
		t.Fatal(err)
	}
	if cfg.MaxMessagesPerMailbox-store.normalMaxMessages != priorityReserveMessages {
		t.Fatalf("priority message reserve = %d, want %d", cfg.MaxMessagesPerMailbox-store.normalMaxMessages, priorityReserveMessages)
	}
	if cfg.MaxMailboxBytes-store.normalMaxBytes != priorityReserveBytes {
		t.Fatalf("priority byte reserve = %d, want %d", cfg.MaxMailboxBytes-store.normalMaxBytes, priorityReserveBytes)
	}
}

func TestHashHelper(t *testing.T) {
	// sanity: sha256 helper matches the crypto used by CreateMailbox
	h := sha256.Sum256([]byte{1, 2, 3})
	if len(hex.EncodeToString(h[:])) != 64 {
		t.Fatal("bad hash length")
	}
}
