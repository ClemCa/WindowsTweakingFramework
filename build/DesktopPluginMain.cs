using System.Diagnostics;

// The signed release is the original EXE, including its bundle and signature
// overlay. Never use an unsigned file from the runtime extraction cache as proof.
if (args.Length != 0) return 1;
var host = Path.Combine(AppContext.BaseDirectory, "TaskbarHost.exe");
using var registration = Process.Start(new ProcessStartInfo(host)
{
    UseShellExecute = false,
    ArgumentList = { "register", Environment.ProcessPath! }
})!;
registration.WaitForExit();
return registration.ExitCode;
