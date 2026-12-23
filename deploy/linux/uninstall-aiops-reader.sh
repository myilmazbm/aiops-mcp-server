#!/bin/bash
#
# Removes everything install-aiops-reader.sh created. Run as root on the target. No parameters.
# Exit codes: 0 done (also when nothing was installed), 1 failed.

PATH=/usr/sbin:/usr/bin:/sbin:/bin
LC_ALL=C
export PATH LC_ALL
set -u -o pipefail

readonly account=aiops-reader
readonly home=/etc/aiops-reader
# The file itself: renaming over a symbolic link would replace the link. SUSE 16 keeps the file
# of the package below /usr/etc, and sshd reads that one while there is none in /etc/ssh.
config=$(readlink -f /etc/ssh/sshd_config)
[[ -e $config || ! -e /usr/etc/ssh/sshd_config ]] || config=/usr/etc/ssh/sshd_config
readonly config
# Where the copies of it go. Nothing is written below /usr, which can be read-only.
beside=$config
[[ $config != /usr/etc/* ]] || beside=/etc/ssh/sshd_config
readonly beside
readonly dropin=/etc/ssh/sshd_config.d/00-aiops-reader.conf
readonly begin='# BEGIN aiops-reader, managed by install-aiops-reader.sh'
readonly end='# END aiops-reader'

die() { echo "ERROR: $1" >&2; exit 1; }

(( EUID == 0 )) || die 'run this script as root'

# The ways to sign in go first: without the forced command they would lead to a shell.
rm -f "$home/.k5login" /etc/ssh/aiops-reader.authorized_keys || die 'cannot remove the sign-in files'

begins=$(grep -cxF -- "$begin" "$config")
[[ $begins == $(grep -cxF -- "$end" "$config") && $begins -le 1 ]] ||
  die "the aiops-reader block in $config is damaged; remove it by hand"

if [[ $begins == 1 || -f $dropin ]]; then
  # In the directory of sshd_config, because then the file changes, and changes back, by a
  # rename. Written in place it would be left empty on a full disk, and sshd accepts an empty
  # file. Copies keep owner, mode and SELinux label.
  backup=$(mktemp -d "$beside.aiops-reader.XXXXXX") || die 'mktemp failed'
  if ! { cp -a "$config" "$backup/config" && cp -a "$config" "$backup/new" &&
      awk -v b="$begin" -v e="$end" '$0 == b { skip = 1 } !skip { print } $0 == e { skip = 0 }' \
        "$backup/config" >"$backup/new"; }; then
    rm -rf "$backup"
    die "cannot prepare the new $config; it was not changed"
  fi
  [[ -d /etc/apt && ! -d /run/sshd ]] && install -d -m 0755 /run/sshd
  if ! { { [[ ! -f $dropin ]] || mv -f "$dropin" "$backup/dropin"; } &&
      { cmp -s "$backup/new" "$config" || mv -f "$backup/new" "$config"; } && sshd -t; }; then
    { cmp -s "$backup/config" "$config" || mv -f "$backup/config" "$config"; } &&
      { [[ ! -f $backup/dropin ]] || mv -f "$backup/dropin" "$dropin"; } ||
      die "the block could not be removed, and the previous sshd configuration could not be put back; it is in $backup"
    rm -rf "$backup"
    die 'the block could not be removed, or sshd rejects the configuration without it; the previous one was put back'
  fi
  rm -rf "$backup"
  for unit in sshd ssh; do
    if systemctl is-active --quiet "$unit.service" 2>/dev/null; then
      systemctl reload "$unit.service" || die "$unit.service did not reload"
      break
    fi
  done
fi

if getent passwd "$account" >/dev/null; then
  # Nobody can sign in any more, but systemd keeps a user manager for some seconds after the
  # last request, and userdel refuses (exit code 8) while the account has a process.
  loginctl terminate-user "$account" >/dev/null 2>&1
  for (( attempt = 1; ; attempt++ )); do
    problem=$(userdel "$account" 2>&1); code=$?
    (( code != 0 )) || break
    (( code == 8 && attempt < 20 )) || die "userdel failed: $problem"
    sleep 1
  done
fi
getent group "$account" >/dev/null && groupdel "$account"
rm -rf /opt/aiops-reader "$home"
echo "$account was removed."
