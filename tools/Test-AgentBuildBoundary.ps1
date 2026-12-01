# Read the shipped PE metadata. Neither the application nor its dependencies are loaded into PowerShell.
[CmdletBinding(DefaultParameterSetName = 'Directory')]
param(
    [Parameter(Mandatory, ParameterSetName = 'Directory')][string]$AssemblyDirectory,
    [Parameter(Mandatory, ParameterSetName = 'Package')][string]$PackagePath,
    [Parameter(ParameterSetName = 'Directory')][switch]$ExpectDevelopment
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Reflection.Metadata

$assemblies = @('FlowVPN', 'FlowVPN.Agent')
$developmentTypes = @(
    'FlowVPN.AgentLabBootstrap', 'FlowVPN.AgentLabTransport', 'FlowVPN.AgentLabIsolation',
    'FlowVPN.AgentLabScenario', 'FlowVPN.AgentLabOption', 'FlowVPN.AgentLabFixtures', 'FlowVPN.AgentLabChecks',
    'FlowVPN.AgentProviderChecks', 'FlowVPN.AgentCatalogChecks',
    'FlowVPN.FluentWindow+AgentChatFixture', 'FlowVPN.AgentAccounts+TestStorage'
)
$developmentMembers = @{
    'FlowVPN.AgentAccounts' = @('TestContext')
    'FlowVPN.FluentWindow' = @('agentTestTransport', 'CheckAgentChat', 'CheckAgentSettingsDialogs', 'VerifyAgentDevelopmentBuild', 'VerifyAgentChatRestore', 'VerifyAgentOverviewSweep', 'CheckAgentOverviewMotion', 'CheckAgentChatTransitions', 'CaptureChatTransition')
}
$editorCallback = 'FlowVPN.FluentWindow::EditAgentAccountAsync(onOpened)'
$developmentLiterals = @(
    '--agent-lab', '--verify-agent', '--verify-chat-restore', '--verify-overview-sweep', '--agent-contract-checks', 'agent-restore-expected.json', 'agent-restore-checks.json',
    'agent-overview-sweep.json', 'agent-overview-sweep.csv', 'FLOWVPN_AGENT_SWEEP_SHOTS',
    'agent-chat-transitions.json', 'agent-chat-motion-shots.json', 'FLOWVPN_AGENT_MOTION_SHOTS',
    'primary.flowvpn-agent.invalid', 'reserve.flowvpn-agent.invalid', 'https://flowvpn-agent.invalid/v1',
    'fixture-primary-no-service', 'fixture-reserve-no-service', 'public-test-credential'
)
$literalPattern = [regex]::new((($developmentLiterals | ForEach-Object { [regex]::Escape($_) }) -join '|'),
    [Text.RegularExpressions.RegexOptions]::CultureInvariant)
$required = @($developmentTypes) + @($editorCallback) + @(
    foreach ($literal in $developmentLiterals) { "literal=$literal" }
    foreach ($type in $developmentMembers.Keys) {
        foreach ($member in $developmentMembers[$type]) { "${type}::$member" }
    }
)

function Read-BoundaryMarkers([IO.Stream]$Stream, [string]$AssemblyName) {
    $pe = [System.Reflection.PortableExecutable.PEReader]::new($Stream)
    try {
        if (!$pe.HasMetadata) { throw "$AssemblyName.dll has no CLI metadata" }
        $reader = [System.Reflection.Metadata.PEReaderExtensions]::GetMetadataReader($pe)
        if (!$reader.IsAssembly -or $reader.GetString($reader.GetAssemblyDefinition().Name) -cne $AssemblyName) {
            throw "Unexpected assembly identity in $AssemblyName.dll"
        }
        $found = [Collections.Generic.HashSet[string]]::new([StringComparer]::Ordinal)
        # ldstr values live in #US. Unreferenced const strings can survive in the Constant table.
        # Enumerate decoded strings individually, including markers embedded in a longer literal.
        & {
            $handle = [System.Reflection.Metadata.Ecma335.MetadataTokens]::UserStringHandle(0)
            while ($true) {
                $handle = [System.Reflection.Metadata.Ecma335.MetadataReaderExtensions]::GetNextHandle($reader, $handle)
                if ($handle.IsNil) { break }
                $reader.GetUserString($handle)
            }
            $constants = [System.Reflection.Metadata.Ecma335.MetadataReaderExtensions]::GetTableRowCount($reader, 'Constant')
            for ($row = 1; $row -le $constants; $row++) {
                $constant = $reader.GetConstant([System.Reflection.Metadata.Ecma335.MetadataTokens]::ConstantHandle($row))
                if ($constant.TypeCode -eq 'String') { [Text.Encoding]::Unicode.GetString($reader.GetBlobBytes($constant.Value)) }
            }
        } | ForEach-Object {
            foreach ($match in $literalPattern.Matches($_)) { $null = $found.Add("literal=$($match.Value)") }
        }
        foreach ($handle in $reader.TypeDefinitions) {
            $type = $reader.GetTypeDefinition($handle)
            $shortName = $reader.GetString($type.Name)
            if ($type.IsNested) {
                # These fixtures are direct children of production types. Skip unrelated compiler-generated types.
                if ($shortName -cnotin @('AgentChatFixture', 'TestStorage')) { continue }
                $owner = $reader.GetTypeDefinition($type.GetDeclaringType())
                $name = $reader.GetString($owner.Namespace) + '.' + $reader.GetString($owner.Name) + '+' + $shortName
            } else {
                $name = $reader.GetString($type.Namespace) + '.' + $shortName
            }
            if ($name -cin $developmentTypes) { $null = $found.Add($name) }
            if (!$developmentMembers.ContainsKey($name)) { continue }
            foreach ($fieldHandle in $type.GetFields()) {
                $field = $reader.GetString($reader.GetFieldDefinition($fieldHandle).Name)
                if ($field -cin $developmentMembers[$name]) { $null = $found.Add("${name}::$field") }
            }
            foreach ($methodHandle in $type.GetMethods()) {
                $method = $reader.GetMethodDefinition($methodHandle)
                $methodName = $reader.GetString($method.Name)
                if ($methodName -cin $developmentMembers[$name]) { $null = $found.Add("${name}::$methodName") }
                if ($name -cne 'FlowVPN.FluentWindow' -or $methodName -cne 'EditAgentAccountAsync') { continue }
                foreach ($parameterHandle in $method.GetParameters()) {
                    $parameter = $reader.GetParameter($parameterHandle)
                    if ($reader.GetString($parameter.Name) -ceq 'onOpened') { $null = $found.Add($editorCallback) }
                }
            }
        }
        return ,$found
    } finally { $pe.Dispose() }
}

$zip = $null
try {
    if ($PSCmdlet.ParameterSetName -eq 'Package') {
        Add-Type -AssemblyName System.IO.Compression.FileSystem
        $zip = [IO.Compression.ZipFile]::OpenRead((Resolve-Path -LiteralPath $PackagePath).ProviderPath)
        foreach ($entry in $zip.Entries) {
            $path = $entry.FullName.Replace('\', '/')
            # Restrict the rule to agent laboratory paths, source files, launchers and generated fixture reports.
            if ($path -match '(^|/)Agent/Dev/' -or $path -match '(^|/)(Start-AgentLab\.(ps1|cmd|bat)|AgentLab[^/]*\.cs|Agent(Catalog|Provider|ChatUi|SettingsUi)Checks\.cs|\.flowvpn-agent-lab|agent-(dev-checks|contract-checks|restore-checks|restore-expected)\.json)$') {
                throw "Agent development file present in package: $path"
            }
        }
    } else {
        $directory = (Get-Item -LiteralPath $AssemblyDirectory).FullName
    }
    foreach ($assembly in $assemblies) {
        $file = "$assembly.dll"
        if ($zip) {
            $entries = @($zip.Entries | Where-Object { ($_.FullName.Replace('\', '/') -split '/')[-1] -ieq $file })
            if ($entries.Count -ne 1 -or $entries[0].FullName -cne $file) { throw "Expected exactly one root $file in the package" }
            $entry = $entries[0]
            if ($entry.Length -le 0 -or $entry.Length -gt 64MB) { throw "Unexpected managed assembly size: $file" }
            # Fixed capacity also bounds a corrupt entry that expands beyond its declared length.
            $stream = [IO.MemoryStream]::new([byte[]]::new([int]$entry.Length), $true)
            try {
                $source = $entry.Open()
                try { $source.CopyTo($stream) } finally { $source.Dispose() }
                if ($stream.Position -ne $entry.Length) { throw "Incomplete managed assembly: $file" }
                $stream.Position = 0
                $found = Read-BoundaryMarkers $stream $assembly
            } finally { $stream.Dispose() }
        } else {
            $stream = [IO.File]::OpenRead((Join-Path $directory $file))
            try { $found = Read-BoundaryMarkers $stream $assembly } finally { $stream.Dispose() }
        }
        if ($ExpectDevelopment -and $assembly -ceq 'FlowVPN') {
            $missing = @($required | Where-Object { !$found.Contains($_) })
            if ($missing.Count) { throw "AgentDev markers missing from ${file}: $($missing -join ', ')" }
        } elseif ($found.Count) {
            throw "Agent development code present in ${file}: $(@($found | Sort-Object) -join ', ')"
        }
    }
    [pscustomobject]@{
        AssembliesVerified = @('FlowVPN.dll', 'FlowVPN.Agent.dll')
        ExpectDevelopment = [bool]$ExpectDevelopment
        AgentBuildBoundaryVerified = $true
    }
} finally { if ($zip) { $zip.Dispose() } }
