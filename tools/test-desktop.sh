#!/usr/bin/env bash
# Runs the tests that need a real desktop, each group in its own hidden KDE session, side by side.
set -uo pipefail
cd "$(dirname "$0")/.."
dotnet build server.tests -v quiet -nologo -clp:NoSummary || exit 1
mkdir -p TestResults
pids=()
for filter in DesktopInputTests.Mouse_and_keyboard_reach_the_window DesktopInputTests.Text_is_typed_without_the_clipboard 'DesktopClipboardTests.*'; do
    class=${filter%.\*}
    (
        # KWin does not pass on the exit code, so the result is read from the log.
        timeout 80 tools/test-session.sh "$PWD/server.tests/bin/Debug/net10.0/Wiremote.Tests" -noLogo -noColor -method "Wiremote.Tests.$filter" > "TestResults/$class.log" 2>&1
        summary=$(grep -oE 'Total: [0-9]+.*' "TestResults/$class.log" | tail -1)
        if [[ "$summary" == *"Errors: 0, Failed: 0, Skipped: 0,"* ]]; then echo "ok      $class  $summary"; else echo "FAILED  $class  $summary"; exit 1; fi
    ) & pids+=($!)
done
code=0
for p in "${pids[@]}"; do wait "$p" || code=1; done
exit $code
