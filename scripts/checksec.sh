#!/usr/bin/env bash
# Verifies ELF hardening and default symbol stripping on Linux NetCrane binaries.
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
CLI="${NETCRANE_CLI:-$ROOT/src/NetCrane.Cli/bin/Release/net10.0/netcrane}"

if [[ ! -x "$CLI" ]]; then
  echo "Building NetCrane CLI..."
  dotnet build "$ROOT/src/NetCrane.Cli/NetCrane.Cli.csproj" -c Release -v quiet
fi

TMPDIR="$(mktemp -d)"
trap 'rm -rf "$TMPDIR"' EXIT

BIN="${1:-$TMPDIR/HelloWorld}"
if [[ $# -eq 0 ]]; then
  "$CLI" "$ROOT/samples/HelloWorld/Program.cs" -o "$BIN"
fi

if ! command -v readelf >/dev/null 2>&1; then
  echo "ERROR: readelf not found (install binutils)" >&2
  exit 1
fi

echo "=== ELF Hardening Check: $BIN ==="
HDR="$(readelf -h "$BIN")"
PHDR="$(readelf -lW "$BIN")"
DYN="$(readelf -d "$BIN")"
SECS="$(readelf -SW "$BIN")"

fail=0

if echo "$HDR" | grep -q "Type:.*DYN"; then
  echo "[PASS] PIE (ET_DYN)"
else
  echo "[FAIL] Not PIE (expected ET_DYN)" >&2
  fail=1
fi

if echo "$PHDR" | grep -E "GNU_STACK.*RW " >/dev/null && ! echo "$PHDR" | grep -E "GNU_STACK.*RWE" >/dev/null; then
  echo "[PASS] NX Stack (GNU_STACK RW)"
else
  echo "[FAIL] Executable stack detected!" >&2
  fail=1
fi

if echo "$PHDR" | grep -q "GNU_RELRO"; then
  echo "[PASS] RELRO (GNU_RELRO)"
else
  echo "[FAIL] Missing GNU_RELRO" >&2
  fail=1
fi

if echo "$DYN" | grep -qE "BIND_NOW|Flags_1:.*NOW"; then
  echo "[PASS] Full RELRO (BIND_NOW)"
else
  echo "[FAIL] Missing BIND_NOW (Full RELRO)" >&2
  fail=1
fi

if ! echo "$SECS" | grep -q "\.symtab"; then
  echo "[PASS] Stripped by default (no .symtab)"
else
  echo "[FAIL] Unstripped binary (.symtab present)" >&2
  fail=1
fi

exit "$fail"
