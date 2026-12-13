#!/usr/bin/env bash
# Compare the same optimized binary with and without hardware intrinsics.
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"
source env.sh
./build.sh
dotnet build Benchmarks --source "$NUGET_PACKAGES" -c Release --disable-build-servers -m:1 -v:q
app=Benchmarks/bin/Release/net11.0/Benchmarks.dll
export DOTNET_TieredCompilation=0
DOTNET_EnableHWIntrinsic=0 dotnet "$app"
DOTNET_EnableHWIntrinsic=1 dotnet "$app"
