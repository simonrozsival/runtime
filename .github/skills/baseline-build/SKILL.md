---
name: baseline-build
description: >
  Seed a dotnet/runtime worktree with prebuilt `artifacts/` from a shared, prebuilt `main`
  snapshot instead of doing a clean 30-60 minute baseline build. Designed for many agents working
  in parallel worktrees on one machine. USE FOR: creating a new worktree that needs a CoreCLR /
  libraries / host baseline, seeding an empty worktree before `./build.sh`, keeping the shared
  `main` snapshot fresh, building a seeded worktree with the worktree lock and heavy-build slots.
  The `chk` profile also covers the `src/tests` baseline. DO NOT USE FOR: Mono, WASM, mobile or
  Debug-runtime baselines, which have no snapshot profile; CCA or CI (no shared snapshots); or for
  deciding which build/test command to run (use build-and-test).
---

# Baseline build snapshots

A shared *builder* checkout (one per profile) builds `main` and publishes immutable snapshots of
its `artifacts/` and `.dotnet/` under `~/.dotnet-runtime/` (override with `BASELINE_BUILD_ROOT`).
Seeding a worktree:

1. Copies the snapshot with copy-on-write clones. This takes seconds and uses almost no disk on
   APFS, Btrfs, XFS or ReFS/Dev Drive.
2. Relocates it to the worktree path. This rewrites absolute paths, CMake object directories,
   and ninja log hashes and dependencies.
3. Rewrites path-dependent MSBuild hash caches (`*.CoreCompileInputs.cache`, `*.genbundle.cache`,
   the `*.assets.cache` settings hash) for the new root. Their inputs are recorded from the
   publish build's binlog. Each hash is recomputed for the snapshot root first and only replaced
   if it matches.
4. Retimes source files that are unchanged since the snapshot commit and rebuilds precompiled headers.

On macOS a seed takes about 30 seconds. After that, an incremental build only rebuilds what
differs. At the snapshot commit, the first build compiles nothing.

Build with `baseline-build.sh build-worktree` rather than `./build.sh` directly. It runs `./build.sh` with
the seeded profile's arguments while holding the worktree lock and a heavy-build slot (see
[Concurrency](#concurrency)), and adds `-build` to skip NuGet restore when that is provably safe.

After each restore that `build-worktree` runs, it records a fingerprint of everything that can change the
restore result, together with the restore outputs:

- the build arguments and `HEAD`;
- every tracked or untracked file, by content. Source files (`.cs`, `.cpp`, `.h`, `.il`, ...)
  count by path only: no evaluation in this repo reads their content, but adding or removing one
  can change a glob;
- ignored files outside `artifacts/` and `.dotnet/` (for example a local `Directory.Build.props`);
- all environment variables except session noise (`PWD`, `TERM*`, `COPILOT_*`, ...);
- the SDK, workload manifests and packs, `artifacts/toolset`, MSBuild SDK packages, and every
  NuGet config that applies;
- every `project.assets.json`, `project.nuget.cache`, `nuget.dgspec.json` and `*.nuget.g.*` under
  `artifacts/obj`, and every package directory listed in a `project.nuget.cache`.

Restore is skipped only if the current fingerprint matches the record exactly. Anything missing,
unreadable or different causes a restore, and `build-worktree` logs why. The record is not written if any
input changed while restoring or if a restored package is missing. There is one record per set of
build arguments. A restore with other arguments, or a plain `./build.sh`, rewrites the restore
outputs and so invalidates the other records. The first `build-worktree` after a seed always restores
(about 15-25 seconds). If a `-build` run fails with a restore error (`NETSDK1004`, `NU1xxx`), it is
retried once with restore. `--restore` forces a restore, `--no-restore` skips it unconditionally,
and `--dry-run` only prints the decision.

`build-worktree` also reads the WASM tool versions (`emscripten-version.txt`, `wasmtime-version.txt`,
`wasi-sdk-version.txt`) once and passes them, along with `DOTNET_WASM_TOOL_CACHE_DIR`, as
environment variables. Otherwise `eng/wasm/WasmToolCache.props` reads those files in each of the
~2,000 project evaluations. MSBuild doesn't cache property-function file reads, and with endpoint
protection running the reads made every evaluation about 4.5 times slower, so a no-op build took
55 seconds instead of 26.

All commands go through the wrapper. Use the same profile arguments the snapshot was built with:

| Profile | Build arguments |
|---------|-----------------|
| `chk` (default) | `clr+libs+host -c release -rc checked` |
| `rel` | `clr+libs+host -c release` |

## Usage

Three commands cover the agent workflow; `update-main` normally runs by itself in the background.

```bash
S=.github/skills/baseline-build/baseline-build.sh

# Seed the current worktree from the closest snapshot. It should be close to a snapshot commit.
$S seed-worktree [--force] [--snapshot <id>]
# Or create a new worktree at the newest snapshot's commit and seed it:
$S seed-worktree ../my-feature --branch my-feature

# Build. Without arguments this is ./build.sh clr+libs+host -c release -rc checked -build.
# Other build.sh arguments go after --; restore is still decided automatically.
# If you pass an action yourself (-restore, -build, -rebuild, -clean, ...), it is used as-is.
$S build-worktree
$S build-worktree -- clr.runtime+libs -c release -rc checked
$S build-worktree --restore      # force a restore
$S build-worktree --exec -- ./build.sh host.tests -test   # any other heavy command, in a slot

$S status                        # snapshots, builder, in-progress update, busy slots, refresh due

# Rarely needed by hand: build latest main into a new snapshot and prune old unused ones.
$S update-main [--wait] [--clean] [--keep 2]
```

When seeding an existing worktree, branch it from a snapshot commit:
`git switch -c x $(jq -r .commit ~/.dotnet-runtime/snapshots/osx-arm64-chk/*/manifest.json | tail -1)`.
The further the worktree is from the snapshot, the more the first build recompiles. A day of
`main` commits is roughly 5-8 minutes of rebuild.

## Concurrency

- **update-main is single-flight** per profile through an exclusive file lock. A concurrent `update-main`
  returns immediately unless `--wait` is passed.
- If no snapshot exists, `seed-worktree` runs `update-main --wait`, so a cold-start stampede triggers
  one build that everyone waits for.
- **The baseline advances itself.** Once the baseline is `BASELINE_BUILD_REFRESH_HOURS` (default
  12, 0 disables) old, the next `seed-worktree` or `build-worktree` starts a background `update-main` of the
  latest `main`. Age is measured from the publish of the newest snapshot, or from the last publish
  that found `main` unchanged. In practice the day's first command advances it, and it stays warm
  for the rest of the day. `build-worktree` starts it after its own build finishes. Callers never wait;
  they keep using the existing snapshot until the new one is published (an incremental build of a
  day of `main` took 7-8 minutes here). The publish runs in its own process group, so it survives the
  agent shell that started it. If it does not publish, it is retried after 2 hours rather than on
  every command. `status` shows when the next refresh is due; `--no-refresh` suppresses it for
  one command.
- Seeding holds a shared lease on the snapshot while cloning. `update-main` only prunes snapshots
  it can lock exclusively.
- Snapshots are published atomically: they are built in a temporary directory and then renamed.
  Publishes are incremental from the previous snapshot's build. If an incremental build fails, it is
  retried once from clean; a clean failure is remembered and not retried until `update-main --force` or
  `update-main --clean`.
- **One command per worktree.** `build-worktree` and `seed-worktree` take an exclusive lock in the
  worktree's git directory, so two agents or shells sharing a worktree run one at a time. Concurrent
  restores in one worktree corrupt shared NuGet intermediates (for example the CoreCLR tools'
  `obj/`). A plain `./build.sh` doesn't take the lock; don't run one alongside `build-worktree` in the same
  worktree.
- **Heavy-build slots.** `build-worktree` (including `--exec`) and `update-main` limit concurrent heavy builds to
  `BASELINE_BUILD_SLOTS` (default: cores / 8, at least 1) so parallel agents do not thrash the
  machine. A command started under a slot (for example `build-worktree --exec -- baseline-build.sh build-worktree`)
  that calls back into the tool reuses it instead of waiting for a second one. A
  background refresh `update-main` takes its own slot.

Locks use OS file locks (`flock` on Unix), so a crashed process never leaves a stale lock.

## Caveats

- On a loaded machine, a no-op build of an unpatched `main` worktree takes about 45 seconds with
  `build-worktree`, versus 65-90 seconds before `build-worktree` passed the WASM tool versions through the
  environment. Most of the remaining time came from things `build-worktree` can't change:
  - `src/installer/tests/hostpretest.proj` always runs a nested restore of the CoreCLR shared
    framework project, about 10 seconds, even with `-build`.
  - `eng/Versions.props` reads `global.json` and `WasmToolCache.props` reads `.git` in every
    evaluation.
  - The native build scripts rerun CMake configure every time.

  The build-system commits on this branch (M2) fix these. With them, a raw no-op `clr+libs+host`
  build takes 21-26 seconds instead of 33-48. What's left is mostly evaluating about 630 projects.
  The Windows `gen-buildsys.cmd` has no configure skip yet.
- Every new commit changes the embedded commit SHA (SourceLink json, native `_version.c`,
  corehost `configure.h`). That makes even an empty commit rebuild most of the tree: 864 seconds,
  267 ninja steps, 769 `Csc` and 123 ILLink runs. Agent worktrees can opt into a stable mode with
  `export DisableSourceLink=true`. The commit is then stamped as `N/A`, and an unchanged-source
  commit builds in 31-33 seconds with 0 ninja steps. Never use it for shipping builds. Switching
  into stable mode costs about 60 seconds and switching out about 260 seconds, because both
  invalidate the stamped outputs.
- A one-line library edit still takes 165-220 seconds with a full `build-worktree`, mostly ILLink,
  ApiCompat and R2R. For library loops, build the library project directly; scoped builds (M3) are
  the next step.
- Precompiled headers embed absolute header paths, so `seed-worktree` recompiles them in place (a few
  seconds) and keeps their timestamps. Without that, the first edit to a `.cpp` in a PCH target
  fails with `redefinition of ...` errors.
- Native objects that were not rebuilt keep the builder's source paths in their debug info.
  Debuggers need a source-path mapping for those files.
- The builder never uses a compiler launcher. `USE_SCCACHE` is ignored there so seeded worktrees
  do not depend on `sccache`.
- Only macOS has been validated. macOS clones whole trees with `clonefile(2)`. Linux uses `cp --reflink=auto`; Windows uses `robocopy`, which
  makes a full copy unless the volume is ReFS or a Dev Drive. Both platforms are untested.
- To have the baseline ready before the first command of the day, schedule
  `baseline-build.sh update-main` with launchd or cron, for example at 06:00.

## Tests

`test-baseline-build.sh [filter]` tests locking, slots, restore decisions, relocation and the wrapper's choice of `dotnet` against
a temporary state root and fake repos (filters: `restore`, `lock`, `reloc`, `wrapper`). It takes about a
minute and needs `cmake` and `ninja` for the relocation tests.
