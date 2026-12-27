using System.Diagnostics;
using WindowsTweakingFramework.Hosting;

internal static class CaptionCheck
{
    // The host ignores windows owned by its own process.
    internal static void RunWindow()
    {
        var thread = new Thread(() =>
        {
            var window = new System.Windows.Window
            {
                Title = "Caption probe", ShowActivated = false, Width = 320, Height = 100
            };
            window.Show();
            _ = Task.Run(() =>
            {
                while (Console.ReadLine() is { } title)
                    window.Dispatcher.Invoke(() => { window.Title = title; });
                window.Dispatcher.Invoke(window.Close);
            });
            window.Closed += (_, _) => window.Dispatcher.InvokeShutdown();
            System.Windows.Threading.Dispatcher.Run();
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        thread.Join();
    }

    internal static async Task Run()
    {
        await using var host = await WindowsHost.StartAsync(_ => Task.CompletedTask);
        var screen = host.Screens.First();
        using var child = Process.Start(new ProcessStartInfo(Environment.ProcessPath!, "--caption-window")
        {
            UseShellExecute = false, RedirectStandardInput = true
        })!;
        try
        {
            async Task Expect(string? title)
            {
                using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
                while (await screen.InvokeAsync(() =>
                    screen.Applications.FirstOrDefault(w => w.ProcessId == child.Id)?.Title) != title)
                    await Task.Delay(10, timeout.Token);
            }

            await Expect("Caption probe");
            int before = host.ApplicationScans;
            for (int i = 0; i < 100; i++)
            {
                string title = $"Caption {i}";
                child.StandardInput.WriteLine(title);
                await Expect(title);
            }
            // Foreground changes and unrelated desktop events can also cause scans.
            Console.WriteLine($"100 title updates observed; {host.ApplicationScans - before} full desktop scans.");
            child.StandardInput.WriteLine("");
            await Expect(null);
            child.StandardInput.WriteLine("Restored");
            await Expect("Restored");
            child.StandardInput.Close();
            await child.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(5));
            if (child.ExitCode != 0) throw new Exception($"Caption window exited with {child.ExitCode}.");
            await Expect(null);
            Console.WriteLine("Empty title, restored title and close passed.");
        }
        finally
        {
            if (!child.HasExited) child.Kill();
        }
    }
}
