#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)] [string] $Path,
    [Parameter(Mandatory)] [string] $Expected
)
$ErrorActionPreference = 'Stop'

# NuGet's lock-file hash excludes the signing envelope of a signed nupkg.
# Use the same package reader as the SDK's locked restore for both package formats.
$version = & dotnet --version
if ($LASTEXITCODE -ne 0) { throw 'Could not resolve the pinned .NET SDK' }
$sdks = & dotnet --list-sdks
if ($LASTEXITCODE -ne 0) { throw 'Could not enumerate the installed SDKs' }
$sdk = @($sdks | Where-Object { $_.StartsWith("$version [", [StringComparison]::Ordinal) })
if ($sdk.Count -ne 1 -or $sdk[0] -notmatch '\[(.+)\]$') { throw "Could not locate SDK $version" }
$dir = Join-Path $Matches[1] $version
foreach ($name in 'NuGet.Common','NuGet.Configuration','NuGet.Frameworks','NuGet.Versioning','NuGet.Packaging') {
    $null = [Reflection.Assembly]::LoadFrom((Join-Path $dir "$name.dll"))
}
$reader = [NuGet.Packaging.PackageArchiveReader]::new((Get-Item -LiteralPath $Path).FullName)
try {
    $actual = $reader.GetContentHash([Threading.CancellationToken]::None, $null)
    if ($actual -cne $Expected) { throw "NuGet content hash mismatch for $([IO.Path]::GetFileName($Path))" }
} finally { $reader.Dispose() }
