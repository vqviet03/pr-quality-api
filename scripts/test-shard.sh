#!/usr/bin/env bash
# Prints the `dotnet test --filter` for shard SHARD of TOTAL: whole test classes (they share a fixture), spread so every shard
# gets about the same time. A class weighs the seconds it took in CI (tests/test-times.txt, refreshed by
# scripts/test-times.sh), or 30 s when it is new. Prints nothing when the shard has no class; fails when no test is found
# at all (so a broken listing never skips the tests). Needs a built test project.
set -euo pipefail
shard=$1 total=$2
times=$(dirname "$0")/../tests/test-times.txt
classes=$(dotnet test --no-build --list-tests 2>/dev/null \
  | sed -n '/The following Tests are available:/,$p' | tail -n +2 \
  | sed -E 's/^[[:space:]]+//; s/\(.*//' | { grep -E '^PrQuality\.Tests\.' || true; } | sort -u \
  | awk -F. 'BEGIN{OFS="."} {NF--; print}' | sort -u)
if [ -z "$classes" ]; then echo "test-shard: no tests found" >&2; exit 1; fi
echo "$classes" | awk -v times="$times" '
  BEGIN { while ((getline line < times) > 0) if (line !~ /^#/) { split(line, f, " "); w[f[2]] = f[1] } }
  { n = split($0, p, "."); short = p[n]; print (short in w ? w[short] : 30), $0 }' \
  | sort -k1,1nr -k2,2 | awk -v s="$shard" -v t="$total" '
  { best = 0; for (i = 1; i < t; i++) if (load[i] < load[best]) best = i
    load[best] += $1
    if (best == s - 1) printf "%sFullyQualifiedName~%s.", (n++ ? "|" : ""), $2 }'
