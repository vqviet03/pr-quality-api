#!/usr/bin/env bash
# Prints the `dotnet test --filter` for shard SHARD of TOTAL: whole test classes (they share a fixture), spread so every shard
# gets about the same work: a class weighs its distinct test methods (theory cases are cheap) plus 2 for its fixture.
# Prints nothing when the shard has no class; fails when no test is found at all (so a broken listing never skips the tests).
# Needs a built test project.
set -euo pipefail
shard=$1 total=$2
classes=$(dotnet test --no-build --list-tests 2>/dev/null \
  | sed -n '/The following Tests are available:/,$p' | tail -n +2 \
  | sed -E 's/^[[:space:]]+//; s/\(.*//' | { grep -E '^PrQuality\.Tests\.' || true; } | sort -u \
  | awk -F. 'BEGIN{OFS="."} {NF--; print}' | sort | uniq -c | awk '{print $1 + 2, $2}' | sort -k1,1nr -k2,2)
if [ -z "$classes" ]; then echo "test-shard: no tests found" >&2; exit 1; fi
echo "$classes" | awk -v s="$shard" -v t="$total" '
  { best = 0; for (i = 1; i < t; i++) if (load[i] < load[best]) best = i
    load[best] += $1
    if (best == s - 1) printf "%sFullyQualifiedName~%s.", (n++ ? "|" : ""), $2 }'
