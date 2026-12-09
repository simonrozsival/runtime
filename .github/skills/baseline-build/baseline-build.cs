// baseline-build: share prebuilt dotnet/runtime `main` snapshots across many local worktrees.
//
// A single builder checkout per profile builds `main` and publishes immutable snapshots of its
// `artifacts/` and `.dotnet/` directories. Worktrees are seeded from a snapshot with copy-on-write
// clones, after which the snapshot is "relocated" (absolute paths, CMake object dirs and ninja
// command hashes rewritten to the new root) and unchanged sources are "retimed" to an old mtime,
// so the normal incremental `./build.sh` only rebuilds what actually differs.
//
// Run through baseline-build.sh; see SKILL.md for usage.
#:property PublishAot=false
#:package MSBuild.StructuredLogger@2.3.269
using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using SL = Microsoft.Build.Logging.StructuredLogger;

return Cli.Run(args);

static class Cli
{
    const int ManifestSchema = 1;
    const long RetimeEpoch = 946684800; // 2000-01-01T00:00:00Z: older than any build output.

    static readonly Dictionary<string, string> s_profiles = new()
    {
        ["chk"] = "clr+libs+host -c release -rc checked",
        ["rel"] = "clr+libs+host -c release",
    };

    static string s_cwd = "";
    static string s_root = "";
    static Dictionary<string, string?> s_opts = [];
    static List<string> s_positional = [];
    static List<string> s_passthrough = [];

    public static int Run(string[] args)
    {
        s_cwd = CanonicalPath(Environment.GetEnvironmentVariable("BASELINE_BUILD_CWD") ?? Environment.CurrentDirectory);
        s_root = CanonicalPath(Environment.GetEnvironmentVariable("BASELINE_BUILD_ROOT")
            ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".dotnet-runtime"));
        if (args.Length == 0 || args[0] is "-h" or "--help" or "help")
        {
            PrintUsage();
            return args.Length == 0 ? 1 : 0;
        }

        ParseOptions(args.AsSpan(1));
        try
        {
            return args[0] switch
            {
                "status" => Status(),
                "update-main" => Publish(),
                "seed-worktree" => SeedWorktree(),
                "build-worktree" => BuildCommand(),
                "relocate" => RelocateCommand(), // internal: used by test-baseline-build.sh
                _ => Fail($"unknown command '{args[0]}'"),
            };
        }
        catch (ToolException e)
        {
            return Fail(e.Message);
        }
    }

    static void PrintUsage() => Console.WriteLine("""
        usage: baseline-build.sh <command> [options]

          seed-worktree [<path>]         Seed a worktree (default: the current one) from the closest snapshot.
            [--branch <name>]            If <path> doesn't exist, first create a worktree there at the
            [--force] [--snapshot <id>]  newest snapshot's commit (detached, or on a new --branch).
                                         --force replaces an existing artifacts/.
          build-worktree                 Build the current worktree, holding the worktree lock and a
            [--test [--focused]]         heavy-build slot. Without "--", builds only the library projects
            [--full] [--dry-run]         owning the files changed since the last full build (found from
                                         that build's binary log), with the same global properties. Falls
                                         back to a full profile build when anything else changed (build
                                         logic, ref or native sources, CoreLib, ...), when there is no
                                         recorded full build, or with --full. --dry-run only prints the
                                         plan. --test also builds and runs the library test projects that
                                         compile an edited file or whose project references reach an
                                         edited library; when an affected library ships in the shared
                                         framework (which every test runs on), it runs those first and
                                         then all other library test projects, unless --focused.
            [--restore|--no-restore]     A full build runs ./build.sh with the seeded profile's arguments
            [-- <build.sh args>]         (or the given ones). Adds -build (skipping restore) only when a
                                         strict fingerprint of restore inputs (build args, every non-source
                                         build file, environment, SDK, NuGet config) and of the restore outputs
                                         and restored packages matches the record of the last successful
                                         restore by build-worktree; otherwise restores. The first full
                                         build after a seed restores (scoped and unchanged builds do not).
                                         A -build run that fails with a restore error is retried once with
                                         restore. --dry-run only prints the decision.
            --exec -- <cmd...>           Instead, run any heavy command (e.g. ./build.sh host.tests -test)
                                         in a heavy-build slot and the worktree lock, without restore logic.
          status                         Show snapshots, builder and lock state.
          update-main                    Build <remote>/main (or <ref>) in the shared builder, publish a
            [--commit <ref>] [--wait]    snapshot and delete old unused ones (--keep, default 2). Normally
            [--force] [--background]     started automatically in the background (see
            [--clean] [--keep <n>]       BASELINE_BUILD_REFRESH_HOURS). Single-flight: exits immediately if
                                         one is running, unless --wait. --force retries a commit whose build
                                         failed before. --clean deletes the builder's artifacts/ first (a
                                         failed incremental build is retried from clean automatically).

        common options:
          --profile <name>   Build profile: chk (default) = clr+libs+host -c release -rc checked,
                             rel = clr+libs+host -c release.
          --remote <name>    Git remote for dotnet/runtime (default: auto-detected, else origin).
          --no-refresh       Don't start a background update-main from seed-worktree or build-worktree.

        environment:
          BASELINE_BUILD_ROOT    Shared state directory (default ~/.dotnet-runtime).
          BASELINE_BUILD_SLOTS   Heavy-build slot count for build-worktree (incl. --exec) and update-main
                                 (default: cores / 8, min 1).
          BASELINE_BUILD_REFRESH_HOURS
                                 seed-worktree and build-worktree start a background update-main once
                                 the baseline is this many hours old (default 12; 0 disables). A
                                 refresh that does not publish is retried after 2 hours.
        """);

    static void ParseOptions(ReadOnlySpan<string> args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a == "--")
            {
                s_passthrough.AddRange(args[(i + 1)..]);
                return;
            }

            if (a.StartsWith("--", StringComparison.Ordinal))
            {
                string key = a[2..];
                bool isFlag = key is "wait" or "force" or "background" or "no-refresh" or "clean" or "restore" or "no-restore" or "dry-run" or "exec" or "full" or "test" or "focused";
                s_opts[key] = isFlag ? "true" : (i + 1 < args.Length ? args[++i] : throw new ToolException($"missing value for {a}"));
            }
            else
            {
                s_positional.Add(a);
            }
        }
    }

    static string? Opt(string key) => s_opts.TryGetValue(key, out var v) ? v : null;

    static bool Flag(string key) => Opt(key) is "true";

    static int Fail(string message)
    {
        Console.Error.WriteLine($"baseline-build: error: {message}");
        return 1;
    }

    internal static void Log(string message) => Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] {message}");

    // ---------------------------------------------------------------- layout

    sealed record Profile(string Name, string Key, string BuildArgs)
    {
        public string BuilderDir => Path.Combine(s_root, "builders", Key);
        public string BuilderSrc => Path.Combine(BuilderDir, "src");
        public string SnapshotsDir => Path.Combine(s_root, "snapshots", Key);
        public string BuilderLock => Path.Combine(s_root, "locks", $"publish-{Key}.lock");
    }

    static Profile GetProfile()
    {
        string name = Opt("profile") ?? "chk";
        if (!s_profiles.TryGetValue(name, out var buildArgs))
        {
            throw new ToolException($"unknown profile '{name}' (known: {string.Join(", ", s_profiles.Keys)})");
        }

        string os = OperatingSystem.IsMacOS() ? "osx" : OperatingSystem.IsWindows() ? "windows" : "linux";
        string arch = RuntimeInformation.OSArchitecture.ToString().ToLowerInvariant();
        return new Profile(name, $"{os}-{arch}-{name}", buildArgs);
    }

    sealed record Snapshot(string Id, string Dir, string Commit, DateTimeOffset CommitTime, DateTimeOffset Created, string Root)
    {
        public string LeaseLock => Path.Combine(Dir, "lease.lock");
    }

    static List<Snapshot> ListSnapshots(Profile p)
    {
        var list = new List<Snapshot>();
        if (!Directory.Exists(p.SnapshotsDir))
        {
            return list;
        }

        foreach (var dir in Directory.EnumerateDirectories(p.SnapshotsDir))
        {
            var manifestPath = Path.Combine(dir, "manifest.json");
            if (Path.GetFileName(dir).StartsWith('.') || !File.Exists(manifestPath))
            {
                continue;
            }

            var m = JsonNode.Parse(File.ReadAllText(manifestPath))!;
            if ((int?)m["schema"] != ManifestSchema)
            {
                continue;
            }

            list.Add(new Snapshot(
                Path.GetFileName(dir), dir, (string)m["commit"]!,
                DateTimeOffset.Parse((string)m["commitTime"]!), DateTimeOffset.Parse((string)m["created"]!), (string)m["root"]!));
        }

        return [.. list.OrderByDescending(s => s.CommitTime)];
    }

    // ---------------------------------------------------------------- status

    static int Status()
    {
        var p = GetProfile();
        Console.WriteLine($"root:     {s_root}");
        Console.WriteLine($"profile:  {p.Name} ({p.Key}): ./build.sh {p.BuildArgs}");
        string builderHead = Directory.Exists(p.BuilderSrc) ? GitOut(p.BuilderSrc, "rev-parse", "--short=11", "HEAD").Trim() : "(not created)";
        using (var probe = Locks.TryExclusive(p.BuilderLock))
        {
            Console.WriteLine($"builder:  {p.BuilderSrc} @ {builderHead}{(probe is null ? "  [publish in progress]" : "")}");
        }

        var snaps = ListSnapshots(p);
        Console.WriteLine($"snapshots ({snaps.Count}):");
        foreach (var s in snaps)
        {
            using var probe = Locks.TryExclusive(s.LeaseLock);
            Console.WriteLine($"  {s.Id}  commit {s.CommitTime:yyyy-MM-dd HH:mm}Z  published {s.Created.ToLocalTime():yyyy-MM-dd HH:mm}{(probe is null ? "  [in use]" : "")}");
        }

        int slots = DefaultSlots();
        int busy = Enumerable.Range(0, slots).Count(i =>
        {
            using var l = Locks.TryExclusive(SlotPath(i));
            return l is null;
        });
        Console.WriteLine($"heavy-build slots: {busy}/{slots} busy");
        Console.WriteLine($"refresh:  {RefreshBlocker(p, snaps) ?? "due; the next seed or build starts it"}");
        if (FindTopLevel(s_cwd) is { } wt)
        {
            Console.WriteLine($"worktree: {wt}: {Scope.Describe(wt)}");
        }

        return 0;
    }

    // ---------------------------------------------------------------- publish

    static int Publish()
    {
        var p = GetProfile();
        if (Flag("background"))
        {
            return SpawnBackgroundPublish(p) ? 0 : 1;
        }

        using var builderLock = Flag("wait")
            ? Locks.WaitExclusive(p.BuilderLock, "another publish to finish")
            : Locks.TryExclusive(p.BuilderLock);
        if (builderLock is null)
        {
            Log("a publish is already running for this profile; nothing to do (use --wait to wait for it)");
            return 0;
        }

        string repo = FindRepo(s_cwd) ?? (Directory.Exists(p.BuilderSrc) ? p.BuilderSrc : throw new ToolException("run 'update-main' from inside a dotnet/runtime clone the first time"));
        string remote = Opt("remote") ?? DetectRemote(repo);
        EnsureBuilder(p, repo, remote);

        Log($"fetching {remote} main");
        Git(p.BuilderSrc, "fetch", "--quiet", remote, "main");
        string target = GitOut(p.BuilderSrc, "rev-parse", "--verify", (Opt("commit") ?? $"{remote}/main") + "^{commit}").Trim();

        if (ListSnapshots(p).FirstOrDefault(s => s.Commit == target) is { } existing)
        {
            MarkUpToDate(p, target);
            Log($"snapshot {existing.Id} already exists for {target[..11]}");
            return 0;
        }

        string failedMarker = Path.Combine(p.BuilderDir, "failed", target);
        if (File.Exists(failedMarker) && !Flag("force") && !Flag("clean"))
        {
            Log($"build of {target[..11]} failed before ({File.ReadAllText(failedMarker).Trim()}); use --force to retry");
            return 1;
        }

        Log($"checking out {target[..11]} in builder");
        Git(p.BuilderSrc, "checkout", "--quiet", "--force", "--detach", target);
        Git(p.BuilderSrc, "clean", "-ffdxq", "-e", "/artifacts/", "-e", "/.dotnet/");
        StripCompilerLaunchers(Path.Combine(p.BuilderSrc, "artifacts", "obj"));

        var commitTime = DateTimeOffset.FromUnixTimeSeconds(long.Parse(GitOut(p.BuilderSrc, "show", "-s", "--format=%ct", target).Trim()));
        string id = $"{commitTime.UtcDateTime:yyyyMMdd-HHmmss}-{target[..11]}";
        Directory.CreateDirectory(Path.Combine(p.BuilderDir, "logs"));
        string logPath = Path.Combine(p.BuilderDir, "logs", $"{id}.log");
        File.Delete(logPath);
        File.Delete(logPath + ".catalog");

        var sw = Stopwatch.StartNew();
        bool clean = Flag("clean") || !Directory.Exists(Path.Combine(p.BuilderSrc, "artifacts"));
        int rc;
        using (AcquireSlot(DefaultSlots()))
        {
            if (Flag("clean"))
            {
                CleanBuilder(p);
            }
            else if (Directory.Exists(Path.Combine(p.BuilderSrc, "artifacts", "log")))
            {
                foreach (var oldLog in Directory.EnumerateFiles(Path.Combine(p.BuilderSrc, "artifacts", "log"), "Build.binlog", SearchOption.AllDirectories))
                {
                    File.Delete(oldLog);
                }
            }

            // The binlog records the inputs of path-dependent hash caches, which seed rewrites for the new root.
            string[] buildCmd = ["./build.sh", .. p.BuildArgs.Split(' '), "-bl"];
            Log($"building ({(clean ? "clean" : "incremental")}): {string.Join(' ', buildCmd)}  (log: {logPath})");
            rc = RunToLog(p.BuilderSrc, logPath, "bash", buildCmd);
            if (rc != 0 && !clean)
            {
                Log($"incremental build failed (exit {rc}); retrying from clean");
                CleanBuilder(p);
                File.Move(logPath, logPath + ".incremental", overwrite: true);
                rc = RunToLog(p.BuilderSrc, logPath, "bash", buildCmd);
                clean = true;
            }
        }

        File.AppendAllText(Path.Combine(p.BuilderDir, "logs", "times.txt"), $"{id} rc={rc} secs={(int)sw.Elapsed.TotalSeconds} clean={clean}\n");
        if (rc != 0)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(failedMarker)!);
            File.WriteAllText(failedMarker, $"rc={rc} log={logPath}\n");
            Log($"build failed (exit {rc}) after {sw.Elapsed:hh\\:mm\\:ss}; see {logPath}");
            return rc;
        }

        Log($"build succeeded in {sw.Elapsed:hh\\:mm\\:ss}; capturing command catalogs");
        CaptureCommandCatalogs(p.BuilderSrc, logPath);

        Log("publishing snapshot");
        Directory.CreateDirectory(p.SnapshotsDir);
        string tmp = Path.Combine(p.SnapshotsDir, $".tmp-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tmp);
        CloneTree(Path.Combine(p.BuilderSrc, "artifacts"), Path.Combine(tmp, "artifacts"));
        CloneTree(Path.Combine(p.BuilderSrc, ".dotnet"), Path.Combine(tmp, ".dotnet"));
        if (Directory.Exists(Path.Combine(p.BuilderSrc, "artifacts", "log"))
            && Directory.EnumerateFiles(Path.Combine(p.BuilderSrc, "artifacts", "log"), "Build.binlog", SearchOption.AllDirectories)
                .MaxBy(File.GetLastWriteTimeUtc) is { } binlog)
        {
            Scope.RecordSnapshot(tmp, p.Name, [.. p.BuildArgs.Split(' ')], target, commitTime, binlog);
            var step = Stopwatch.StartNew();
            try
            {
                var (hashes, assets) = BuildCaches.Extract(binlog, Path.Combine(tmp, BuildCaches.FileName), p.BuilderSrc);
                Log($"recorded {hashes} hash caches and {assets} assets caches from {binlog} in {step.Elapsed.TotalSeconds:F1}s");
            }
            catch (Exception ex)
            {
                Log($"warning: could not record hash caches from {binlog}: {ex.Message}");
            }
        }

        File.WriteAllText(Path.Combine(tmp, "lease.lock"), "");
        var manifest = new JsonObject
        {
            ["schema"] = ManifestSchema,
            ["id"] = id,
            ["profile"] = p.Name,
            ["buildArgs"] = p.BuildArgs,
            ["commit"] = target,
            ["commitTime"] = commitTime.ToString("o"),
            ["created"] = DateTimeOffset.UtcNow.ToString("o"),
            ["root"] = p.BuilderSrc,
            ["buildSeconds"] = (int)sw.Elapsed.TotalSeconds,
            ["cleanBuild"] = clean,
        };
        File.WriteAllText(Path.Combine(tmp, "manifest.json"), manifest.ToJsonString(new JsonSerializerOptions { WriteIndented = true }));
        Directory.Move(tmp, Path.Combine(p.SnapshotsDir, id));
        MarkUpToDate(p, target);
        Log($"published snapshot {id}");

        PruneSnapshots(p, int.Parse(Opt("keep") ?? "2"), builderLockHeld: true);
        return 0;
    }

    static void CleanBuilder(Profile p)
    {
        string artifacts = Path.Combine(p.BuilderSrc, "artifacts");
        Log($"deleting {artifacts}");
        if (Directory.Exists(artifacts))
        {
            Directory.Delete(artifacts, recursive: true);
        }
    }

    static void EnsureBuilder(Profile p, string repo, string remote)
    {
        if (Directory.Exists(Path.Combine(p.BuilderSrc, ".git")) || File.Exists(Path.Combine(p.BuilderSrc, ".git")))
        {
            return;
        }

        Log($"creating builder worktree {p.BuilderSrc}");
        Directory.CreateDirectory(p.BuilderDir);
        Git(repo, "fetch", "--quiet", remote, "main");
        Git(repo, "worktree", "add", "--quiet", "--detach", p.BuilderSrc, $"{remote}/main");
    }

    static bool SpawnBackgroundPublish(Profile p)
    {
        string? self = Environment.GetEnvironmentVariable("BASELINE_BUILD_SELF");
        if (self is null || !File.Exists(self) || OperatingSystem.IsWindows())
        {
            Log("cannot start a background publish from here; run 'update-main' manually");
            return false;
        }

        Directory.CreateDirectory(Path.Combine(p.BuilderDir, "logs"));
        string log = Path.Combine(p.BuilderDir, "logs", "background.log");
        var psi = new ProcessStartInfo("/bin/bash") { WorkingDirectory = s_cwd, UseShellExecute = false };
        psi.ArgumentList.Add("-c");
        // set -m gives the job its own process group, so it outlives callers (agent shells) that kill theirs.
        psi.ArgumentList.Add("set -m; nohup \"$0\" update-main --profile \"$1\" >>\"$2\" 2>&1 </dev/null &");
        psi.ArgumentList.Add(self);
        psi.ArgumentList.Add(p.Name);
        psi.ArgumentList.Add(log);
        // The publish outlives this process, so it must take its own slot.
        psi.Environment.Remove(SlotHeldVariable);
        Process.Start(psi)!.WaitForExit();
        Log($"started background publish (log: {log})");
        return true;
    }

    // The CMake launcher (e.g. from USE_SCCACHE) is a cache variable that would leak into seeded
    // worktrees and require sccache there, so the builder always builds without one.
    static void StripCompilerLaunchers(string objDir)
    {
        if (!Directory.Exists(objDir))
        {
            return;
        }

        foreach (var cache in Directory.EnumerateFiles(objDir, "CMakeCache.txt", new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 3 }))
        {
            var lines = File.ReadAllLines(cache);
            var kept = new List<string>(lines.Length);
            foreach (var line in lines)
            {
                if (!Regex.IsMatch(line, @"^CMAKE_[A-Z]+_COMPILER_LAUNCHER:"))
                {
                    kept.Add(line);
                    continue;
                }

                // The entry's "//" help comment must go too: CMake rejects a comment not followed by an entry.
                while (kept.Count > 0 && kept[^1].StartsWith("//", StringComparison.Ordinal))
                {
                    kept.RemoveAt(kept.Count - 1);
                }
            }

            if (kept.Count != lines.Length)
            {
                Log($"removing compiler launcher from {cache}");
                File.WriteAllLines(cache, kept);
            }
        }
    }

    // Some native build dirs are configured more than once per build (the host is configured for
    // product and then for tests). The final build.ninja then lacks the earlier configuration's edges,
    // so their .ninja_log hashes can't be remapped on relocation. Replay the earlier configurations,
    // record their commands, then restore the final configuration.
    static void CaptureCommandCatalogs(string src, string logPath)
    {
        var invocations = new Dictionary<string, List<string>>(StringComparer.Ordinal);
        var re = new Regex("""^\s*Invoking ("[^"]*gen-buildsys\.sh" "[^"]*" "([^"]*)".*)$""");
        foreach (var line in File.ReadLines(logPath))
        {
            var m = re.Match(line);
            if (!m.Success)
            {
                continue;
            }

            var list = invocations.TryGetValue(m.Groups[2].Value, out var l) ? l : invocations[m.Groups[2].Value] = [];
            list.Remove(m.Groups[1].Value);
            list.Add(m.Groups[1].Value);
        }

        foreach (var (buildDir, cmds) in invocations.Where(kv => kv.Value.Count > 1))
        {
            var commands = new HashSet<string>(StringComparer.Ordinal);
            foreach (var cmd in cmds.Take(cmds.Count - 1))
            {
                if (RunToLog(src, logPath + ".catalog", "bash", ["-c", cmd]) == 0)
                {
                    commands.UnionWith(NinjaCommands(buildDir));
                }
            }

            if (RunToLog(src, logPath + ".catalog", "bash", ["-c", cmds[^1]]) != 0)
            {
                throw new ToolException($"failed to restore the final configuration of {buildDir}; see {logPath}.catalog");
            }

            File.WriteAllText(Path.Combine(buildDir, ".baseline-build-catalog.json"), JsonSerializer.Serialize(commands));
            int pending = NinjaDryRunSteps(buildDir);
            Log($"catalog for {buildDir}: {commands.Count} commands; ninja reports {pending} pending steps after restore");
        }
    }

    // ---------------------------------------------------------------- seed / new

    // seed-worktree [<path>]: seeds an existing worktree, or first creates one at the newest
    // snapshot's commit when <path> does not exist yet.
    static int SeedWorktree()
    {
        string path = Path.GetFullPath(s_positional.Count > 0 ? s_positional[0] : s_cwd, s_cwd);
        return Directory.Exists(path) ? Seed(path) : CreateWorktree(path);
    }

    static int CreateWorktree(string path)
    {
        var p = GetProfile();
        string repo = FindRepo(s_cwd) ?? throw new ToolException("run 'seed-worktree <new path>' from inside a dotnet/runtime clone");
        var snap = ListSnapshots(p).FirstOrDefault() ?? PublishFirstSnapshot(p);
        Log($"creating worktree {path} at snapshot {snap.Id}");
        if (RunQuiet(repo, "git", "cat-file", "-e", snap.Commit + "^{commit}") != 0)
        {
            Git(repo, "fetch", "--quiet", p.BuilderSrc, snap.Commit);
        }

        List<string> args = ["worktree", "add", "--quiet"];
        if (Opt("branch") is { } branch)
        {
            args.AddRange(["-b", branch]);
        }
        else
        {
            args.Add("--detach");
        }

        Git(repo, [.. args, path, snap.Commit]);
        s_opts["snapshot"] = snap.Id;
        return Seed(path);
    }

    static Snapshot PublishFirstSnapshot(Profile p)
    {
        Log("no snapshot exists yet; building one (other callers will wait for this build)");
        s_opts["wait"] = "true";
        int rc = Publish();
        return ListSnapshots(p).FirstOrDefault() ?? throw new ToolException($"no snapshot available (publish exit code {rc})");
    }

    static int Seed(string path)
    {
        var p = GetProfile();
        string wt = FindTopLevel(CanonicalPath(Path.GetFullPath(path, s_cwd))) ?? throw new ToolException($"{path} is not inside a git worktree");
        if (wt == CanonicalPath(p.BuilderSrc))
        {
            throw new ToolException("refusing to seed the builder itself");
        }

        string artifacts = Path.Combine(wt, "artifacts");
        using var worktreeLock = LockWorktree(wt);
        if (Directory.Exists(artifacts) && Directory.EnumerateFileSystemEntries(artifacts).Any() && !Flag("force"))
        {
            throw new ToolException($"{artifacts} already exists; use --force to replace it");
        }

        var snaps = ListSnapshots(p);
        if (snaps.Count == 0)
        {
            snaps = [PublishFirstSnapshot(p)];
        }

        // A snapshot can be pruned between listing and leasing it; pick again in that case.
        Snapshot snap;
        FileStream? lease = null;
        for (int attempt = 0; ; attempt++)
        {
            snap = Opt("snapshot") is { } sid
                ? snaps.FirstOrDefault(s => s.Id == sid) ?? throw new ToolException($"snapshot {sid} not found")
                : ClosestSnapshot(wt, snaps);
            lease = Locks.Shared(snap.LeaseLock);
            if (lease is not null || attempt == 2)
            {
                break;
            }

            snaps = ListSnapshots(p);
        }

        if (lease is null)
        {
            throw new ToolException($"snapshot {snap.Id} is being deleted; retry");
        }

        var sw = Stopwatch.StartNew();
        Log($"seeding {wt} from snapshot {snap.Id}");

        if (Directory.Exists(artifacts))
        {
            string trash = Path.Combine(wt, $".artifacts-old-{Guid.NewGuid():N}");
            Directory.Move(artifacts, trash);
            Directory.Delete(trash, recursive: true);
        }

        using (lease)
        {
            CloneTree(Path.Combine(snap.Dir, "artifacts"), artifacts);
            if (!Directory.Exists(Path.Combine(wt, ".dotnet")))
            {
                CloneTree(Path.Combine(snap.Dir, ".dotnet"), Path.Combine(wt, ".dotnet"));
            }
        }

        string snapRoot = CanonicalPath(snap.Root);
        Log($"cloned in {sw.Elapsed.TotalSeconds:F1}s; relocating {snapRoot} -> {wt}");
        Relocation.Relocate(artifacts, snapRoot, wt);
        var step = Stopwatch.StartNew();
        string cachesFile = Path.Combine(snap.Dir, BuildCaches.FileName);
        if (File.Exists(cachesFile))
        {
            var (fixedUp, skipped) = BuildCaches.Relocate(cachesFile, snapRoot, wt);
            Log($"rewrote {fixedUp} path-dependent hash caches ({skipped} left as-is) in {step.Elapsed.TotalSeconds:F1}s");
        }

        step.Restart();
        int changed = Retime(wt, snap.Commit);
        Log($"retimed sources in {step.Elapsed.TotalSeconds:F1}s");

        // Retiming invalidates the index's stat data; refresh it and index the snapshot's binlog while the PCHs rebuild.
        var gitRefresh = System.Threading.Tasks.Task.Run(() =>
        {
            var gitStep = Stopwatch.StartNew();
            RunQuiet(wt, "git", "update-index", "-q", "--refresh");
            return gitStep.Elapsed;
        });
        var scopeSeed = System.Threading.Tasks.Task.Run(() =>
            Scope.SeedFromSnapshot(wt, p.Name, [.. p.BuildArgs.Split(' ')], snap.Commit, snap.CommitTime));
        RebuildPrecompiledHeaders(artifacts);
        Log($"refreshed git index in {gitRefresh.Result.TotalSeconds:F1}s (in parallel)");
        scopeSeed.GetAwaiter().GetResult();
        File.WriteAllText(Path.Combine(artifacts, ".baseline-build.json"),
            new JsonObject { ["snapshot"] = snap.Id, ["commit"] = snap.Commit, ["profile"] = p.Name, ["seeded"] = DateTimeOffset.UtcNow.ToString("o") }.ToJsonString());

        Log($"seeded in {sw.Elapsed.TotalSeconds:F1}s; {changed} files differ from the snapshot commit");
        Console.WriteLine($"next: cd {wt} && {Path.Combine(".github", "skills", "baseline-build", "baseline-build.sh")} build-worktree");
        MaybeRefreshInBackground(p);

        return 0;
    }

    // ---------------------------------------------------------------- build

    static readonly HashSet<string> s_buildActions = new(StringComparer.OrdinalIgnoreCase)
    {
        "b", "build", "r", "restore", "rebuild", "testnobuild", "sign", "publish", "clean",
    };

    static readonly Regex s_restoreError = new(@"error (NETSDK1004|NETSDK1005|NETSDK1047|NU1\d{3})\b", RegexOptions.Compiled);

    static int BuildCommand()
    {
        if (Flag("exec"))
        {
            return ExecWithSlot();
        }

        int rc = Build(out string profileName);
        // After the build, so a refresh never competes with the build the caller is waiting for.
        s_opts["profile"] = profileName;
        MaybeRefreshInBackground(GetProfile());
        return rc;
    }

    // One build or seed at a time per worktree: concurrent restores clobber shared NuGet intermediates
    // and concurrent native builds race on the same CMake/ninja trees. The lock lives in the worktree's
    // git dir so it survives deleting artifacts/.
    // Set for children of `build-worktree --exec` to the git dir whose lock it holds, so a nested
    // build-worktree in the same worktree does not wait for its own parent.
    internal const string WorktreeLockHeldVariable = "BASELINE_BUILD_WORKTREE_LOCK_HELD";

    static string WorktreeGitDir(string wt) => GitOut(wt, "rev-parse", "--absolute-git-dir").Trim();

    static FileStream? LockWorktree(string wt)
    {
        string gitDir = WorktreeGitDir(wt);
        if (Environment.GetEnvironmentVariable(WorktreeLockHeldVariable) == gitDir)
        {
            return null;
        }

        return Locks.WaitExclusive(Path.Combine(gitDir, "baseline-build.lock"), $"another baseline-build command in {wt}");
    }

    static int Build(out string profileName)
    {
        string wt = FindTopLevel(s_cwd) ?? throw new ToolException("run 'build-worktree' from inside a dotnet/runtime worktree");
        string artifacts = Path.Combine(wt, "artifacts");
        string seedInfoPath = Path.Combine(artifacts, ".baseline-build.json");
        var seedInfo = File.Exists(seedInfoPath) ? JsonNode.Parse(File.ReadAllText(seedInfoPath)) : null;
        profileName = Opt("profile") ?? seedInfo?["profile"]?.GetValue<string>() ?? "chk";
        if (!s_profiles.TryGetValue(profileName, out var profileArgs))
        {
            throw new ToolException($"unknown profile '{profileName}' (known: {string.Join(", ", s_profiles.Keys)})");
        }

        List<string> buildArgs = s_passthrough.Count > 0 ? [.. s_passthrough] : [.. profileArgs.Split(' ')];
        bool dryRun = Flag("dry-run");
        using var worktreeLock = dryRun ? null : LockWorktree(wt);
        using var slot = dryRun ? null : AcquireSlot(DefaultSlots());

        if (buildArgs.Any(a => a.StartsWith('-') && s_buildActions.Contains(a.TrimStart('-'))))
        {
            return RunBuildScript(wt, buildArgs, out _);
        }

        bool wantTests = Flag("test");
        if (Flag("focused") && !wantTests)
        {
            throw new ToolException("--focused only applies with --test");
        }

        if (s_passthrough.Count > 0)
        {
            if (wantTests)
            {
                throw new ToolException("--test only applies to the profile build; pass the test arguments to build.sh instead");
            }

            return FullBuild(wt, artifacts, buildArgs, []);
        }

        if (!Flag("full"))
        {
            var plan = Scope.MakePlan(wt, profileName, buildArgs, wantTests);
            Scope.Explain(plan, wantTests);
            if (plan.FullReason is null)
            {
                if (plan.Products.Count == 0 && plan.TestOnly.Count > 0 && !wantTests)
                {
                    Log("only test files changed; pass --test to build and run the affected tests");
                }

                return dryRun ? 0 : Scope.Run(wt, plan, wantTests, Flag("focused"), ConfigureBuildProcess);
            }
        }
        else
        {
            Log("full build: --full was passed");
        }

        if (dryRun)
        {
            return FullBuild(wt, artifacts, buildArgs, ["-bl"]);
        }

        var started = DateTime.Now;
        var scopeState = Scope.BeginFull(wt, profileName, buildArgs);
        int fullRc = FullBuild(wt, artifacts, buildArgs, ["-bl"]);
        if (fullRc == 0)
        {
            Log(Scope.CompleteFull(wt, scopeState, started) is { } why
                ? $"not recording the full build ({why}); the next build is a full build again"
                : "recorded the full build; the next build-worktree builds only the libraries affected by later edits");
        }

        if (wantTests)
        {
            Log("--test: tests are only selected for scoped builds; after a full build run them with ./build.sh libs.tests -test, or the test project's Test target, or run build-worktree --test again after the next edit");
        }

        return fullRc;
    }

    internal static void ScrubDotnetEnvironment(IDictionary<string, string?> env)
    {
        foreach (var key in env.Keys.Where(IsHostDotnetVariable).ToList())
        {
            env.Remove(key);
        }
    }

    internal static bool IsHostDotnetVariable(string name) =>
        name.Equals("DOTNET_ROOT", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("DOTNET_ROOT_", StringComparison.OrdinalIgnoreCase)
        || name.StartsWith("DOTNET_ROOT(", StringComparison.OrdinalIgnoreCase)
        || name.Equals("DOTNET_MSBUILD_SDK_RESOLVER_CLI_DIR", StringComparison.OrdinalIgnoreCase);

    internal static void ConfigureBuildProcess(ProcessStartInfo psi)
    {
        string wt = psi.WorkingDirectory;
        ScrubDotnetEnvironment(psi.Environment);
        PrimeEvaluationEnvironment(wt, psi.Environment);
        psi.Environment[SlotHeldVariable] = "1";
        psi.Environment["DOTNET_MULTILEVEL_LOOKUP"] = "0";
        psi.Environment["DOTNET_CLI_TELEMETRY_OPTOUT"] = "1";
        psi.Environment["PATH"] = Path.Combine(wt, ".dotnet") + Path.PathSeparator + Environment.GetEnvironmentVariable("PATH");
    }

    static int FullBuild(string wt, string artifacts, List<string> buildArgs, List<string> extraArgs)
    {
        bool dryRun = Flag("dry-run");
        string statePath = RestoreFingerprint.StatePath(artifacts, buildArgs);
        List<string> reasons = Flag("restore") ? ["--restore was passed"]
            : Flag("no-restore") ? []
            : RestoreFingerprint.Decide(wt, statePath, buildArgs);

        if (reasons.Count == 0)
        {
            Log(Flag("no-restore")
                ? "skipping restore (--no-restore)"
                : "restore inputs and outputs are unchanged since the last restore; skipping restore (pass --restore to force one)");
            int rc = RunBuildScript(wt, [.. buildArgs, "-build", .. extraArgs], out bool restoreError);
            if (rc == 0 || !restoreError || Flag("no-restore"))
            {
                return rc;
            }

            reasons = ["the build failed with a restore error"];
        }

        foreach (var r in reasons.Take(5))
        {
            Log($"restoring: {r}");
        }

        if (reasons.Count > 5)
        {
            Log($"restoring: ... and {reasons.Count - 5} more reasons");
        }

        if (dryRun)
        {
            return RunBuildScript(wt, [.. buildArgs, "-restore", "-build", .. extraArgs], out _);
        }

        // Never leave a record behind that predates this restore, whatever its outcome.
        if (File.Exists(statePath))
        {
            File.Delete(statePath);
        }

        RestoreFingerprint.Fingerprint? pre = null;
        try
        {
            pre = RestoreFingerprint.Compute(wt, buildArgs, []);
        }
        catch (Exception e) when (RestoreFingerprint.IsFingerprintError(e))
        {
            Log($"cannot fingerprint restore inputs ({e.Message}); the next build will restore again");
        }

        int restoreRc = RunBuildScript(wt, [.. buildArgs, "-restore", "-build", .. extraArgs], out _);
        if (restoreRc == 0 && pre is not null)
        {
            Log(RestoreFingerprint.Record(wt, statePath, pre, buildArgs) is { } refused
                ? $"not recording restore state: {refused}; the next build will restore again"
                : "recorded restore state; the next build skips restore while restore inputs and outputs are unchanged");
        }

        return restoreRc;
    }

    // eng/wasm/WasmToolCache.props reads these files with File.ReadAllText in every one of the ~2000
    // project evaluations of a build, because MSBuild caches imported XML but not property-function I/O.
    // Under endpoint protection each uncached open can cost hundreds of milliseconds. The props skip the
    // read when the property is already set, so read each file once here and pass the value through the
    // environment. The cache dir mirrors the props' anchoring rule (the main checkout of a git worktree).
    static readonly (string Name, string Path)[] s_evaluationVersionFiles =
    [
        ("EmscriptenVersion", "src/mono/browser/emscripten-version.txt"),
        ("WasmtimeVersion", "src/mono/wasi/wasmtime-version.txt"),
        ("WasiSdkVersion", "eng/wasm/wasi-sdk-version.txt"),
    ];

    internal static void PrimeEvaluationEnvironment(string wt, IDictionary<string, string?> env)
    {
        if (!File.Exists(Path.Combine(wt, "eng", "wasm", "WasmToolCache.props")))
        {
            return;
        }

        foreach (var (name, rel) in s_evaluationVersionFiles)
        {
            string file = Path.Combine(wt, rel);
            if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name)) && File.Exists(file))
            {
                env[name] = File.ReadAllText(file).Trim();
            }
        }

        if (string.IsNullOrEmpty(Environment.GetEnvironmentVariable("DOTNET_WASM_TOOL_CACHE_DIR"))
            && string.IsNullOrEmpty(Environment.GetEnvironmentVariable("WasmToolCacheDir")))
        {
            string anchor = wt;
            string gitPath = Path.Combine(wt, ".git");
            if (File.Exists(gitPath))
            {
                string text = File.ReadAllText(gitPath).Trim().Replace('\\', '/');
                if (text.StartsWith("gitdir:", StringComparison.Ordinal))
                {
                    string gitDir = text[7..].Trim();
                    int i = gitDir.IndexOf("/.git/worktrees/", StringComparison.Ordinal);
                    if (i >= 0 && Path.IsPathRooted(gitDir[..i]))
                    {
                        anchor = gitDir[..i];
                    }
                }
            }

            env["DOTNET_WASM_TOOL_CACHE_DIR"] = Path.Combine(anchor, ".dotnet", "wasm-tools") + Path.DirectorySeparatorChar;
        }
    }

    static int RunBuildScript(string wt, List<string> args, out bool restoreError)
    {
        string script = Path.Combine(wt, OperatingSystem.IsWindows() ? "build.cmd" : "build.sh");
        Log($"{script} {string.Join(' ', args)}");
        restoreError = false;
        if (Flag("dry-run"))
        {
            return 0;
        }

        var psi = new ProcessStartInfo(script) { WorkingDirectory = wt, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        ScrubDotnetEnvironment(psi.Environment);
        PrimeEvaluationEnvironment(wt, psi.Environment);
        psi.Environment[SlotHeldVariable] = "1";

        bool sawRestoreError = false;
        object gate = new();
        void OnLine(string? line, TextWriter writer)
        {
            if (line is null)
            {
                return;
            }

            lock (gate)
            {
                writer.WriteLine(line);
                sawRestoreError |= s_restoreError.IsMatch(line);
            }
        }

        using var proc = new Process { StartInfo = psi };
        proc.OutputDataReceived += (_, e) => OnLine(e.Data, Console.Out);
        proc.ErrorDataReceived += (_, e) => OnLine(e.Data, Console.Error);
        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        proc.WaitForExit();
        restoreError = sawRestoreError;
        return proc.ExitCode;
    }

    static Snapshot ClosestSnapshot(string wt, List<Snapshot> snaps)
    {
        Snapshot? best = null;
        int bestDistance = int.MaxValue;
        foreach (var s in snaps)
        {
            if (RunQuiet(wt, "git", "cat-file", "-e", s.Commit + "^{commit}") != 0)
            {
                continue;
            }

            int distance = int.Parse(GitOut(wt, "rev-list", "--count", $"{s.Commit}...HEAD").Trim());
            if (distance < bestDistance)
            {
                (best, bestDistance) = (s, distance);
            }
        }

        return best ?? throw new ToolException("no snapshot commit is known to this repository; run 'git fetch'");
    }

    // ---------------------------------------------------------------- refresh

    // A failed or interrupted background refresh is retried after this long rather than on every command.
    static readonly TimeSpan s_refreshRetryDelay = TimeSpan.FromHours(2);

    static string RefreshRequestStamp(Profile p) => Path.Combine(p.BuilderDir, "last-refresh-request");

    // Written whenever publish confirms that a snapshot of the latest main exists.
    static string UpToDateStamp(Profile p) => Path.Combine(p.BuilderDir, "last-up-to-date");

    static double RefreshHours() =>
        double.TryParse(Environment.GetEnvironmentVariable("BASELINE_BUILD_REFRESH_HOURS"), System.Globalization.NumberStyles.Float,
            System.Globalization.CultureInfo.InvariantCulture, out double h) ? h : 12;

    static DateTime? StampTime(string path) => File.Exists(path) ? File.GetLastWriteTimeUtc(path) : null;

    // How old the shared baseline is: time since the newest publish, or since publish last found main unchanged.
    static TimeSpan? BaselineAge(Profile p, List<Snapshot> snaps)
    {
        // Snapshots are ordered newest commit first; an older commit published later (--commit) doesn't count.
        DateTime? fresh = snaps.Count == 0 ? null : snaps[0].Created.UtcDateTime;
        if (StampTime(UpToDateStamp(p)) is { } upToDate && (fresh is null || upToDate > fresh))
        {
            fresh = upToDate;
        }

        return fresh is null ? null : DateTime.UtcNow - fresh.Value;
    }

    static void MarkUpToDate(Profile p, string target)
    {
        if (Opt("commit") is null)
        {
            File.WriteAllText(UpToDateStamp(p), target);
        }
    }

    static string? RefreshBlocker(Profile p, List<Snapshot> snaps)
    {
        double hours = RefreshHours();
        if (hours <= 0)
        {
            return "automatic refresh is disabled (BASELINE_BUILD_REFRESH_HOURS=0)";
        }

        if (BaselineAge(p, snaps) is not { } age)
        {
            return "no snapshot yet";
        }

        if (age < TimeSpan.FromHours(hours))
        {
            return $"fresh ({age.TotalHours:F1}h old, refresh after {hours:0.#}h)";
        }

        using (var probe = Locks.TryExclusive(p.BuilderLock))
        {
            if (probe is null)
            {
                return "a publish is in progress";
            }
        }

        if (StampTime(RefreshRequestStamp(p)) is { } requested && DateTime.UtcNow - requested < s_refreshRetryDelay)
        {
            return $"a refresh was started at {requested.ToLocalTime():HH:mm} and has not published yet; retrying after {s_refreshRetryDelay.TotalHours:0.#}h";
        }

        return null;
    }

    static void MaybeRefreshInBackground(Profile p)
    {
        if (Flag("no-refresh") || Flag("dry-run"))
        {
            return;
        }

        var snaps = ListSnapshots(p);
        if (snaps.Count == 0 || RefreshBlocker(p, snaps) is not null)
        {
            return;
        }

        Log($"the newest baseline is {BaselineAge(p, snaps)!.Value.TotalHours:F1}h old; advancing it to the latest main in the background");
        Directory.CreateDirectory(p.BuilderDir);
        File.WriteAllText(RefreshRequestStamp(p), DateTimeOffset.UtcNow.ToString("o"));
        SpawnBackgroundPublish(p);
    }

    // Unchanged tracked files get an old mtime so they look older than the snapshot's outputs.
    static int Retime(string wt, string snapshotCommit)
    {
        var changed = new HashSet<string>(GitLines(wt, "diff", "--name-only", "--no-renames", snapshotCommit), StringComparer.Ordinal);
        changed.UnionWith(GitLines(wt, "ls-files", "--others", "--exclude-standard"));
        var t = DateTimeOffset.FromUnixTimeSeconds(RetimeEpoch).UtcDateTime;
        foreach (var f in GitLines(wt, "ls-files"))
        {
            if (changed.Contains(f))
            {
                continue;
            }

            var fi = new FileInfo(Path.Combine(wt, f));
            if (fi.Exists && fi.LinkTarget is null)
            {
                fi.LastWriteTimeUtc = t;
            }
        }

        return changed.Count;
    }

    // A precompiled header records the absolute paths of the headers it was built from, so a relocated
    // one makes #pragma once and include guards miss the worktree's copies ("redefinition of ...") as
    // soon as a consumer recompiles. Recompile each one in place and give it back its old mtime, so
    // ninja keeps treating it and its consumers as up to date.
    static void RebuildPrecompiledHeaders(string artifacts)
    {
        string obj = Path.Combine(artifacts, "obj");
        if (!Directory.Exists(obj))
        {
            return;
        }

        var sw = Stopwatch.StartNew();
        var pchs = Directory.EnumerateFiles(obj, "*", SearchOption.AllDirectories)
            .Where(f => f.EndsWith(".pch", StringComparison.Ordinal) || f.EndsWith(".gch", StringComparison.Ordinal))
            .ToList();
        var failures = new System.Collections.Concurrent.ConcurrentBag<(string Pch, string Message)>();
        Parallel.ForEach(pchs, new ParallelOptions { MaxDegreeOfParallelism = Math.Max(1, Environment.ProcessorCount / 2) }, pch =>
        {
            string? buildDir = Path.GetDirectoryName(pch);
            while (buildDir is not null && !File.Exists(Path.Combine(buildDir, "build.ninja")))
            {
                buildDir = Path.GetDirectoryName(buildDir);
            }

            if (buildDir is null)
            {
                return;
            }

            string rel = Path.GetRelativePath(buildDir, pch).Replace('\\', '/');
            var (rc, command) = Capture(buildDir, NinjaPath(buildDir), "-t", "commands", "-s", rel);
            command = command.Trim();
            if (rc != 0 || command.Length == 0 || command.Contains('\n'))
            {
                failures.Add((pch, $"no single command ({command})"));
                return;
            }

            var mtime = File.GetLastWriteTimeUtc(pch);
            var (crc, output) = OperatingSystem.IsWindows()
                ? Capture(buildDir, "cmd.exe", "/d", "/c", command)
                : Capture(buildDir, "/bin/sh", "-c", command);
            if (crc != 0)
            {
                failures.Add((pch, output));
                return;
            }

            File.SetLastWriteTimeUtc(pch, mtime);
        });

        if (!failures.IsEmpty)
        {
            // A stale header would only fail later with confusing errors; make ninja rebuild these instead.
            foreach (var (pch, message) in failures)
            {
                Console.Error.WriteLine($"warning: could not rebuild {pch}; deleting it so the build recreates it:\n{message}");
                File.Delete(pch);
            }
        }

        Log($"rebuilt {pchs.Count} precompiled headers in {sw.Elapsed.TotalSeconds:F1}s");
    }

    // Backfills a snapshot's hash-cache record from a binlog of a full build at any root.
    static int RelocateCommand()
    {
        if (s_positional.Count != 3)
        {
            throw new ToolException("usage: relocate <artifacts> <oldRoot> <newRoot>");
        }

        Relocation.Relocate(CanonicalPath(Path.GetFullPath(s_positional[0], s_cwd)), CanonicalPath(s_positional[1]), CanonicalPath(s_positional[2]));
        return 0;
    }

    // ---------------------------------------------------------------- prune

    static void PruneSnapshots(Profile p, int keep, bool builderLockHeld)
    {
        foreach (var s in ListSnapshots(p).Skip(Math.Max(1, keep)))
        {
            using var exclusive = Locks.TryExclusive(s.LeaseLock);
            if (exclusive is null)
            {
                Log($"keeping {s.Id}: in use");
                continue;
            }

            string trash = Path.Combine(p.SnapshotsDir, $".trash-{Guid.NewGuid():N}");
            Directory.Move(s.Dir, trash);
            exclusive.Dispose();
            Directory.Delete(trash, recursive: true);
            Log($"deleted snapshot {s.Id}");
        }

        if (!Directory.Exists(p.SnapshotsDir))
        {
            return;
        }

        using var builderLock = builderLockHeld ? null : Locks.TryExclusive(p.BuilderLock);
        if (builderLockHeld || builderLock is not null)
        {
            foreach (var dir in Directory.EnumerateDirectories(p.SnapshotsDir, ".*"))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
    }

    // ---------------------------------------------------------------- heavy-build slots

    static int DefaultSlots() => int.Parse(Opt("slots") ?? Environment.GetEnvironmentVariable("BASELINE_BUILD_SLOTS") ?? Math.Max(1, Environment.ProcessorCount / 8).ToString());

    static string SlotPath(int i) => Path.Combine(s_root, "locks", $"slot-{i}.lock");

    // Set for every child of a slot holder, so a nested build-worktree or update-main does not wait for a second slot
    // (with one slot, that would deadlock).
    internal const string SlotHeldVariable = "BASELINE_BUILD_SLOT_HELD";

    static IDisposable? AcquireSlot(int slots)
    {
        if (Environment.GetEnvironmentVariable(SlotHeldVariable) is "1")
        {
            return null;
        }

        bool announced = false;
        while (true)
        {
            for (int i = 0; i < slots; i++)
            {
                if (Locks.TryExclusive(SlotPath(i)) is { } l)
                {
                    return l;
                }
            }

            if (!announced)
            {
                Log($"waiting for a free heavy-build slot ({slots} total)");
                announced = true;
            }

            Thread.Sleep(2000);
        }
    }

    // Runs any heavy command (for example a long test run) in a machine-wide slot. Inside a worktree it
    // also holds the worktree lock, so it never races a build of the same artifacts; nested
    // build-worktree calls from the command reuse that lock.
    static int ExecWithSlot()
    {
        if (s_passthrough.Count == 0)
        {
            throw new ToolException("usage: build-worktree --exec -- <command> [args...]");
        }

        string? wt = FindTopLevel(s_cwd);
        using var worktreeLock = wt is null ? null : LockWorktree(wt);
        using var slot = AcquireSlot(DefaultSlots());
        var psi = new ProcessStartInfo(s_passthrough[0]) { WorkingDirectory = s_cwd, UseShellExecute = false };
        foreach (var a in s_passthrough.Skip(1))
        {
            psi.ArgumentList.Add(a);
        }

        psi.Environment[SlotHeldVariable] = "1";
        if (wt is not null)
        {
            ScrubDotnetEnvironment(psi.Environment);
            psi.Environment[WorktreeLockHeldVariable] = WorktreeGitDir(wt);
        }

        using var proc = Process.Start(psi)!;
        proc.WaitForExit();
        return proc.ExitCode;
    }

    // ---------------------------------------------------------------- helpers

    static void CloneTree(string src, string dst)
    {
        if (!Directory.Exists(src))
        {
            return;
        }

        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        int rc;
        if (OperatingSystem.IsMacOS())
        {
            // clonefile(2) on APFS clones a whole directory tree in one call: copy-on-write, preserves mtimes.
            if (clonefile(src, dst, 0) == 0)
            {
                return;
            }

            rc = RunQuiet(null, "cp", "-c", "-R", src, dst);
            if (rc != 0)
            {
                rc = RunQuiet(null, "cp", "-R", "-p", src, dst);
            }
        }
        else if (OperatingSystem.IsWindows())
        {
            // CopyFile uses block cloning on ReFS / Dev Drive automatically.
            rc = RunQuiet(null, "robocopy", src, dst, "/E", "/SL", "/COPY:DAT", "/DCOPY:T", "/R:0", "/NFL", "/NDL", "/NJH", "/NJS", "/NP");
            rc = rc < 8 ? 0 : rc;
        }
        else
        {
            rc = RunQuiet(null, "cp", "-a", "--reflink=auto", src, dst);
        }

        if (rc != 0)
        {
            throw new ToolException($"failed to copy {src} -> {dst}");
        }
    }

    internal static void CloneFile(string src, string dst)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
        File.Delete(dst);
        if (OperatingSystem.IsMacOS() && clonefile(src, dst, 0) == 0)
        {
            return;
        }

        File.Copy(src, dst, overwrite: true);
    }

    // Resolves symlinks along existing path components (e.g. /tmp -> /private/tmp on macOS) even when leaf
    // segments do not exist yet, so snapshot/worktree roots match CMake and MSBuild's physical paths.
    internal static string CanonicalPath(string path)
    {
        string full = Path.GetFullPath(path);
        if (OperatingSystem.IsWindows())
        {
            return full;
        }

        var parts = new Queue<string>(full.Split('/', StringSplitOptions.RemoveEmptyEntries));
        string cur = "/";
        int links = 0;
        while (parts.TryDequeue(out var part))
        {
            if (part == ".")
            {
                continue;
            }

            if (part == "..")
            {
                cur = Path.GetDirectoryName(cur) ?? "/";
                continue;
            }

            string next = cur == "/" ? "/" + part : cur + "/" + part;
            if (!Path.Exists(next))
            {
                cur = next;
                while (parts.TryDequeue(out var rem))
                {
                    cur = Path.Combine(cur, rem);
                }

                return cur;
            }

            FileSystemInfo fsi = Directory.Exists(next) ? new DirectoryInfo(next) : new FileInfo(next);
            if (fsi.LinkTarget is { } target && ++links <= 40)
            {
                var rest = parts.ToList();
                parts.Clear();
                foreach (var tp in target.Split('/', StringSplitOptions.RemoveEmptyEntries))
                {
                    parts.Enqueue(tp);
                }

                foreach (var rp in rest)
                {
                    parts.Enqueue(rp);
                }

                if (target.StartsWith('/'))
                {
                    cur = "/";
                }
            }
            else
            {
                cur = next;
            }
        }

        return cur;
    }

    [DllImport("libc", SetLastError = true)]
    static extern int clonefile(string src, string dst, uint flags);

    static string? FindRepo(string dir) => FindTopLevel(dir);

    static string? FindTopLevel(string dir)
    {
        if (!Directory.Exists(dir))
        {
            return null;
        }

        var (rc, output) = Capture(dir, "git", "rev-parse", "--show-toplevel");
        return rc == 0 ? CanonicalPath(output.Trim()) : null;
    }

    static string DetectRemote(string repo)
    {
        foreach (var line in GitLines(repo, "remote", "-v"))
        {
            var parts = line.Split('\t', ' ');
            if (parts.Length >= 2 && Regex.IsMatch(parts[1], @"[/:]dotnet/runtime(\.git)?$", RegexOptions.IgnoreCase))
            {
                return parts[0];
            }
        }

        return "origin";
    }

    static void Git(string repo, params string[] args)
    {
        var (rc, output) = Capture(repo, "git", args);
        if (rc != 0)
        {
            throw new ToolException($"git {string.Join(' ', args)} failed in {repo}:\n{output}");
        }
    }

    internal static string GitOut(string repo, params string[] args)
    {
        var (rc, output) = Capture(repo, "git", ["-c", "core.quotepath=off", .. args]);
        return rc == 0 ? output : throw new ToolException($"git {string.Join(' ', args)} failed in {repo}:\n{output}");
    }

    static IEnumerable<string> GitLines(string repo, params string[] args) =>
        GitOut(repo, args).Split('\n', StringSplitOptions.RemoveEmptyEntries);

    internal static (int ExitCode, string Output) Capture(string? cwd, string file, params string[] args) =>
        CaptureConfigured(cwd, null, file, args);

    internal static (int ExitCode, string Output) CaptureConfigured(string? cwd, Action<ProcessStartInfo>? configure, string file, params string[] args)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        if (cwd is not null)
        {
            psi.WorkingDirectory = cwd;
        }

        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        configure?.Invoke(psi);

        using var proc = Process.Start(psi)!;
        var stderr = proc.StandardError.ReadToEndAsync();
        string stdout = proc.StandardOutput.ReadToEnd();
        proc.WaitForExit();
        return (proc.ExitCode, proc.ExitCode == 0 ? stdout : stdout + stderr.Result);
    }

    static int RunQuiet(string? cwd, string file, params string[] args) => Capture(cwd, file, args).ExitCode;

    static int RunToLog(string cwd, string logPath, string file, string[] args)
    {
        var psi = new ProcessStartInfo(file) { WorkingDirectory = cwd, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        ScrubDotnetEnvironment(psi.Environment);
        psi.Environment.Remove("USE_SCCACHE");
        psi.Environment[SlotHeldVariable] = "1";
        using var log = new StreamWriter(logPath, append: true) { AutoFlush = true };
        using var proc = new Process { StartInfo = psi };
        object gate = new();
        proc.OutputDataReceived += (_, e) => { if (e.Data is not null) { lock (gate) { log.WriteLine(e.Data); } } };
        proc.ErrorDataReceived += (_, e) => { if (e.Data is not null) { lock (gate) { log.WriteLine(e.Data); } } };
        proc.Start();
        proc.BeginOutputReadLine();
        proc.BeginErrorReadLine();
        proc.WaitForExit();
        return proc.ExitCode;
    }

    internal static string NinjaPath(string buildDir)
    {
        var cache = Path.Combine(buildDir, "CMakeCache.txt");
        if (File.Exists(cache))
        {
            foreach (var line in File.ReadLines(cache))
            {
                if (line.StartsWith("CMAKE_MAKE_PROGRAM:", StringComparison.Ordinal))
                {
                    string path = line[(line.IndexOf('=') + 1)..];
                    if (File.Exists(path))
                    {
                        return path;
                    }
                }
            }
        }

        return "ninja";
    }

    // Every command line ninja may have logged. compdb skips edges without inputs (e.g. CMake
    // ExternalProject mkdir stamps), so add the commands for the default targets too.
    internal static IEnumerable<string> NinjaCommands(string buildDir)
    {
        string ninja = NinjaPath(buildDir);
        var (rc, output) = Capture(buildDir, ninja, "-t", "compdb");
        if (rc != 0)
        {
            throw new ToolException($"ninja -t compdb failed in {buildDir}:\n{output}");
        }

        using var doc = JsonDocument.Parse(output);
        var commands = new HashSet<string>(doc.RootElement.EnumerateArray().Select(e => e.GetProperty("command").GetString()!), StringComparer.Ordinal);
        (rc, output) = Capture(buildDir, ninja, "-t", "commands");
        if (rc == 0)
        {
            commands.UnionWith(output.Split('\n', StringSplitOptions.RemoveEmptyEntries));
        }

        return commands;
    }

    static int NinjaDryRunSteps(string buildDir)
    {
        var (_, output) = Capture(buildDir, NinjaPath(buildDir), "-n");
        return output.Split('\n').Count(l => l.StartsWith('['));
    }
}

sealed class ToolException(string message) : Exception(message);

// Decides whether 'build-worktree' can skip NuGet restore. A fingerprint of everything that can change restore
// results (build arguments, the working tree, environment, SDK, NuGet configuration) and of the restore
// outputs themselves (artifacts/obj restore files, restored package directories) is recorded after a
// successful restore. Restore is skipped only when the current fingerprint matches the record exactly;
// any missing, unreadable or mismatching state means restore. Ported from the strict Python prototype
// (restore_decision.py), with two deliberate relaxations to keep it cheap enough to run on every build:
//   - Only the path, not the content, of source files (.cs, .cpp, ...) is part of the fingerprint.
//     MSBuild evaluation and NuGet only see those files as glob results; no evaluation in this repo
//     reads their content.
//   - Trees outside the repo (SDK, packages) and restore outputs are fingerprinted by path, size and
//     mtime instead of content. NuGet and the SDK never modify these files in place without
//     changing their mtime.
static class RestoreFingerprint
{
    const int Version = 1;

    static readonly HashSet<string> s_sourceExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".cs", ".vb", ".fs", ".c", ".cc", ".cpp", ".cxx", ".h", ".hpp", ".hxx", ".inl", ".inc", ".il", ".s", ".asm", ".md",
    };

    // Session-volatile variables that don't affect MSBuild or NuGet.
    static readonly HashSet<string> s_envDeny = new(StringComparer.Ordinal)
    {
        "_", "PWD", "OLDPWD", "SHLVL", "TERM", "TERM_PROGRAM", "TERM_PROGRAM_VERSION", "TERM_SESSION_ID",
        "SSH_AUTH_SOCK", "SSH_AGENT_PID", "GH_TOKEN", "GITHUB_TOKEN", "COLORTERM", "LINES", "COLUMNS",
        "SECURITYSESSIONID", "__CF_USER_TEXT_ENCODING", "LOGNAME", "DOTNET_CLI_TELEMETRY_SESSIONID",
        // Logging switches; the binlog reader used for scoped builds sets them in-process.
        "MSBUILDLOGIMPORTS", "MSBUILDTARGETOUTPUTLOGGING",
    };

    static readonly string[] s_envDenyPrefixes = ["COPILOT_", "VSCODE_", "ITERM_", "XPC_", "Apple_", "__CFBundle", "BASELINE_BUILD_"];

    static readonly string[] s_outputNames = ["project.assets.json", "project.nuget.cache", "nuget.dgspec.json"];

    public sealed class Fingerprint
    {
        public int Version { get; set; }
        public List<string> Args { get; set; } = [];
        public string Head { get; set; } = "";
        public SortedDictionary<string, string> Inputs { get; set; } = new(StringComparer.Ordinal);
        public SortedDictionary<string, string> Ignored { get; set; } = new(StringComparer.Ordinal);
        public SortedDictionary<string, string> Env { get; set; } = new(StringComparer.Ordinal);
        public SortedDictionary<string, string> External { get; set; } = new(StringComparer.Ordinal);
        public SortedDictionary<string, string> Outputs { get; set; } = new(StringComparer.Ordinal);
    }

    // One record per set of build arguments, so alternating between e.g. a full build and a subset build
    // doesn't force restores. A restore for any arguments changes the shared outputs and so
    // invalidates the other records.
    public static string StatePath(string artifacts, IReadOnlyList<string> args) =>
        Path.Combine(artifacts, ".baseline-build-restore", Sha(Encoding.UTF8.GetBytes(string.Join('\0', args))) + ".json");

    public static List<string> Decide(string wt, string statePath, IReadOnlyList<string> args)
    {
        if (!File.Exists(statePath))
        {
            return ["there is no record of a restore with these build arguments in this worktree"];
        }

        Fingerprint? recorded;
        try
        {
            recorded = JsonSerializer.Deserialize<Fingerprint>(File.ReadAllText(statePath));
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            return [$"the restore record is unreadable ({e.Message})"];
        }

        if (recorded is null || recorded.Version != Version)
        {
            return ["the restore record has an old format"];
        }

        Fingerprint current;
        var missing = new List<string>();
        try
        {
            current = Compute(wt, args, missing);
        }
        catch (Exception e) when (IsFingerprintError(e))
        {
            return [$"cannot fingerprint restore inputs ({e.Message})"];
        }

        var reasons = new List<string>();
        if (!recorded.Args.SequenceEqual(current.Args))
        {
            reasons.Add($"build arguments changed: '{string.Join(' ', recorded.Args)}' -> '{string.Join(' ', current.Args)}'");
        }

        reasons.AddRange(Differences("file", BuildFiles(recorded.Inputs), BuildFiles(current.Inputs)));
        reasons.AddRange(Differences("ignored file", recorded.Ignored, current.Ignored));
        reasons.AddRange(Differences("environment variable", recorded.Env, current.Env));
        reasons.AddRange(Differences("external input", recorded.External, current.External));
        // Restore outputs that appeared since (e.g. scoped test builds restoring test projects) don't
        // invalidate what the recorded restore produced.
        var outputs = Differences("restore output", recorded.Outputs, current.Outputs, includeAdded: false).ToList();
        if (outputs.Count > 0)
        {
            reasons.Add($"{outputs.Count} restore outputs differ from the last restore, e.g. {outputs[0]}");
        }

        if (missing.Count > 0)
        {
            reasons.Add($"{missing.Count} restored package files are missing, e.g. {missing[0]}");
        }

        return reasons;
    }

    // Call after a successful restore with the fingerprint taken just before it. Returns why nothing was
    // recorded, or null. External inputs aren't compared: restore itself installs the SDK and toolset,
    // and the record holds their post-restore state, which the next Decide checks.
    public static string? Record(string wt, string statePath, Fingerprint pre, IReadOnlyList<string> args)
    {
        try
        {
            var missing = new List<string>();
            var post = Compute(wt, args, missing);
            var drift = new List<string>();
            if (pre.Head != post.Head)
            {
                drift.Add("HEAD moved");
            }

            drift.AddRange(Differences("file", BuildFiles(pre.Inputs), BuildFiles(post.Inputs)));
            drift.AddRange(Differences("ignored file", pre.Ignored, post.Ignored));
            drift.AddRange(Differences("environment variable", pre.Env, post.Env));
            if (drift.Count > 0)
            {
                return $"restore inputs changed while restoring ({string.Join("; ", drift.Take(3))})";
            }

            if (missing.Count > 0)
            {
                return $"{missing.Count} restored package files are missing, e.g. {missing[0]}";
            }

            Directory.CreateDirectory(Path.GetDirectoryName(statePath)!);
            string tmp = $"{statePath}.{Environment.ProcessId}.tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(post));
            File.Move(tmp, statePath, overwrite: true);
            return null;
        }
        catch (Exception e) when (IsFingerprintError(e))
        {
            return $"cannot fingerprint restore inputs ({e.Message})";
        }
    }

    public static bool IsFingerprintError(Exception e) =>
        e is IOException or UnauthorizedAccessException or ToolException or JsonException or InvalidOperationException or KeyNotFoundException;

    public static Fingerprint Compute(string wt, IReadOnlyList<string> args, List<string> missing)
    {
        var fp = new Fingerprint
        {
            Version = Version,
            Args = [.. args],
            Head = Cli.GitOut(wt, "rev-parse", "HEAD").Trim(),
        };

        TrackedInputs(wt, fp.Inputs);
        IgnoredInputs(wt, fp.Ignored);
        foreach (System.Collections.DictionaryEntry e in Environment.GetEnvironmentVariables())
        {
            string key = (string)e.Key;
            if (!s_envDeny.Contains(key) && !Cli.IsHostDotnetVariable(key) && !s_envDenyPrefixes.Any(p => key.StartsWith(p, StringComparison.Ordinal)))
            {
                fp.Env[key] = Sha(Encoding.UTF8.GetBytes((string?)e.Value ?? ""));
            }
        }

        External(wt, fp.External);
        Outputs(wt, fp.Outputs, missing);
        return fp;
    }

    // Records written before non-build files were excluded still list them.
    static Dictionary<string, string> BuildFiles(IDictionary<string, string> inputs) =>
        inputs.Where(kv => !IsNonBuildFile(kv.Key)).ToDictionary(StringComparer.Ordinal);

    static IEnumerable<string> Differences(string what, IDictionary<string, string> before, IDictionary<string, string> after, bool includeAdded = true)
    {
        foreach (var (key, value) in before)
        {
            if (!after.TryGetValue(key, out var now))
            {
                yield return $"{what} {key} was removed";
            }
            else if (now != value)
            {
                yield return $"{what} {key} changed";
            }
        }

        foreach (var key in after.Keys.Where(k => includeAdded && !before.ContainsKey(k)))
        {
            yield return $"{what} {key} was added";
        }
    }

    static bool IsSource(string path) => s_sourceExtensions.Contains(Path.GetExtension(path));

    // Repository files that no build reads: agent and CI configuration, documentation, and top-level
    // markdown. Adding, removing or editing them neither needs a restore nor rebuilds anything.
    internal static bool IsNonBuildFile(string path) =>
        path.StartsWith(".github/", StringComparison.Ordinal)
        || path.StartsWith("docs/", StringComparison.Ordinal)
        || (!path.Contains('/') && path.EndsWith(".md", StringComparison.OrdinalIgnoreCase));

    // Tracked files by blob id, plus working-tree modifications and untracked (non-ignored) files.
    static void TrackedInputs(string wt, IDictionary<string, string> map)
    {
        foreach (var entry in Cli.GitOut(wt, "ls-files", "-s", "-z").Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            int tab = entry.IndexOf('\t');
            string path = entry[(tab + 1)..];
            if (!IsNonBuildFile(path))
            {
                map[path] = IsSource(path) ? "source" : entry[..tab].Split(' ')[1];
            }
        }

        var dirty = new List<string>();
        foreach (var rec in Cli.GitOut(wt, "status", "--porcelain=v1", "-z", "-uall", "--no-renames", "--ignore-submodules=all").Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            string path = rec[3..];
            if (IsNonBuildFile(path))
            {
                continue;
            }

            if (!File.Exists(Path.Combine(wt, path)))
            {
                map[path] = "deleted";
            }
            else if (IsSource(path))
            {
                map[path] = "source";
            }
            else
            {
                dirty.Add(path);
            }
        }

        foreach (var (path, oid) in dirty.Zip(HashObjects(wt, dirty)))
        {
            map[path] = oid;
        }
    }

    internal static List<string> HashObjects(string wt, List<string> paths)
    {
        if (paths.Count == 0)
        {
            return [];
        }

        var psi = new ProcessStartInfo("git") { WorkingDirectory = wt, RedirectStandardInput = true, RedirectStandardOutput = true, UseShellExecute = false };
        psi.ArgumentList.Add("hash-object");
        psi.ArgumentList.Add("--stdin-paths");
        using var proc = Process.Start(psi)!;
        var output = proc.StandardOutput.ReadToEndAsync();
        proc.StandardInput.Write(string.Join('\n', paths) + "\n");
        proc.StandardInput.Close();
        proc.WaitForExit();
        var oids = output.Result.Split('\n', StringSplitOptions.RemoveEmptyEntries).ToList();
        return proc.ExitCode == 0 && oids.Count == paths.Count ? oids : throw new ToolException("git hash-object failed");
    }

    // Ignored files outside artifacts/ and .dotnet/ that MSBuild or NuGet could import (*.user, local
    // Directory.Build.props, ...). Ignored directories are fingerprinted as a whole.
    static void IgnoredInputs(string wt, IDictionary<string, string> map)
    {
        foreach (var rec in Cli.GitOut(wt, "ls-files", "-o", "-i", "--exclude-standard", "--directory", "-z").Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (rec.StartsWith("artifacts/", StringComparison.Ordinal) || rec.StartsWith(".dotnet/", StringComparison.Ordinal)
                || rec.StartsWith(".packages/", StringComparison.Ordinal) || rec.Contains("__pycache__") || rec.EndsWith(".binlog", StringComparison.Ordinal))
            {
                continue;
            }

            string full = Path.Combine(wt, rec.TrimEnd('/'));
            map[rec] = rec.EndsWith('/') ? TreeSignature(full) : FileSignature(full);
        }
    }

    static void External(string wt, IDictionary<string, string> map)
    {
        using var globalJson = JsonDocument.Parse(File.ReadAllText(Path.Combine(wt, "global.json")));
        var root = globalJson.RootElement;
        string dotnet = Path.Combine(wt, ".dotnet");
        string sdkVersion = root.TryGetProperty("sdk", out var sdk) && sdk.TryGetProperty("version", out var v) ? v.GetString()! : "";
        map["sdk"] = TreeSignature(Path.Combine(dotnet, "sdk", sdkVersion));
        map["sdk-manifests"] = TreeSignature(Path.Combine(dotnet, "sdk-manifests"));
        map["packs"] = TreeSignature(Path.Combine(dotnet, "packs"));
        map["toolset"] = TreeSignature(Path.Combine(wt, "artifacts", "toolset"));
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        map["user-msbuild"] = TreeSignature(Path.Combine(home, ".local", "share", "Microsoft", "MSBuild"));

        var configs = new List<string>();
        for (var d = new DirectoryInfo(wt); d is not null; d = d.Parent)
        {
            configs.AddRange(d.EnumerateFiles().Where(f => f.Name.Equals("nuget.config", StringComparison.OrdinalIgnoreCase)).Select(f => f.FullName));
        }

        configs.Add(Path.Combine(home, ".nuget", "NuGet", "NuGet.Config"));
        foreach (var dir in new[] { Path.Combine(home, ".nuget", "config"), "/Library/Application Support/NuGet/Config", "/etc/opt/NuGet/Config" })
        {
            if (Directory.Exists(dir))
            {
                configs.AddRange(Directory.EnumerateFiles(dir));
            }
        }

        foreach (var config in configs.Where(File.Exists))
        {
            map["nuget-config:" + config] = FileSignature(config);
        }

        string packages = Environment.GetEnvironmentVariable("NUGET_PACKAGES") is { Length: > 0 } np ? np : Path.Combine(home, ".nuget", "packages");
        if (root.TryGetProperty("msbuild-sdks", out var sdks))
        {
            foreach (var s in sdks.EnumerateObject())
            {
                map["msbuild-sdk:" + s.Name] = TreeSignature(Path.Combine(packages, s.Name.ToLowerInvariant(), s.Value.GetString()!.ToLowerInvariant()));
            }
        }
    }

    static void Outputs(string wt, IDictionary<string, string> map, List<string> missing)
    {
        string obj = Path.Combine(wt, "artifacts", "obj");
        if (!Directory.Exists(obj))
        {
            missing.Add(obj);
            return;
        }

        var packageDirs = new HashSet<string>(StringComparer.Ordinal);
        var opts = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var file in Directory.EnumerateFiles(obj, "*", opts))
        {
            string name = Path.GetFileName(file);
            if (!s_outputNames.Contains(name) && !name.EndsWith(".nuget.g.props", StringComparison.Ordinal) && !name.EndsWith(".nuget.g.targets", StringComparison.Ordinal))
            {
                continue;
            }

            map[Path.GetRelativePath(wt, file)] = StatSignature(file);
            if (name != "project.nuget.cache")
            {
                continue;
            }

            using var cache = JsonDocument.Parse(File.ReadAllBytes(file));
            if (!cache.RootElement.TryGetProperty("success", out var ok) || !ok.GetBoolean())
            {
                missing.Add($"{file} (restore did not succeed)");
            }

            if (cache.RootElement.TryGetProperty("expectedPackageFiles", out var expected))
            {
                foreach (var pkg in expected.EnumerateArray())
                {
                    packageDirs.Add(Path.GetDirectoryName(pkg.GetString()!)!);
                }
            }
        }

        var signatures = new System.Collections.Concurrent.ConcurrentDictionary<string, string>();
        Parallel.ForEach(packageDirs, dir => signatures[dir] = TreeSignature(dir));
        foreach (var (dir, sig) in signatures)
        {
            // The .sha512 marker is written last when NuGet extracts a package; without it the
            // package is incomplete.
            if (sig == "missing" || !Directory.EnumerateFiles(dir, "*.nupkg.sha512").Any())
            {
                missing.Add(dir);
            }

            map["package:" + dir] = sig;
        }
    }

    static string Sha(ReadOnlySpan<byte> data) => Convert.ToHexStringLower(SHA256.HashData(data))[..24];

    static string FileSignature(string path)
    {
        try
        {
            return Sha(File.ReadAllBytes(path));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return "missing";
        }
    }

    static string StatSignature(string path)
    {
        var fi = new FileInfo(path);
        return fi.Exists ? $"{fi.Length}:{fi.LastWriteTimeUtc.Ticks}" : "missing";
    }

    // Path, size and mtime of every entry below dir. Symlinks are recorded by target, not followed.
    static string TreeSignature(string dir)
    {
        if (!Directory.Exists(dir))
        {
            return "missing";
        }

        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        var pending = new Stack<DirectoryInfo>();
        pending.Push(new DirectoryInfo(dir));
        var opts = new EnumerationOptions { AttributesToSkip = 0, IgnoreInaccessible = false };
        while (pending.TryPop(out var d))
        {
            foreach (var e in d.EnumerateFileSystemInfos("*", opts).OrderBy(e => e.Name, StringComparer.Ordinal))
            {
                string rel = Path.GetRelativePath(dir, e.FullName);
                string sig = e.LinkTarget is { } target ? "->" + target
                    : e is FileInfo f ? $"{f.Length}:{f.LastWriteTimeUtc.Ticks}"
                    : "d";
                hash.AppendData(Encoding.UTF8.GetBytes(rel + "\0" + sig + "\n"));
                if (e is DirectoryInfo sub && e.LinkTarget is null)
                {
                    pending.Push(sub);
                }
            }
        }

        return Convert.ToHexStringLower(hash.GetHashAndReset())[..24];
    }
}

// Cross-process locks via FileStream sharing modes, which map to flock(2) on Unix and to share
// modes on Windows. They are released automatically if the holder crashes.
static class Locks
{
    public static FileStream? TryExclusive(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        try
        {
            return new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        }
        catch (IOException)
        {
            return null;
        }
    }

    public static FileStream WaitExclusive(string path, string what)
    {
        bool announced = false;
        while (true)
        {
            if (TryExclusive(path) is { } l)
            {
                return l;
            }

            if (!announced)
            {
                Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] waiting for {what}");
                announced = true;
            }

            Thread.Sleep(2000);
        }
    }

    public static FileStream? Shared(string path)
    {
        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch (IOException)
        {
            return null;
        }
    }
}

// Makes a copied artifacts tree valid at a new repo root without rebuilding.
static class Relocation
{
    public static void Relocate(string artifacts, string oldRoot, string newRoot)
    {
        var sw = Stopwatch.StartNew();
        oldRoot = oldRoot.TrimEnd('/');
        newRoot = newRoot.TrimEnd('/');
        byte[] oldB = Encoding.UTF8.GetBytes(oldRoot), newB = Encoding.UTF8.GetBytes(newRoot);

        // 1. Ninja logs record a hash of each edge's command line, which embeds absolute paths. Map old
        //    hashes to new ones using the commands from the (still old-path) build.ninja plus catalogs.
        var buildDirs = Directory.EnumerateFiles(artifacts, ".ninja_log", SearchOption.AllDirectories).Select(f => Path.GetDirectoryName(f)!).ToList();
        int remapped = 0, unmapped = 0;
        foreach (var dir in buildDirs)
        {
            var commands = new HashSet<string>(Cli.NinjaCommands(dir), StringComparer.Ordinal);
            string catalog = Path.Combine(dir, ".baseline-build-catalog.json");
            if (File.Exists(catalog))
            {
                commands.UnionWith(JsonSerializer.Deserialize<string[]>(File.ReadAllText(catalog))!);
            }

            var (r, u) = RewriteNinjaLog(Path.Combine(dir, ".ninja_log"), commands, oldRoot, newRoot, oldB, newB);
            remapped += r;
            unmapped += u;
            RewriteNinjaDeps(Path.Combine(dir, ".ninja_deps"), oldB, newB);
        }

        // 2. CMake names object dirs for sources outside the project dir after their absolute path:
        //    <target>.dir/<abs source path>/foo.c.o.
        int moved = 0;
        var opts = new EnumerationOptions { RecurseSubdirectories = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var dir in Directory.EnumerateDirectories(artifacts, "*.dir", opts).ToList())
        {
            var src = dir + oldRoot;
            if (!Directory.Exists(src))
            {
                continue;
            }

            var dst = dir + newRoot;
            Directory.CreateDirectory(Path.GetDirectoryName(dst)!);
            Directory.Move(src, dst);
            for (var p = Path.GetDirectoryName(src)!; p.Length > dir.Length && !Directory.EnumerateFileSystemEntries(p).Any(); p = Path.GetDirectoryName(p)!)
            {
                Directory.Delete(p);
            }

            moved++;
        }

        // 3. Text files (build.ninja, CMakeCache.txt, depfiles, .props, .json, ...) with the old root.
        int rewritten = 0;
        foreach (var file in Directory.EnumerateFiles(artifacts, "*", opts))
        {
            if (Path.GetFileName(file) is ".ninja_log" or ".ninja_deps"
                || file.EndsWith(".binlog", StringComparison.OrdinalIgnoreCase)
                || file.EndsWith(".gz", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var fi = new FileInfo(file);
            if (fi.Length == 0 || fi.Length > 64 << 20)
            {
                continue;
            }

            var data = File.ReadAllBytes(file);
            if (Array.IndexOf(data, (byte)0, 0, Math.Min(data.Length, 8192)) >= 0 || data.AsSpan().IndexOf(oldB) < 0)
            {
                continue;
            }

            var mtime = fi.LastWriteTimeUtc;
            File.WriteAllBytes(file, Replace(data, oldB, newB));
            File.SetLastWriteTimeUtc(file, mtime);
            rewritten++;
        }

        Console.WriteLine($"[{DateTime.Now:HH:mm:ss}] relocated: {buildDirs.Count} ninja dirs ({remapped} log entries remapped, {unmapped} unmapped), {moved} object dirs moved, {rewritten} text files rewritten in {sw.Elapsed.TotalSeconds:F1}s");
    }

    static (int Remapped, int Unmapped) RewriteNinjaLog(string path, HashSet<string> commands, string oldRoot, string newRoot, byte[] oldB, byte[] newB)
    {
        var lines = File.ReadAllLines(path);
        if (lines.Length == 0)
        {
            return (0, 0);
        }

        Func<byte[], ulong> hash = lines[0].Trim() switch
        {
            "# ninja log v7" => b => RapidHash.Hash(b),
            "# ninja log v5" or "# ninja log v6" => b => MurmurHash64A(b),
            _ => throw new ToolException($"unsupported ninja log format '{lines[0]}' in {path}"),
        };

        var map = new Dictionary<ulong, ulong>();
        foreach (var cmd in commands)
        {
            var bytes = Encoding.UTF8.GetBytes(cmd);
            map[hash(bytes)] = hash(Replace(bytes, oldB, newB));
        }

        int remapped = 0, unmapped = 0;
        for (int i = 1; i < lines.Length; i++)
        {
            var f = lines[i].Split('\t');
            if (f.Length != 5)
            {
                continue;
            }

            f[3] = f[3].Replace(oldRoot, newRoot, StringComparison.Ordinal);
            if (map.TryGetValue(Convert.ToUInt64(f[4], 16), out var newHash))
            {
                f[4] = newHash.ToString("x");
                remapped++;
            }
            else
            {
                unmapped++;
            }

            lines[i] = string.Join('\t', f);
        }

        var mtime = File.GetLastWriteTimeUtc(path);
        File.WriteAllText(path, string.Join('\n', lines) + "\n");
        File.SetLastWriteTimeUtc(path, mtime);
        return (remapped, unmapped);
    }

    // .ninja_deps v4: "# ninjadeps\n", int32 version, then records prefixed by a uint32 size whose high bit
    // marks a deps record. Path records are a NUL-padded path followed by a uint32 checksum (~id).
    static void RewriteNinjaDeps(string path, byte[] oldB, byte[] newB)
    {
        if (!File.Exists(path))
        {
            return;
        }

        var mtime = File.GetLastWriteTimeUtc(path);
        var data = File.ReadAllBytes(path);
        const int HeaderSize = 12 + 4;
        if (data.Length < HeaderSize || BitConverter.ToInt32(data, 12) != 4)
        {
            throw new ToolException($"unsupported .ninja_deps format in {path}");
        }

        var ms = new MemoryStream(data.Length + 4096);
        ms.Write(data, 0, HeaderSize);
        var w = new BinaryWriter(ms);
        int pos = HeaderSize;
        while (pos + 4 <= data.Length)
        {
            uint size = BitConverter.ToUInt32(data, pos);
            int len = (int)(size & 0x7fffffff);
            if (pos + 4 + len > data.Length)
            {
                break; // Truncated tail from an interrupted write; ninja ignores it too.
            }

            var rec = data.AsSpan(pos + 4, len);
            if ((size & 0x80000000) != 0)
            {
                w.Write(size);
                w.Write(rec);
            }
            else
            {
                int pathLen = len - 4;
                while (pathLen > 0 && rec[pathLen - 1] == 0)
                {
                    pathLen--;
                }

                var p = Replace(rec[..pathLen].ToArray(), oldB, newB);
                int padded = (p.Length + 3) & ~3;
                w.Write((uint)(padded + 4));
                w.Write(p);
                for (int i = p.Length; i < padded; i++)
                {
                    w.Write((byte)0);
                }

                w.Write(rec[^4..]);
            }

            pos += 4 + len;
        }

        w.Flush();
        File.WriteAllBytes(path, ms.ToArray());
        File.SetLastWriteTimeUtc(path, mtime);
    }

    static byte[] Replace(byte[] data, byte[] o, byte[] n)
    {
        var span = data.AsSpan();
        int idx = span.IndexOf(o);
        if (idx < 0)
        {
            return data;
        }

        var ms = new MemoryStream(data.Length + 64);
        while (idx >= 0)
        {
            ms.Write(span[..idx]);
            ms.Write(n);
            span = span[(idx + o.Length)..];
            idx = span.IndexOf(o);
        }

        ms.Write(span);
        return ms.ToArray();
    }

    // Ninja <= 1.12 (log v5/v6).
    static ulong MurmurHash64A(byte[] key)
    {
        const ulong Seed = 0xDECAFBADDECAFBADUL, M = 0xc6a4a7935bd1e995UL;
        const int R = 47;
        int len = key.Length, o = 0;
        ulong h = Seed ^ ((ulong)len * M);
        while (len - o >= 8)
        {
            ulong k = BitConverter.ToUInt64(key, o);
            k *= M;
            k ^= k >> R;
            k *= M;
            h ^= k;
            h *= M;
            o += 8;
        }

        int rem = len - o;
        if (rem > 0)
        {
            for (int i = rem - 1; i >= 0; i--)
            {
                h ^= (ulong)key[o + i] << (8 * i);
            }

            h *= M;
        }

        h ^= h >> R;
        h *= M;
        h ^= h >> R;
        return h;
    }
}

// rapidhash (fast variant, default seed and secrets), as used by ninja >= 1.13 for .ninja_log v7.
static class RapidHash
{
    const ulong Seed = 0xbdd89aa982704029UL;
    static readonly ulong[] s_secret = [0x2d358dccaa6c78a5UL, 0x8bb84b93962eacc9UL, 0x4b33a62ed433d4a3UL];

    static void Mum(ref ulong a, ref ulong b)
    {
        ulong hi = Math.BigMul(a, b, out ulong lo);
        a = lo;
        b = hi;
    }

    static ulong Mix(ulong a, ulong b)
    {
        Mum(ref a, ref b);
        return a ^ b;
    }

    static ulong R64(ReadOnlySpan<byte> p, int o) => BitConverter.ToUInt64(p[o..(o + 8)]);

    static ulong R32(ReadOnlySpan<byte> p, int o) => BitConverter.ToUInt32(p[o..(o + 4)]);

    public static ulong Hash(ReadOnlySpan<byte> p)
    {
        var s = s_secret;
        int len = p.Length;
        ulong seed = Seed;
        seed ^= Mix(seed ^ s[0], s[1]) ^ (ulong)len;
        ulong a, b;
        if (len <= 16)
        {
            if (len >= 4)
            {
                int plast = len - 4;
                a = (R32(p, 0) << 32) | R32(p, plast);
                int delta = (len & 24) >> (len >> 3);
                b = (R32(p, delta) << 32) | R32(p, plast - delta);
            }
            else if (len > 0)
            {
                a = ((ulong)p[0] << 56) | ((ulong)p[len >> 1] << 32) | p[len - 1];
                b = 0;
            }
            else
            {
                a = b = 0;
            }
        }
        else
        {
            int i = len, o = 0;
            if (i > 48)
            {
                ulong see1 = seed, see2 = seed;
                while (i >= 96)
                {
                    seed = Mix(R64(p, o) ^ s[0], R64(p, o + 8) ^ seed);
                    see1 = Mix(R64(p, o + 16) ^ s[1], R64(p, o + 24) ^ see1);
                    see2 = Mix(R64(p, o + 32) ^ s[2], R64(p, o + 40) ^ see2);
                    seed = Mix(R64(p, o + 48) ^ s[0], R64(p, o + 56) ^ seed);
                    see1 = Mix(R64(p, o + 64) ^ s[1], R64(p, o + 72) ^ see1);
                    see2 = Mix(R64(p, o + 80) ^ s[2], R64(p, o + 88) ^ see2);
                    o += 96;
                    i -= 96;
                }

                if (i >= 48)
                {
                    seed = Mix(R64(p, o) ^ s[0], R64(p, o + 8) ^ seed);
                    see1 = Mix(R64(p, o + 16) ^ s[1], R64(p, o + 24) ^ see1);
                    see2 = Mix(R64(p, o + 32) ^ s[2], R64(p, o + 40) ^ see2);
                    o += 48;
                    i -= 48;
                }

                seed ^= see1 ^ see2;
            }

            if (i > 16)
            {
                seed = Mix(R64(p, o) ^ s[2], R64(p, o + 8) ^ seed ^ s[1]);
                if (i > 32)
                {
                    seed = Mix(R64(p, o + 16) ^ s[2], R64(p, o + 24) ^ seed);
                }
            }

            a = R64(p, o + i - 16);
            b = R64(p, o + i - 8);
        }

        a ^= s[1];
        b ^= seed;
        Mum(ref a, ref b);
        return Mix(a ^ s[0] ^ (ulong)len, b ^ s[1]);
    }
}

// MSBuild keeps a few caches whose content is a hash over inputs that include absolute paths:
// `*.CoreCompileInputs.cache`, `*.genbundle.cache` and similar (written by the `Hash` task) and the
// settings hash in the `*.assets.cache` header (ResolvePackageAssets). After relocation those hashes
// no longer match, so CoreCompile, crossgen bundling etc. rerun on the first build. At publish we record
// each cache's inputs from the binlog with the root templated; at seed we recompute the hash for the
// snapshot root and, only if it matches the file, write the hash for the new root (mtime preserved).
static class BuildCaches
{
    public const string FileName = "build-caches.json.gz";
    const string RootToken = "$(BaselineBuildRoot)";

    static readonly string[] s_assetsLists = ["PackageReferences", "ExpectedPlatformPackages", "RuntimeFrameworks", "SatelliteResourceLanguages", "ShimRuntimeIdentifiers"];

    public sealed record HashCache(string File, bool IgnoreCase, List<string> Items);
    public sealed record AssetsItem(string Text, string Version, string Publish);
    public sealed record AssetsCache(string File, Dictionary<string, string> Props, Dictionary<string, List<AssetsItem>> Lists);
    public sealed record Data(List<HashCache> Hashes, List<AssetsCache> Assets);

    public static (int Hashes, int Assets) Extract(string binlog, string outPath, string? root = null)
    {
        var build = SL.BinaryLog.ReadBuild(binlog);
        root ??= Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(Path.GetDirectoryName(binlog))))!;
        string T(string s) => s.Replace(root, RootToken);
        var hashes = new Dictionary<string, HashCache>();
        var assets = new Dictionary<string, AssetsCache>();
        build.VisitAllChildren<SL.Task>(t =>
        {
            var p = Params(t);
            if (t.Name == "Hash" && t.Parent is SL.Target target
                && t.FindChild<SL.Folder>("OutputProperties")?.Children.OfType<SL.TaskParameterProperty>().FirstOrDefault()?.Value is { } result
                && target.Children.OfType<SL.Task>().FirstOrDefault(w => w.Name == "WriteLinesToFile" && Params(w).TryGetValue("Lines", out var l) && Texts(l) is [var only] && only == result) is { } writer
                && Params(writer)["File"] is string file)
            {
                bool ignoreCase = p.TryGetValue("IgnoreCase", out var ic) && ic is "True";
                hashes[file] = new(T(file), ignoreCase, p.TryGetValue("ItemsToHash", out var items) ? Texts(items).Select(T).ToList() : []);
            }
            else if (t.Name == "ResolvePackageAssets" && p.TryGetValue("ProjectAssetsCacheFile", out var cf) && cf is string cacheFile)
            {
                var props = p.Where(kv => !s_assetsLists.Contains(kv.Key) && kv.Value is string).ToDictionary(kv => kv.Key, kv => T((string)kv.Value));
                var lists = s_assetsLists.ToDictionary(n => n, n => !p.TryGetValue(n, out var v) ? []
                    : v is string one ? [new AssetsItem(T(one), "", "")]
                    : ((List<SL.Item>)v).Select(i => new AssetsItem(T(i.Text), Meta(i, "Version"), Meta(i, "Publish"))).ToList());
                assets[cacheFile] = new(T(cacheFile), props, lists);
            }
        });

        using (var gz = new GZipStream(File.Create(outPath), CompressionLevel.Fastest))
        {
            JsonSerializer.Serialize(gz, new Data([.. hashes.Values], [.. assets.Values]));
        }

        return (hashes.Count, assets.Count);

        static List<string> Texts(object v) => v is string s ? [s] : ((List<SL.Item>)v).Select(i => i.Text).ToList();
        static string Meta(SL.Item i, string n) => i.Children.OfType<SL.Metadata>().FirstOrDefault(m => m.Name == n)?.Value ?? "";
    }

    public static (int Fixed, int Skipped) Relocate(string dataPath, string oldRoot, string newRoot)
    {
        Data data;
        using (var gz = new GZipStream(File.OpenRead(dataPath), CompressionMode.Decompress))
        {
            data = JsonSerializer.Deserialize<Data>(gz)!;
        }

        int fixedUp = 0, skipped = 0;
        Parallel.ForEach(data.Hashes, h =>
        {
            string file = h.File.Replace(RootToken, newRoot);
            string oldHash = HashItems(h.Items.Select(i => i.Replace(RootToken, oldRoot)), h.IgnoreCase);
            string newHash = HashItems(h.Items.Select(i => i.Replace(RootToken, newRoot)), h.IgnoreCase);
            string? text = File.Exists(file) ? File.ReadAllText(file) : null;
            bool ok = text?.Contains(oldHash) == true;
            if (ok && oldHash != newHash)
            {
                var mtime = File.GetLastWriteTimeUtc(file);
                File.WriteAllText(file, text!.Replace(oldHash, newHash));
                File.SetLastWriteTimeUtc(file, mtime);
            }

            Interlocked.Increment(ref ok ? ref fixedUp : ref skipped);
        });

        Parallel.ForEach(data.Assets, a =>
        {
            string file = a.File.Replace(RootToken, newRoot);
            byte[] oldHash = AssetsSettingsHash(a, oldRoot);
            bool ok = false;
            if (File.Exists(file))
            {
                var mtime = File.GetLastWriteTimeUtc(file);
                using (var fs = new FileStream(file, FileMode.Open, FileAccess.ReadWrite))
                {
                    var header = new byte[40];
                    if (fs.Read(header, 0, header.Length) == header.Length && header.AsSpan(8, 32).SequenceEqual(oldHash))
                    {
                        fs.Position = 8;
                        fs.Write(AssetsSettingsHash(a, newRoot));
                        ok = true;
                    }
                }

                File.SetLastWriteTimeUtc(file, mtime);
            }

            Interlocked.Increment(ref ok ? ref fixedUp : ref skipped);
        });

        return (fixedUp, skipped);
    }

    static Dictionary<string, object> Params(SL.Task t)
    {
        var d = new Dictionary<string, object>();
        if (t.FindChild<SL.Folder>("Parameters") is { } f)
        {
            foreach (var c in f.Children)
            {
                switch (c)
                {
                    case SL.Property pr: d[pr.Name] = pr.Value; break;
                    case SL.Parameter pa: d[pa.Name] = pa.Children.OfType<SL.Item>().ToList(); break;
                }
            }
        }

        return d;
    }

    // Matches Microsoft.Build.Tasks.Hash: SHA256 over each item followed by U+2028.
    static string HashItems(IEnumerable<string> items, bool ignoreCase)
    {
        var sb = new StringBuilder();
        foreach (var i in items)
        {
            sb.Append(ignoreCase ? i.ToUpperInvariant() : i).Append('\u2028');
        }

        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString())));
    }

    // Matches ResolvePackageAssets.CacheWriter.HashSettings in dotnet/sdk.
    static byte[] AssetsSettingsHash(AssetsCache a, string root)
    {
        bool B(string n) => a.Props.TryGetValue(n, out var v) && bool.Parse(v);
        string S(string n) => a.Props.TryGetValue(n, out var v) ? v.Replace(RootToken, root) : "";
        List<AssetsItem> L(string n) => a.Lists.TryGetValue(n, out var v) ? v : [];
        string R(string s) => s.Replace(RootToken, root);
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
        {
            w.Write(B("DisablePackageAssetsCache"));
            w.Write(B("DisableFrameworkAssemblies"));
            w.Write(B("CopyLocalRuntimeTargetAssets"));
            w.Write(B("DisableTransitiveProjectReferences"));
            w.Write(B("DisableTransitiveFrameworkReferences"));
            w.Write(S("DotNetAppHostExecutableNameWithoutExtension"));
            w.Write(B("EmitAssetsLogMessages"));
            w.Write(B("EnsureRuntimePackageDependencies"));
            w.Write(B("MarkPackageReferencesAsExternallyResolved"));
            foreach (var i in L("PackageReferences"))
            {
                w.Write(R(i.Text));
                w.Write(i.Version);
                w.Write(i.Publish);
            }

            foreach (var i in L("ExpectedPlatformPackages"))
            {
                w.Write(R(i.Text));
                w.Write(i.Version);
            }

            w.Write(S("ProjectAssetsCacheFile"));
            w.Write(S("ProjectAssetsFile"));
            w.Write(S("PlatformLibraryName"));
            foreach (var i in L("RuntimeFrameworks"))
            {
                w.Write(R(i.Text));
            }

            w.Write(B("IsSelfContained"));
            foreach (var i in L("SatelliteResourceLanguages"))
            {
                w.Write(R(i.Text));
            }

            w.Write(S("ProjectLanguage"));
            w.Write(S("CompilerApiVersion"));
            w.Write(S("ProjectPath"));
            w.Write(S("RuntimeIdentifier"));
            foreach (var i in L("ShimRuntimeIdentifiers"))
            {
                w.Write(R(i.Text));
            }

            w.Write(S("TargetFramework"));
            w.Write(B("VerifyMatchingImplicitPackageVersion"));
            w.Write(S("DefaultImplicitPackages"));
        }

        return SHA256.HashData(ms.ToArray());
    }
}

// Scoped builds: rebuild only the library projects that own the files changed since the last full
// profile build, invoking each with the exact global properties the full build used, so scoped and full
// builds share one set of outputs and never invalidate each other. Ownership comes from the evaluation
// data of the full build's binary log (items, imports and properties of every project), not from paths.
// Anything the scoped build can't prove it handles falls back to the full build.
static class Scope
{
    const int StateVersion = 1;
    const int IndexVersion = 5;
    const int MaxChangedFiles = 400;

    static readonly HashSet<string> s_buildLogicExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".csproj", ".vbproj", ".fsproj", ".ilproj", ".proj", ".props", ".targets", ".projitems", ".shproj", ".sln", ".slnx",
    };

    // Present only in restore evaluations, which don't build anything.
    static readonly string[] s_restoreGlobals = ["MSBuildRestoreSessionId", "ExcludeRestorePackageImports"];

    public sealed class State
    {
        public int Version { get; set; }
        public string Profile { get; set; } = "";
        public List<string> Args { get; set; } = [];
        public string Head { get; set; } = "";
        public DateTimeOffset Time { get; set; }
        public SortedDictionary<string, string> Dirty { get; set; } = new(StringComparer.Ordinal);
        public SortedSet<string> ScopedFiles { get; set; } = new(StringComparer.Ordinal);
        public int ScopedBuilds { get; set; }
    }

    public sealed record Plan(
        string? FullReason, SortedSet<string> Changed, SortedSet<string> Products, SortedSet<string> TestOnly,
        SortedSet<string> Tests, string? TestGap, Index? Index);

    public sealed class Index
    {
        // file -> owner project -> relations (item types, "import" or "property"); all paths repo-relative.
        public Dictionary<string, Dictionary<string, SortedSet<string>>> Owners { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, HashSet<string>> References { get; } = new(StringComparer.Ordinal);
        // Encoded global properties of each Build invocation the full build executed for a project.
        public Dictionary<string, SortedSet<string>> Globals { get; } = new(StringComparer.Ordinal);
        public SortedDictionary<string, string> RootGlobals { get; set; } = new(StringComparer.Ordinal);
    }

    sealed class TestIndex
    {
        public SortedSet<string> Projects { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, HashSet<string>> Owners { get; } = new(StringComparer.Ordinal);
        public Dictionary<string, HashSet<string>> References { get; } = new(StringComparer.Ordinal);
    }

    public static string Dir(string wt) => Path.Combine(wt, "artifacts", "obj", "baseline-build");
    static string StatePath(string wt) => Path.Combine(Dir(wt), "scope-state.json");
    static string BinlogPath(string wt) => Path.Combine(Dir(wt), "full.binlog");
    static string IndexPath(string wt) => Path.Combine(Dir(wt), "product-index.tsv");
    static string TestIndexPath(string wt) => Path.Combine(Dir(wt), "test-index.tsv");

    public static State? LoadState(string wt)
    {
        try
        {
            var st = File.Exists(StatePath(wt)) ? JsonSerializer.Deserialize<State>(File.ReadAllText(StatePath(wt))) : null;
            return st?.Version == StateVersion ? st : null;
        }
        catch (Exception e) when (e is IOException or JsonException)
        {
            return null;
        }
    }

    static void SaveState(string wt, State st)
    {
        Directory.CreateDirectory(Dir(wt));
        string tmp = $"{StatePath(wt)}.{Environment.ProcessId}.tmp";
        File.WriteAllText(tmp, JsonSerializer.Serialize(st));
        File.Move(tmp, StatePath(wt), overwrite: true);
    }

    // Before a full profile build: forget the previous one (whatever this build's outcome) and capture
    // the sources it is about to build.
    public static State BeginFull(string wt, string profile, List<string> args)
    {
        Directory.CreateDirectory(Dir(wt));
        foreach (var f in new[] { StatePath(wt), BinlogPath(wt), IndexPath(wt), TestIndexPath(wt) })
        {
            File.Delete(f);
        }

        var st = new State { Version = StateVersion, Profile = profile, Args = args, Head = Cli.GitOut(wt, "rev-parse", "HEAD").Trim(), Time = DateTimeOffset.Now };
        var present = new List<string>();
        foreach (var rec in Cli.GitOut(wt, "status", "--porcelain=v1", "-z", "-uall", "--no-renames", "--ignore-submodules=all").Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            string path = rec[3..];
            if (File.Exists(Path.Combine(wt, path)))
            {
                present.Add(path);
            }
            else
            {
                st.Dirty[path] = "deleted";
            }
        }

        foreach (var (path, oid) in present.Zip(RestoreFingerprint.HashObjects(wt, present)))
        {
            st.Dirty[path] = oid;
        }

        return st;
    }

    public static string? CompleteFull(string wt, State st, DateTime started)
    {
        var log = Directory.Exists(Path.Combine(wt, "artifacts", "log"))
            ? Directory.EnumerateFiles(Path.Combine(wt, "artifacts", "log"), "Build.binlog", SearchOption.AllDirectories)
                .Select(f => new FileInfo(f)).Where(f => f.LastWriteTimeUtc >= started.ToUniversalTime()).OrderByDescending(f => f.LastWriteTimeUtc).FirstOrDefault()
            : null;
        if (log is null)
        {
            return "the build produced no binary log";
        }

        Directory.CreateDirectory(Dir(wt));
        Cli.CloneFile(log.FullName, BinlogPath(wt));
        SaveState(wt, st);
        return null;
    }

    // Records the snapshot's full build in the snapshot directory at publish time.
    public static void RecordSnapshot(string snapshotDir, string profile, List<string> args, string commit, DateTimeOffset commitTime, string binlog)
    {
        Directory.CreateDirectory(Dir(snapshotDir));
        Cli.CloneFile(binlog, BinlogPath(snapshotDir));
        SaveState(snapshotDir, new State { Version = StateVersion, Profile = profile, Args = args, Head = commit, Time = commitTime });
    }

    // Populates the worktree's full-build record and pre-warms its product index from the snapshot's binlog
    // (including snapshots published before RecordSnapshot existed, which still carry Build.binlog under artifacts/log).
    public static void SeedFromSnapshot(string wt, string profile, List<string> args, string commit, DateTimeOffset commitTime)
    {
        string? binlog = File.Exists(BinlogPath(wt)) ? BinlogPath(wt)
            : Directory.Exists(Path.Combine(wt, "artifacts", "log"))
                ? Directory.EnumerateFiles(Path.Combine(wt, "artifacts", "log"), "Build.binlog", SearchOption.AllDirectories)
                    .MaxBy(File.GetLastWriteTimeUtc)
                : null;
        if (binlog is null)
        {
            foreach (var f in new[] { StatePath(wt), BinlogPath(wt), IndexPath(wt), TestIndexPath(wt) })
            {
                File.Delete(f);
            }

            return;
        }

        Directory.CreateDirectory(Dir(wt));
        File.Delete(IndexPath(wt));
        File.Delete(TestIndexPath(wt));
        if (binlog != BinlogPath(wt))
        {
            Cli.CloneFile(binlog, BinlogPath(wt));
        }

        SaveState(wt, new State { Version = StateVersion, Profile = profile, Args = args, Head = commit, Time = commitTime });
        try
        {
            LoadIndex(wt);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or FormatException or EndOfStreamException)
        {
            // Keep the full-build record; MakePlan reports an unreadable binlog if a later edit needs the index.
        }
    }

    // Files whose content differs from what the last full build saw, plus files a scoped build has
    // already built (so reverting an edit rebuilds its owners again).
    // Files that differ from the last full build, plus files a scoped build compiled since (their
    // outputs may still differ even if the file was reverted). The second set is only the former.
    static (SortedSet<string> Changed, SortedSet<string> Edited) Changed(string wt, State st)
    {
        var candidates = new SortedSet<string>(StringComparer.Ordinal);
        candidates.UnionWith(Cli.GitOut(wt, "diff", "--name-only", "-z", "--no-renames", "--ignore-submodules=all", st.Head, "--").Split('\0', StringSplitOptions.RemoveEmptyEntries));
        candidates.UnionWith(Cli.GitOut(wt, "ls-files", "-o", "--exclude-standard", "-z").Split('\0', StringSplitOptions.RemoveEmptyEntries));
        var present = candidates.Where(p => File.Exists(Path.Combine(wt, p))).ToList();
        var oids = present.Zip(RestoreFingerprint.HashObjects(wt, present)).ToDictionary(x => x.First, x => x.Second, StringComparer.Ordinal);
        var changed = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var p in candidates)
        {
            string now = oids.TryGetValue(p, out var oid) ? oid : "deleted";
            if (!st.Dirty.TryGetValue(p, out var was) || was != now)
            {
                changed.Add(p);
            }
        }

        changed.UnionWith(st.Dirty.Keys.Where(p => !candidates.Contains(p)));
        changed.RemoveWhere(RestoreFingerprint.IsNonBuildFile);
        var edited = new SortedSet<string>(changed, StringComparer.Ordinal);
        changed.UnionWith(st.ScopedFiles);
        return (changed, edited);
    }

    public static Plan MakePlan(string wt, string profile, List<string> args, bool wantTests)
    {
        var empty = new SortedSet<string>(StringComparer.Ordinal);
        Plan Full(string reason, SortedSet<string>? changed = null) => new(reason, changed ?? empty, empty, empty, empty, null, null);

        var st = LoadState(wt);
        if (st is null || !File.Exists(BinlogPath(wt)))
        {
            return Full("there is no record of a full build of this worktree by build-worktree");
        }

        if (st.Profile != profile || !st.Args.SequenceEqual(args))
        {
            return Full($"the last full build used other arguments ({string.Join(' ', st.Args)})");
        }

        SortedSet<string> changed, edited;
        try
        {
            (changed, edited) = Changed(wt, st);
        }
        catch (ToolException e)
        {
            return Full($"cannot determine the changed files ({e.Message.Split('\n')[0]})");
        }

        if (changed.Count == 0)
        {
            return new(null, changed, empty, empty, empty, null, null);
        }

        if (changed.Count > MaxChangedFiles)
        {
            return Full($"{changed.Count} files changed since the last full build", changed);
        }

        Index index;
        try
        {
            index = LoadIndex(wt);
        }
        catch (Exception e) when (e is IOException or InvalidDataException or FormatException or EndOfStreamException)
        {
            return Full($"cannot read the binary log of the last full build ({e.Message})", changed);
        }

        var products = new SortedSet<string>(StringComparer.Ordinal);
        var unowned = new List<string>();
        foreach (var file in changed)
        {
            if (!index.Owners.TryGetValue(file, out var owners))
            {
                unowned.Add(file);
                continue;
            }

            if (s_buildLogicExtensions.Contains(Path.GetExtension(file)))
            {
                return Full($"{file} is build logic", changed);
            }

            foreach (var (owner, relations) in owners)
            {
                if (relations.Contains("import"))
                {
                    return Full($"{file} is imported by {owner}", changed);
                }

                if (Ineligible(wt, owner, index) is { } why)
                {
                    return Full($"{file} is an input of {owner}, which {why}", changed);
                }

                products.Add(owner);
            }
        }

        TestIndex? tests = null;
        var testOnly = new SortedSet<string>(StringComparer.Ordinal);
        if (unowned.Count > 0 || wantTests)
        {
            tests = LoadTestIndex(wt, st.Head, index, changed);
        }

        foreach (var file in unowned)
        {
            bool isTestProject = tests!.Projects.Contains(file);
            if (!file.StartsWith("src/libraries/", StringComparison.Ordinal)
                || (!isTestProject && (s_buildLogicExtensions.Contains(Path.GetExtension(file)) || !tests.Owners.ContainsKey(file))))
            {
                return Full($"{file} is not an input of any library or library test project", changed);
            }

            testOnly.Add(file);
        }

        var selected = new SortedSet<string>(StringComparer.Ordinal);
        string? gap = null;
        if (wantTests)
        {
            // Reverted files are rebuilt to restore the outputs, but don't select tests.
            var editedProducts = new SortedSet<string>(products.Where(p => edited.Any(f => index.Owners.TryGetValue(f, out var o) && o.ContainsKey(p))), StringComparer.Ordinal);
            gap = SelectTests(wt, tests!, index, edited, editedProducts, selected);
        }

        return new(null, changed, products, testOnly, selected, gap, index);
    }

    static string? Ineligible(string wt, string project, Index index)
    {
        var m = Regex.Match(project, @"^src/libraries/([^/]+)/src/[^/]+\.csproj$");
        if (!m.Success)
        {
            return "is not a library implementation project";
        }

        string lib = m.Groups[1].Value;
        if (lib.StartsWith("System.Private.CoreLib", StringComparison.Ordinal))
        {
            return "is CoreLib";
        }

        // Without a reference assembly project, dependents compile against this implementation and
        // would have to be rebuilt too.
        if (!File.Exists(Path.Combine(wt, "src", "libraries", lib, "ref", lib + ".csproj")))
        {
            return "has no reference assembly project";
        }

        return index.Globals.ContainsKey(project) ? null : "was not built directly by the full build";
    }

    // Selects the test projects that can observe the edits and returns why that selection is not
    // provably complete (null when it is). The complete set is every test project whose project
    // references reach an edited library or a project compiling an edited test file, directly or
    // through test-support projects and other libraries, plus the edited library's own tests/ projects.
    // That only holds for libraries outside the shared framework: every test project runs on testhost
    // and can load a shared-framework library without referencing it. Then only the focused part is
    // selected (the closure without other libraries, which for low-level libraries is nearly every
    // test) and the caller treats the remaining test projects as possibly affected.
    static string? SelectTests(string wt, TestIndex tests, Index index, SortedSet<string> edited, SortedSet<string> products, SortedSet<string> selected)
    {
        var seeds = new HashSet<string>(products, StringComparer.Ordinal);
        foreach (var file in edited)
        {
            if (tests.Owners.TryGetValue(file, out var owners))
            {
                seeds.UnionWith(owners);
            }

            if (tests.Projects.Contains(file))
            {
                seeds.Add(file);
            }
        }

        foreach (var product in products)
        {
            string libTests = product[..product.IndexOf("/src/", "src/libraries/".Length, StringComparison.Ordinal)] + "/tests/";
            selected.UnionWith(tests.Projects.Where(t => t.StartsWith(libTests, StringComparison.Ordinal)));
        }

        var wide = Dependents(seeds, tests.References, index.References);
        string? gap = null;
        var frameworks = SharedFrameworkDirs(wt);
        if (products.Count > 0 && frameworks.Count == 0)
        {
            gap = "there is no testhost shared framework to tell which edited libraries every test project can load";
        }

        foreach (var p in products.Concat(wide.Order(StringComparer.Ordinal)))
        {
            if (gap is not null)
            {
                break;
            }

            var m = Regex.Match(p, @"^src/libraries/[^/]+/src/([^/]+)\.csproj$");
            if (m.Success && frameworks.Any(d => File.Exists(Path.Combine(d, m.Groups[1].Value + ".dll"))))
            {
                gap = $"{m.Groups[1].Value} ships in the shared framework, which every test project runs on";
            }
        }

        var reached = gap is null ? wide : Dependents(seeds, tests.References);
        selected.UnionWith(reached.Where(tests.Projects.Contains));
        return gap;
    }

    // The projects that reference any of the seeds, transitively, including the seeds.
    static HashSet<string> Dependents(IEnumerable<string> seeds, params Dictionary<string, HashSet<string>>[] graphs)
    {
        var reverse = new Dictionary<string, HashSet<string>>(StringComparer.Ordinal);
        foreach (var graph in graphs)
        {
            foreach (var (from, tos) in graph)
            {
                foreach (var to in tos)
                {
                    Add(reverse, to, from);
                }
            }
        }

        var reached = new HashSet<string>(StringComparer.Ordinal);
        var queue = new Queue<string>(seeds);
        while (queue.TryDequeue(out var p))
        {
            if (reached.Add(p))
            {
                foreach (var d in reverse.GetValueOrDefault(p) ?? [])
                {
                    queue.Enqueue(d);
                }
            }
        }

        return reached;
    }

    static List<string> SharedFrameworkDirs(string wt)
    {
        string testhost = Path.Combine(wt, "artifacts", "bin", "testhost");
        return Directory.Exists(testhost)
            ? Directory.EnumerateDirectories(testhost)
                .Select(d => Path.Combine(d, "shared", "Microsoft.NETCore.App"))
                .Where(Directory.Exists)
                .SelectMany(Directory.EnumerateDirectories)
                .ToList()
            : [];
    }

    // ------------------------------------------------------------ product index (from full.binlog)

    static Index LoadIndex(string wt)
    {
        string path = IndexPath(wt);
        string stamp = $"#v{IndexVersion} {new FileInfo(BinlogPath(wt)).Length} {File.GetLastWriteTimeUtc(BinlogPath(wt)).Ticks}";
        if (File.Exists(path) && File.ReadLines(path).FirstOrDefault() == stamp)
        {
            return ReadIndex(path);
        }

        var sw = Stopwatch.StartNew();
        var index = ExtractIndex(wt, BinlogPath(wt));
        string tmp = $"{path}.{Environment.ProcessId}.tmp";
        using (var w = new StreamWriter(tmp))
        {
            w.WriteLine(stamp);
            w.WriteLine("B\t" + EncodeGlobals(index.RootGlobals));
            foreach (var (proj, sets) in index.Globals)
            {
                foreach (var g in sets)
                {
                    w.WriteLine($"G\t{proj}\t{g}");
                }
            }

            foreach (var (proj, refs) in index.References)
            {
                foreach (var r in refs)
                {
                    w.WriteLine($"R\t{proj}\t{r}");
                }
            }

            foreach (var (file, owners) in index.Owners)
            {
                foreach (var (proj, rels) in owners)
                {
                    w.WriteLine($"O\t{file}\t{proj}\t{string.Join(',', rels)}");
                }
            }
        }

        File.Move(tmp, path, overwrite: true);
        Cli.Log($"indexed the last full build: {index.Owners.Count} files owned by {index.Globals.Count} projects ({sw.Elapsed.TotalSeconds:F1}s)");
        return index;
    }

    static Index ReadIndex(string path)
    {
        var index = new Index();
        foreach (var line in File.ReadLines(path).Skip(1))
        {
            var f = line.Split('\t');
            switch (f[0])
            {
                case "B": index.RootGlobals = DecodeGlobals(f[1]); break;
                case "G": AddGlobals(index, f[1], f[2]); break;
                case "R": Add(index.References, f[1], f[2]); break;
                case "O":
                    if (!index.Owners.TryGetValue(f[1], out var owners))
                    {
                        index.Owners[f[1]] = owners = new(StringComparer.Ordinal);
                    }

                    owners[f[2]] = new(f[3].Split(','), StringComparer.Ordinal);
                    break;
            }
        }

        return index;
    }

    static string EncodeGlobals(IDictionary<string, string> g) => string.Join('\u001f', g.Select(kv => kv.Key + "=" + kv.Value));

    static SortedDictionary<string, string> DecodeGlobals(string s) =>
        new(s.Split('\u001f', StringSplitOptions.RemoveEmptyEntries).Select(kv => kv.Split('=', 2)).ToDictionary(kv => kv[0], kv => kv[1]), StringComparer.Ordinal);

    static void AddGlobals(Index index, string proj, string encoded)
    {
        if (!index.Globals.TryGetValue(proj, out var sets))
        {
            index.Globals[proj] = sets = new(StringComparer.Ordinal);
        }

        sets.Add(encoded);
    }

    static void Add(Dictionary<string, HashSet<string>> map, string key, string value)
    {
        if (!map.TryGetValue(key, out var set))
        {
            map[key] = set = new(StringComparer.Ordinal);
        }

        set.Add(value);
    }

    public static Index ExtractIndex(string wt, string binlog)
    {
        string wtRoot = Cli.CanonicalPath(wt).TrimEnd('/') + "/";
        var build = SL.BinaryLog.ReadBuild(binlog);
        // A seeded worktree inherits the binlog of the snapshot's build, whose paths are under the
        // builder's checkout: index paths relative to the root the build ran in.
        string root = BuildRoot(build) ?? wtRoot;
        string rootTrim = root.TrimEnd('/');
        string wtTrim = wtRoot.TrimEnd('/');
        string ToWorktree(string value) => root == wtRoot ? value
            : value == rootTrim ? wtTrim
            : value.Replace(root, wtRoot, StringComparison.Ordinal);
        var index = new Index();
        var exists = new Dictionary<string, bool>(StringComparer.Ordinal);
        var evalGlobals = new Dictionary<int, SortedDictionary<string, string>>();

        string? Rel(string dir, string spec)
        {
            if (spec.Length == 0 || spec.Contains(';') || spec.Contains('*') || spec.Contains('$'))
            {
                return null;
            }

            string full;
            try
            {
                full = Path.GetFullPath(Path.Combine(dir, spec.Replace('\\', '/')));
            }
            catch (Exception e) when (e is ArgumentException or NotSupportedException or PathTooLongException)
            {
                return null;
            }

            if (!full.StartsWith(root, StringComparison.Ordinal))
            {
                return null;
            }

            string rel = full[root.Length..];
            if (rel.StartsWith("artifacts/", StringComparison.Ordinal) || rel.StartsWith(".dotnet/", StringComparison.Ordinal) || rel.StartsWith(".git/", StringComparison.Ordinal))
            {
                return null;
            }

            if (!exists.TryGetValue(rel, out bool e2))
            {
                exists[rel] = e2 = File.Exists(wtRoot + rel);
            }

            return e2 ? rel : null;
        }

        void Own(string file, string proj, string relation)
        {
            if (!index.Owners.TryGetValue(file, out var owners))
            {
                index.Owners[file] = owners = new(StringComparer.Ordinal);
            }

            if (!owners.TryGetValue(proj, out var rels))
            {
                owners[proj] = rels = new(StringComparer.Ordinal);
            }

            rels.Add(relation);
        }

        foreach (var ev in build.EvaluationFolder.Children.OfType<SL.ProjectEvaluation>())
        {
            if (ev.ProjectFile is not { } projectFile || !projectFile.StartsWith(root, StringComparison.Ordinal))
            {
                continue;
            }

            string proj = projectFile[root.Length..];
            string projDir = Path.GetDirectoryName(projectFile)!;
            var propsFolder = ev.FindChild<SL.Folder>("Properties");
            var globals = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var p in propsFolder?.FindChild<SL.Folder>("Global")?.Children.OfType<SL.Property>() ?? [])
            {
                globals[p.Name] = ToWorktree(p.Value);
            }

            if (s_restoreGlobals.Any(globals.ContainsKey))
            {
                continue;
            }

            if (proj == "Build.proj" && globals.ContainsKey("__BuildPhase"))
            {
                index.RootGlobals = globals;
            }

            evalGlobals[ev.Id] = globals;

            foreach (var group in ev.FindChild<SL.Folder>("Items")?.Children.OfType<SL.NamedNode>() ?? [])
            {
                if (group is not SL.TreeNode tree)
                {
                    continue;
                }

                foreach (var item in tree.Children.OfType<SL.Item>())
                {
                    if (Rel(projDir, item.Text) is { } file)
                    {
                        Own(file, proj, group.Name);
                        if (group.Name == "ProjectReference")
                        {
                            Add(index.References, proj, file);
                        }
                    }
                }
            }

            foreach (var p in propsFolder?.Children.OfType<SL.Property>() ?? [])
            {
                if (p.Value is { } v && v.StartsWith(root, StringComparison.Ordinal) && Rel(projDir, v) is { } file && file != proj)
                {
                    Own(file, proj, "property");
                }
            }

            var pending = new Stack<SL.BaseNode>(ev.Children);
            while (pending.TryPop(out var node))
            {
                if (node is SL.Import import && import.ImportedProjectFilePath is { } imported && Rel(projDir, imported) is { } file)
                {
                    Own(file, proj, "import");
                }

                if (node is SL.TreeNode t && node is not SL.Folder { Name: "Items" or "Properties" })
                {
                    foreach (var c in t.Children)
                    {
                        pending.Push(c);
                    }
                }
            }
        }

        // Replay exactly the Build invocations the full build executed (usually inner builds with the
        // TargetFramework the traversal chose); the outer evaluations also include target frameworks
        // that the full build never compiled.
        build.VisitAllChildren<SL.Project>(p =>
        {
            if (p.ProjectFile is { } file && file.StartsWith(root, StringComparison.Ordinal)
                && (p.EntryTargets is not { Count: > 0 } targets || targets.Contains("Build"))
                && evalGlobals.TryGetValue(p.EvaluationId, out var globals))
            {
                AddGlobals(index, file[root.Length..], EncodeGlobals(globals));
            }
        });

        return index;
    }

    // The RepoRoot the build evaluated with (it ends with a separator).
    static string? BuildRoot(SL.Build build)
    {
        foreach (var ev in build.EvaluationFolder.Children.OfType<SL.ProjectEvaluation>())
        {
            if (ev.FindChild<SL.Folder>("Properties")?.Children.OfType<SL.Property>().FirstOrDefault(p => p.Name == "RepoRoot") is { Value: { Length: > 1 } value })
            {
                return Cli.CanonicalPath(value).TrimEnd('/') + "/";
            }
        }

        return null;
    }

    // ------------------------------------------------------------ test index (evaluation of tests.proj)

    static TestIndex LoadTestIndex(string wt, string head, Index index, SortedSet<string> changed)
    {
        // Evaluation results only depend on build logic and on which files exist (globs), so edits to
        // existing files reuse the index.
        var logic = changed.Where(f => s_buildLogicExtensions.Contains(Path.GetExtension(f)) && File.Exists(Path.Combine(wt, f))).ToList();
        var key = new StringBuilder($"v{IndexVersion}\n{head}\n{EncodeGlobals(index.RootGlobals)}\n");
        var atHead = changed.Count == 0 ? [] : Cli.GitOut(wt, ["ls-tree", "-r", "--name-only", "-z", head, "--", .. changed.Select(f => ":(literal)" + f)]).Split('\0', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        foreach (var f in changed.Where(f => !atHead.Contains(f) || !File.Exists(Path.Combine(wt, f))))
        {
            key.Append(f).Append('\n');
        }

        foreach (var (f, oid) in logic.Zip(RestoreFingerprint.HashObjects(wt, logic)))
        {
            key.Append(f).Append(' ').Append(oid).Append('\n');
        }

        string stamp = "#" + Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(key.ToString())))[..24];
        string path = TestIndexPath(wt);
        if (!File.Exists(path) || File.ReadLines(path).FirstOrDefault() != stamp)
        {
            var sw = Stopwatch.StartNew();
            var lines = GenerateTestIndex(wt, index);
            File.WriteAllLines(path, [stamp, .. lines]);
            Cli.Log($"indexed the library test projects ({sw.Elapsed.TotalSeconds:F1}s)");
        }

        var tests = new TestIndex();
        string root = Cli.CanonicalPath(wt).TrimEnd('/') + "/";
        string R(string p) => p.StartsWith(root, StringComparison.Ordinal) ? p[root.Length..] : p;
        foreach (var line in File.ReadLines(path).Skip(1))
        {
            var f = line.Split('\t');
            switch (f[0])
            {
                case "T": tests.Projects.Add(R(f[1])); break;
                case "I": Add(tests.Owners, R(f[2]), R(f[1])); break;
                case "R": Add(tests.References, R(f[1]), R(f[2])); break;
            }
        }

        return tests;
    }

    static List<string> GenerateTestIndex(string wt, Index index)
    {
        string dir = Dir(wt);
        Directory.CreateDirectory(dir);
        var globals = TestGlobals(index);
        var (rc, output) = Cli.CaptureConfigured(wt, Cli.ConfigureBuildProcess, DotnetPath(wt),
            ["msbuild", "src/libraries/tests.proj", "-getItem:ProjectReference", "-nologo", .. globals.Select(kv => $"-p:{kv.Key}={MSBuildEscape(kv.Value)}")]);
        if (rc != 0)
        {
            throw new ToolException($"cannot list the library test projects:\n{output}");
        }

        using var doc = JsonDocument.Parse(output[output.IndexOf('{')..]);
        var testProjects = doc.RootElement.GetProperty("Items").GetProperty("ProjectReference").EnumerateArray()
            .Select(e => e.GetProperty("FullPath").GetString()!).Distinct(StringComparer.Ordinal).ToList();

        File.WriteAllText(Path.Combine(dir, "index-inner.targets"), """
            <Project>
              <!-- Skip target frameworks that don't apply to this TargetOS (e.g. a -browser test on osx, or
                   net481 off Windows); test projects may not be restored, so package targets aren't available. -->
              <PropertyGroup>
                <_BaselineBuildIndexPlatform Condition="$(TargetFramework.Contains('-'))">$([System.Text.RegularExpressions.Regex]::Replace('$(TargetFramework)', '^[^-]*-', ''))</_BaselineBuildIndexPlatform>
                <_BaselineBuildIndexApplies>true</_BaselineBuildIndexApplies>
                <_BaselineBuildIndexApplies Condition="'$(_BaselineBuildIndexPlatform)' != '' and '$(_BaselineBuildIndexPlatform)' != '$(TargetOS)' and !('$(_BaselineBuildIndexPlatform)' == 'unix' and '$(TargetsUnix)' == 'true')">false</_BaselineBuildIndexApplies>
                <_BaselineBuildIndexApplies Condition="$(TargetFramework.StartsWith('net4')) and '$(TargetOS)' != 'windows'">false</_BaselineBuildIndexApplies>
              </PropertyGroup>
              <Target Name="BaselineBuildIndex" Returns="@(_BaselineBuildIndexLine)">
                <ItemGroup Condition="'$(_BaselineBuildIndexApplies)' == 'true'">
                  <_BaselineBuildIndexLine Include="@(Compile->'I%09$(MSBuildProjectFullPath)%09%(FullPath)');@(EmbeddedResource->'I%09$(MSBuildProjectFullPath)%09%(FullPath)');@(None->'I%09$(MSBuildProjectFullPath)%09%(FullPath)');@(Content->'I%09$(MSBuildProjectFullPath)%09%(FullPath)');@(AdditionalFiles->'I%09$(MSBuildProjectFullPath)%09%(FullPath)')" />
                  <_BaselineBuildIndexLine Include="@(ProjectReference->'R%09$(MSBuildProjectFullPath)%09%(FullPath)')" />
                </ItemGroup>
              </Target>
            </Project>
            """);
        File.WriteAllText(Path.Combine(dir, "index-outer.targets"), """
            <Project>
              <!-- Only the target frameworks the build and Test targets pick for this TargetOS. -->
              <PropertyGroup>
                <_BaselineBuildIndexDependsOn Condition="'$(DotNetBuildTasksTargetFrameworkAssembly)' != ''">GetProjectWithBestTargetFrameworks</_BaselineBuildIndexDependsOn>
              </PropertyGroup>
              <Target Name="BaselineBuildIndex" DependsOnTargets="$(_BaselineBuildIndexDependsOn)" Returns="@(_BaselineBuildIndexLine)">
                <ItemGroup Condition="'$(_BaselineBuildIndexDependsOn)' == ''">
                  <_BaselineBuildIndexTfm Include="$(TargetFrameworks)" />
                  <InnerBuildProjectsWithBestTargetFramework Include="$(MSBuildProjectFullPath)" AdditionalProperties="TargetFramework=%(_BaselineBuildIndexTfm.Identity)" />
                </ItemGroup>
                <MSBuild Projects="@(InnerBuildProjectsWithBestTargetFramework)" Targets="BaselineBuildIndex">
                  <Output TaskParameter="TargetOutputs" ItemName="_BaselineBuildIndexLine" />
                </MSBuild>
              </Target>
            </Project>
            """);

        var hooks = new SortedDictionary<string, string>(globals, StringComparer.Ordinal)
        {
            ["CustomAfterMicrosoftCommonTargets"] = Path.Combine(dir, "index-inner.targets"),
            ["CustomAfterMicrosoftCommonCrossTargetingTargets"] = Path.Combine(dir, "index-outer.targets"),
        };

        // Test support projects (TestUtilities, ...) aren't in tests.proj or the full build; follow their
        // references too, a few levels deep.
        var lines = testProjects.Select(t => "T\t" + t).ToList();
        var indexed = new HashSet<string>(StringComparer.Ordinal);
        var batch = testProjects;
        string root = Cli.CanonicalPath(wt).TrimEnd('/') + "/";
        for (int depth = 0; depth < 4 && batch.Count > 0; depth++)
        {
            indexed.UnionWith(batch);
            string outFile = Path.Combine(dir, "test-index.out");
            WriteDriver(Path.Combine(dir, "test-index.proj"), batch, hooks, "BaselineBuildIndex", outFile);
            (rc, output) = Cli.CaptureConfigured(wt, Cli.ConfigureBuildProcess, DotnetPath(wt), "msbuild", Path.Combine(dir, "test-index.proj"), "-t:Run", "-m", "-nologo", "-v:q");
            if (rc != 0)
            {
                throw new ToolException($"cannot index the library test projects:\n{output}");
            }

            var batchLines = File.ReadAllLines(outFile);
            lines.AddRange(batchLines);
            batch = batchLines.Where(l => l.StartsWith("R\t", StringComparison.Ordinal)).Select(l => l.Split('\t')[2])
                .Where(r => !indexed.Contains(r) && File.Exists(r) && !(r.StartsWith(root, StringComparison.Ordinal) && index.Globals.ContainsKey(r[root.Length..])))
                .Distinct(StringComparer.Ordinal).ToList();
        }

        return lines;
    }

    // How tests.proj builds test projects: the root build's properties plus the traversal's.
    static SortedDictionary<string, string> TestGlobals(Index index)
    {
        var g = new SortedDictionary<string, string>(index.RootGlobals, StringComparer.Ordinal)
        {
            ["BuildAllProjects"] = "true",
        };
        return g;
    }

    static string DotnetPath(string wt) => Path.Combine(wt, ".dotnet", "dotnet");

    static string MSBuildEscape(string s)
    {
        var sb = new StringBuilder();
        foreach (char c in s)
        {
            if (c is '%' or ';' or '$' or '@' or '\'' or '(' or ')' or '*' or '?')
            {
                sb.Append('%').Append(((int)c).ToString("X2"));
            }
            else
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    static string PropertiesMetadata(IDictionary<string, string> globals) =>
        string.Join(';', globals.Select(kv => kv.Key + "=" + MSBuildEscape(kv.Value)));

    // A project without an SDK, so it imports nothing; each listed project is built with exactly the
    // given global properties.
    static void WriteDriver(string path, IEnumerable<string> projects, IDictionary<string, string> globals, string targets, string? outFile)
    {
        var ns = System.Xml.Linq.XNamespace.None;
        var items = new System.Xml.Linq.XElement("ItemGroup",
            projects.Select(p => new System.Xml.Linq.XElement("_Project",
                new System.Xml.Linq.XAttribute("Include", MSBuildEscape(p)),
                new System.Xml.Linq.XElement("Properties", PropertiesMetadata(globals)))));
        var msbuild = new System.Xml.Linq.XElement("MSBuild",
            new System.Xml.Linq.XAttribute("Projects", "@(_Project)"),
            new System.Xml.Linq.XAttribute("Targets", targets),
            new System.Xml.Linq.XAttribute("BuildInParallel", "true"));
        var target = new System.Xml.Linq.XElement("Target", new System.Xml.Linq.XAttribute("Name", "Run"), msbuild);
        if (outFile is not null)
        {
            msbuild.Add(new System.Xml.Linq.XElement("Output", new System.Xml.Linq.XAttribute("TaskParameter", "TargetOutputs"), new System.Xml.Linq.XAttribute("ItemName", "_Line")));
            target.Add(new System.Xml.Linq.XElement("WriteLinesToFile",
                new System.Xml.Linq.XAttribute("File", MSBuildEscape(outFile)),
                new System.Xml.Linq.XAttribute("Lines", "@(_Line)"),
                new System.Xml.Linq.XAttribute("Overwrite", "true")));
        }

        new System.Xml.Linq.XDocument(new System.Xml.Linq.XElement(ns + "Project", items, target)).Save(path);
    }

    // ------------------------------------------------------------ execution

    public static void Explain(Plan plan, bool wantTests)
    {
        if (plan.FullReason is not null)
        {
            Cli.Log($"full build: {plan.FullReason}");
            return;
        }

        if (plan.Changed.Count == 0)
        {
            Cli.Log("scoped build: no files changed since the last full build; nothing to build");
            return;
        }

        Cli.Log($"scoped build: {plan.Changed.Count} files changed since the last full build or compiled by a scoped build ({string.Join(", ", plan.Changed.Take(5))}{(plan.Changed.Count > 5 ? ", ..." : "")})");
        foreach (var p in plan.Products)
        {
            Cli.Log($"  build {p}");
        }

        if (plan.TestOnly.Count > 0)
        {
            Cli.Log($"  {plan.TestOnly.Count} changed files are only inputs of test projects");
        }

        if (wantTests)
        {
            foreach (var t in plan.Tests.Take(20))
            {
                Cli.Log($"  test  {t}");
            }

            if (plan.Tests.Count > 20)
            {
                Cli.Log($"  test  ... and {plan.Tests.Count - 20} more");
            }

            if (plan.Tests.Count == 0)
            {
                Cli.Log("  no test project is affected");
            }

            if (plan.TestGap is not null)
            {
                Cli.Log($"  the selection is not provably complete: {plan.TestGap}; then runs the whole library test suite ({AllLibraryTests})");
            }
        }
    }

    public static int Run(string wt, Plan plan, bool wantTests, bool focused, Action<ProcessStartInfo> configure)
    {
        var st = LoadState(wt)!;
        if (plan.Products.Count > 0)
        {
            // Recorded first: if the build fails half way, reverting the edit must still rebuild.
            st.ScopedFiles.UnionWith(plan.Changed.Where(f => plan.Index!.Owners.ContainsKey(f)));
            st.ScopedBuilds++;
            SaveState(wt, st);
            string proj = Path.Combine(Dir(wt), "scope.proj");
            var builds = plan.Products.SelectMany(p => plan.Index!.Globals[p].Select(g => (Path: Path.Combine(wt, p), Globals: DecodeGlobals(g)))).ToList();
            WriteDriver(proj, builds.Select(b => b.Path), new Dictionary<string, string>(), "Build", null);
            RewriteProperties(proj, builds.Select(b => b.Globals).ToList());
            int rc = RunMSBuild(wt, proj, "scope", restore: false, configure);
            if (rc != 0)
            {
                return rc;
            }

            Cli.Log("note: the scoped build updates the libraries in testhost and the runtime pack layout, but not R2R images, installers or host tests; use --full for those");
        }

        if (!wantTests)
        {
            return 0;
        }

        if (plan.Tests.Count > 0)
        {
            int rc = RunTests(wt, plan, plan.Tests, "scope-tests", configure);
            if (rc != 0)
            {
                return rc;
            }
        }

        if (plan.TestGap is null)
        {
            return 0;
        }

        if (focused)
        {
            Cli.Log($"warning: --focused: did not run the whole library test suite ({AllLibraryTests}) although other tests may be affected: {plan.TestGap}; the edit is not fully tested");
            return 0;
        }

        Cli.Log($"running the whole library test suite ({AllLibraryTests}) too, because {plan.TestGap} (--focused skips it)");
        return RunTests(wt, plan, [AllLibraryTests], "scope-tests-all", configure);
    }

    // The test projects build.sh libs.tests -test runs for this OS: it applies ProjectExclusions and
    // skips projects with no target framework for it.
    const string AllLibraryTests = "src/libraries/tests.proj";

    static int RunTests(string wt, Plan plan, IEnumerable<string> tests, string name, Action<ProcessStartInfo> configure)
    {
        string testProj = Path.Combine(Dir(wt), name + ".proj");
        var globals = TestGlobals(plan.Index!);
        var paths = tests.Select(p => Path.Combine(wt, p)).ToList();
        WriteDriver(testProj, paths, globals, "Build;Test", null);
        AddRestoreTarget(testProj, paths, globals);
        return RunMSBuild(wt, testProj, name, restore: true, configure);
    }

    static void RewriteProperties(string proj, List<SortedDictionary<string, string>> perProject)
    {
        var doc = System.Xml.Linq.XDocument.Load(proj);
        foreach (var (item, globals) in doc.Root!.Element("ItemGroup")!.Elements("_Project").Zip(perProject))
        {
            item.Element("Properties")!.Value = PropertiesMetadata(globals);
        }

        doc.Save(proj);
    }

    // Restores all projects in one static-graph NuGet restore of a traversal project, so the shared
    // closure (TestUtilities, ...) is restored once and the projects are restored in parallel.
    static void AddRestoreTarget(string proj, IEnumerable<string> projects, SortedDictionary<string, string> globals)
    {
        string restoreProj = Path.ChangeExtension(proj, ".restore.proj");
        new System.Xml.Linq.XDocument(new System.Xml.Linq.XElement("Project",
            new System.Xml.Linq.XAttribute("Sdk", "Microsoft.Build.Traversal"),
            new System.Xml.Linq.XElement("ItemGroup", projects.Select(p => new System.Xml.Linq.XElement("ProjectReference",
                new System.Xml.Linq.XAttribute("Include", MSBuildEscape(p))))))).Save(restoreProj);
        var doc = System.Xml.Linq.XDocument.Load(proj);
        doc.Root!.Add(new System.Xml.Linq.XElement("Target", new System.Xml.Linq.XAttribute("Name", "Restore"),
            new System.Xml.Linq.XElement("MSBuild",
                new System.Xml.Linq.XAttribute("Projects", MSBuildEscape(restoreProj)),
                new System.Xml.Linq.XAttribute("Targets", "Restore"),
                new System.Xml.Linq.XAttribute("Properties", PropertiesMetadata(globals)))));
        var run = doc.Root.Elements("Target").First(t => (string?)t.Attribute("Name") == "Run").Element("MSBuild")!;
        run.SetAttributeValue("ContinueOnError", "ErrorAndContinue");
        doc.Save(proj);
    }

    static int RunMSBuild(string wt, string proj, string name, bool restore, Action<ProcessStartInfo> configure)
    {
        string binlog = Path.Combine(wt, "artifacts", "log", "baseline-build", name + ".binlog");
        Directory.CreateDirectory(Path.GetDirectoryName(binlog)!);
        List<string> args = ["msbuild", proj, "-t:Run", "-m", "-nr:false", "-nologo", "-v:m", $"-bl:{binlog}", .. restore ? new[] { "-restore" } : []];
        Cli.Log($"{DotnetPath(wt)} {string.Join(' ', args)}");
        var psi = new ProcessStartInfo(DotnetPath(wt)) { WorkingDirectory = wt, UseShellExecute = false };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        configure(psi);
        using var proc = Process.Start(psi)!;
        proc.WaitForExit();
        return proc.ExitCode;
    }

    public static string Describe(string wt)
    {
        var st = LoadState(wt);
        if (st is null)
        {
            return "no full build recorded; the next build-worktree does a full build";
        }

        string scoped = st.ScopedBuilds == 0 ? "" : $"; {st.ScopedBuilds} scoped builds since, covering {st.ScopedFiles.Count} files";
        return $"last full build {st.Time.ToLocalTime():yyyy-MM-dd HH:mm} at {st.Head[..11]} ({st.Profile}){scoped}";
    }
}
