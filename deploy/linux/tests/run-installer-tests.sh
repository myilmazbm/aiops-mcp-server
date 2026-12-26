#!/bin/bash
#
# Installs the role on THIS machine, signs in through the real sshd on 127.0.0.1 and removes
# everything again. For a disposable machine only (a CI runner): it changes accounts and the
# sshd configuration. Needs root, systemd, an OpenSSH server, a loop device and mkfs.ext4.
#
#   sudo AIOPS_DISPOSABLE_MACHINE=yes deploy/linux/tests/run-installer-tests.sh
#
# AIOPS_TEST_DISK names a file with a filesystem to mount, for a machine without mkfs.ext4.
# run-in-container.sh runs this script in a container of another distribution.

set -u -o pipefail
[[ ${AIOPS_DISPOSABLE_MACHINE-} == yes && $EUID == 0 ]] || { echo 'refused: read the header of this script' >&2; exit 2; }
here=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
work=$(mktemp -d)
trap 'umount "$work/disk" 2>/dev/null; systemctl reset-failed aiops-probe.service 2>/dev/null; rm -rf "$work"' EXIT
failed=0
answer=''
check() { # check NAME COMMAND...
  local output line
  if output=$("${@:2}" 2>&1); then
    echo "ok    $1${output:+$'\n'$output}"
  else
    failed=1
    echo "FAIL  $1"
    while IFS= read -r line; do printf '     %s\n' "$line"; done \
      <<<"$(printf 'command: %.500s\noutput: %.1000s\nlast answer: %.1000s' "${*:2}" "$output" "$answer")"
  fi
}

start_sshd() { systemctl start ssh 2>/dev/null || systemctl start sshd || { sshd_journal; return 1; }; }
# The page of the run shows failed checks but no log, and sshd gives its reasons only there.
sshd_journal() { journalctl --no-pager --output=cat --lines=15 _COMM=sshd + _COMM=sshd-session; }
check 'sshd runs' start_sshd
(( ! failed )) || exit 1
config=/etc/ssh/sshd_config
[[ -e $config ]] || config=/usr/etc/ssh/sshd_config # SUSE 16
cp "$config" "$work/original"
directory_mode() { stat -c '%U:%G %a' /etc/ssh/sshd_config.d 2>&1; }
mode=$(directory_mode)
ssh-keygen -q -t ed25519 -N '' -f "$work/key"
ssh-keyscan -t ed25519 127.0.0.1 >"$work/known_hosts" 2>/dev/null
client=(ssh -F none -o BatchMode=yes -o IdentitiesOnly=yes -o IdentityFile="$work/key" -o ConnectTimeout=5
  -o UserKnownHostsFile="$work/known_hosts" -o LogLevel=ERROR)
ask() { "${client[@]}" "${@:2}" -- aiops-reader@127.0.0.1 "$1" </dev/null 2>&1; }
# The sections of the last answer that report a problem, and those without a row.
problems() { awk '/^#/ { name = $0 } /^!/ { print name, $0 }' <<<"$answer"; }
empty_sections() { awk '/^[#.]/ { if (name != "" && !rows) print name; name = $0; rows = 0 } /^ / { rows++ }' <<<"$answer"; }

check 'install' bash "$here/install-aiops-reader.sh" --public-key-file "$work/key.pub" --from 127.0.0.1
check 'install again' bash "$here/install-aiops-reader.sh" --public-key-file "$work/key.pub" --from 127.0.0.1

answer=$(ask "v1 inventory sections=b3M")
[[ $answer == 'aiops-reader 1'* ]] || answer+=$'\n'$(sshd_journal)
check 'the role answers' test "${answer%%$'\n'*}" = 'aiops-reader 1'
answer=$(ask 'v1 metrics')
check 'metrics are complete' test "${answer##*$'\n'}" = .
check 'metrics have no problem' test -z "$(problems)"
# os,services,software,ports,disks,network,timers
answer=$(ask 'v1 inventory sections=b3Msc2VydmljZXMsc29mdHdhcmUscG9ydHMsZGlza3MsbmV0d29yayx0aW1lcnM')
check 'the inventory is complete' test "${answer##*$'\n'}" = .
check 'the inventory has no problem' test -z "$(problems)"
check 'no section of the inventory is empty' test -z "$(empty_sections)"
answer=$(ask 'v1 logs since=MQ until=OTk5OTk5OTk5OQ max=MQ')
check 'the journal is readable' test "$(grep -c '^ {' <<<"$answer")" = 1
check 'the journal has no problem' test -z "$(problems)"
# "kernel-panic-probe", twice: the second search must not find the audit entry of the first.
ask 'v1 logs since=MQ until=OTk5OTk5OTk5OQ max=OQ text=a2VybmVsLXBhbmljLXByb2Jl' >/dev/null
sleep 1
check 'requests are audited' test "$(journalctl -t aiops-reader --no-pager -o cat | grep -c 'client=127.0.0.1 logs .*kernel-panic-probe')" -gt 0
answer=$(ask 'v1 logs since=MQ until=OTk5OTk5OTk5OQ max=OQ text=a2VybmVsLXBhbmljLXByb2Jl')
check 'a search does not find itself' test "$(grep -c '^ {' <<<"$answer")" = 0

# systemd-run makes the command line the description of the unit.
systemd-run --quiet --unit=aiops-probe -- /bin/false --password=S3cret-probe
sleep 1
answer=$(ask 'v1 metrics'; ask 'v1 inventory sections=c2VydmljZXM')
check 'a failed transient unit is listed' test "$(grep -c '^ aiops-probe.service loaded failed failed$' <<<"$answer")" = 2
check 'its command line is not' test "${answer#*S3cret}" = "$answer"
check 'other units keep their description' test "$(grep -c '^ systemd-journald.service .* [A-Z]' <<<"$answer")" = 1

# $work belongs to root alone, so the account cannot reach this filesystem.
mkdir "$work/disk"
disk=${AIOPS_TEST_DISK-}
if [[ -z $disk ]]; then
  disk=$work/image
  truncate -s 16M "$disk" && mkfs.ext4 -q "$disk"
fi
check 'a filesystem is mounted' mount -o loop "$disk" "$work/disk"
answer=$(ask 'v1 metrics')
check 'a filesystem out of reach is reported' test "$(grep -c "^!df: .*$work/disk" <<<"$answer")" = 1

answer=$(ask 'id'); code=$?
check 'a command is rejected' test "$code" = 64
check 'a command does not run' test "${answer#*uid=}" = "$answer"
answer=$(ask ''); code=$?
check 'a session without a command is rejected' test "$code" = 64
check 'and by the role' test "${answer#*rejected}" != "$answer"
# The client insists on a terminal and gives up when it is refused, before the role can answer.
answer=$(ask '' -tt)
check 'no terminal' test "$(grep -c 'PTY allocation request failed' <<<"$answer")" = 1
check 'no port forwarding' test "$("${client[@]}" -W 127.0.0.1:22 aiops-reader@127.0.0.1 </dev/null 2>/dev/null | head -c 4)" = ''
# sshd starts the role here too, but drops its stderr when the client asked for a subsystem.
ask sftp -s >/dev/null; code=$?
check 'no sftp' test "$code" = 64
answer=$(sftp "${client[@]:1}" -b - aiops-reader@127.0.0.1 2>&1 <<<"get /etc/os-release $work/copied"); code=$?
check 'the sftp client fails' test "$code" = 255
check 'and gets no file' test ! -e "$work/copied"
bash "$here/install-aiops-reader.sh" --public-key-file "$work/key.pub" --from 127.0.0.1/8 >/dev/null 2>&1
check 'a network with bits set after its prefix is refused' test "$?" = 2
check 'install for a network' bash "$here/install-aiops-reader.sh" --public-key-file "$work/key.pub" --from 127.0.0.0/8
answer=$(ask "v1 inventory sections=b3M")
check 'the key is accepted from this network' test "${answer%%$'\n'*}" = 'aiops-reader 1'
bash "$here/install-aiops-reader.sh" --public-key-file "$work/key.pub" --from 192.0.2.10 >/dev/null
check 'the key is bound to its address' test "$(ask 'v1 metrics' | grep -c 'Permission denied')" = 1

cp "$config" "$work/installed"
printf 'Match Address 192.0.2.99\n    ForceCommand none\n' >>"$config"
bash "$here/install-aiops-reader.sh" --public-key-file "$work/key.pub" >/dev/null 2>&1
check 'an address-dependent block requires --from' test "$?" = 1
check 'and changes nothing' test "$(tail -n 1 "$config")" = '    ForceCommand none'
cat "$work/installed" >"$config"

check 'uninstall' bash "$here/uninstall-aiops-reader.sh"
check 'sshd_config is as before' cmp "$config" "$work/original"
check 'the directory of drop-in files is as before' test "$(directory_mode)" = "$mode"
check 'nothing is left' test -z "$(ls -d /opt/aiops-reader /etc/aiops-reader /etc/ssh/*aiops* /etc/ssh/sshd_config.d/*aiops* /usr/etc/ssh/*aiops* 2>/dev/null)"
check 'the account is gone' test -z "$(getent passwd aiops-reader)"
exit "$failed"
