# Kestrel Server

Kestrel Server is the relay for Kestrel. It is a small Go server that stores
sealed packets in mailboxes. It has no keys and cannot read messages. It is
made for one Debian 13 server and is reachable only through a Tor v3 onion
service.

## Files

- `main.go` - start, config file, stop signals.
- `server.go` - HTTP API v1.
- `ratelimit.go` - deposit rate limiter (in-memory token buckets).
- `store.go` - mailbox storage on disk, size and age limits.
- `server_test.go`, `ratelimit_test.go` - tests for the API, store and rate limit.
- `build.sh` - build a static Linux binary for amd64 or arm64.
- `install.sh` - install and harden the server on Debian 13: SSH, nftables
  firewall, fail2ban, auditd, AppArmor, chrony, automatic updates, Tor onion
  service, the `kestrel` system user, folders and the systemd unit.

## Server folders

- `/kestrel/server` holds the Kestrel Server files:
  - `kestrel-server` - the binary.
  - `kestrel-server.conf` - the config file.
  - `kestrel-server.service` - the systemd unit. It is linked as
    `/etc/systemd/system/kestrel-server.service`.
  - `install.sh` - a copy of the installer.
- `/kestrel/mailbox` holds one folder for each mailbox. This is the
  `data_dir` in the config.

Debian and Tor keep some files in their own system folders:
`/var/lib/tor/kestrel` (the onion keys and hostname), `/etc/tor/torrc` and
the hardening files in `/etc`. Keep those in their system folders.

## Build and test

You need Go 1.23 or newer.

```
go test ./...
./build.sh amd64
```

The binary is `kestrel-server-amd64`.

## Prepare a new Debian 13 server

These steps start with an empty server. The server needs a working internet
connection and an SSH login before you install Kestrel Server.

### Install Debian 13

1. Download the Debian 13 netinst ISO from debian.org and check its SHA-256
   checksum. Use the `amd64` ISO for most servers. Write the ISO to a USB
   stick and boot the server from it. On a VPS, use the Debian 13 image from
   your provider.
2. In the installer, set a hostname such as `kestrel`. Leave the root password
   empty and create a normal user for yourself. Debian then gives this first
   user sudo access. Write down the user name; the examples use `admin`. If
   you set a root password instead, the installer does not add the first user
   to the `sudo` group. Use `root` for now, or add the user to `sudo`.
3. On the software selection page, select only `SSH server` and `standard
   system utilities`. Do not select a desktop.
4. Finish the installation and reboot. Log in from your computer:

   ```
   ssh admin@SERVER_IP
   ```

5. Install all updates:

   ```
   sudo apt update
   sudo apt full-upgrade -y
   ```

   Use an SSH key for this account if possible. For example, add your public
   key with `ssh-copy-id admin@SERVER_IP`. The Kestrel installer does not
   change the login method or your SSH keys.

### Set a static IP address

A static IP address never changes. Pick an address on your local network that
no other device uses and that is not in the DHCP range of your router. Ask
your router or network administrator for the address, prefix, gateway and DNS
servers. On a VPS, your provider gives you these values.

These steps use Debian's default network setup (`ifupdown`), as installed by
the Debian 13 netinst installer. If your VPS uses a provider panel, cloud-init
network setup, NetworkManager or systemd-networkd, use that tool or the
provider's settings instead. Do not let two tools manage the same interface.

Keep the host console (IPMI, VNC or monitor and keyboard) open while you
change the network. A wrong setting can cut off your SSH connection.

1. Find the interface name, current address and gateway, and the file that
   defines the interface:

   ```
   ip -br link
   ip -br -4 addr
   ip route
   cat /etc/network/interfaces
   sudo grep -rn 'inet dhcp' /etc/network/interfaces \
       /etc/network/interfaces.d/ 2>/dev/null
   ```

   The interface name is the first column, for example `enp1s0` or `eth0`.
   This guide uses `enp1s0` in the examples. Replace it with your interface.
   Use the file path shown by `grep` as the network file in steps 2 to 4. The
   examples use `/etc/network/interfaces`. If your file is in
   `/etc/network/interfaces.d/`, replace `/etc/network/interfaces` in those
   commands with its full path. Edit only that one file.
2. Back up the network file:

   ```
   sudo cp -a /etc/network/interfaces /etc/network/interfaces.bak
   ```

3. Edit the network file from step 1 with `sudo nano /etc/network/interfaces`.
   Use your file path here if it is different. Replace the DHCP block for the
   interface with a static block. Keep the loopback lines in
   `/etc/network/interfaces`. If your interface is in a file in
   `/etc/network/interfaces.d/`, leave the `lo` lines out of that file. For
   `/etc/network/interfaces`, the result looks like this:

   ```
   auto lo
   iface lo inet loopback

   auto enp1s0
   iface enp1s0 inet static
       address 192.168.1.50/24
       gateway 192.168.1.1
       dns-nameservers 192.168.1.1 1.1.1.1
   ```

   Change `192.168.1.50` to your chosen address. The `/24` is the subnet
   prefix: `/24` is the same as netmask `255.255.255.0`. Change
   `192.168.1.1` to your gateway. Put your DNS servers after
   `dns-nameservers`. Delete the old `iface ... inet dhcp` lines for this
   interface so only one block defines it.
4. Save the file and reboot:

   ```
   sudo reboot
   ```

   A reboot tests that the setting survives a boot. If you use SSH, connect
   again to the new address after the reboot. If you cannot connect, use the
   host console to restore the backup:

   ```
   sudo cp -a /etc/network/interfaces.bak /etc/network/interfaces
   sudo reboot
   ```

5. Check the address, gateway and internet access:

   ```
   ip -br -4 addr
   ip route
   ping -c 3 deb.debian.org
   ```

   `ip -br -4 addr` should show `192.168.1.50/24` on `enp1s0` (with your
   values). `ip route` should show `default via 192.168.1.1`. `ping` should
   get replies. If name lookup fails, check `/etc/resolv.conf` and make sure
   it lists your DNS servers with `nameserver` lines, for example:

   ```
   nameserver 192.168.1.1
   nameserver 1.1.1.1
   ```

   If `/etc/resolv.conf` is a systemd-resolved link (check with
   `readlink -f /etc/resolv.conf`), add `DNS=192.168.1.1 1.1.1.1` under
   `[Resolve]` in `/etc/systemd/resolved.conf`, then run
   `sudo systemctl restart systemd-resolved`.
6. Open a new SSH login to `admin@192.168.1.50` and check that `sudo` works.
   Keep the old session open until the new login works.

Kestrel Server works with IPv4 alone. The installer turns off IPv6 router
advertisements. If your network needs IPv6, add a static `inet6` block to the
same interface with the address, prefix and gateway from your provider.

## Install on Debian 13

1. On your computer, go to the `server` folder of the project. The project
   includes `kestrel-server-amd64`. To rebuild it (Go 1.23 or newer), run
   `./build.sh amd64`; for an `arm64` server, run `./build.sh arm64`. Copy
   `install.sh` and the binary to the server from this folder:

   ```
   scp install.sh admin@SERVER_IP:/tmp/install.sh
   scp kestrel-server-amd64 admin@SERVER_IP:/tmp/kestrel-server
   ```

   For an `arm64` server, copy `kestrel-server-arm64` in the second command.
2. Log in to the server and run the script as root:

   ```
   sudo KESTREL_BIN=/tmp/kestrel-server bash /tmp/install.sh
   ```

   The script installs the binary, config, unit and a copy of the installer
   in `/kestrel/server`. It creates `/kestrel/mailbox` and starts the service.
   Then remove the temporary copies: `rm -f /tmp/kestrel-server /tmp/install.sh`.
3. Open a new SSH login to check that it still works.
4. Run `reboot` once to apply all kernel settings.

Automatic security updates are on, but automatic reboot is off. On a server
with an encrypted disk, a reboot waits at boot until someone types the disk
password.

The installer also masks `systemd-ssh-generator`. On Debian 13 this generator
tries to use `AF_VSOCK` in some VMs and logs
`Failed to query local AF_VSOCK CID` errors on the console when that fails.
The local AF_UNIX SSH socket (`/run/ssh-unix-local/socket`) is removed; SSH on
TCP port 22 is not changed.

After the reboot, check the services and read the onion address:

```
systemctl status tor kestrel-server
sudo cat /var/lib/tor/kestrel/hostname
```

The server listens on loopback only (`127.0.0.1:8422` by default). Its config
file is `/kestrel/server/kestrel-server.conf` and its mailboxes are in
`/kestrel/mailbox`. By default a mailbox holds up to 5 GB (5 GiB, 5368709120
bytes) and 10,000 packets. Each fetch returns at most 8 packets, so large
files from Kestrel arrive over several fetches. The rest stay in the mailbox
for the next fetch. The 5 GB limit lets a user send several large files to a
user who is offline. Make sure the server disk has enough free space for the
mailboxes (up to 5 GB for each user).

The mailbox limit counts sealed packet bytes on disk, not the original file
sizes. Kestrel packs each 600 KiB file chunk into about 820 KiB of encrypted
packet data, so a 500 MB file uses about 700 MB of mailbox space. A 5 GB
mailbox holds about seven 500 MB files. Packets also expire after 14 days by
default (`message_ttl_days = 14`), so an offline user must log in within that
time to receive them.

## Message priority

A deposit request with the header `X-Kestrel-Priority: high` stores a
high-priority packet in a `h-...` file. Other deposits store a normal packet
in an `m-...` file. The server counts both kinds for expiry, mailbox limits
and cleanup.

Normal packets can use up to the mailbox limits minus a reserve of 500
packets and 8 MiB. High-priority packets can use the full limits, so text and
control messages still fit when queued file chunks fill the normal space. On
very small limits the reserve shrinks or is removed. When normal space is
full, a normal deposit gets `507` and the sender retries later; a
high-priority deposit can still enter the reserve.

A fetch with `X-Kestrel-Priority: high` returns high-priority packets first,
then normal packets in arrival order. A fetch without that header returns all
packets in arrival order, as older servers did. This keeps older clients from
receiving a priority packet ahead of more skipped file chunks than they can
decrypt. The Kestrel client sends the header on fetch. It decrypts up to
10,500 skipped packets, so a priority text can pass a large queued file.

Keep `max_messages_per_mailbox` at 10000 with current clients. A high-priority
text can arrive ahead of every queued packet from one sender, and a client
cannot skip more than 10,500 packets. Do not raise the mailbox limit above
that value until clients support a larger skip window.

## Deposit rate limit

The server limits deposits (`POST /v1/mailboxes/{id}/messages`) per sender.
Other endpoints have no rate limit.

A new client signs each deposit with a separate Ed25519 **rate key** that is
stored in its vault. The rate key is not the user ID. Old clients do not sign
deposits and still work by default.

Signed deposit headers:

- `X-Kestrel-Sender`: the 32-byte rate public key as 64 hex characters.
- `X-Kestrel-Signature`: the 64-byte Ed25519 signature as 128 hex characters.

The signature covers this exact text, with `\n` line breaks and no trailing
line break:

```
kestrel-deposit-v1
<mailbox id, 64 lowercase hex>
<high or normal>
<sha256 of the body, 64 lowercase hex>
```

`high` means the request has `X-Kestrel-Priority: high`. Any other value or
no header is `normal`. There is no timestamp in the signed text, so clock
differences do not break deposits. A replay only repeats the same packet.

If the two headers are missing, the deposit is unsigned. If one header is
missing or the signature is wrong, the server returns `401`. The server also
rejects small-order sender keys and small-order signature points, including
an all-zero key and signature. A signature does not prove the sender is a
real person: anyone can make a new rate key for free. The shared limits below
keep that case bounded.

Each deposit must pass every bucket that applies to it. A bucket holds one
minute of allowance and refills once per second (in 1/60 steps). Limits are
per minute:

| Bucket | Packets | Bytes |
| --- | ---: | ---: |
| Sender rate key to one mailbox | 120 | 64 MiB |
| Sender rate key, all mailboxes | 360 | 192 MiB |
| Unsigned sender to one mailbox | 120 | 64 MiB |
| All deposits (global backstop) | 1200 | 512 MiB |

A deposit over a limit gets `429` with the JSON error `rate limit exceeded`
and a `Retry-After` header with the whole seconds to wait. The client waits
that time plus up to 1 second of random jitter and sends the same packet
again. A deposit that fails at the store (for example `404` or `507`) does
not use allowance.

Config keys and defaults:

```
rate_sender_mailbox_packets_per_min = 120
rate_sender_mailbox_bytes_per_min = 67108864
rate_sender_total_packets_per_min = 360
rate_sender_total_bytes_per_min = 201326592
rate_unsigned_mailbox_packets_per_min = 120
rate_unsigned_mailbox_bytes_per_min = 67108864
rate_global_packets_per_min = 1200
rate_global_bytes_per_min = 536870912
allow_unsigned_deposits = true
```

Each numeric value is per minute; `0` turns that check off. Set
`allow_unsigned_deposits = false` to refuse deposits that have no signature
(old clients then cannot deposit). Old clients do not retry a `429` answer.
They share the unsigned per-mailbox limit, so a large file sent from an old
client can stop with `429` after about 64 MiB in one minute.

Rate state lives in memory only. A restart clears all buckets. Idle entries
are dropped after 10 minutes, and the key table holds at most 10,000 entries.
When the table is full, the server drops idle entries first, then the least
recently used entry.

Privacy: the rate public key is a stable pseudonym. The server can see that
the same account deposited packets to different mailboxes. It does not see
the user ID in the rate headers. But the first packet of a new chat carries
the sender user ID, and that deposit is signed with the same rate key, so a
curious operator can link that rate key to the user ID at that moment. The
startup log shows the active rate limits.

## Update an installed server

1. Build the new binary: `./build.sh amd64`.
2. Copy `kestrel-server-amd64` to the server as `/tmp/kestrel-server`.
3. Optional: keep a copy of the old binary for rollback:
   `sudo cp -a /kestrel/server/kestrel-server /kestrel/server/kestrel-server.old`.
4. Run the installed copy of the installer:

   ```
   sudo KESTREL_BIN=/tmp/kestrel-server bash /kestrel/server/install.sh
   rm -f /tmp/kestrel-server
   ```

   The installer stops the service, installs the new binary and config, fixes
   folder owners, updates the systemd unit and starts the service again.
   It turns off automatic reboots and cancels a reboot that an older install
   scheduled. On a server with an encrypted disk, a reboot waits at boot
   until someone types the disk password.
5. The installer raises old default mailbox limits (`5000` and `67108864`).
   It also adds the new rate-limit keys to an old config and keeps custom
   values. If you use custom mailbox limits, edit
   `/kestrel/server/kestrel-server.conf` and set:

   ```
   max_messages_per_mailbox = 10000
   max_mailbox_bytes = 5368709120
   ```

   A server that still has the old limits stops accepting new packets when its
   mailbox reaches 64 MiB or 5000 packets. The old server binary rejects the
   new rate-limit config keys, so install the new binary together with the
   new config. After a manual edit, restart the service with
   `sudo systemctl restart kestrel-server`.
6. Check the service, the applied limits and the folders. The startup log shows
   `mailbox limits: max_mailbox_bytes=5368709120 max_messages_per_mailbox=10000`
   and a `deposit rate limits per minute:` line:

   ```
   systemctl status kestrel-server
   sudo journalctl -u kestrel-server -n 20 --no-pager
   ls -ld /kestrel/server /kestrel/mailbox
   ```
