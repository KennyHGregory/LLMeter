using System.Globalization;
using System.Security;
using System.Text;
using System.Text.Json;

namespace LLMeter;

public sealed record BenchmarkResult(string RunId, string Provider, string Model, string Mode, int TargetTokens,
    int Repetition, int? InputTokens, int? OutputTokens, int? CachedInputTokens, double TotalMs, double FirstTokenMs, double GenerationMs,
    bool Success, string? Error)
{
    public int? MeasuredTokens => Mode == "input" ? InputTokens : OutputTokens;
}

public sealed class BenchmarkRunner(AppSettings settings, IReadOnlyList<ILlmProvider> providers)
{
    public async Task<IReadOnlyList<BenchmarkResult>> RunAsync(string runId, CancellationToken cancellationToken)
    {
        var work = (from provider in providers
                    from mode in Modes()
                    from count in mode == "input" ? settings.InputTokenCounts : settings.OutputTokenCounts
                    from repetition in Enumerable.Range(1, settings.Repetitions)
                    select (provider, mode, count, repetition)).ToList();
        Console.WriteLine($"Running {work.Count} requests ({(settings.Concurrent ? "concurrent" : "sequential")})...");
        if (!settings.Concurrent)
        {
            var sequential = new List<BenchmarkResult>();
            foreach (var item in work) sequential.Add(await RunOne(runId, item.provider, item.mode, item.count, item.repetition, cancellationToken));
            return sequential;
        }

        using var gate = new SemaphoreSlim(Math.Max(1, settings.MaxConcurrency));
        return await Task.WhenAll(work.Select(async item =>
        {
            await gate.WaitAsync(cancellationToken);
            try { return await RunOne(runId, item.provider, item.mode, item.count, item.repetition, cancellationToken); }
            finally { gate.Release(); }
        }));
    }

    private IEnumerable<string> Modes() => settings.Mode.ToLowerInvariant() switch
    {
        "input" => ["input"], "output" => ["output"], "both" => ["input", "output"],
        _ => throw new InvalidOperationException("Mode must be input, output, or both.")
    };

    private async Task<BenchmarkResult> RunOne(string runId, ILlmProvider provider, string mode, int count, int repetition, CancellationToken token)
    {
        try
        {
            var cacheBuster = settings.AvoidInputTokenCaching ? Guid.NewGuid().ToString("N") : null;
            var request = mode == "input" ? new LlmRequest(PromptFactory.Input(count, cacheBuster), 8) : new LlmRequest(PromptFactory.Output(count), count);
            var result = await provider.CompleteAsync(request, token);
            var measuredTokens = mode == "input" ? result.InputTokens : result.OutputTokens;
            Console.WriteLine($"{provider.Name,-12} {mode,-6} target={count,-6} measured={measuredTokens?.ToString() ?? "?",-6} cached={result.CachedInputTokens?.ToString() ?? "?",-6} sample={repetition} total={result.TotalMs:F0}ms");
            return new(runId, provider.Name, provider.Model, mode, count, repetition, result.InputTokens, result.OutputTokens,
                result.CachedInputTokens, result.TotalMs, result.FirstTokenMs, result.GenerationMs, true, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Console.Error.WriteLine($"{provider.Name} {mode} target={count} sample={repetition}: {ex.Message}");
            return new(runId, provider.Name, provider.Model, mode, count, repetition, null, null, null, 0, 0, 0, false, ex.Message);
        }
    }
}

public static class PromptFactory
{
    public static string Input(int approximateTokens, string? cacheBuster)
    {
        var words = Enumerable.Range(0, Math.Max(1, approximateTokens - 20)).Select(i => $"item{i % 100}");
        var marker = cacheBuster is null ? "" : $"Unique benchmark request: {cacheBuster}. ";
        return marker + "Read the following test data, then reply only with OK. Test data: " + string.Join(' ', words);
    }

    public static string Output(int tokens) => $"Write continuous plain English prose containing as close as possible to exactly {tokens} tokens. " +
        "Do not use headings, lists, code, or explain the instruction. Continue until the requested length; end cleanly only near the target.";
}

public static class ArtifactWriter
{
    public static async Task WriteAsync(string directory, string runId, AppSettings settings, IReadOnlyList<BenchmarkResult> results)
    {
        Directory.CreateDirectory(directory);
        var prefix = Path.Combine(directory, $"llmeter_{runId}");
        await File.WriteAllTextAsync(prefix + "_results.csv", Csv(results));
        await File.WriteAllTextAsync(prefix + "_metadata.json", JsonSerializer.Serialize(new
        {
            runId,
            createdUtc = DateTimeOffset.UtcNow,
            environment = new { os = Environment.OSVersion.ToString(), dotnet = Environment.Version.ToString() },
            settings = new
            {
                settings.OutputDirectory,
                settings.Mode,
                settings.InputTokenCounts,
                settings.OutputTokenCounts,
                settings.Repetitions,
                settings.Concurrent,
                settings.MaxConcurrency,
                settings.TimeoutSeconds,
                settings.AvoidInputTokenCaching,
                providers = settings.Providers.Select(p => new
                {
                    p.Name, p.Type, p.Enabled, p.Model, p.Endpoint, p.ApiVersion, p.ApiKeyEnvironmentVariable
                })
            }
        }, new JsonSerializerOptions { WriteIndented = true }));
        var inputResults = results.Where(r => r.Mode == "input").ToList();
        var outputResults = results.Where(r => r.Mode == "output").ToList();
        if (inputResults.Count > 0)
            await File.WriteAllTextAsync(prefix + "_input_latency.svg", Chart(inputResults, "Input tokens vs total latency"));
        if (outputResults.Count > 0)
            await File.WriteAllTextAsync(prefix + "_output_latency.svg", Chart(outputResults, "Output tokens vs total latency"));
        if (inputResults.Count > 0 && outputResults.Count > 0)
            await File.WriteAllTextAsync(prefix + "_combined_latency.svg", Chart(results, "Input and output tokens vs total latency"));
        Console.WriteLine($"Artifacts: {prefix}_*");
    }

    private static string Csv(IEnumerable<BenchmarkResult> rows)
    {
        var b = new StringBuilder("run_id,provider,model,mode,target_tokens,measured_tokens,repetition,input_tokens,output_tokens,cached_input_tokens,total_ms,first_token_ms,generation_ms,success,error\n");
        foreach (var r in rows) b.AppendLine(string.Join(',', Q(r.RunId), Q(r.Provider), Q(r.Model), r.Mode, r.TargetTokens,
            r.MeasuredTokens, r.Repetition, r.InputTokens, r.OutputTokens, r.CachedInputTokens, F(r.TotalMs), F(r.FirstTokenMs), F(r.GenerationMs), r.Success, Q(r.Error)));
        return b.ToString();
    }

    private static string Chart(IReadOnlyList<BenchmarkResult> rows, string title)
    {
        var points = rows.Where(r => r.Success && r.MeasuredTokens.HasValue)
            .GroupBy(r => new { r.Provider, r.Mode, Tokens = r.MeasuredTokens!.Value })
            .Select(g => new { g.Key, Ms = g.Average(x => x.TotalMs) }).OrderBy(x => x.Key.Tokens).ToList();
        const int width = 1000, height = 600, left = 80, bottom = 70;
        var dataMaxX = Math.Max(1, points.Select(p => p.Key.Tokens).DefaultIfEmpty(1).Max());
        var dataMaxY = Math.Max(1, points.Select(p => p.Ms).DefaultIfEmpty(1).Max());
        const int tickCount = 5;
        var xTickStep = NiceTickStep(dataMaxX, tickCount);
        var yTickStep = NiceTickStep(dataMaxY, tickCount);
        var maxX = xTickStep * tickCount;
        var maxY = yTickStep * tickCount;
        var colors = new[] { "#2563eb", "#dc2626", "#16a34a", "#9333ea", "#ea580c", "#0891b2" };
        var series = points.GroupBy(p => $"{p.Key.Provider} / {p.Key.Mode}").ToList();
        var b = new StringBuilder($"<svg xmlns=\"http://www.w3.org/2000/svg\" width=\"{width}\" height=\"{height}\" viewBox=\"0 0 {width} {height}\"><rect width=\"100%\" height=\"100%\" fill=\"white\"/><text x=\"500\" y=\"30\" text-anchor=\"middle\" font-family=\"sans-serif\" font-size=\"20\">{SecurityElement.Escape(title)}</text><path d=\"M{left} 45V{height-bottom}H970\" fill=\"none\" stroke=\"#222\"/><text x=\"500\" y=\"585\" text-anchor=\"middle\" font-family=\"sans-serif\">Provider-reported tokens</text><text x=\"18\" y=\"300\" transform=\"rotate(-90 18 300)\" text-anchor=\"middle\" font-family=\"sans-serif\">Latency (ms)</text>");
        for (var tick = 0; tick <= tickCount; tick++)
        {
            var x = left + tick * (890d / tickCount);
            var tokenValue = xTickStep * tick;
            b.Append($"<path d=\"M{x:F1} 45V{height-bottom}\" stroke=\"#e5e7eb\"/><path d=\"M{x:F1} {height-bottom}v6\" stroke=\"#222\"/><text x=\"{x:F1}\" y=\"{height-bottom+23}\" text-anchor=\"middle\" font-family=\"sans-serif\" font-size=\"12\">{AxisNumber(tokenValue)}</text>");

            var y = height - bottom - tick * (480d / tickCount);
            var latencyValue = yTickStep * tick;
            b.Append($"<path d=\"M{left} {y:F1}H970\" stroke=\"#e5e7eb\"/><path d=\"M{left-6} {y:F1}h6\" stroke=\"#222\"/><text x=\"{left-10}\" y=\"{y+4:F1}\" text-anchor=\"end\" font-family=\"sans-serif\" font-size=\"12\">{AxisNumber(latencyValue)}</text>");
        }
        b.Append($"<path d=\"M{left} 45V{height-bottom}H970\" fill=\"none\" stroke=\"#222\"/>");
        for (var i = 0; i < series.Count; i++)
        {
            var color = colors[i % colors.Length];
            var coords = series[i].Select(p => $"{left + p.Key.Tokens * (890d / maxX):F1},{height-bottom-p.Ms*(480d/maxY):F1}").ToArray();
            b.Append($"<polyline points=\"{string.Join(' ', coords)}\" fill=\"none\" stroke=\"{color}\" stroke-width=\"3\"/>");
            foreach (var c in coords) { var xy = c.Split(','); b.Append($"<circle cx=\"{xy[0]}\" cy=\"{xy[1]}\" r=\"4\" fill=\"{color}\"/>"); }
            b.Append($"<text x=\"780\" y=\"{55+i*20}\" font-family=\"sans-serif\" fill=\"{color}\">{SecurityElement.Escape(series[i].Key)}</text>");
        }
        return b.Append("</svg>").ToString();
    }

    private static string F(double value) => value.ToString("F3", CultureInfo.InvariantCulture);
    private static string AxisNumber(double value) => Math.Round(value).ToString("N0", CultureInfo.InvariantCulture);
    private static double NiceTickStep(double maximum, int tickCount)
    {
        var roughStep = maximum / tickCount;
        var magnitude = Math.Pow(10, Math.Floor(Math.Log10(roughStep)));
        var normalized = roughStep / magnitude;
        double[] niceMultipliers = [1, 1.5, 2, 2.5, 5, 10];
        var multiplier = niceMultipliers.First(value => value >= normalized);
        return multiplier * magnitude;
    }
    private static string Q(string? value) => $"\"{(value ?? "").Replace("\"", "\"\"")}\"";
}
