# Source this from a script or an interactive Bash shell.
sample_dir=$(cd -- "$(dirname -- "${BASH_SOURCE[0]}")" && pwd)
repo=$(cd -- "$sample_dir/../.." && pwd)
cache="$sample_dir/.cache"

# Match the SDK and compiler host runtime pinned by this Roslyn checkout.
read -r sdk runtime < <(python3 - "$repo/global.json" <<'PY'
import json, sys
with open(sys.argv[1], encoding="utf-8-sig") as f:
    config = json.load(f)
print(config["sdk"]["version"], config["tools"]["runtimes"]["dotnet"][0])
PY
) || return 1

# Reuse an installed toolchain when possible. Only install inside the sample
# cache, never into a system installation or another checkout's SDK.
select_sample_dotnet() {
    local candidate system_dotnet
    system_dotnet=$(type -P dotnet || true)
    if [[ -n "$system_dotnet" ]]; then
        system_dotnet=$(dirname -- "$(readlink -f -- "$system_dotnet")")
    fi
    for candidate in "${DOTNET_ROOT:-}" "$cache/dotnet" "$repo/.dotnet" "$system_dotnet"; do
        if [[ -n "$candidate" && -x "$candidate/dotnet" && -d "$candidate/sdk/$sdk" ]] &&
           compgen -G "$candidate/shared/Microsoft.NETCore.App/${runtime%.*}.*" >/dev/null; then
            DOTNET_ROOT=$(cd -- "$candidate" && pwd -P)
            return
        fi
    done

    DOTNET_ROOT="$cache/dotnet"
    mkdir -p "$DOTNET_ROOT" || return 1
    curl --fail --location --retry 4 --proto '=https' https://dot.net/v1/dotnet-install.sh \
        -o "$cache/dotnet-install.sh" || return 1
    if [[ ! -d "$DOTNET_ROOT/sdk/$sdk" ]]; then
        bash "$cache/dotnet-install.sh" --version "$sdk" --install-dir "$DOTNET_ROOT" --no-path || return 1
    fi
    if [[ ! -d "$DOTNET_ROOT/shared/Microsoft.NETCore.App/$runtime" ]]; then
        bash "$cache/dotnet-install.sh" --runtime dotnet --version "$runtime" \
            --install-dir "$DOTNET_ROOT" --no-path --skip-non-versioned-files || return 1
    fi
}
select_sample_dotnet || return 1
unset -f select_sample_dotnet

export DOTNET_ROOT DOTNET_INSTALL_DIR="$DOTNET_ROOT"
export PATH="$DOTNET_ROOT:$PATH"
export DOTNET_NOLOGO=1 DOTNET_CLI_TELEMETRY_OPTOUT=1 DOTNET_CLI_USE_MSBUILD_SERVER=0
export DOTNET_CLI_HOME="${DOTNET_CLI_HOME:-$cache/cli}"
export NUGET_PACKAGES="${NUGET_PACKAGES:-$cache/packages}"
mkdir -p "$DOTNET_CLI_HOME" "$NUGET_PACKAGES" || return 1
export XDG_CACHE_HOME="$cache/xdg/cache" XDG_DATA_HOME="$cache/xdg/data" XDG_RUNTIME_DIR="$cache/xdg/run"
mkdir -p -m 700 "$XDG_CACHE_HOME" "$XDG_DATA_HOME" "$XDG_RUNTIME_DIR" || return 1
NUGET_PACKAGES=$(cd -- "$NUGET_PACKAGES" && pwd -P)
runtime_dir=$(printf '%s\n' "$DOTNET_ROOT/shared/Microsoft.NETCore.App/${runtime%.*}."* | sort -V | tail -n1)
