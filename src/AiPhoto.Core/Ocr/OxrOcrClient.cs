using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using AiPhoto.Core.Imaging;

namespace AiPhoto.Core.Ocr;

public enum OxrTableFormat
{
    Markdown = 0,
    Html = 1,
}

public sealed record OxrOptions
{
    public const string DefaultChinaBaseUrl = "https://free-oxr.somark.cn/api/v1";
    public const string DefaultGlobalBaseUrl = "https://free-oxr.somark.ai/api/v1";
    public const string DefaultFreeApiKey = "dummy";

    public string BaseUrl { get; init; } = DefaultChinaBaseUrl;
    public string ApiKey { get; init; } = "";
    public OxrTableFormat TableFormat { get; init; } = OxrTableFormat.Markdown;
}

public sealed record OxrParseResult(
    string FullText,
    IReadOnlyList<OcrLineResult> Blocks,
    int? ProcessingTimeMs)
{
    public OcrRecognitionResult ToOcrRecognitionResult(IReadOnlyList<QrCodeResult> barcodes)
        => new(FullText, Blocks, barcodes);
}

public sealed class OxrException(string message, Exception? inner = null) : Exception(message, inner);

/// <summary>
/// Client for SoMark OXR (<c>/parse/sync</c>) document parsing API (supports free cloud mirrors without an API key,
/// paid SoMark endpoints, and self-hosted OXR instances).
/// Returns structured Markdown (formulas in LaTeX, tables in Markdown/HTML, code blocks) plus block-level pixel boxes.
/// </summary>
public sealed class OxrOcrClient
{
    // Minimal 1x1 white PNG used by TestConnectionAsync to validate endpoint reachability and auth.
    private static readonly byte[] ProbePngBytes =
    [
        0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A,
        0x00, 0x00, 0x00, 0x0D, 0x49, 0x48, 0x44, 0x52,
        0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00, 0x01,
        0x08, 0x02, 0x00, 0x00, 0x00, 0x90, 0x77, 0x53,
        0xDE, 0x00, 0x00, 0x00, 0x0C, 0x49, 0x44, 0x41,
        0x54, 0x08, 0xD7, 0x63, 0xF8, 0xFF, 0xFF, 0x3F,
        0x00, 0x05, 0xFE, 0x02, 0xFE, 0xDC, 0xCC, 0x59,
        0xE7, 0x00, 0x00, 0x00, 0x00, 0x49, 0x45, 0x4E,
        0x44, 0xAE, 0x42, 0x60, 0x82,
    ];

    private readonly HttpClient _http;
    private readonly Func<OxrOptions> _options;

    public OxrOcrClient(HttpClient http, Func<OxrOptions> options)
    {
        _http = http ?? throw new ArgumentNullException(nameof(http));
        _options = options ?? throw new ArgumentNullException(nameof(options));
    }

    /// <summary>Sends a PNG screenshot to OXR <c>/parse/sync</c> and parses both Markdown and block coordinates.</summary>
    public async Task<OxrParseResult> ParseAsync(byte[] pngBytes, int imageWidth, int imageHeight, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(pngBytes);
        if (pngBytes.Length == 0) throw new ArgumentException("PNG payload is empty.", nameof(pngBytes));

        var opts = _options();
        var endpoint = BuildSyncEndpoint(opts.BaseUrl);
        var apiKey = string.IsNullOrWhiteSpace(opts.ApiKey) ? OxrOptions.DefaultFreeApiKey : opts.ApiKey.Trim();
        var tableFormat = opts.TableFormat == OxrTableFormat.Html ? "html" : "markdown";

        using var form = new MultipartFormDataContent();
        var fileContent = new ByteArrayContent(pngBytes);
        fileContent.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(fileContent, "file", "capture.png");
        form.Add(new StringContent(apiKey, Encoding.UTF8), "api_key");
        form.Add(new StringContent("markdown", Encoding.UTF8), "output_formats");
        form.Add(new StringContent("json", Encoding.UTF8), "output_formats");
        form.Add(new StringContent($"{{\"image\":\"none\",\"formula\":\"latex\",\"table\":\"{tableFormat}\"}}", Encoding.UTF8), "element_formats");
        // Screenshots are often cropped snippets; keep top/bottom regions instead of dropping them as page headers/footers.
        form.Add(new StringContent("{\"keep_header_footer\":true}", Encoding.UTF8), "feature_config");

        HttpResponseMessage response;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, endpoint) { Content = form };
            response = await _http.SendAsync(request, HttpCompletionOption.ResponseContentRead, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (TaskCanceledException ex)
        {
            throw new OxrException("OXR 接口请求超时，请检查网络连接或切换镜像节点。", ex);
        }
        catch (HttpRequestException ex)
        {
            throw new OxrException($"无法连接到 OXR 接口：{ex.Message}", ex);
        }

        using (response)
        {
            var body = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                var detail = ExtractErrorMessage(body);
                throw new OxrException(string.IsNullOrWhiteSpace(detail)
                    ? $"OXR 接口返回 HTTP {(int)response.StatusCode} ({response.ReasonPhrase})。"
                    : $"OXR 接口返回 HTTP {(int)response.StatusCode}：{detail}");
            }

            return ParseResponseJson(body, imageWidth, imageHeight);
        }
    }

    /// <summary>Verifies connectivity to the configured OXR endpoint using a minimal 1×1 PNG probe.</summary>
    public async Task<OxrParseResult> TestConnectionAsync(CancellationToken ct = default)
        => await ParseAsync(ProbePngBytes, imageWidth: 1, imageHeight: 1, ct).ConfigureAwait(false);

    public static string BuildSyncEndpoint(string? baseUrl)
    {
        var raw = string.IsNullOrWhiteSpace(baseUrl) ? OxrOptions.DefaultChinaBaseUrl : baseUrl.Trim();
        raw = raw.TrimEnd('/');
        if (raw.EndsWith("/parse/sync", StringComparison.OrdinalIgnoreCase)) return raw;
        return raw + "/parse/sync";
    }

    public static OxrParseResult ParseResponseJson(string json, int imageWidth, int imageHeight)
    {
        if (string.IsNullOrWhiteSpace(json))
            throw new OxrException("OXR 接口返回了空响应。");

        JsonDocument doc;
        try
        {
            doc = JsonDocument.Parse(json);
        }
        catch (JsonException ex)
        {
            throw new OxrException("OXR 接口返回的不是有效的 JSON 响应。", ex);
        }

        using (doc)
        {
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                throw new OxrException("OXR 接口响应格式异常。");

            if (root.TryGetProperty("code", out var codeEl) && codeEl.ValueKind == JsonValueKind.Number)
            {
                var code = codeEl.GetInt32();
                if (code != 0)
                {
                    var msg = ReadString(root, "message") ?? ReadString(root, "msg") ?? $"错误码 {code}";
                    throw new OxrException($"OXR 解析失败（code={code}）：{msg}");
                }
            }

            if (!root.TryGetProperty("data", out var dataEl) || dataEl.ValueKind != JsonValueKind.Object)
                throw new OxrException("OXR 响应缺少 data 字段。");

            if (dataEl.TryGetProperty("error", out var errEl) && errEl.ValueKind == JsonValueKind.String)
            {
                var err = errEl.GetString();
                if (!string.IsNullOrWhiteSpace(err))
                    throw new OxrException($"OXR 解析失败：{err}");
            }

            int? processingMs = null;
            if (dataEl.TryGetProperty("metadata", out var metaEl) &&
                metaEl.ValueKind == JsonValueKind.Object &&
                metaEl.TryGetProperty("processing_time_ms", out var msEl) &&
                msEl.ValueKind == JsonValueKind.Number &&
                msEl.TryGetInt32(out var msVal))
            {
                processingMs = msVal;
            }

            var markdown = "";
            var blocks = new List<OcrLineResult>();

            if (dataEl.TryGetProperty("result", out var resultEl) &&
                resultEl.ValueKind == JsonValueKind.Object &&
                resultEl.TryGetProperty("outputs", out var outputsEl) &&
                outputsEl.ValueKind == JsonValueKind.Object)
            {
                markdown = (ReadString(outputsEl, "markdown") ?? "").Trim();

                if (outputsEl.TryGetProperty("json", out var jsonOutEl) &&
                    jsonOutEl.ValueKind == JsonValueKind.Object &&
                    jsonOutEl.TryGetProperty("pages", out var pagesEl) &&
                    pagesEl.ValueKind == JsonValueKind.Array)
                {
                    foreach (var pageEl in pagesEl.EnumerateArray())
                    {
                        if (pageEl.ValueKind != JsonValueKind.Object) continue;
                        ParsePageBlocks(pageEl, imageWidth, imageHeight, blocks);
                        break; // Screenshots are always single-page images.
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(markdown) && blocks.Count > 0)
            {
                markdown = string.Join("\n\n", blocks.Select(b => b.Text));
            }

            return new OxrParseResult(markdown, blocks, processingMs);
        }
    }

    private static void ParsePageBlocks(JsonElement pageEl, int imageWidth, int imageHeight, List<OcrLineResult> output)
    {
        double pageW = imageWidth;
        double pageH = imageHeight;
        if (pageEl.TryGetProperty("page_size", out var sizeEl) && sizeEl.ValueKind == JsonValueKind.Object)
        {
            if (TryReadDouble(sizeEl, "w", out var w) && w > 0) pageW = w;
            if (TryReadDouble(sizeEl, "h", out var h) && h > 0) pageH = h;
        }

        if (!pageEl.TryGetProperty("blocks", out var blocksEl) || blocksEl.ValueKind != JsonValueKind.Array)
            return;

        var scaleX = pageW > 0 && imageWidth > 0 ? imageWidth / pageW : 1.0;
        var scaleY = pageH > 0 && imageHeight > 0 ? imageHeight / pageH : 1.0;
        var imageBounds = new PixelRect(0, 0, Math.Max(0, imageWidth), Math.Max(0, imageHeight));

        foreach (var blockEl in blocksEl.EnumerateArray())
        {
            if (blockEl.ValueKind != JsonValueKind.Object) continue;

            var content = (ReadString(blockEl, "content") ?? "").Trim();
            if (string.IsNullOrWhiteSpace(content)) continue;

            if (!blockEl.TryGetProperty("bbox", out var bboxEl) || bboxEl.ValueKind != JsonValueKind.Array || bboxEl.GetArrayLength() != 4)
                continue;

            var coords = new double[4];
            var valid = true;
            for (var i = 0; i < 4; i++)
            {
                var item = bboxEl[i];
                if (item.ValueKind != JsonValueKind.Number || !item.TryGetDouble(out coords[i]) || !double.IsFinite(coords[i]))
                {
                    valid = false;
                    break;
                }
            }
            if (!valid || coords[2] <= coords[0] || coords[3] <= coords[1]) continue;

            var left = (int)Math.Floor(coords[0] * scaleX);
            var top = (int)Math.Floor(coords[1] * scaleY);
            var right = (int)Math.Ceiling(coords[2] * scaleX);
            var bottom = (int)Math.Ceiling(coords[3] * scaleY);
            var rect = PixelRect.FromLTRB(left, top, right, bottom);
            if (!imageBounds.IsEmpty) rect = rect.Intersect(imageBounds);
            if (rect.IsEmpty) continue;

            output.Add(new OcrLineResult(content, rect, [new OcrWordBox(content, rect)]));
        }
    }

    private static string? ExtractErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return null;
        try
        {
            using var doc = JsonDocument.Parse(body);
            if (doc.RootElement.ValueKind == JsonValueKind.Object)
            {
                return ReadString(doc.RootElement, "message")
                    ?? ReadString(doc.RootElement, "detail")
                    ?? ReadString(doc.RootElement, "msg")
                    ?? ReadString(doc.RootElement, "error");
            }
        }
        catch (JsonException)
        {
        }
        var trimmed = body.Trim();
        return trimmed.Length > 200 ? trimmed[..200] + "…" : trimmed;
    }

    private static string? ReadString(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? el.GetString() : null;

    private static bool TryReadDouble(JsonElement obj, string name, out double value)
    {
        value = 0;
        return obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number && el.TryGetDouble(out value);
    }
}
