#!/usr/bin/env bash
# Runs one benchmark config and writes results, the config and the machine description
# into experiments/results/<utc-time>-<commit>-<config>/.
#
# Usage: scripts/bench.sh experiments/configs/m0-empty.conf
set -euo pipefail

config=${1:?usage: scripts/bench.sh <config.conf>}
root=$(cd "$(dirname "$0")/.." && pwd)
cd "$root"

# shellcheck source=/dev/null
source "$config"

commit=$(git rev-parse --short HEAD)
dirty=false
if [[ -n $(git status --porcelain) ]]; then dirty=true; fi

name=$(basename "$config" .conf)
out="experiments/results/$(date -u +%Y%m%dT%H%M%SZ)-$commit-$name"
mkdir -p "$out"
cp "$config" "$out/config.conf"

json_escape() {
  local s=$1
  s=${s//\\/\\\\}
  s=${s//\"/\\\"}
  s=${s//$'\n'/\\n}
  printf '"%s"' "$s"
}

case $(uname -s) in
  Linux)
    cpu=$(lscpu | sed -n 's/^Model name: *//p')
    cores=$(nproc)
    caches=$(lscpu | grep -i 'cache' || true)
    governor=$(cat /sys/devices/system/cpu/cpu0/cpufreq/scaling_governor 2>/dev/null || echo unknown)
    no_turbo=$(cat /sys/devices/system/cpu/intel_pstate/no_turbo 2>/dev/null || echo unknown)
    ;;
  Darwin)
    cpu=$(sysctl -n machdep.cpu.brand_string)
    cores=$(sysctl -n hw.ncpu)
    caches=$(sysctl hw.l1dcachesize hw.l2cachesize hw.l3cachesize 2>/dev/null || true)
    governor=n/a
    no_turbo=n/a
    ;;
  *)
    cpu=unknown cores=unknown caches=unknown governor=unknown no_turbo=unknown
    ;;
esac

cat > "$out/env.json" <<EOF
{
  "commit": $(json_escape "$commit"),
  "dirty": $dirty,
  "date_utc": $(json_escape "$(date -u +%Y-%m-%dT%H:%M:%SZ)"),
  "os": $(json_escape "$(uname -srm)"),
  "cpu": $(json_escape "$cpu"),
  "cores": $(json_escape "$cores"),
  "caches": $(json_escape "$caches"),
  "cpufreq_governor": $(json_escape "$governor"),
  "no_turbo": $(json_escape "$no_turbo"),
  "dotnet_sdk": $(json_escape "$(dotnet --version)"),
  "dotnet_runtimes": $(json_escape "$(dotnet --list-runtimes | grep NETCore.App)"),
  "env_vars": $(json_escape "${ENV_VARS:-}")
}
EOF

runner=${RUNNER:-bdn}
if [[ $runner != bdn ]]; then
  # Standalone experiments run in this process, so ENV_VARS (KEY:VALUE) become real env vars.
  for kv in ${ENV_VARS:-}; do
    export "${kv%%:*}=${kv#*:}"
  done
  # shellcheck disable=SC2086
  dotnet run -c Release --project bench/Aster.Benchmarks -- "$runner" out="$out" ${RUNNER_ARGS:-${OVERLOAD_ARGS:-}} | tee "$out/$runner.log"
else
  # BenchmarkDotNet needs Release builds; it refuses to run Debug.
  # shellcheck disable=SC2086
  dotnet run -c Release --project bench/Aster.Benchmarks -- \
    --filter "$FILTER" \
    --launchCount "$LAUNCH_COUNT" --warmupCount "$WARMUP_COUNT" \
    --iterationCount "$ITERATION_COUNT" --iterationTime "$ITERATION_TIME" \
    ${ENV_VARS:+--envVars $ENV_VARS} \
    --exporters json --artifacts "$out/bdn" | tee "$out/bdn.log"
fi

if $dirty; then
  echo "warning: working tree was dirty, so $commit does not fully describe this run" >&2
fi
echo "results: $out"
