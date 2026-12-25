#!/usr/bin/env bash
# One clipboard round trip in your real session. Saves the clipboard first and puts it back afterwards.
# Does nothing when the clipboard holds something that cannot be put back exactly.
set -euo pipefail
cd "$(dirname "$0")/.."
types=$(wl-paste --list-types 2>/dev/null || true)
if grep -qx x-kde-passwordManagerHint <<< "$types"; then echo "The clipboard holds a password; not touching it."; exit 1; fi
if [ -n "$types" ] && grep -qvE '^(text/plain.*|UTF8_STRING|TEXT|STRING|COMPOUND_TEXT|chromium/.*)$' <<< "$types"; then
    echo "The clipboard holds more than plain text; not touching it."; exit 1
fi
mkdir -p TestResults; umask 077; saved=$(mktemp); trap 'rm -f "$saved"' EXIT
[ -z "$types" ] || wl-paste --no-newline --type 'text/plain;charset=utf-8' > "$saved"
code=0
WIREMOTE_REAL_CLIPBOARD=saved timeout 40 server.tests/bin/Debug/net10.0/Wiremote.Tests -noLogo -noColor \
    -method 'Wiremote.Tests.DesktopClipboardTests.A_round_trip_through_the_server' > TestResults/real-clipboard.log || code=$?; grep -E "Total" TestResults/real-clipboard.log || true
if [ -z "$types" ]; then wl-copy --clear; else
    wl-copy --type 'text/plain;charset=utf-8' < "$saved"; sleep 0.3
    [ "$(wl-paste --no-newline | sha256sum)" = "$(sha256sum < "$saved")" ] && echo "Your clipboard is back as it was."
fi
exit $code
