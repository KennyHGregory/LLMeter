using System.Text.Json.Serialization;

namespace LLMeter;

public sealed class AppSettings
{
    public string OutputDirectory { get; set; } = "../output";
    public string Mode { get; set; } = "both";
    public int[] InputTokenCounts { get; set; } = [100, 500, 1_000];
    public int[] OutputTokenCounts { get; set; } = [50, 250, 500];
    public int Repetitions { get; set; } = 5;
    public bool Concurrent { get; set; }
    public int MaxConcurrency { get; set; } = 4;
    public int TimeoutSeconds { get; set; } = 180;
    public bool AvoidInputTokenCaching { get; set; } = true;
    public List<ProviderSettings> Providers { get; set; } = [];
}

public sealed class ProviderSettings
{
    public string Name { get; set; } = "openai";
    public string Type { get; set; } = "openai";
    public bool Enabled { get; set; }
    public string Model { get; set; } = "";
    public string? ApiKey { get; set; }
    public string? ApiKeyEnvironmentVariable { get; set; }
    public string? Endpoint { get; set; }
    public string? ApiVersion { get; set; }

    [JsonIgnore]
    public string ResolvedApiKey => !string.IsNullOrWhiteSpace(ApiKey) ? ApiKey :
        Environment.GetEnvironmentVariable(ApiKeyEnvironmentVariable ?? "") ?? "";
}

public sealed record CliOptions(string? Mode, string? Provider, string? Model, int? Repetitions, bool? Concurrent, bool Help)
{
    public static CliOptions Parse(string[] args)
    {
        string? Value(string name)
        {
            var index = Array.IndexOf(args, name);
            return index >= 0 && index + 1 < args.Length ? args[index + 1] : null;
        }

        return new(Value("--mode"), Value("--provider"), Value("--model"),
            int.TryParse(Value("--repetitions"), out var r) ? r : null,
            args.Contains("--concurrent") ? true : args.Contains("--sequential") ? false : null,
            args.Contains("--help") || args.Contains("-h"));
    }
}
