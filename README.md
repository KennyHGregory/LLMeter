# LLMeter

LLMeter is a .NET 8 console application for measuring how LLM input and output token counts affect streaming latency. It supports OpenAI, Azure OpenAI, Anthropic, and Google Gemini through a common provider interface.

## Quick start

1. Install the .NET 8 SDK or newer.
2. Build with `dotnet build LLMeter.slnx`.
3. Run `dotnet run --project src/LLMeter`. The first run creates `settings.json` from the committed example and exits.
4. In `settings.json`, enable at least one provider and set its model.
5. Set the corresponding environment variable, such as `OPENAI_API_KEY`, or add an `apiKey` property locally.
6. Run the command again.

`settings.json` contains token targets, repetitions, concurrency, timeouts, caching behavior, provider details, and the output directory. It is excluded from Git. API keys in environment variables are recommended.

## Command-line overrides

```text
--mode input|output|both
--provider NAME
--model MODEL
--repetitions N
--concurrent
--sequential
```

Example:

```shell
dotnet run --project src/LLMeter -- --mode output --provider openai --repetitions 3
```

## Results

Each run uses a local timestamp such as `20260717_183012` and writes related files:

- `llmeter_<run>_results.csv`: one row per request, including the requested target and actual provider-reported token usage
- `llmeter_<run>_metadata.json`: effective configuration and environment details
- `llmeter_<run>_input_latency.svg`: input-token latency chart when the run includes input tests
- `llmeter_<run>_output_latency.svg`: output-token latency chart when the run includes output tests
- `llmeter_<run>_combined_latency.svg`: combined comparison chart when the run includes both test modes

The default `../output` path is resolved from the process working directory. When launched from the repository root, results are stored in a sibling `output` folder. Change `outputDirectory` if desired.

## Measurement notes

- Total latency runs from request submission through the end of the response stream.
- Time to first token runs from request submission until the first non-empty text chunk.
- Generation duration is total latency minus time to first token.
- Output limits and prompts cannot force a model to emit an exact token count. LLMeter records both the requested target and actual provider-reported usage.
- Input prompts are generated to approximate the configured target. Provider tokenizers differ, so provider-reported input tokens are the authoritative measurement.
- The CSV `measured_tokens` column and chart x-axis use `input_tokens` for input tests and `output_tokens` for output tests. `target_tokens` is retained only to show which configured test produced the observation.
- `avoidInputTokenCaching` defaults to `true`. Input-test prompts begin with a unique request marker so automatic prefix caches do not match across samples. The CSV records any provider-reported cache hits in `cached_input_tokens`; zero is the expected value for an uncached request.
- Chart axes round upward to human-friendly intervals instead of displaying arbitrary fractional divisions.

See [REQUIREMENTS.md](REQUIREMENTS.md) for the functional specification.
