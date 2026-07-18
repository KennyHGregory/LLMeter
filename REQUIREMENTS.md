# LLMeter requirements and functionality

## Purpose

Measure the relationship between LLM token volume and latency for input-token tests, output-token tests, or both.

## Functional requirements

- Target .NET 8 as a console application.
- Support OpenAI, Azure OpenAI, Anthropic, and Gemini behind a provider-independent interface.
- Configure arrays of input and output token targets.
- Configure repetitions, sequential/concurrent execution, maximum concurrency, and request timeout.
- Allow common run settings to be overridden on the command line.
- Stream every response and capture total latency, time to first token, and generation duration.
- Avoid automatic input-prefix caching by default by varying the beginning of each input-test prompt, and record provider-reported cached input tokens when available.
- Record requested targets and actual provider-reported token counts. Use the provider-reported input count for input-test analysis and provider-reported output count for output-test analysis.
- Continue a run after an individual request fails and record its error.
- Store raw observations as CSV and effective run metadata as JSON.
- Generate separate input-token and output-token latency charts after each run, plus a combined chart when both modes are present.
- Use a timestamp-based name shared by all artifacts from a run.

## Configuration and secrets

- Commit `settings.example.json`, but never commit `settings.json`.
- On first run, copy the example to `settings.json` and exit so it can be configured.
- Permit API keys in local configuration for convenience, while recommending environment variables.
- Make the output directory configurable.

## Output-token accuracy

Model generation length is probabilistic. LLMeter combines a direct length instruction with the provider's maximum-output-token setting. It evaluates results using actual usage returned by the provider rather than treating the requested target as exact.

## Chart format

Charts are dependency-free SVG image files. SVG remains sharp at any size, opens in browsers and common image tools, and avoids platform-specific graphics dependencies. Raw CSV can also be imported into Excel, Python, R, or other charting tools.
