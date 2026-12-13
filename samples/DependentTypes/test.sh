#!/usr/bin/env bash
# Run the compiler tests and validate both successful and invalid tensor programs.
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"
source env.sh
export DOTNET_CLI_UI_LANGUAGE=en-US
root="$PWD"
mkdir -p .logs
case "${1:-}" in
    "") suites=(CSharp16) ;;
    --full) suites=(CSharp16 CSharp15 Syntax Symbol IOperation Semantic Emit Emit2 Emit3 CommandLine EndToEnd Core) ;;
    *) printf 'Usage: %s [--full]\n' "$0" >&2; exit 2 ;;
esac

./build.sh
dotnet Demo/bin/Release/net11.0/Demo.dll
dotnet Demo/bin/Release/net11.0/Demo.dll 1 2 3 4 5 6 7 8 9 10 > .logs/runtime-input.log
grep -Fq 'row * rowᵀ  = 385' .logs/runtime-input.log
dotnet build Checks --source "$NUGET_PACKAGES" --disable-build-servers -c Release -m:1 -v:q
dotnet Checks/bin/Release/net11.0/Checks.dll
if [[ ${1:-} == --full ]]; then
    echo 'Checking the scalar fallback with hardware intrinsics disabled.'
    DOTNET_EnableHWIntrinsic=0 dotnet Checks/bin/Release/net11.0/Checks.dll
fi

# The invalid project deliberately contains one error per example. Do not
# treat an arbitrary build failure (a missing compiler, for example) as a pass.
if dotnet build Invalid --source "$NUGET_PACKAGES" --disable-build-servers -c Release -m:1 -v:q > .logs/invalid.log 2>&1; then
    echo 'Invalid tensor operations unexpectedly compiled.' >&2
    exit 1
fi
python3 - <<'PY'
from pathlib import Path
import re
log = Path('.logs/invalid.log').read_text()
errors = set(re.findall(r'Program\.cs\((\d+),\d+\): error (CS\d+):', log))
expected = {('6','CS9421'), ('7','CS9413'), ('8','CS0029'), ('9','CS9416'), ('10','CS9416'), ('11','CS9416')}
if errors != expected or not re.search(r'\b6 Error\(s\)', log):
    raise SystemExit(log)
print("Verified all six expected compile-time errors.")
PY

if [[ ! -f "$NUGET_PACKAGES/xunit.runner.console/2.9.3/tools/net6.0/xunit.console.dll" ]]; then
    dotnet restore tools/Runner/Runner.csproj --disable-build-servers
fi

# Use the in-process xUnit runner. No test-host socket or global tools required.
run_compiler_tests() (
    cd "$repo"
    suite="$1"
    name="Microsoft.CodeAnalysis.CSharp.$suite.UnitTests"
    project="src/Compilers/CSharp/Test/$suite/$name.csproj"
    if [[ "$suite" == Core ]]; then
        name=Microsoft.CodeAnalysis.UnitTests
        project="src/Compilers/Core/CodeAnalysisTest/$name.csproj"
    fi
    out="artifacts/bin/$name/Release/net10.0"
    log="$root/.logs/$suite"
    echo "Building $name"
    dotnet build "$project" -f net10.0 -c Release \
        --disable-build-servers -m:1 -v:q > "$log-build.log" 2>&1 || { cat "$log-build.log"; exit 1; }

    # The console runner resolves dependencies of VB interop tests locally.
    if [[ "$suite" != CSharp16 ]]; then
        cp "$runtime_dir/"Microsoft.VisualBasic*.dll "$out/"
    fi
    if [[ "$suite" == Core ]]; then
        # Core's temporary path tests run an SDK file-based app. Keep its
        # restore local and use the installed JIT without Native AOT packs.
        export RestoreSources="$NUGET_PACKAGES" UseSharedCompilation=false DOTNET_CLI_USE_MSBUILD_SERVER=0
        export CustomBeforeMicrosoftCommonTargets="$root/tools/TempPathTestHost.targets"
        # The file-based test host inherits Directory.Build.props from its
        # source directory. Keep it outside the sample's project hierarchy.
        core_cache=$(mktemp -d /tmp/roslyn-core.XXXXXXXX)
        trap 'rm -rf -- "$core_cache"' EXIT
        export XDG_CACHE_HOME="$core_cache"
    fi
    # Roslyn's TooDeepObjectInitializer and code-generation stress tests expect
    # an insufficient-stack diagnostic. A Linux 8 MiB stack can fit their input.
    # Limit the test process only, never the compiler build or the caller's shell.
    if [[ "$suite" == Syntax || "$suite" == Emit ]]; then
        ulimit -s 1024
    fi
    runner=dotnet
    if [[ "$suite" == CommandLine && "$root$DOTNET_ROOT" =~ [^[:alnum:]_./-] ]]; then
        # The stdin tests embed absolute host, framework and compiler paths in
        # a nested sh -c command. Give them simple paths without shell syntax.
        host=$(mktemp -d /tmp/roslyn-cli.XXXXXXXX)
        trap 'rm -rf -- "$host"' EXIT
        cp "$DOTNET_ROOT/dotnet" "$host/dotnet"
        ln -s "$DOTNET_ROOT/host" "$DOTNET_ROOT/shared" "$host/"
        ln -s "$PWD/$out" "$host/tests"
        export DOTNET_INSTALL_DIR="$host"
        runner="$host/dotnet"
        out="$host/tests"
    fi
    DOTNET_ROLL_FORWARD=Major "$runner" "$NUGET_PACKAGES/xunit.runner.console/2.9.3/tools/net6.0/xunit.console.dll" \
        "$out/$name.dll" -noshadow -noappdomain -nocolor -parallel none > "$log.log" 2>&1 || { cat "$log.log"; exit 1; }
    tail -1 "$log.log"
)
for suite in "${suites[@]}"; do
    run_compiler_tests "$suite"
done

python3 - "${suites[@]}" <<'PY'
from pathlib import Path
import re, sys
passed = skipped = 0
for suite in sys.argv[1:]:
    log = Path(f".logs/{suite}.log").read_text()
    match = re.search(r'Total: (\d+), Errors: 0, Failed: 0, Skipped: (\d+)', log)
    if not match:
        raise SystemExit(f"Missing successful test summary for {suite}.")
    total, omitted = map(int, match.groups())
    passed += total - omitted
    skipped += omitted
print(f"Roslyn tests complete. {passed:,} passed, {skipped:,} skipped, 0 failed.")
PY
