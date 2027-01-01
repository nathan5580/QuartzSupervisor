#!/usr/bin/env bash
# Compare shipped package assets, including both target frameworks, with the original APIs.
# Run from a clone with full history after packing the candidate under artifacts/packages.
set -euo pipefail

root=$(cd "$(dirname "$0")/.." && pwd)
cd "$root"
work=$(mktemp -d "${TMPDIR:-/tmp}/qs-api.XXXXXXXX")
work=$(cd "$work" && pwd -P)
trap 'rm -r -- "$work"' EXIT
version=$(dotnet msbuild Libraries/QuartzSupervisor.Integration -nologo -getProperty:PackageVersion)
dotnet tool install Microsoft.DotNet.ApiCompat.Tool --version 11.0.101 --tool-path "$work/bin"

check_baseline() {
    local commit=$1 baseline=$2 target="$work/$2" project id
    mkdir -p "$target"
    git archive "$commit" -- Libraries Directory.Build.props Directory.Packages.props global.json LICENSE | tar -xf - -C "$target"
    for project in "$target"/Libraries/*/*.csproj; do
        # The CLI is exercised through its public command and the browser suite.
        if [[ "$project" == */QuartzSupervisor.Tool.csproj ]]; then continue; fi
        (cd "$target" && dotnet pack "$project" -c Release -o "$target/feed" -v minimal)
    done
    for project in "$target"/feed/*."$baseline".nupkg; do
        id=$(basename "$project" ".$baseline.nupkg")
        echo "Checking $id $baseline -> $version"
        "$work/bin/apicompat" package "$root/artifacts/packages/$id.$version.nupkg" \
          --baseline-package "$project" --enable-rule-cannot-change-parameter-name
    done
}

check_baseline c27319f155f6c8a06e94dea8147028f705f7ce17 0.2.0
check_baseline 8756d7b7467c29cfc5f21364f9ccedf2fc64edce 0.8.0
check_baseline 797c65c34c349a0257e8d1cd6b1fd789f74a22ec 1.0.0-rc.1
