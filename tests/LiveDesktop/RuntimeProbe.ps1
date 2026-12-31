$ErrorActionPreference = 'Stop'
if (Get-Process TaskbarHost,TaskbarGuard -ErrorAction SilentlyContinue) { throw 'Stop TaskbarHost first.' }
$dir = "$env:USERPROFILE\AppData\LocalLow\WindowsTweakingFramework"
$catalog = "$dir\settings-core.plugins.json"
$config = "$dir\settings-plugin-config.json"
if ((Test-Path $config) -or (Test-Path $catalog)) { throw 'Use an isolated test profile with no runtime config or catalog.' }
$exe = (Resolve-Path "$PSScriptRoot/../../TaskbarHost/bin/Release/net10.0/publish/TaskbarHost.exe").Path
$dll = (Resolve-Path "$PSScriptRoot/../RuntimeProbe/bin/Release/net10.0/RuntimeProbe.dll").Path
function Launch([string]$line) {
    $p = [Diagnostics.Process]::Start($exe, $line)
    if (!$p.WaitForExit(35000) -or $p.ExitCode) { throw "Launcher failed: $line" }
}
function Check([int]$expected) {
    $limit = [datetime]::UtcNow.AddSeconds(12)
    do {
        if (Test-Path $config) {
            $entry = (Get-Content $config -Raw | ConvertFrom-Json).'test.runtime-probe'
            if ($entry.error) { throw $entry.error }
            if ($entry.'../probe\count' -eq $expected) { return }
        }
        Start-Sleep -Milliseconds 100
    } while ([datetime]::UtcNow -lt $limit)
    throw "Expected persisted value $expected"
}
$previous = $env:WTF_VERIFY_RUNTIME
try {
    $env:WTF_VERIFY_RUNTIME = '1'
    Launch ('debug "' + $dll + '"')
    Check 1
    $runtime = Get-CimInstance Win32_Process -Filter "Name='TaskbarHost.exe'" | Where-Object CommandLine -Match '\-\-runtime '
    if (@($runtime).Count -ne 1) { throw 'Expected a single runtime.' }
    Stop-Process -Id $runtime.ProcessId -Force
    $limit = [datetime]::UtcNow.AddSeconds(12)
    do {
        Start-Sleep -Milliseconds 100
        $replacement = Get-CimInstance Win32_Process -Filter "Name='TaskbarHost.exe'" |
            Where-Object { $_.CommandLine -match '\-\-runtime ' -and $_.ProcessId -ne $runtime.ProcessId }
    } while (!$replacement -and [datetime]::UtcNow -lt $limit)
    if (@($replacement).Count -ne 1) { throw 'Supervisor did not restart the runtime.' }
    # Debug paths are deliberately not restored. Reattach to the new runtime.
    Launch ('debug "' + $dll + '"')
    Check 2
    'Guard startup, runtime restart, debug reattachment and config persistence passed.'
} finally {
    $env:WTF_VERIFY_RUNTIME = $previous
    if (Get-Process TaskbarHost -ErrorAction SilentlyContinue) { Launch 'stop' }
    Get-Process TaskbarHost -ErrorAction SilentlyContinue | Wait-Process -Timeout 10
    foreach ($file in $catalog,$config) {
        if (Test-Path $file) { Remove-Item -LiteralPath $file }
    }
}
