using System.IO;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using InterviewPilot.Models;

namespace InterviewPilot.Services;

/// <summary>
/// Streaming chat client for Gemini, OpenAI, and Claude (Anthropic).
/// Provider settings come from AppSettings; environment variables are a fallback.
/// </summary>
public sealed class LlmService
{
    public const string Gemini = "gemini";
    public const string OpenAi = "openai";
    public const string Claude = "claude";

    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(60)
    };

    private string _apiKey = string.Empty;
    private string _baseUrl = string.Empty;
    private string _model = string.Empty;

    public bool IsConfigured { get; private set; }

    public string Model => _model;

    public string Provider { get; private set; } = "Gemini";

    public string ProviderId { get; private set; } = Gemini;

    public LlmService()
    {
        Configure(new AppSettings());
    }

    public static string NormalizeProvider(string? provider)
    {
        return (provider ?? string.Empty).Trim().ToLowerInvariant() switch
        {
            OpenAi => OpenAi,
            Claude => Claude,
            _ => Gemini
        };
    }

    public static string ProviderDisplayName(string provider) => NormalizeProvider(provider) switch
    {
        OpenAi => "OpenAI",
        Claude => "Claude (Anthropic)",
        _ => "Gemini"
    };

    public static string DefaultModel(string provider) => NormalizeProvider(provider) switch
    {
        OpenAi => "gpt-4o-mini",
        Claude => "claude-sonnet-4-5",
        _ => "gemini-3.5-flash-lite"
    };

    public static string DefaultBaseUrl(string provider) => NormalizeProvider(provider) switch
    {
        OpenAi => "https://api.openai.com/v1",
        Claude => "https://api.anthropic.com/v1",
        _ => "https://generativelanguage.googleapis.com/v1beta/openai"
    };

    public void Configure(AppSettings settings)
    {
        var provider = NormalizeProvider(settings.AiProvider);
        if (string.IsNullOrWhiteSpace(settings.AiProvider))
        {
            // Old settings files have no provider. Keep the previous automatic choice.
            provider = !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("GEMINI_API_KEY"))
                ? Gemini
                : !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("OPENAI_API_KEY"))
                    ? OpenAi
                    : Gemini;
        }

        ProviderId = provider;
        Provider = ProviderDisplayName(provider);
        switch (provider)
        {
            case OpenAi:
                _apiKey = Pick(settings.OpenAiApiKey, string.Empty, "OPENAI_API_KEY", "AICHAT_LLM_API_KEY");
                _baseUrl = Pick(settings.OpenAiBaseUrl, DefaultBaseUrl(OpenAi), "OPENAI_BASE_URL");
                _model = Pick(settings.OpenAiModel, DefaultModel(OpenAi), "OPENAI_MODEL");
                break;
            case Claude:
                _apiKey = Pick(settings.ClaudeApiKey, string.Empty, "ANTHROPIC_API_KEY", "CLAUDE_API_KEY");
                _baseUrl = Pick(settings.ClaudeBaseUrl, DefaultBaseUrl(Claude), "ANTHROPIC_BASE_URL");
                _model = Pick(settings.ClaudeModel, DefaultModel(Claude), "ANTHROPIC_MODEL", "CLAUDE_MODEL");
                break;
            default:
                _apiKey = Pick(settings.GeminiApiKey, string.Empty, "GEMINI_API_KEY");
                _baseUrl = Pick(settings.GeminiBaseUrl, DefaultBaseUrl(Gemini), "GEMINI_BASE_URL");
                _model = Pick(settings.GeminiModel, DefaultModel(Gemini), "GEMINI_MODEL");
                break;
        }

        _baseUrl = _baseUrl.TrimEnd('/');
        IsConfigured = !string.IsNullOrWhiteSpace(_apiKey);
    }

    private static string Pick(string? value, string fallback, params string[] envNames)
    {
        if (!string.IsNullOrWhiteSpace(value)) return value.Trim();
        foreach (var name in envNames)
        {
            var env = Environment.GetEnvironmentVariable(name);
            if (!string.IsNullOrWhiteSpace(env)) return env.Trim();
        }

        return fallback;
    }

    // ---------------------------------------------------------------- model list

    public static async Task<IReadOnlyList<string>> GetModelsAsync(
        string provider,
        string apiKey,
        string? baseUrl,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new InvalidOperationException("Enter an API key first.");

        provider = NormalizeProvider(provider);
        var url = string.IsNullOrWhiteSpace(baseUrl)
            ? DefaultBaseUrl(provider)
            : baseUrl.Trim().TrimEnd('/');

        using var request = new HttpRequestMessage(HttpMethod.Get, string.Empty);
        switch (provider)
        {
            case OpenAi:
                request.RequestUri = new Uri($"{url}/models?limit=1000");
                request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
                break;
            case Claude:
                request.RequestUri = new Uri($"{url}/models?limit=1000");
                request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
                request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
                break;
            default:
                var root = url.EndsWith("/openai", StringComparison.OrdinalIgnoreCase)
                    ? url[..^"/openai".Length]
                    : url;
                request.RequestUri = new Uri($"{root}/models?key={Uri.EscapeDataString(apiKey)}&pageSize=1000");
                break;
        }

        using var response = await Http.SendAsync(request, cancellationToken);
        var body = await response.Content.ReadAsStringAsync(cancellationToken);
        if (!response.IsSuccessStatusCode)
        {
            if (body.Length > 500) body = body[..500];
            throw new InvalidOperationException(
                $"Could not load models ({(int)response.StatusCode}): {body}");
        }

        var models = new List<string>();
        using var document = JsonDocument.Parse(body);
        var rootElement = document.RootElement;

        if (provider == Gemini)
        {
            if (rootElement.TryGetProperty("models", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in list.EnumerateArray())
                {
                    if (!item.TryGetProperty("name", out var nameElement) || nameElement.ValueKind != JsonValueKind.String)
                        continue;
                    var name = nameElement.GetString() ?? string.Empty;
                    if (name.StartsWith("models/", StringComparison.Ordinal)) name = name["models/".Length..];
                    if (item.TryGetProperty("supportedGenerationMethods", out var methods)
                        && methods.ValueKind == JsonValueKind.Array
                        && !methods.EnumerateArray().Any(m => m.ValueKind == JsonValueKind.String
                                                              && string.Equals(m.GetString(), "generateContent", StringComparison.OrdinalIgnoreCase)))
                    {
                        continue;
                    }

                    if (name.Length > 0) models.Add(name);
                }
            }
        }
        else
        {
            if (rootElement.TryGetProperty("data", out var list) && list.ValueKind == JsonValueKind.Array)
            {
                foreach (var item in list.EnumerateArray())
                {
                    if (!item.TryGetProperty("id", out var idElement) || idElement.ValueKind != JsonValueKind.String)
                        continue;
                    var id = idElement.GetString() ?? string.Empty;
                    if (id.Length == 0) continue;
                    if (provider == OpenAi && IsNonChatOpenAiModel(id)) continue;
                    models.Add(id);
                }
            }
        }

        return models.Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(m => m, StringComparer.OrdinalIgnoreCase).ToList();
    }

    private static bool IsNonChatOpenAiModel(string id)
    {
        var lower = id.ToLowerInvariant();
        return lower.Contains("embed")
               || lower.Contains("tts")
               || lower.Contains("whisper")
               || lower.Contains("dall-e")
               || lower.Contains("moderation")
               || lower.Contains("transcribe")
               || lower.Contains("realtime")
               || lower.Contains("image");
    }

    // ---------------------------------------------------------------- streaming

    public async IAsyncEnumerable<string> StreamCompletionAsync(
        string systemPrompt,
        string userPrompt,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        Action? onTruncated = null)
    {
        if (!IsConfigured)
            throw new InvalidOperationException("No AI API key is configured. Add a key in AI Settings.");

        if (ProviderId == Claude)
        {
            await foreach (var delta in StreamClaudeAsync(systemPrompt, userPrompt, cancellationToken, onTruncated))
            {
                yield return delta;
            }

            yield break;
        }

        await foreach (var delta in StreamOpenAiCompatibleAsync(systemPrompt, userPrompt, cancellationToken, onTruncated))
        {
            yield return delta;
        }
    }

    private async IAsyncEnumerable<string> StreamOpenAiCompatibleAsync(
        string systemPrompt,
        string userPrompt,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        Action? onTruncated)
    {
        var apiKey = _apiKey;
        var baseUrl = _baseUrl;
        var model = _model;

        var messages = new List<object>
        {
            new { role = "system", content = systemPrompt },
            new { role = "user", content = userPrompt }
        };
        var fullAnswer = new StringBuilder();
        const int maxContinuations = 2;

        for (var attempt = 0; attempt <= maxContinuations; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/chat/completions");
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", apiKey);
            var requestBody = new Dictionary<string, object?>
            {
                ["model"] = model,
                ["stream"] = true,
                ["messages"] = messages
            };
            if (ProviderId == OpenAi)
            {
                // Newer OpenAI models reject max_tokens, and many reject a custom
                // temperature. Use the OpenAI defaults to support all models.
                requestBody["max_completion_tokens"] = 2048;
            }
            else
            {
                requestBody["max_tokens"] = 2048;
                requestBody["temperature"] = 0.25;
            }

            request.Content = JsonContent.Create(requestBody);

            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadAsStringAsync(cancellationToken);
                if (error.Length > 800) error = error[..800];
                throw new InvalidOperationException($"LLM request failed ({(int)response.StatusCode}): {error}");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var reader = new StreamReader(stream);
            string? finishReason = null;
            var disconnected = false;
            var responseText = new StringBuilder();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? line;
                try { line = await reader.ReadLineAsync(cancellationToken); }
                catch (IOException) when (!cancellationToken.IsCancellationRequested)
                {
                    disconnected = true;
                    break;
                }

                if (line is null) break;
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                var payload = line[5..].Trim();
                if (payload == "[DONE]") break;

                string? delta = null;
                try
                {
                    using var document = JsonDocument.Parse(payload);
                    if (document.RootElement.TryGetProperty("choices", out var choices)
                        && choices.ValueKind == JsonValueKind.Array && choices.GetArrayLength() > 0)
                    {
                        var choice = choices[0];
                        if (choice.TryGetProperty("finish_reason", out var reason) && reason.ValueKind == JsonValueKind.String)
                            finishReason = reason.GetString();
                        if (choice.TryGetProperty("delta", out var deltaElement)
                            && deltaElement.TryGetProperty("content", out var content)
                            && content.ValueKind == JsonValueKind.String)
                            delta = content.GetString();
                    }
                }
                catch (JsonException) { /* Ignore provider keep-alives. */ }

                if (!string.IsNullOrEmpty(delta))
                {
                    responseText.Append(delta);
                    fullAnswer.Append(delta);
                    yield return delta;
                }
            }

            // A finish reason from the provider distinguishes a completed answer from a
            // stream that silently dropped; a length limit also needs continuation.
            var part = responseText.ToString().TrimEnd();
            // Some providers occasionally mark an incomplete streamed sentence as
            // stopped. Only retry substantial answers ending in a letter or digit;
            // short direct replies and normally punctuated answers are left alone.
            var appearsUnfinished = finishReason == "stop" && part.Length >= 120
                                    && char.IsLetterOrDigit(part[^1]);
            var incomplete = disconnected || finishReason is null || finishReason == "length" || appearsUnfinished;
            if (!incomplete) yield break;
            if (attempt == maxContinuations || fullAnswer.Length == 0)
            {
                onTruncated?.Invoke();
                yield break;
            }

            messages.Add(new { role = "assistant", content = fullAnswer.ToString() });
            messages.Add(new { role = "user", content = "Continue exactly where your previous answer stopped. Do not repeat earlier text. Finish the answer naturally." });
        }
    }

    private async IAsyncEnumerable<string> StreamClaudeAsync(
        string systemPrompt,
        string userPrompt,
        [EnumeratorCancellation] CancellationToken cancellationToken,
        Action? onTruncated)
    {
        var apiKey = _apiKey;
        var baseUrl = _baseUrl;
        var model = _model;

        var messages = new List<object>
        {
            new { role = "user", content = userPrompt }
        };
        var fullAnswer = new StringBuilder();
        const int maxContinuations = 2;

        for (var attempt = 0; attempt <= maxContinuations; attempt++)
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, $"{baseUrl}/messages");
            request.Headers.TryAddWithoutValidation("x-api-key", apiKey);
            request.Headers.TryAddWithoutValidation("anthropic-version", "2023-06-01");
            request.Content = JsonContent.Create(new
            {
                model,
                max_tokens = 2048,
                temperature = 0.25,
                system = systemPrompt,
                stream = true,
                messages
            });

            using var response = await Http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
            if (!response.IsSuccessStatusCode)
            {
                var error = await response.Content.ReadAsStringAsync(cancellationToken);
                if (error.Length > 800) error = error[..800];
                throw new InvalidOperationException($"Claude request failed ({(int)response.StatusCode}): {error}");
            }

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
            using var reader = new StreamReader(stream);
            string? stopReason = null;
            var disconnected = false;
            var responseText = new StringBuilder();
            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string? line;
                try { line = await reader.ReadLineAsync(cancellationToken); }
                catch (IOException) when (!cancellationToken.IsCancellationRequested)
                {
                    disconnected = true;
                    break;
                }

                if (line is null) break;
                if (!line.StartsWith("data:", StringComparison.Ordinal)) continue;
                var payload = line[5..].Trim();
                if (payload.Length == 0) continue;

                string? delta = null;
                try
                {
                    using var document = JsonDocument.Parse(payload);
                    var root = document.RootElement;
                    if (root.TryGetProperty("type", out var typeElement) && typeElement.ValueKind == JsonValueKind.String)
                    {
                        switch (typeElement.GetString())
                        {
                            case "content_block_delta":
                                if (root.TryGetProperty("delta", out var deltaElement)
                                    && deltaElement.TryGetProperty("text", out var textElement)
                                    && textElement.ValueKind == JsonValueKind.String)
                                {
                                    delta = textElement.GetString();
                                }

                                break;
                            case "message_delta":
                                if (root.TryGetProperty("delta", out var messageDelta)
                                    && messageDelta.TryGetProperty("stop_reason", out var reasonElement)
                                    && reasonElement.ValueKind == JsonValueKind.String)
                                {
                                    stopReason = reasonElement.GetString();
                                }

                                break;
                        }
                    }
                }
                catch (JsonException) { /* Ignore provider keep-alives. */ }

                if (!string.IsNullOrEmpty(delta))
                {
                    responseText.Append(delta);
                    fullAnswer.Append(delta);
                    yield return delta;
                }
            }

            var part = responseText.ToString().TrimEnd();
            var appearsUnfinished = stopReason == "end_turn" && part.Length >= 120
                                    && char.IsLetterOrDigit(part[^1]);
            var incomplete = disconnected || stopReason is null || stopReason == "max_tokens" || appearsUnfinished;
            if (!incomplete) yield break;
            if (attempt == maxContinuations || fullAnswer.Length == 0)
            {
                onTruncated?.Invoke();
                yield break;
            }

            messages.Add(new { role = "assistant", content = fullAnswer.ToString() });
            messages.Add(new { role = "user", content = "Continue exactly where your previous answer stopped. Do not repeat earlier text. Finish the answer naturally." });
        }
    }
}

/// <summary>
/// Buffers streamed tokens and releases complete sentences as soon as they are ready.
/// </summary>
public sealed class SentenceAccumulator
{
    private readonly StringBuilder _buffer = new();

    public IEnumerable<string> Append(string delta)
    {
        if (string.IsNullOrEmpty(delta)) yield break;
        _buffer.Append(delta);

        while (true)
        {
            var text = _buffer.ToString();
            var cut = FindSentenceEnd(text);
            if (cut <= 0) yield break;

            var sentence = Clean(text[..cut]);
            _buffer.Remove(0, cut);
            TrimLeadingWhitespace(_buffer);

            if (sentence.Length > 0) yield return sentence;
        }
    }

    public string Flush()
    {
        var sentence = Clean(_buffer.ToString());
        _buffer.Clear();
        return sentence;
    }

    private static int FindSentenceEnd(string text)
    {
        for (var i = 0; i < text.Length - 1; i++)
        {
            if (text[i] is not ('.' or '!' or '?')) continue;
            if (!char.IsWhiteSpace(text[i + 1])) continue;

            var candidate = text[..(i + 1)].Trim();
            if (candidate.Length < 12) continue;

            // Do not split common abbreviations.
            if (text[i] == '.' && i > 0 && char.IsLetter(text[i - 1]))
            {
                var lastWord = (candidate.Split(' ').LastOrDefault() ?? string.Empty).ToLowerInvariant();
                if (lastWord is "e.g." or "i.e." or "mr." or "mrs." or "dr." or "rs." or "no.")
                {
                    continue;
                }
            }

            return i + 1;
        }

        return -1;
    }

    private static string Clean(string text)
    {
        var cleaned = FaqLibrary.CleanMarkdown(text);
        cleaned = cleaned.Trim().Trim('"', '\'');
        if (cleaned.StartsWith("Assistant:", StringComparison.OrdinalIgnoreCase))
        {
            cleaned = cleaned["Assistant:".Length..].Trim();
        }

        return cleaned;
    }

    private static void TrimLeadingWhitespace(StringBuilder builder)
    {
        var index = 0;
        while (index < builder.Length && char.IsWhiteSpace(builder[index])) index++;
        if (index > 0) builder.Remove(0, index);
    }
}
