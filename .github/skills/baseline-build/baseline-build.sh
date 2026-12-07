#!/usr/bin/env bash
# Compiles baseline-build.cs once per content version outside the repo (so the repo's global.json and
# Directory.Build.props don't apply), then runs it. Concurrent callers share one compile.
set -euo pipefail

script_dir="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
root="${BASELINE_BUILD_ROOT:-$HOME/.dotnet-runtime}"
tool_dir="$root/tool"
mkdir -p "$tool_dir"

if [[ ! -f "$tool_dir/global.json" ]]; then
    printf '{ "sdk": { "rollForward": "latestMajor", "allowPrerelease": true } }\n' > "$tool_dir/global.json"
fi

# The tool's only package (MSBuild.StructuredLogger) is on dotnet-public, which the repo already restores from.
if [[ ! -f "$tool_dir/NuGet.config" ]]; then
    cat > "$tool_dir/NuGet.config" <<'XML'
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="dotnet-public" value="https://pkgs.dev.azure.com/dnceng/public/_packaging/dotnet-public/nuget/v3/index.json" />
  </packageSources>
</configuration>
XML
fi

# Agents often put a repo-local .dotnet (a prerelease SDK that is deleted with its worktree) first on
# PATH, so skip those and record the host that compiled the tool; it must also run it.
find_dotnet() {
    local IFS=: dir
    for dir in $PATH; do
        if [[ -x "$dir/dotnet" && ! ( "$(basename "$dir")" == .dotnet && -e "$dir/../.git" ) ]]; then
            echo "$dir/dotnet"; return
        fi
    done
    for candidate in "$HOME/.dotnet/dotnet" /usr/local/share/dotnet/dotnet /usr/share/dotnet/dotnet "$root"/builders/*/src/.dotnet/dotnet; do
        if [[ -x "$candidate" ]]; then echo "$candidate"; return; fi
    done
}

version="$(git hash-object "$script_dir/baseline-build.cs")"
version_dir="$tool_dir/v-${version:0:16}"
dll="$version_dir/bin/baseline-build.dll"

dotnet_cmd="$(cat "$version_dir/dotnet" 2>/dev/null || true)"
if [[ ! -f "$dll" || ! -x "$dotnet_cmd" ]]; then
    # mkdir is atomic; the owner's pid lets a crashed compile's lock be reclaimed.
    lock="$version_dir.lock"
    until mkdir "$lock" 2>/dev/null; do
        owner="$(cat "$lock/pid" 2>/dev/null || true)"
        if [[ -n "$owner" ]] && ! kill -0 "$owner" 2>/dev/null; then
            rm -rf "$lock"
            continue
        fi
        sleep 1
    done
    echo $$ > "$lock/pid"
    trap 'rm -rf "$lock"' EXIT
    dotnet_cmd="$(cat "$version_dir/dotnet" 2>/dev/null || true)"
    if [[ ! -f "$dll" || ! -x "$dotnet_cmd" ]]; then
        dotnet_cmd="$(find_dotnet)"
        if [[ -z "$dotnet_cmd" ]]; then
            echo "baseline-build: a .NET 10+ SDK ('dotnet') is required on PATH" >&2
            exit 1
        fi
        mkdir -p "$version_dir"
        rm -rf "$version_dir/bin"
        cp "$script_dir/baseline-build.cs" "$version_dir/baseline-build.cs"
        rm -rf "$version_dir/bin.tmp"
        if ! (cd "$version_dir" && "$dotnet_cmd" build baseline-build.cs -o "$version_dir/bin.tmp" > "$version_dir/build.log" 2>&1); then
            cat "$version_dir/build.log" >&2
            exit 1
        fi
        mv "$version_dir/bin.tmp" "$version_dir/bin"
        echo "$dotnet_cmd" > "$version_dir/dotnet"
    fi
    rm -rf "$lock"
    trap - EXIT
fi

export BASELINE_BUILD_CWD="$PWD"
export BASELINE_BUILD_SELF="$script_dir/baseline-build.sh"
exec "$dotnet_cmd" "$dll" "$@"
