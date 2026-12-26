#!/bin/sh
# Remove Docent. Needs root. Packages are left installed.
#
#   sudo /usr/local/lib/docent/uninstall.sh [--dry-run] [--purge]
#
# Without --purge the access levels (with their connection strings) and the audit logs stay.
set -eu
PATH=/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin
export PATH

die() { echo "uninstall: $*" >&2; exit 1; }
dry=no
purge=no
for a in "$@"; do
  case $a in
    --dry-run) dry=yes ;;
    --purge) purge=yes ;;
    *) die "unknown argument '$a'" ;;
  esac
done
[ "$(id -u)" = 0 ] || die "run as root (sudo)"

run() {
  if [ $dry = yes ]; then echo "would run: $*"; else "$@"; fi
}

# People first. The sshd rules that restrict them must outlive their accounts.
for d in /etc/docent/users/*; do
  [ -d "$d" ] || continue
  run /usr/local/sbin/docent-admin remove-user "${d##*/}"
done
left=$(getent group docent-ssh | cut -d: -f4)
if [ $dry = no ] && [ -n "$left" ]; then
  die "accounts still in docent-ssh: $left. Remove them first; the sshd drop-in was kept."
fi

target=/etc/ssh/sshd_config.d/00-docent.conf
if [ -f $target ]; then
  run rm -f $target
  if [ $dry = no ]; then
    sshd -t || die "sshd -t fails for another reason; sshd was not reloaded"
    for unit in ssh sshd; do
      if [ -d /run/systemd/system ] && systemctl is-active --quiet $unit.service; then
        systemctl reload $unit.service
        echo "uninstall: reloaded $unit."
        break
      fi
    done
  fi
fi

run rm -f /usr/local/sbin/docent-admin
run rm -rf /usr/local/libexec/docent /usr/local/lib/docent
if getent group docent-ssh >/dev/null; then run groupdel docent-ssh; fi

if [ $dry = yes ]; then
  [ $purge = yes ] && for g in $(getent group | awk -F: '/^docent-l-/{print $1}'); do run groupdel "$g"; done
  [ $purge = yes ] && run rm -rf /etc/docent /var/lib/docent
  echo "uninstall: dry run, nothing was changed."
elif [ $purge = yes ]; then
  for g in $(getent group | awk -F: '/^docent-l-/{print $1}'); do run groupdel "$g"; done
  run rm -rf /etc/docent /var/lib/docent
  echo "uninstall: configuration and audit logs deleted. Drop the database logins (docent_<level>) on your database server."
else
  echo "uninstall: kept /etc/docent (holds connection strings) and /var/lib/docent (audit logs). --purge deletes them."
fi
