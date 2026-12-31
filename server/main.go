// Kestral Server - blind store-and-forward relay for the Kestrel messenger.
//
// The server never sees message keys or plaintext. It only stores opaque
// packets in mailboxes and reports signed heartbeats as an online flag.
// It listens on loopback only; Tor publishes it as an onion service.
package main

import (
	"bufio"
	"context"
	"flag"
	"fmt"
	"log"
	"net"
	"net/http"
	"os"
	"os/signal"
	"strconv"
	"strings"
	"syscall"
	"time"
)

const (
	defaultConfigPath = "/kestrel/server/kestral-server.conf"
	defaultDataDir    = "/kestrel/mailbox"
)

type Config struct {
	Listen                string
	DataDir               string
	MessageTTLDays        int
	MaxPacketBytes        int64
	MaxMessagesPerMailbox int
	MaxMailboxBytes       int64
}

func defaultConfig() Config {
	return Config{
		Listen:         "127.0.0.1:8422",
		DataDir:        defaultDataDir,
		MessageTTLDays: 14,
		MaxPacketBytes: 1048576,
		// 5 GiB lets an offline user receive several large files.
		// 10,000 packets covers 5 GiB of 1 MiB packets, the largest allowed.
		MaxMessagesPerMailbox: 10000,
		MaxMailboxBytes:       5 * 1024 * 1024 * 1024,
	}
}

// loadConfig reads a simple "key = value" file. Unknown keys are an error,
// so a config that does not match the binary fails at startup.
func loadConfig(path string) (Config, error) {
	cfg := defaultConfig()
	f, err := os.Open(path)
	if err != nil {
		return cfg, err
	}
	defer f.Close()

	sc := bufio.NewScanner(f)
	lineNo := 0
	for sc.Scan() {
		lineNo++
		line := strings.TrimSpace(sc.Text())
		if line == "" || strings.HasPrefix(line, "#") {
			continue
		}
		key, val, ok := strings.Cut(line, "=")
		if !ok {
			return cfg, fmt.Errorf("line %d: expected 'key = value'", lineNo)
		}
		key = strings.TrimSpace(key)
		val = strings.TrimSpace(val)
		parseInt := func() (int64, error) {
			n, err := strconv.ParseInt(val, 10, 64)
			if err != nil {
				return 0, fmt.Errorf("line %d: %s must be a number", lineNo, key)
			}
			return n, nil
		}
		switch key {
		case "listen":
			cfg.Listen = val
		case "data_dir":
			cfg.DataDir = val
		case "message_ttl_days":
			n, err := parseInt()
			if err != nil {
				return cfg, err
			}
			cfg.MessageTTLDays = int(n)
		case "max_packet_bytes":
			n, err := parseInt()
			if err != nil {
				return cfg, err
			}
			cfg.MaxPacketBytes = n
		case "max_messages_per_mailbox":
			n, err := parseInt()
			if err != nil {
				return cfg, err
			}
			cfg.MaxMessagesPerMailbox = int(n)
		case "max_mailbox_bytes":
			n, err := parseInt()
			if err != nil {
				return cfg, err
			}
			cfg.MaxMailboxBytes = n
		default:
			return cfg, fmt.Errorf("line %d: unknown key %q", lineNo, key)
		}
	}
	if err := sc.Err(); err != nil {
		return cfg, err
	}
	return cfg, cfg.validate()
}

func (c Config) validate() error {
	host, port, err := net.SplitHostPort(c.Listen)
	if err != nil {
		return fmt.Errorf("listen must be host:port: %w", err)
	}
	if port == "" {
		return fmt.Errorf("listen port is empty")
	}
	ip := net.ParseIP(host)
	if ip == nil || !ip.IsLoopback() {
		if host != "localhost" {
			return fmt.Errorf("listen address %q is not loopback; Kestral Server must not listen publicly", c.Listen)
		}
	}
	if c.DataDir == "" {
		return fmt.Errorf("data_dir is empty")
	}
	if c.MessageTTLDays < 1 {
		return fmt.Errorf("message_ttl_days must be at least 1")
	}
	if c.MaxPacketBytes < 1024 {
		return fmt.Errorf("max_packet_bytes must be at least 1024")
	}
	if c.MaxMessagesPerMailbox < 1 || c.MaxMailboxBytes < c.MaxPacketBytes {
		return fmt.Errorf("mailbox limits are invalid")
	}
	return nil
}

func main() {
	configPath := flag.String("config", defaultConfigPath, "path to config file")
	flag.Parse()

	log.SetFlags(log.LstdFlags | log.LUTC)
	log.SetPrefix("kestral-server: ")

	cfg, err := loadConfig(*configPath)
	if err != nil {
		log.Fatalf("config: %v", err)
	}

	store, err := NewStore(cfg.DataDir, time.Duration(cfg.MessageTTLDays)*24*time.Hour,
		cfg.MaxMessagesPerMailbox, cfg.MaxMailboxBytes)
	if err != nil {
		log.Fatalf("store: %v", err)
	}
	store.maxPacket = cfg.MaxPacketBytes

	srv := NewServer(cfg, store)

	ln, err := net.Listen("tcp", cfg.Listen)
	if err != nil {
		log.Fatalf("listen: %v", err)
	}
	httpSrv := &http.Server{
		Handler:           srv.Handler(),
		ReadHeaderTimeout: 10 * time.Second,
		// A large upload or fetch can take time over a slow Tor link.
		ReadTimeout:    120 * time.Second,
		WriteTimeout:   120 * time.Second,
		IdleTimeout:    60 * time.Second,
		MaxHeaderBytes: 16 << 10,
	}

	stopCleanup := make(chan struct{})
	go func() {
		t := time.NewTicker(30 * time.Minute)
		defer t.Stop()
		for {
			select {
			case <-t.C:
				store.Cleanup()
			case <-stopCleanup:
				return
			}
		}
	}()

	sig := make(chan os.Signal, 1)
	signal.Notify(sig, syscall.SIGINT, syscall.SIGTERM)
	done := make(chan error, 1)
	go func() { done <- httpSrv.Serve(ln) }()

	log.Printf("mailbox limits: max_mailbox_bytes=%d max_messages_per_mailbox=%d message_ttl_days=%d",
		cfg.MaxMailboxBytes, cfg.MaxMessagesPerMailbox, cfg.MessageTTLDays)
	log.Printf("listening on %s (loopback only)", cfg.Listen)

	select {
	case s := <-sig:
		log.Printf("signal %s: shutting down", s)
		ctx, cancel := context.WithTimeout(context.Background(), 10*time.Second)
		defer cancel()
		_ = httpSrv.Shutdown(ctx)
		close(stopCleanup)
	case err := <-done:
		if err != nil && err != http.ErrServerClosed {
			log.Fatalf("serve: %v", err)
		}
	}
}
