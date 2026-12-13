#!/usr/bin/env bash
set -euo pipefail
cd -- "$(dirname -- "${BASH_SOURCE[0]}")"
source env.sh
./build.sh
dotnet Demo/bin/Release/net11.0/Demo.dll "$@"
