[CmdletBinding()]
param(
    [string]$PackageDirectory = "artifacts/packages"
)

$ErrorActionPreference = "Stop"

if (-not (Test-Path -LiteralPath $PackageDirectory)) {
    throw "Package directory was not found: $PackageDirectory"
}

$packages = Get-ChildItem -LiteralPath $PackageDirectory -Filter "*.nupkg" -File
if ($packages.Count -eq 0) {
    throw "No NuGet packages were found in: $PackageDirectory"
}

Add-Type -AssemblyName System.IO.Compression.FileSystem

$expected = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
foreach ($id in "ComposeSharp.Api", "ComposeSharp.Loader", "ComposeSharp.Engine", "ComposeSharp.DependencyInjection") {
    [void]$expected.Add($id)
}

foreach ($package in $packages) {
    $archive = [System.IO.Compression.ZipFile]::OpenRead($package.FullName)
    try {
        $readme = $archive.Entries | Where-Object { $_.FullName -eq "README.md" } | Select-Object -First 1
        if ($null -eq $readme -or $readme.Length -eq 0) {
            throw "Package '$($package.Name)' does not contain a non-empty README.md."
        }

        $spec = @($archive.Entries | Where-Object { $_.FullName -match '^[^/]+\.nuspec$' })
        if ($spec.Count -ne 1) {
            throw "Expected a single package manifest in '$($package.Name)'."
        }
        $manifest = [System.Xml.XmlDocument]::new()
        $manifest.XmlResolver = $null
        $stream = $spec[0].Open()
        try {
            $manifest.Load($stream)
        }
        finally {
            $stream.Dispose()
        }

        $id = $manifest.package.metadata.id
        if (-not $expected.Remove($id)) {
            throw "Unexpected or duplicate package ID in '$($package.Name)'."
        }
        $groups = @($manifest.package.metadata.dependencies.group)
        if ($groups.Count -ne 1 -or $groups[0].targetFramework -cne "net10.0") {
            throw "Expected only a net10.0 dependency group in '$($package.Name)'."
        }

        $assembly = $archive.GetEntry("lib/net10.0/$id.dll")
        $otherAssets = $archive.Entries | Where-Object {
            $_.FullName -match '^(?:lib|ref|runtimes/[^/]+/lib)/(?!net10\.0/)'
        }
        if ($null -eq $assembly -or $assembly.Length -eq 0 -or $otherAssets) {
            throw "Expected only net10.0 library assets in '$($package.Name)'."
        }
    }
    finally {
        $archive.Dispose()
    }
}

if ($expected.Count -gt 0) {
    throw "Missing package(s): $($expected -join ', ')."
}
Write-Host "Validated net10.0 assets and README.md in $($packages.Count) NuGet package(s)."
