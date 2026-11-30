#!/usr/bin/env bash
# Takes the README's and the manual's pictures from the demo instance (tests/Backdafuckup.Demo): fictional data only.
#
#   scripts/screenshots.sh [--out <dir>] [name ...]
#
# Builds and starts the demo (PostgreSQL in a container, the server on localhost:9600), runs scripts/screenshots/shoot.py
# in the Playwright image and stops the demo again. Without names it takes every picture; --out defaults to
# docs/manual/images. Needs the .NET SDK and Docker. BDFU_DEMO_LOG=<file> keeps the demo's log.
set -euo pipefail

root="$(cd "$(dirname "$0")/.." && pwd)"
out="$root/docs/manual/images"
port="${BDFU_DEMO_PORT:-9600}"
image="mcr.microsoft.com/playwright/python:v1.49.1-noble"
names=()
while [ $# -gt 0 ]; do
  case "$1" in
    --out) out="$(mkdir -p "$2" && cd "$2" && pwd)"; shift 2 ;;
    *) names+=("$1"); shift ;;
  esac
done
mkdir -p "$out"

if ! command -v dotnet >/dev/null && [ -x "$HOME/.dotnet/dotnet" ]; then
  export DOTNET_ROOT="$HOME/.dotnet" PATH="$HOME/.dotnet:$PATH"
fi
export DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_NOLOGO=1

work="$(mktemp -d)"
ready="$work/ready"
log="$work/demo.log"
demo_pid=""
cleanup() {
  rm -f "$ready"
  [ -n "${BDFU_DEMO_LOG:-}" ] && [ -f "$log" ] && cp "$log" "$BDFU_DEMO_LOG"
  if [ -n "$demo_pid" ]; then
    # The demo stops when its ready file is gone; Ctrl+C semantics as a fallback.
    for _ in $(seq 1 20); do kill -0 "$demo_pid" 2>/dev/null || break; sleep 1; done
    kill -INT "$demo_pid" 2>/dev/null || true
    wait "$demo_pid" 2>/dev/null || true
  fi
  rm -rf "$work"
}
trap cleanup EXIT

echo "Building the demo instance…"
dotnet build "$root/tests/Backdafuckup.Demo" -v q -nologo >"$work/build.log" 2>&1 || { cat "$work/build.log"; exit 1; }

echo "Starting it on port $port…"
dotnet "$root/tests/Backdafuckup.Demo/bin/Debug/net10.0/Backdafuckup.Demo.dll" --port "$port" --ready-file "$ready" >"$log" 2>&1 &
demo_pid=$!
for _ in $(seq 1 180); do
  [ -f "$ready" ] && break
  if ! kill -0 "$demo_pid" 2>/dev/null; then tail -40 "$log"; echo "The demo instance stopped before it was ready."; exit 1; fi
  sleep 1
done
[ -f "$ready" ] || { tail -40 "$log"; echo "The demo instance was not ready after 3 minutes."; exit 1; }

echo "Taking the pictures into $out…"
docker run --rm --network host \
  -v "$root/scripts/screenshots:/scripts:ro" \
  -v "$out:/out" \
  --user "$(id -u):$(id -g)" -e HOME=/tmp \
  "$image" \
  bash -c 'pip install -q --user --break-system-packages playwright==1.49.1 pillow==11.0.0 >/dev/null 2>&1; python3 /scripts/shoot.py "$0" /out "$@"' \
  "http://localhost:$port" "${names[@]}"
echo "Done."
