#!/usr/bin/env bash
# Waits for the CI run of the current commit and prints what failed.
set -uo pipefail
sha=$(git rev-parse HEAD)
for _ in $(seq 20); do
    run=$(gh run list --commit "$sha" --limit 1 --json databaseId -q '.[0].databaseId'); [ -n "$run" ] && break; sleep 3
done
[ -n "$run" ] || { echo "No CI run for $sha"; exit 1; }
gh run watch "$run" --exit-status --interval 10 > /dev/null; code=$?
gh run view "$run" --json jobs -q '.jobs[] | "\(.conclusion)\t\(.name)\t\(.databaseId)"' | while IFS=$'\t' read -r result name id; do
    echo "== $name: $result"
    gh api "repos/{owner}/{repo}/actions/jobs/$id/logs" 2>/dev/null | cut -c30- | grep -aE "Total:|tests passed|Some tests failed" | tail -2
    if [ "$result" != success ]; then gh api "repos/{owner}/{repo}/actions/jobs/$id/logs" 2>/dev/null | cut -c30- | grep -aE -A7 "\[FAIL\]|: error |##\[error\]|\[E\]" | cut -c1-300 | head -90; fi
done
exit $code
