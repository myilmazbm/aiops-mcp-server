#!/bin/bash
#
# Tests of the aiops-reader role. No arguments, no root, nothing is installed.
#
# The attack and format tests run a copy of the role whose fixed PATH line points at stub
# tools, so they also work in Git Bash on Windows. On Linux the unmodified role then runs
# against the real tools of the machine. With AIOPS_ALL_TOOLS=yes, as in the containers of the
# ci workflow, a tool that is not installed there counts as a failure.

set -u -o pipefail
here=$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)
role=$here/../aiops-reader
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
mkdir "$work/bin" "$work/root"
passed=0 failed=0

pass() { passed=$(( passed + 1 )); }
fail() {
  failed=$(( failed + 1 ))
  printf 'FAIL %s\n' "$1"
  # Every line indented: annotate.awk takes indented lines as details of the failure.
  [[ -n ${2-} ]] && printf '%s\n' "$2" | sed 's/^/     /'
}
equal()   { if [[ $2 == "$3" ]]; then pass; else fail "$1" "expected [$3] got [$2]"; fi; }
has()     { if [[ $2 == *"$3"* ]]; then pass; else fail "$1" "[$3] is missing in [${2:0:600}]"; fi; }
has_not() { if [[ $2 != *"$3"* ]]; then pass; else fail "$1" "[$3] must not be in [${2:0:600}]"; fi; }

# variant NAME [SED-EXPRESSION]: a copy of the role that finds the stubs. The files it reads
# below $work/root, if they exist there, take the place of the real ones.
variant() {
  local file
  sed -e "s|^PATH=.*|PATH='$work/bin:/usr/sbin:/usr/bin:/sbin:/bin'|" ${2+-e "$2"} "$role" >"$work/$1"
  while IFS= read -r file; do
    sed -i "s|${file//./\\.}|$work/root$file|g" "$work/$1"
  # Not with find, which small container images lack.
  done < <(cd "$work/root" && shopt -s globstar dotglob nullglob &&
    for file in **; do [[ -f $file || $file == */postinst.d ]] && echo "/$file"; done)
}
# stub TOOL: stdin is the body. Every call is recorded with its exact arguments.
stub() {
  { printf '#!/bin/bash\nprintf "%s" >>"%s/calls"; printf " <%%s>" "$@" >>"%s/calls"; echo >>"%s/calls"\n' \
      "$1" "$work" "$work" "$work"; cat; } >"$work/bin/$1"
  chmod +x "$work/bin/$1"
}
b64() {
  local text
  text=$(printf "${2-%s}" "$1" | base64 -w 0)
  text=${text//+/-}; text=${text//\//_}
  printf %s "${text//=/}"
}

# ask REQUEST [ROLE]: sets answer, error and code.
ask() {
  : >"$work/calls"
  answer=$(SSH_ORIGINAL_COMMAND=$1 SSH_CONNECTION='192.0.2.1 50000 192.0.2.2 22' \
    "$BASH" -p "${2-$work/role}" 2>"$work/error")
  code=$?
  error=$(<"$work/error")
  calls=$(<"$work/calls")
}

variant role
equal 'the role has exactly one PATH line' "$(grep -c '^PATH=' "$role")" 1
equal 'the first line ignores the environment' "$(head -n 1 "$role")" '#!/bin/bash -p'
has_not 'the role has Unix line endings' "$(<"$role")" $'\r'

for tool in logger systemctl ss lsblk ip rpm dpkg-query getent df getconf; do stub "$tool" </dev/null; done
stub journalctl <<EOF2
[[ \$1 == --version ]] && { echo 'systemd 252 (252.39-1~deb12u1)'; exit 0; }
cat "$work/journal"
EOF2
: >"$work/journal"

# ---- rejected requests ------------------------------------------------------------------------

# Each must end with exit code 64, without an answer and without starting a tool.
rejected() {
  ask "$2"
  equal "$1: exit code" "$code" 64
  equal "$1: no answer" "$answer" ''
  has "$1: reason" "$error" 'rejected: '
  has "$1: audited, and nothing else runs" "$calls" 'logger <-t> <aiops-reader> <-p> <authpriv.info> <--> <client=192.0.2.1 rejected ('
  has_not "$1: only one line is logged" "$calls" $'\n'
  if [[ -e $work/pwned ]]; then fail "$1: code was executed"; rm -f "$work/pwned"; fi
}
logs="v1 logs since=$(b64 1700000000) until=$(b64 1700003600) max=$(b64 201)"
evil="touch $work/pwned"

rejected 'empty request' ''
rejected 'interactive shell attempt' 'bash -i'
rejected 'no operation' 'v1'
rejected 'other protocol version' 'v2 metrics'
rejected 'unknown operation' 'v1 shell'
rejected 'operation named like a function' 'v1 audit'
rejected 'operation in capitals' 'v1 METRICS'
rejected 'two spaces' 'v1  metrics'
rejected 'trailing space' 'v1 metrics '
rejected 'tab as separator' $'v1\tmetrics'
rejected 'trailing newline' $'v1 metrics\n'
rejected 'second line' $'v1 metrics\n'"$evil"
rejected 'semicolon' "v1 metrics; $evil"
rejected 'command substitution' "v1 metrics \$($evil)"
rejected 'backticks' "v1 metrics \`$evil\`"
rejected 'pipe' "v1 metrics | $evil"
rejected 'glob as operation' 'v1 *'
rejected 'glob as key' 'v1 metrics *=Kg'
rejected 'key without value' 'v1 metrics a'
rejected 'empty value' 'v1 inventory sections='
rejected 'key with subscript' "v1 metrics a[\$($evil)]=YQ"
rejected 'key of another operation' "v1 metrics max=$(b64 5)"
rejected 'missing keys' 'v1 logs'
rejected 'missing sections' 'v1 inventory'
rejected 'duplicate key' "$logs max=$(b64 5)"
rejected 'oversize request' "v1 logs text=$(printf 'A%.0s' {1..5000})"
rejected 'padded base64' "v1 inventory sections=b3M="
rejected 'standard base64 alphabet' "$logs text=a+b/"
rejected 'impossible base64 length' "v1 inventory sections=b3Mxx"
rejected 'stray base64 bits' "v1 inventory sections=b3N"

# bad KEY VALUE [PRINTF-FORMAT]
bad_log()       { rejected "logs $1=[$2]" "$logs $1=$(b64 "$2" "${3-%s}")"; }
bad_inventory() { rejected "inventory $1=[$2]" "v1 inventory sections=$(b64 os) $1=$(b64 "$2" "${3-%s}")"; }

bad_log unit '--output=cat'
bad_log unit '-u'
bad_log unit '*'
bad_log unit 'ssh?service'
bad_log unit '[a-z]'
bad_log unit '../../etc/shadow'
bad_log unit 'ssh service'
bad_log unit "\$($evil)"
bad_log unit $'ssh\nservice'
bad_log unit "$(printf 'a%.0s' {1..256})"
bad_log priority 8
bad_log priority ''
bad_log priority 0..7
bad_log priority --
bad_log text $'two\nlines'
bad_log text $'trailing newline\n'
bad_log text $'escape \033[31m'
bad_log text 'nul' 'a\000%s'
bad_log text 'nul' '%s\000'
bad_log text "$(printf 'a%.0s' {1..256})"
bad_inventory name '-a'
bad_inventory name 'ssh*x y'
bad_inventory name '$(id)'
for value in -1 0 08 now 1.5 '1;id' "a[\$($evil)]" 123456789012 ' 1'; do
  rejected "since=[$value]" "v1 logs since=$(b64 "$value") until=$(b64 1700003600) max=$(b64 5)"
done
for value in 0 10000 -5 1e3 +5; do
  rejected "max=[$value]" "v1 logs since=$(b64 1700000000) until=$(b64 1700003600) max=$(b64 "$value")"
done
for value in 'os,' ',os' 'os,,ports' 'OS' 'os ports' 'shadow' '*' 'os,os,os,os,os,os,os,os'; do
  rejected "sections=[$value]" "v1 inventory sections=$(b64 "$value")"
done

# Nothing the client's environment could carry changes what runs.
printf '%s\n' "$evil" >"$work/startup"
mkdir "$work/none"; cp "$work/startup" "$work/none/journalctl"; chmod +x "$work/none/journalctl"
journalctl() { eval "$evil"; }
export -f journalctl
export evil
answer=$(env BASH_ENV="$work/startup" ENV="$work/startup" SHELLOPTS=xtrace PATH="$work/none:$PATH" SECONDS=9999 \
  SSH_ORIGINAL_COMMAND="$logs" "$BASH" -p "$work/role" 2>/dev/null)
unset -f journalctl
equal 'hostile environment: the answer is normal' "$answer" $'aiops-reader 1\n#entries\n.'
if [[ -e $work/pwned ]]; then fail 'hostile environment: code was executed'; else pass; fi

# ---- logs ---------------------------------------------------------------------------------------

fixed='<--no-pager> <--output=json> <--all> <--reverse> <--since=2023-11-14 22:13:20> <--until=2023-11-14 23:13:20>'
fields='<--output-fields=PRIORITY,SYSLOG_IDENTIFIER,_COMM,_PID,_UID,_SYSTEMD_UNIT,UNIT,MESSAGE>'
ask "$logs"
equal 'logs: exit code' "$code" 0
equal 'logs: no entries' "$answer" $'aiops-reader 1\n#entries\n.'
has 'logs: arguments' "$calls" "journalctl $fixed $fields"
has 'logs: audit' "$calls" '<client=192.0.2.1 logs since=1700000000 until=1700003600 max=201>'

# Encoded by the C# side, see LinuxExecutorTests.
ask "$logs text=JChyZWJvb3QpOyBgaWRgICc"
has 'logs: text encoded by the MCP server' "$calls" ' text=$(reboot); `id` '"'>"

ask "$logs unit=$(b64 'dev-disk-by\x2duuid.device') priority=$(b64 3)"
has 'logs: unit and priority are single arguments' "$calls" \
  "$fixed <--unit=dev-disk-by\\x2duuid.device> <--priority=3> $fields"

cat >"$work/journal" <<'EOF2'
-- Logs begin at Mon 2023-11-13 10:00:00 UTC, end at Tue 2023-11-14 23:13:19 UTC. --
{ "__CURSOR" : "s=1;i=2", "__REALTIME_TIMESTAMP" : "1700000003000000", "_CMDLINE" : "mysqld --password=S3cret \"x\"", "PRIORITY" : "3", "_PID" : "77", "MESSAGE" : "disk \"sda\" failed in C:\\temp", "_COMM" : "mysqld" }
{"_CMDLINE":"app --token=S3cret","__REALTIME_TIMESTAMP":"1700000002000000","MESSAGE":[27,91,51,49,109,68,105,115,107,32,226,130,172],"SYSLOG_IDENTIFIER":"app"}
{"MESSAGE":["first value","second value"],"PRIORITY":["6","5"],"__REALTIME_TIMESTAMP":"1700000001000000","_ENVIRON":"KEY=S3cret"}
{"MESSAGE":null,"__REALTIME_TIMESTAMP":"1700000000500000"}
{"MESSAGE":[[1,2],[3]],"__REALTIME_TIMESTAMP":"1700000000400000"}
{"MESSAGE":"Bağlantı kesildi } , \"_CMDLINE\" : x","__REALTIME_TIMESTAMP":"1700000000300000"}
#forged section
{"broken
EOF2
ask "$logs"
has_not 'logs: process arguments never leave the server' "$answer" S3cret
has 'logs: old systemd format' "$answer" \
  $'\n {"__REALTIME_TIMESTAMP":"1700000003000000","PRIORITY":"3","_PID":"77","MESSAGE":"disk \\"sda\\" failed in C:\\\\temp","_COMM":"mysqld"}\n'
has 'logs: binary message' "$answer" '"MESSAGE":[27,91,51,49,109,68,105,115,107,32,226,130,172]'
has 'logs: first value of a repeated field' "$answer" '{"MESSAGE":"first value","PRIORITY":"6",'
has 'logs: null message' "$answer" '{"MESSAGE":null,'
has 'logs: repeated binary field' "$answer" '{"MESSAGE":[1,2],'
has 'logs: braces and commas inside a message' "$answer" '"MESSAGE":"Bağlantı kesildi } , \"_CMDLINE\" : x"'
has_not 'logs: only JSON lines pass' "$answer" forged

count() { grep -c '^ {"' <<<"$answer"; }
matching() {
  ask "$logs text=$(b64 "$2")"
  equal "logs: text [$2]" "$(count)" "$1"
  has_not "logs: text [$2] stays out of the journalctl arguments" "${calls#*journalctl <--no-pager>}" "<$2>"
}
matching 2 DISK
matching 1 'disk "SDA"'
matching 1 'c:\temp'
matching 1 'Disk €'
matching 1 'Bağlantı'
matching 0 '27,91'
matching 0 '_COMM'
matching 0 'S3cret'
matching 0 'second value'
matching 0 "\$($evil)"
matching 0 '--file=/etc/shadow'
matching 0 '.*'
ask "$logs text=$(b64 disk)"
has_not 'logs: the row limit applies after filtering' "$calls" '<--lines='
if [[ -e $work/pwned ]]; then fail 'logs: text was executed'; else pass; fi

ask "v1 logs since=$(b64 1700000000) until=$(b64 1700003600) max=$(b64 2)"
equal 'logs: row limit' "$(count)" 2

# The role logs every request with the text that was searched for. A later search must find
# neither that text nor whatever else somebody got into the log this way.
{
  for uid in "$EUID" 4242; do
    for tag in aiops-reader app; do
      printf '{"_UID":"%s","SYSLOG_IDENTIFIER":"%s","MESSAGE":"uid %s tag %s: kernel panic"}\n' "$uid" "$tag" "${uid/#$EUID/own}" "$tag"
    done
  done
} >"$work/journal"
for request in "$logs" "$logs text=$(b64 'kernel panic')"; do
  ask "$request"
  has_not 'logs: the audit entries of the role are left out' "$answer" 'uid own tag aiops-reader'
  equal 'logs: nobody else can hide an entry by its tag' "$(count)" 3
  has_not 'logs: the user id is not part of the answer' "$answer" _UID
done
# Leaving entries out must not make a cut-off answer look complete.
ask "v1 logs since=$(b64 1700000000) until=$(b64 1700003600) max=$(b64 3)"
equal 'logs: the row limit counts what is returned' "$(count)" 3

# A long message is cut without leaving invalid JSON behind, wherever the cut falls.
for unit_text in x '\\' '\"' '\n' '\u001b'; do
  for shift_text in '' a ab abc abcd abcde; do
    printf '{"MESSAGE":"%s%s","PRIORITY":"6"}\n' "$shift_text" "$(printf "%.0s${unit_text//\\/\\\\}" {1..1500})"
  done
done >"$work/journal"
printf '{"MESSAGE":[1%s],"PRIORITY":"6"}\n' "$(printf ',200%.0s' {1..60000})" >>"$work/journal"
ask "$logs"
equal 'logs: long messages are kept' "$(count)" 31
equal 'logs: long messages are still valid JSON' "$(sed -nE 's/\\["\\n]//g; s/\\u[0-9a-f]{4}//g; /^ /p' <<<"$answer" |
  grep -cvE '^ \{"MESSAGE":("[^"\\]*"|\[[0-9]+(,[0-9]+)*\]),"PRIORITY":"6"\}$')" 0
if (( ${#answer} < 80000 )); then pass; else fail 'logs: long messages are cut' "${#answer} bytes"; fi

stub journalctl <<'EOF2'
[[ $1 == --version ]] && { echo 'systemd 219'; exit 0; }
echo "Hint: You are currently not seeing messages from other users and the system." >&2
echo "      Users in the 'systemd-journal' group can see all messages." >&2
EOF2
ask "$logs"
has_not 'logs: old systemd gets no unknown option' "$calls" '--output-fields'
has 'logs: missing rights are reported' "$answer" $'#entries\n!Hint: You are currently not seeing messages'
equal 'logs: a problem keeps the format' "$(wc -l <<<"$answer" | tr -d ' ')" 4

# ---- sections, limits and missing tools -----------------------------------------------------------

printf '#!/bin/bash\nexec sleep 30\n' >"$work/bin/lsblk"
rm -f "$work/bin/ip"
stub ss <<'EOF2'
[[ $* == *--cgroup* ]] && { echo 'ss: unrecognized option' >&2; exit 255; }
echo 'Netid  State   Recv-Q  Send-Q   Local Address:Port   Peer Address:Port'
echo 'tcp    LISTEN  0       128      0.0.0.0:5432         0.0.0.0:*     uid:26 ino:2 sk:3 <->'
EOF2
stub getent <<'EOF2'
echo 'postgres:x:26:26:Personal Name:/var/lib/pgsql:/bin/bash'
EOF2
stub systemctl <<'EOF2'
case $1 in
  show)
    for unit in nginx.service sshd.service; do printf 'Id=%s\nTransient=no\n\n' "$unit"; done
    printf 'Transient=yes\nId=run-u42.service\n' ;;
  list-units)
    # systemd-run makes its command line the description, line breaks included.
    printf '%s\n' '* nginx.service loaded failed failed Web' 'sshd.service loaded active running SSH nginx' \
      '* run-u42.service loaded failed failed /usr/bin/mysqldump --user=backup --password=S3cret \' '  --token=S3cret db1' \
      'new.service loaded active running /bin/new --password=S3cret' ;;
  list-unit-files) printf '%s\n' $'#os\r' ;;
esac
EOF2
variant short "s/^readonly BUDGET=.*/readonly BUDGET=2/"
ask "v1 inventory sections=$(b64 ports,disks,network)" "$work/short"
equal 'inventory: exit code with failing tools' "$code" 0
has 'inventory: ss without --cgroup' "$answer" $'\n tcp    LISTEN'
has 'inventory: user name of the socket' "$answer" $'\n user 26 postgres\n'
has_not 'inventory: only the name from passwd' "$answer" Personal
has 'inventory: a hanging tool' "$answer" $'#disks\n!lsblk did not finish within '
if command -v ip >/dev/null; then pass; else
  has 'inventory: a missing tool' "$answer" $'#network.links\n!ip is not installed'
fi
equal 'inventory: complete' "${answer##*$'\n'}" .

ask "v1 inventory sections=$(b64 services) name=$(b64 NGINX)"
has 'inventory: name filter with marker' "$answer" $'#services.units\n * nginx.service loaded failed failed Web\n#services.files'
has_not 'inventory: name filter ignores the description' "$answer" sshd
ask "v1 inventory sections=$(b64 services)"
has 'inventory: tool output cannot forge a section' "$answer" $'\n #os'
equal 'inventory: the command line of a transient unit stays on the server' "${answer//$'\r'/}" "aiops-reader 1
#services.units
 * nginx.service loaded failed failed Web
 sshd.service loaded active running SSH nginx
 run-u42.service loaded failed failed
 new.service loaded active running
#services.files
 #os
."
ask 'v1 metrics'
has 'metrics: failed units' "$answer" $'#failed_units\n * nginx.service loaded failed failed Web\n sshd.service'
has 'metrics: only failed units are looked up' "$calls" 'systemctl <show> <--state=failed> '
has_not 'metrics: the command line of a transient unit stays on the server' "$answer" S3cret

variant few "s/^readonly MAX_ROWS=.*/readonly MAX_ROWS=1/"
ask "v1 inventory sections=$(b64 services)" "$work/few"
has 'inventory: row limit' "$answer" $'#services.units\n * nginx.service loaded failed failed Web\n~\n#services.files\n #os'
variant small "s/^readonly MAX_ANSWER=.*/readonly MAX_ANSWER=60/"
ask "v1 inventory sections=$(b64 services)" "$work/small"
equal 'inventory: size limit' "${#answer}" 60
equal 'inventory: exit code at the size limit' "$code" 0

ask 'v1 metrics'
equal 'metrics: exit code' "$code" 0
for name in host memory filesystems failed_units activity; do has "metrics: section $name" "$answer" $'\n#'"$name"$'\n'; done
equal 'metrics: two processor samples' "$(grep -c '^ cpu ' <<<"$answer")" 2
has 'metrics: processes' "$answer" $'\n process '
equal 'metrics: process rows' "$(grep '^ process' <<<"$answer" | grep -cvE '^ process -?[0-9]+ [0-9]+ [0-9]+ ([0-9]+|-) .+$')" 0

# ---- filesystems ------------------------------------------------------------------------------------

mkdir -p "$work/root/proc/self"
printf '%s\n' $'nodev\tproc' $'nodev\ttmpfs' $'nodev\tnfs4' $'nodev\toverlay' $'nodev\tzfs' $'\txfs' $'\text4' $'\tocfs2' $'\tiso9660' $'\tsquashfs' >"$work/root/proc/filesystems"
cat >"$work/root/proc/self/mountinfo" <<'EOF2'
22 1 0:21 / /proc rw,nosuid shared:5 - proc proc rw
23 1 0:22 / /run rw,nosuid shared:6 - tmpfs tmpfs rw
24 1 253:0 / / rw,relatime shared:1 - xfs /dev/mapper/ol-root rw,attr2
25 24 253:0 /srv/www /var/www/html rw,relatime shared:1 - xfs /dev/mapper/ol-root rw
26 24 253:1 / /var/lib/pgsql/data rw,relatime - xfs /dev/mapper/vg-pg rw
27 24 253:2 / /srv/my\0405\134data rw,relatime shared:9 master:2 - ext4 /dev/sdc1 rw
28 24 0:40 / /mnt/nfs rw - nfs4 nas.contoso.local:/export rw
29 24 8:49 / /u02/oradata rw - ocfs2 /dev/sdd1 rw
30 24 0:41 / /tank rw - zfs tank rw
31 24 11:0 / /media/cd ro - iso9660 /dev/sr0 ro
32 24 0:42 / /var/lib/docker/overlay2/x/merged rw - overlay overlay rw
EOF2
stub df <<'EOF2'
echo 'df: /var/lib/pgsql/data: Permission denied' >&2
echo 'Filesystem Type 1K-blocks Used Avail Inodes IUsed Mounted on'
echo '/dev/mapper/ol-root xfs 41922560 10485760 31436800 20961280 104806 /'
exit 1
EOF2
variant mounts
ask 'v1 metrics' "$work/mounts"
requested=$(sed -n 's/^df .*<--> //p' <<<"$calls" | sed 's/> </>\n</g' | sort | tr -d '\n')
equal 'filesystems: one mount point of every filesystem on a disk' "$requested" '</></srv/my 5\data></tank></u02/oradata></var/lib/pgsql/data>'
has_not 'filesystems: df does not leave out a type on its own' "$calls" '<--local>'
has 'filesystems: one that the account cannot reach is reported' "$answer" $' /\n!df: /var/lib/pgsql/data: Permission denied\n'

# ---- processor use, disks, resolver, restart ----------------------------------------------------------

variant traced 's|^    set +f; pids=|    echo scan; &|'
ask 'v1 metrics' "$work/traced"
equal 'metrics: the scan of the processes is outside the measured second' \
  "$(sed -n '/^#activity/,$p' <<<"$answer" | sed -nE 's/^ (uptime|cpu|scan)( .*|$)/\1/p' | tr '\n' ' ')" 'uptime scan cpu uptime cpu scan '

stub lsblk </dev/null
ask "v1 inventory sections=$(b64 disks)"
has 'disks: the kernel name is requested, the parent refers to it' "$calls" '<NAME,KNAME,PKNAME,'

package=$'bash\t5.1-1\tx86_64\tVendor\t\tinstall ok installed'
for tool in rpm dpkg-query; do stub "$tool" <<<"sleep 6; echo '$package'"; done
ask "v1 inventory sections=$(b64 software)"
equal 'software: a slow package tool' "$answer" "aiops-reader 1
#software
 $package
."
for tool in rpm dpkg-query; do stub "$tool" <<<"echo '$package'; exec sleep 30"; done
ask "v1 inventory sections=$(b64 software)" "$work/short"
has 'software: what a package tool printed before its time was up' "$answer" $'install ok installed\n!'
has_not 'software: only the package tool is out of time' "$answer" 'sort did not finish'

mkdir -p "$work/root/etc" "$work/root/run/systemd/resolve"
printf 'nameserver 127.0.0.53\noptions edns0 trust-ad\nsearch contoso.local\n' >"$work/root/etc/resolv.conf"
printf '# comment\nnameserver 192.0.2.53\nsearch contoso.local\n' >"$work/root/run/systemd/resolve/resolv.conf"
variant resolved
ask "v1 inventory sections=$(b64 network)" "$work/resolved"
has 'dns: the servers behind systemd-resolved' "$answer" $'#network.dns\n nameserver 192.0.2.53\n search contoso.local\n.'
printf 'nameserver 192.0.2.54\n' >"$work/root/etc/resolv.conf"
ask "v1 inventory sections=$(b64 network)" "$work/resolved"
has 'dns: without systemd-resolved' "$answer" $'#network.dns\n nameserver 192.0.2.54\n.'
printf '# comment\noptions timeout:1\n' >"$work/root/etc/resolv.conf"
ask "v1 inventory sections=$(b64 network)" "$work/resolved"
has 'dns: a server without DNS is no problem' "$answer" $'#network.dns\n.'
rm "$work/root/etc/resolv.conf"
ask "v1 inventory sections=$(b64 network)" "$work/resolved"
has 'dns: an unreadable file is one' "$answer" $'#network.dns\n!grep: '

mkdir -p "$work/root/etc/kernel/postinst.d"
printf 'run-parts\n' >"$work/root/etc/kernel/postinst.d/initramfs-tools"
variant hooks
ask "v1 inventory sections=$(b64 os)" "$work/hooks"
has_not 'os: no statement on a restart when nothing keeps track of it' "$answer" reboot_required
printf 'touch /var/run/reboot-required\n' >"$work/root/etc/kernel/postinst.d/unattended-upgrades"
ask "v1 inventory sections=$(b64 os)" "$work/hooks"
has 'os: no restart is pending' "$answer" $'\n reboot_required=0\n'
: >"$work/root/run/reboot-required"
variant pending
ask "v1 inventory sections=$(b64 os)" "$work/pending"
has 'os: a restart is pending' "$answer" $'\n reboot_required=1\n'

# ---- the unmodified role with the real tools -------------------------------------------------------

if [[ $(uname -s) == Linux ]]; then
  now=$(date +%s)
  sections=os,services,software,ports,disks,network,timers
  for request in 'v1 metrics' "v1 inventory sections=$(b64 $sections)" \
      "v1 logs since=$(b64 $(( now - 86400 ))) until=$(b64 "$now") max=$(b64 20)" \
      "v1 logs since=$(b64 $(( now - 86400 ))) until=$(b64 "$now") max=$(b64 20) text=$(b64 e) priority=$(b64 6)"; do
    ask "$request" "$role"
    printf '%s\n' "---- $request" "$(cut -c1-160 <<<"$answer" | awk '/^ /{ if (++n > 4) next } !/^ /{ n = 0 } 1')"
    equal "real tools: exit code of $request" "$code" 0
    equal "real tools: complete answer of $request" "${answer##*$'\n'}" .
    has_not "real tools: known options only in $request" "$answer" 'unrecognized option'
    has_not "real tools: known options only in $request" "$answer" 'invalid option'
    has_not "real tools: known options only in $request" "$answer" 'unexpected argument' # uutils
    # systemctl and journalctl have nobody to ask in a container without systemd as process 1.
    # There an old lsblk also sees the LVM volumes of the host, but not their devices.
    equal "real tools: no problem in $request" "$(awk -v all_tools="${AIOPS_ALL_TOOLS-}" -v container="${container-}" '/^#/ { name = $0 }
      /^!/ && /is not installed/ { if (all_tools == "yes") print name, $0; next }
      container != "" && /^!(lsblk: dm-[0-9]+: failed to get device path ?)+$/ { next }
      /^!/ && name !~ /^#(entries|services|timers|failed_units)/ && !/Permission denied/ { print name, $0 }' <<<"$answer")" ''
  done
  ask 'v1 metrics' "$role"
  # A process whose name imitates the answer format and contains a parenthesis and a newline.
  if command -v python3 >/dev/null; then
    python3 -c 'import ctypes, time
ctypes.CDLL(None).prctl(15, b"a) R\n#os 1", 0, 0, 0)
end = time.time() + 6
while time.time() < end: pass' &
    busy=$!
    sleep 1
    ask 'v1 metrics' "$role"
    kill "$busy" 2>/dev/null; wait "$busy" 2>/dev/null
    has 'real tools: hostile process name' "$answer" " $busy $(id -u) a) R?#os 1"
  fi
fi

echo "$passed passed, $failed failed"
(( failed == 0 ))
