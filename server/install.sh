#!/usr/bin/env bash
#
# Kestral Server - installer and hardening script for Debian 13 (trixie)
#
# What it does:
#   - Hardens SSH (key-only, modern crypto, admin-only login, root login off)
#   - Replaces any firewall with a default-deny nftables ruleset
#   - Applies kernel and network hardening (sysctl), module blacklist,
#     disables core dumps, hardening of sudo/PAM/passwords
#   - Turns on automatic security updates, auditd, AppArmor, chrony
#   - Disables and masks common unneeded services
#   - Installs Tor and publishes Kestral Server as a v3 onion service
#   - Creates the 'kestral' system user, folders and a sandboxed systemd unit
#     for the Kestral Server binary (if the binary is present)
#   - Sets the journal to RAM-only (volatile), so no logs survive a reboot
#
# Before you run it:
#   1. Upload this script to the server and run it as root over SSH.
#   2. The script does NOT change SSH users, passwords, keys or the login
#      method. Your current SSH login keeps working after it finishes.
#   3. Optional settings (environment variables):
#        SSH_PORT=              SSH port (default: auto-detected from sshd)
#        ADMIN_SOURCE=          CIDR allowed to reach SSH, e.g. 203.0.113.7/32
#                               (default: anywhere, rate limited)
#        KESTRAL_PORT=8422      local loopback port Kestral Server listens on
#        KESTRAL_BIN=/path/bin  install this Kestral Server binary to /kestrel/server
#        DISABLE_IPV6=0         set to 1 to turn IPv6 off completely
#        BLACKLIST_USB_STORAGE=1 set to 0 to keep USB storage working
#        SKIP_UPGRADE=0         set to 1 to skip the first full upgrade
#
# After it finishes: run 'reboot' once to apply all kernel settings.
# Nothing listens on a public port. Kestral Server is reachable only via Tor.
#
set -euo pipefail

# ----------------------------- settings -------------------------------------
ADMIN_SOURCE="${ADMIN_SOURCE:-}"
SSH_PORT="${SSH_PORT:-}"   # empty = auto-detect the running sshd port
KESTRAL_PORT="${KESTRAL_PORT:-8422}"
KESTRAL_BIN="${KESTRAL_BIN:-}"
DISABLE_IPV6="${DISABLE_IPV6:-0}"
BLACKLIST_USB_STORAGE="${BLACKLIST_USB_STORAGE:-1}"
SKIP_UPGRADE="${SKIP_UPGRADE:-0}"

export DEBIAN_FRONTEND=noninteractive
APT="apt-get -y -o Dpkg::Options::=--force-confdef -o Dpkg::Options::=--force-confold"
KESTRAL_USER="kestral"
KESTRAL_ROOT="/kestrel"
KESTRAL_SERVER_DIR="${KESTRAL_ROOT}/server"
KESTRAL_MAILBOX_DIR="${KESTRAL_ROOT}/mailbox"
KESTRAL_CONF="${KESTRAL_SERVER_DIR}/kestral-server.conf"
KESTRAL_BIN_DEST="${KESTRAL_SERVER_DIR}/kestral-server"
KESTRAL_UNIT="${KESTRAL_SERVER_DIR}/kestral-server.service"
KESTRAL_UNIT_LINK="/etc/systemd/system/kestral-server.service"
OLD_KESTRAL_BIN="/opt/kestral/bin/kestral-server"
OLD_KESTRAL_CONF="/etc/kestral/kestral-server.conf"
OLD_KESTRAL_DATA="/var/lib/kestral/store"
# Tor owns its onion keys and hostname, so these stay in Tor's system folder.
ONION_DIR="/var/lib/tor/kestral"
SSH_DROPIN="/etc/ssh/sshd_config.d/00-kestral.conf"
TOR_START="# >>> Kestral Server onion service >>>"
TOR_END="# <<< Kestral Server onion service <<<"

log()  { printf '\n\033[1;32m[+]\033[0m %s\n' "$*"; }
warn() { printf '\033[1;33m[!]\033[0m %s\n' "$*" >&2; }
die()  { printf '\033[1;31m[x]\033[0m %s\n' "$*" >&2; exit 1; }

# ----------------------------- preflight ------------------------------------
[ "$(id -u)" -eq 0 ] || die "Run this script as root."
command -v apt-get >/dev/null 2>&1 || die "apt-get not found. This script is for Debian."

if [ -r /etc/os-release ]; then
  . /etc/os-release
  [ "${ID:-}" = "debian" ] || die "This script is for Debian only (found: ${ID:-unknown})."
  if [ "${VERSION_ID:-}" != "13" ]; then
    warn "This script was written for Debian 13 (trixie). Found: ${PRETTY_NAME:-unknown}. Continuing anyway."
  fi
fi

if [ -z "$SSH_PORT" ]; then
  SSH_PORT="$(sshd -T 2>/dev/null | awk '$1=="port"{print $2}' | sort -un | awk 'NR==1{print $1}' || true)"
fi
SSH_PORT="${SSH_PORT:-22}"
case "$SSH_PORT" in *[!0-9]*) die "SSH_PORT must be a number." ;; esac
case "$KESTRAL_PORT" in ''|*[!0-9]*) die "KESTRAL_PORT must be a number." ;; esac
[ "$SSH_PORT" != "$KESTRAL_PORT" ] || die "SSH_PORT and KESTRAL_PORT must differ."

log "SSH port for the firewall: ${SSH_PORT}"

# ----------------------------- packages -------------------------------------
log "Updating package lists and system"
$APT update
if [ "$SKIP_UPGRADE" != "1" ]; then
  $APT full-upgrade
fi

log "Installing hardening and Kestral Server packages"
$APT install --no-install-recommends \
  openssh-server sudo \
  nftables fail2ban \
  unattended-upgrades apt-listchanges needrestart \
  apparmor apparmor-profiles apparmor-utils \
  auditd audispd-plugins \
  chrony tor \
  libpam-pwquality \
  debsums rkhunter lynis

# ----------------------------- sysctl ---------------------------------------
log "Applying kernel and network hardening (sysctl)"
cat > /etc/sysctl.d/99-kestral.conf <<'EOF'
# Kestral Server hardening - kernel and network
# --- kernel ---
kernel.dmesg_restrict = 1
kernel.kptr_restrict = 2
kernel.perf_event_paranoid = 3
kernel.yama.ptrace_scope = 3
kernel.unprivileged_bpf_disabled = 1
net.core.bpf_jit_harden = 2
kernel.sysrq = 0
kernel.kexec_load_disabled = 1
kernel.io_uring_disabled = 2
kernel.randomize_va_space = 2
user.max_user_namespaces = 0
vm.unprivileged_userfaultfd = 0
fs.suid_dumpable = 0
fs.protected_hardlinks = 1
fs.protected_symlinks = 1
fs.protected_fifos = 2
fs.protected_regular = 2
dev.tty.ldisc_autoload = 0
# --- network ---
net.ipv4.ip_forward = 0
net.ipv6.conf.all.forwarding = 0
net.ipv4.conf.all.rp_filter = 1
net.ipv4.conf.default.rp_filter = 1
net.ipv4.tcp_syncookies = 1
net.ipv4.conf.all.accept_redirects = 0
net.ipv4.conf.default.accept_redirects = 0
net.ipv4.conf.all.secure_redirects = 0
net.ipv4.conf.default.secure_redirects = 0
net.ipv4.conf.all.send_redirects = 0
net.ipv4.conf.default.send_redirects = 0
net.ipv4.conf.all.log_martians = 1
net.ipv4.icmp_echo_ignore_broadcasts = 1
net.ipv4.icmp_ignore_bogus_error_responses = 1
net.ipv4.tcp_timestamps = 0
net.ipv4.conf.all.accept_source_route = 0
net.ipv4.conf.default.accept_source_route = 0
net.ipv6.conf.all.accept_redirects = 0
net.ipv6.conf.default.accept_redirects = 0
net.ipv6.conf.all.accept_source_route = 0
net.ipv6.conf.default.accept_source_route = 0
net.ipv6.conf.all.accept_ra = 0
net.ipv6.conf.default.accept_ra = 0
net.ipv6.icmp.echo_ignore_anycast = 1
EOF
if [ "$DISABLE_IPV6" = "1" ]; then
  cat >> /etc/sysctl.d/99-kestral.conf <<'EOF'
# --- IPv6 disabled ---
net.ipv6.conf.all.disable_ipv6 = 1
net.ipv6.conf.default.disable_ipv6 = 1
net.ipv6.conf.lo.disable_ipv6 = 1
EOF
fi
sysctl --system >/dev/null 2>&1 || warn "Some sysctl keys were rejected by this kernel. Check: sysctl --system"

# ----------------------------- kernel modules -------------------------------
log "Blacklisting unneeded kernel modules"
{
  echo "# Kestral Server module blacklist"
  for m in dccp sctp rds tipc n-hdlc cramfs freevxfs jffs2 hfs hfsplus udf; do
    echo "install ${m} /bin/false"
    echo "blacklist ${m}"
  done
  if [ "$BLACKLIST_USB_STORAGE" = "1" ]; then
    echo "install usb-storage /bin/false"
    echo "blacklist usb-storage"
    echo "install uas /bin/false"
    echo "blacklist uas"
  fi
} > /etc/modprobe.d/99-kestral-blacklist.conf

# ----------------------------- limits / core dumps --------------------------
cat > /etc/security/limits.d/99-kestral.conf <<'EOF'
# No core dumps for anyone
* hard core 0
* soft core 0
root hard core 0
root soft core 0
EOF

install -d -m 0755 /etc/systemd/coredump.conf.d
cat > /etc/systemd/coredump.conf.d/99-kestral.conf <<'EOF'
[Coredump]
Storage=none
ProcessSizeMax=0
EOF

# ----------------------------- journal: RAM only ----------------------------
log "Setting journal to RAM-only (volatile)"
install -d -m 0755 /etc/systemd/journald.conf.d
cat > /etc/systemd/journald.conf.d/99-kestral.conf <<'EOF'
[Journal]
Storage=volatile
RuntimeMaxUse=64M
ForwardToSyslog=no
ForwardToWall=no
EOF

# ----------------------------- passwords / PAM ------------------------------
log "Hardening passwords, PAM and sudo"
if ! grep -q '^# >>> Kestral pwquality' /etc/security/pwquality.conf 2>/dev/null; then
  cat >> /etc/security/pwquality.conf <<'EOF'
# >>> Kestral pwquality >>>
minlen = 20
minclass = 4
maxrepeat = 3
maxsequence = 4
dictcheck = 1
usercheck = 1
enforcing = 1
# <<< Kestral pwquality <<<
EOF
fi

if [ -f /etc/login.defs ]; then
  sed -i -E 's/^#?[[:space:]]*UMASK[[:space:]]+.*/UMASK 027/' /etc/login.defs
fi
if [ -f /etc/pam.d/common-password ]; then
  sed -i 's/[[:space:]]nullok\b//g' /etc/pam.d/common-password
fi

cat > /etc/security/faillock.conf <<'EOF'
# Kestral Server: lock account after repeated failed logins
deny = 5
unlock_time = 900
even_deny_root
root_unlock_time = 900
silent
audit
EOF
if [ -f /usr/share/pam-configs/faillock ] && command -v pam-auth-update >/dev/null 2>&1; then
  pam-auth-update --enable faillock --package || warn "pam-auth-update faillock failed"
fi

cat > /etc/sudoers.d/99-kestral <<'EOF'
# Kestral Server sudo hardening
Defaults use_pty
Defaults timestamp_timeout=5
Defaults passwd_tries=3
Defaults !visiblepw
Defaults log_output
EOF
chmod 440 /etc/sudoers.d/99-kestral
visudo -cf /etc/sudoers.d/99-kestral >/dev/null || die "sudoers drop-in is invalid"

# ----------------------------- SSH ------------------------------------------
log "Hardening SSH"
if ! grep -Eq '^[[:space:]]*Include[[:space:]]+/etc/ssh/sshd_config\.d/\*\.conf' /etc/ssh/sshd_config; then
  sed -i '1i Include /etc/ssh/sshd_config.d/*.conf' /etc/ssh/sshd_config
fi
install -d -m 0755 /etc/ssh/sshd_config.d
cp -a "$SSH_DROPIN" "${SSH_DROPIN}.bak" 2>/dev/null || true
cat > "$SSH_DROPIN" <<EOF
# Kestral Server SSH hardening (managed by install.sh)
# Login method, users, keys and port are left unchanged on purpose.
PermitUserEnvironment no
X11Forwarding no
AllowAgentForwarding no
AllowTcpForwarding no
PermitTunnel no
GatewayPorts no
PermitListen none
PermitOpen none
LoginGraceTime 20
MaxAuthTries 3
MaxSessions 2
MaxStartups 10:30:60
ClientAliveInterval 300
ClientAliveCountMax 2
LogLevel VERBOSE
KexAlgorithms sntrup761x25519-sha512@openssh.com,curve25519-sha256,curve25519-sha256@libssh.org
Ciphers chacha20-poly1305@openssh.com,aes256-gcm@openssh.com,aes128-gcm@openssh.com
MACs umac-128-etm@openssh.com,hmac-sha2-512-etm@openssh.com,hmac-sha2-256-etm@openssh.com
EOF
if ! sshd -t; then
  rm -f "$SSH_DROPIN"
  die "sshd config test failed. Removed ${SSH_DROPIN}. SSH was NOT changed."
fi
systemctl restart ssh || die "Could not restart SSH. Check 'sshd -t' before disconnecting."

# ----------------------------- firewall -------------------------------------
log "Installing default-deny nftables firewall"
if [ -n "$ADMIN_SOURCE" ]; then
  SSH_NFT_RULE="ip saddr ${ADMIN_SOURCE} tcp dport ${SSH_PORT} ct state new limit rate 15/minute burst 20 packets accept"
else
  SSH_NFT_RULE="tcp dport ${SSH_PORT} ct state new limit rate 15/minute burst 20 packets accept"
fi

cat > /etc/nftables.conf <<EOF
#!/usr/sbin/nft -f
# Kestral Server firewall - default deny inbound. Only SSH is open, Tor needs no open port.
flush ruleset

table inet kestral_filter {
    chain input {
        type filter hook input priority filter; policy drop;
        iif "lo" accept
        ct state established,related accept
        ct state invalid drop
        icmp type echo-request limit rate 5/second burst 10 packets accept
        icmpv6 type { nd-router-advert, nd-neighbor-solicit, nd-neighbor-advert } accept
        icmpv6 type { echo-request, destination-unreachable, packet-too-big, time-exceeded, parameter-problem } limit rate 5/second burst 10 packets accept
        ${SSH_NFT_RULE}
        counter comment "drop and count everything else"
    }
    chain forward {
        type filter hook forward priority filter; policy drop;
    }
    chain output {
        type filter hook output priority filter; policy accept;
    }
}
EOF
chmod 640 /etc/nftables.conf
if ! nft -c -f /etc/nftables.conf; then
  die "nftables config test failed. Firewall was NOT applied."
fi
for fw in ufw firewalld iptables-persistent netfilter-persistent; do
  systemctl disable --now "$fw" >/dev/null 2>&1 || true
  systemctl mask "$fw" >/dev/null 2>&1 || true
done
nft -f /etc/nftables.conf
systemctl enable nftables >/dev/null 2>&1 || true
warn "Firewall is live: inbound is dropped except SSH on port ${SSH_PORT}${ADMIN_SOURCE:+ from ${ADMIN_SOURCE}}."

# ----------------------------- fail2ban -------------------------------------
log "Configuring fail2ban for SSH"
cat > /etc/fail2ban/jail.local <<EOF
[DEFAULT]
bantime = 1h
findtime = 10m
maxretry = 5
bantime.increment = true
bantime.maxtime = 24h
backend = systemd
banaction = nftables-multiport

[sshd]
enabled = true
port = ${SSH_PORT}
mode = aggressive
EOF
systemctl enable --now fail2ban >/dev/null 2>&1 || warn "fail2ban did not start. Check: journalctl -u fail2ban"

# ----------------------------- automatic updates ----------------------------
log "Configuring automatic security updates"
cat > /etc/apt/apt.conf.d/20auto-upgrades <<'EOF'
APT::Periodic::Update-Package-Lists "1";
APT::Periodic::Download-Upgradeable-Packages "1";
APT::Periodic::AutocleanInterval "7";
APT::Periodic::Unattended-Upgrade "1";
EOF
cat > /etc/apt/apt.conf.d/99-kestral-unattended-upgrades <<'EOF'
Unattended-Upgrade::Origins-Pattern {
        "origin=Debian,codename=${distro_codename},label=Debian";
        "origin=Debian,codename=${distro_codename},label=Debian-Security";
        "origin=Debian,codename=${distro_codename}-security,label=Debian-Security";
};
Unattended-Upgrade::Package-Blacklist {
};
Unattended-Upgrade::Remove-Unused-Kernel-Packages "true";
Unattended-Upgrade::Remove-New-Unused-Dependencies "true";
Unattended-Upgrade::Remove-Unused-Dependencies "true";
Unattended-Upgrade::Automatic-Reboot "true";
Unattended-Upgrade::Automatic-Reboot-WithUsers "true";
Unattended-Upgrade::Automatic-Reboot-Time "03:30";
Unattended-Upgrade::MinimalSteps "true";
EOF
cat > /etc/apt/apt.conf.d/99-kestral-apt <<'EOF'
APT::Get::AllowUnauthenticated "false";
Acquire::AllowInsecureRepositories "false";
Acquire::AllowDowngradeToInsecureRepositories "false";
EOF
systemctl enable --now unattended-upgrades >/dev/null 2>&1 || warn "unattended-upgrades did not start"

# ----------------------------- auditd ---------------------------------------
log "Configuring auditd"
cat > /etc/audit/rules.d/99-kestral.rules <<'EOF'
-D
-b 8192
--backlog_wait_time 60000
-f 1
-w /etc/passwd -p wa -k identity
-w /etc/shadow -p wa -k identity
-w /etc/group -p wa -k identity
-w /etc/gshadow -p wa -k identity
-w /etc/sudoers -p wa -k scope
-w /etc/sudoers.d -p wa -k scope
-w /etc/ssh/sshd_config -p wa -k sshd
-w /etc/ssh/sshd_config.d -p wa -k sshd
-w /etc/tor/torrc -p wa -k torrc
-w /etc/nftables.conf -p wa -k firewall
-w /sbin/insmod -p x -k modules
-w /sbin/rmmod -p x -k modules
-w /sbin/modprobe -p x -k modules
-a always,exit -F arch=b64 -S init_module,finit_module,delete_module -k modules
EOF
augenrules --load >/dev/null 2>&1 || warn "audit rules load failed"
systemctl enable --now auditd >/dev/null 2>&1 || warn "auditd did not start"

# ----------------------------- AppArmor / chrony ----------------------------
log "Enabling AppArmor and chrony"
systemctl enable --now apparmor >/dev/null 2>&1 || warn "AppArmor did not start"
aa-enforce /etc/apparmor.d/* >/dev/null 2>&1 || true
systemctl enable --now chrony >/dev/null 2>&1 || warn "chrony did not start"

# ----------------------------- disable services -----------------------------
log "Disabling unneeded services"
for svc in avahi-daemon cups cups-browsed bluetooth ModemManager rpcbind \
           nfs-server nfs-kernel-server bind9 named dnsmasq postfix exim4 dovecot \
           rsync telnet.socket inetd xinetd squid apache2 nginx lighttpd \
           smbd nmbd winbind snmpd lpd rsh.socket rexec.socket finger.socket \
           talk.socket tftp.socket isc-dhcp-server isc-dhcp-server6 radvd hostapd; do
  if systemctl list-unit-files "${svc}.service" --no-legend 2>/dev/null | grep -q .; then
    systemctl disable --now "${svc}.service" >/dev/null 2>&1 || true
    systemctl mask "${svc}.service" >/dev/null 2>&1 || true
  fi
done
systemctl mask debug-shell.service >/dev/null 2>&1 || true
systemctl set-default multi-user.target >/dev/null 2>&1 || true

# ----------------------------- misc files -----------------------------------
[ -f /boot/grub/grub.cfg ] && chmod 600 /boot/grub/grub.cfg || true
[ -d /boot ] && chmod 700 /boot || true
: > /etc/issue || true
: > /etc/issue.net || true
rm -f /etc/motd || true

# ----------------------------- Tor onion service -----------------------------
log "Installing Kestral Server onion service in Tor"
touch /etc/tor/torrc
append_tor_block() {
  local extra="${1:-}"
  sed -i "/^# >>> Kestral Server onion service >>>$/,/^# <<< Kestral Server onion service <<<$/d" /etc/tor/torrc
  {
    echo "$TOR_START"
    echo "HiddenServiceDir ${ONION_DIR}/"
    echo "HiddenServiceVersion 3"
    echo "HiddenServicePort ${KESTRAL_PORT} 127.0.0.1:${KESTRAL_PORT}"
    echo "HiddenServiceMaxStreams 50"
    echo "HiddenServiceMaxStreamsCloseCircuit 1"
    if [ -n "$extra" ]; then printf '%s\n' "$extra"; fi
    echo "$TOR_END"
  } >> /etc/tor/torrc
}

append_tor_block ""
if ! runuser -u debian-tor -- tor --verify-config -f /etc/tor/torrc >/dev/null 2>&1; then
  die "Tor config test failed. Tor was NOT changed. Check /etc/tor/torrc"
fi
# Add DoS defenses only if this Tor version supports them
append_tor_block "HiddenServiceEnableIntroDoSDefense 1
HiddenServicePoWDefensesEnabled 1"
if ! runuser -u debian-tor -- tor --verify-config -f /etc/tor/torrc >/dev/null 2>&1; then
  warn "This Tor version does not support onion DoS defense options. Using the basic config."
  append_tor_block ""
fi

systemctl enable tor >/dev/null 2>&1 || true
systemctl restart tor || die "Tor did not start. Check: journalctl -u tor"
ONION_HOST=""
for _ in $(seq 1 30); do
  if [ -s "${ONION_DIR}/hostname" ]; then
    ONION_HOST="$(cat "${ONION_DIR}/hostname")"
    break
  fi
  sleep 1
done
if [ -n "$ONION_HOST" ]; then
  log "Onion address: ${ONION_HOST}"
else
  warn "Onion hostname not ready yet. Later, run: cat ${ONION_DIR}/hostname"
fi

# ----------------------------- Kestral Server app ----------------------------
log "Creating Kestral Server user, folders and service"

# Stop the service before moving mailboxes or changing the binary.
if systemctl is-active --quiet kestral-server; then
  systemctl stop kestral-server >/dev/null 2>&1 || die "Could not stop kestral-server before the folder change."
fi

if ! id "$KESTRAL_USER" >/dev/null 2>&1; then
  useradd --system --no-create-home --home-dir "$KESTRAL_SERVER_DIR" --shell /usr/sbin/nologin "$KESTRAL_USER"
else
  usermod --home "$KESTRAL_SERVER_DIR" "$KESTRAL_USER" >/dev/null 2>&1 || true
fi

install -d -m 0755 -o root -g root "$KESTRAL_ROOT"
install -d -m 0750 -o root -g "$KESTRAL_USER" "$KESTRAL_SERVER_DIR"
install -d -m 0700 -o "$KESTRAL_USER" -g "$KESTRAL_USER" "$KESTRAL_MAILBOX_DIR"
AVAIL_KB="$(df -Pk "$KESTRAL_MAILBOX_DIR" 2>/dev/null | awk 'NR==2 {print $4}' || true)"
case "$AVAIL_KB" in
  ''|*[!0-9]*) ;;
  *) if [ "$AVAIL_KB" -lt 5242880 ]; then
       warn "Less than 5 GB is free for ${KESTRAL_MAILBOX_DIR}. Full mailboxes can fill the disk."
     fi ;;
esac

# Keep a copy of the installer with the other server files.
if [ -f "$0" ] && [ "$(readlink -f "$0")" != "${KESTRAL_SERVER_DIR}/install.sh" ]; then
  install -m 0750 -o root -g root "$0" "${KESTRAL_SERVER_DIR}/install.sh"
fi

# Move mailbox folders from the old layout to /kestrel/mailbox.
migrate_mailboxes() {
  local src_root="$1"
  [ -d "$src_root" ] || return 0
  local src name dest moved=0
  for src in "$src_root"/*; do
    [ -e "$src" ] || continue
    name="$(basename "$src")"
    dest="${KESTRAL_MAILBOX_DIR}/${name}"
    if [ -e "$dest" ]; then
      die "Cannot move ${src}: ${dest} already exists. No data was overwritten."
    fi
    mv "$src" "$dest"
    moved=$((moved + 1))
  done
  if [ "$moved" -gt 0 ]; then
    log "Moved ${moved} mailbox folder(s) from ${src_root} to ${KESTRAL_MAILBOX_DIR}"
  fi
  rmdir "$src_root" 2>/dev/null || true
}

OLD_CONF_DATA_DIR=""
if [ -f "$OLD_KESTRAL_CONF" ]; then
  OLD_CONF_DATA_DIR="$(sed -nE 's/^[[:space:]]*data_dir[[:space:]]*=[[:space:]]*(.*[^[:space:]])[[:space:]]*$/\1/p' "$OLD_KESTRAL_CONF" | tail -n 1)"
  OLD_CONF_DATA_DIR="${OLD_CONF_DATA_DIR:-$OLD_KESTRAL_DATA}"
fi
OLD_MAILBOX_SOURCE=""
if [ -n "$OLD_CONF_DATA_DIR" ]; then
  OLD_MAILBOX_SOURCE="${OLD_CONF_DATA_DIR%/}/mailboxes"
elif [ -d "${OLD_KESTRAL_DATA}/mailboxes" ]; then
  OLD_MAILBOX_SOURCE="${OLD_KESTRAL_DATA}/mailboxes"
fi
if [ -n "$OLD_MAILBOX_SOURCE" ] && [ "$OLD_MAILBOX_SOURCE" != "${KESTRAL_MAILBOX_DIR}/mailboxes" ]; then
  migrate_mailboxes "$OLD_MAILBOX_SOURCE"
fi

HAVE_BIN=0
if [ -n "$KESTRAL_BIN" ] && [ -f "$KESTRAL_BIN" ]; then
  install -m 0750 -o root -g "$KESTRAL_USER" "$KESTRAL_BIN" "$KESTRAL_BIN_DEST"
  HAVE_BIN=1
elif [ -x "$KESTRAL_BIN_DEST" ]; then
  HAVE_BIN=1
elif [ -x "$OLD_KESTRAL_BIN" ]; then
  install -m 0750 -o root -g "$KESTRAL_USER" "$OLD_KESTRAL_BIN" "$KESTRAL_BIN_DEST"
  HAVE_BIN=1
fi

if [ ! -f "$KESTRAL_CONF" ]; then
  if [ -f "$OLD_KESTRAL_CONF" ]; then
    install -m 0640 -o root -g "$KESTRAL_USER" "$OLD_KESTRAL_CONF" "$KESTRAL_CONF"
  else
    cat > "$KESTRAL_CONF" <<EOF
# Kestral Server config (keys must match the Kestral Server binary)
listen = 127.0.0.1:${KESTRAL_PORT}
# Never listen on a public address. Tor reaches this port on loopback only.
data_dir = ${KESTRAL_MAILBOX_DIR}
message_ttl_days = 14
max_packet_bytes = 1048576
max_messages_per_mailbox = 10000
# 5 GiB mailbox, so an offline user can receive several large files.
max_mailbox_bytes = 5368709120
EOF
  fi
fi

# Point the config at the mailbox folder under /kestrel.
if grep -Eq '^[[:space:]]*data_dir[[:space:]]*=' "$KESTRAL_CONF"; then
  CUR_DATA_DIR="$(sed -nE 's/^[[:space:]]*data_dir[[:space:]]*=[[:space:]]*(.*[^[:space:]])[[:space:]]*$/\1/p' "$KESTRAL_CONF" | tail -n 1)"
  if [ "$CUR_DATA_DIR" != "$KESTRAL_MAILBOX_DIR" ]; then
    sed -i -E "s|^[[:space:]]*data_dir[[:space:]]*=.*\$|data_dir = ${KESTRAL_MAILBOX_DIR}|" "$KESTRAL_CONF"
  fi
else
  printf '\ndata_dir = %s\n' "$KESTRAL_MAILBOX_DIR" >> "$KESTRAL_CONF"
fi

# Raise the old default mailbox limits (64 MiB and 5000 packets).
# Other custom values stay as they are.
if grep -Eq '^[[:space:]]*max_mailbox_bytes[[:space:]]*=[[:space:]]*67108864[[:space:]]*$' "$KESTRAL_CONF"; then
  sed -i -E 's/^[[:space:]]*max_mailbox_bytes[[:space:]]*=[[:space:]]*67108864[[:space:]]*$/max_mailbox_bytes = 5368709120/' "$KESTRAL_CONF"
fi
if grep -Eq '^[[:space:]]*max_messages_per_mailbox[[:space:]]*=[[:space:]]*5000[[:space:]]*$' "$KESTRAL_CONF"; then
  sed -i -E 's/^[[:space:]]*max_messages_per_mailbox[[:space:]]*=[[:space:]]*5000[[:space:]]*$/max_messages_per_mailbox = 10000/' "$KESTRAL_CONF"
fi
chown root:"$KESTRAL_USER" "$KESTRAL_CONF"
chmod 640 "$KESTRAL_CONF"

# Remove old copies only after the new files exist. rmdir keeps unexpected files.
if [ -f "$KESTRAL_CONF" ] && [ -f "$OLD_KESTRAL_CONF" ]; then
  rm -f "$OLD_KESTRAL_CONF"
fi
if [ -f "$KESTRAL_BIN_DEST" ] && [ -f "$OLD_KESTRAL_BIN" ]; then
  rm -f "$OLD_KESTRAL_BIN"
fi
cleanup_old_dir() {
  local d="$1"
  [ -d "$d" ] || return 0
  rmdir "$d" 2>/dev/null || warn "Old folder still contains files: $d"
}
if [ -n "$OLD_CONF_DATA_DIR" ] && [ "$OLD_CONF_DATA_DIR" != "$OLD_KESTRAL_DATA" ] && [ "$OLD_CONF_DATA_DIR" != "$KESTRAL_MAILBOX_DIR" ]; then
  cleanup_old_dir "$OLD_CONF_DATA_DIR"
fi
cleanup_old_dir "$OLD_KESTRAL_DATA"
cleanup_old_dir /var/lib/kestral
cleanup_old_dir /opt/kestral/bin
cleanup_old_dir /opt/kestral
cleanup_old_dir /etc/kestral

cat > "$KESTRAL_UNIT" <<EOF
[Unit]
Description=Kestral Server (store-and-forward relay, reachable only via Tor)
After=network-online.target tor.service
Wants=network-online.target tor.service
ConditionPathExists=${KESTRAL_BIN_DEST}

[Service]
Type=simple
User=${KESTRAL_USER}
Group=${KESTRAL_USER}
ExecStart=${KESTRAL_BIN_DEST} --config ${KESTRAL_CONF}
Restart=on-failure
RestartSec=5
ReadWritePaths=${KESTRAL_MAILBOX_DIR}
UMask=0077
LimitNOFILE=4096
### sandboxing ###
NoNewPrivileges=yes
ProtectSystem=strict
ProtectHome=yes
PrivateDevices=yes
PrivateTmp=yes
ProtectKernelTunables=yes
ProtectKernelModules=yes
ProtectKernelLogs=yes
ProtectControlGroups=yes
ProtectClock=yes
ProtectHostname=yes
ProtectProc=invisible
ProcSubset=pid
RestrictNamespaces=yes
RestrictRealtime=yes
RestrictSUIDSGID=yes
LockPersonality=yes
MemoryDenyWriteExecute=yes
SystemCallArchitectures=native
SystemCallFilter=@system-service
SystemCallErrorNumber=EPERM
CapabilityBoundingSet=
AmbientCapabilities=
IPAddressAllow=localhost
IPAddressDeny=any
RestrictAddressFamilies=AF_UNIX AF_INET AF_INET6

[Install]
WantedBy=multi-user.target
EOF
chown root:root "$KESTRAL_UNIT"
chmod 0644 "$KESTRAL_UNIT"
ln -sfn "$KESTRAL_UNIT" "$KESTRAL_UNIT_LINK"
systemctl daemon-reload

if [ "$HAVE_BIN" = "1" ]; then
  systemctl enable kestral-server >/dev/null 2>&1 || true
  if systemctl restart kestral-server >/dev/null 2>&1 && sleep 1 && systemctl is-active --quiet kestral-server; then
    log "Kestral Server service is active (files: ${KESTRAL_SERVER_DIR}, mailboxes: ${KESTRAL_MAILBOX_DIR})"
  else
    warn "kestral-server did not start. Check: journalctl -u kestral-server"
  fi
else
  warn "No Kestral Server binary found. Put it at ${KESTRAL_BIN_DEST} (owner root, mode 0750),"
  warn "then run: systemctl enable --now kestral-server"
fi

# ----------------------------- integrity baseline ---------------------------
if command -v rkhunter >/dev/null 2>&1; then
  rkhunter --propupd >/dev/null 2>&1 || true
fi

# ----------------------------- summary --------------------------------------
cat <<EOF

=====================================================================
 Kestral Server install and hardening is done.
=====================================================================
 SSH:                      port ${SSH_PORT}, login method unchanged, forwarding off
 Onion address (v3):       ${ONION_HOST:-not ready yet - cat ${ONION_DIR}/hostname}
 Tor mode:                 onion service -> 127.0.0.1:${KESTRAL_PORT}
 Firewall:                 default deny inbound; no public ports
 Kernel + module policy:   active now; full effect after reboot
 Journal:                  RAM only (no logs after reboot)
 Auto security updates:    on, auto-reboot at 03:30 if needed
 Kestral Server files:     ${KESTRAL_SERVER_DIR}
 Kestral Server mailboxes: ${KESTRAL_MAILBOX_DIR}
 Kestral Server service:   $([ "$HAVE_BIN" = "1" ] && echo "enabled" || echo "not installed yet (no binary)")

 NEXT STEPS
 1. Open a NEW SSH login to test that it still works (do not close this one yet).
 2. Run: reboot     (applies the last kernel/module settings)
 3. Give users the onion address above (and port ${KESTRAL_PORT}).
=====================================================================
EOF
