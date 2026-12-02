#!/usr/bin/env bash
# Builds and runs the tests with bounded CPU and memory, so that the machine stays usable while they run.
#
#   scripts/test.sh                                                    # the whole solution
#   scripts/test.sh --filter-not-trait "Category=Integration"          # unit tests only
#   scripts/test.sh --project tests/Backdafuckup.Server.Tests --filter-class "*EngineIntegrationTests"
#
# Arguments go to `dotnet test`; without --project or --solution it runs the whole solution.
#
# Limits, from the environment:
#   BDFU_TEST_CPUS     cores the build and the tests may use (default: half of the cores, at most 6)
#   BDFU_TEST_MODULES  test projects that run at the same time (default: 2)
#   BDFU_TEST_HEAP_GB  managed heap of each .NET process in GB (default: 4). A test process that needs more fails
#                      with an OutOfMemoryException instead of pushing the machine into swap.
#
# Everything runs at the lowest CPU and I/O priority. The containers the integration tests start (PostgreSQL,
# SQL Server) run under Docker and are outside these limits.
set -euo pipefail
cd "$(dirname "$0")/.."

dotnet=dotnet
if ! command -v dotnet >/dev/null && [ -x "$HOME/.dotnet/dotnet" ]; then
  dotnet=$HOME/.dotnet/dotnet
  export DOTNET_ROOT=$HOME/.dotnet
fi

cores=$(nproc)
half=$(( cores / 2 ))
cpus=${BDFU_TEST_CPUS:-$(( half < 1 ? 1 : (half > 6 ? 6 : half) ))}
modules=${BDFU_TEST_MODULES:-2}
heap_gb=${BDFU_TEST_HEAP_GB:-4}
if (( cpus < 1 || cpus > cores )); then
  echo "BDFU_TEST_CPUS=$cpus: this machine has $cores cores" >&2
  exit 2
fi

# The runtime, MSBuild and xUnit size their thread pools, GC heaps, build nodes and parallel test threads from the
# processor count, so one value bounds all of them; the affinity holds it to that many cores.
export DOTNET_PROCESSOR_COUNT=$cpus
export DOTNET_GCHeapHardLimit=$(printf '0x%x' $(( heap_gb * 1024 * 1024 * 1024 )))
# Fresh build nodes that end with the build, instead of nodes left running from an earlier build without limits.
export MSBUILDDISABLENODEREUSE=1

target=(--solution backdafuckup.slnx)
for arg in "$@"; do
  case $arg in --project|--project=*|--solution|--solution=*) target=() ;; esac
done

echo "tests on $cpus of $cores cores, $modules test projects at a time, at most ${heap_gb} GB managed heap per process" >&2
exec taskset -c "0-$(( cpus - 1 ))" nice -n 19 ionice -c 3 \
  "$dotnet" test "${target[@]}" --max-parallel-test-modules "$modules" "$@"
