#!/bin/bash
#
# Runs run-installer-tests.sh in a container with systemd and sshd, which is thrown away
# afterwards. Needs Docker and mkfs.ext4 on a Linux host with cgroups v2. The container is
# privileged, so do not run it on a machine that matters. If that is Ubuntu 24.04, the images of
# Red Hat need the AppArmor setting of the ci workflow; without it their sshd admits nobody.
#
#   run-in-container.sh IMAGE     an image built from the Dockerfile in this directory

set -u -o pipefail
image=${1:?the name of an image is missing}
repository=$(cd "$(dirname "${BASH_SOURCE[0]}")/../../.." && pwd)
work=$(mktemp -d)
container=
trap '[[ -z $container ]] || docker rm --force --volumes "$container" >/dev/null; rm -rf "$work"' EXIT

container=$(docker run --detach --privileged --cgroupns private --volume "$repository:/repo:ro" "$image") || exit 1

# Until the boot is over /run/nologin keeps everybody but root out. "degraded" is good enough:
# some unit or other has no business in a container.
for (( second = 0; second < 120; second++ )); do
  state=$(docker exec "$container" systemctl is-system-running 2>&1)
  [[ $state == running || $state == degraded ]] && break
  sleep 1
done
echo "systemd: $state after $second s"
docker exec "$container" systemctl --failed --no-legend --no-pager
if [[ $state != running && $state != degraded ]]; then
  echo 'FAIL  systemd starts in the container'
  { echo "state: $state"
    docker exec "$container" systemctl list-jobs --no-pager
    docker logs --tail 20 "$container"; } 2>&1 | sed 's/^/     /'
  exit 1
fi

# Red Hat's free repositories have no mkfs.ext4.
truncate -s 16M "$work/disk" && mkfs.ext4 -q "$work/disk" && docker cp --quiet "$work/disk" "$container:/disk" || exit 1

docker exec --env AIOPS_DISPOSABLE_MACHINE=yes --env AIOPS_TEST_DISK=/disk "$container" \
  bash /repo/deploy/linux/tests/run-installer-tests.sh
