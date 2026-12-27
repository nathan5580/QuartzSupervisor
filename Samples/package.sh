#!/usr/bin/env bash
# Build the portable examples from a checkout. Staging each build in a new
# directory prevents stale DLLs and local settings from entering the archive.
set -euo pipefail
cd "$(dirname "$0")/.."
mkdir -p artifacts
stage=$(mktemp -d "$PWD/artifacts/quick-start.XXXXXXXX")
trap 'rm -r -- "$stage"' EXIT
output="$stage/QuartzSupervisor"
dotnet publish Samples/QuickStart -c Release -o "$output"
for app in Embedded Quartz3Api Quartz4Api Standalone; do
    dotnet publish "Samples/$app" -c Release -p:UseAppHost=false -o "$output/$app"
done
cp LICENSE Samples/QuickStart/{Demo.command,Multi-API.command,Demo.cmd,Multi-API.cmd,launch.sh,README.md,Demarrage.md} "$output/"
chmod +x "$output/"{Demo.command,Multi-API.command,launch.sh}
(
    cd "$stage"
    COPYFILE_DISABLE=1 zip -qrX QuartzSupervisor-Demo.zip QuartzSupervisor \
        -x '*.pdb' '*/.DS_Store' '*/._*'
    unzip -tq QuartzSupervisor-Demo.zip
)
mv "$stage/QuartzSupervisor-Demo.zip" artifacts/QuartzSupervisor-Demo.zip
echo "Ready in artifacts/QuartzSupervisor-Demo.zip"
