#requires -Version 7.4

<#
.SYNOPSIS
Собирает и открывает локальную лабораторию ИИ-агента FlowVPN для Windows x64.
.PARAMETER Verify
Запускает автоматические проверки окна и сценариев, ждёт завершения и проверяет JSON-отчёт.
.PARAMETER VerifyRestore
Открывает архив из успешного запуска -Verify в новом процессе и сравнивает вкладки, историю и черновик.
Укажите каталог первого запуска через -DataRoot.
.PARAMETER VerifyOverview
Расширяет и сужает тестовое окно и сохраняет размеры и снимки перехода между кнопкой чата и мини-блоком.
.PARAMETER NoBuild
Открывает уже собранную конфигурацию AgentDev. Установка SDK для этого запуска не требуется.
.PARAMETER DotnetPath
Путь к dotnet.exe для сборки. По умолчанию используется dotnet из PATH.
.PARAMETER DataRoot
Папка лаборатории. Можно указать новый путь, пустую папку или папку предыдущего запуска лаборатории.
.EXAMPLE
./tools/Start-AgentLab.ps1 -Verify -DataRoot './work/agent-lab/my test'
./tools/Start-AgentLab.ps1 -VerifyRestore -NoBuild -DataRoot './work/agent-lab/my test'
#>
[CmdletBinding(SupportsShouldProcess)]
param(
    [switch]$Verify,
    [switch]$VerifyRestore,
    [switch]$VerifyOverview,
    [switch]$NoBuild,
    [string]$DotnetPath,
    [string]$DataRoot
)
$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest

if (!$IsWindows) { throw 'Для лаборатории нужен рабочий стол Windows x64.' }
if ($VerifyOverview -and ($Verify -or $VerifyRestore)) {
    throw 'Запускайте проверку ширины отдельно с параметром -VerifyOverview.'
}
if ($VerifyRestore -and ($Verify -or !$DataRoot)) {
    throw 'Для проверки перезапуска используйте -VerifyRestore -DataRoot с каталогом завершённого запуска -Verify.'
}
$unattended = $Verify -or $VerifyRestore -or $VerifyOverview

$repo = Split-Path -Parent $PSScriptRoot
$project = Join-Path $repo 'src/FlowVPN.WinUI/FlowVPN.WinUI.csproj'
[xml]$definition = Get-Content -LiteralPath $project -Raw
$framework = $definition.SelectSingleNode('/Project/PropertyGroup/TargetFramework').InnerText
$rid = $definition.SelectSingleNode('/Project/PropertyGroup/RuntimeIdentifier').InnerText
$bin = Join-Path (Split-Path -Parent $project) "bin/AgentDev/$framework/$rid"
$exe = Join-Path $bin 'FlowVPN.exe'

if ($DataRoot) {
    $pathProvider = $null
    $pathDrive = $null
    $labDirectory = $ExecutionContext.SessionState.Path.GetUnresolvedProviderPathFromPSPath($DataRoot, [ref]$pathProvider, [ref]$pathDrive)
    if ($pathProvider.Name -ne 'FileSystem') { throw 'DataRoot должен указывать на папку файловой системы Windows.' }
} else {
    $session = if ($unattended) { 'verify-' + [guid]::NewGuid().ToString('N') } else { 'interactive' }
    $labDirectory = Join-Path $repo "work/agent-lab/$session"
}
if (Test-Path -LiteralPath $labDirectory) {
    $dir = Get-Item -LiteralPath $labDirectory -Force
    if (!$dir.PSIsContainer -or ($dir.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw "Укажите обычную папку для данных лаборатории: $labDirectory"
    }
    $marker = Join-Path $labDirectory '.flowvpn-agent-lab'
    if ([IO.Directory]::EnumerateFileSystemEntries($labDirectory) | Select-Object -First 1) {
        if ($VerifyOverview) { throw "Для сравнимых снимков обзора нужен новый или пустой каталог: $labDirectory" }
        if (![IO.File]::Exists($marker) -or [IO.File]::ReadAllText($marker) -cne 'FlowVPN AgentDev test data v1') {
            throw "В папке уже есть данные. Укажите пустую папку или каталог ранее созданной лаборатории: $labDirectory"
        }
    }
}

if ($VerifyRestore -and (!(Test-Path -LiteralPath (Join-Path $labDirectory 'data/agent-dev-checks.json') -PathType Leaf) -or
    !(Test-Path -LiteralPath (Join-Path $labDirectory 'data/agent-restore-expected.json') -PathType Leaf))) {
    throw 'В каталоге отсутствует результат первого прогона. Выполните -Verify с тем же -DataRoot.'
}
$operation = if ($unattended) { 'Проверить AgentDev' } else { 'Открыть AgentDev' }
if (!$PSCmdlet.ShouldProcess("$exe | $labDirectory", $operation)) { return }
if (![Environment]::UserInteractive -or [Diagnostics.Process]::GetCurrentProcess().SessionId -eq 0) {
    throw 'Для проверки окна нужен интерактивный сеанс Windows. Служба в Session 0 не подходит.'
}
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
try {
    if ([Security.Principal.WindowsPrincipal]::new($identity).IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
        throw 'Запустите лабораторию в обычном пользовательском сеансе Windows без повышения прав.'
    }
} finally { $identity.Dispose() }
if (!('FlowVPN.TestInputDesktop' -as [type])) {
    Add-Type -Namespace FlowVPN -Name TestInputDesktop -MemberDefinition @'
[System.Runtime.InteropServices.DllImport("user32.dll", SetLastError = true)]
public static extern System.IntPtr OpenInputDesktop(uint flags, bool inherit, uint access);
[System.Runtime.InteropServices.DllImport("user32.dll")]
public static extern bool CloseDesktop(System.IntPtr desktop);
'@
}
$desktop = [FlowVPN.TestInputDesktop]::OpenInputDesktop(0, $false, 1) # DESKTOP_READOBJECTS
if ($desktop -eq [IntPtr]::Zero) { throw 'Входной рабочий стол недоступен. Разблокируйте тестовый сеанс Windows.' }
$null = [FlowVPN.TestInputDesktop]::CloseDesktop($desktop)
if (!$NoBuild) {
    $dotnet = if ($DotnetPath) { (Get-Item -LiteralPath $DotnetPath -ErrorAction Stop).FullName } else {
        (Get-Command dotnet -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
    }
    if (!(Test-Path -LiteralPath $dotnet -PathType Leaf)) { throw "Не найден dotnet.exe: $dotnet" }
    if (!(Test-Path -LiteralPath (Join-Path $repo 'outputs/FlowVPN/core/sing-box.exe') -PathType Leaf)) {
        throw 'Подготовьте закреплённый движок командой ./src/FlowVPN.WinUI/Distribution/Get-PinnedCore.ps1 -Destination ./outputs/FlowVPN/core из корня репозитория.'
    }
    Push-Location -LiteralPath $repo
    try {
        & $dotnet build $project -c AgentDev --nologo -p:RestoreLockedMode=true --configfile (Join-Path (Split-Path -Parent $project) 'NuGet.Config')
        if ($LASTEXITCODE -ne 0) { throw "Сборка AgentDev завершилась с кодом $LASTEXITCODE." }
    } finally { Pop-Location }
}
if (!(Test-Path -LiteralPath $exe -PathType Leaf)) { throw "Не найден $exe. Сначала выполните скрипт без -NoBuild." }

# A stale Release binary might ignore lab switches. Inspect metadata before starting any executable.
$null = & (Join-Path $PSScriptRoot 'Test-AgentBuildBoundary.ps1') -AssemblyDirectory $bin -ExpectDevelopment
$reportName = if ($VerifyRestore) { 'agent-restore-checks.json' } elseif ($VerifyOverview) { 'agent-overview-sweep.json' } else { 'agent-dev-checks.json' }
$reportFile = Join-Path $labDirectory "data/$reportName"
$oldReportTime = [IO.File]::GetLastWriteTimeUtc($reportFile)
$start = [Diagnostics.ProcessStartInfo]::new($exe)
$start.WorkingDirectory = $bin
$start.UseShellExecute = $false
$start.ArgumentList.Add('--agent-lab')
$start.ArgumentList.Add('--root')
$start.ArgumentList.Add($labDirectory)
if ($Verify) { $start.ArgumentList.Add('--verify-agent') }
if ($VerifyRestore) { $start.ArgumentList.Add('--verify-chat-restore') }
if ($VerifyOverview) { $start.ArgumentList.Add('--verify-overview-sweep') }
foreach ($key in 'OPENAI_API_KEY', 'OPENAI_BASE_URL', 'OPENAI_ORG_ID', 'OPENAI_PROJECT_ID') {
    $null = $start.Environment.Remove($key)
}

Write-Host "Данные лаборатории: $labDirectory"
$process = [Diagnostics.Process]::Start($start)
try {
    if (!$unattended) {
        [pscustomobject]@{ ProcessId = $process.Id; DataRoot = $labDirectory; Executable = $exe }
        return
    }

    $diagnostics = Join-Path $labDirectory 'data'
    if (!$process.WaitForExit(300000)) {
        throw "Проверка не завершилась за пять минут. Файлы диагностики находятся в $diagnostics."
    }
    if ($process.ExitCode -ne 0) {
        $errors = @('release-ui-error.txt', 'ui-error.txt', 'winui-window-error.txt', 'winui-initialize-error.txt', 'startup-error-winui.txt', 'winui-startup-trace.txt') |
            ForEach-Object { Join-Path $diagnostics $_ } | Where-Object { Test-Path -LiteralPath $_ -PathType Leaf }
        $paths = if ($errors) { $errors -join [Environment]::NewLine } else { $diagnostics }
        throw "Лаборатория завершилась с кодом $($process.ExitCode). Проверьте файлы диагностики в $paths"
    }
    if (![IO.File]::Exists($reportFile) -or [IO.File]::GetLastWriteTimeUtc($reportFile) -eq $oldReportTime) {
        throw "Нет нового отчёта $reportFile. Проверьте, свободен ли каталог лаборатории, и откройте журналы в $diagnostics."
    }
    $report = Get-Content -LiteralPath $reportFile -Raw | ConvertFrom-Json
    if ($VerifyOverview -and @($report.issues).Count -gt 0) {
        throw ("Проверка размеров окна выявила расхождения. " + ($report.issues -join '. ') + ". Отчёт: $reportFile")
    }
    if ($report.tunnelStarted -isnot [bool] -or $report.tunnelStarted -or $report.passed -le 0 -or $report.passed -ne @($report.tests).Count) {
        throw "Некорректный результат проверки: $reportFile"
    }
    [pscustomobject]@{
        Passed = $report.passed; TunnelStarted = $report.tunnelStarted; Report = $reportFile
        Screenshots = Join-Path $labDirectory 'design-preview'
    }
} finally {
    if ($unattended -and !$process.HasExited) { $process.Kill(); $process.WaitForExit() }
    $process.Dispose()
}
