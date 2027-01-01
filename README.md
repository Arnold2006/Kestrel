# Kestrel

Kestrel is a private messenger for Windows 11. It works with Kestrel Server, a
blind relay that stores sealed packets and cannot read them. You can run the
server yourself or use a server you trust.

Kestrel is built for small groups that want strong encryption without a Big
Tech account, phone number, cloud backup or advertising service. To try it,
download the latest Windows installer from the
[Releases page](https://github.com/Arnold2006/Kestrel/releases/latest).

## A scenario where Kestrel is the better choice

Imagine a small legal aid office with three lawyers and one assistant. They
help people with housing and family cases. They send case notes, photos of
documents and short video clips to each other and to a client.

A Big Tech messenger can carry those messages. But the office must first make
accounts on someone else's service. Many services ask for a phone number.
The provider keeps the account, the servers and the terms. It can block
accounts, change features or be required to hand over data it holds. Contact
lists, backups and account recovery often sit in that provider's cloud. The
office cannot inspect or control that service.

With Kestrel, the office runs Kestrel Server on its own Debian machine. Each
person installs the Windows app on their PC. The server has no sign-up page,
no phone numbers and no email addresses. Users swap invite codes in person.
The app encrypts every message, photo and file on each PC before it leaves.
The server stores only sealed bytes in random mailboxes and has no key to
open them. All server traffic goes through Tor, so the server does not learn
the users' IP addresses, and the PCs do not learn the server's real address.
When the server is down, the office can still open its saved messages and
media on the PC. When the connection returns, sending works again.

The office does not hand its client data to a Big Tech company. It owns the
server, controls the network path and can read the source code. The remaining
limits are listed in [What Kestrel does not hide](#what-kestrel-does-not-hide).

## Why Kestrel is different from Big Tech messengers

Many Big Tech messengers use strong encryption too. The difference is who
runs the service, what data it can collect and who holds the keys.

- **No phone number or email account.** A Kestrel user is a local vault with a
  username and passphrase. The server never sees the username, passphrase or
  real-world identity. Contacts use random-looking invite codes, not phone
  address books.
- **Your server, your rules.** You can run Kestrel Server on your own
  machine. No third-party cloud account, ad network, contact sync or key
  backup sits between you and the person you write to.
- **Encryption only on the PCs.** End-to-end encryption means only the
  sender's PC and the receiver's PC hold the keys. Kestrel encrypts each
  message and file on your Windows PC and decrypts it on the other person's
  PC. The server never gets your private keys, vault key or file keys. There
  is no server-side key escrow or recovery service.
- **No cloud copy of your chats.** Your account, contacts, messages and media
  live in your user folder on your PC in encrypted form. You can still read
  old messages and open saved media when the server is offline.
- **IP address privacy by default.** Kestrel bundles Tor. The default server
  setup publishes only a `.onion` address, so both sides hide their IP
  addresses. Kestrel refuses unsafe plain `http://` server addresses on the
  normal internet.
- **Blind relay with limited storage.** The server stores sealed packets for
  mailboxes. It checks the mailbox read key during requests and stores only a
  hash of it, not the key. Packets expire after 14 days by default. The server
  cannot open messages or files.
- **Open code.** The client and server are in this repository. You can read
  the code, build both parts and test the flow yourself.

## How privacy and encryption work

### Account and keys

When you create a user, the app makes an Ed25519 identity key pair on your PC.
The public key is your user ID. The private key stays in your encrypted vault.
The app also makes a random mailbox ID, a random mailbox read key and a
separate Ed25519 rate key pair for the server rate limit. Your invite code
holds your user ID, mailbox ID, public prekeys and a signature. It never holds
your read key or private keys.

### Local vault

Your account, contacts, messages and media keys are stored in `kestrel.vault`
in your user folder. Your passphrase goes through Argon2id, a slow hash that
makes guessing hard, with a random salt. HKDF-SHA256 derives the vault key.
The vault is sealed with XChaCha20-Poly1305, which encrypts the data and
detects any change. The passphrase, vault key and private keys never go to the
server.

### Messages

The first message to a contact starts an X3DH session with X25519 key
exchange, a signed prekey and a one-time prekey. Then a Double Ratchet makes a
new key for each packet. Every packet is encrypted with XChaCha20-Poly1305,
and the header is bound to it, so a changed header or changed bytes fails the
check. Kestrel rejects replayed packets, uses each one-time prekey once and
pads messages to 256-byte steps so the server does not learn the exact
length. Group messages are encrypted separately for every other member.

### Files and media

Images, videos, ZIP and RAR files are split into 600 KiB chunks. Each chunk
travels inside a sealed packet, just like a text message. The file is locked
locally with XChaCha20-Poly1305 using a key derived with HKDF-SHA256 from the
account read key and random media ID. The server sees the same kind of opaque
packets as for text. Kestrel opens images and videos in its own viewer from
memory and writes nothing to the Windows temp folder.

### Tor and the server

Kestrel includes its own `tor.exe` and sends all server traffic through it.
The default server install listens only on `127.0.0.1:8422` and publishes a v3
`.onion` service through Tor. Tor hides the client's IP address from the
server and hides the server's real IP address from the client.

Kestrel Server is a blind relay. It stores sealed packets, the time they
arrived, a SHA-256 hash of each mailbox read key and the last heartbeat time.
It has no keys to decrypt packets. It does not store readable message text,
file bytes or contact names. The server limits packet size and count and
deposit rates. Packets also expire after 14 days. These rules reduce abuse
and stored data.

### Offline access and send control

Login opens your local user folder first. Saved messages and media stay
readable while Tor or the server is offline. The **Send** button and the
**+** file button stay gray until Tor is connected and the server check
succeeds.
Kestrel keeps trying in the background and turns sending on when both are
ready.

## What Kestrel does not hide

Kestrel protects message content and IP addresses, but it is not complete
anonymity. Be clear about the limits:

- **Server metadata:** the server still sees which random mailbox IDs are
  active, packet count and sizes, priority flags, arrival and fetch times, and
  heartbeat or online times. The first packet of a new chat shows the sender's
  public user ID, and its deposit signature uses the rate key. A curious
  server operator can link those values to a mailbox, but they do not give a
  real name. Text packets are small and file chunks are large.
- **Tor patterns:** Tor hides IP addresses, not all traffic patterns. An
  observer may notice when two mailboxes talk at the same time.
- **Malicious server:** a broken or hostile server can drop, delay or keep
  copies of packets. It still cannot decrypt them.
- **Your PC:** anyone who gets your passphrase or access to your unlocked
  computer can open your vault. There is no password recovery.
- **Invite codes:** anyone who gets your invite code knows your user ID and
  mailbox ID. They can check your online status and put packets in your
  mailbox. Share invite codes only with people you trust.
- **Platform:** the client runs on Windows 11 and keeps each user in a local
  folder on that PC. It is not a phone app and has no cloud sync across
  devices. Kestrel is not a certified compliance product.

## Project layout

- `client/` - the Windows 11 client: WPF app, core library, tests and MSI
  installer. See [client/README.md](client/README.md).
- `server/` - Kestrel Server: Go relay code, tests, build script and the
  Debian 13 install and hardening script. See [server/README.md](server/README.md).
- [FOR_DUMMIES.md](FOR_DUMMIES.md) - a plain-language guide to the full design.

The two parts are independent. The client and the server share only the HTTP
API v1 and the packet format.

## Quick start

Client (needs .NET 10 SDK, WiX 5 and the Tor expert bundle 16.0.4 files in
`client/Kestrel.App/Tor/` that match `client/tor-checksums.sha256`):

```
powershell -ExecutionPolicy Bypass -File client/build.ps1
```

Server (needs Go):

```
cd server
go test ./...
./build.sh amd64
```
