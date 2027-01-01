# Kestrel for Dummies

Kestrel is a private chat app for Windows. It works with Kestrel Server, a
blind relay that stores sealed packets and cannot read them.

Think of the server as a post office with lockers. Your app writes a message
and seals it. The server puts the sealed packet in the other person's locker.
The other app takes it and opens it. The server has no key to open it.

**In short: the server never learns who you are in real life, where you are,
or the keys that protect your messages and files.** It never gets your real
name, email address, phone number or IP address. It never gets your
passphrase, private keys, vault key, message keys or file keys. **Your Kestrel
app encrypts every message and file on your PC before it leaves, and decrypts
every incoming message and file on your PC. No server or other machine does
this for you.** The only secret key the server sees is the mailbox read key,
during requests. It stores only a hash of that key, and the key cannot open a
message or file. The app also sends a public rate key with each deposit for
the rate limit. That key is not secret and is not your user ID. For your
messages and files, the server holds only sealed bytes that it cannot open.

## The two parts

- The **Kestrel app** runs on your Windows PC. It keeps your keys, vault,
  contacts and messages. It encrypts and decrypts everything on your PC.
- **Kestrel Server** runs on a Debian server. It stores sealed packets in
  mailboxes for users who are offline. It cannot open them.

## First, the app starts Tor

Tor is a network that hides your IP address. An IP address is the number that
shows where a computer is on the internet.

Kestrel includes its own `tor.exe`. It starts Tor after you log in with
your username and passphrase. Kestrel opens your user folder first, so you
can read your saved messages and media even when the server is offline.
Kestrel checks the server in the background. While Tor or the server is
not ready, the **Send** button is gray and you cannot send a message or a
file. Kestrel keeps trying to connect. The top bar shows a light: green
means Tor is ready, gray means it is starting, and red means Tor is off.
All server traffic goes through Tor.

The server listens only on its own local address, `127.0.0.1:8422`. This is
a loopback address: it accepts connections only from the same computer. Tor
publishes the server as a v3 onion service. Its address ends in `.onion`.

So the server does not see your real IP address, and your computer does not
learn the server's real IP address.

Use the `.onion` address, or an `https://` address for another server.
Kestrel refuses a plain `http://` address that is not `.onion`, because a
normal internet path could show your mailbox read key to a Tor exit node.
Kestrel allows plain `http://` only for a local test address on the same
computer.

## Your account and keys

When you create a user, the app makes four things on your computer:

- An **Ed25519 identity key pair**. Ed25519 is a signing key type. The public
  key is your user ID, shown as 64 hex characters. The private key stays in
  your vault.
- A random **mailbox ID**. This is the name of your locker on the server.
- A random **mailbox read key**. Only this key can fetch and delete your
  packets.
- A separate **rate key** pair for the deposit rate limit. The public key
  signs each deposit, and the private key stays in your vault. The rate key
  is not your user ID. Old accounts get a rate key at first login.

Your invite code holds your user ID, mailbox ID, public prekeys and a
signature. The signature covers the signed prekey and its ID, checked with
your user ID. It does not cover the mailbox ID, one-time prekey or name. The
code never holds your read key or private keys. Give one invite code to one
contact. Anyone who has your invite code can add themselves to your contacts
and can put packets in your mailbox.

Your account is stored in `kestrel.vault` in your user folder. Your
passphrase goes through Argon2id, a slow hash that makes guessing hard, with
a random salt. HKDF-SHA256 derives the vault key from that result. The vault
is locked with XChaCha20-Poly1305, which encrypts the data and detects any
change. The server never gets your passphrase, vault key or private keys.
**Those secret keys stay on your PC. They never go to the server.**

## The server mailbox

The server keeps one folder for each mailbox ID. It stores:

- Sealed packets and the time they arrived.
- A SHA-256 hash of your mailbox read key. It does not keep the raw key.
- Your last heartbeat time.

The server has no keys to decrypt packets. It does not store your message
text, file bytes or contact names.

How the app uses the mailbox:

- **Create:** the app sends the mailbox ID and read key to the server. The
  server stores only the hash of the read key.
- **Deposit:** the app sends a sealed packet to another mailbox and signs
  the deposit with the account rate key. The request carries the rate public
  key and the signature. The server checks the signature and limits how much
  each sender can deposit. Old clients send unsigned deposits and share one
  limit for each mailbox. With or without a signature, anyone who knows a
  mailbox ID can deposit a packet, but only the owner can fetch or delete
  packets.
- **Fetch:** the app sends the read key in a request header. It also sends
  `X-Kestrel-Priority: high` to ask for high-priority packets first. The
  server compares the read key with the stored hash and returns up to 8
  packets. It removes those packets from the mailbox. A fetch without the
  priority header gets packets in arrival order, as before.
- **Heartbeat:** the app checks in about once a minute while unlocked. The
  server records the time. A contact can ask the open status endpoint, a
  server address that needs no key, whether a mailbox was online in the last
  120 seconds and when it was last seen. The app asks this for each contact
  every 15 seconds.

By default, a mailbox holds up to 5 GB (5 GiB) and up to 10,000 packets.
Both limits apply. Packets expire after 14 days.

Text messages, group text, contact requests, profile pictures, group invites
and group leave notices are marked **high priority**. The first packet of a
new chat is marked high priority too, because it carries the keys needed to
open later packets. File chunks are normal priority. The server sends
high-priority packets first. It also keeps 500 packet slots and 8 MiB of each
mailbox free for high-priority packets, so a full queue of file chunks cannot
block them. The server can see which packets are marked high priority, but it
cannot tell whether a marked packet holds text or something else.

The 5 GB counts sealed packet bytes, not original file bytes. A 500 MB file
uses about 700 MB of mailbox space, so 5 GB holds about seven 500 MB files.

Deposits have a rate limit. A sender can send up to about 120 packets or
64 MiB each minute to one mailbox, and up to 360 packets or 192 MiB each
minute in total. Unsigned old clients share a limit of 120 packets or 64 MiB
each minute for each mailbox. All deposits together are capped at 1200
packets or 512 MiB each minute. When a limit is reached, the server answers
`429` with the number of seconds to wait. The app waits that time plus up to
one second of random delay and sends the same packet again. Old clients do
not sign and do not wait when a limit is reached. With an old client, a large
file to one person can stop with an error after about 64 MiB in one minute.
The updated app waits and continues.

## Sending a message

1. Your app writes a small text record. This is JSON, a simple text format.
   It holds the message type, text and time. The app pads it to steps of 256
   bytes so the server does not learn the exact length.
2. The first message to a contact starts **X3DH**, a standard key agreement.
   It mixes your identity key, the contact's signed prekey and a one-time
   prekey using X25519 key exchange. X25519 is the math that combines keys.
   Both apps get the same shared secret. Your app then starts a **Double
   Ratchet**, which makes a new key for each packet.
3. The app encrypts the packet with **XChaCha20-Poly1305**. This algorithm
   encrypts the data and detects changes. It also checks the packet header,
   so a changed header or changed bytes fails the check.
4. The app sends the packet through Tor to the other person's mailbox.
5. The other app fetches it with the read key, deletes it from the server and
   decrypts it with the matching key.

A replayed packet is rejected. Packets that arrive out of order can still
work, up to a fixed limit. Each one-time prekey is used once and then
replaced. Old prekeys are kept for a while so older invite codes still work.

## Sending a file

Images, videos, ZIP and RAR files are split into chunks of 600 KiB. Each
chunk goes inside a normal sealed packet. The receiver joins the chunks and
saves one sealed file, `.kmedia`, in the user media folder.

You can pick several files at once in the file picker. Kestrel sends them one
after the other, and each file is one message. If one chosen file is not
allowed, Kestrel sends none of them and says which file has the problem.

The local file key comes from the account read key and the random media ID
through HKDF-SHA256. HKDF-SHA256 derives one key from another. The file is
locked with XChaCha20-Poly1305. The server sees the same kind of sealed
packets as for text.

A file can be up to 500 MB and uses up to 854 packets. If a mailbox is full,
the sender waits and tries again after the receiver fetches. A text message
sent during a large file transfer is marked high priority, so the other app
can receive it before the remaining file chunks. A text packet can arrive
ahead of many queued file chunks. The app then keeps up to 10,500 skipped
packet keys so it can open the file chunks later.

Group messages and files are encrypted separately for every other member
through the normal one-to-one session. Each member's mailbox gets its own
sealed packet.

## What the server never knows, and what it can still see

- **Who you are:** the server never learns your real name, email address or
  phone number. Kestrel has no online sign-up. Setup asks for a username and
  passphrase. The username names your folder on your PC and shows as your
  display name in your invite code. The server never sees it. The server sees
  random mailbox IDs. In the first packet of a new chat it also sees the
  sender's public user ID, a random-looking value. It can link that user ID to
  a mailbox, but the value does not say who the person is in real life.
- **Where you are:** the server never sees your IP address or your network.
  Tor hides your IP address, and connections reach the server through the
  onion service. Your app does not learn the server's real IP address either.
- **Your secret keys:** the server never gets your passphrase, vault key,
  private keys (including the rate key's private key), or the keys that
  encrypt messages and files. Those keys are made on your PC and stay there.
- **Your mailbox read key:** the app sends this key in create, fetch and
  heartbeat requests, so the server sees it while it handles each request.
  The server stores only a SHA-256 hash of it, not the key itself. This key
  only lets the owner fetch and delete packets. It cannot decrypt a message or
  a file.
- **Messages and files:** every message and file is encrypted on your PC by
  the Kestrel app before it leaves, and decrypted on your PC by the Kestrel
  app after it arrives. **Encryption and decryption happen only on the PCs of
  the people in the chat, inside Kestrel, and nowhere else.** The server sees
  only sealed bytes for your messages and files, and it has no key to open
  them.
- **Your vault:** only you can open it with your passphrase. The server never
  gets it.
- **Rate key:** each deposit carries a rate public key and a signature. The
  rate key is a stable pseudonym: the server can see that one account
  deposited packets to different mailboxes. It is not your user ID. But the
  first packet of a new chat carries your user ID, and that deposit is signed
  with your rate key, so a curious server operator can link that rate key to
  your user ID at that moment.
- **What the server can still see:** which mailbox IDs are active, packet
  count and sizes, which packets are marked high priority, when packets
  arrive, when they are fetched, and heartbeat or online times. Padding hides
  small length differences, but text packets are small and file chunks are
  large.
- **Packet headers are not encrypted:** the first packet of a new chat shows
  the packet type, the sender's public user ID, an ephemeral public key and
  prekey numbers. Later packets show a ratchet header with a public key and
  counters. A deposit also shows the rate public key and the signature, and
  the server uses them for the rate limit. A curious server operator can link
  a public user ID to a mailbox but cannot read the message. A modified
  server could keep copies of packets or log metadata. It still cannot
  decrypt them.
- **Your invite code:** anyone who gets it knows your user ID and mailbox ID.
  They can check your online status and put packets in your mailbox. Share
  invite codes only with people you trust.

## What encryption does not protect

- If someone gets your passphrase or access to your unlocked computer, they
  can open your vault.
- A broken or malicious server can drop packets, delay them or keep copies.
  It cannot read them, but it can stop delivery.
- Tor hides IP addresses, not all patterns. If two mailboxes always talk at
  the same time, an observer may notice the pattern.

## One-sentence summary

Kestrel encrypts and decrypts every message and file on your PC, inside the
app, and nowhere else. The server never learns who you are in real life,
where you are or the keys that protect your messages and files. It only holds
sealed packets in a random mailbox until the other person logs in. The message
stays secret; the fact that a mailbox got packets, and when, is still visible
to the server.
