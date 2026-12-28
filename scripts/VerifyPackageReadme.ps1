[CmdletBinding()]
param(
    [string]$PackageDirectory = "artifacts/packages",
    [string]$DotNet = "dotnet"
)

$ErrorActionPreference = "Stop"

if (-not (Test-Path -LiteralPath $PackageDirectory)) {
    throw "Package directory was not found: $PackageDirectory"
}

$PackageDirectory = (Resolve-Path -LiteralPath $PackageDirectory).Path
$packages = Get-ChildItem -LiteralPath $PackageDirectory -Filter "*.nupkg" -File
if ($packages.Count -eq 0) {
    throw "No NuGet packages were found in: $PackageDirectory"
}

Add-Type -AssemblyName System.IO.Compression.FileSystem

$expected = [System.Collections.Generic.HashSet[string]]::new([System.StringComparer]::Ordinal)
foreach ($id in "ComposeSharp.Api", "ComposeSharp.Loader", "ComposeSharp.Engine", "ComposeSharp.DependencyInjection") {
    [void]$expected.Add($id)
}

$packageVersion = $null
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
        $version = [string]$manifest.package.metadata.version
        if ([string]::IsNullOrWhiteSpace($version)) {
            throw "Missing package version in '$($package.Name)'."
        }
        if ($null -eq $packageVersion) {
            $packageVersion = $version
        }
        elseif ($packageVersion -cne $version) {
            throw "Mixed package versions: '$($package.Name)' is $version; expected $packageVersion."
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

# Exercise real artifacts, not project references. Source mapping prevents an existing
# version on NuGet.org from silently standing in for a missing ComposeSharp artifact.
$consumerDirectory = [System.IO.Directory]::CreateTempSubdirectory("compose-consumer-").FullName
try {
    # The consumer lives outside the checkout; give it the same SDK selection.
    $sdkPolicy = Join-Path (Split-Path -Parent $PSScriptRoot) "global.json"
    Copy-Item -LiteralPath $sdkPolicy -Destination (Join-Path $consumerDirectory "global.json")

    $consumerProject = Join-Path $consumerDirectory "Consumer.csproj"
    $nugetConfig = Join-Path $consumerDirectory "NuGet.config"
    $consumerCache = Join-Path $consumerDirectory "packages"
    $escapedFeed = [System.Security.SecurityElement]::Escape($PackageDirectory)
    $escapedVersion = [System.Security.SecurityElement]::Escape($packageVersion)

    @"
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <packageSources>
    <clear />
    <add key="candidate" value="$escapedFeed" />
    <add key="nuget.org" value="https://api.nuget.org/v3/index.json" />
  </packageSources>
  <packageSourceMapping>
    <clear />
    <packageSource key="candidate">
      <package pattern="ComposeSharp.*" />
    </packageSource>
    <packageSource key="nuget.org">
      <package pattern="Microsoft.*" />
      <package pattern="Docker.*" />
      <package pattern="YamlDotNet" />
      <package pattern="Newtonsoft.Json" />
      <package pattern="System.*" />
      <package pattern="runtime.*" />
    </packageSource>
  </packageSourceMapping>
</configuration>
"@ | Set-Content -LiteralPath $nugetConfig -Encoding utf8

    @"
<Project Sdk="Microsoft.NET.Sdk">
  <PropertyGroup>
    <OutputType>Exe</OutputType>
    <TargetFramework>net10.0</TargetFramework>
    <ImplicitUsings>enable</ImplicitUsings>
    <Nullable>enable</Nullable>
    <TreatWarningsAsErrors>true</TreatWarningsAsErrors>
  </PropertyGroup>
  <ItemGroup>
    <PackageReference Include="ComposeSharp.DependencyInjection" Version="[$escapedVersion]" />
  </ItemGroup>
</Project>
"@ | Set-Content -LiteralPath $consumerProject -Encoding utf8

    @'
using ComposeSharp.Api;
using ComposeSharp.DependencyInjection;
using Microsoft.Extensions.DependencyInjection;
using System.Runtime.InteropServices;

if (Environment.Version.Major != 10)
    throw new InvalidOperationException($"Expected a .NET 10 consumer runtime, found {RuntimeInformation.FrameworkDescription}.");
Console.WriteLine($"Consumer runtime: {RuntimeInformation.FrameworkDescription}");

var services = new ServiceCollection();
services.AddComposeSharp();
var descriptor = services.Single(item => item.ServiceType == typeof(IComposeService));
if (descriptor.Lifetime != ServiceLifetime.Singleton ||
    descriptor.ImplementationFactory?.Invoke(null!) is not IComposeService compose)
    throw new InvalidOperationException("ComposeSharp did not register the expected singleton factory.");

File.WriteAllText("compose.yaml", "services: {app: {image: example/app}}");
var result = compose.LoadProject(new ComposeProjectContext
{
    ProjectName = "package-smoke",
    WorkingDirectory = Directory.GetCurrentDirectory(),
    ComposeFileName = "compose.yaml"
});
if (result.Services.Count != 1 || result.Services[0] != "app")
    throw new InvalidOperationException("The restored consumer did not load the requested Compose service.");
'@ | Set-Content -LiteralPath (Join-Path $consumerDirectory "Program.cs") -Encoding utf8

    Push-Location -LiteralPath $consumerDirectory
    try {
        $sdkVersion = & $DotNet --version
        if ($LASTEXITCODE -ne 0 -or $sdkVersion -cnotmatch '^10\.0\.\d+$') {
            throw "Expected a stable .NET 10 SDK for ComposeSharp package validation; selected '$sdkVersion'."
        }
        Write-Host "Consumer SDK: $sdkVersion"
        & $DotNet --info
        if ($LASTEXITCODE -ne 0) { throw "Could not report the ComposeSharp package validator SDK and runtimes." }
        & $DotNet restore $consumerProject --configfile $nugetConfig --packages $consumerCache --no-http-cache
        if ($LASTEXITCODE -ne 0) { throw "Strict net10.0 restore failed for ComposeSharp.DependencyInjection $packageVersion and its transitive dependencies." }
        & $DotNet build $consumerProject --configuration Release --no-restore
        if ($LASTEXITCODE -ne 0) { throw "Strict net10.0 build failed for ComposeSharp $packageVersion." }
        & $DotNet run --project $consumerProject --configuration Release --no-build --no-restore
        if ($LASTEXITCODE -ne 0) { throw "DI and Compose loading failed for ComposeSharp $packageVersion." }
    }
    finally {
        Pop-Location
    }
}
finally {
    Remove-Item -LiteralPath $consumerDirectory -Recurse -Force -ErrorAction SilentlyContinue
}

Write-Host "Validated ComposeSharp $packageVersion in a standalone net10.0 package consumer."
