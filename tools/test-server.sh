#!/usr/bin/env bash
# Builds the server tests once, then runs every test class as its own process, side by side.
# Usage: tools/test-server.sh [class ...]   Results end up in TestResults/.
set -uo pipefail
cd "$(dirname "$0")/.."
dotnet build server.tests -v quiet -nologo -clp:NoSummary || exit 1
exe=server.tests/bin/Debug/net10.0/Wiremote.Tests
mkdir -p TestResults
classes=("$@")
if [ ${#classes[@]} -eq 0 ]; then
    mapfile -t classes < <(grep -rhoE '^public sealed (partial )?class [A-Za-z]+Tests' server.tests --include='*.cs' | awk '{print $NF}' | sort -u)
fi
run() {
    timeout "${WIREMOTE_TEST_TIMEOUT:-90}" "$exe" -noLogo -noColor -class "Wiremote.Tests.$1" > "TestResults/$1.log" 2>&1
    local code=$?
    if [ $code -eq 124 ]; then echo "TIMEOUT $1"; elif [ $code -ne 0 ]; then echo "FAILED  $1"; else echo "ok      $1  $(grep -oE 'Total: [0-9]+.*' "TestResults/$1.log" | tail -1)"; fi
    return $code
}
export -f run; export exe
printf '%s\n' "${classes[@]}" | xargs -P 6 -I{} bash -c 'run {}'
code=$?
[ $code -eq 0 ] && echo "All server tests passed." || echo "Some server tests failed; see TestResults/."
exit $((code != 0))
