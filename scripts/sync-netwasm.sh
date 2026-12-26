#!/usr/bin/env bash
# Copyright (c) 2026 NetCrane contributors.
# SPDX-License-Identifier: MIT
#
# Selectively syncs NetCrane's vendored MIT / Apache-2.0 files from an upstream
# NetWasm tag or commit using 3-way merges against the baseline pinned in
# UPSTREAM_NETWASM.txt.
#
# Strict license boundary:
#   ALLOWS ONLY:
#     - src/NetWasm.CoreLib/**           -> corelib/NetWasm.CoreLib/       (MIT)
#     - src/NetWasm.Runtime/collector/** -> runtime/netwasm/collector/     (Apache-2.0 / MIT)
#     - existing vendored files directly under src/NetWasm.Runtime/*       (MIT)
#       EXCEPT native_runtime.c (heavily diverged for native threads/STW GC;
#       changes are reported for manual cherry-pick unless --include-native-runtime).
#   NEVER touches src/NetWasm.Compiler*, src/NetWasm.Sdk*, src/NetWasm.Toolchain*,
#   or WASI/JS host *.mjs files.
#
# Usage:
#   ./scripts/sync-netwasm.sh <target-tag-or-sha> [--repo <local-clone>] [--dry-run] [--include-native-runtime]

set -euo pipefail

repo_root="$(cd "$(dirname "${BASH_SOURCE[0]}")/.." && pwd)"
tracker_file="$repo_root/UPSTREAM_NETWASM.txt"

usage() {
    cat <<'EOF'
Usage:
  scripts/sync-netwasm.sh <target-ref> [options]

Options:
  --repo <path>              Use an existing local NetWasm git clone instead of cloning/fetching into /tmp
  --dry-run                  Print planned changes without modifying the working tree or UPSTREAM_NETWASM.txt
  --include-native-runtime   Also attempt a 3-way merge of runtime/netwasm/native_runtime.c (default: report only)
  -h, --help                 Show this help text

Example:
  ./scripts/sync-netwasm.sh v0.18.0
  ./scripts/sync-netwasm.sh v0.18.0 --repo ../NetWasm --dry-run
EOF
}

target_ref=""
local_repo=""
dry_run=0
include_native_runtime=0

while [ "$#" -gt 0 ]; do
    case "$1" in
        -h|--help)
            usage
            exit 0
            ;;
        --repo)
            shift
            [ "$#" -gt 0 ] || { echo "error: --repo requires a path" >&2; exit 2; }
            local_repo="$1"
            ;;
        --dry-run)
            dry_run=1
            ;;
        --include-native-runtime)
            include_native_runtime=1
            ;;
        -*)
            echo "error: unknown option '$1'" >&2
            usage >&2
            exit 2
            ;;
        *)
            if [ -n "$target_ref" ]; then
                echo "error: multiple target refs given ('$target_ref' and '$1')" >&2
                exit 2
            fi
            target_ref="$1"
            ;;
    esac
    shift
done

if [ -z "$target_ref" ]; then
    usage >&2
    exit 2
fi

if [ ! -f "$tracker_file" ]; then
    echo "error: missing $tracker_file" >&2
    exit 1
fi

# Parse UPSTREAM_REPO / UPSTREAM_TAG / UPSTREAM_COMMIT without executing arbitrary shell.
UPSTREAM_REPO=""
UPSTREAM_TAG=""
UPSTREAM_COMMIT=""
while IFS='=' read -r k v; do
    case "$k" in
        UPSTREAM_REPO)   UPSTREAM_REPO="$v" ;;
        UPSTREAM_TAG)    UPSTREAM_TAG="$v" ;;
        UPSTREAM_COMMIT) UPSTREAM_COMMIT="$v" ;;
    esac
done < <(grep -E '^(UPSTREAM_REPO|UPSTREAM_TAG|UPSTREAM_COMMIT)=' "$tracker_file")

if [ -z "$UPSTREAM_REPO" ] || [ -z "$UPSTREAM_COMMIT" ]; then
    echo "error: UPSTREAM_REPO and UPSTREAM_COMMIT must be set in $tracker_file" >&2
    exit 1
fi

# Locate or prepare upstream git clone.
if [ -n "$local_repo" ]; then
    upstream_git="$(cd "$local_repo" && pwd)"
    if [ ! -d "$upstream_git/.git" ]; then
        echo "error: '$upstream_git' is not a git repository" >&2
        exit 1
    fi
else
    upstream_git="${TMPDIR:-/tmp}/netcrane-upstream-netwasm"
    if [ ! -d "$upstream_git/.git" ]; then
        echo "Cloning $UPSTREAM_REPO into $upstream_git..."
        git clone --filter=blob:none "$UPSTREAM_REPO" "$upstream_git"
    fi
    echo "Fetching latest tags and commits from upstream..."
    git -C "$upstream_git" fetch origin --tags --prune
fi

base_sha="$(git -C "$upstream_git" rev-parse --verify "${UPSTREAM_COMMIT}^{commit}" 2>/dev/null || true)"
if [ -z "$base_sha" ]; then
    echo "Fetching missing base commit $UPSTREAM_COMMIT..."
    git -C "$upstream_git" fetch origin --tags
    base_sha="$(git -C "$upstream_git" rev-parse --verify "${UPSTREAM_COMMIT}^{commit}")"
fi

target_sha="$(git -C "$upstream_git" rev-parse --verify "${target_ref}^{commit}" 2>/dev/null || true)"
if [ -z "$target_sha" ]; then
    echo "Fetching ref $target_ref from origin..."
    git -C "$upstream_git" fetch origin --tags
    target_sha="$(git -C "$upstream_git" rev-parse --verify "${target_ref}^{commit}")"
fi

if [ "$base_sha" = "$target_sha" ]; then
    echo "Already synced to $target_ref ($target_sha). Nothing to do."
    exit 0
fi

echo "Syncing NetCrane vendored MIT/Apache-2.0 files from NetWasm:"
echo "  Base:   ${UPSTREAM_TAG:-<untagged>} ($base_sha)"
echo "  Target: $target_ref ($target_sha)"
if [ "$dry_run" -eq 1 ]; then
    echo "  Mode:   DRY RUN (no files will be modified)"
fi
echo ""

# Map an upstream path to its local destination if and only if it is in the strict allowlist.
# Returns 0 and echoes the relative destination path in NetCrane, or returns 1 to skip.
map_allowlisted_path() {
    local up="$1"
    case "$up" in
        src/NetWasm.CoreLib/*)
            local rel="${up#src/NetWasm.CoreLib/}"
            case "$rel" in
                bin/*|obj/*) return 1 ;;
            esac
            echo "corelib/NetWasm.CoreLib/$rel"
            return 0
            ;;
        src/NetWasm.Runtime/collector/*)
            local rel="${up#src/NetWasm.Runtime/collector/}"
            echo "runtime/netwasm/collector/$rel"
            return 0
            ;;
        src/NetWasm.Runtime/native_runtime.c)
            if [ "$include_native_runtime" -eq 1 ]; then
                echo "runtime/netwasm/native_runtime.c"
                return 0
            fi
            return 1
            ;;
        src/NetWasm.Runtime/*)
            # Only sync files directly under src/NetWasm.Runtime/ that NetCrane already vendors
            # (never pull Wasm-only .mjs host files, runtime_wasm_*, wasi-host, etc.).
            local rel="${up#src/NetWasm.Runtime/}"
            case "$rel" in
                */*|*.mjs|*.csproj) return 1 ;;
            esac
            if [ -f "$repo_root/runtime/netwasm/$rel" ]; then
                echo "runtime/netwasm/$rel"
                return 0
            fi
            return 1
            ;;
        *)
            return 1
            ;;
    esac
}

tmp_dir="$(mktemp -d)"
trap 'rm -rf "$tmp_dir"' EXIT

added=0
fast_forwarded=0
merged=0
deleted=0
conflicts=0
skipped_deleted=0
conflict_files=()
touched_corelib_files=()

# Collect changed files strictly within src/NetWasm.CoreLib and src/NetWasm.Runtime.
while IFS=$'\t' read -r status path1 path2; do
    [ -n "$status" ] || continue

    case "$status" in
        A)
            if dest_rel="$(map_allowlisted_path "$path1")"; then
                echo "  [ADD]    $dest_rel"
                added=$((added + 1))
                if [ "$dry_run" -eq 0 ]; then
                    mkdir -p "$(dirname "$repo_root/$dest_rel")"
                    git -C "$upstream_git" show "${target_sha}:${path1}" > "$repo_root/$dest_rel"
                    [[ "$dest_rel" == corelib/NetWasm.CoreLib/* ]] && touched_corelib_files+=("$dest_rel")
                fi
            fi
            ;;
        D)
            if dest_rel="$(map_allowlisted_path "$path1")"; then
                local_path="$repo_root/$dest_rel"
                if [ ! -f "$local_path" ]; then
                    continue
                fi
                git -C "$upstream_git" show "${base_sha}:${path1}" > "$tmp_dir/base"
                if cmp -s "$local_path" "$tmp_dir/base"; then
                    echo "  [DEL]    $dest_rel"
                    deleted=$((deleted + 1))
                    if [ "$dry_run" -eq 0 ]; then
                        rm -f "$local_path"
                    fi
                else
                    echo "  [WARN]   $dest_rel deleted upstream, but modified locally — keeping for manual review"
                    skipped_deleted=$((skipped_deleted + 1))
                fi
            fi
            ;;
        M)
            if dest_rel="$(map_allowlisted_path "$path1")"; then
                local_path="$repo_root/$dest_rel"
                if [ ! -f "$local_path" ]; then
                    echo "  [ADD*]   $dest_rel (missing locally; restoring from upstream)"
                    added=$((added + 1))
                    if [ "$dry_run" -eq 0 ]; then
                        mkdir -p "$(dirname "$local_path")"
                        git -C "$upstream_git" show "${target_sha}:${path1}" > "$local_path"
                        [[ "$dest_rel" == corelib/NetWasm.CoreLib/* ]] && touched_corelib_files+=("$dest_rel")
                    fi
                    continue
                fi
                git -C "$upstream_git" show "${base_sha}:${path1}" > "$tmp_dir/base"
                git -C "$upstream_git" show "${target_sha}:${path1}" > "$tmp_dir/target"
                if cmp -s "$local_path" "$tmp_dir/base"; then
                    echo "  [FF]     $dest_rel"
                    fast_forwarded=$((fast_forwarded + 1))
                    if [ "$dry_run" -eq 0 ]; then
                        cp "$tmp_dir/target" "$local_path"
                        [[ "$dest_rel" == corelib/NetWasm.CoreLib/* ]] && touched_corelib_files+=("$dest_rel")
                    fi
                else
                    if [ "$dry_run" -eq 1 ]; then
                        cp "$local_path" "$tmp_dir/local_try"
                        if git merge-file -q -L "NetCrane (local)" -L "NetWasm ($UPSTREAM_TAG)" -L "NetWasm ($target_ref)" "$tmp_dir/local_try" "$tmp_dir/base" "$tmp_dir/target"; then
                            echo "  [MERGE]  $dest_rel (clean 3-way merge)"
                            merged=$((merged + 1))
                        else
                            echo "  [CONFLICT] $dest_rel (3-way merge conflict)"
                            conflicts=$((conflicts + 1))
                            conflict_files+=("$dest_rel")
                        fi
                    else
                        if git merge-file -L "NetCrane (local)" -L "NetWasm ($UPSTREAM_TAG)" -L "NetWasm ($target_ref)" "$local_path" "$tmp_dir/base" "$tmp_dir/target"; then
                            echo "  [MERGE]  $dest_rel (clean 3-way merge)"
                            merged=$((merged + 1))
                        else
                            echo "  [CONFLICT] $dest_rel (3-way merge conflict — resolve markers)"
                            conflicts=$((conflicts + 1))
                            conflict_files+=("$dest_rel")
                        fi
                        [[ "$dest_rel" == corelib/NetWasm.CoreLib/* ]] && touched_corelib_files+=("$dest_rel")
                    fi
                fi
            fi
            ;;
        R*)
            # Treat rename as delete old + add/merge new when in allowlist.
            old_dest=""
            new_dest=""
            old_dest="$(map_allowlisted_path "$path1" || true)"
            new_dest="$(map_allowlisted_path "$path2" || true)"
            if [ -n "$old_dest" ] && [ -n "$new_dest" ]; then
                echo "  [REN]    $old_dest -> $new_dest"
                merged=$((merged + 1))
                if [ "$dry_run" -eq 0 ]; then
                    mkdir -p "$(dirname "$repo_root/$new_dest")"
                    if [ -f "$repo_root/$old_dest" ]; then
                        mv "$repo_root/$old_dest" "$repo_root/$new_dest"
                        git -C "$upstream_git" show "${base_sha}:${path1}" > "$tmp_dir/base"
                        git -C "$upstream_git" show "${target_sha}:${path2}" > "$tmp_dir/target"
                        if ! git merge-file -L "NetCrane (local)" -L "NetWasm ($UPSTREAM_TAG)" -L "NetWasm ($target_ref)" "$repo_root/$new_dest" "$tmp_dir/base" "$tmp_dir/target"; then
                            conflicts=$((conflicts + 1))
                            conflict_files+=("$new_dest")
                        fi
                    else
                        git -C "$upstream_git" show "${target_sha}:${path2}" > "$repo_root/$new_dest"
                    fi
                    [[ "$new_dest" == corelib/NetWasm.CoreLib/* ]] && touched_corelib_files+=("$new_dest")
                fi
            fi
            ;;
    esac
done < <(git -C "$upstream_git" diff --name-status --find-renames "${base_sha}..${target_sha}" -- src/NetWasm.CoreLib src/NetWasm.Runtime)

echo ""
echo "Summary: added=$added fast-forwarded=$fast_forwarded merged=$merged deleted=$deleted conflicts=$conflicts"

# Advisory check 1: scan synced CoreLib files for NetWasm's custom `safe` field modifier (rejected by stock Roslyn).
if [ "$dry_run" -eq 0 ] && [ "${#touched_corelib_files[@]}" -gt 0 ]; then
    safe_hits=""
    for rel in "${touched_corelib_files[@]}"; do
        if [[ "$rel" == *.cs ]] && [ -f "$repo_root/$rel" ]; then
            if grep -En '\b(public|private|internal|protected)[[:space:]]+safe[[:space:]]+' "$repo_root/$rel" >/dev/null 2>&1; then
                safe_hits+="$rel"$'\n'
            fi
        fi
    done
    if [ -n "$safe_hits" ]; then
        echo ""
        echo "WARNING: NetWasm custom 'safe' keyword detected in synced CoreLib files (stock Roslyn will reject):"
        printf '%s' "$safe_hits" | sed 's/^/  - /'
    fi
fi

# Advisory check 2: report upstream changes to native_runtime.c (cherry-pick manually to preserve multithreading/STW GC).
if [ "$include_native_runtime" -eq 0 ]; then
    nr_stat="$(git -C "$upstream_git" diff --stat "${base_sha}..${target_sha}" -- src/NetWasm.Runtime/native_runtime.c || true)"
    if [ -n "$nr_stat" ]; then
        echo ""
        echo "NOTE: src/NetWasm.Runtime/native_runtime.c changed upstream (skipped by default to preserve NetCrane threading/STW GC):"
        echo "$nr_stat" | sed 's/^/  /'
        echo "  Inspect with: git -C \"$upstream_git\" diff ${base_sha}..${target_sha} -- src/NetWasm.Runtime/native_runtime.c"
    fi
fi

# Advisory check 3: report upstream changes to THIRD-PARTY-NOTICES.TXT.
tp_stat="$(git -C "$upstream_git" diff --stat "${base_sha}..${target_sha}" -- THIRD-PARTY-NOTICES.TXT || true)"
if [ -n "$tp_stat" ]; then
    echo ""
    echo "NOTE: Upstream THIRD-PARTY-NOTICES.TXT changed — review and update NetCrane's THIRD-PARTY-NOTICES.TXT:"
    echo "$tp_stat" | sed 's/^/  /'
fi

if [ "$conflicts" -gt 0 ]; then
    echo ""
    echo "Resolve conflicts in the following files, then update UPSTREAM_NETWASM.txt to $target_ref ($target_sha):" >&2
    printf '  - %s\n' "${conflict_files[@]}" >&2
    exit 1
fi

if [ "$dry_run" -eq 0 ]; then
    cat > "$tracker_file" <<EOF
# Upstream NetWasm baseline synced into NetCrane's vendored MIT / Apache-2.0 files.
# Strictly allowlisted to src/NetWasm.CoreLib/ (MIT) and src/NetWasm.Runtime/collector/ (Apache-2.0 / MIT),
# plus non-diverged vendored runtime headers. Never pulls Community-licensed compiler/SDK/toolchain files.
# Updated automatically by scripts/sync-netwasm.sh.
UPSTREAM_REPO=$UPSTREAM_REPO
UPSTREAM_TAG=$target_ref
UPSTREAM_COMMIT=$target_sha
EOF
    echo ""
    echo "Updated $tracker_file -> $target_ref ($target_sha)."
    echo "Next: rebuild runtime & CoreLib, run 'dotnet test NetCrane.sln -c Release', './scripts/checksec.sh', and './scripts/size-check.sh'."
fi
