package main

import (
	"sync"
	"time"
)

// Deposit rate limiting uses token buckets. Each bucket holds one minute of
// allowance and refills once per whole second. Tokens are counted in 1/60 of
// a packet or a byte, so the math stays exact with whole-second refills.
const (
	rateMaxPerMin     = int64(1) << 50
	rateUnitsPerToken = int64(60)
	rateFullSeconds   = int64(60)
	rateIdleTTL       = 10 * time.Minute
	rateMaxEntries    = 10000
	rateSweepEvery    = time.Minute
)

type rateRow struct {
	PacketsPerMin int64
	BytesPerMin   int64
}

func rowEnabled(r rateRow) bool {
	return r.PacketsPerMin > 0 || r.BytesPerMin > 0
}

type rateBucket struct {
	packetsUnits int64
	bytesUnits   int64
	last         time.Time
	ready        bool
}

func (b *rateBucket) init(now time.Time, r rateRow) {
	b.packetsUnits = 0
	if r.PacketsPerMin > 0 {
		b.packetsUnits = r.PacketsPerMin * rateUnitsPerToken
	}
	b.bytesUnits = 0
	if r.BytesPerMin > 0 {
		b.bytesUnits = r.BytesPerMin * rateUnitsPerToken
	}
	b.last = now
	b.ready = true
}

// refill adds the allowance for every whole second since the last refill.
func (b *rateBucket) refill(now time.Time, r rateRow) {
	if !b.ready {
		b.init(now, r)
		return
	}
	if now.Before(b.last) {
		b.last = now
		return
	}
	secs := int64(now.Sub(b.last) / time.Second)
	if secs <= 0 {
		return
	}
	if secs >= rateFullSeconds {
		if r.PacketsPerMin > 0 {
			b.packetsUnits = r.PacketsPerMin * rateUnitsPerToken
		}
		if r.BytesPerMin > 0 {
			b.bytesUnits = r.BytesPerMin * rateUnitsPerToken
		}
		b.last = now
		return
	}
	if r.PacketsPerMin > 0 {
		b.packetsUnits += r.PacketsPerMin * secs
		if capUnits := r.PacketsPerMin * rateUnitsPerToken; b.packetsUnits > capUnits {
			b.packetsUnits = capUnits
		}
	}
	if r.BytesPerMin > 0 {
		b.bytesUnits += r.BytesPerMin * secs
		if capUnits := r.BytesPerMin * rateUnitsPerToken; b.bytesUnits > capUnits {
			b.bytesUnits = capUnits
		}
	}
	b.last = b.last.Add(time.Duration(secs) * time.Second)
}

// waitForCost returns how many whole seconds the bucket needs to pay costUnits.
func waitForCost(tokensUnits, costUnits, perMin int64) (int64, bool) {
	if tokensUnits >= costUnits {
		return 0, true
	}
	deficit := costUnits - tokensUnits
	secs := (deficit + perMin - 1) / perMin
	if secs < 1 {
		secs = 1
	}
	if secs > rateFullSeconds {
		secs = rateFullSeconds
	}
	return secs, false
}

// check refills the bucket and reports whether it can pay one packet of size
// bytes. When it cannot, wait is the longest wait across the enabled checks.
func (b *rateBucket) check(r rateRow, now time.Time, size int64) (wait int64, ok bool) {
	b.refill(now, r)
	ok = true
	if r.PacketsPerMin > 0 {
		w, pass := waitForCost(b.packetsUnits, rateUnitsPerToken, r.PacketsPerMin)
		if !pass {
			ok = false
			if w > wait {
				wait = w
			}
		}
	}
	if r.BytesPerMin > 0 {
		w, pass := waitForCost(b.bytesUnits, size*rateUnitsPerToken, r.BytesPerMin)
		if !pass {
			ok = false
			if w > wait {
				wait = w
			}
		}
	}
	return wait, ok
}

func (b *rateBucket) consume(r rateRow, size int64) {
	if r.PacketsPerMin > 0 {
		b.packetsUnits -= rateUnitsPerToken
	}
	if r.BytesPerMin > 0 {
		b.bytesUnits -= size * rateUnitsPerToken
	}
}

func (b *rateBucket) refund(r rateRow, size int64) {
	if r.PacketsPerMin > 0 {
		b.packetsUnits += rateUnitsPerToken
		if capUnits := r.PacketsPerMin * rateUnitsPerToken; b.packetsUnits > capUnits {
			b.packetsUnits = capUnits
		}
	}
	if r.BytesPerMin > 0 {
		b.bytesUnits += size * rateUnitsPerToken
		if capUnits := r.BytesPerMin * rateUnitsPerToken; b.bytesUnits > capUnits {
			b.bytesUnits = capUnits
		}
	}
}

type rateEntry struct {
	bucket rateBucket
	seen   time.Time
}

type rateLimiter struct {
	mu sync.Mutex

	senderMailbox   rateRow
	senderTotal     rateRow
	unsignedMailbox rateRow
	global          rateRow

	entries     map[string]*rateEntry
	globalEntry rateEntry

	now          func() time.Time
	idleTTL      time.Duration
	maxEntries   int
	lastSweep    time.Time
	lastSweepSet bool
}

func newRateLimiter(cfg Config) *rateLimiter {
	return &rateLimiter{
		senderMailbox: rateRow{
			PacketsPerMin: cfg.RateSenderMailboxPacketsPerMin,
			BytesPerMin:   cfg.RateSenderMailboxBytesPerMin,
		},
		senderTotal: rateRow{
			PacketsPerMin: cfg.RateSenderTotalPacketsPerMin,
			BytesPerMin:   cfg.RateSenderTotalBytesPerMin,
		},
		unsignedMailbox: rateRow{
			PacketsPerMin: cfg.RateUnsignedMailboxPacketsPerMin,
			BytesPerMin:   cfg.RateUnsignedMailboxBytesPerMin,
		},
		global: rateRow{
			PacketsPerMin: cfg.RateGlobalPacketsPerMin,
			BytesPerMin:   cfg.RateGlobalBytesPerMin,
		},
		entries:    make(map[string]*rateEntry),
		now:        time.Now,
		idleTTL:    rateIdleTTL,
		maxEntries: rateMaxEntries,
	}
}

type rateCharge struct {
	entry *rateEntry
	row   rateRow
	size  int64
}

// rateReservation is one accepted rate check. Call Refund when the deposit
// fails, so a failed deposit does not use the allowance.
type rateReservation struct {
	limiter  *rateLimiter
	charges  []rateCharge
	refunded bool
}

// reserve checks every bucket that applies to one deposit. senderHex is empty
// for an unsigned deposit. When the deposit can go ahead, reserve returns a
// reservation. When it cannot, reserve returns the number of seconds to wait.
// New entries are added only after every check passes.
func (l *rateLimiter) reserve(senderHex, mailboxID string, size int64) (*rateReservation, int64) {
	l.mu.Lock()
	defer l.mu.Unlock()
	now := l.now()
	l.sweepLocked(now)

	// Check the global backstop first, so a global rejection does not add or
	// evict any sender entries.
	if rowEnabled(l.global) {
		if w, pass := l.globalEntry.bucket.check(l.global, now, size); !pass {
			return nil, clampWait(w)
		}
	}

	type candidate struct {
		key      string
		row      rateRow
		entry    *rateEntry
		existing bool
	}
	candidates := make([]candidate, 0, 2)
	addCandidate := func(key string, row rateRow) {
		if !rowEnabled(row) {
			return
		}
		if e, ok := l.entries[key]; ok {
			e.seen = now
			candidates = append(candidates, candidate{key: key, row: row, entry: e, existing: true})
			return
		}
		e := &rateEntry{seen: now}
		e.bucket.init(now, row)
		candidates = append(candidates, candidate{key: key, row: row, entry: e})
	}
	if senderHex != "" {
		addCandidate("sm:"+senderHex+":"+mailboxID, l.senderMailbox)
		addCandidate("st:"+senderHex, l.senderTotal)
	} else {
		addCandidate("um:"+mailboxID, l.unsignedMailbox)
	}

	var wait int64
	ok := true
	for _, c := range candidates {
		w, pass := c.entry.bucket.check(c.row, now, size)
		if !pass {
			ok = false
			if w > wait {
				wait = w
			}
		}
	}
	if !ok {
		return nil, clampWait(wait)
	}

	res := &rateReservation{limiter: l, charges: make([]rateCharge, 0, len(candidates)+1)}
	if rowEnabled(l.global) {
		l.globalEntry.bucket.consume(l.global, size)
		res.charges = append(res.charges, rateCharge{entry: &l.globalEntry, row: l.global, size: size})
	}
	for _, c := range candidates {
		if !c.existing {
			l.insertLocked(c.key, c.entry, now)
		}
		c.entry.bucket.consume(c.row, size)
		res.charges = append(res.charges, rateCharge{entry: c.entry, row: c.row, size: size})
	}
	return res, 0
}

func clampWait(wait int64) int64 {
	if wait < 1 {
		return 1
	}
	if wait > rateFullSeconds {
		return rateFullSeconds
	}
	return wait
}

// Refund returns the allowance of a deposit that did not get stored.
func (r *rateReservation) Refund() {
	if r == nil || r.refunded {
		return
	}
	r.refunded = true
	l := r.limiter
	l.mu.Lock()
	defer l.mu.Unlock()
	now := l.now()
	for _, c := range r.charges {
		c.entry.bucket.refill(now, c.row)
		c.entry.bucket.refund(c.row, c.size)
	}
}

func (l *rateLimiter) insertLocked(key string, e *rateEntry, now time.Time) {
	if len(l.entries) >= l.maxEntries {
		l.sweepIdleLocked(now)
	}
	for len(l.entries) >= l.maxEntries && len(l.entries) > 0 {
		l.evictOldestLocked()
	}
	l.entries[key] = e
}

func (l *rateLimiter) sweepLocked(now time.Time) {
	if l.lastSweepSet && !now.Before(l.lastSweep) && now.Sub(l.lastSweep) < rateSweepEvery {
		return
	}
	l.lastSweep = now
	l.lastSweepSet = true
	l.sweepIdleLocked(now)
}

func (l *rateLimiter) sweepIdleLocked(now time.Time) {
	for key, e := range l.entries {
		if now.Sub(e.seen) > l.idleTTL {
			delete(l.entries, key)
		}
	}
}

func (l *rateLimiter) evictOldestLocked() {
	var oldestKey string
	var oldest time.Time
	first := true
	for key, e := range l.entries {
		if first || e.seen.Before(oldest) {
			oldestKey = key
			oldest = e.seen
			first = false
		}
	}
	if !first {
		delete(l.entries, oldestKey)
	}
}
