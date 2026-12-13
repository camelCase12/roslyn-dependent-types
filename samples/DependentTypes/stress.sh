#!/usr/bin/env bash
# Run the malformed-input corpus against Debug compiler assemblies.
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"
source env.sh
(
    cd "$repo"
    dotnet build src/Compilers/CSharp/csc/AnyCpu/csc.csproj -c Debug -f net10.0 --disable-build-servers -m:1 -v:q
)
dotnet build tools/Stress --source "$NUGET_PACKAGES" --disable-build-servers -c Release -m:1 -v:q
dotnet tools/Stress/bin/Release/net11.0/Stress.dll
