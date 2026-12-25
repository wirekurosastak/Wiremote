#!/usr/bin/env bash
# Installs Wiremote for the current user on Linux. No root and no .NET SDK needed.
#
#   ./install.sh install     Install, or update to the files next to this script
#   ./install.sh update      Download the newest release and install it
#   ./install.sh uninstall   Remove the program and the service; keeps settings and paired devices
#
# Without a program next to it, "install" also downloads the newest release.
set -euo pipefail

REPO=wirekurosastak/Wiremote
ASSET=Wiremote-linux-x64
APP_DIR="$HOME/.local/lib/wiremote"
BIN="$HOME/.local/bin/wiremote"
UNIT_DIR="${XDG_CONFIG_HOME:-$HOME/.config}/systemd/user"
UNIT="$UNIT_DIR/wiremote.service"
HERE="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"

say() { echo "==> $*"; }
die() { echo "Error: $*" >&2; exit 1; }

[ "$(id -u)" -ne 0 ] || die "Run this as your normal user, not as root."
[ "$(uname -m)" = x86_64 ] || die "Only x86_64 is supported."

WORK=$(mktemp -d)
trap 'rm -rf "$WORK"' EXIT

download() { # sets PROGRAM
    command -v curl > /dev/null || die "curl is not installed."
    local url="https://github.com/$REPO/releases/latest/download"
    say "Downloading the newest release"
    curl -fL --proto '=https' --tlsv1.2 --progress-bar -o "$WORK/$ASSET" "$url/$ASSET" || die "The download failed."
    curl -fsL --proto '=https' --tlsv1.2 -o "$WORK/SHA256SUMS" "$url/SHA256SUMS" || die "The checksums could not be downloaded."
    check "$WORK"
    PROGRAM="$WORK/$ASSET"
}

check() { # folder with the program and SHA256SUMS
    grep -E " \*?$ASSET\$" "$1/SHA256SUMS" > "$WORK/expected" || die "SHA256SUMS does not list $ASSET."
    (cd "$1" && sha256sum --check --quiet --strict "$WORK/expected") || die "The checksum of $ASSET does not match."
}

install_program() {
    chmod +x "$PROGRAM"
    local version
    version=$("$PROGRAM" version) || die "The program does not run on this system."
    say "Installing Wiremote $version to $APP_DIR"
    mkdir -p "$APP_DIR" "$(dirname "$BIN")" "$UNIT_DIR"
    # A new file, renamed into place: works while the old version is running.
    install -m 755 "$PROGRAM" "$APP_DIR/.Wiremote.new"
    mv -f "$APP_DIR/.Wiremote.new" "$APP_DIR/Wiremote"
    ln -sfn "$APP_DIR/Wiremote" "$BIN"

    # The service that setup.sh of version 1.0 made ran the program from the source folder. Keep a copy, to go back.
    if [ -f "$UNIT" ] && ! grep -qF "$APP_DIR/Wiremote" "$UNIT"; then
        cp -n "$UNIT" "$UNIT.old"
        say "Kept the previous service file as $UNIT.old"
    fi
    cat > "$UNIT" <<EOF
[Unit]
Description=Wiremote - control this PC from your phone
Documentation=https://github.com/$REPO
StartLimitIntervalSec=0

[Service]
ExecStart="$APP_DIR/Wiremote" serve
Restart=always
RestartSec=3
# A crash dump could contain access tokens or clipboard text.
LimitCORE=0
KeyringMode=private
# More sandboxing is left out on purpose: commands you start from the phone inherit it, and it would break sudo, X11
# programs, or access to your files. See SECURITY.md.

[Install]
WantedBy=default.target
EOF
    systemctl --user daemon-reload
    systemctl --user enable --quiet wiremote.service
    systemctl --user restart wiremote.service
    # Start at boot, before anyone logs in, so that the PC can be reached after Wake-on-LAN.
    loginctl enable-linger 2> /dev/null || say "Could not turn on start at boot; Wiremote starts when you log in."
}

firewall_hint() {
    if command -v firewall-cmd > /dev/null && firewall-cmd --state &> /dev/null; then
        # Fedora Workstation opens these ports by default.
        firewall-cmd --query-port=8765/tcp &> /dev/null && return
        firewall-cmd --list-ports 2> /dev/null | tr ' ' '\n' | grep -qx '1025-65535/tcp' && return
        say "Your firewall may block Wiremote. To open it:"
        echo "      sudo firewall-cmd --permanent --add-port=8765/tcp --add-service=mdns && sudo firewall-cmd --reload"
    elif command -v ufw > /dev/null && systemctl is-active --quiet ufw 2> /dev/null; then
        say "Your firewall may block Wiremote. To open it:"
        echo "      sudo ufw allow 8765/tcp && sudo ufw allow 5353/udp"
    fi
}

finish() {
    for tool in pactl:pulseaudio-utils wl-copy:wl-clipboard; do
        command -v "${tool%%:*}" > /dev/null || say "Optional: install the package ${tool##*:} (volume and clipboard need it)."
    done
    firewall_hint
    sleep 1
    if systemctl --user is-active --quiet wiremote.service; then say "Wiremote is running."; else
        die "Wiremote did not start. See: journalctl --user -u wiremote -n 30"; fi
    case ":$PATH:" in *":$HOME/.local/bin:"*) local cmd=wiremote ;; *) local cmd="$BIN" ;; esac
    echo
    echo "Now pair your phone:   $cmd pair"
}

case "${1:-}" in
    install)
        if [ -f "$HERE/$ASSET" ]; then
            [ ! -f "$HERE/SHA256SUMS" ] || check "$HERE"
            PROGRAM="$HERE/$ASSET"
        elif [ -f "$HERE/dist/$ASSET" ]; then PROGRAM="$HERE/dist/$ASSET"
        else download; fi
        cp "$PROGRAM" "$WORK/program"; PROGRAM="$WORK/program"
        install_program; finish ;;
    update) download; install_program; finish ;;
    uninstall)
        systemctl --user disable --now wiremote.service 2> /dev/null || true
        rm -f "$UNIT" "$BIN" "$APP_DIR/Wiremote"
        rmdir "$APP_DIR" 2> /dev/null || true
        systemctl --user daemon-reload
        say "Wiremote is removed. These stay, in case you install it again:"
        echo "      ${XDG_CONFIG_HOME:-$HOME/.config}/wiremote  (settings and saved commands)"
        echo "      ${XDG_DATA_HOME:-$HOME/.local/share}/wiremote  (certificate and paired devices)"
        echo "      ${XDG_STATE_HOME:-$HOME/.local/state}/wiremote  (command log)" ;;
    *) sed -n '2,9s/^# \{0,1\}//p' "$0"; exit 2 ;;
esac
