param(
    [Parameter(Mandatory = $true)]
    [string] $PackageDirectory
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $true
$packages = (Resolve-Path -LiteralPath $PackageDirectory).Path
$project = Join-Path $PSScriptRoot '../tests/EventStoreCore.Compatibility/EventStoreCore.Compatibility.csproj'
$package = Get-ChildItem -LiteralPath $packages -Filter 'EventStoreCore.*.nupkg' |
    Where-Object { $_.BaseName -match '^EventStoreCore\.\d' }
if (@($package).Count -ne 1) { throw 'Expected one EventStoreCore package.' }
$version = $package.BaseName.Substring('EventStoreCore.'.Length)
$temp = [System.IO.Directory]::CreateTempSubdirectory('eventstore-compat-')
try {
    $legacy = Join-Path $temp.FullName 'legacy'
    $current = Join-Path $temp.FullName 'current'
    $client = 'EventStoreCore.Compatibility.dll'

    # Compile an external consumer without friend assembly access or project references.
    dotnet build $project -c Release --no-incremental -o $legacy -p:StoreVersion=1.0.1
    dotnet (Join-Path $legacy $client)

    # Source compatibility. Use the actual packed artifacts, including their transitive dependencies.
    dotnet build $project -c Release --no-incremental -o $current "-p:StoreVersion=$version" `
        "-p:RestoreAdditionalProjectSources=$packages" "-p:RestorePackagesPath=$($temp.FullName)/packages"
    dotnet (Join-Path $current $client)

    # Binary compatibility. Keep the candidate's dependency graph and swap only the caller.
    Copy-Item (Join-Path $legacy $client) -Destination (Join-Path $current $client) -Force
    dotnet (Join-Path $current $client)
}
finally {
    $temp.Delete($true)
}
