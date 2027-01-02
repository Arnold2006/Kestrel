# Kestrel client (Windows 11)

Kestrel is the desktop app for Kestrel Server. It keeps your keys and
messages on your computer only. The server stores sealed packets and
cannot read them.

## Release notes

- **0.9.26:** Kestrel now shows a small blue dot on a contact or group
  when a new message arrives there. Open that chat to read the message
  and clear the dot. If the chat is already open, the dot clears when you
  return to the Kestrel window. Kestrel saves the dots in your sealed
  user folder, so they stay after you lock, close or restart Kestrel
  until you read that chat. An older user folder opens with no dots.
  Existing users, messages, contacts, pictures, files and settings stay
  after the upgrade. The server did not change. The MSI and the app are
  not signed, so Windows SmartScreen can warn when you download them.
- **0.9.25:** Kestrel now plays a Windows system sound when a new message
  arrives. A group of messages in one download plays one sound. Messages
  that waited on the server also play one sound after login. The sound is
  on by default. To turn it off, open **Settings** and turn off **Play a
  sound when a new message arrives**. The setting is saved for each
  Kestrel user and uses your Windows sound settings. Existing users,
  messages, contacts, pictures, files and settings stay after the upgrade.
  The server did not change. The MSI and the app are not signed, so
  Windows SmartScreen can warn when you download them.
- **0.9.24:** You can now start Kestrel with Windows. Log in, open
  **Settings** and select **Start Kestrel when Windows starts**. Kestrel
  then opens the login screen when you sign in to Windows. The option is
  for your Windows user and needs no administrator rights. If you turn
  Kestrel off in the Windows startup app list, select the option again in
  Settings to turn it back on. Uninstall does not remove the startup
  entry, so clear the option before you uninstall Kestrel. Existing users,
  messages, contacts and settings stay after the upgrade. The server did
  not change. The MSI and the app are not signed, so Windows SmartScreen
  can warn when you download them.
- **0.9.23:** You can now remove a contact from a direct chat with
  **Remove contact**. Kestrel asks first, clears the chat, deletes unused
  sealed media files and sends a sealed notice to the contact. The other
  person's copy removes you from the contact list and clears the chat. If
  you share a group, you stay in the group. Account deletion now tells
  contacts that you removed them and tells group members that you left
  before it deletes the local folder. If a notice fails, Kestrel names the
  contacts it could not tell and warns when group notices fail. Older
  clients ignore the new removal notice. Existing users, messages,
  contacts and settings stay after the upgrade. The server did not change.
  The MSI and the app are not signed, so Windows SmartScreen can warn when
  you download them.
- **0.9.22:** You can now delete an account from the app. Log in, open
  **Settings**, click **Delete account…** and write your passphrase. Kestrel
  stops Tor, waits for background network work, moves the user folder aside
  and deletes it without following links. This removes the vault, contacts,
  messages, pictures, files, settings and Tor data from this computer. The
  server did not change: messages and files waiting on the server expire
  after the server time limit (14 days by default), and other people keep
  their own copies. A new user with the same name starts a new account with
  new keys. Existing users, messages, contacts and settings stay after the
  upgrade. If some files stay locked during cleanup, Kestrel names the
  leftover folder.
- **0.9.21:** Internal cleanup only. Incoming message handling now uses its
  own class, and retry waits now use one shared helper. Messages, contacts,
  pictures, protocol and retry timing stay the same. The server did not
  change.
- **0.9.20:** Contact pictures that went missing can now come back. Kestrel
  asks a contact for the picture again when the local copy is missing or
  damaged, and the contact sends it again. A late older profile update no
  longer replaces a newer picture. A temporary file read error no longer
  clears your own picture. The About window now also shows the versions of
  the libraries Kestrel uses. The client and MSI version now comes from one
  place. The server did not change.
- **0.9.19:** Kestrel now runs on .NET 10 LTS. The MSI includes the
  .NET 10 runtime, so users do not need to install .NET. You can install
  0.9.19 over 0.9.18; your data stays. The build now uses only nuget.org
  and locks exact package versions and hashes; a separate
  `check-packages.ps1` script reports outdated and vulnerable packages.
  The build also verifies the bundled `tor.exe`, `geoip` and `geoip6`
  files against the official Tor expert bundle 16.0.4 checksums. The
  server did not change.
- **0.9.18:** Login now opens your local user folder first and starts Tor
  and the server check in the background. You can read your saved messages
  and media while the server is offline. The **Send** button and the **+**
  file button stay gray until Tor and the server are both ready. Kestrel
  keeps trying to connect and turns them on when it succeeds. This replaces
  the login check added in 0.9.17, which kept you on the login screen when
  the server was offline. The server did not change.
- **0.9.17:** Login now checks the server before it opens your account.
  When your server address is set, Kestrel waits for Tor and checks your
  mailbox on the server. If Tor or the server is offline, Kestrel stays on
  the login screen and shows an error. A new **Change server address**
  button on the login screen fixes a saved address that no longer works.
  A user with no server address can still log in to set it. All users,
  messages, contacts and settings stay after the upgrade. The server did
  not change.
- **0.9.16:** Kestrel signs each message deposit with a separate account rate
  key. The server uses it for a per-sender deposit rate limit. When a deposit
  hits the limit (HTTP 429), Kestrel waits for the time the server asks and
  then sends the same packet again. A new client works with an older server,
  and older clients still work with the updated server. The rate key is a
  stable pseudonym: the server can see that one account sends packets to
  different mailboxes, but the rate key is not the user ID. Old accounts get
  a rate key at first login. Old clients do not retry a 429 answer and share
  one unsigned limit per mailbox (120 packets or 64 MiB per minute), so a
  large file sent from an old client can stop with `rate limit exceeded`
  until the limit refills. Large file sends can take longer when they hit
  the limit.
- **0.9.15:** Text messages arrive quickly, even when large files are waiting
  in the mailbox. Text, group text, contact requests, profile pictures, group
  invites and group leave notices are high priority, and so is the first
  packet of a new chat. The server sends high-priority packets first and keeps
  some mailbox space free for them. You can also pick several files at once
  with **+**; Kestrel checks all of them first and sends them one by one.
  Priority delivery needs Kestrel 0.9.15 on both sides and the updated server.
  Older clients still work with the updated server. This client also works
  with an older server, but then packets arrive in arrival order.
- **0.9.14:** Clients 0.9.13 and older must install 0.9.14. The client and
  server now use the corrected `X-Kestrel-Read-Key` request header. The old
  header name is not accepted, so older clients cannot fetch messages or send
  heartbeats to the updated server.

## Folders

- `Kestrel.Core`: keys, encryption, local vault, relay client. No UI.
- `Kestrel.App`: the WPF app (one window, small dialogs) plus the
  bundled Tor files in `Kestrel.App/Tor` (`tor.exe`, `geoip`, `geoip6`,
  from the Tor expert bundle 16.0.4).
- `Kestrel.Core.Tests`: tests for crypto, vault and the relay flow.
- `publish/`: ready-to-run app after `dotnet publish`.

## Build and test

You need the .NET 10 SDK, WiX 5 and the WiX UI extension. Install WiX
once:

```
dotnet tool install --global wix --version 5.*
wix extension add -g WixToolset.UI.wixext/5.0.2
```

The Tor files are not in git: put `tor.exe`, `geoip` and `geoip6` from
the Tor expert bundle 16.0.4 in `Kestrel.App/Tor/` before you build. The
file `tor-checksums.sha256` holds their SHA-256 checksums and the official
bundle hash. The hashes match the official Windows x86_64 bundle and Tor
Project's signed `sha256sums-signed-build.txt`. `build.ps1` checks the
source files and the published files. To run the check alone, use:

```
powershell -ExecutionPolicy Bypass -File verify-tor.ps1
```

To download the official bundle and check its Tor Project signature and
hashes again (needs GnuPG and internet access), use:

```
powershell -ExecutionPolicy Bypass -File verify-tor-release.ps1
```

One script runs the tests, publishes the app and builds the installer
MSI:

```
powershell -ExecutionPolicy Bypass -File build.ps1
```

The installer is `dist\Kestrel-0.9.26-x64.msi`. The MSI and the app are
not signed, so Windows SmartScreen warns when you run them from the
internet. The client and MSI version is set once in
`Directory.Build.props`. The build script checks that the published
`Kestrel.exe` and `Kestrel.Core.dll` have that file version, and checks
the MSI tables: the data folder component is permanent, and no installed
file, copy or remove rule touches the data folder or `kestrel.vault`. It
also checks that the MSI includes `tor.exe`, `geoip` and `geoip6`.

## Install

1. Run `Kestrel-0.9.26-x64.msi` as an administrator and accept the
   Windows admin prompt. One install adds the app for all Windows users
   on this computer.
2. On the install folder page, click **Change** to pick the app folder.
   The default is `C:\Program Files\Kestrel`.
3. On the Data Folder page, choose the base folder where Kestrel keeps
   all user data. The default is `C:\KestrelData`. Click **Change** to
   pick another folder. The installer writes this path to
   `HKLM\Software\Kestrel` (`DataDir`), creates the folder and lets
   each signed-in Windows user make their own user folder in it.
4. The installer adds a Start menu shortcut and a desktop shortcut for
   all users.
5. Uninstall from Windows Settings > Apps. If you install a newer
   version over an old one, the old app files are removed first.

Uninstall removes the app files, shortcuts and install-folder registry
values only. The data folder component is permanent in the MSI. Uninstall
never removes the data folder, its `DataDir` value or any user files,
including `kestrel.vault`. The installer never writes, copies, moves or
deletes files in user folders. Your users stay for the next install.

## Users and login

Kestrel users belong to the app, not to Windows. The installer sets the
base data folder once. Each Kestrel user has a folder named after the
username inside that base folder, for example `C:\KestrelData\Alice`.

- Every start shows a login screen. Write your username and passphrase
  (key) and click **Login**.
- After you click **Login**, Kestrel opens your user folder and starts Tor.
  Kestrel checks the server in the background. You can read your saved
  messages and media while the server is offline. If Tor or the server is
  not connected, the **Send** button stays gray and you cannot send a
  message or a file. Kestrel keeps trying to connect. When both are ready,
  **Send** works again. A user with no server address can open Settings
  and add one.
- Click **Create new user** to make a new Kestrel user. Write a username,
  a passphrase (8+ characters) and repeat the passphrase.
- To make Kestrel open when you sign in to Windows, open **Settings** and
  select **Start Kestrel when Windows starts**. Kestrel opens the login
  screen. The option is for your Windows user and needs no administrator
  rights. If you later turn Kestrel off in the Windows startup app list,
  select the option again in Settings to turn it back on. Uninstall does
  not remove the startup entry, so clear the option before you uninstall
  Kestrel.
- Kestrel plays a Windows system sound when a new message arrives. This
  includes messages that waited on the server while Kestrel was off: they
  play one sound after login. A large group of messages in one download
  also plays one sound. To turn the sound off, open **Settings** and turn
  off **Play a sound when a new message arrives**. The setting is saved for
  your Kestrel user. The sound uses your Windows sound settings.
- When a new message arrives in a contact or group that you are not
  viewing, Kestrel shows a small blue dot on that contact or group. Open
  the chat to read the message and clear the dot. If a message arrives in
  the open chat while the Kestrel window is not active or is minimized,
  the dot stays until you return to Kestrel. Kestrel saves the dots, so
  they stay after you lock, close or restart Kestrel until you read that
  chat.
- After login, the status bar shows when Kestrel downloads waiting messages
  and files. It first shows **Connected. Checking for new messages and
  files…**, then **Downloading messages and files…**. While it receives a
  file chunk it shows the type, name and chunk count, for example
  **Downloading video: clip.mp4 (3/20)**. If more parts are still on the
  way, it shows **waiting for more parts**. At the end it shows how many
  messages and files were downloaded, or that there were none. Kestrel
  receives up to 8 packets per request and asks for the next batch while
  more may be waiting.
- The app does not show a list of users. The username you type finds
  the folder `<base>\<username>`.
- Usernames are not case sensitive. Use only letters, numbers, spaces,
  dots, dashes and underscores (at most 40 characters).
- Each Kestrel user has its own vault, settings, contacts, messages and
  Tor data folder (`<base>\<username>\tor`). Two Kestrel users can run
  in two app windows at the same time.
- A Kestrel user can be open in only one Kestrel window at a time. While
  an account is open, Kestrel keeps an exclusive lock on `kestrel.lock` in
  the user folder. If you try to log in or create the same user in another
  window, Kestrel refuses and says the user is open in another window.
  Click **Lock** or close the window to release the lock. Other Kestrel
  users can still run in other windows at the same time.
- To delete an account, log in, open **Settings**, click **Delete account…**
  and write your passphrase. Kestrel first tells your contacts that you
  removed them and tells group members that you left. Then it stops Tor,
  removes the user folder `<base>\<username>` and returns to the login
  screen. The account, its contacts, messages, pictures, files, settings
  and Tor data are removed from this computer. You cannot undo this. If
  Tor or the server is not ready, or a notice fails, Kestrel names the
  contacts it could not tell and warns when group notices fail after it
  deletes the account. They may still see you as offline or in a group
  until they remove you.
  The server is not changed: messages and files that wait there are not
  deleted now and expire after the server time limit (14 days by default).
  Other people keep their own copies. A new user with the same name starts
  a new account with new keys. If you forgot your passphrase, close Kestrel
  and delete the user folder in File Explorer.
- Each user folder is private to the Windows user who made it, plus
  Windows administrators. Other Windows users on the same computer cannot
  read or change it. New vaults use only the passphrase (Argon2id) and are
  not tied to a Windows user. When you upgrade from an older version,
  Kestrel tightens the folder when the app starts.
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
6. Click your avatar and name at the top left to open **Profile**.
   Click **Choose image**, pick a photo, then click **Save**.
   Kestrel sends the picture to your contacts. They see it in the contact list.
7. To make a group, click **New group** at the top of the contact list.
   Write a group name, choose contacts, and click **Create group**.
   Each chosen contact gets a sealed invite. The group then shows under
   **GROUPS** in your side bar. In their side bar, the invite shows under
   **GROUP INVITES**. They can click **Accept** or **Decline**.
8. Open a contact or a group, write a message and click **Send**.

The app starts Tor by itself, hidden, with the bundled `tor.exe`. You
do not install Tor or change a proxy setting. The top bar shows a small
light: green means Tor is connected, gray means it is still starting,
and red means Tor is off (the app tries again every few seconds).
The app needs an internet connection.

## What the client does

- Account: one Ed25519 identity key pair. The public key (64 hex
  characters) is the user ID. A separate Ed25519 rate key pair signs
  deposits for the server rate limit. The rate public key is not the user
  ID. A random 32-byte mailbox ID and read key are made for each account.
  Old accounts get a rate key at first login.
- Local vault: one file, `kestrel.vault`, in `<base>\<username>`. The
  base folder comes from the installer (default `C:\KestrelData`). If
  the installer value is missing, the fallback is
  `%LOCALAPPDATA%\Kestrel`.
  The file key is made from your passphrase with Argon2id and a random
  salt through HKDF-SHA256. The store is sealed with XChaCha20-Poly1305.
  Old version 1 vaults also used a Windows DPAPI key; the app opens them
  once and upgrades them to version 2. From login until Lock or exit, an
  open session keeps `kestrel.vault` open with a share mode that blocks
  writes, deletes and renames. It also holds `kestrel.lock` exclusively.
  So another Kestrel window or program cannot overwrite or delete an open
  vault. A save writes a complete temp copy first and copies it into the
  open vault file. If Kestrel stops during that copy, the next login uses
  the complete temp copy.
- Contacts: an invite code holds the user ID, mailbox ID and the public
  prekeys, signed by the identity key. It never holds the read key.
- Server address: Kestrel accepts `https://` addresses and `.onion`
  addresses. It refuses a plain `http://` address that is not `.onion`,
  because the address and the mailbox read key would then be visible to
  a Tor exit node.
- Profile picture (avatar): click your avatar and name at the top left to
  open **Profile**. Pick an image up to 10 MB. Kestrel crops it to a square,
  makes a 256 x 256 JPEG up to 128 KB and seals it in your media folder.
  Kestrel sends it to each contact as a sealed profile update. A new contact
  gets it after your contact request. When you change or remove the picture,
  Kestrel sends a new update. A contact with a missing picture asks for it
  again. The contact list and the top bar show the
  picture, or the first letter of the name when there is no picture.
- Contact list: each contact shows a small avatar or initial, the name and a
  status line. Kestrel asks the server status endpoint about each contact.
  When the contact is online, the line shows a green light and **Online**.
  When the contact is offline, the line shows **Last seen** with the time of
  the last heartbeat (for example `Last seen 5 min ago`). If the mailbox has
  no heartbeat yet, or the status cannot be read when Tor or the server is
  off, it shows `Last seen: unknown` and the green light is off. Online time
  comes from the server: a heartbeat counts as online for 120 seconds.
  Contacts are checked in parallel with an 8-second timeout each, every
  15 seconds while connected. On disconnect, the green light is cleared.
- Groups: click **New group** at the top of the contact list. Write a
  group name and choose one or more contacts. A group holds up to 50
  members with you. Kestrel sends each chosen contact a sealed group
  invite. If your contact request is still pending, the request goes first.
  If Tor or the server is not ready, Kestrel tries the invite again later.
  When a contact gets the invite, it shows under **GROUP INVITES** in the
  side bar with the group name, the creator, the members, and **Accept**
  and **Decline** buttons. The group is added only after **Accept**.
  Messages that arrive before you accept are not kept.
  After **Accept**, the group shows under **GROUPS** with its name and
  member count. Click a group to open it. The group view shows the group
  name, the member list (`Members (N): ...`, with `(you)` for you) and a
  **Leave group** button. The member list is the group roster: it also
  includes people who were invited and have not accepted yet. Each group message (text, image, video, ZIP or RAR file, including split parts) is
  sealed separately for every other member through the normal one-to-one
  chat session, so the server sees only the same kind of sealed packets as
  for direct messages. Incoming group messages show the sender's name above
  the message. Point at a group in the side bar to see its member names.
  A group member who is not in your contact list is kept as a hidden entry
  for group traffic; if that person is added as a contact later, the same
  chat session is kept. If a member cannot be reached, the message still
  goes to the others and the status bar shows how many members got it. If
  two people start a chat session at the same time, Kestrel keeps both
  sessions so later messages still arrive.
- Group invites, decline and leave: an invite does not add you to a group.
  **Decline** removes the invite and does not join the group. **Leave
  group** removes the group and its messages from your user folder and
  deletes its unused sealed media files. When you decline or leave,
  Kestrel sends a sealed notice to the other members. Their copy of the
  group removes you from the member list. If the invite creator leaves
  before you accept, your pending invite is removed. A declined or left
  group is kept on your blocked list: new invites for the same group are
  ignored. If the server is not ready, Kestrel tries the notices again
  later.
- Contact request: when you add a contact, Kestrel sends your invite to
  that contact in one sealed packet. The packet is encrypted to the contact
  and needs no chat session. If Tor or the server is not ready, Kestrel
  tries again later. The receiver adds the sender only when the invite has
  a valid signature and its user ID matches the key that sent the packet.
  The request does not add a chat message.
- Remove contact: open a direct chat and click **Remove contact**. Kestrel
  asks first, clears the direct chat, deletes unused sealed media files and
  removes the contact from your list. It sends a sealed removal notice to
  the contact. The other person's copy removes you from the contact list
  in the same way and clears your direct chat and picture links. If you
  share a group or a pending group invite, Kestrel keeps a hidden entry for
  group traffic and you stay in the group. If the server is not ready,
  Kestrel tries the notice again later. Adding the contact again cancels
  an unsent notice. Older Kestrel clients ignore the notice and keep the
  contact in their list.
- Encryption: X3DH (X25519, signed prekey, one-time prekey) to start a
  session, then Double Ratchet. Each packet is XChaCha20-Poly1305 and
  the header is bound to it. Kestrel uses a one-time prekey once, then
  replaces it, and ignores a replayed start packet. It keeps a limited
  number of old prekeys so old invite codes still work for a while. If an
  old invite code stops working, share a new one.
- Tor: the app runs the bundled `tor.exe` as a hidden child process
  with a local SOCKS port, waits for "Bootstrapped 100%", then sends all
  server traffic through it. `tor.exe` is stopped when the app closes
  or locks. The Tor data folder is `<base>\<username>\tor`, so two
  Kestrel users can run at the same time.
- Message priority: Kestrel marks text messages, group text, contact
  requests, contact removal notices, profile pictures, profile requests,
  group invites and group leave notices as high priority. The first packet
  of a new chat session is also high priority,
  because it carries the keys needed to open the next packets. File chunks use
  normal priority. The server sends high-priority packets before normal ones,
  so a short message does not wait behind a large file in the queue. Each
  mailbox keeps 500 packet slots and 8 MiB free for high-priority packets.
  This client can decrypt a packet that arrives ahead of up to 10,500 skipped
  packets. It asks the server for priority order when it fetches. Older clients
  do not send that request and get packets in arrival order, so they stay
  compatible. Priority delivery needs this client on both sides and a server
  with priority support. A new client still works with an older server, but
  then packets arrive in arrival order.
- Deposit signing and rate limit: Kestrel signs every deposit with the
  account rate key. The request carries `X-Kestrel-Sender` (the 64-hex rate
  public key) and `X-Kestrel-Signature` (the 128-hex Ed25519 signature).
  The signature covers this exact text, with `\n` line breaks and no
  trailing break: `kestrel-deposit-v1`, the mailbox ID (64 lowercase hex),
  `high` or `normal`, and the SHA-256 of the packet (64 lowercase hex).
  The priority word is `high` when the request has
  `X-Kestrel-Priority: high`. A wrong signature gets `401`. When the server
  answers `429` (rate limit), Kestrel waits for the `Retry-After` seconds
  plus up to 1 second of random delay and sends the same packet again. It
  retries at most 10 times and waits at most 70 seconds for one deposit. The
  server limits each sender rate key per recipient mailbox (120 packets or
  64 MiB per minute) and across all mailboxes (360 packets or 192 MiB per
  minute). Unsigned deposits share one limit per mailbox (120 packets or
  64 MiB per minute), and all deposits together are capped at 1200 packets
  or 512 MiB per minute. Older clients do not sign deposits and still work
  with the updated server. This client also works with an older server,
  which ignores the new headers. The rate key is a stable pseudonym: the
  server can link an account's deposits across recipient mailboxes, but the
  rate key is not the user ID.
- Padding: messages are padded to 256-byte buckets.
- Links: `http://` and `https://` links in text messages are shown as
  clickable links. Click one to open it in your default browser. Other
  schemes are shown as plain text.
- Copy and paste: select text in a message and press Ctrl+C, or right-click
  and click Copy. Right-click a message and click Copy message to copy all
  of it, or Select all to select it. Paste into the message box with Ctrl+V,
  or right-click and click Paste.
- Images, videos, ZIP and RAR files: click the round **+** button and pick one
  or more files (each up to 500 MB). Kestrel sends them one by one. Each file is
  its own message and is sent as ordered encrypted chunks. While several files
  are sending, the status bar shows which file is in progress, for example
  **Sending file 2 of 10: photo.jpg… 1/3**. The **+** button is disabled until
  the batch finishes, so two batches cannot overlap. If one chosen file has a
  bad type, is empty, is too large or is missing, Kestrel sends none of the
  chosen files and shows which file has the problem. The receiver joins
  the chunks and saves one sealed file `<base>\<username>\media\<id>.kmedia`.
  The file key comes from the account read key and the media ID through
  HKDF-SHA256; the file is sealed with XChaCha20-Poly1305. The relay
  only sees the same kind of opaque packets as for text.
- Split parts: Kestrel accepts files that are split over more than one file,
  with part numbers 001 to 999. Examples are `backup.zip.001`,
  `backup.zip.002`, `photos.rar.001`, `backup.7z.001` and `backup.001`,
  `backup.002`. `.zip.NNN` and `.rar.NNN` parts are archive files. Other
  split parts are sent as plain files. You can pick all parts at once; each
  part is sent as its own message.
  On the other computer, save all parts to the same folder and open the
  `.001` part with your archive tool.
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
- Save and delete media: each image, video or file message has a **Save** button
  and a **Delete** button. Save asks where to put a copy. Kestrel decrypts
  the sealed file and writes the original bytes to the place you pick.
  ZIP and RAR files are not opened inside Kestrel. Use **Save** (or **Save file**)
  to write the archive to disk, then open it with your own archive tool.
  Split parts keep their names when saved, so all parts go into one folder.
  Delete asks first, then removes the message from the chat and deletes the
  sealed `.kmedia` file from your user folder. The other person keeps
  their own copy.
- About: click **About** in the top bar to see the Kestrel version number
  and the versions of the libraries it uses. The login and create-user
  screens also have an **About Kestrel** button.
- Gallery: click **Gallery** in the top bar to see all sealed media files in
  your user folder, including files that no chat message uses. Each row shows
  the file name, type, size, date and where it is used (chat, group or profile
  picture). Images get a small preview. **View** opens images and videos in the
  media viewer. **Export** writes a decrypted copy to the place you pick.
  **Delete** asks first, then removes the sealed file and every chat message or
  profile picture link that uses it from this user folder. The other person
  keeps their copy. A file that is still being sent cannot be deleted.
  Large files with no saved message details are checked when you click View.
- Black theme: all Kestrel windows use a dark theme with a dark title bar.
  The theme has dark panels, rounded cards and buttons, dark input fields
  and thin dark scroll bars.
- Heartbeat: about every 60 seconds, with ±15% jitter, while the app
  is unlocked and a relay is set. The contact list polls the status endpoint
  every 15 seconds while the app is unlocked and connected.

## Tests in Kestrel.Core.Tests

- Padding round trip and size buckets.
- Links: text splits http and https links, trims trailing punctuation,
  keeps balanced parentheses, and rejects other schemes and bare schemes.
- Invite code round trip, tampered code rejected.
- X3DH: both sides get the same secret, wrong recipient gets another
  secret, wrong prekey ID rejected.
- Double Ratchet: back-and-forth talk, out of order delivery, replay
  rejected, tampered packet rejected, wrong recipient rejected,
  state unchanged after a failed decrypt, and a message that arrives
  ahead of 10,000 skipped packets still decrypts, and a packet beyond the
  10,500 skipped-key limit is rejected.
- Vault: create/unlock/save, wrong passphrase fails, tampered file
  fails, no plaintext in the file, new vaults have no DPAPI key, old
  version 1 vaults open and upgrade to the portable version. A second
  session cannot unlock or overwrite an open vault, and a failed unlock
  releases the lock. While a vault is open, writes, deletes and renames
  of `kestrel.vault` fail. An incomplete copy into the vault file
  recovers from the complete temp copy on the next unlock.
- End to end through a fake relay: X3DH start, replies both ways,
  packets on the relay contain no plaintext.
- Contact request: adding a contact sends the invite, the receiver adds
  the sender automatically, and both can then write. Bad invites are
  dropped. A pending request goes out before text or media and is sent
  later when the mailbox is ready.
- Contact removal: removing a contact clears the direct chat, deletes the
  receiver's unused media, and removes the contact on both sides. A shared
  group keeps a hidden peer entry and group messages still work. A removal
  notice retries after a backoff when the other mailbox is missing.
  Account deletion sends removal notices to contacts and leave notices to
  groups, and reports contacts or groups that could not be told.
- Groups: group creation checks the name, member count and duplicate
  contacts. A three-person group sends invites, text from the creator and a
  reply from another member to all members (including a member who is not a
  contact), with sender names and no plaintext on the relay. Group images
  arrive with the same bytes. A hidden group member becomes a normal contact
  on a contact request. An invite to a missing mailbox retries after a
  backoff. A pending invite goes before a group message. A non-member cannot
  post to a group or change it. Two members who write to each other before
  either has read the other's first message can still write both ways after
  that, in a group and in a direct chat. An invite waits for accept. A
  message before accept is dropped. Decline removes the invite, blocks the
  group and updates the other members. Leave removes the group, blocks it
  and updates the other members. A new invite for a blocked group is
  ignored. If the creator leaves, a pending invite is removed. A stale
  invite update cannot add a member who already left. Leave notices retry
  after a backoff and the blocked list stays after the vault is sealed and
  opened again. Group media files become unused after a leave.
- Profile avatar: image headers and size limits are checked. A profile
  picture is sent after the contact request, the receiver gets the same
  bytes with no chat message, changes and removal update the contact, and
  old sealed avatar files are removed. An invalid own avatar is cleared.
  An older profile update that arrives late keeps the newer picture, a
  missing or damaged local avatar is requested again and restored, each
  picture change or removal in Core bumps the profile revision, and a
  temporary read error keeps the own avatar for a later retry.
- Heartbeat and presence: jitter range, online status after heartbeat,
  last seen time after an old heartbeat, and unknown status for a missing
  mailbox.
- Tor log: reads the bootstrap percent from Tor log lines.
- Media selection: several chosen files are checked in order, and one bad
  file rejects the whole selection before any file is sent.
- Media batch: ten selected images sent in one run arrive in order as ten
  separate messages. An error stops the batch and cancels the unsent file, a
  session end stops the batch and cancels the current file, a full mailbox
  waits and retries, and a partial group send reports how many members got
  the files.
- Media: the encrypted media file is sealed in the user media folder;
  images, videos, ZIP and RAR files are sent in chunks below the relay packet limit,
  the receiver gets the same bytes, the vault keeps only message
  details, and bad media input is rejected. Receive progress reports each
  incoming media chunk with the file name, kind and chunk count. A full
  batch of 8 packets is marked so Kestrel can fetch the next batch. Split parts with 3-digit numbers
  001 to 999 (`name.zip.001`, `name.rar.002`, `name.7z.001`, `name.001`) are
  accepted. `.zip.NNN` and `.rar.NNN` parts keep their archive type. Other
  parts are plain files. Part numbers `.000`, 1-digit or 4-digit numbers are
  rejected. Long names keep the split part suffix.
- Media delete: deleting a sealed media file removes it from the user
  folder, and deleting it again is safe.
- Gallery: sealed media files are listed newest first, and bad names and temp
  files are skipped. File bytes are checked for image, video, ZIP and RAR
  types when a file has no saved message details. Removing a media file also
  removes its chat messages and profile picture links, and keeps other files.
- Media limits and retry: the size limit covers a 500 MB file (854 chunks).
  When a mailbox is full, a direct or group sender waits and sends the same
  chunk again after the receiver fetches. A group member mailbox stays on the
  same chunk. Incomplete incoming media is dropped after 6 idle hours.
- Message priority: a text message is marked high priority while file chunks
  stay normal. The receiver gets the text before the queued file chunks, and
  still gets the complete image afterwards. In a new chat, the first file
  chunk carries the session start as high priority, so a later text message
  arrives and decrypts before the rest of the file. Group text, invites, leave
  notices, contact requests and profile updates are marked high priority.
- Deposit rate limit: deposits are signed with the account rate key. The
  signature covers the mailbox ID, the priority flag and the packet hash. A
  new account gets a rate key at creation; an old account gets one at first
  login, and the key is saved in the vault. After a `429` answer, Kestrel
  waits for `Retry-After` plus up to 1 second of jitter and sends the same
  packet again. The retry stops after 10 retries, after 70 seconds of total
  wait, when cancelled, or when the session closes. File chunks do not wait
  inside the send lock: a throttled chunk releases the lock during its wait,
  so other sends, receives and heartbeats still run. Unsigned deposits are
  still sent by the unsigned `DepositAsync` path, and no signature headers
  are added there.
- Data folder: the installer base folder is used as it is; a missing
  or relative installer value falls back to the default folder.
- Start with Windows: the startup command quotes the program path and
  rejects a missing or relative path. The current-user startup value is
  added, removed, ignores an entry for another path, and clears a Windows
  startup app disable flag.
- Message sound: the sound option is on by default, an older settings file
  without the option keeps it on, and turning the sound off is saved. A
  new message plays one sound when the option is on and stays quiet when
  it is off. A burst that spans several full receive batches plays one
  sound, and a later message plays again.
- Unread marks: a new incoming direct or group message sets and saves the
  unread dot on that contact or group only. Sending a message does not set
  the dot. Clearing the dot is saved, and an older saved store without the
  field opens with no dots.
- Users: the user folder is `<base>\<username>`; two users log in with
  their own username and passphrase at the same time; duplicate names
  (ignoring case) and bad usernames are rejected; an old root vault moves
  into the typed username folder after login, but only when the name and
  passphrase match. A second login or create for an open user is refused,
  and the vault file stays unchanged. The lock file is private and a
  failed login releases the lock.
- Account delete: deleting a user removes the whole user folder and lets a
  new user use the name again; an open user is refused and its vault stays
  unchanged; links inside the folder are removed without touching their
  targets; the open vault checks a passphrase without changes. Deletion
  notices reach contacts and groups. Failed contacts are named and failed
  group notices are reported.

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
- Deposits are signed with a separate rate key, but other requests are not
  signed yet. The rate key is a stable pseudonym across the mailboxes one
  account sends to. It is not the user ID, but the first packet of a new chat
  carries the user ID, so a server operator can link that rate key to the
  user ID at that moment. Anyone can make a new rate key for free, so the
  shared unsigned limit and the global backstop still do the main work when
  someone uses many identities. Old clients do not sign deposits and share
  one unsigned limit per mailbox. Old clients do not retry 429 answers, so
  a large file sent from an old client can stop with `rate limit exceeded`
  after about 64 MiB in one minute. The updated client waits and continues.
- There is no message delivery receipt and no offline queue limit
  warning in the app.
- A media file is limited to 500 MB and is sent as up to 854 encrypted
  parts. The server mailbox holds up to 5 GB, so Kestrel can queue several
  large files for a user who is offline. When the mailbox is full, Kestrel
  waits and tries again. Both people must keep Kestrel open until the file is
  complete. A transfer that is cut in the middle by closing the app does not
  continue after restart. The server must run the updated config with
  `max_mailbox_bytes = 5368709120` and `max_messages_per_mailbox = 10000`
  (see `server/README.md`).
- Groups have no add-member or remove-member button yet. You choose the
  contacts when you make a group. Other people can decline an invite or
  leave the group. A group holds up to 50 members. There is no unblock
  button for a declined or left group.
- A group message or image skips a member whose server mailbox is not ready
  yet. A message that arrives before you accept the invite is not kept. The
  status bar shows how many members got it. Group invites and leave notices
  are tried again later.
- Animated GIF and WebP images show their first frame in the viewer.
- LibVLCSharp and LibVLC are licensed under LGPL-2.1-or-later. The MSI
  includes the libvlc x64 files in the `libvlc\win-x64` folder.
