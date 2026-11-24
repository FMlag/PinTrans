using System.Net;
using System.Net.Http.Headers;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using AiPhoto.Core.Translation.Gemini;

namespace AiPhoto.Core.Translation;

public sealed record TextBatchItem(int Index, string Source);

public sealed record TextBatchTranslation(int Index, string Translation);

public abstract record TextBatchUpdate;
public sealed record TextItemTranslated(TextBatchTranslation Item) : TextBatchUpdate;
public sealed record TextBatchCompleted(TokenUsage? Usage) : TextBatchUpdate;

public sealed record OpenAiTextOptions
{
    public const string DefaultBaseUrl = "https://api.deepseek.com/v1";
    public const string DefaultModel = "deepseek-chat";

    public string BaseUrl { get; init; } = DefaultBaseUrl;
    public string ApiKey { get; init; } = "";
    public string Model { get; init; } = DefaultModel;
    public double? Temperature { get; init; }
    public bool SkipTextInTargetLanguage { get; init; } = true;
    public string? CustomInstructions { get; init; }
}

/// <summary>Translates a batch of OCR text items in a single fast pure-text LLM request (streaming).</summary>
public interface ITextBatchTranslator
{
    string DisplayName { get; }

    IAsyncEnumerable<TextBatchUpdate> TranslateBatchAsync(
        IReadOnlyList<TextBatchItem> items,
        string targetLanguage,
        CancellationToken ct = default);
}

internal static class TextBatchJsonHelper
{
    public static string BuildUserPayload(IReadOnlyList<TextBatchItem> items)
    {
        var arr = new JsonArray();
        foreach (var item in items)
        {
            arr.Add(new JsonObject { ["i"] = item.Index, ["s"] = item.Source });
        }
        return arr.ToJsonString();
    }

    public static TextBatchTranslation? ParseItem(string elementJson)
    {
        try
        {
            var node = JsonNode.Parse(elementJson);
            if (node is not JsonObject obj) return null;
            if (obj["i"] is null) return null;
            var idx = obj["i"]!.GetValueKind() == JsonValueKind.Number
                ? obj["i"]!.GetValue<int>()
                : int.Parse(obj["i"]!.GetValue<string>());
            var t = obj["t"]?.GetValue<string>() ?? obj["translation"]?.GetValue<string>() ?? "";
            if (string.IsNullOrWhiteSpace(t)) return null;
            return new TextBatchTranslation(idx, t);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
        {
            return null;
        }
    }
}

/// <summary>Pure-text streaming batch translator reusing the user's Gemini API key/model/base URL.</summary>
public sealed class GeminiTextBatchTranslator : ITextBatchTranslator
{
    private readonly HttpClient _http;
    private readonly Func<GeminiOptions> _options;
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, GeminiImageTranslator.OptionalConfigStrategy> _cachedStrategy = new();

    public GeminiTextBatchTranslator(HttpClient http, Func<GeminiOptions> options)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public string DisplayName => "Gemini 纯文本";

    public async IAsyncEnumerable<TextBatchUpdate> TranslateBatchAsync(
        IReadOnlyList<TextBatchItem> items,
        string targetLanguage,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (items.Count == 0)
        {
            yield return new TextBatchCompleted(null);
            yield break;
        }

        var options = _options();
        if (string.IsNullOrWhiteSpace(options.ApiKey))
            throw new TranslationException("尚未设置 Gemini API Key，请在设置中填写，或在设置中切换为 OpenAI 兼容文本翻译接口。");

        var parser = new IncrementalJsonArrayParser();
        TokenUsage? usage = null;

        using var response = await SendWithFallbackAsync(items, targetLanguage, options, ct).ConfigureAwait(false);
        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

        await foreach (var chunk in GeminiImageTranslator.ReadServerSentEventsAsync(stream, ct).ConfigureAwait(false))
        {
            if (chunk.AsSpan().Trim().SequenceEqual("[DONE]")) continue;

            GeminiImageTranslator.ParsedChunk parsed;
            try
            {
                parsed = GeminiImageTranslator.ParseChunk(chunk);
            }
            catch (Exception ex) when (ex is JsonException or InvalidOperationException or FormatException)
            {
                throw new TranslationException($"Gemini 返回了无法解析的数据：{(chunk.Length > 200 ? chunk[..200] : chunk)}", ex);
            }

            if (parsed.Error is not null) throw new TranslationException(parsed.Error);
            usage = parsed.Usage ?? usage;
            if (parsed.Text.Length == 0) continue;

            foreach (var element in parser.Feed(parsed.Text))
            {
                var translated = TextBatchJsonHelper.ParseItem(element);
                if (translated is not null) yield return new TextItemTranslated(translated);
            }
        }

        yield return new TextBatchCompleted(usage);
    }

    internal static JsonObject BuildRequestBody(
        IReadOnlyList<TextBatchItem> items,
        string targetLanguage,
        GeminiOptions options,
        GeminiImageTranslator.OptionalConfigStrategy strategy = GeminiImageTranslator.OptionalConfigStrategy.Default)
    {
        var generationConfig = new JsonObject
        {
            ["responseMimeType"] = "application/json",
            ["responseSchema"] = new JsonObject
            {
                ["type"] = "ARRAY",
                ["items"] = new JsonObject
                {
                    ["type"] = "OBJECT",
                    ["properties"] = new JsonObject
                    {
                        ["i"] = new JsonObject { ["type"] = "INTEGER" },
                        ["t"] = new JsonObject { ["type"] = "STRING" },
                    },
                    ["required"] = new JsonArray("i", "t"),
                    ["propertyOrdering"] = new JsonArray("i", "t"),
                },
            },
        };
        if (options.Temperature is { } t) generationConfig["temperature"] = t;

        var includeThinking = strategy is not (GeminiImageTranslator.OptionalConfigStrategy.NoThinking or GeminiImageTranslator.OptionalConfigStrategy.None);
        var forceBudget = strategy is GeminiImageTranslator.OptionalConfigStrategy.UseThinkingBudget or GeminiImageTranslator.OptionalConfigStrategy.UseThinkingBudgetNoMedia;
        if (includeThinking)
        {
            var thinking = GeminiImageTranslator.BuildThinkingConfig(options.Model, options.Thinking, forceBudget);
            if (thinking is not null) generationConfig["thinkingConfig"] = thinking;
        }

        return new JsonObject
        {
            ["systemInstruction"] = new JsonObject
            {
                ["parts"] = new JsonArray(new JsonObject
                {
                    ["text"] = TranslationPrompts.BuildTextBatchSystemPrompt(targetLanguage, options.SkipTextInTargetLanguage, options.CustomInstructions),
                }),
            },
            ["contents"] = new JsonArray(new JsonObject
            {
                ["role"] = "user",
                ["parts"] = new JsonArray(new JsonObject { ["text"] = TextBatchJsonHelper.BuildUserPayload(items) }),
            }),
            ["generationConfig"] = generationConfig,
        };
    }

    private async Task<HttpResponseMessage> SendWithFallbackAsync(
        IReadOnlyList<TextBatchItem> items,
        string targetLanguage,
        GeminiOptions options,
        CancellationToken ct)
    {
        var cacheKey = options.BaseUrl + "|" + options.Model + "|" + options.Thinking;
        var strategy = _cachedStrategy.GetValueOrDefault(cacheKey, GeminiImageTranslator.OptionalConfigStrategy.Default);

        var response = await SendAsync(items, targetLanguage, options, strategy, ct).ConfigureAwait(false);
        if (response.IsSuccessStatusCode) return response;

        var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        for (var attempt = 0; response.StatusCode == HttpStatusCode.BadRequest && attempt < 2; attempt++)
        {
            var next = GeminiImageTranslator.PickNextFallbackStrategy(strategy, options with { MediaResolution = MediaResolution.ModelDefault }, body);
            if (next == strategy) break;

            response.Dispose();
            strategy = next;
            response = await SendAsync(items, targetLanguage, options, strategy, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                _cachedStrategy[cacheKey] = strategy;
                return response;
            }
            body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
        }

        var status = response.StatusCode;
        response.Dispose();
        throw new TranslationException($"Gemini 纯文本翻译失败（HTTP {(int)status}）：{(body.Length > 260 ? body[..260] + "…" : body)}")
        {
            StatusCode = (int)status,
        };
    }

    private async Task<HttpResponseMessage> SendAsync(
        IReadOnlyList<TextBatchItem> items,
        string targetLanguage,
        GeminiOptions options,
        GeminiImageTranslator.OptionalConfigStrategy strategy,
        CancellationToken ct)
    {
        var url = $"{options.BaseUrl.TrimEnd('/')}/v1beta/models/{Uri.EscapeDataString(options.Model)}:streamGenerateContent?alt=sse";
        var body = BuildRequestBody(items, targetLanguage, options, strategy);
        var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        req.Headers.Add("x-goog-api-key", options.ApiKey);
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        try
        {
            return await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new TranslationException($"无法连接到 Gemini 服务：{ex.Message}", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TranslationException("请求 Gemini 超时，请检查网络或代理设置。", ex);
        }
    }
}

/// <summary>
/// Pure-text streaming batch translator for any OpenAI-compatible <c>/chat/completions</c> API
/// (DeepSeek, Qwen/DashScope, Doubao/Volcengine, Zhipu GLM, local Ollama, etc.).
/// </summary>
public sealed class OpenAiCompatibleTextTranslator : ITextBatchTranslator
{
    private readonly HttpClient _http;
    private readonly Func<OpenAiTextOptions> _options;

    public OpenAiCompatibleTextTranslator(HttpClient http, Func<OpenAiTextOptions> options)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    public string DisplayName => "OpenAI 兼容接口";

    public static string BuildCompletionsEndpoint(string? baseUrl)
    {
        var raw = string.IsNullOrWhiteSpace(baseUrl) ? OpenAiTextOptions.DefaultBaseUrl : baseUrl.Trim();
        raw = raw.TrimEnd('/');
        if (raw.EndsWith("/chat/completions", StringComparison.OrdinalIgnoreCase)) return raw;
        return raw + "/chat/completions";
    }

    public async IAsyncEnumerable<TextBatchUpdate> TranslateBatchAsync(
        IReadOnlyList<TextBatchItem> items,
        string targetLanguage,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        if (items.Count == 0)
        {
            yield return new TextBatchCompleted(null);
            yield break;
        }

        var options = _options();
        var url = BuildCompletionsEndpoint(options.BaseUrl);
        var model = string.IsNullOrWhiteSpace(options.Model) ? OpenAiTextOptions.DefaultModel : options.Model.Trim();

        var body = new JsonObject
        {
            ["model"] = model,
            ["stream"] = true,
            ["messages"] = new JsonArray(
                new JsonObject
                {
                    ["role"] = "system",
                    ["content"] = TranslationPrompts.BuildTextBatchSystemPrompt(targetLanguage, options.SkipTextInTargetLanguage, options.CustomInstructions),
                },
                new JsonObject
                {
                    ["role"] = "user",
                    ["content"] = TextBatchJsonHelper.BuildUserPayload(items),
                }),
        };
        if (options.Temperature is { } temp) body["temperature"] = temp;

        using var req = new HttpRequestMessage(HttpMethod.Post, url)
        {
            Content = new StringContent(body.ToJsonString(), Encoding.UTF8, "application/json"),
        };
        if (!string.IsNullOrWhiteSpace(options.ApiKey))
        {
            req.Headers.Authorization = new AuthenticationHeaderValue("Bearer", options.ApiKey.Trim());
        }
        req.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("text/event-stream"));

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException ex)
        {
            throw new TranslationException($"无法连接到文本翻译接口（{url}）：{ex.Message}", ex);
        }
        catch (TaskCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TranslationException("请求文本翻译接口超时，请检查网络或代理设置。", ex);
        }

        using (response)
        {
            if (!response.IsSuccessStatusCode)
            {
                var errBody = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                throw new TranslationException($"文本翻译接口返回 HTTP {(int)response.StatusCode}：{ExtractOpenAiError(errBody)}")
                {
                    StatusCode = (int)response.StatusCode,
                };
            }

            var parser = new IncrementalJsonArrayParser();
            TokenUsage? usage = null;
            await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);

            await foreach (var chunk in GeminiImageTranslator.ReadServerSentEventsAsync(stream, ct).ConfigureAwait(false))
            {
                if (chunk.AsSpan().Trim().SequenceEqual("[DONE]")) break;

                var (delta, chunkUsage, err) = ParseOpenAiChunk(chunk);
                if (err is not null) throw new TranslationException(err);
                if (chunkUsage is not null) usage = chunkUsage;
                if (delta.Length == 0) continue;

                foreach (var element in parser.Feed(delta))
                {
                    var translated = TextBatchJsonHelper.ParseItem(element);
                    if (translated is not null) yield return new TextItemTranslated(translated);
                }
            }

            yield return new TextBatchCompleted(usage);
        }
    }

    public async Task TestConnectionAsync(CancellationToken ct = default)
    {
        var count = 0;
        await foreach (var update in TranslateBatchAsync([new TextBatchItem(0, "Hello")], "简体中文", ct).ConfigureAwait(false))
        {
            if (update is TextItemTranslated) count++;
        }
        if (count == 0)
            throw new TranslationException("接口返回了空译文，请检查模型名称与返回格式。");
    }

    internal static (string Delta, TokenUsage? Usage, string? Error) ParseOpenAiChunk(string json)
    {
        try
        {
            var node = JsonNode.Parse(json);
            if (node is not JsonObject obj) return ("", null, null);

            if (obj["error"] is JsonObject errObj)
            {
                var msg = errObj["message"]?.GetValue<string>() ?? errObj.ToJsonString();
                return ("", null, msg);
            }

            var sb = new StringBuilder();
            if (obj["choices"] is JsonArray choices && choices.Count > 0 && choices[0] is JsonObject c0)
            {
                // Streaming chunk uses delta.content; non-streaming fallback uses message.content.
                var text = c0["delta"]?["content"]?.GetValue<string>()
                        ?? c0["message"]?["content"]?.GetValue<string>();
                if (!string.IsNullOrEmpty(text)) sb.Append(text);
            }

            TokenUsage? usage = null;
            if (obj["usage"] is JsonObject u)
            {
                static int I(JsonNode? n) => n?.GetValue<int>() ?? 0;
                usage = new TokenUsage(I(u["prompt_tokens"]), I(u["completion_tokens"]), 0, I(u["total_tokens"]));
            }
            return (sb.ToString(), usage, null);
        }
        catch (JsonException)
        {
            return ("", null, null);
        }
    }

    private static string ExtractOpenAiError(string body)
    {
        try
        {
            var msg = JsonNode.Parse(body)?["error"]?["message"]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(msg)) return msg;
        }
        catch (JsonException) { }
        var trimmed = body.Trim();
        return trimmed.Length > 260 ? trimmed[..260] + "…" : trimmed;
    }
}
