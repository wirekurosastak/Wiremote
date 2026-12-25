#!/usr/bin/env bash
# Tests install.sh in a temporary home folder with stand-ins for systemctl, loginctl, curl and the program itself,
# so the real service is never touched.
set -euo pipefail
cd "$(dirname "$0")/.."
work=$(mktemp -d); trap 'rm -rf "$work"' EXIT
mkdir -p "$work"/{bin,home,release,download}
for t in systemctl loginctl; do printf '#!/bin/sh\necho "%s $*" >> "%s/calls"\n' $t "$work" > "$work/bin/$t"; done
printf '#!/bin/sh\nexit 1\n' > "$work/bin/firewall-cmd"
# Serves the "newest release" from a folder.
cat > "$work/bin/curl" <<EOF
#!/bin/bash
while [ \$# -gt 0 ]; do case "\$1" in -o) out=\$2; shift ;; https://*) url=\$1 ;; esac; shift; done
cp "$work/download/\${url##*/}" "\$out"
EOF
chmod +x "$work"/bin/*
program() { printf '#!/bin/sh\necho %s\n' "$2" > "$1/Wiremote-linux-x64"; (cd "$1" && sha256sum Wiremote-linux-x64 > SHA256SUMS); }
run() { env -i HOME="$work/home" PATH="$work/bin:/usr/bin:/bin" "$work/release/install.sh" "$@"; }
check() { eval "$2" || { echo "FAILED: $1"; cat "$work/out"; exit 1; }; echo "ok  $1"; }
cp install.sh "$work/release/"; program "$work/release" 1.1.0; program "$work/download" 1.2.0
home="$work/home"; unit="$home/.config/systemd/user/wiremote.service"
mkdir -p "$(dirname "$unit")"; echo "ExecStart=/old/Wiremote" > "$unit"

run install > "$work/out"
check "installs the program and a command" '[ "$("$home/.local/bin/wiremote" version)" = 1.1.0 ]'
check "keeps the file name KDE knows" '[ -x "$home/.local/lib/wiremote/Wiremote" ]'
check "writes the service and keeps the old one" 'grep -q "^ExecStart=\"$home/.local/lib/wiremote/Wiremote\" serve" "$unit" && grep -q /old/Wiremote "$unit.old"'
check "starts it" 'grep -q "systemctl --user restart wiremote.service" "$work/calls"'
if command -v systemd-analyze > /dev/null; then
    check "systemd accepts the service file" '! systemd-analyze --user verify "$unit" 2>&1 | grep -F wiremote.service'
fi
run update > "$work/out"
check "updates from a release" '[ "$("$home/.local/bin/wiremote" version)" = 1.2.0 ]'
echo tampered >> "$work/download/Wiremote-linux-x64"
check "refuses a download with a wrong checksum" '! run update > "$work/out" 2>&1 && [ "$("$home/.local/bin/wiremote" version)" = 1.2.0 ]'
echo tampered >> "$work/release/Wiremote-linux-x64"
check "refuses a local file with a wrong checksum" '! run install > "$work/out" 2>&1'
mkdir -p "$home/.config/wiremote"; echo '{}' > "$home/.config/wiremote/config.json"
run uninstall > "$work/out"
check "uninstalls but keeps the settings" '[ ! -e "$home/.local/bin/wiremote" ] && [ ! -e "$unit" ] && [ ! -e "$home/.local/lib/wiremote" ] && [ -f "$home/.config/wiremote/config.json" ]'
check "explains itself" '! run > "$work/out" && grep -q "install.sh update" "$work/out"'
