#!/usr/bin/env bash
# Self-contained tests for baseline-build.cs: worktree locking and heavy-build slots, restore-skip
# decisions, scoped-build bookkeeping, artifact relocation, and the wrapper's choice of dotnet host. Uses a temporary state root and fake repos with a fake build.sh,
# so it never touches ~/.dotnet-runtime and runs in about a minute.
#
#   .github/skills/baseline-build/test-baseline-build.sh [filter]
set -uo pipefail

TOOL="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)/baseline-build.sh"
FILTER="${1:-}"
T="$(mktemp -d "${TMPDIR:-/tmp}/bbtest.XXXXXX")"
T="$(cd "$T" && pwd -P)"
trap '[[ -n "${KEEP:-}" ]] || rm -rf "$T"' EXIT

export BASELINE_BUILD_ROOT="$T/root" BASELINE_BUILD_REFRESH_HOURS=0 NUGET_PACKAGES="$T/packages"
unset BASELINE_BUILD_SLOT_HELD BASELINE_BUILD_SLOTS

pass=0 fail=0
ok() { echo "  ok: $*"; pass=$((pass + 1)); }
bad() { echo "  FAIL: $*"; sed "s|^|    |" "$T/last.log" | tail -5; fail=$((fail + 1)); }
check() { if eval "$2"; then ok "$1"; else bad "$1"; fi; }
want() { [[ -z "$FILTER" || "$1" == *"$FILTER"* ]]; }

# A fake worktree. Its build.sh records each call, tracks how many builds run concurrently in this
# worktree and machine-wide, and on -restore writes NuGet-like restore outputs and a package.
make_repo() {
    local wt="$1"
    mkdir -p "$wt/.dotnet/sdk/9.9.9" "$wt/src/lib"
    git -C "$wt" init -q -b main
    cat > "$wt/global.json" <<'EOF'
{ "sdk": { "version": "9.9.9" } }
EOF
    echo "<Project />" > "$wt/Directory.Build.props"
    echo "<Project />" > "$wt/src/lib/lib.csproj"
    echo "class A {}" > "$wt/src/lib/A.cs"
    printf 'artifacts/\n.dotnet/\n' > "$wt/.gitignore"
    cat > "$wt/build.sh" <<'EOF'
#!/usr/bin/env bash
wt="$(cd "$(dirname "$0")" && pwd -P)"
mkdir -p "$wt/artifacts" "$wt/.dotnet/sdk/9.9.9"
echo "$*" >> "$wt/artifacts/calls.log"
echo "env=${DOTNET_ROOT:-unset}:${DOTNET_ROOT_ARM64:-unset}:${DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR:-unset}" >> "$wt/artifacts/dotnet-env.log"
mkdir -p "$wt/artifacts/.inflight" "$FAKE_GLOBAL_INFLIGHT"
touch "$wt/artifacts/.inflight/$$" "$FAKE_GLOBAL_INFLIGHT/$$"
echo "$(ls "$wt/artifacts/.inflight" | wc -l) $(ls "$FAKE_GLOBAL_INFLIGHT" | wc -l)" >> "$wt/artifacts/concurrency.log"
if [[ " $* " == *" -restore "* ]]; then
    pkg="$NUGET_PACKAGES/foo/1.0.0"
    mkdir -p "$pkg" "$wt/artifacts/obj/lib" "$wt/artifacts/toolset"
    touch "$pkg/foo.1.0.0.nupkg" "$pkg/foo.1.0.0.nupkg.sha512"
    echo '{}' > "$wt/artifacts/obj/lib/project.assets.json"
    printf '{"version":2,"success":true,"expectedPackageFiles":["%s"]}' "$pkg/foo.1.0.0.nupkg.sha512" > "$wt/artifacts/obj/lib/project.nuget.cache"
    [[ -n "${FAKE_EDIT_DURING_RESTORE:-}" ]] && echo "<!-- edited -->" >> "$wt/Directory.Build.props"
fi
if [[ -n "${FAKE_BINLOG:-}" ]]; then
    mkdir -p "$wt/artifacts/log/Release" && echo fake > "$wt/artifacts/log/Release/Build.binlog"
fi
sleep "${FAKE_SLEEP:-0}"
rm -f "$wt/artifacts/.inflight/$$" "$FAKE_GLOBAL_INFLIGHT/$$"
exit "${FAKE_EXIT:-0}"
EOF
    chmod +x "$wt/build.sh"
    git -C "$wt" add -A && git -C "$wt" -c user.name=t -c user.email=t@t commit -qm init
}

export FAKE_GLOBAL_INFLIGHT="$T/inflight"
bb() { local wt="$1" cmd="$2"; shift 2; (cd "$wt" && "$TOOL" "$cmd" --no-refresh "$@"); }
build() { local wt="$1"; shift; bb "$wt" build-worktree "$@" -- -subset fake > "$T/last.log" 2>&1; }
restored() { [[ "$(tail -1 "$1/artifacts/calls.log")" == *-restore* ]]; }
max_col() { awk -v c="$2" 'BEGIN{m=0} $c>m{m=$c} END{print m}' "$1"; }

echo "compiling..."
"$TOOL" status > "$T/compile.log" 2>&1 || { cat "$T/compile.log"; exit 1; }

if want restore; then
    echo "restore decisions"
    R="$T/r"; make_repo "$R"
    build "$R"; check "first build restores" 'restored "$R"'
    build "$R"; check "unchanged build skips restore" '! restored "$R"'
    echo "class A { int x; }" > "$R/src/lib/A.cs"
    build "$R"; check "editing a .cs file skips restore" '! restored "$R"'
    mkdir -p "$R/.github/agents" "$R/docs"; echo x > "$R/.github/agents/a.md"; echo x > "$R/docs/d.md"; echo x > "$R/README.md"
    git -C "$R" add -A > /dev/null
    build "$R"; check "adding .github, docs and top-level markdown files skips restore" '! restored "$R"'
    git -C "$R" rm -rqf .github docs README.md
    build "$R"; check "...and so does removing them" '! restored "$R"'
    echo "class B {}" > "$R/src/lib/B.cs"
    build "$R"; check "adding a .cs file restores" 'restored "$R"'
    build "$R"; check "...and then skips again" '! restored "$R"'
    echo "<Project><PropertyGroup /></Project>" > "$R/src/lib/lib.csproj"
    build "$R"; check "editing a .csproj restores" 'restored "$R"'
    echo "<Project />" > "$R/Directory.Build.local.props"; echo "Directory.Build.local.props" >> "$R/.git/info/exclude"
    build "$R"; check "adding an ignored props file restores" 'restored "$R"'
    FAKE_ENV_CHANGE=1 build "$R"; check "an environment change restores" 'restored "$R"'
    FAKE_ENV_CHANGE=1 build "$R"; check "...and then skips again" '! restored "$R"'
    build "$R"; check "removing the variable restores" 'restored "$R"'
    DOTNET_ROOT=/bad/root DOTNET_ROOT_ARM64=/bad/arm64 DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR=/bad/cli build "$R"
    check "host DOTNET_ROOT* variables do not trigger restore" '! restored "$R"'
    check "host DOTNET_ROOT* variables are scrubbed from child build.sh" '[[ "$(tail -1 "$R/artifacts/dotnet-env.log")" == "env=unset:unset:unset" ]]'
    touch -t 202001010000 "$R/artifacts/obj/lib/project.assets.json"
    build "$R"; check "a rewritten project.assets.json restores" 'restored "$R"'
    rm "$R/artifacts/obj/lib/project.assets.json"
    build "$R"; check "a deleted project.assets.json restores" 'restored "$R"'
    rm "$NUGET_PACKAGES/foo/1.0.0/foo.1.0.0.nupkg.sha512"
    build "$R"; check "a missing package restores" 'restored "$R"'
    touch "$R/.dotnet/sdk/9.9.9/new.dll"
    build "$R"; check "an SDK change restores" 'restored "$R"'
    bb "$R" build-worktree -- -subset other > "$T/last.log" 2>&1; check "different build args restore" 'restored "$R"'
    build "$R"; check "restoring with other args invalidates the first record" 'restored "$R"'
    FAKE_EDIT_DURING_RESTORE=1 build "$R" --restore
    check "inputs edited during restore are not recorded" 'grep -q "not recording restore state" "$T/last.log"'
    build "$R"; check "...so the next build restores" 'restored "$R"'
    FAKE_EXIT=1 build "$R" --restore
    build "$R"; check "a failed restore is not recorded" 'restored "$R"'
    n=$(wc -l < "$R/artifacts/calls.log")
    bb "$R" build-worktree --dry-run -- -subset fake > "$T/last.log" 2>&1
    check "--dry-run reports the decision without building" 'grep -q "skipping restore" "$T/last.log" && [[ $(wc -l < "$R/artifacts/calls.log") -eq $n ]]'
    build "$R" --no-restore; check "--no-restore skips restore" '! restored "$R"'
    rm -rf "$R/.dotnet/sdk/9.9.9"
    build "$R"; check "a missing SDK restores (fails closed)" 'restored "$R"'
fi

if want scope; then
    echo "scoped builds"
    S="$T/s"; make_repo "$S"
    calls() { wc -l < "$S/artifacts/calls.log"; }
    sb() { bb "$S" build-worktree "$@" > "$T/last.log" 2>&1; }
    sb; check "a full build without a binary log is not recorded" 'grep -q "produced no binary log" "$T/last.log"'
    sb --dry-run; check "...so the next build is full" 'grep -q "full build: there is no record" "$T/last.log"'
    echo "class A { int y; }" > "$S/src/lib/A.cs"
    export FAKE_BINLOG=1
    sb; check "a full build with a binary log is recorded" 'grep -q "recorded the full build" "$T/last.log"'
    n=$(calls)
    sb; check "no changes since the full build skips build.sh" 'grep -q "no files changed" "$T/last.log" && [[ $(calls) -eq $n ]]'
    echo "class A { int z; }" > "$S/src/lib/A.cs"; echo "class A { int y; }" > "$S/src/lib/A.cs"
    sb --dry-run; check "a file dirty during the full build and edited back is unchanged" 'grep -q "no files changed" "$T/last.log"'
    git -C "$S" -c user.name=t -c user.email=t@t commit -qam edit
    sb --dry-run; check "committing an already built edit is unchanged" 'grep -q "no files changed" "$T/last.log"'
    mkdir -p "$S/.github/agents" "$S/docs"; echo x > "$S/.github/agents/a.md"; echo x > "$S/docs/d.md"; echo x > "$S/README.md"
    sb --dry-run; check ".github, docs and top-level markdown changes build nothing" 'grep -q "no files changed" "$T/last.log"'
    rm -rf "$S/.github" "$S/docs" "$S/README.md"
    bb "$S" build-worktree -- -subset fake > "$T/last.log" 2>&1
    check "build.sh arguments build exactly what was asked" '[[ $(calls) -eq $((n + 1)) ]] && [[ "$(tail -1 "$S/artifacts/calls.log")" == "-subset fake "* ]]'
    sb --dry-run; check "...and keep the full-build record" 'grep -q "no files changed" "$T/last.log"'
    sb --full; check "--full runs build.sh" '[[ $(calls) -eq $((n + 2)) ]]'
    echo "<Project />" > "$S/src/lib/new.props"
    sb --dry-run; check "an unreadable binary log falls back to a full build" 'grep -q "full build: cannot read the binary log" "$T/last.log"'
    rm "$S/src/lib/new.props"
    bb "$S" status > "$T/last.log" 2>&1; check "status reports the scope state" 'grep -q "full build" "$T/last.log"'
    unset FAKE_BINLOG
fi

if want lock; then
    echo "locking"
    A="$T/a"; B="$T/b"; make_repo "$A"; make_repo "$B"
    export FAKE_SLEEP=2
    rm -f "$A/artifacts/concurrency.log"
    build "$A" & build "$A" & build "$A" & wait
    check "builds in one worktree are serialized" '[[ $(max_col "$A/artifacts/concurrency.log" 1) -eq 1 && $(wc -l < "$A/artifacts/concurrency.log") -eq 3 ]]'

    rm -f "$A/artifacts/concurrency.log" "$B/artifacts/concurrency.log"
    BASELINE_BUILD_SLOTS=1 build "$A" & BASELINE_BUILD_SLOTS=1 build "$B" & wait
    check "one slot serializes builds across worktrees" '[[ $(cat "$A/artifacts/concurrency.log" "$B/artifacts/concurrency.log" | max_col /dev/stdin 2) -eq 1 ]]'

    rm -f "$A/artifacts/concurrency.log" "$B/artifacts/concurrency.log"
    BASELINE_BUILD_SLOTS=2 build "$A" & BASELINE_BUILD_SLOTS=2 build "$B" & wait
    check "two slots let two worktrees build concurrently" '[[ $(cat "$A/artifacts/concurrency.log" "$B/artifacts/concurrency.log" | max_col /dev/stdin 2) -eq 2 ]]'

    (cd "$A" && BASELINE_BUILD_SLOTS=1 "$TOOL" build-worktree --exec -- "$TOOL" build-worktree --no-refresh -- -subset fake > "$T/last.log" 2>&1)
    check "a build nested in --exec reuses the slot instead of deadlocking" '[[ $? -eq 0 ]]'

    (cd "$A" && BASELINE_BUILD_SLOTS=1 "$TOOL" build-worktree --exec -- sleep 4) &
    sleep 2
    start=$SECONDS; BASELINE_BUILD_SLOTS=1 build "$B"; waited=$((SECONDS - start)); wait
    check "a build waits for a slot held by --exec (waited ${waited}s)" '[[ $waited -ge 1 ]]'

    rm -f "$A/artifacts/concurrency.log"
    (cd "$A" && BASELINE_BUILD_SLOTS=4 "$TOOL" build-worktree --exec -- ./build.sh -subset exec > /dev/null 2>&1) &
    sleep 1
    BASELINE_BUILD_SLOTS=4 build "$A"; wait
    check "--exec holds the worktree lock, so a build in the same worktree waits" '[[ $(max_col "$A/artifacts/concurrency.log" 1) -eq 1 && $(wc -l < "$A/artifacts/concurrency.log") -eq 2 ]]'
    unset FAKE_SLEEP
fi

if want reloc; then
    echo "relocation"
    if ! command -v cmake > /dev/null || ! command -v ninja > /dev/null; then
        echo "  skipped: needs cmake and ninja"
    else
        O="$T/old-root"; N="$T/new-root-longer"
        mkdir -p "$O/src" "$O/shared"
        echo 'int util(void) { return 1; }' > "$O/shared/util.c"
        echo 'int util(void); int main(void) { return util() - 1; }' > "$O/src/main.c"
        cat > "$O/src/CMakeLists.txt" <<'EOF'
cmake_minimum_required(VERSION 3.20)
project(reloc C)
add_executable(hello main.c ${CMAKE_SOURCE_DIR}/../shared/util.c)
EOF
        cmake -S "$O/src" -B "$O/artifacts/obj/hello" -G Ninja > "$T/cmake.log" 2>&1 && ninja -C "$O/artifacts/obj/hello" >> "$T/cmake.log" 2>&1
        check "fixture builds" '[[ -x "$O/artifacts/obj/hello/hello" ]]'
        cp -Rp "$O" "$N"
        before=$(stat -f %m "$N/artifacts/obj/hello/build.ninja" 2>/dev/null || stat -c %Y "$N/artifacts/obj/hello/build.ninja")
        "$TOOL" relocate "$N/artifacts" "$O" "$N" > "$T/reloc.log" 2>&1
        check "relocate succeeds" '[[ $? -eq 0 ]]'
        after=$(stat -f %m "$N/artifacts/obj/hello/build.ninja" 2>/dev/null || stat -c %Y "$N/artifacts/obj/hello/build.ninja")
        check "rewritten files keep their mtime" '[[ "$before" == "$after" ]]'
        check "no references to the old root remain" '! grep -rqF "$O/" "$N/artifacts" --exclude=hello --exclude="*.o"'
        check "ninja has no work after relocation" 'ninja -C "$N/artifacts/obj/hello" -n -d explain 2>&1 | tee "$T/ninja.log" | grep -q "no work to do"'
        echo 'int util(void) { return 0; }' > "$N/shared/util.c"
        check "an edited source rebuilds at the new root" 'ninja -C "$N/artifacts/obj/hello" -n 2>&1 | grep -q util.c'
        ln -s "$O" "$T/sym-old"; cp -Rp "$O" "$T/real-new"; ln -s "$T/real-new" "$T/sym-new"
        "$TOOL" relocate "$T/sym-new/artifacts" "$T/sym-old" "$T/sym-new" > "$T/reloc-sym.log" 2>&1
        check "relocate canonicalizes symlinked old/new roots" 'ninja -C "$T/real-new/artifacts/obj/hello" -n -d explain 2>&1 | grep -q "no work to do"'
    fi
fi

if want seed; then
    echo "seed and snapshot scope"
    O="$T/origin"; make_repo "$O"
    git -C "$O" remote add origin "$O"
    git -C "$O" checkout -q --detach HEAD
    W1="$T/wt1"; git -C "$O" worktree add -q "$W1" -b feat1
    ln -s "$T/seed-root-real" "$T/seed-root-link"; mkdir -p "$T/seed-root-real"
    (cd "$W1" && FAKE_BINLOG=1 BASELINE_BUILD_ROOT="$T/seed-root-link" "$TOOL" update-main > "$T/last.log" 2>&1)
    check "update-main publishes snapshot under symlinked BASELINE_BUILD_ROOT" '[[ $? -eq 0 ]]'
    check "update-main records snapshot scope-state.json and full.binlog" 'ls "$T/seed-root-real"/snapshots/*/*/artifacts/obj/baseline-build/scope-state.json > /dev/null 2>&1'
    # Simulate a legacy snapshot that has Build.binlog under artifacts/log but no artifacts/obj/baseline-build yet.
    rm -rf "$T/seed-root-real"/snapshots/*/*/artifacts/obj/baseline-build
    (cd "$W1" && BASELINE_BUILD_ROOT="$T/seed-root-link" "$TOOL" seed-worktree --no-refresh > "$T/last.log" 2>&1)
    check "seed-worktree prints build-worktree hint" 'grep -q "baseline-build.sh build-worktree" "$T/last.log"'
    check "seed-worktree populates scope-state.json and full.binlog from legacy snapshot" '[[ -f "$W1/artifacts/obj/baseline-build/scope-state.json" && -f "$W1/artifacts/obj/baseline-build/full.binlog" ]]'
    rm -f "$W1/artifacts/calls.log"
    (cd "$W1" && BASELINE_BUILD_ROOT="$T/seed-root-link" "$TOOL" build-worktree --no-refresh > "$T/last.log" 2>&1)
    check "unchanged seeded worktree builds nothing without restoring" 'grep -q "no files changed" "$T/last.log" && [[ ! -f "$W1/artifacts/calls.log" ]]'
    env_out="$(cd "$W1" && DOTNET_ROOT=/bad/root DOTNET_ROOT_ARM64=/bad/arm64 BASELINE_BUILD_ROOT="$T/seed-root-link" "$TOOL" build-worktree --no-refresh --exec -- /bin/sh -c 'printf "%s:%s" "${DOTNET_ROOT:-unset}" "${DOTNET_ROOT_ARM64:-unset}"')"
    check "--exec inside a worktree scrubs DOTNET_ROOT*" '[[ "$env_out" == "unset:unset" ]]'
fi

if want wrapper; then
    echo "wrapper"
    W="$T/wrapper"; make_repo "$W"
    printf '#!/bin/sh\necho repo-local dotnet >&2; exit 42\n' > "$W/.dotnet/dotnet"; chmod +x "$W/.dotnet/dotnet"
    check "ignores a repo-local .dotnet first on PATH" '(cd "$W" && PATH="$W/.dotnet:$PATH" "$TOOL" status > "$T/wrapper.log" 2>&1)'
    rm -f "$BASELINE_BUILD_ROOT"/tool/v-*/dotnet
    check "recompiles without a repo-local .dotnet" '(cd "$W" && PATH="$W/.dotnet:$PATH" "$TOOL" status > "$T/wrapper.log" 2>&1)'
    check "records the compiling host" '! grep -q "$W/.dotnet" "$BASELINE_BUILD_ROOT"/tool/v-*/dotnet'
fi

echo "$pass passed, $fail failed"
[[ $fail -eq 0 ]]
