# Kestral Server

Kestral Server is the relay for Kestrel. It is a small Go server that stores
sealed packets in mailboxes. It has no keys and cannot read messages. It is
made for one Debian 13 server and is reachable only through a Tor v3 onion
service.

## Files

- `main.go` - start, config file, stop signals.
- `server.go` - HTTP API v1.
- `store.go` - mailbox storage on disk, size and age limits.
- `server_test.go` - tests for the API and the store.
- `build.sh` - build a static Linux binary for amd64 or arm64.
- `install.sh` - install and harden the server on Debian 13: SSH, nftables
  firewall, fail2ban, auditd, AppArmor, chrony, automatic updates, Tor onion
  service, the `kestral` system user, folders and the systemd unit.

## Build and test

You need Go 1.23 or newer.

```
go test ./...
./build.sh amd64
```

The binary is `kestral-server-amd64`. Copy it to the server as
`/tmp/kestral-server`.

## Install on Debian 13

1. Copy `install.sh` and the binary to the server.
2. Run the script as root:

   ```
   sudo KESTRAL_BIN=/tmp/kestral-server bash /tmp/install.sh
   ```

3. Open a new SSH login to check that it still works.
4. Run `reboot` once to apply all kernel settings.

The script sets up the onion service itself. After the reboot, check the
services and read the onion address:

```
systemctl status tor kestral-server
sudo cat /var/lib/tor/kestral/hostname
```

The server listens on loopback only (`127.0.0.1:8422` by default). Its config
file is `/etc/kestral/kestral-server.conf`. By default a mailbox holds up to
5 GB (5 GiB, 5368709120 bytes) and 10,000 packets. Each fetch returns at most
8 packets, so large files from Kestrel arrive over several fetches. The rest
stay in the mailbox for the next fetch. The 5 GB limit lets a user send
several large files to a user who is offline. Make sure the server disk has
enough free space for the mailboxes (up to 5 GB for each user).

The mailbox limit counts sealed packet bytes on disk, not the original file
sizes. Kestrel packs each 600 KiB file chunk into about 820 KiB of encrypted
packet data, so a 500 MB file uses about 700 MB of mailbox space. A 5 GB
mailbox holds about seven 500 MB files. Packets also expire after 14 days by
default (`message_ttl_days = 14`), so an offline user must log in within that
time to receive them.

## Update an installed server

1. Build the new binary: `./build.sh amd64`.
2. Copy `kestral-server-amd64` to the server as `/tmp/kestral-server`.
3. Optional: keep a copy of the old binary for rollback:
   `sudo cp /opt/kestral/bin/kestral-server /root/kestral-server.old`.
4. Raise the mailbox limit in `/etc/kestral/kestral-server.conf` **before**
   the restart. Set these two lines:

   ```
   max_messages_per_mailbox = 10000
   max_mailbox_bytes = 5368709120
   ```

   If the config still has the old default lines (`5000` and `67108864`), you
   can instead run the new installer with the new binary. It raises only those
   old default values, keeps other custom settings, and restarts an active
   service:

   ```
   sudo KESTRAL_BIN=/tmp/kestral-server bash /tmp/install.sh
   ```

   If you use custom mailbox limits, edit the config by hand as above. A
   server that still has the old limits stops accepting new packets when its
   mailbox reaches 64 MiB or 5000 packets.

5. Install the binary and restart the service:

   ```
   sudo install -m 0750 -o root -g kestral /tmp/kestral-server /opt/kestral/bin/kestral-server
   sudo systemctl restart kestral-server
   ```

6. Check the service and the applied limits. The startup log shows
   `mailbox limits: max_mailbox_bytes=5368709120 max_messages_per_mailbox=10000`:

   ```
   systemctl status kestral-server
   sudo journalctl -u kestral-server -n 20 --no-pager
   ```
