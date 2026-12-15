#!/usr/bin/env bash
# Deterministic instruction-count benchmark harness using valgrind --tool=callgrind.
# Inspired by csharpc's deterministic Ir-count benchmarking methodology.
set -euo pipefail

ROOT="$(cd "$(dirname "$0")/.." && pwd)"
CLI="${NETCRANE_CLI:-$ROOT/src/NetCrane.Cli/bin/Release/net10.0/netcrane}"

if ! command -v valgrind >/dev/null 2>&1; then
  echo "valgrind not installed; install with: sudo apt-get install -y valgrind" >&2
  exit 1
fi

if [[ ! -x "$CLI" ]]; then
  dotnet build "$ROOT/src/NetCrane.Cli/NetCrane.Cli.csproj" -c Release -v quiet
fi

TMPDIR="$(mktemp -d)"
trap 'rm -rf "$TMPDIR"' EXIT

measure_ir() {
  local name="$1"
  local src="$2"
  local gc="${3:-netwasmgen}"
  shift 3
  local out="$TMPDIR/$name"
  local cg="$TMPDIR/$name.callgrind"

  "$CLI" "$src" --gc "$gc" -o "$out" >/dev/null
  valgrind --tool=callgrind --callgrind-out-file="$cg" "$out" "$@" >/dev/null 2>&1
  local ir
  ir="$(grep -E '^summary:' "$cg" | awk '{print $2}')"
  printf "%-14s (%-10s): %15s Ir\n" "$name" "$gc" "$ir"
}

cat > "$TMPDIR/ret42.cs" <<'EOF'
class Program { static int Main() => 42; }
EOF

echo "=== Deterministic Instruction Counts (valgrind --tool=callgrind Ir) ==="
measure_ir "ret42"      "$TMPDIR/ret42.cs"                     netwasm
measure_ir "HelloWorld" "$ROOT/samples/HelloWorld/Program.cs"  netwasm
measure_ir "Features"   "$ROOT/samples/Features/Program.cs"    netwasmgen hello cranelift
