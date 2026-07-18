using System.Text.Json;

namespace LLMeter;

public static class App
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true, WriteIndented = true };

    public static async Task<int> RunAsync(string[] args)
    {
        var cli = CliOptions.Parse(args);
        if (cli.Help) { PrintHelp(); return 0; }
        try
        {
            const string configPath = "settings.json";
            const string examplePath = "settings.example.json";
            if (!File.Exists(configPath))
            {
                if (!File.Exists(examplePath)) throw new FileNotFoundException($"Missing {examplePath}.");
                File.Copy(examplePath, configPath);
                Console.WriteLine($"Created {configPath}. Configure a provider and run again.");
                return 0;
            }
            var settings = JsonSerializer.Deserialize<AppSettings>(await File.ReadAllTextAsync(configPath), JsonOptions) ?? new AppSettings();
            ApplyOverrides(settings, cli);
            Validate(settings);
            var selected = settings.Providers.Where(p => p.Enabled && (cli.Provider is null || p.Name.Equals(cli.Provider, StringComparison.OrdinalIgnoreCase))).ToList();
            if (selected.Count == 0) throw new InvalidOperationException("No enabled providers matched. Edit settings.json or use --provider.");
            if (cli.Model is not null) foreach (var provider in selected) provider.Model = cli.Model;
            var providers = selected.Select(p => ProviderFactory.Create(p, TimeSpan.FromSeconds(settings.TimeoutSeconds))).ToList();
            var runId = DateTimeOffset.Now.ToString("yyyyMMdd_HHmmss");
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };
            var results = await new BenchmarkRunner(settings, providers).RunAsync(runId, cts.Token);
            var output = Path.GetFullPath(settings.OutputDirectory, Directory.GetCurrentDirectory());
            await ArtifactWriter.WriteAsync(output, runId, settings, results);
            return results.Any(r => !r.Success) ? 2 : 0;
        }
        catch (Exception ex) { Console.Error.WriteLine($"Error: {ex.Message}"); return 1; }
    }

    private static void ApplyOverrides(AppSettings s, CliOptions cli)
    {
        if (cli.Mode is not null) s.Mode = cli.Mode;
        if (cli.Repetitions is not null) s.Repetitions = cli.Repetitions.Value;
        if (cli.Concurrent is not null) s.Concurrent = cli.Concurrent.Value;
    }

    private static void Validate(AppSettings s)
    {
        if (s.Repetitions < 1) throw new InvalidOperationException("Repetitions must be at least 1.");
        if (s.InputTokenCounts.Any(x => x < 1) || s.OutputTokenCounts.Any(x => x < 1)) throw new InvalidOperationException("Token counts must be positive.");
    }

    private static void PrintHelp() => Console.WriteLine("""
        LLMeter - benchmark LLM token counts versus streaming latency

        dotnet run --project src/LLMeter -- [options]
          --mode input|output|both
          --provider NAME
          --model MODEL
          --repetitions N
          --concurrent | --sequential
          -h, --help
        """);
}
