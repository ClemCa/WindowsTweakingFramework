$ErrorActionPreference = 'Stop'
if (Get-Process TaskbarHost -ErrorAction SilentlyContinue) { throw 'Stop TaskbarHost first.' }
Add-Type -AssemblyName UIAutomationClient
Add-Type -AssemblyName UIAutomationTypes
if (!('CounterWindow' -as [type])) { Add-Type 'public static class CounterWindow {
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern bool SetForegroundWindow(System.IntPtr hwnd);
    [System.Runtime.InteropServices.DllImport("user32.dll")] public static extern System.IntPtr GetForegroundWindow();
}' }
$exe = (Resolve-Path "$PSScriptRoot/../../TaskbarHost/bin/Release/net10.0/publish/TaskbarHost.exe").Path
$dll = (Resolve-Path "$PSScriptRoot/../../examples/Counter/bin/Release/net10.0/Counter.dll").Path

function Launch([string]$line) {
    $p = [Diagnostics.Process]::Start($exe, $line)
    if (!$p.WaitForExit(45000) -or $p.ExitCode) { throw "Launcher failed: $line" }
}

function FindControl([string]$name, [bool]$present) {
    $limit = [datetime]::UtcNow.AddSeconds(5)
    $root = [Windows.Automation.AutomationElement]::RootElement
    do {
        $names = @()
        foreach ($w in $root.FindAll([Windows.Automation.TreeScope]::Children, $filter)) {
            $window = [Windows.Automation.AutomationElement]::FromHandle([intptr]$w.Current.NativeWindowHandle)
            $bounds = $window.Current.BoundingRectangle
            if ($present -and $bounds.Top -eq 0 -and $bounds.Left -eq 0 -and $bounds.Height -le 2) {
                $reveal = $window.FindFirst([Windows.Automation.TreeScope]::Children, [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::NameProperty, 'Show taskbar'))
                if ($reveal) { $reveal.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke() }
            }
            $names += "$($window.Current.Name):$($window.Current.BoundingRectangle)"
            foreach ($item in $window.FindAll([Windows.Automation.TreeScope]::Children, [Windows.Automation.Condition]::TrueCondition)) {
                $names += $item.Current.Name
                if ($present -and $item.Current.Name -eq $name) { return $item }
            }
        }
        if (!$present -and $name -notin $names) { return }
        Start-Sleep -Milliseconds 50
    } while ([datetime]::UtcNow -lt $limit)
    throw "Expected $name present=$present. UI Automation returned: $names"
}

$foreground = [CounterWindow]::GetForegroundWindow()
$catalog = Join-Path $env:USERPROFILE 'AppData\LocalLow\WindowsTweakingFramework\settings-core.plugins.json'
$backup = if (Test-Path $catalog) { [IO.File]::ReadAllBytes($catalog) }
Launch ''
try {
    Launch ('register "' + $dll + '"')
    $server = Get-CimInstance Win32_Process -Filter "Name='TaskbarHost.exe'" | Where-Object CommandLine -Match '\-\-runtime '
    if (!$server) { throw 'No server process.' }
    $filter = [Windows.Automation.PropertyCondition]::new([Windows.Automation.AutomationElement]::ProcessIdProperty, [int]$server.ProcessId)
    $button = FindControl 'Increment' $true
    $button.GetCurrentPattern([Windows.Automation.InvokePattern]::Pattern).Invoke()
    $null = FindControl 'Count: 1' $true
    Launch 'disable org.windowstweakingframework.examples.counter'
    FindControl 'Increment' $false
    'Published launcher, shared runtime, visible counter click and removal passed.'
} finally {
    $null = [CounterWindow]::SetForegroundWindow($foreground)
    Launch 'stop'
    if ($server) { Wait-Process -Id $server.ProcessId -Timeout 10 -ErrorAction SilentlyContinue }
    if ($backup) { [IO.File]::WriteAllBytes($catalog, [byte[]]$backup) }
    elseif (Test-Path $catalog) { Remove-Item -LiteralPath $catalog }
}
