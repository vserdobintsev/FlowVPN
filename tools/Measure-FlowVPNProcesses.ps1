#Requires -Version 7.4
[CmdletBinding()]
param(
    [Parameter(Mandatory)][int]$GuiProcessId,
    [int]$BrokerProcessId,
    [int]$CoreProcessId,
    [int]$ModuleProcessId,
    [ValidateRange(1,3600)][int]$Seconds = 135
)
$ErrorActionPreference = 'Stop'
$roles = [ordered]@{ GUI = $GuiProcessId; Broker = $BrokerProcessId; 'sing-box' = $CoreProcessId; Outline = $ModuleProcessId }
$samples = @()
try {
    foreach ($role in $roles.Keys) {
        if (!$roles[$role]) { continue }
        if ($roles[$role] -in $samples.Id) { throw 'Каждому процессу нужна отдельная роль.' }
        $process = [Diagnostics.Process]::GetProcessById($roles[$role])
        $samples += [pscustomobject]@{
            Role = $role; Id = $process.Id; Process = $process; StartUtc = $process.StartTime.ToUniversalTime()
            Cpu = $process.TotalProcessorTime; Private = $process.PrivateMemorySize64; Resident = $process.WorkingSet64
        }
    }
    $elapsed = [Diagnostics.Stopwatch]::StartNew()
    Start-Sleep -Seconds $Seconds
    foreach ($sample in $samples) {
        $process = $sample.Process
        $process.Refresh()
        if ($process.HasExited) { throw "Во время замера завершился процесс $($sample.Role) (PID $($sample.Id))." }
        # Read the original process object throughout. A reused PID must not enter the comparison.
        if ($process.StartTime.ToUniversalTime() -ne $sample.StartUtc) { throw 'Процесс был перезапущен во время измерения.' }
        $cpu = $process.TotalProcessorTime - $sample.Cpu
        [pscustomobject]@{
            Role = $sample.Role; ProcessId = $sample.Id; Seconds = [Math]::Round($elapsed.Elapsed.TotalSeconds, 2)
            CpuMilliseconds = $cpu.TotalMilliseconds
            PrivateBytesBefore = $sample.Private; PrivateBytesAfter = $process.PrivateMemorySize64
            WorkingSetBefore = $sample.Resident; WorkingSetAfter = $process.WorkingSet64
        }
    }
} finally {
    foreach ($sample in $samples) { $sample.Process.Dispose() }
}
