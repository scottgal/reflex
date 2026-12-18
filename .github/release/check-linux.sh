#!/usr/bin/env bash
# Inspect both installers without running any package scripts.
set -euo pipefail
prefix=$1
version=$2
case "$3" in
  linux-x64) deb=amd64; rpm=x86_64 ;;
  linux-arm64) deb=arm64; rpm=aarch64 ;;
  *) exit 2 ;;
esac
test "$(dpkg-deb -f "$prefix.deb" Package)" = reflex-proxy
test "$(dpkg-deb -f "$prefix.deb" Version)" = "$version"
test "$(dpkg-deb -f "$prefix.deb" Architecture)" = "$deb"
test "$(rpm -qp --queryformat '%{NAME} %{VERSION} %{ARCH}' "$prefix.rpm")" = "reflex-proxy $version $rpm"
test -z "$(rpm -qp --scripts "$prefix.rpm")"
work=$(mktemp -d)
trap 'rm -rf "$work"' EXIT
dpkg-deb -R "$prefix.deb" "$work/deb"
for hook in preinst postinst prerm postrm; do
  test ! -e "$work/deb/DEBIAN/$hook"
done
mkdir "$work/rpm"
rpm2cpio "$prefix.rpm" | (cd "$work/rpm" && cpio -idm --quiet)
for format in deb rpm; do
  root="$work/$format"
  test -x "$root/usr/bin/reflex-proxy"
  test -z "$(find "$root" -name '*.service' -print -quit)"
  for file in reflex-proxy LICENSE SECURITY.md; do
    cmp "stage/$file" "$root/opt/reflex-proxy/$file"
  done
  "$root/opt/reflex-proxy/reflex-proxy" --help
done
