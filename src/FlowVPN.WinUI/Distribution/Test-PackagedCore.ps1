# Verify the engine in an open MSIX against the release's compatibility lock.
param(
    [Parameter(Mandatory)][IO.Compression.ZipArchive]$Archive,
    [Parameter(Mandatory)][string]$CoreLock
)
$ErrorActionPreference = 'Stop'
$lock = Get-Content -LiteralPath $CoreLock -Raw | ConvertFrom-Json -AsHashtable
if ($lock.Architecture -cne 'x64' -or [string]::IsNullOrWhiteSpace($lock.Version) -or
    $lock.Files -isnot [Collections.IDictionary] -or !$lock.Files.Contains('sing-box.exe')) {
    throw 'Invalid x64 engine compatibility lock.'
}

$expected = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
foreach ($pin in $lock.Files.GetEnumerator()) {
    if ($pin.Key -cnotmatch '\A[A-Za-z0-9][A-Za-z0-9._-]*\z' -or $pin.Value -notmatch '\A[0-9a-fA-F]{64}\z') {
        throw 'Invalid engine filename or SHA-256 in compatibility lock.'
    }
    $name = 'core/' + $pin.Key
    [void]$expected.Add($name)
    $entry = $Archive.GetEntry($name)
    if (!$entry) { throw "Bundled engine file is missing: $name" }
    $stream = $entry.Open()
    try { $actual = [Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($stream)) }
    finally { $stream.Dispose() }
    if ($actual -ine $pin.Value) { throw "Bundled engine lock mismatch: $name" }
}
# The archive's accompanying license is shipped alongside the pinned runtime files.
[void]$expected.Add('core/LICENSE')
foreach ($entry in $Archive.Entries) {
    $name = $entry.FullName.Replace('\', '/')
    if ($name.StartsWith('core/', [StringComparison]::OrdinalIgnoreCase) -and
        $name -cne 'core/' -and !$expected.Contains($name)) { throw "Unexpected bundled engine file: $name" }
}
$lock
