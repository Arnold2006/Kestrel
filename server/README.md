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
file is `/etc/kestral/kestral-server.conf`.
