#!/bin/sh
# Install or update Docent for use over SSH, on a server that also runs other things.
# Safe to run again. Holds no secrets. Needs root.
#
#   sudo ./install.sh --binary /path/to/docent --dry-run    # changes nothing
#   sudo ./install.sh --binary /path/to/docent [--install-packages]
#
# It never edits /etc/ssh/sshd_config, never restarts a service and never upgrades the system.
# Then add an access level and people with docent-admin. See GUIDE.md.
set -eu
PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin
export PATH
umask 022

die() { echo "install: $*" >&2; exit 1; }

here=$(CDPATH='' cd -- "$(dirname -- "$0")" && pwd)
binary=
packages=no
dry=no
while [ $# -gt 0 ]; do
  case $1 in
    --binary) [ $# -ge 2 ] || die "--binary needs a path"; binary=$2; shift 2 ;;
    --install-packages) packages=yes; shift ;;
    --dry-run) dry=yes; shift ;;
    *) die "unknown argument '$1'" ;;
  esac
done

[ "$(id -u)" = 0 ] || die "run as root (sudo)"
[ -z "$binary" ] || [ -f "$binary" ] || die "no such file: $binary"
[ -n "$binary" ] || [ -x /usr/local/lib/docent/docent ] || die "first install needs --binary /path/to/docent"

# --- checks that change nothing ------------------------------------------------
command -v sshd >/dev/null 2>&1 || die "no SSH server here. Install and secure openssh-server yourself first."
main=/etc/ssh/sshd_config
grep -Eiq '^[[:space:]]*Include[[:space:]]+(/etc/ssh/)?sshd_config\.d/\*\.conf' $main 2>/dev/null ||
  die "$main does not include sshd_config.d (RHEL 8 and older). Docent will not edit it; use a newer server or a VM."
for tool in useradd usermod groupadd runuser flock ssh-keygen; do
  command -v $tool >/dev/null 2>&1 || die "'$tool' is missing"
done

has_lib() { ldconfig -p 2>/dev/null | grep -q "$1"; }
if command -v apt-get >/dev/null 2>&1; then
  family=apt
  icu=$(apt-cache --names-only search '^libicu[0-9]+$' 2>/dev/null | awk '{print $1}' | sort -V | tail -1)
  p_icu=${icu:-libicu-dev} p_cxx=libstdc++6 p_ssl=libssl3
elif command -v dnf >/dev/null 2>&1; then
  family=dnf p_icu=libicu p_cxx=libstdc++ p_ssl=openssl-libs
else
  family=other p_icu=libicu p_cxx=libstdc++ p_ssl=openssl
fi
missing=
command -v sudo >/dev/null 2>&1 && command -v visudo >/dev/null 2>&1 || missing="$missing sudo"
has_lib libicuuc || missing="$missing $p_icu"
has_lib 'libstdc++\.so\.6' || missing="$missing $p_cxx"
has_lib 'libssl\.so' || missing="$missing $p_ssl"
[ -d /etc/ssl/certs ] || [ -d /etc/pki/tls/certs ] || missing="$missing ca-certificates"

if [ -n "$missing" ]; then
  echo "install: missing packages:$missing"
  if [ $dry = no ]; then
    [ $packages = yes ] || die "install them, or run again with --install-packages"
    # The package manager lists what it will change and asks before doing it.
    case $family in
      apt)
        apt-get update
        # shellcheck disable=SC2086
        apt-get install --no-install-recommends --no-upgrade $missing ;;
      dnf)
        # shellcheck disable=SC2086
        dnf install --setopt=install_weak_deps=False $missing ;;
      *) die "only apt and dnf are covered" ;;
    esac
  fi
else
  echo "install: no packages needed."
fi

# sshd's settings as they apply to people who are not Docent users.
others() {
  for u in root "${SUDO_USER:-root}" docent-nobody-probe; do
    sshd -T -C "user=$u,host=localhost,addr=127.0.0.1" || return 1
  done
}
if [ -d /run/sshd ] || [ $dry = no ]; then
  [ -d /run/sshd ] || install -d -m 0755 /run/sshd
  sshd -t || die "the current sshd configuration already fails 'sshd -t'. Nothing was changed; fix that first."
fi
target=/etc/ssh/sshd_config.d/00-docent.conf

if [ $dry = yes ]; then
  if [ -d /run/sshd ]; then
    trial=$(mktemp)
    cat $main "$here/sshd-docent.conf" >"$trial"
    if sshd -t -f "$trial"; then echo "install: the sshd drop-in passes 'sshd -t'."; else echo "install: the sshd drop-in FAILS 'sshd -t'."; fi
    rm -f "$trial"
  fi
  cat <<END
Dry run: nothing was changed. A real run would:
  - create group docent-ssh
  - create /usr/local/lib/docent, /usr/local/libexec/docent, /etc/docent, /var/lib/docent
  - install docent, two launch scripts, uninstall.sh and /usr/local/sbin/docent-admin
  - write $target (applies only to group docent-ssh), test it, and RELOAD sshd
END
  exit 0
fi

# --- changes ----------------------------------------------------------------
getent group docent-ssh >/dev/null || groupadd -r docent-ssh
install -d -o root -g root -m 0755 /usr/local/lib/docent /usr/local/libexec/docent \
  /etc/docent /etc/docent/levels /etc/docent/users /etc/docent/keys /var/lib/docent
if [ -n "$binary" ]; then
  # Copy then rename, so sessions already running keep the old file.
  install -o root -g root -m 0755 "$binary" /usr/local/lib/docent/docent.new
  unpack=$(mktemp -d)
  if ! DOTNET_BUNDLE_EXTRACT_BASE_DIR="$unpack" /usr/local/lib/docent/docent.new help >/dev/null; then
    rm -rf "$unpack" /usr/local/lib/docent/docent.new
    die "that docent binary does not run here (wrong architecture or a missing library)"
  fi
  rm -rf "$unpack"
  mv -f /usr/local/lib/docent/docent.new /usr/local/lib/docent/docent
fi
install -o root -g root -m 0755 "$here/libexec/entry" "$here/libexec/run" /usr/local/libexec/docent/
install -o root -g root -m 0755 "$here/docent-admin" /usr/local/sbin/docent-admin
install -o root -g root -m 0755 "$here/uninstall.sh" /usr/local/lib/docent/uninstall.sh
install -o root -g root -m 0644 "$here/THIRD-PARTY-NOTICES.txt" /usr/local/lib/docent/THIRD-PARTY-NOTICES.txt
# Per-person resource limits. Yours to edit; an update keeps your copy.
[ -f /etc/docent/limits.conf ] || install -m 0644 "$here/limits.conf" /etc/docent/limits.conf

if [ -f $target ] && cmp -s "$here/sshd-docent.conf" $target; then
  echo "install: sshd drop-in unchanged; sshd not touched."
else
  before=$(mktemp); after=$(mktemp); old=$(mktemp)
  others >"$before" || die "could not read the sshd settings"
  if [ -f $target ]; then cp -p $target "$old"; had=yes; else had=no; fi
  restore() { if [ $had = yes ]; then cp -p "$old" $target; else rm -f $target; fi; rm -f "$before" "$after" "$old"; }
  install -o root -g root -m 0600 "$here/sshd-docent.conf" $target
  if ! sshd -t; then restore; die "sshd rejected the drop-in; it was removed and sshd was not reloaded"; fi
  if ! others >"$after" || ! cmp -s "$before" "$after"; then
    restore; die "the drop-in would change settings for non-Docent users; it was removed and sshd was not reloaded"
  fi
  rm -f "$before" "$after" "$old"
  echo "install: checked: sshd settings for other users are unchanged."

  # Reload only: open sessions stay, and a restart is never attempted.
  reloaded=no
  if [ -d /run/systemd/system ]; then
    for unit in ssh sshd; do
      if systemctl is-active --quiet $unit.service; then
        systemctl reload $unit.service || die "reload of $unit failed; check 'systemctl status $unit'"
        reloaded=yes
        echo "install: reloaded $unit."
        break
      fi
    done
  fi
  [ $reloaded = yes ] ||
    echo "install: no running sshd service found to reload. Socket-activated sshd reads the file at the next connection; otherwise reload it yourself."
fi

echo "install: done. Next: docent-admin add-level <level> --database <name>"
