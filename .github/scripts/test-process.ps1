$ErrorActionPreference = 'Stop'
$name = 'TaskbarTest'
$password = ConvertTo-SecureString ("Aa1!" + [guid]::NewGuid().ToString('N')) -AsPlainText -Force
$credential = [pscredential]::new("$env:COMPUTERNAME\$name", $password)
$work = Join-Path $env:PUBLIC "TaskbarTests-$([guid]::NewGuid())"
$dotnet = (Get-Command dotnet.exe).Source

Start-Service seclogon
New-LocalUser -Name $name -Password $password | Out-Null
try {
    Add-LocalGroupMember -SID 'S-1-5-32-545' -Member $name
    New-Item "$work/results", "$work/temp", "$work/profile/AppData/Local", "$work/profile/AppData/Roaming" -ItemType Directory -Force | Out-Null
    Copy-Item tests/Core.Tests/bin/Release/net10.0 "$work/bin" -Recurse
    icacls $work /grant "${name}:(OI)(CI)M"
    if ($LASTEXITCODE) { throw 'Cannot grant access to the test directory.' }
    # The runner's profile and temporary directories may be inaccessible to the test account.
    # Redirect inside the child so diagnostics survive even if dotnet exits before writing TRX.
    @"
@echo off
set "USERPROFILE=%~dp0profile"
set "LOCALAPPDATA=%USERPROFILE%\AppData\Local"
set "APPDATA=%USERPROFILE%\AppData\Roaming"
set "DOTNET_CLI_HOME=%~dp0"
set "TEMP=%~dp0temp"
set "TMP=%TEMP%"
"$dotnet" vstest "%~dp0bin\Core.Tests.dll" --TestCaseFilter:FullyQualifiedName~RuntimeProcessTests --logger:trx;LogFileName=process.trx --ResultsDirectory:"%~dp0results" > "%~dp0results\process.log" 2>&1
exit /b %ERRORLEVEL%
"@ | Set-Content "$work/run.cmd" -Encoding Ascii
    $test = Start-Process $env:ComSpec -Credential $credential -LoadUserProfile -WorkingDirectory $work `
        -ArgumentList '/d /c run.cmd' `
        -Wait -PassThru
    New-Item TestResults -ItemType Directory -Force | Out-Null
    if (Test-Path "$work/results/process.log") {
        Copy-Item "$work/results/process.log" TestResults
        Get-Content "$work/results/process.log"
    }
    $trx = "$work/results/process.trx"
    if (!(Test-Path $trx)) { throw "VSTest produced no process.trx (exit code $($test.ExitCode))." }
    Copy-Item $trx TestResults
    [xml]$report = Get-Content $trx -Raw
    $report.TestRun.Results.UnitTestResult | Format-Table testName, outcome
    if ($test.ExitCode -ne 0 -or [int]$report.TestRun.ResultSummary.Counters.passed -eq 0) {
        $report.TestRun.Results.UnitTestResult.Output.ErrorInfo | Format-List
        throw 'Process security tests failed.'
    }
}
finally {
    Remove-LocalUser -Name $name
    if (Test-Path $work) { Remove-Item $work -Recurse -Force }
}
