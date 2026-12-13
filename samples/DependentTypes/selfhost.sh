#!/usr/bin/env bash
# Build the C# compiler with this fork twice and run tensor checks with the result.
set -euo pipefail
baseline=
if [[ $# -eq 2 && "$1" == --compare && -f "$2/csc.dll" ]]; then
    baseline=$(cd -- "$2" && pwd)
elif [[ $# -ne 0 ]]; then
    printf 'Usage: %s [--compare directory-containing-original-csc.dll]\n' "$0" >&2
    exit 2
fi
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"
source env.sh
root="$PWD"
mkdir -p .logs
work=$(mktemp -d "$root/.logs/selfhost.XXXXXXXX")
trap 'rm -rf -- "$work"' EXIT

./build.sh
first="$repo/artifacts/bin/csc/Release/net10.0"
compiler=Microsoft.CodeAnalysis.CSharp
(
    cd "$repo"
    # Ask MSBuild for the real compiler inputs, including references, source
    # generators, defines and resources. Leave the normal output tree intact.
    dotnet msbuild "src/Compilers/CSharp/Portable/$compiler.csproj" \
        -t:PrepareResources,Compile -p:TargetFramework=net10.0 -p:Configuration=Release \
        -p:BuildProjectReferences=false -p:UseSharedCompilation=false \
        -p:SkipCompilerExecution=true -p:ProvideCommandLineArgs=true \
        -p:NonExistentFile="$work/force-compile" -m:1 -nr:false -nologo \
        -getItem:CscCommandLineArgs > "$work/inputs.json"
)
python3 - "$work" <<'PY'
from pathlib import Path
import json, sys
work = Path(sys.argv[1])
items = json.loads((work / "inputs.json").read_text())["Items"]["CscCommandLineArgs"]
args = [item["Identity"] for item in items]
source_count = sum(arg.endswith(".cs") and not arg.startswith("/embed:") for arg in args)
if source_count == 0 or not any(arg.endswith("Binder/Binder_ValueArguments.cs") for arg in args):
    raise SystemExit("Missing compiler source files in MSBuild inputs")
print(f"Building the C# compiler from {source_count} source files.")
outputs = ("/out:", "/refout:", "/doc:", "/generatedfilesout:", "/pdb:", "/errorlog:")
args = [arg for arg in args if not arg.startswith(outputs + ("/noconfig", "/langversion:"))]
# MSBuild quotes switch values and linked files but returns the other source
# paths unquoted. Preserve each of those as one response-file argument.
args = [f'"{a}"' if a.endswith(".cs") and " " in a and '"' not in a else a for a in args]
args += ["/langversion:preview"]
(work / "compiler.rsp").write_text("\n".join(args) + "\n")
PY

compile_stage() (
    local previous="$1" out="$2"
    mkdir -p "$out" "$work/output"
    cp "$first"/{csc,csc.dll,csc.deps.json,csc.runtimeconfig.json,Microsoft.CodeAnalysis.dll,System.IO.Hashing.dll} "$out/"
    cd "$repo/src/Compilers/CSharp/Portable"
    # Use identical paths for the embedded PDB and generated source documents.
    dotnet "$previous/csc.dll" /noconfig @"$work/compiler.rsp" \
        "/out:$work/output/$compiler.dll" "/doc:$work/output/$compiler.xml"
    mv "$work/output/$compiler.dll" "$out/"
)

if [[ -n "$baseline" ]]; then
    compile_stage "$baseline" "$work/original"
    compile_stage "$first" "$work/disabled"
    cmp "$work/original/$compiler.dll" "$work/disabled/$compiler.dll"
    echo 'The original compiler and the fork with the feature disabled produced byte-identical assemblies.'
fi

printf '%s\n' '/features:dependent-types' >> "$work/compiler.rsp"
compile_stage "$first" "$work/second"
compile_stage "$work/second" "$work/third"
cmp "$work/second/$compiler.dll" "$work/third/$compiler.dll"
echo 'The second and third C# compiler assemblies are byte-identical.'
if [[ -n "$baseline" ]]; then
    cmp "$work/original/$compiler.dll" "$work/third/$compiler.dll"
    echo 'All four outputs are byte-identical.'
fi

# Isolated output directories prevent the SDK from reusing the sample binaries
# built with the first compiler. The executable uses the last compiler's DLL.
dotnet build Checks --artifacts-path "$work/checks" --source "$NUGET_PACKAGES" \
    -p:CscToolPath="$work/third" -p:UseSharedCompilation=false \
    --disable-build-servers -c Release -m:1 -v:q
dotnet "$work/checks/bin/Checks/release/Checks.dll"
