# Hello World

From the repository root in PowerShell, with .NET 10:

```powershell
dotnet build examples/HelloWorld
dotnet publish TaskbarHost -c Release
$hostExe = ".\TaskbarHost\bin\Release\net10.0\publish\TaskbarHost.exe"
& $hostExe register (Resolve-Path .\examples\HelloWorld\bin\Debug\net10.0\HelloWorld.dll).Path
```

Click **Say hello** on the top bar to increment or reset the counter. Each screen has its own count.
If the built-in taskbar is enabled when the sample loads, it also gets a **Hi** button
and a Quick Actions preview for `hello`.
The Start and Actions entries use the same increment function.

Remove the sample with `& $hostExe disable sample.hello`.
