#!/usr/bin/env bash
# Local .NET 11 demo. Each Quartz version runs in its own process.
set -euo pipefail
cd "$(dirname "$0")"
if [ ! -f Embedded/Embedded.dll ]; then
    echo "Build and unzip the demo first with bash Samples/package.sh, then run this launcher from the extracted archive." >&2
    exit 1
fi
if [ -x "$HOME/.dotnet/dotnet" ] && "$HOME/.dotnet/dotnet" --list-runtimes | grep -q '^Microsoft.AspNetCore.App 11\.'; then
    export DOTNET_ROOT="$HOME/.dotnet" PATH="$HOME/.dotnet:$PATH"
fi
if ! command -v dotnet >/dev/null || ! dotnet --list-runtimes | grep -q '^Microsoft.AspNetCore.App 11\.'; then
    echo "Install the ASP.NET Core 11 runtime from https://dotnet.microsoft.com/download/dotnet/11.0"
    exit 1
fi
if [ "${1:-}" = "viewer" ]; then
    shift
    cd Standalone
    exec dotnet QuartzSupervisor.Standalone.dll "$@"
fi
# Keep real API settings and custom Kestrel bindings out of the examples.
# The viewer above intentionally uses the operator's configuration.
while IFS= read -r setting; do
    unset "$setting"
done < <(compgen -e | grep -Ei '^((ASPNETCORE|DOTNET)_)?(QS_|Api$|Apis__|Dashboard__|DashboardPath$|Kestrel__|Logging__|Token$|AllowedHosts$|AllowControl$|DemoToken$)')
scratch=$(mktemp -d "${TMPDIR:-/tmp}/quartz-supervisor.XXXXXXXX")
pids=()
cleanup() {
    trap - INT TERM EXIT
    if (( ${#pids[@]} > 0 )); then
        kill -TERM "${pids[@]}" 2>/dev/null || true
        wait || true
    fi
    rm -f "$scratch"/*.log
    rmdir "$scratch"
}
trap cleanup EXIT
trap 'exit 130' INT TERM
serve() {
    local group=$1 dll=$2
    shift 2
    local output="$scratch/$group.log"
    (cd "$group" && exec env Logging__LogLevel__Default=Warning "Logging__LogLevel__Microsoft.Hosting.Lifetime=Information" dotnet "$dll" "$@") > "$output" 2>&1 &
    local pid=$!
    pids+=("$pid")
    for ((attempt=0; attempt<300; attempt++)); do
        if ! kill -0 "$pid" 2>/dev/null; then break; fi
        address=$(awk '/Now listening on: http:\/\/127[.]0[.]0[.]1:[0-9]+/{print $NF; exit}' "$output")
        if [[ "$address" == http://127.0.0.1:* ]]; then return 0; fi
        sleep 0.1
    done
    echo "Could not start $group."
    tail -n 25 "$output"
    exit 1
}
case "${1:-demo}" in
  demo)
    serve Embedded Embedded.dll --environment Development --urls http://127.0.0.1:0
    ;;
  multi)
    command -v openssl >/dev/null || { echo "Install OpenSSL for the two-API example." >&2; exit 1; }
    echo "Starting both demo services…"
    first=$(openssl rand -hex 24)
    second=$(openssl rand -hex 24)
    DemoToken="$first" AllowControl=true serve Quartz3Api Quartz3Api.dll --Port 0
    stock="$address/quartz-api"
    DemoToken="$second" serve Quartz4Api Quartz4Api.dll --Port 0
    orders="$address/quartz-api"
    Apis__stock__Token="$first" Apis__orders__Token="$second" serve Standalone QuartzSupervisor.Standalone.dll \
       --Port 0 --AllowControl true --Apis:stock:Url "$stock" --Apis:stock:Environment Staging --Apis:orders:Url "$orders" --Apis:orders:Environment Production --Apis:orders:ReadOnly true
    unset first second
    ;;
  *) echo "bash launch.sh [demo|multi|viewer --help]"; exit 2 ;;
esac
url="$address/quartz-supervisor/"
echo "Quartz Supervisor · $url"
echo "Ctrl+C stops the local services and clears the demo data."
if [[ "${QS_OPEN:-1}" == "1" && "$(uname -s)" == "Darwin" ]]; then open "$url" || true; fi
wait "${pids[${#pids[@]}-1]}"
