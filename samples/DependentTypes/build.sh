#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"
source env.sh
(
    cd "$repo"
    dotnet build src/Compilers/CSharp/csc/AnyCpu/csc.csproj -c Release -f net10.0 \
        --disable-build-servers -m:1 -v:q
)
dotnet build Demo --source "$NUGET_PACKAGES" --disable-build-servers -c Release -m:1 -v:q
