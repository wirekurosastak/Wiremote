#!/usr/bin/env bash
# Runs a command inside a hidden KDE Wayland session (with Xwayland) that is cut off from the real desktop:
# own /tmp, own runtime folder, own D-Bus and no network. Tests that send input or use the clipboard run in here.
# Usage: tools/test-session.sh <command> [args...]
set -euo pipefail

if [ "${WIREMOTE_TEST_SESSION:-}" != inner ]; then
    # Files the command needs from /tmp can be passed in WIREMOTE_TEST_SHARE.
    share=()
    if [ -n "${WIREMOTE_TEST_SHARE:-}" ]; then share=(--bind "$WIREMOTE_TEST_SHARE" "$WIREMOTE_TEST_SHARE"); fi
    exec bwrap --dev-bind / / --tmpfs /tmp --tmpfs /run/user --dir "/run/user/$(id -u)" --chmod 0700 "/run/user/$(id -u)" \
        "${share[@]}" --unshare-net --unshare-pid --proc /proc --die-with-parent \
        --setenv WIREMOTE_TEST_SESSION inner --setenv XDG_RUNTIME_DIR "/run/user/$(id -u)" \
        --setenv XDG_CONFIG_HOME /tmp/config --setenv XDG_CACHE_HOME /tmp/cache --setenv XDG_DATA_HOME /tmp/data --setenv XDG_STATE_HOME /tmp/state \
        --unsetenv DISPLAY --unsetenv WAYLAND_DISPLAY --unsetenv XAUTHORITY --unsetenv DBUS_SESSION_BUS_ADDRESS \
        dbus-run-session -- "$0" "$@"
fi

mkdir -p "$XDG_CONFIG_HOME" "$XDG_CACHE_HOME" "$XDG_DATA_HOME" "$XDG_STATE_HOME" /tmp/.X11-unix
chmod 1777 /tmp/.X11-unix
printf '[Xwayland]\nXwaylandEisNoPrompt=true\n' > "$XDG_CONFIG_HOME/kwinrc"
printf "[Layout]\nLayoutList=%s\nUse=true\n" "${WIREMOTE_TEST_LAYOUT:-hu}" > "$XDG_CONFIG_HOME/kxkbrc"
export LIBGL_ALWAYS_SOFTWARE=1 QT_LOGGING_RULES="${QT_LOGGING_RULES:-*.debug=false}"
# KWin tells its child the names of the displays it created.
exec kwin_wayland --virtual --width 1280 --height 800 --no-lockscreen --no-global-shortcuts --xwayland \
    --socket wayland-test --exit-with-session "$(printf '%q ' "$(dirname "$(readlink -f "$0")")/session-child.sh" "$@")" 2>/tmp/kwin.log
