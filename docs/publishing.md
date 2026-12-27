# Publish a release

The [Publish NuGet workflow](../.github/workflows/publish.yml) builds and tests the source at the release tag. Only its final job can request an OpenID Connect token. A manual workflow run always stops after a rehearsal on a disposable local feed.

## One-time setup for maintainers

Sign in as the publishing user on [NuGet.org](https://www.nuget.org/) and open **Trusted Publishing** from the account menu. Create a GitHub policy using these values. The workflow file name is case-sensitive in the repository. Enter just the file name on NuGet.org.

| Field | Value |
| --- | --- |
| Package owner | `nathan5580` |
| Repository owner | `nathan5580` |
| Repository | `QuartzSupervisor` |
| Workflow file | `publish.yml` |
| Environment | `nuget` |
| Scope | New packages for the first publication and new versions for updates. Use the `QuartzSupervisor*` package pattern. The workflow additionally verifies the nine exact [package IDs](../scripts/packages.txt). |

On the upstream repository, the GitHub environment variable `NUGET_USER` is set to `nathan5580`. Protect the environment with a required reviewer and allow only tags matching `v*`. Keep the publishing job separate from jobs that check out or execute project code. No reusable NuGet key is needed. The official login action exchanges the job's identity for a temporary key just before upload. See [Microsoft's Trusted Publishing guide](https://learn.microsoft.com/en-us/nuget/nuget-org/trusted-publishing).

## Rehearse

1. Set `VersionPrefix` and the optional `VersionSuffix` in `Directory.Build.props` (remove the suffix for a stable release), update the changelog and test the upgrade instructions. Check the package IDs and dependency order in `scripts/packages.txt`.
2. Run **Publish NuGet** manually on the candidate commit. The tests use the built packages, including the supported ASP.NET Core versions and the older scheduler contracts.
3. Review the NuGet artifact, symbols and SHA-256 manifest. The rehearsal pushes into a new temporary directory and compares each uploaded package byte for byte. It does not exchange an identity or contact a public feed for writes.

## Release

Create a GitHub release for a commit already on main. The tag must be `v` followed by the exact package version, including any prerelease suffix. Use a prerelease tag only with a prerelease package version. Publishing a GitHub release starts the gated workflow. Inspect its tested artifacts before approving the **nuget** environment. The job publishes those same files in dependency order. A retry skips versions already present. Check any duplicate against the original release before retrying.

After indexing, install the package in a clean project from NuGet.org and check the package icon, README, repository commit, symbols and transitive dependencies. Published versions are immutable. If a correction is needed, issue a new version.
