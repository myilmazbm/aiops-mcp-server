#!/bin/bash
#
# Prepares this Linux server for the read-only tools of the AIOps MCP server. Run as root on
# the target; running it again applies the new parameters. It installs no package, starts no
# daemon and never touches a firewall (required flow: MCP host -> this server, SSH port).
#
#   install-aiops-reader.sh --public-key-file FILE [--from ADDRESS[,ADDRESS...]]
#   install-aiops-reader.sh --principal 'gMSA-AIOps$@CONTOSO.LOCAL' [--from ADDRESS[,ADDRESS...]]
#
#   --public-key-file FILE  OpenSSH public key of the MCP host
#   --principal NAME@REALM  Kerberos principal of the MCP service; needs a joined server
#   --from LIST             addresses or networks of the MCP host. The key is accepted from
#                           nowhere else; Kerberos has no such restriction. The settings are
#                           checked for these addresses, which is why the parameter is
#                           required when sshd has Match blocks that depend on an address.
#
# Both ways of signing in can be combined. The parameters describe the complete state: a way
# that is not named is switched off.
#
# What it creates:
#   account aiops-reader                   no password, no sudo, member of systemd-journal
#   /opt/aiops-reader/bin/aiops-reader     the role, the only program the account can run
#   /etc/aiops-reader/                     its home, owned by root (.k5login)
#   /etc/ssh/aiops-reader.authorized_keys  its key, owned by root
#   a "Match User aiops-reader" block      drop-in file, or the end of sshd_config
#
# The sshd configuration is tested before sshd reloads it. If the test fails, or another block
# overrides a setting, the previous configuration is put back.
#
# Exit codes: 0 done, 1 failed (sshd configuration unchanged), 2 wrong parameters.

PATH=/usr/sbin:/usr/bin:/sbin:/bin
LC_ALL=C
export PATH LC_ALL
set -u -o pipefail
umask 022

readonly account=aiops-reader
# Below /etc because sshd may read files there under SELinux; a .k5login in, say, /var/lib
# would need a file context of its own.
readonly home=/etc/aiops-reader
readonly role_dir=/opt/aiops-reader/bin
readonly keys=/etc/ssh/aiops-reader.authorized_keys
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

die()  { echo "ERROR: $1" >&2; exit "${2-1}"; }
warn() { echo "WARNING: $1" >&2; }
info() { echo "$1"; }

# ---- parameters -----------------------------------------------------------------------------

key_file='' from='' principal=''
while (( $# )); do
  case $1 in
    --public-key-file) key_file=${2-}; shift ;;
    --from)            from=${2-}; shift ;;
    --principal)       principal=${2-}; shift ;;
    -h|--help)         sed -n '2,/^$/s/^# \{0,1\}//p' "$0"; exit 0 ;;
    *)                 die "unknown parameter $1 (see --help)" 2 ;;
  esac
  shift || die 'the last parameter has no value' 2
done
[[ -n $key_file$principal ]] || die '--public-key-file or --principal is required (see --help)' 2

[[ -z $from || $from =~ ^[0-9A-Fa-f.:/]+(,[0-9A-Fa-f.:/]+)*$ ]] || die '--from takes IP addresses or networks separated by commas' 2
[[ -z $principal || $principal =~ ^[A-Za-z0-9._-]+\$?@[A-Za-z0-9.-]+$ ]] || die '--principal has the form NAME@REALM' 2

(( EUID == 0 )) || die 'run this script as root'
source_role=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/aiops-reader
[[ -r $source_role ]] || die "$source_role is missing"
for tool in sshd ssh-keygen useradd usermod install awk; do
  command -v "$tool" >/dev/null || die "$tool is not installed"
done

key=''
if [[ -n $key_file ]]; then
  [[ -r $key_file ]] || die "cannot read $key_file"
  # Type and key only: options in front of them would come from outside, and the comment
  # often names a person.
  key=$(tr -d '\r' <"$key_file" | awk '$1 ~ /^(ssh-|ecdsa-|sk-)/ && NF >= 2 { print $1 " " $2 }')
  [[ -n $key && $key != *$'\n'* ]] || die "$key_file must contain exactly one OpenSSH public key"
  printf '%s\n' "$key" | ssh-keygen -l -f /dev/stdin >/dev/null 2>&1 || die "$key_file is not a valid public key"
fi

# ---- checks before anything changes ---------------------------------------------------------

# Debian and Ubuntu create this directory when ssh starts, which with socket activation may
# not have happened yet; without it sshd -t fails.
[[ -d /etc/apt && ! -d /run/sshd ]] && install -d -m 0755 /run/sshd
[[ -f $config ]] || die "$config does not exist"
sshd -t || die "the present sshd configuration is already invalid; nothing was changed"

# To sshd a network with bits set after its prefix is an error. It would refuse every key with
# such a from=, and say so only in its log. Settings of other blocks cannot hide this one, because
# AcceptEnv adds up.
if [[ -n $from ]]; then
  probe=$(mktemp "$beside.aiops-reader.XXXXXX") || die 'mktemp failed'
  trap 'rm -f "$probe"' EXIT
  for address in ${from//,/ }; do
    { cat "$config" && printf '\nMatch Address %s\n    AcceptEnv AIOPS_PROBE\n' "$address"; } >"$probe" || die "cannot write $probe"
    effective=$(sshd -T -C "user=root,host=x,addr=${address%%/*},laddr=127.0.0.1,lport=22" -f "$probe")
    [[ $effective == *AIOPS_PROBE* ]] ||
      die "--from: $address is no valid address or network for sshd. All bits after the prefix must be zero, as in 192.0.2.0/24" 2
  done
  rm -f "$probe"
fi

begins=$(grep -cxF -- "$begin" "$config")
[[ $begins == $(grep -cxF -- "$end" "$config") && $begins -le 1 ]] ||
  die "the aiops-reader block in $config is damaged; remove it by hand"

# OpenSSH before 8.2 has no Include. There the block goes to the end of the file, because a
# Match block swallows every line up to the next one.
use_dropin=false
if grep -Eiq '^[[:space:]]*Include[[:space:]].*/etc/ssh/sshd_config\.d/\*\.conf' "$config"; then
  use_dropin=true
fi
# An update of the package can take a block out of its file, but not the ways to sign in, which
# would then lead to a shell.
$use_dropin || [[ $config != /usr/etc/* ]] ||
  die "$config does not include ${dropin%/*}/*.conf; copy it to /etc/ssh first, sshd then reads the copy"

# sshd tells the outcome of its settings only for a connection it is given. If another block
# depends on the client address, the outcome for a made-up address proves nothing: that block
# could give the account a shell from the network of the MCP host.
conditional=$(cat "$config" "${dropin%/*}"/*.conf /usr/etc/ssh/sshd_config.d/*.conf 2>/dev/null |
  grep -Ei '^[[:space:]]*Match[[:space:]=](.*[[:space:]])?(Address|Host|LocalAddress|LocalPort|RDomain)[[:space:]=]')
if [[ -n $conditional && ( -z $from || $from == */* ) ]]; then
  echo "$conditional" >&2
  die 'the settings of sshd depend on the connection (lines above); name each address of the MCP host with --from, not a network'
fi

# Whoever can write to a directory on the way to the role can replace it.
install -d -o root -g root -m 0755 /opt/aiops-reader "$role_dir" "$home"
for directory in / /opt /opt/aiops-reader "$role_dir" /etc /etc/ssh "$home"; do
  # -L: /opt is a symbolic link on image-based systems.
  [[ -z $(find -L "$directory" -maxdepth 0 \( ! -user root -o -perm -0002 -o \( -perm -0020 ! -group root \) \)) ]] ||
    die "$directory can be changed by accounts other than root"
done

# ---- account, role, key ---------------------------------------------------------------------

if ! getent passwd "$account" >/dev/null; then
  useradd --system --user-group --no-create-home --home-dir "$home" --shell /bin/sh \
    --comment 'AIOps read-only diagnostics' "$account" || die 'useradd failed'
fi
[[ $(id -u "$account") != 0 ]] || die "$account has the user id 0"
# sshd starts the forced command through the login shell, so nologin would lock the role out.
# '*' is a password nobody can enter. '!' would mark the account as locked, and sshd without
# PAM refuses locked accounts even with a key.
usermod --home "$home" --shell /bin/sh --password '*' "$account" || die 'usermod failed'
for group in systemd-journal adm; do
  if getent group "$group" >/dev/null; then
    usermod --append --groups "$group" "$account" || die "cannot add $account to $group"
    break
  fi
done

install -o root -g root -m 0755 "$source_role" "$role_dir/aiops-reader" || die 'cannot install the role'
if [[ -n $key ]]; then
  printf '%s\n' "restrict${from:+,from=\"$from\"} $key" >"$keys" || die "cannot write $keys"
  chown root:root "$keys"
  chmod 0644 "$keys"
else
  rm -f "$keys"
fi

# ---- sshd -----------------------------------------------------------------------------------

methods="${key:+publickey}${key:+${principal:+ }}${principal:+gssapi-with-mic}"
# Unknown to OpenSSH before 7.4 (SLES 12). The single settings after it cover the same there.
disable_forwarding=''
sshd -t -o DisableForwarding=yes 2>/dev/null && disable_forwarding=$'\n    DisableForwarding yes'
match_block() {
  cat <<BLOCK
Match User $account
    ForceCommand $role_dir/aiops-reader
    AuthenticationMethods $methods
    PubkeyAuthentication $([[ -n $key ]] && echo yes || echo no)
    GSSAPIAuthentication $([[ -n $principal ]] && echo yes || echo no)
    PasswordAuthentication no
    KbdInteractiveAuthentication no
    HostbasedAuthentication no
    AuthorizedKeysFile $keys
    AuthorizedKeysCommand none
    PermitTTY no
    PermitUserRC no$disable_forwarding
    AllowTcpForwarding no
    AllowStreamLocalForwarding no
    AllowAgentForwarding no
    X11Forwarding no
    PermitTunnel no
    MaxSessions 1
BLOCK
}
block=$(match_block) && [[ -n $block ]] || die 'cannot create the settings for sshd'

# In the directory of sshd_config, because then the file changes, and changes back, by a
# rename. Written in place it would be left empty on a full disk, and sshd accepts an empty file.
backup=$(mktemp -d "$beside.aiops-reader.XXXXXX") || die 'mktemp failed'
trap 'rm -rf "$backup"' EXIT
trap 'exit 1' INT TERM HUP
# Copies keep owner, mode and SELinux label.
cp -a "$config" "$backup/config" && cp -a "$config" "$backup/new" || die "cannot save $config"
[[ ! -f $dropin ]] || cp -a "$dropin" "$backup/dropin" || die "cannot save $dropin"

restore() {
  # Without the block a .k5login would admit the service to a normal shell.
  [[ $begins == 1 || -f $backup/dropin ]] || rm -f "$home/.k5login"
  if { cmp -s "$backup/config" "$config" || mv -f "$backup/config" "$config"; } &&
     if [[ -f $backup/dropin ]]; then mv -f "$backup/dropin" "$dropin"; else rm -f "$dropin"; fi; then
    rm -rf "$backup"
    echo 'The previous sshd configuration was put back.' >&2
  else
    echo "ERROR: the previous sshd configuration could not be put back. It is in $backup." >&2
  fi
}
trap restore EXIT

awk -v b="$begin" -v e="$end" '$0 == b { skip = 1 } !skip { print } $0 == e { skip = 0 }' \
  "$backup/config" >"$backup/new" || die "cannot prepare $config"
if $use_dropin; then
  # Red Hat ships it readable for root only. An existing directory keeps its mode.
  [[ -d ${dropin%/*} ]] || install -d -m 0755 "${dropin%/*}"
  printf '%s\n' '# Managed by install-aiops-reader.sh' "$block" >"$dropin" || die "cannot write $dropin"
  chmod 0600 "$dropin"
else
  rm -f "$dropin"
  # "Match all" keeps lines that are appended later out of the block.
  printf '%s\n' "$begin" "$block" 'Match all' "$end" >>"$backup/new" || die "cannot prepare $config"
fi
cmp -s "$backup/new" "$config" || mv -f "$backup/new" "$config" || die "cannot replace $config"

command -v restorecon >/dev/null && restorecon -RF /opt/aiops-reader "$home" "$keys" "$config" "$dropin" 2>/dev/null

sshd -t || die 'sshd rejects the new configuration'

# sshd uses the first value it finds, so an earlier Match block can win silently. Ask it for
# the outcome, once for every address the MCP host may come from. A made-up address is as good
# as any where no block depends on it, see above.
IFS=, read -r -a addresses < <(printf '%s\n' "${from:-192.0.2.1}")
for address in "${addresses[@]}"; do
  address=${address%%/*}
  effective=$(sshd -T -C "user=$account,host=$address,addr=$address,laddr=127.0.0.1,lport=22") || die 'sshd -T failed'
  while read -r keyword value; do
    [[ $keyword == Match ]] && continue
    if ! grep -qixF -- "$keyword $value" <<<"$effective"; then
      # An sshd built without Kerberos does not know the setting that would switch it off.
      [[ $keyword == GSSAPIAuthentication && $value == no ]] && ! grep -qi '^gssapiauthentication ' <<<"$effective" && continue
      die "for $account from $address the setting \"$keyword $value\" is overridden: $(grep -i "^$keyword " <<<"$effective" || echo 'not in effect')"
    fi
  done < <(printf '%s\n' "$block")
done
grep -Eiq '[[:space:]](Host|LocalAddress|LocalPort|RDomain)[[:space:]=]' <<<"$conditional" &&
  warn "sshd has Match blocks that depend on Host, LocalAddress, LocalPort or RDomain. The settings were checked for port 22 and a client without a name only; make sure that none of these blocks applies to $account"

reloaded=false
for unit in sshd ssh; do
  if systemctl is-active --quiet "$unit.service" 2>/dev/null; then
    systemctl reload "$unit.service" || die "$unit.service did not reload"
    reloaded=true
    break
  fi
done
trap - EXIT INT TERM HUP
rm -rf "$backup"
$reloaded || warn 'no running sshd service was found; the configuration applies when sshd starts'

# Last, because it must never exist without the forced command in effect.
if [[ -n $principal ]]; then
  printf '%s\n' "$principal" >"$home/.k5login" && chmod 0644 "$home/.k5login" || die "cannot write $home/.k5login"
  command -v restorecon >/dev/null && restorecon -F "$home/.k5login"
  [[ -s /etc/krb5.keytab ]] || warn 'there is no /etc/krb5.keytab; Kerberos sign-in needs the host key of this server'
else
  rm -f "$home/.k5login"
fi

# ---- what this script does not change ----------------------------------------------------------

# listed KEYWORD NAME...: whether one of the names is in that list of the effective settings.
listed() {
  local keyword=$1 pattern name
  shift
  while read -r _ pattern; do
    for name in "$@"; do
      # shellcheck disable=SC2053  # the list holds patterns
      [[ $name == ${pattern%%@*} ]] && return 0
    done
  done < <(grep "^$keyword " <<<"$effective")
  return 1
}
read -r -a groups < <(id -Gn "$account")
listed denyusers "$account" && warn "DenyUsers excludes $account"
listed denygroups "${groups[@]}" && warn "DenyGroups excludes $account"
grep -q '^allowusers ' <<<"$effective" && ! listed allowusers "$account" && warn "AllowUsers does not contain $account"
grep -q '^allowgroups ' <<<"$effective" && ! listed allowgroups "${groups[@]}" && warn "AllowGroups contains no group of $account"

# The role as the account itself: one inventory section, and the newest journal entry.
for request in 'v1 inventory sections=b3M' 'v1 logs since=MQ until=OTk5OTk5OTk5OQ max=MQ'; do
  answer=$(cd / && runuser -u "$account" -- env SSH_ORIGINAL_COMMAND="$request" "$role_dir/aiops-reader" 2>&1)
  if [[ $answer != 'aiops-reader 1'* ]]; then
    warn "the role does not run as $account: ${answer:0:300}"
  elif problem=$(grep '^!' <<<"$answer"); then
    warn "the role reports: ${problem:1:300}"
  fi
done

info "Installed for $account ($methods), sshd settings in $($use_dropin && echo "$dropin" || echo "$config")."
info 'Host keys for the known-hosts file of the MCP host (Linux:KnownHostsFile):'
for file in /etc/ssh/ssh_host_*_key.pub; do
  [[ -r $file ]] && info "  $(hostname -f 2>/dev/null || hostname) $(cut -d' ' -f1,2 "$file")"
done
exit 0
