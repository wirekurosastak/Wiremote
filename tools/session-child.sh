#!/usr/bin/env bash
# Started by KWin inside the test session. Refuses to run anywhere else.
[ "${WIREMOTE_TEST_SESSION:-}" = inner ] || { echo "Use tools/test-session.sh" >&2; exit 1; }
"$@"
echo $? > /tmp/exit-code
