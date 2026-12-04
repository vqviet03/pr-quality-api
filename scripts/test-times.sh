#!/usr/bin/env bash
# Rewrites tests/test-times.txt from the "single database" test jobs of a finished CI run (default: the latest on main),
# so scripts/test-shard.sh keeps shards balanced. Needs gh.
set -euo pipefail
repo=${GITHUB_REPOSITORY:-$(gh repo view --json nameWithOwner -q .nameWithOwner)}
run=${1:-$(gh api "repos/$repo/actions/runs?branch=main&status=success&per_page=1" --jq '.workflow_runs[0].id')}
out=$(dirname "$0")/../tests/test-times.txt
for job in $(gh api "repos/$repo/actions/runs/$run/jobs?per_page=100" --jq '.jobs[]|select(.name|contains("single"))|.id'); do
  gh api "repos/$repo/actions/jobs/$job/logs"
done | python3 -c '
import collections, re, sys
times = collections.Counter()
for line in sys.stdin:
    m = re.search(r"(?:Passed|Failed|Skipped) PrQuality\.Tests\.([A-Za-z0-9_]+)\.\S.*\[(.*)\]\s*$", line)
    if not m: continue
    for value, unit in re.findall(r"([\d.]+) (ms|s|m|h)", m.group(2)):
        times[m.group(1)] += float(value) * {"ms": .001, "s": 1, "m": 60, "h": 3600}[unit]
if not times: sys.exit("test-times: no test results in that run")
print("# Seconds each test class took in CI (sum of its tests), used by scripts/test-shard.sh to balance shards.")
print("# Refresh: scripts/test-times.sh <run id>. Classes missing here weigh 30 s.")
for name, seconds in sorted(times.items(), key=lambda x: (-x[1], x[0])): print(max(1, round(seconds)), name)
' > "$out"
echo "Wrote $(grep -vc '^#' "$out") classes to $out from run $run" >&2
