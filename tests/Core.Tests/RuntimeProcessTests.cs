using System.IO.Pipes;
using WindowsTweakingFramework;
using WindowsTweakingFramework.Hosting;

namespace WindowsTweakingFramework.Tests;

public sealed class RuntimeProcessTests
{
    [Theory]
    [InlineData("#!/usr/bin/env bun\n", "bun.exe")]
    [InlineData("#!/usr/bin/env bun\r\n", "bun.exe")]
    [InlineData("#!/usr/bin/env node\n", "node.exe")]
    [InlineData("#!/usr/bin/env bunx\n", "node.exe")]
    [InlineData("", "node.exe")]
    public void TypeScriptUsesOnlyKnownRuntimes(string header, string runtime)
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        using var temp = new ModuleTests.TemporaryDirectory();
        var entry = Path.Combine(temp.Path, "plugin.ts");
        File.WriteAllText(entry, header + "const x: number = 1;");
        Catalog.ValidateEntry(entry);
        Assert.Equal(runtime, RuntimeProcess.ScriptRuntime(entry));
    }

    [Fact]
    public async Task ClosingPluginJobEndsChildEvenWithInputStillOpen()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393)) return;
        using var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        using var output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        using var child = RuntimeProcess.StartPlugin(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            Environment.SystemDirectory, input, output);
        var exit = child.WaitForExitAsync();
        Assert.False(exit.IsCompleted);
        child.Dispose();
        await exit.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(input.IsConnected);
    }

    [Fact]
    public async Task RegistrationProbeRedirectsStdoutAndUsesLowIntegrity()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393) || LowIntegrityStorage.IsLowIntegrity()) return;
        using var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        using var output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        using var probe = RuntimeProcess.StartProbe(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            "/d /c \"echo probe-stderr 1>&2 & whoami.exe /groups\"", input, output);
        input.Dispose();
        using var reader = new StreamReader(output);
        string stdout = await reader.ReadToEndAsync().WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(0, await probe.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.Contains("S-1-16-4096", stdout, StringComparison.Ordinal);
        Assert.DoesNotContain("probe-stderr", stdout, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ClosingRegistrationProbeJobClosesDescendantStdout()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393) || LowIntegrityStorage.IsLowIntegrity()) return;
        using var input = new AnonymousPipeServerStream(PipeDirection.Out, HandleInheritability.Inheritable);
        using var output = new AnonymousPipeServerStream(PipeDirection.In, HandleInheritability.Inheritable);
        using var probe = RuntimeProcess.StartProbe(Path.Combine(Environment.SystemDirectory, "cmd.exe"),
            "/d /c start \"\" /b cmd.exe /d /c pause", input, output);
        using var reader = new StreamReader(output);
        var stdout = reader.ReadToEndAsync();
        Assert.Equal(0, await probe.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5)));
        Assert.False(stdout.IsCompleted);
        probe.Dispose();
        await stdout.WaitAsync(TimeSpan.FromSeconds(5));
    }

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

    [Fact]
    [System.Runtime.Versioning.SupportedOSPlatform("windows10.0.14393")]
    public async Task RuntimeCanReadAnApprovedCandidateOnlyDuringActivation()
    {
        if (!OperatingSystem.IsWindowsVersionAtLeast(10, 0, 14393) || LowIntegrityStorage.IsLowIntegrity()) return;
        using var temp = new ModuleTests.TemporaryDirectory();
        var store = new PluginStore(temp.Path);
        var plugin = new InstalledPlugin(Guid.NewGuid(), "sample.clock", "Clock", "1.0.0", "dll", 1, true,
            new string('a', 64), new string('b', 128), new string('c', 128), new string('d', 128));
        await Assert.ThrowsAsync<OperationCanceledException>(() => store.InstallAsync(plugin, _ => Task.CompletedTask, async candidate =>
        {
            string path = Assert.Single(Directory.GetFiles(temp.Path, "*.pending"));
            string script = $$"""
                $ErrorActionPreference = 'Stop'
                $file = '{{path.Replace("'", "''")}}'
                $stream = [IO.File]::Open($file, 'Open', 'Read', [IO.FileShare]::ReadWrite -bor [IO.FileShare]::Delete)
                try {
                    $data = (New-Object IO.StreamReader $stream).ReadToEnd() | ConvertFrom-Json
                    if ($data.Build -ne '{{candidate.Build}}' -or $data.Id -ne '{{candidate.Id}}') { exit 2 }
                } finally { $stream.Dispose() }
                exit 0
                """;
            string shell = Path.Combine(Environment.SystemDirectory, @"WindowsPowerShell\v1.0\powershell.exe");
            string encoded = Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script));
            using var child = RuntimeProcess.Start(shell, $"-NoProfile -NonInteractive -EncodedCommand {encoded}");
            Assert.Equal(0, await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15)));
            throw new OperationCanceledException();
        }));
        Assert.Empty(Directory.GetFiles(temp.Path));
        Assert.Throws<UnauthorizedAccessException>(() => store.Require(plugin.Id, plugin.Build));
    }
}
