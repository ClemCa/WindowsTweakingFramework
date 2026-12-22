using WindowsTaskbarFramework;
using WindowsTaskbarFramework.Hosting;

namespace WindowsTaskbarFramework.Tests;

public sealed class RuntimeProcessTests
{
    [Fact]
    public void NormalProcessCannotEnterRuntimeDirectly()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393) || LowIntegrityStorage.IsLowIntegrity()) return;
        Assert.Throws<InvalidOperationException>(RuntimeProcess.VerifyRuntime);
    }

    [Fact]
    public async Task RuntimeCannotOverwriteSupervisorFile()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393) || LowIntegrityStorage.IsLowIntegrity()) return;
        string file = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            $"wtf-integrity-test-{Guid.NewGuid():N}.txt");
        try
        {
            await File.WriteAllTextAsync(file, "original");
            string shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            string script = $$"""
                $file = '{{file.Replace("'", "''")}}'
                if ([IO.File]::ReadAllText($file) -ne 'original') { exit 2 }
                try { [IO.File]::WriteAllText($file, 'changed'); exit 3 }
                catch [UnauthorizedAccessException] { exit 0 }
                catch { exit 4 }
                """;
            string encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
            using var child = RuntimeProcess.Start(shell, $"-NoProfile -NonInteractive -EncodedCommand {encoded}");
            Assert.Equal(0, await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)));
            Assert.Equal("original", await File.ReadAllTextAsync(file));
        }
        finally { File.Delete(file); }
    }
}
