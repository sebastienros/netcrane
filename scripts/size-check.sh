#!/usr/bin/env bash
# Enforces binary-size regression budgets on Linux NetCrane outputs.
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
CLI="${NETCRANE_CLI:-$ROOT/src/NetCrane.Cli/bin/Release/net10.0/netcrane}"

if [[ ! -x "$CLI" ]]; then
  dotnet build "$ROOT/src/NetCrane.Cli/NetCrane.Cli.csproj" -c Release -v quiet
fi

TMPDIR="$(mktemp -d)"
trap 'rm -rf "$TMPDIR"' EXIT

cat > "$TMPDIR/ret42.cs" <<'EOF'
class Program { static int Main() => 42; }
EOF

cat > "$TMPDIR/hello_min.cs" <<'EOF'
using System;
class Program { static void Main() => Console.WriteLine("Hello World!"); }
EOF

check_size() {
  local name="$1"
  local src="$2"
  local max_bytes="$3"
  local gc="${4:-netwasm}"
  local out="$TMPDIR/$name"

  "$CLI" "$src" --gc "$gc" -o "$out" >/dev/null
  local sz
  sz="$(stat -c%s "$out" 2>/dev/null || stat -f%z "$out")"
  if (( sz <= max_bytes )); then
    printf "[PASS] %-14s %9d B  (budget: <= %d B)\n" "$name" "$sz" "$max_bytes"
  else
    printf "[FAIL] %-14s %9d B  EXCEEDS budget %d B!\n" "$name" "$sz" "$max_bytes" >&2
    return 1
  fi
}

echo "=== NetCrane Binary Size Regression Budgets ==="
fail=0
check_size "ret42"      "$TMPDIR/ret42.cs"                     65536  netwasm    || fail=1
check_size "hello_min"  "$TMPDIR/hello_min.cs"                 409600 netwasm    || fail=1
check_size "HelloWorld" "$ROOT/samples/HelloWorld/Program.cs"  491520 netwasm    || fail=1
check_size "Benchmarks" "$ROOT/samples/Benchmarks/Program.cs"  716800 netwasmgen || fail=1
exit "$fail"
