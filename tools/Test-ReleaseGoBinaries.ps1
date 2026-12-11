#requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$PackagePath,
    [Parameter(Mandatory)][string]$CoreLock,
    [Parameter(Mandatory)][string]$ModuleLock,
    [string]$AdvisoryDirectory,
    [Parameter(Mandatory)][string]$Govulncheck,
    [string]$LocalOutlineBinary
)

$ErrorActionPreference = 'Stop'
$PSNativeCommandUseErrorActionPreference = $false
Set-StrictMode -Version Latest

function Invoke-BinaryAudit([string]$BinaryPath, [Collections.Generic.List[string]]$Failures) {
    & $scanner -db $dbUri -mode binary $BinaryPath
    if ($LASTEXITCODE -ne 0) { $Failures.Add("$(Split-Path $BinaryPath -Leaf) (govulncheck $LASTEXITCODE)") }
}

function Assert-PackagedLock($Reader, $Section, [string]$Name, [string]$Path) {
    $matches = 0
    foreach ($handle in $Reader.ManifestResources) {
        $resource = $Reader.GetManifestResource($handle)
        if ($Reader.GetString($resource.Name) -cne $Name) { continue }
        if (!$resource.Implementation.IsNil) { throw "Expected embedded resource $Name." }
        $blob = $Section.GetReader([int]$resource.Offset, $Section.Length - [int]$resource.Offset)
        $size = $blob.ReadInt32()
        if ($size -lt 1 -or $size -gt 1MB -or $size -gt $blob.RemainingBytes) { throw "Invalid resource size for $Name." }
        $actual = [Text.Encoding]::UTF8.GetString($blob.ReadBytes($size))
        $expected = [IO.File]::ReadAllText((Get-Item -LiteralPath $Path).FullName)
        if ($actual.ReplaceLineEndings() -cne $expected.ReplaceLineEndings()) { throw "Packaged $Name differs from the release pin." }
        $matches++
    }
    if ($matches -ne 1) { throw "Expected one embedded $Name." }
}

$dbUri = 'https://vuln.go.dev'
if ($AdvisoryDirectory) {
    $db = (Get-Item -LiteralPath $AdvisoryDirectory).FullName
    if (!(Get-ChildItem -LiteralPath $db -File -Filter 'GO-*.json' | Select-Object -First 1)) { throw 'Empty Go advisory database.' }
    $dbUri = ([uri]$db).AbsoluteUri
}
$scanner = (Get-Item -LiteralPath $Govulncheck).FullName
$core = Get-Content -LiteralPath $CoreLock -Raw | ConvertFrom-Json
$catalog = Get-Content -LiteralPath $ModuleLock -Raw | ConvertFrom-Json
$modules = @($catalog.Modules | Where-Object Id -CEQ 'outline-transport')
if ($modules.Count -ne 1) { throw 'Expected one pinned Outline Transport module.' }
$outline = $modules[0]
if ($outline.Version -cnotmatch '\A[0-9]+\.[0-9]+\.[0-9]+\z') { throw 'Invalid Outline version.' }
$url = "https://github.com/vserdobintsev/FlowVPN/releases/download/outline-transport-v$($outline.Version)/flowvpn-outline-transport.exe"
if ($outline.DownloadUrl -cne $url) { throw 'Unexpected Outline distribution URL.' }

$temp = [IO.Directory]::CreateTempSubdirectory('FlowVPN-GoAudit-')
try {
    $engine = Join-Path $temp.FullName 'sing-box.exe'
    $zip = [IO.Compression.ZipFile]::OpenRead((Get-Item -LiteralPath $PackagePath).FullName)
    try {
        $entry = $zip.GetEntry('core/sing-box.exe')
        if (!$entry) { throw 'Missing core/sing-box.exe in MSIX.' }
        [IO.Compression.ZipFileExtensions]::ExtractToFile($entry, $engine)
        $app = $zip.GetEntry('FlowVPN.dll')
        if (!$app -or $app.Length -gt 64MB) { throw 'Missing or oversized FlowVPN.dll.' }
        $assemblyPath = Join-Path $temp.FullName 'FlowVPN.dll'
        [IO.Compression.ZipFileExtensions]::ExtractToFile($app, $assemblyPath)
        $stream = [IO.File]::OpenRead($assemblyPath)
        try {
            $pe = [Reflection.PortableExecutable.PEReader]::new($stream)
            try {
                $reader = [Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
                $section = $pe.GetSectionData($pe.PEHeaders.CorHeader.ResourcesDirectory.RelativeVirtualAddress)
                Assert-PackagedLock $reader $section 'FlowVPN.engine.lock.json' $CoreLock
                Assert-PackagedLock $reader $section 'FlowVPN.modules.lock.json' $ModuleLock
            } finally { $pe.Dispose() }
        } finally { $stream.Dispose() }
    } finally { $zip.Dispose() }
    if ((Get-FileHash -LiteralPath $engine).Hash -ine $core.Files.'sing-box.exe') { throw 'MSIX engine digest differs from the release pin.' }
    $failures = [Collections.Generic.List[string]]::new()
    Invoke-BinaryAudit $engine $failures

    if ($LocalOutlineBinary) {
        $adapter = (Get-Item -LiteralPath $LocalOutlineBinary).FullName
    } else {
        $adapter = Join-Path $temp.FullName 'flowvpn-outline-transport.exe'
        Invoke-WebRequest -Uri $url -OutFile $adapter -TimeoutSec 120
    }
    if ((Get-Item -LiteralPath $adapter).Length -ne $outline.SizeBytes -or
        (Get-FileHash -LiteralPath $adapter).Hash -ine $outline.Sha256) { throw 'Outline module differs from the release pin.' }
    Invoke-BinaryAudit $adapter $failures
    if ($failures.Count) { throw ("Go binary audit failed: " + ($failures -join ', ')) }
} finally {
    $temp.Delete($true)
}
