# Kestrel

Kestrel is a private messenger for Windows 11. It talks to Kestrel Server, a
blind relay that stores sealed packets and cannot read them.

## Layout

- `client/` - the Windows 11 client: WPF app, core library, tests and MSI
  installer. See [client/README.md](client/README.md).
- `server/` - Kestrel Server: Go relay code, tests, build script and the
  Debian 13 install and hardening script. See [server/README.md](server/README.md).

The two parts are independent. The client and the server share only the
HTTP API v1 and the packet format.

## Quick start

Client (needs .NET 8 SDK, WiX 5 and the Tor expert bundle 16.0.4 files in
`client/Kestrel.App/Tor/`):

```
powershell -ExecutionPolicy Bypass -File client/build.ps1
```

Server (needs Go):

```
cd server
go test ./...
./build.sh amd64
```
