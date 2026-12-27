#!/usr/bin/env bash
# The .NET launcher owns the demo processes on Windows, Linux and macOS.
set -euo pipefail
cd "$(dirname "$0")"
if [ ! -f QuartzSupervisor.Demo.dll ]; then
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
exec dotnet QuartzSupervisor.Demo.dll "$@"
