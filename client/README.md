# Kestrel client (Windows 11)

Kestrel is the desktop app for Kestral Server. It keeps your keys and
messages on your computer only. The server stores sealed packets and
cannot read them.

## Folders

- `Kestrel.Core`: keys, encryption, local vault, relay client. No UI.
- `Kestrel.App`: the WPF app (one window, small dialogs) plus the
  bundled Tor files in `Kestrel.App/Tor` (`tor.exe`, `geoip`, `geoip6`,
  from the Tor expert bundle 16.0.4).
- `Kestrel.Core.Tests`: tests for crypto, vault and the relay flow.
- `publish/`: ready-to-run app after `dotnet publish`.

## Build and test

You need the .NET 8 SDK, WiX 5 and the WiX UI extension. The Tor files
are not in git: put `tor.exe`, `geoip` and `geoip6` from the Tor expert
bundle 16.0.4 in `Kestrel.App/Tor/` before you build.

```
dotnet tool install --global wix --version 5.*
wix extension add -g WixToolset.UI.wixext/5.0.2
```

One script runs the tests, publishes the app and builds the installer
MSI:

```
powershell -ExecutionPolicy Bypass -File build.ps1
```

The installer is `dist\Kestrel-0.3.0-x64.msi`. The MSI and the app are
not signed, so Windows SmartScreen warns when you run them from the
internet.

## Install

1. Run `Kestrel-0.3.0-x64.msi` and accept the Windows admin prompt.
2. On the install folder page, click **Change** to pick the app folder.
   The default is `C:\Program Files\Kestrel`.
3. On the Data Folder page, choose where Kestrel keeps your encrypted
   data. The default is `C:\KestrelData`. Click **Change** to pick
   another folder. The installer writes this path to
   `HKLM\Software\Kestrel` (`DataDir`) and creates the folder so your
   Windows user can write in it.
4. The installer adds a Start menu shortcut and a desktop shortcut.
5. Uninstall from Windows Settings > Apps. If you install a newer
   version over an old one, the old app files are removed first.

Uninstall removes the app files, shortcuts and registry values only.
It never removes the files in your encrypted data folder, and it keeps
the pointer file (`%LOCALAPPDATA%\Kestrel\datadir.txt`), so your
account stays for the next install.

## First run

1. Write your name and a passphrase (8+ characters).
   The folder for your encrypted data is the one you chose in the
   installer (default `C:\KestrelData`). You can still click
   **Change…** to pick another folder here; the app then remembers
   that choice in `%LOCALAPPDATA%\Kestrel\datadir.txt`.
   The vault (`kestrel.vault`) and `settings.json` go in this folder.
   Click **Create my account**.
2. Open **Settings** and enter your server address (the `.onion` address).
3. Click **My invite code**. Give the code to a friend in another way.
   The window shows a QR image and the code text.
4. Your friend clicks **Add contact** and pastes your code.
   Do the same with your friend's code.
5. Write a message and click **Send**.

The app starts Tor by itself, hidden, with the bundled `tor.exe`. You
do not install Tor or change a proxy setting. The top bar shows a small
light: green means Tor is connected, gray means it is still starting,
and red means Tor is off (the app tries again every few seconds).
The app needs an internet connection.

## What the client does

- Account: one Ed25519 identity key pair. The public key (64 hex
  characters) is the user ID. A random 32-byte mailbox ID and read key
  are made for each account.
- Local vault: one file, `kestrel.vault`, in the data folder picked in
  the installer page (default `C:\KestrelData`) or later in the app.
  The pointer file `%LOCALAPPDATA%\Kestrel\datadir.txt` remembers the
  folder picked in the app. Without either, the app uses
  `%LOCALAPPDATA%\Kestrel`.
  The file key is made from your passphrase (Argon2id) and a random
  key that Windows DPAPI wraps for your Windows user. Both are needed.
  The store is sealed with XChaCha20-Poly1305.
- Contacts: an invite code holds the user ID, mailbox ID and the public
  prekeys, signed by the identity key. It never holds the read key.
- Encryption: X3DH (X25519, signed prekey, one-time prekey) to start a
  session, then Double Ratchet. Each packet is XChaCha20-Poly1305 and
  the header is bound to it.
- Tor: the app runs the bundled `tor.exe` as a hidden child process
  with a local SOCKS port, waits for "Bootstrapped 100%", then sends all
  server traffic through it. `tor.exe` is stopped when the app closes.
  The Tor data folder is `%LOCALAPPDATA%\Kestrel\tor`.
- Padding: messages are padded to 256-byte buckets.
- Heartbeat: about every 60 seconds, with ±15% jitter, while the app
  is unlocked and a relay is set.

## Tests in Kestrel.Core.Tests

- Padding round trip and size buckets.
- Invite code round trip, tampered code rejected.
- X3DH: both sides get the same secret, wrong recipient gets another
  secret, wrong prekey ID rejected.
- Double Ratchet: back-and-forth talk, out of order delivery, replay
  rejected, tampered packet rejected, wrong recipient rejected,
  state unchanged after a failed decrypt.
- Vault: create/unlock/save, wrong passphrase fails, tampered file
  fails, changed DPAPI key fails, no plaintext in the file.
- End to end through a fake relay: X3DH start, replies both ways,
  packets on the relay contain no plaintext.
- Heartbeat: jitter range, online status after heartbeat.
- Tor log: reads the bootstrap percent from Tor log lines.
- Data folder: missing or bad pointer file falls back to the default
  folder; a picked folder round-trips.

Run `dotnet test` to check them on your computer.

## Limits in this first version

- The invite code shows a QR image but the app cannot scan a camera QR
  yet. Use copy and paste.
- The invite carries one prekey bundle. Sharing one invite code with
  many people reuses the one-time prekey. For now, use one invite code
  per contact.
- The status endpoint is still open (API v1). It shows if a mailbox had
  a heartbeat in the last 120 seconds.
- Requests are not signed yet. A per-sender rate limit is not added yet.
  That is the next server step.
- There is no message delivery receipt and no offline queue limit
  warning in the app.
