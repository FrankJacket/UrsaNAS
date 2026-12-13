#!/bin/sh
# UrsaNAS installer / updater. Run as root on the NAS (Debian 13 or Ubuntu Server 26.04, x86-64; ARM64 is unsupported, from sources only).
#
#   curl -fsSL <raw URL of this script> | sudo sh -s -- [--no-zfs]   (downloads the newest release)
#   sudo ./install.sh [--no-zfs] [DIR]   (from an extracted package; DIR defaults to this script's folder)
#
# Running it again installs the new binaries over the old ones and keeps all data and settings.
set -eu

WITH_ZFS=1; SRC=
for arg in "$@"; do
  case "$arg" in
    --no-zfs)      WITH_ZFS=0 ;;
    -h|--help)     sed -n '2,7p' "$0" | sed 's/^# \{0,1\}//'; exit 0 ;;
    -*)            echo "Unknown option: $arg" >&2; exit 2 ;;
    *)             SRC="$arg" ;;
  esac
done
[ -n "$SRC" ] || SRC=$(CDPATH= cd -- "$(dirname -- "$0")" && pwd)

say()  { printf '\n==> %s\n' "$*"; }
warn() { printf 'WARNING: %s\n' "$*" >&2; }
die()  { printf 'ERROR: %s\n' "$*" >&2; exit 1; }

# ---------------------------------------------------------------- checks
[ "$(id -u)" -eq 0 ] || die "run this script as root (use sudo)"

# ---------------------------------------------------------------- download (when run on its own, e.g. piped from curl)
# Without the program next to it, the script fetches the newest release (pre-releases included) and runs the installer it contains.
# For a private repository, set GITHUB_TOKEN to a token that can read the repository contents.
if [ ! -f "$SRC/Nas.Agent/Nas.Agent" ]; then
  # Only x86-64 packages are published: never download one on another processor.
  if command -v dpkg >/dev/null 2>&1; then
    case "$(dpkg --print-architecture)" in
      amd64) ;;
      *) die "no UrsaNAS package is published for this processor: build one from the sources (deploy/build-package.sh) and run the install.sh it contains" ;;
    esac
  fi
  REPO=FrankJacket/UrsaNAS
  fetch() { # fetch URL [OUTPUT]  (stdout when no output file)
    if command -v curl >/dev/null 2>&1; then
      curl -fsSL ${GITHUB_TOKEN:+-H "Authorization: Bearer $GITHUB_TOKEN"} -H "Accept: ${ACCEPT:-application/vnd.github+json}" ${2:+-o "$2"} "$1"
    elif command -v wget >/dev/null 2>&1; then
      wget -q ${GITHUB_TOKEN:+--header="Authorization: Bearer $GITHUB_TOKEN"} --header="Accept: ${ACCEPT:-application/vnd.github+json}" -O "${2:--}" "$1"
    else
      die "curl or wget is required to download UrsaNAS"
    fi
  }
  say "Looking for the newest UrsaNAS release"
  JSON=$(fetch "https://api.github.com/repos/$REPO/releases?per_page=1") \
    || die "cannot read the releases of $REPO (private repository? set GITHUB_TOKEN)"
  # Each asset lists its API "url" before its "name": remember the last asset url and print it when the name matches.
  asset_url() { printf '%s\n' "$JSON" | grep -oE '"(url|name)": *"[^"]*"' \
      | awk -F'"' -v pat="$1" '$2=="url" && $4 ~ /\/releases\/assets\/[0-9]+$/ {u=$4} $2=="name" && $4 ~ pat {print u; exit}'; }
  PKG_URL=$(asset_url '^ursanas-.*-linux-x64[.]tar[.]gz$')
  [ -n "$PKG_URL" ] || die "no UrsaNAS package found in the newest release of $REPO"
  SUM_URL=$(asset_url '^ursanas-.*-linux-x64[.]tar[.]gz[.]sha256$')
  TMP=$(mktemp -d); trap 'rm -rf "$TMP"' EXIT
  say "Downloading"
  ACCEPT=application/octet-stream fetch "$PKG_URL" "$TMP/pkg.tar.gz" || die "download failed"
  if [ -n "$SUM_URL" ]; then
    ACCEPT=application/octet-stream fetch "$SUM_URL" "$TMP/pkg.sha256" || die "checksum download failed"
    [ "$(sha256sum "$TMP/pkg.tar.gz" | cut -d' ' -f1)" = "$(cut -d' ' -f1 "$TMP/pkg.sha256")" ] || die "checksum mismatch: the download is corrupted"
  fi
  tar -xzf "$TMP/pkg.tar.gz" -C "$TMP"
  INNER=$(ls -d "$TMP"/ursanas-*/ 2>/dev/null | head -1)
  [ -n "$INNER" ] && [ -f "${INNER}install.sh" ] || die "unexpected package layout"
  # Not exec: the trap above must remove the download folder afterwards.
  sh "${INNER}install.sh" "$@"
  exit $?
fi

[ -f "$SRC/Nas.Web/Nas.Web" ] || die "Nas.Web/ not found in $SRC"
command -v apt-get >/dev/null 2>&1 || die "this installer needs a Debian or Ubuntu system (apt-get not found)"
ARCH=$(dpkg --print-architecture)
# Byte 18 of an ELF header is the processor the program was built for.
case "$ARCH" in
  amd64) ELF_MACHINE=3e ;;
  arm64) ELF_MACHINE=b7 ;;
  *) die "only x86-64 (amd64) is supported, and ARM64 from the sources; this machine is $ARCH" ;;
esac
# Checked before anything changes: a package built for another processor would leave UrsaNAS unable to start.
for p in "$SRC/Nas.Agent/Nas.Agent" "$SRC/Nas.Web/Nas.Web"; do
  [ "$(od -An -tx1 -j18 -N1 "$p" | tr -d ' ')" = "$ELF_MACHINE" ] || die "this package was not built for this machine ($ARCH): $p"
done
if [ "$ARCH" = arm64 ]; then
  warn "ARM64 is not officially supported. ZFS, virtual machine and LXC support are not installed, and UrsaNAS cannot update itself."
  WITH_ZFS=0
fi
MEM_MB=$(awk '/^MemTotal:/ {print int($2 / 1024)}' /proc/meminfo 2>/dev/null || echo 0)
if [ "${MEM_MB:-0}" -lt 1800 ]; then
  warn "this machine has only ${MEM_MB} MB of memory (2 GB minimum, 4 GB recommended): the installation may be killed by the system. On Hyper-V, switch off Dynamic Memory."
fi
OS_ID=unknown; OS_NAME=
if [ -r /etc/os-release ]; then OS_ID=$(. /etc/os-release; echo "${ID:-unknown}"); OS_NAME=$(. /etc/os-release; echo "${PRETTY_NAME:-}"); fi
case "$OS_ID" in
  debian|ubuntu) ;;
  *) warn "untested distribution ($OS_NAME); continuing as if it were Debian" ;;
esac
export DEBIAN_FRONTEND=noninteractive

# ---------------------------------------------------------------- packages
APT_UPDATED=0
apt_update() { [ "$APT_UPDATED" -eq 1 ] || { say "Updating package lists"; apt-get update -qq || warn "apt-get update failed"; APT_UPDATED=1; }; }
installed() { dpkg -s "$1" >/dev/null 2>&1; }

# Installs the packages that are missing; returns non-zero if one of them could not be installed.
apt_install() {
  missing=
  for p in "$@"; do installed "$p" || missing="$missing $p"; done
  [ -n "$missing" ] || return 0
  apt_update
  say "Installing:$missing"
  # shellcheck disable=SC2086
  apt-get install -y -qq $missing && return 0
  rc=0
  for p in $missing; do apt-get install -y -qq "$p" || { warn "could not install $p"; rc=1; }; done
  return $rc
}

# Packages whose service must stay stopped until it is switched on from the Services page.
need_off() { installed "$1" || echo "$2"; }
OFF_UNITS="$(need_off nfs-kernel-server nfs-server) $(need_off vsftpd vsftpd)"

say "Installing required packages"
# samba, smbclient: file sharing and ACLs (smbcacls, pdbedit)      acl: getfacl/setfacl
# smartmontools: disk health                                         xfsprogs: grow an XFS system disk
# btrfs-progs, exfatprogs: format disks                              cifs-utils, nfs-common: remote storage (SMB, NFS)
# nfs-kernel-server, vsftpd: NFS and FTP sharing                     fuse3, curl: cloud storage (rclone)
apt_install ca-certificates curl openssl acl samba smbclient smartmontools xfsprogs btrfs-progs exfatprogs \
  cifs-utils nfs-common nfs-kernel-server vsftpd fuse3 || warn "some packages are missing: the matching features will be unavailable"
for u in $OFF_UNITS; do systemctl disable --now "$u" >/dev/null 2>&1 || true; done

# wsdd2 announces the NAS to the Windows computers (WS-Discovery): without it, it is missing from their Network window.
# It follows file sharing: running when smbd is switched on, stopped when it is off.
if apt_install wsdd2; then
  if [ "$OS_ID" = ubuntu ]; then
    # On Ubuntu its LLMNR replies carry only the link-local IPv6 address (none for the Open vSwitch bridge), and Windows
    # then fails to reach the NAS by name: keep WS-Discovery only, names go through the DNS of the router.
    mkdir -p /etc/systemd/system/wsdd2.service.d
    printf '[Service]\nExecStart=\nExecStart=/usr/sbin/wsdd2 -w\n' > /etc/systemd/system/wsdd2.service.d/ursanas-wsd-only.conf
    systemctl daemon-reload
    systemctl try-restart wsdd2 >/dev/null 2>&1 || true
  fi
  if systemctl is-enabled --quiet smbd 2>/dev/null; then systemctl enable --now wsdd2 >/dev/null 2>&1 || warn "wsdd2 could not be started"
  else systemctl disable --now wsdd2 >/dev/null 2>&1 || true; fi
else
  warn "wsdd2 is missing: the NAS will not appear in the Network window of Windows (its shares can still be opened by name or address)"
fi

# ---------------------------------------------------------------- ZFS (pools and datasets)
if [ "$WITH_ZFS" -eq 1 ] && ! command -v zpool >/dev/null 2>&1; then
  say "Installing ZFS (this can take several minutes)"
  if [ "$OS_ID" = debian ]; then
    # ZFS lives in the "contrib" component of Debian.
    if [ -f /etc/apt/sources.list.d/debian.sources ]; then
      grep -qE '^Components:.*\bcontrib\b' /etc/apt/sources.list.d/debian.sources \
        || { sed -i '/^Components:/ s/$/ contrib/' /etc/apt/sources.list.d/debian.sources; APT_UPDATED=0; }
    elif [ -f /etc/apt/sources.list ]; then
      grep -qE '^deb .*\bcontrib\b' /etc/apt/sources.list \
        || { sed -E -i '/^deb /{/ contrib/! s/ main/ main contrib/}' /etc/apt/sources.list; APT_UPDATED=0; }
    fi
    apt_install "linux-headers-$ARCH" zfs-dkms zfsutils-linux || warn "ZFS could not be installed: pools and datasets will be unavailable"
  else
    apt_install zfsutils-linux || warn "ZFS could not be installed: pools and datasets will be unavailable"
  fi
  modprobe zfs >/dev/null 2>&1 || warn "the ZFS module is not loaded yet; reboot the machine once the installation is over"
fi

# ---------------------------------------------------------------- Docker and virtual machines
say "Installing Docker"
apt_install docker.io || warn "Docker could not be installed"
command -v docker >/dev/null 2>&1 && { docker compose version >/dev/null 2>&1 || apt_install docker-compose-v2 || apt_install docker-compose || warn "Docker Compose could not be installed (stacks will be unavailable)"; }

if [ "$ARCH" = amd64 ]; then
  say "Installing virtual machine support (KVM / libvirt)"
  apt_install qemu-system-x86 libvirt-daemon-system libvirt-clients virtinst ovmf swtpm || warn "libvirt could not be installed"
  [ -e /dev/kvm ] || warn "/dev/kvm is missing: enable virtualization in the BIOS (or nested virtualization if this machine is itself a VM)"
fi

# ---------------------------------------------------------------- LXC containers
if [ "$ARCH" = amd64 ]; then
  say "Installing LXC containers"
  # lxc-templates, wget, gnupg: images are downloaded and their signature checked      lxcfs: containers see their own limits
  # dnsmasq-base: DHCP and DNS of the private network (lxcbr0)                         uidmap: unprivileged containers
  # zstd, libcap2-bin (getcap): export and restore of containers
  if apt_install lxc lxc-templates dnsmasq-base lxcfs uidmap gnupg wget zstd libcap2-bin; then
    # The private network is not switched on by every distribution.
    if grep -q "^USE_LXC_BRIDGE=" /etc/default/lxc-net 2>/dev/null; then
      sed -i "s/^USE_LXC_BRIDGE=.*/USE_LXC_BRIDGE=\"true\"/" /etc/default/lxc-net
    else
      echo "USE_LXC_BRIDGE=\"true\"" >> /etc/default/lxc-net
    fi
    systemctl enable lxc-net >/dev/null 2>&1 || true
    # Restarted only when the network is missing: running containers are plugged into it.
    [ -e /sys/class/net/lxcbr0 ] || systemctl restart lxc-net || warn "the private LXC network (lxcbr0) could not be started"
    systemctl enable --now lxcfs >/dev/null 2>&1 || warn "lxcfs could not be started"
    # The lxc@ unit of the LXC package also runs its stop command when the container has already stopped: lxc-stop then
    # fails and leaves the unit "failed" after a normal shutdown. Its exit code is ignored; a failed start still shows.
    # The name differs from the per-container drop-in of UrsaNAS (ursanas.conf), which would otherwise replace this one.
    D=/etc/systemd/system/lxc@.service.d
    mkdir -p "$D"
    printf '# Written by UrsaNAS.\n[Service]\nExecStop=\nExecStop=-/usr/bin/lxc-stop -n %%i\n' > "$D/ursanas-stop.conf"
    chmod 755 "$D"; chmod 644 "$D/ursanas-stop.conf" # applied by the daemon-reload further down
    # User IDs of unprivileged containers (same range as the agent): reserved now, so that no new account is given a part of it.
    for f in /etc/subuid /etc/subgid; do
      touch "$f"
      grep -qx "root:1000000:65536" "$f" && continue
      if awk -F: "\$2 < 1065536 && \$2 + \$3 > 1000000 { used = 1 } END { exit !used }" "$f"; then
        warn "$f: the user ID range of unprivileged containers (1000000-1065535) is already used; only privileged containers will work"
      else
        [ -z "$(tail -c 1 "$f")" ] || echo >> "$f"
        echo "root:1000000:65536" >> "$f"
      fi
    done
  else
    warn "LXC could not be installed (containers will be unavailable)"
  fi
fi

# ---------------------------------------------------------------- rclone (OneDrive, Dropbox)
# The rclone shipped by Ubuntu (1.60) cannot renew the tokens of our connections: install the official release, checksum verified.
RCLONE_VERSION=v1.76.0
RCLONE_SHA=9db7ee9b725bce7cdd195b9183449a4c6fb93cad3e6578e70b87c0bc7f6062e9
# The line above is for amd64; one checksum per processor, from the SHA256SUMS of the release.
[ "$ARCH" != arm64 ] || RCLONE_SHA=c486d404ecbc4bb3d54052a0efaf9e652cf0d2c645e4523f7a2aefa112fe029c
if [ "$(rclone version 2>/dev/null | head -1)" != "rclone $RCLONE_VERSION" ]; then
  say "Installing rclone $RCLONE_VERSION"
  T=$(mktemp -d); F="$T/rclone.deb"
  if curl -fsSL -m 300 -o "$F" "https://downloads.rclone.org/$RCLONE_VERSION/rclone-$RCLONE_VERSION-linux-$ARCH.deb" \
     && echo "$RCLONE_SHA  $F" | sha256sum -c - >/dev/null 2>&1 \
     && apt-get install -y -qq "$F" >/dev/null; then
    systemctl try-restart 'ursanas-rclone-*.service' >/dev/null 2>&1 || true # running mounts pick up the new program
  else
    warn "rclone $RCLONE_VERSION could not be installed (network?): OneDrive and Dropbox will be unavailable"
  fi
  rm -rf "$T"
fi

# ---------------------------------------------------------------- UrsaNAS
say "Installing UrsaNAS"
getent group ursanas >/dev/null || groupadd --system ursanas
# Group of the NAS accounts and shares: it must exist even before the first user is created (shares are owned by it).
getent group nasusers >/dev/null || groupadd --system nasusers
getent passwd ursanas >/dev/null || \
  useradd --system --gid ursanas --home-dir /var/lib/ursanas --shell /usr/sbin/nologin ursanas

mkdir -p /etc/exports.d
# FTP signs in with the NAS accounts, without the shell checks of vsftpd's default PAM configuration.
printf 'auth    required pam_unix.so\naccount required pam_unix.so\n' > /etc/pam.d/ursanas-ftp

mkdir -p /opt/ursanas/agent /opt/ursanas/web
rm -rf /opt/ursanas/web/*

systemctl stop ursanas-web ursanas-agent 2>/dev/null || true
cp -rf "$SRC"/Nas.Agent/. /opt/ursanas/agent/
cp -rf "$SRC"/Nas.Web/. /opt/ursanas/web/
# L'archive de la release peut avoir été créée avec un umask qui retire la lecture pour "other" :
# ursanas-web tourne sous l'utilisateur dédié "ursanas", il doit pouvoir lire chaque fichier (dont libhostfxr.so).
chmod -R a+rX /opt/ursanas/agent /opt/ursanas/web
chmod 755 /opt/ursanas/agent/Nas.Agent /opt/ursanas/web/Nas.Web
[ ! -f "$SRC/VERSION" ] || { cp -f "$SRC/VERSION" /opt/ursanas/VERSION; chmod 644 /opt/ursanas/VERSION; }  # the interface reads it too
[ ! -f "$SRC/update-apply.sh" ] || { cp -f "$SRC/update-apply.sh" /opt/ursanas/update-apply.sh; chmod 755 /opt/ursanas/update-apply.sh; }
cp -f "$SRC"/ursanas-agent.service "$SRC"/ursanas-web.service /etc/systemd/system/

systemctl daemon-reload
systemctl enable ursanas-agent ursanas-web >/dev/null 2>&1
systemctl restart ursanas-agent ursanas-web

# ---------------------------------------------------------------- check
say "Checking"
i=0
while [ "$i" -lt 30 ]; do
  curl -fsS -m 2 -o /dev/null http://127.0.0.1:8080/ 2>/dev/null && break
  i=$((i + 1)); sleep 1
done
if systemctl is-active --quiet ursanas-agent && systemctl is-active --quiet ursanas-web && [ "$i" -lt 30 ]; then
  IP=$(hostname -I 2>/dev/null | awk '{print $1}')
  VER=; [ ! -f /opt/ursanas/VERSION ] || VER=" $(cat /opt/ursanas/VERSION)"
  printf '\nUrsaNAS%s is running.\nOpen  http://%s:8080  in a browser and create the first administrator.\n' "$VER" "${IP:-<this-machine>}"
  printf 'API for the mobile app: http://%s:32080 (local network or VPN only).\n' "${IP:-<this-machine>}"
else
  echo "UrsaNAS did not start. Look at:  journalctl -u ursanas-agent -u ursanas-web -n 50" >&2
  exit 1
fi
