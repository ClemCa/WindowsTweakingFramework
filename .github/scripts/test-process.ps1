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
    Copy-Item tests/Core.Tests/bin/Release/net10.0 $work -Recurse
    icacls $work /grant "${name}:(OI)(CI)M"
    if ($LASTEXITCODE) { throw 'Cannot grant access to the test directory.' }
    $test = Start-Process $dotnet -Credential $credential -LoadUserProfile -WorkingDirectory $work `
        -ArgumentList 'vstest Core.Tests.dll --TestCaseFilter:FullyQualifiedName~RuntimeProcessTests --logger:trx;LogFileName=process.trx --ResultsDirectory:.' `
        -Wait -PassThru
    New-Item TestResults -ItemType Directory -Force | Out-Null
    Copy-Item "$work/process.trx" TestResults
    [xml]$report = Get-Content "$work/process.trx" -Raw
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
