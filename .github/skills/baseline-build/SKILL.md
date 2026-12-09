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
3. Rewrites path-dependent MSBuild hash caches (`*.genruntimeconfig.cache`, `*.genbundle.cache`,
   the `*.assets.cache` settings hash) for the new root. Their inputs are recorded from the
   publish build's binlog. Each hash is recomputed for the snapshot root first and only replaced
   if it matches. `*.CoreCompileInputs.cache` hashes are already root-relative
   (`eng/relocatableCompileCache.targets`), so a missed repair recompiles 3 xunit test projects
   rather than all 769 managed assemblies.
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
outputs and so invalidates the other records. The first full `build-worktree` after a seed restores
(about 15-25 seconds; scoped library builds and unchanged trees do not). If a `-build` run fails with a restore error (`NETSDK1004`, `NU1xxx`), it is
retried once with restore. `--restore` forces a restore, `--no-restore` skips it unconditionally,
and `--dry-run` only prints the decision.

`build-worktree` also reads the WASM tool versions (`emscripten-version.txt`, `wasmtime-version.txt`,
`wasi-sdk-version.txt`) once and passes them, along with `DOTNET_WASM_TOOL_CACHE_DIR`, as
environment variables. Otherwise `eng/wasm/WasmToolCache.props` reads those files in each of the
~2,000 project evaluations. MSBuild doesn't cache property-function file reads, and with endpoint
protection running the reads made every evaluation about 4.5 times slower, so a no-op build took
55 seconds instead of 26.

### Scoped builds

`build-worktree` without `--` arguments builds only what the edits since the last full build affect.
A full `build-worktree` (with `-bl`) records the git state of the worktree and keeps its binary log.
The next `build-worktree` takes the files whose content differs from that state and maps each one to
the projects that read it, using every evaluated item, every property whose value is a file under the
repo, and every import recorded in the binlog. It then runs one MSBuild invocation over the affected library
implementation projects, with exactly the global properties the full build used for them (for
multi-targeted libraries that is the inner `TargetFramework=net12.0` build, not every target
framework). A one-line library edit takes about 5-10 seconds instead of 165-220. `--dry-run` prints
the plan and the reason for each decision. Files no build reads (anything under `.github/` or
`docs/`, and top-level `*.md`) are ignored, both here and by the restore decision. The index is
built from the snapshot's binlog right after seeding, so paths are mapped from the builder's root to
the worktree.

It falls back to a full build when it can't prove a scoped build is enough:

- there is no recorded full build, or it used other profile arguments, or its binlog can't be read;
- more than 400 files changed;
- a changed file is build logic (`.props`, `.targets`, `.proj`, `.csproj`, `.projitems`, ...), or
  is imported by a project;
- a changed file is read by anything other than a library implementation project under
  `src/libraries/*/src/` with a reference assembly (native code, CoreLib, the host, ref projects,
  tools), or by a project the full build didn't build directly (for native library shims under
  `src/native/libs/` or `src/native/external/`, `$S build-worktree -- libs.native -c release`
  rebuilds and binplaces them into `testhost` in a few seconds);
- a new or unowned file is not an input of a library test project.

Files a scoped build compiled stay in scope until the next full build, so reverting an edit rebuilds
its projects again. A scoped build does not update R2R images, the shared framework packs,
installers or host tests; run `build-worktree --full` before depending on those. Passing build.sh
arguments after `--` always runs exactly that build and doesn't change the recorded state.

`--test` also builds and runs the test projects that can observe the files edited since the last
full build: test projects that compile an edited file, the edited library's own `tests/` projects,
and every test project whose project references reach an edited library or test-support project,
directly or through test-support projects and other libraries. Project references are the only way
a test can reach a library outside the shared framework, so for those libraries (and for test-only
edits) this selection is complete. It is not complete when an affected library ships in the
shared framework (`artifacts/bin/testhost/*/shared/Microsoft.NETCore.App`, which includes most
`System.*` libraries and some `Microsoft.Extensions.*Abstractions`): every test project runs on
testhost and can load it without any reference. Then `--test` runs the focused tests (the closure
without other libraries) first and, if they pass, the whole library test suite for this OS
(`src/libraries/tests.proj`, the same set `build.sh libs.tests -test` runs; a long run, and tests that
already fail on this machine also fail there). `--test --focused` stops after the focused tests and
prints a warning that the rest was not run: use it for fast iteration, and run the plain `--test`
(or CI) before relying on the edit. Neither mode can see a library loaded only by file path or by
reflection from a non-framework location. Test-only edits are built and run only with `--test`.
The first `--test` after a full build evaluates all library test projects to build its index (10-20
seconds), and a test project built for the first time takes as long as a cold build of it (minutes
for large ones such as `System.Text.Json.Tests`).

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

# Build. Without arguments this builds only the libraries affected by edits since the last full
# build, or runs ./build.sh clr+libs+host -c release -rc checked -build when it can't scope.
# Other build.sh arguments go after --; restore is still decided automatically.
# If you pass an action yourself (-restore, -build, -rebuild, -clean, ...), it is used as-is.
$S build-worktree
$S build-worktree -- libs.native -c release      # rebuild native library shims into testhost
$S build-worktree -- clr.runtime+libs -c release -rc checked
$S build-worktree --test         # also build and run the tests affected by the edits
$S build-worktree --test --focused   # only the focused tests; warns about the ones not run
$S build-worktree --full         # always run the full profile build
$S build-worktree --dry-run      # print the scope or full-build decision and the restore decision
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
- **One command per worktree.** `build-worktree` (including `--exec`) and `seed-worktree` take an exclusive lock in the
  worktree's git directory, so two agents or shells sharing a worktree run one at a time. Concurrent
  restores in one worktree corrupt shared NuGet intermediates (for example the CoreCLR tools'
  `obj/`). A plain `./build.sh` doesn't take the lock; don't run one alongside `build-worktree` in the same
  worktree. A `build-worktree` nested in `--exec` in the same worktree reuses its lock.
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
- A one-line library edit takes 165-220 seconds with a full build, mostly ILLink, ApiCompat and
  R2R. [Scoped builds](#scoped-builds) avoid that for library edits; anything else (native code,
  CoreLib, build logic) still builds everything.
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

`test-baseline-build.sh [filter]` tests locking, slots, restore decisions, scoped-build bookkeeping, relocation and the
wrapper's choice of `dotnet` against a temporary state root and fake repos (filters: `restore`, `scope`, `lock`,
`reloc`, `wrapper`). It does not cover project or test selection, which needs a real build's binlog. It takes about a
minute and needs `cmake` and `ninja` for the relocation tests.
