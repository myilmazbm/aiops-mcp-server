#!/bin/bash
#
# Tests what the installer and the uninstaller do to the sshd configuration, above all when
# something goes wrong. No arguments, no root: copies of both scripts work on a directory tree of
# their own, with stubs for sshd and the account tools, so this also runs in Git Bash on Windows.
# run-installer-tests.sh is the counterpart with a real sshd.

set -u -o pipefail
here=$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
root=$work/root
config=$root/etc/ssh/sshd_config
vendor=$root/usr/etc/ssh/sshd_config
passed=0 failed=0
check() { # check NAME COMMAND...
  if "${@:2}"; then passed=$(( passed + 1 )); else failed=$(( failed + 1 )); printf 'FAIL %s\n' "$1"; printf '%s\n' "$output" | sed 's/^/     /'; fi
}
contains() { grep -qF -- "$1" "$2"; }
lacks() { ! contains "$@"; }

mkdir -p "$work/bin" "$work/scripts"
for script in install-aiops-reader.sh uninstall-aiops-reader.sh; do
  sed -E -e "s|^PATH=.*|PATH='$work/broken:$work/bin:/usr/sbin:/usr/bin:/sbin:/bin'|" -e "s#(^|[ '\"=(*])/(etc|opt|run)/#\1$root/\2/#g" \
    -e "s#/usr/etc/#$root/usr/etc/#g" -e 's/^\(\( EUID == 0 \)\) .*//' "$here/$script" >"$work/scripts/$script"
done
printf '#!/bin/bash\necho "aiops-reader 1"\n' >"$work/scripts/aiops-reader"
printf 'ssh-ed25519 AAAAC3NzaC1lZDI1NTE5AAAAIexample comment\n' >"$work/key.pub"

stub() { { echo '#!/bin/bash'; cat; } >"$work/bin/$1"; chmod +x "$work/bin/$1"; }
for tool in ssh-keygen useradd usermod userdel groupdel getent chown find systemctl loginctl runuser restorecon hostname sleep; do stub "$tool" </dev/null; done
stub id <<<'[[ $1 == -u ]] && echo 991 || echo aiops-reader'
stub install <<'STUB'
# Without the owner, which only root can set.
arguments=()
while (( $# )); do case $1 in -o|-g) shift ;; *) arguments+=("$1") ;; esac; shift; done
exec /usr/bin/install "${arguments[@]}"
STUB
# Enough of sshd: unknown keywords, the first matching block wins, and a network with bits set after
# its prefix (here: one that does not end in .0) covers nothing.
stub sshd <<STUB
unknown=\$(cat "$work/unknown")
cat "$root"/etc/ssh/sshd_config.d/*.conf "\${5-$config}" "$vendor" 2>/dev/null >"$work/all"
[[ -n \$unknown ]] && { [[ \$* == *"\$unknown"* ]] || grep -q "\$unknown" "$work/all"; } && exit 255
[[ \$1 == -T ]] || exit 0
address=\${3#*,addr=}
awk -v address="\${address%%,*}" '
  function covers(value,   network) {
    network = value; sub("/.*", "", network)
    return network == address && (value == network || network ~ /[.]0\$/)
  }
  \$1 == "Match" { active = \$2 == "all" || \$2 == "User" && \$3 == "aiops-reader" || \$2 == "Address" && covers(\$3); next }
  active && !(\$1 in seen) { seen[\$1] = 1; \$1 = tolower(\$1); print }' "$work/all"
STUB

# fresh [LINE...]: an sshd_config as OpenSSH before 8.2 has it, with these lines at its end.
fresh() {
  rm -rf "$root" "$work/broken"
  mkdir -p "$root/etc/ssh" "$root/opt" "$work/broken"
  : >"$work/unknown"
  printf '%s\n' 'PermitRootLogin no' 'UsePAM yes' "$@" >"$config"
  cp "$config" "$work/before"
}
install_role()   { output=$("$BASH" "$work/scripts/install-aiops-reader.sh" "$@" 2>&1); code=$?; }
uninstall_role() { output=$("$BASH" "$work/scripts/uninstall-aiops-reader.sh" 2>&1); code=$?; }
no_leftovers()   { [[ -z $(ls -d "$config".aiops-reader.* 2>/dev/null) ]]; }
key=(--public-key-file "$work/key.pub")

fresh
install_role "${key[@]}"
check 'install: exit code' test "$code" = 0
check 'install: the block is there' contains "ForceCommand $root/opt/aiops-reader/bin/aiops-reader" "$config"
check 'install: forwarding is off' contains 'DisableForwarding yes' "$config"
check 'install: the rest of sshd_config is unchanged' cmp -s "$work/before" <(head -n 2 "$config")
check 'install: nothing is left over' no_leftovers
cp "$config" "$work/installed"
install_role "${key[@]}"
check 'install again: the same configuration' cmp -s "$work/installed" "$config"
uninstall_role
check 'uninstall: exit code' test "$code" = 0
check 'uninstall: sshd_config is as before' cmp -s "$work/before" "$config"
check 'uninstall: nothing is left over' no_leftovers

# The user manager of systemd outlives the last request by some seconds.
for refusals in 2 99; do
  cp "$work/installed" "$config"
  echo "$refusals" >"$work/refusals"
  stub userdel <<STUB
left=\$(cat "$work/refusals")
(( left > 0 )) || exit 0
echo \$(( left - 1 )) >"$work/refusals"
echo 'userdel: user aiops-reader is currently used by process 1' >&2
exit 8
STUB
  uninstall_role
  check "uninstall, account in use $refusals times: exit code" test "$code" = "$(( refusals > 20 ))"
  check "uninstall, account in use $refusals times: the block is gone either way" cmp -s "$work/before" "$config"
done
cp "$work/installed" "$config"
: >"$work/refusals"
stub userdel <<<"echo >>'$work/refusals'; exit 1"
uninstall_role
check 'uninstall, userdel fails for another reason: exit code' test "$code" = 1
check 'uninstall, userdel fails for another reason: tried once' test "$(grep -c '' "$work/refusals")" = 1
stub userdel </dev/null

# A tool that fails after the shell has already emptied the file it writes to, as on a full disk.
for tool in cat cp awk mv; do
  fresh
  printf '#!/bin/bash\necho "No space left on device" >&2; exit 1\n' >"$work/broken/$tool"
  chmod +x "$work/broken/$tool"
  install_role "${key[@]}"
  check "install without a working $tool: fails" test "$code" != 0
  check "install without a working $tool: sshd_config is unchanged" cmp -s "$work/before" "$config"

  cp "$work/installed" "$config"
  uninstall_role
  check "uninstall without a working $tool: all or nothing" cmp -s "$config" "$([[ $code == 0 ]] && echo "$work/before" || echo "$work/installed")"
  check "uninstall without a working $tool: no false success" test "$code$([[ $output == *'was removed'* ]] && echo removed)" != 1removed
done

fresh
echo PermitTunnel >"$work/unknown"
install_role "${key[@]}"
check 'sshd rejects the block: fails' test "$code" = 1
check 'sshd rejects the block: the previous configuration is back' cmp -s "$work/before" "$config"
check 'sshd rejects the block: nothing is left over' no_leftovers

fresh
echo DisableForwarding >"$work/unknown"
install_role "${key[@]}"
check 'OpenSSH before 7.4: installs' test "$code" = 0
check 'OpenSSH before 7.4: without the keyword it does not know' lacks DisableForwarding "$config"
check 'OpenSSH before 7.4: forwarding is off all the same' contains 'AllowTcpForwarding no' "$config"

# A block in front of ours that hands the account a shell, but only from one address.
other=('Match Address 10.1.2.3' '    ForceCommand none')
for parameters in '' '--from 10.0.0.0/8'; do
  fresh "${other[@]}"
  # shellcheck disable=SC2086  # two words
  install_role "${key[@]}" $parameters
  check "address-dependent block, [$parameters]: refused" test "$code" = 1
  check "address-dependent block, [$parameters]: says what to do" test "${output/--from/}" != "$output"
  check "address-dependent block, [$parameters]: nothing changed" cmp -s "$work/before" "$config"
done
fresh "${other[@]}"
install_role --principal 'gMSA-AIOps$@CONTOSO.LOCAL' --from 10.1.2.3
check 'the block wins for the MCP host: fails' test "$code" = 1
check 'the block wins for the MCP host: names the setting' test "${output/is overridden/}" != "$output"
check 'the block wins for the MCP host: no Kerberos sign-in either' test ! -e "$root/etc/aiops-reader/.k5login"
fresh "${other[@]}"
install_role --principal 'gMSA-AIOps$@CONTOSO.LOCAL' --from 10.9.9.9
check 'the block is for another host: installs' test "$code" = 0
check 'the block is for another host: Kerberos sign-in' contains 'gMSA-AIOps$@CONTOSO.LOCAL' "$root/etc/aiops-reader/.k5login"

fresh 'Match LocalPort 2222' '    ForceCommand none'
install_role "${key[@]}" --from 10.9.9.9
check 'port-dependent block: installs' test "$code" = 0
check 'port-dependent block: says that it was not checked' test "${output/WARNING: sshd has Match blocks/}" != "$output"

# sshd refuses every key whose from= holds such a value, and says so only in its log.
fresh
for from in 10.1.2.3/24 10.9.9.9,10.1.2.3/24; do
  install_role "${key[@]}" --from "$from"
  check "--from $from: refused" test "$code" = 2
  check "--from $from: names the value" test "${output/10.1.2.3\/24/}" != "$output"
  check "--from $from: nothing changed" cmp -s "$work/before" "$config"
  check "--from $from: nothing is left over" no_leftovers
done
install_role "${key[@]}" --from 10.9.9.9,10.1.2.0/24
check '--from with a network: installs' test "$code" = 0
check '--from with a network: the key is bound to it' contains 'from="10.9.9.9,10.1.2.0/24"' "$root/etc/ssh/aiops-reader.authorized_keys"
check '--from with a network: nothing is left over' no_leftovers

# From OpenSSH 8.2 on the block is a file of its own, which comes first and therefore wins.
dropin=$root/etc/ssh/sshd_config.d/00-aiops-reader.conf
fresh "${other[@]}"
{ echo "Include $root/etc/ssh/sshd_config.d/*.conf"; cat "$work/before"; } >"$config"
cp "$config" "$work/before"
install_role "${key[@]}" --from 10.1.2.3
check 'drop-in: installs' test "$code" = 0
check 'drop-in: sshd_config is unchanged' cmp -s "$work/before" "$config"
check 'drop-in: the block is there' contains 'Match User aiops-reader' "$dropin"
cp "$dropin" "$work/dropin"
echo 'GSSAPIAuthentication yes' >"$work/unknown"
install_role --principal 'gMSA-AIOps$@CONTOSO.LOCAL' --from 10.1.2.3
check 'drop-in: a rejected change fails' test "$code" = 1
check 'drop-in: a rejected change leaves the earlier block' cmp -s "$work/dropin" "$dropin"
echo PermitRootLogin >"$work/unknown"
uninstall_role
check 'drop-in: a failed removal leaves the block' cmp -s "$work/dropin" "$dropin"
: >"$work/unknown"
uninstall_role
check 'drop-in: uninstall' test "$code" = 0 -a ! -e "$dropin"
check 'drop-in: nothing is left over' no_leftovers

# As Red Hat ships it.
fresh
mkdir "${dropin%/*}"
chmod 0700 "${dropin%/*}" 2>/dev/null # not everywhere on Windows
mode=$(stat -c %a "${dropin%/*}")
{ echo "Include $root/etc/ssh/sshd_config.d/*.conf"; cat "$work/before"; } >"$config"
install_role "${key[@]}"
check 'drop-in: installs into an existing directory' test "$code" = 0 -a -f "$dropin"
check 'drop-in: the directory keeps its mode' test "$(stat -c %a "${dropin%/*}")" = "$mode"

# SUSE 16 has no sshd_config in /etc/ssh until somebody puts one there.
fresh
mkdir -p "${vendor%/*}/sshd_config.d"
{ echo "Include $root/etc/ssh/sshd_config.d/*.conf"; cat "$config"; } >"$vendor"
rm "$config"
cp "$vendor" "$work/before"
# As on a system whose /usr is read-only.
for tool in mktemp cp mv; do
  printf '#!/bin/bash\n[[ ${*: -1} != "%s"/usr/* ]] || { echo "Read-only file system" >&2; exit 1; }\nexec /usr/bin/%s "$@"\n' \
    "$root" "$tool" >"$work/broken/$tool"
  chmod +x "$work/broken/$tool"
done
echo PermitTunnel >"$work/unknown"
install_role "${key[@]}"
check 'SUSE 16, sshd rejects the block: the previous configuration is back' test "$code" = 1 -a ! -e "$dropin" -a "${output/was put back/}" != "$output"
: >"$work/unknown"
install_role "${key[@]}"
check 'SUSE 16: installs' test "$code" = 0
check 'SUSE 16: the block is there' contains 'Match User aiops-reader' "$dropin"
check 'SUSE 16: the file of the package is unchanged' cmp -s "$work/before" "$vendor"
check 'SUSE 16: no file that would take its place' test ! -e "$config"
echo PermitRootLogin >"$work/unknown"
uninstall_role
check 'SUSE 16: a failed removal leaves the block' test "$code" = 1 -a -f "$dropin" -a "${output/was put back/}" != "$output"
: >"$work/unknown"
uninstall_role
check 'SUSE 16: uninstall' test "$code" = 0 -a ! -e "$dropin"
check 'SUSE 16: the file of the package is still unchanged' cmp -s "$work/before" "$vendor"
check 'SUSE 16: nothing is left over' no_leftovers
printf '%s\n' "${other[@]}" >"${vendor%/*}/sshd_config.d/50-other.conf"
install_role "${key[@]}"
check 'SUSE 16: an address-dependent block of a package is seen' test "$code" = 1
rm "${vendor%/*}/sshd_config.d/50-other.conf"
sed -i 1d "$vendor"
cp "$vendor" "$work/before"
install_role "${key[@]}"
check 'SUSE 16: no block in the file of the package' cmp -s "$work/before" "$vendor"
check 'SUSE 16: says what to do instead' test "$code" = 1 -a "${output/copy it to/}" != "$output"

echo "$passed passed, $failed failed"
(( failed == 0 ))
