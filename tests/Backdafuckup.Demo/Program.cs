namespace Backdafuckup.Demo;

/// <summary>
/// <c>dotnet run --project tests/Backdafuckup.Demo [-- --port 9600] [--ready-file &lt;path&gt;]</c>: starts the demo
/// instance, prints its address and sign-in, and runs until Ctrl+C (or until the ready file is deleted). The class is not
/// called Program: the server's entry point is.
/// </summary>
internal static class DemoProgram
{
    public static async Task<int> Main(string[] args)
    {
        var port = 9600;
        string? readyFile = null;
        for (var i = 0; i < args.Length; i++)
        {
            switch (args[i])
            {
                case "--port":
                    port = int.Parse(args[++i], System.Globalization.CultureInfo.InvariantCulture);
                    break;
                case "--ready-file":
                    readyFile = Path.GetFullPath(args[++i]);
                    break;
                default:
                    Console.Error.WriteLine($"Unknown argument {args[i]}. Use --port <port> and --ready-file <path>.");
                    return 2;
            }
        }

        using var stop = new CancellationTokenSource();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            stop.Cancel();
        };

        await using var demo = await DemoInstance.StartAsync(port, stop.Token);
        await DemoSetup.RunAsync(demo, stop.Token);
        Console.WriteLine();
        Console.WriteLine($"Demo console: {demo.Url}");
        Console.WriteLine($"Sign in as {DemoCompany.AdminUser} with the password {DemoCompany.Password}.");
        Console.WriteLine("Ctrl+C stops it.");
        if (readyFile is not null)
        {
            await File.WriteAllTextAsync(readyFile, demo.Url, stop.Token);
        }

        try
        {
            while (!stop.IsCancellationRequested)
            {
                await Task.Delay(TimeSpan.FromSeconds(1), stop.Token);
                if (readyFile is not null && !File.Exists(readyFile))
                {
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }

        return 0;
    }
}
