# Maintainer Release Guide

ComposeSharp publishes NuGet packages from GitHub Actions through NuGet Trusted Publishing. Use trusted publishing rather than storing a long-lived NuGet API key in repository secrets.

## One-time NuGet.org setup

Create the following package IDs on NuGet.org under the intended owner account before the first publish:

- `ComposeSharp.Api`
- `ComposeSharp.Loader`
- `ComposeSharp.Engine`
- `ComposeSharp.DependencyInjection`

For each package, create a trusted-publishing policy with these settings:

- Repository owner: `GaTTGeng`
- Repository: `ComposeSharp`
- Workflow file: `release-nuget.yml`
- Environment: leave empty unless the workflow is later changed to use a GitHub environment.

The release workflow uses `NuGet/login@v1`, so it must retain the `id-token: write` permission. If the NuGet.org account name differs from the GitHub repository owner, add the repository variable `NUGET_USER` with the NuGet.org account name.

## GitHub setup

- Set the default branch to `master` or update the release workflow branch validation to your chosen default branch.
- Protect the default branch and require the `CI / Build, test, and pack` check before merging.
- Do not add a `NUGET_API_KEY` secret for normal releases.

## Release a version

Starting with 4.0.0, this branch targets .NET 10 only. Applications that cannot retarget must remain on a compatible 3.x version. Use the .NET 10 SDK to build, test and pack, then run `./scripts/VerifyPackageReadme.ps1` on the release output. All four packages must contain a README, a `net10.0` library and only the `net10.0` dependency group. The validator logs the actual SDK and runtime, restores an independent net10.0 consumer from the candidate artifacts with warnings treated as errors, and exercises DI registration and Compose loading.

The repository's [global.json](../global.json) selects SDK `10.0.405` or a later stable SDK in the 10.0 series, including newer feature bands. Build and release workflows already install the current .NET 10 SDK. Run `dotnet --version` from the repository root to confirm the selection. This is the build SDK policy, not an extra runtime requirement for package consumers.

Before tagging, review the [field support matrix](compose-field-matrix.md) against the release code and tests. Update affected statuses, limitations, test links, open issues, and daemon environment evidence; do not count an integration run that returned early without Docker as evidence. Check that the English and Chinese READMEs and the changelog match the release.

Push a plain SemVer tag without a `v` prefix. The tag must point to a commit reachable from `master`.

```powershell
git tag 2.0.0
git push origin 2.0.0
```

The workflow restores, builds, tests, packs, validates package frameworks and READMEs, uploads package artifacts, and then publishes `.nupkg` and `.snupkg` files to NuGet.org. A failed publish can be re-run after correcting the trusted-publishing policy; duplicate package versions are skipped.

For a prerelease or an intentional manual publish, run **Release NuGet** from GitHub Actions, enter a version such as `2.0.1-preview.1`, and enable publishing.
