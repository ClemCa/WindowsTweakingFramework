$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot\..\..").Path
$runner = (Resolve-Path "$root\TaskbarDesktop\bin\Release\net10.0-windows\TaskbarDesktop.dll").Path
$temp = New-Item -ItemType Directory -Path (Join-Path ([IO.Path]::GetTempPath()) ([guid]::NewGuid().ToString('N')))
try {
    go -C "$root\frameworks\go" build -o "$temp\desktop.exe" ./testdata/desktop
    if ($LASTEXITCODE) { throw 'Go desktop build failed.' }
    foreach ($entry in @("$temp\desktop.exe", "$root\frameworks\ts\desktop.mjs")) {
        $id = 'probe' + [IO.Path]::GetExtension($entry)
        $stage = New-Item -ItemType Directory "$temp\$id"
        dotnet build "$PSScriptRoot\Desktop.csproj" -c Release "-p:Entry=$entry" "-p:PluginId=$id" -v:q
        if ($LASTEXITCODE) { throw "Packaging $id failed." }
        Copy-Item "$PSScriptRoot\bin\Release\net10.0\Desktop.dll" "$stage\plugin.dll"
        $info = New-Object Diagnostics.ProcessStartInfo
        $info.FileName = 'dotnet'
        $info.Arguments = "`"$runner`""
        $info.WorkingDirectory = $stage.FullName
        $info.UseShellExecute = $false
        $info.RedirectStandardOutput = $true
        $child = [Diagnostics.Process]::Start($info)
        try {
            $ready = $child.StandardOutput.ReadLineAsync()
            if (!$ready.Wait(15000) -or $ready.Result -ne 'READY') { throw "$id did not initialize." }
            $deadline = [DateTime]::UtcNow.AddSeconds(5)
            while (!(Test-Path "$stage\result") -and [DateTime]::UtcNow -lt $deadline) {
                if ($child.WaitForExit(20)) { throw "$id exited unexpectedly." }
            }
            if ([IO.File]::ReadAllText("$stage\result") -ne $id) { throw "$id failed its posted callback." }
            Write-Output "$id passed"
        } finally {
            if (!$child.HasExited) { $child.Kill() }
            $child.WaitForExit()
            $child.Dispose()
        }
    }
} finally {
    Remove-Item -Recurse -Force $temp.FullName
}
