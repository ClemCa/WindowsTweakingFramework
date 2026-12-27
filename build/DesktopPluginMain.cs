using System.Diagnostics;

// The apphost loads the same assembly that TaskbarDesktop will load after consent.
var host = Path.Combine(AppContext.BaseDirectory, "TaskbarHost.exe");
using var registration = Process.Start(new ProcessStartInfo(host)
{
    UseShellExecute = false,
    ArgumentList = { "register", typeof(Program).Assembly.Location }
})!;
registration.WaitForExit();
return registration.ExitCode;
