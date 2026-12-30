#!/usr/bin/env bash
# All Rider run configurations (.run/ and .idea/) as a single script, for working without Rider.
#
# Usage:
#   scripts/run.sh                          # pick a configuration from a menu
#   scripts/run.sh <name> [options] [args]  # start it directly, args are passed on to the program
#   scripts/run.sh --list
#
# Options:
#   --release    use the Release instead of the Debug configuration
#   --no-build   start the existing build
#
# Examples:
#   scripts/run.sh osu
#   scripts/run.sh benchmarks --release --filter '*Realm*'
#   scripts/run.sh installer -Platforms win,linux

set -euo pipefail

root="$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")/.." && pwd)"

# name | description
configs=(
    'osu|osu!'
    'osu-installed|osu! (Installed Data)'
    'osu-second|osu! (Second Client)'
    'dual|Dual client test (osu! + Second Client)'
    'tournament|Tournament'
    'tests|osu! (Tests)'
    'tests-osu|OsuRuleset (Tests)'
    'tests-taiko|TaikoRuleset (Tests)'
    'tests-catch|CatchRuleset (Tests)'
    'tests-mania|ManiaRuleset (Tests)'
    'tests-tournament|Tournament (Tests)'
    'benchmarks|Benchmarks'
    'fps-dll|Build osu!fps DLL'
    'fps-dll-install|Build and install osu!fps DLL'
    'installer|Build slop! installer (local, nothing is published)'
    'release-nightly|Release slop! (nightly) - PUBLISHES to GitHub'
    'release|Release slop! - PUBLISHES to GitHub'
)

die() { echo "$*" >&2; exit 1; }

list_configs() {
    local entry
    for entry in "${configs[@]}"; do printf '  %-18s %s\n' "${entry%%|*}" "${entry#*|}"; done
}

has_sdk() { [[ -x "$1" ]] && (cd "$root" && "$1" --version) &> /dev/null; }

# Uses the dotnet from PATH if it has an SDK matching global.json, otherwise the one in ~/.dotnet.
setup_dotnet() {
    local dotnet
    dotnet="$(command -v dotnet || true)"

    if ! has_sdk "$dotnet"; then
        dotnet="$HOME/.dotnet/dotnet"
        has_sdk "$dotnet" || die 'No matching .NET 10 SDK found (see global.json). Install it, e.g. with: sudo pacman -S dotnet-sdk-10.0'
    fi

    DOTNET_ROOT="$(dirname -- "$(readlink -f -- "$dotnet")")"
    export DOTNET_ROOT
    export PATH="$DOTNET_ROOT:$PATH:$HOME/.dotnet/tools"
}

build() {
    [[ $no_build == 1 ]] && return
    dotnet build "$root/$1/$1.csproj" -c "$configuration" -v minimal -clp:ErrorsOnly
}

# start <project> <assembly> [args...], from its output folder like Rider does. Replaces the current shell.
start() {
    local dir="$root/$1/bin/$configuration/net10.0" assembly="$2"
    shift 2
    [[ -f "$dir/$assembly.dll" ]] || die "$dir/$assembly.dll doesn't exist, run without --no-build first."
    cd "$dir"
    exec dotnet "$assembly.dll" "$@"
}

run_project() { build "$1"; start "$@"; }

run_powershell() {
    command -v pwsh > /dev/null || die "PowerShell is required. Install it with: dotnet tool install -g powershell --version '7.6.*'"
    pwsh -NoProfile -File "$@"
}

run_dual() {
    build osu.Desktop
    # Otherwise whichever client starts last exits again.
    export SLOP_ALLOW_MULTIPLE_INSTANCES=1
    # Background jobs ignore Ctrl+C.
    trap 'kill $(jobs -p) 2> /dev/null' INT TERM
    start osu.Desktop 'osu!' "$@" &
    start osu.Desktop 'osu!' --debug-client-id=1 "$@" &
    wait
}

name="${1-}"

case "$name" in
    -h | --help) sed -n '2,/^$/s/^# \{0,1\}//p' "${BASH_SOURCE[0]}"; echo 'Configurations:'; list_configs; exit ;;
    -l | --list) list_configs; exit ;;
    '')
        [[ -t 0 ]] || { list_configs; exit 1; }
        PS3='Number: '
        select choice in "${configs[@]#*|}"; do
            [[ -n "$choice" ]] && break
        done
        [[ -n "${choice-}" ]] || exit 1
        name="${configs[REPLY - 1]%%|*}"

        # A wrong number shouldn't publish anything.
        if [[ $name == release* ]]; then
            read -rp "Really publish '$name' to GitHub? [y/N] " answer
            [[ $answer == [yY] ]] || exit 1
        fi
        ;;
    *) shift ;;
esac

configuration=Debug
no_build=0
while [[ $# -gt 0 ]]; do
    case "$1" in
        --release) configuration=Release ;;
        --no-build) no_build=1 ;;
        *) break ;;
    esac
    shift
done

[[ " ${configs[*]%%|*} " == *" $name "* ]] || { echo "Unknown configuration '$name'. Available:" >&2; list_configs >&2; exit 1; }

setup_dotnet

case "$name" in
    osu) run_project osu.Desktop 'osu!' "$@" ;;
    osu-installed) SLOP_USE_INSTALLED_DATA=1 run_project osu.Desktop 'osu!' "$@" ;;
    osu-second) SLOP_ALLOW_MULTIPLE_INSTANCES=1 run_project osu.Desktop 'osu!' --debug-client-id=1 "$@" ;;
    dual) run_dual "$@" ;;
    tournament) run_project osu.Desktop 'osu!' --tournament "$@" ;;
    tests) run_project osu.Game.Tests osu.Game.Tests "$@" ;;
    tests-osu) run_project osu.Game.Rulesets.Osu.Tests osu.Game.Rulesets.Osu.Tests "$@" ;;
    tests-taiko) run_project osu.Game.Rulesets.Taiko.Tests osu.Game.Rulesets.Taiko.Tests "$@" ;;
    tests-catch) run_project osu.Game.Rulesets.Catch.Tests osu.Game.Rulesets.Catch.Tests "$@" ;;
    tests-mania) run_project osu.Game.Rulesets.Mania.Tests osu.Game.Rulesets.Mania.Tests "$@" ;;
    tests-tournament) run_project osu.Game.Tournament.Tests osu.Game.Tournament.Tests "$@" ;;
    benchmarks) run_project osu.Game.Benchmarks osu.Game.Benchmarks "$@" ;;
    fps-dll) run_powershell "$root/osu-fps/build-dll.ps1" "$@" ;;
    fps-dll-install) run_powershell "$root/osu-fps/build-dll.ps1" -Install "$@" ;;
    installer)
        [[ " ${*,,} " == *' -platforms'* ]] || set -- -Platforms linux "$@"
        run_powershell "$root/release-build.ps1" -Nightly -SkipUpload "$@"
        ;;
    release-nightly) run_powershell "$root/release-build.ps1" -Nightly "$@" ;;
    release) run_powershell "$root/release-build.ps1" "$@" ;;
esac
