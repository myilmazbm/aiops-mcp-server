# A server of one distribution for the tests of the Linux role: its image, and the packages that
# the image lacks but a server has. The ci workflow lists the images.
#
#   docker build --build-arg IMAGE=registry.access.redhat.com/ubi9-init --tag server deploy/linux/tests

ARG IMAGE
FROM $IMAGE

# UBI brings coreutils-single, one program for all commands; RHEL installs the package replaced
# here. SUSE has logger and lsblk in util-linux-systemd.
RUN set -e; \
    if command -v apt-get; then \
      export DEBIAN_FRONTEND=noninteractive; \
      apt-get update; \
      apt-get install --yes --no-install-recommends systemd libpam-systemd dbus \
        openssh-server openssh-client iproute2 procps hostname diffutils findutils python3; \
    elif command -v zypper; then \
      zypper --non-interactive install --no-recommends systemd util-linux-systemd \
        openssh-server openssh-clients iproute2 procps hostname diffutils findutils gawk python3; \
    else \
      packages='systemd util-linux openssh-server openssh-clients iproute procps-ng hostname diffutils findutils coreutils python3'; \
      if command -v dnf; then dnf --assumeyes install --allowerasing $packages; else yum --assumeyes install $packages; fi; \
    fi

# The container runs privileged, so what sets up devices and the kernel would do it to the
# machine outside. The rest waits for a terminal that is not there. The login manager, which the
# init images of Red Hat switch off, belongs to every server: it keeps processes of an account
# alive after its last session, and the uninstaller has to cope with that.
RUN systemctl mask systemd-udevd.service systemd-udev-trigger.service systemd-modules-load.service \
      systemd-sysctl.service systemd-binfmt.service proc-sys-fs-binfmt_misc.automount \
      systemd-firstboot.service getty.target console-getty.service && \
    systemctl unmask systemd-logind.service

# For run-tests.sh: a tool that is missing now is a package missing above.
ENV container=docker AIOPS_ALL_TOOLS=yes
CMD ["/usr/lib/systemd/systemd"]
