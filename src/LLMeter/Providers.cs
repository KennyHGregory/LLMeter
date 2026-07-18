using System.Diagnostics;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace LLMeter;

public sealed record LlmRequest(string Prompt, int MaxOutputTokens);
public sealed record LlmResult(string Text, int? InputTokens, int? OutputTokens, int? CachedInputTokens,
    double TotalMs, double FirstTokenMs, double GenerationMs);

public interface ILlmProvider
{
    string Name { get; }
    string Model { get; }
    Task<LlmResult> CompleteAsync(LlmRequest request, CancellationToken cancellationToken);
}

public static class ProviderFactory
{
    public static ILlmProvider Create(ProviderSettings settings, TimeSpan timeout)
    {
        if (string.IsNullOrWhiteSpace(settings.ResolvedApiKey))
            throw new InvalidOperationException($"No API key found for provider '{settings.Name}'.");
        var client = new HttpClient { Timeout = timeout };
        return settings.Type.ToLowerInvariant() switch
        {
            "openai" => new OpenAiProvider(settings, client, false),
            "azureopenai" or "azure" => new OpenAiProvider(settings, client, true),
            "anthropic" => new AnthropicProvider(settings, client),
            "gemini" or "google" => new GeminiProvider(settings, client),
            _ => throw new InvalidOperationException($"Unknown provider type '{settings.Type}'.")
        };
    }
}

internal abstract class StreamingProvider(ProviderSettings settings, HttpClient client) : ILlmProvider
{
    protected ProviderSettings Settings { get; } = settings;
    protected HttpClient Client { get; } = client;
    public string Name => Settings.Name;
    public string Model => Settings.Model;

    public async Task<LlmResult> CompleteAsync(LlmRequest request, CancellationToken cancellationToken)
    {
        using var message = BuildRequest(request);
        var stopwatch = Stopwatch.StartNew();
        using var response = await Client.SendAsync(message, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            var error = await response.Content.ReadAsStringAsync(cancellationToken);
            throw new HttpRequestException($"{Name} returned {(int)response.StatusCode}: {error}");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var reader = new StreamReader(stream);
        var text = new StringBuilder();
        double? firstTokenMs = null;
        int? inputTokens = null, outputTokens = null, cachedInputTokens = null;
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            if (!TryGetJson(line, out var json)) continue;
            using (json)
            {
                var chunk = ParseChunk(json.RootElement);
                if (!string.IsNullOrEmpty(chunk.Text))
                {
                    firstTokenMs ??= stopwatch.Elapsed.TotalMilliseconds;
                    text.Append(chunk.Text);
                }
                inputTokens = chunk.InputTokens ?? inputTokens;
                outputTokens = chunk.OutputTokens ?? outputTokens;
                cachedInputTokens = chunk.CachedInputTokens ?? cachedInputTokens;
            }
        }
        stopwatch.Stop();
        var first = firstTokenMs ?? stopwatch.Elapsed.TotalMilliseconds;
        return new(text.ToString(), inputTokens, outputTokens, cachedInputTokens, stopwatch.Elapsed.TotalMilliseconds, first,
            Math.Max(0, stopwatch.Elapsed.TotalMilliseconds - first));
    }

    protected abstract HttpRequestMessage BuildRequest(LlmRequest request);
    protected abstract (string? Text, int? InputTokens, int? OutputTokens, int? CachedInputTokens) ParseChunk(JsonElement json);
    protected virtual bool TryGetJson(string line, out JsonDocument json)
    {
        json = null!;
        if (!line.StartsWith("data:", StringComparison.OrdinalIgnoreCase)) return false;
        var data = line[5..].Trim();
        if (data is "" or "[DONE]") return false;
        json = JsonDocument.Parse(data);
        return true;
    }

    protected static HttpRequestMessage JsonRequest(HttpMethod method, string url, object body) => new(method, url)
    {
        Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json")
    };
}

internal sealed class OpenAiProvider(ProviderSettings settings, HttpClient client, bool azure) : StreamingProvider(settings, client)
{
    protected override HttpRequestMessage BuildRequest(LlmRequest request)
    {
        var endpoint = Settings.Endpoint?.TrimEnd('/') ?? "https://api.openai.com";
        var url = azure
            ? $"{endpoint}/openai/deployments/{Settings.Model}/chat/completions?api-version={Settings.ApiVersion ?? "2024-10-21"}"
            : $"{endpoint}/v1/chat/completions";
        var body = new { model = Settings.Model, messages = new[] { new { role = "user", content = request.Prompt } },
            max_tokens = request.MaxOutputTokens, temperature = 0, stream = true, stream_options = new { include_usage = true } };
        var message = JsonRequest(HttpMethod.Post, url, body);
        if (azure) message.Headers.Add("api-key", Settings.ResolvedApiKey);
        else message.Headers.Authorization = new AuthenticationHeaderValue("Bearer", Settings.ResolvedApiKey);
        return message;
    }

    protected override (string?, int?, int?, int?) ParseChunk(JsonElement json)
    {
        string? text = null;
        if (json.TryGetProperty("choices", out var choices) && choices.GetArrayLength() > 0 &&
            choices[0].TryGetProperty("delta", out var delta) && delta.TryGetProperty("content", out var content))
            text = content.GetString();
        int? input = null, output = null, cachedInput = null;
        if (json.TryGetProperty("usage", out var usage) && usage.ValueKind == JsonValueKind.Object)
        {
            if (usage.TryGetProperty("prompt_tokens", out var i)) input = i.GetInt32();
            if (usage.TryGetProperty("completion_tokens", out var o)) output = o.GetInt32();
            if (usage.TryGetProperty("prompt_tokens_details", out var details) &&
                details.TryGetProperty("cached_tokens", out var cached)) cachedInput = cached.GetInt32();
        }
        return (text, input, output, cachedInput);
    }
}

internal sealed class AnthropicProvider(ProviderSettings settings, HttpClient client) : StreamingProvider(settings, client)
{
    protected override HttpRequestMessage BuildRequest(LlmRequest request)
    {
        var url = $"{Settings.Endpoint?.TrimEnd('/') ?? "https://api.anthropic.com"}/v1/messages";
        var message = JsonRequest(HttpMethod.Post, url, new { model = Settings.Model, max_tokens = request.MaxOutputTokens,
            temperature = 0, stream = true, messages = new[] { new { role = "user", content = request.Prompt } } });
        message.Headers.Add("x-api-key", Settings.ResolvedApiKey);
        message.Headers.Add("anthropic-version", Settings.ApiVersion ?? "2023-06-01");
        return message;
    }

    protected override (string?, int?, int?, int?) ParseChunk(JsonElement json)
    {
        string? text = null; int? input = null, output = null, cachedInput = null;
        if (json.TryGetProperty("delta", out var delta))
        {
            if (delta.TryGetProperty("text", out var t)) text = t.GetString();
            if (delta.TryGetProperty("usage", out var du) && du.TryGetProperty("output_tokens", out var ot)) output = ot.GetInt32();
        }
        if (json.TryGetProperty("message", out var message) && message.TryGetProperty("usage", out var usage))
        {
            if (usage.TryGetProperty("input_tokens", out var i)) input = i.GetInt32();
            if (usage.TryGetProperty("output_tokens", out var o)) output = o.GetInt32();
            if (usage.TryGetProperty("cache_read_input_tokens", out var c)) cachedInput = c.GetInt32();
        }
        if (json.TryGetProperty("usage", out var rootUsage))
        {
            if (rootUsage.TryGetProperty("input_tokens", out var i)) input = i.GetInt32();
            if (rootUsage.TryGetProperty("output_tokens", out var o)) output = o.GetInt32();
            if (rootUsage.TryGetProperty("cache_read_input_tokens", out var c)) cachedInput = c.GetInt32();
        }
        return (text, input, output, cachedInput);
    }
}

internal sealed class GeminiProvider(ProviderSettings settings, HttpClient client) : StreamingProvider(settings, client)
{
    protected override HttpRequestMessage BuildRequest(LlmRequest request)
    {
        var endpoint = Settings.Endpoint?.TrimEnd('/') ?? "https://generativelanguage.googleapis.com";
        var version = Settings.ApiVersion ?? "v1beta";
        var url = $"{endpoint}/{version}/models/{Settings.Model}:streamGenerateContent?alt=sse";
        var message = JsonRequest(HttpMethod.Post, url, new { contents = new[] { new { role = "user", parts = new[] { new { text = request.Prompt } } } },
            generationConfig = new { temperature = 0, maxOutputTokens = request.MaxOutputTokens } });
        message.Headers.Add("x-goog-api-key", Settings.ResolvedApiKey);
        return message;
    }

    protected override (string?, int?, int?, int?) ParseChunk(JsonElement json)
    {
        string? text = null;
        if (json.TryGetProperty("candidates", out var candidates) && candidates.GetArrayLength() > 0 &&
            candidates[0].TryGetProperty("content", out var content) && content.TryGetProperty("parts", out var parts) && parts.GetArrayLength() > 0 &&
            parts[0].TryGetProperty("text", out var t)) text = t.GetString();
        int? input = null, output = null, cachedInput = null;
        if (json.TryGetProperty("usageMetadata", out var usage))
        {
            if (usage.TryGetProperty("promptTokenCount", out var i)) input = i.GetInt32();
            if (usage.TryGetProperty("candidatesTokenCount", out var o)) output = o.GetInt32();
            if (usage.TryGetProperty("cachedContentTokenCount", out var c)) cachedInput = c.GetInt32();
        }
        return (text, input, output, cachedInput);
    }
}
