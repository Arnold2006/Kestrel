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

The installer is `dist\Kestrel-0.9.4-x64.msi`. The MSI and the app are
not signed, so Windows SmartScreen warns when you run them from the
internet.

## Install

1. Run `Kestrel-0.9.4-x64.msi` as an administrator and accept the
   Windows admin prompt. One install adds the app for all Windows users
   on this computer.
2. On the install folder page, click **Change** to pick the app folder.
   The default is `C:\Program Files\Kestrel`.
3. On the Data Folder page, choose the base folder where Kestrel keeps
   all user data. The default is `C:\KestrelData`. Click **Change** to
   pick another folder. The installer writes this path to
   `HKLM\Software\Kestrel` (`DataDir`), creates the folder and lets
   signed-in Windows users write in it.
4. The installer adds a Start menu shortcut and a desktop shortcut for
   all users.
5. Uninstall from Windows Settings > Apps. If you install a newer
   version over an old one, the old app files are removed first.

Uninstall removes the app files, shortcuts and registry values only.
It never removes the files in your data folder, so your users stay for
the next install.

## Users and login

Kestrel users belong to the app, not to Windows. The installer sets the
base data folder once. Each Kestrel user has a folder named after the
username inside that base folder, for example `C:\KestrelData\Alice`.

- Every start shows a login screen. Write your username and passphrase
  (key) and click **Login**.
- Click **Create new user** to make a new Kestrel user. Write a username,
  a passphrase (8+ characters) and repeat the passphrase.
- The app does not show a list of users. The username you type finds
  the folder `<base>\<username>`.
- Usernames are not case sensitive. Use only letters, numbers, spaces,
  dots, dashes and underscores (at most 40 characters).
- Each Kestrel user has its own vault, settings, contacts, messages and
  Tor data folder (`<base>\<username>\tor`). Two Kestrel users can run
  in two app windows at the same time.
- New vaults use only the passphrase (Argon2id) and are not tied to a
  Windows user. You can log in with the same username and passphrase
  from any Windows user that can write in the base folder.
- A single old vault at the root of the base folder (version 0.5.0 and
  older) still opens. Log in with its username and passphrase; the app
  then moves it into `<base>\<username>` and upgrades it to the new
  portable vault. Old vaults made under another Windows user still need
  that Windows user for the first unlock.

## First run

1. Install the app. The installer picks the base data folder.
2. Start Kestrel. Click **Create new user**.
   Write your username and a passphrase (8+ characters).
   The app makes the folder `<base>\<username>` (for example
   `C:\KestrelData\Alice`) and seals your account there.
   Click **Create my account**.
3. Kestrel shows a reminder to add the server address.
   Click **Open settings** in the reminder (or **Settings** in the top bar
   later) and enter your server address (the `.onion` address).
   The reminder shows at each login until you add an address.
4. Click **My invite code**. Give the code to a friend in another way.
   The window shows a QR image and the code text.
5. Your friend clicks **Add contact** and pastes your code.
   Kestrel sends your friend's invite to you in a sealed contact request.
   Your app checks the invite signature and adds your friend to your contacts
   automatically. You do not need to add your friend's code too.
6. Write a message and click **Send**.

The app starts Tor by itself, hidden, with the bundled `tor.exe`. You
do not install Tor or change a proxy setting. The top bar shows a small
light: green means Tor is connected, gray means it is still starting,
and red means Tor is off (the app tries again every few seconds).
The app needs an internet connection.

## What the client does

- Account: one Ed25519 identity key pair. The public key (64 hex
  characters) is the user ID. A random 32-byte mailbox ID and read key
  are made for each account.
- Local vault: one file, `kestrel.vault`, in `<base>\<username>`. The
  base folder comes from the installer (default `C:\KestrelData`). If
  the installer value is missing, the fallback is
  `%LOCALAPPDATA%\Kestrel`.
  The file key is made from your passphrase with Argon2id and a random
  salt through HKDF-SHA256. The store is sealed with XChaCha20-Poly1305.
  Old version 1 vaults also used a Windows DPAPI key; the app opens them
  once and upgrades them to version 2.
- Contacts: an invite code holds the user ID, mailbox ID and the public
  prekeys, signed by the identity key. It never holds the read key.
- Contact request: when you add a contact, Kestrel sends your invite to
  that contact in one sealed packet. The packet is encrypted to the contact
  and needs no chat session. If Tor or the server is not ready, Kestrel
  tries again later. The receiver adds the sender only when the invite has
  a valid signature and its user ID matches the key that sent the packet.
  The request does not add a chat message.
- Encryption: X3DH (X25519, signed prekey, one-time prekey) to start a
  session, then Double Ratchet. Each packet is XChaCha20-Poly1305 and
  the header is bound to it.
- Tor: the app runs the bundled `tor.exe` as a hidden child process
  with a local SOCKS port, waits for "Bootstrapped 100%", then sends all
  server traffic through it. `tor.exe` is stopped when the app closes
  or locks. The Tor data folder is `<base>\<username>\tor`, so two
  Kestrel users can run at the same time.
- Padding: messages are padded to 256-byte buckets.
- Images and videos: click **Image or video**, pick a file (up to 50 MB),
  and Kestrel sends it as ordered encrypted chunks. The receiver joins
  the chunks and saves one sealed file `<base>\<username>\media\<id>.kmedia`.
  The file key comes from the account read key and the media ID through
  HKDF-SHA256; the file is sealed with XChaCha20-Poly1305. The relay
  only sees the same kind of opaque packets as for text.
- Media viewer: images and videos open inside Kestrel. The app carries
  its own codecs, so it does not use the Windows codecs.
  - Images are decoded in memory with the bundled SkiaSharp codecs:
    JPEG, PNG, GIF, WebP, BMP and TIFF. The chat thumbnail uses the same
    decoder.
  - Video and audio play with the bundled VLC player and codecs (LibVLC).
    The decrypted bytes go to the player from memory. Common formats
    such as MP4 (H.264/H.265/AAC), WebM (VP8/VP9/Opus), MKV, MOV, AVI and
    WMV play without extra Windows codec packs.
  - Nothing is written to the Windows temp folder.
- Save and delete media: each image or video message has a **Save** button
  and a **Delete** button. Save asks where to put a copy. Kestrel decrypts
  the sealed file and writes the original bytes to the place you pick.
  Delete asks first, then removes the message from the chat and deletes the
  sealed `.kmedia` file from your user folder. The other person keeps
  their own copy.
- Black theme: all Kestrel windows use a dark theme with a dark title bar.
  The theme has dark panels, rounded cards and buttons, dark input fields
  and thin dark scroll bars.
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
  fails, no plaintext in the file, new vaults have no DPAPI key, old
  version 1 vaults open and upgrade to the portable version.
- End to end through a fake relay: X3DH start, replies both ways,
  packets on the relay contain no plaintext.
- Contact request: adding a contact sends the invite, the receiver adds
  the sender automatically, and both can then write. Bad invites are
  dropped. A pending request goes out before text or media and is sent
  later when the mailbox is ready.
- Heartbeat: jitter range, online status after heartbeat.
- Tor log: reads the bootstrap percent from Tor log lines.
- Media: the encrypted media file is sealed in the user media folder;
  images and videos are sent in chunks below the relay packet limit,
  the receiver gets the same bytes, the vault keeps only message
  details, and bad media input is rejected.
- Media delete: deleting a sealed media file removes it from the user
  folder, and deleting it again is safe.
- Data folder: the installer base folder is used as it is; a missing
  or relative installer value falls back to the default folder.
- Users: the user folder is `<base>\<username>`; two users log in with
  their own username and passphrase; duplicate names (ignoring case)
  and bad usernames are rejected; an old root vault moves into the
  typed username folder after login, but only when the name and
  passphrase match.

Run `dotnet test` to check them on your computer.

## Limits in this first version

- The invite code shows a QR image but the app cannot scan a camera QR
  yet. Use copy and paste.
- The invite carries one prekey bundle. Sharing one invite code with
  many people reuses the one-time prekey. For now, use one invite code
  per contact.
- Anyone who gets your invite code can add themselves to your contacts.
  Share the code only with people you trust.
- The status endpoint is still open (API v1). It shows if a mailbox had
  a heartbeat in the last 120 seconds.
- Requests are not signed yet. A per-sender rate limit is not added yet.
  That is the next server step.
- There is no message delivery receipt and no offline queue limit
  warning in the app.
- A media file is limited to 50 MB. A transfer that is cut in the middle
  by closing the app does not continue after restart.
- Animated GIF and WebP images show their first frame in the viewer.
- LibVLCSharp and LibVLC are licensed under LGPL-2.1-or-later. The MSI
  includes the libvlc x64 files in the `libvlc\win-x64` folder.
