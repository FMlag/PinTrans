using System.Net;
using System.Text;
using AiPhoto.Core.Imaging;
using AiPhoto.Core.Ocr;
using AiPhoto.Core.Settings;
using AiPhoto.Core.Translation;
using AiPhoto.Core.Translation.Gemini;

namespace AiPhoto.Core.Tests.Translation;

public sealed class OcrTranslationTests
{
    [Fact]
    public void OcrBlockGrouper_MergesParagraphLines_AndKeepsColumnsAndHeadingsSeparate()
    {
        var lines = new List<OcrLineResult>
        {
            // Big heading (height 32)
            MakeLine("Welcome Title", new PixelRect(40, 20, 220, 32)),
            // Two-line body paragraph below heading (height 16 each, close vertical gap)
            MakeLine("This is the first line of", new PixelRect(40, 68, 240, 16)),
            MakeLine("a paragraph wrapped cleanly.", new PixelRect(40, 90, 220, 16)),
            // Side-by-side right column cell on same visual row as line 1
            MakeLine("Right Label", new PixelRect(360, 68, 110, 16)),
        };

        var sorted = OcrLayoutAnalyzer.SortLinesInReadingOrder(lines);
        var blocks = OcrBlockGrouper.GroupLines(sorted);

        Assert.Equal(3, blocks.Count);
        Assert.Equal("Welcome Title", blocks[0].SourceText);
        Assert.Equal("This is the first line of a paragraph wrapped cleanly.", blocks[1].SourceText);
        Assert.Equal(new PixelRect(40, 68, 240, 38), blocks[1].Bounds);
        Assert.Equal("Right Label", blocks[2].SourceText);
    }

    [Fact]
    public void OcrBlockGrouper_PartitionBatches_SplitsEvenlyUpToMaxConcurrency()
    {
        var blocks = Enumerable.Range(0, 22)
            .Select(i => new OcrTextBlock(new PixelRect(0, i * 20, 100, 16), $"Item {i}"))
            .ToList();

        var batches = OcrBlockGrouper.PartitionBatches(blocks, maxConcurrency: 3, minBlocksPerBatch: 8);
        Assert.Equal(3, batches.Count);
        Assert.Equal(22, batches.Sum(b => b.Count));
        Assert.Equal(0, batches[0][0].Index);
        Assert.Equal(21, batches[^1][^1].Index);

        // Small input stays in a single batch.
        var small = OcrBlockGrouper.PartitionBatches(blocks.Take(5).ToList(), maxConcurrency: 3, minBlocksPerBatch: 8);
        Assert.Single(small);
    }

    [Fact]
    public void GeminiThinkingFallback_DegradesAliasFromLevelToZeroBudgetBeforeDroppingThinking()
    {
        var opts = new GeminiOptions { Model = "gemini-flash-latest", Thinking = ThinkingLevel.Minimal, MediaResolution = MediaResolution.High };

        var next = GeminiImageTranslator.PickNextFallbackStrategy(
            GeminiImageTranslator.OptionalConfigStrategy.Default,
            opts,
            "Invalid JSON payload: unknown field thinkingLevel");
        Assert.Equal(GeminiImageTranslator.OptionalConfigStrategy.UseThinkingBudget, next);

        var body = GeminiImageTranslator.BuildRequestBody(
            new TranslationRequest([1, 2, 3], "image/jpeg", 400, 300, "简体中文"),
            opts,
            next);
        var thinking = body["generationConfig"]!["thinkingConfig"]!.AsObject();
        Assert.Equal(0, thinking["thinkingBudget"]!.GetValue<int>());
        Assert.Equal("MEDIA_RESOLUTION_HIGH", body["generationConfig"]!["mediaResolution"]!.GetValue<string>());
    }

    [Fact]
    public async Task GeminiTextBatchTranslator_StreamsTranslatedItems()
    {
        const string sse =
            "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"[{\\\"i\\\":0,\\\"t\\\":\\\"你好\\\"},\"}]}}]}\n\n" +
            "data: {\"candidates\":[{\"content\":{\"parts\":[{\"text\":\"{\\\"i\\\":1,\\\"t\\\":\\\"世界\\\"}]\"}]}}],\"usageMetadata\":{\"promptTokenCount\":20,\"candidatesTokenCount\":12,\"totalTokenCount\":32}}\n\n";

        using var http = new HttpClient(new StubHandler(_ => new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
        }));
        var translator = new GeminiTextBatchTranslator(http, () => new GeminiOptions { ApiKey = "k", Model = "gemini-2.5-flash-lite" });

        var translated = new List<TextBatchTranslation>();
        TokenUsage? usage = null;
        await foreach (var update in translator.TranslateBatchAsync([new(0, "Hello"), new(1, "World")], "简体中文"))
        {
            if (update is TextItemTranslated t) translated.Add(t.Item);
            else if (update is TextBatchCompleted c) usage = c.Usage;
        }

        Assert.Equal(2, translated.Count);
        Assert.Equal("你好", translated[0].Translation);
        Assert.Equal("世界", translated[1].Translation);
        Assert.Equal(32, usage?.TotalTokens);
    }

    [Fact]
    public async Task OpenAiCompatibleTextTranslator_StreamsSseAndParsesUsage()
    {
        Uri? uri = null;
        string? auth = null;
        const string sse =
            "data: {\"choices\":[{\"delta\":{\"content\":\"[{\\\"i\\\":0,\\\"t\\\":\\\"设置\\\"}\"}}]}\n\n" +
            "data: {\"choices\":[{\"delta\":{\"content\":\",{\\\"i\\\":1,\\\"t\\\":\\\"保存\\\"}]\"}}],\"usage\":{\"prompt_tokens\":30,\"completion_tokens\":10,\"total_tokens\":40}}\n\n" +
            "data: [DONE]\n\n";

        using var http = new HttpClient(new StubHandler(req =>
        {
            uri = req.RequestUri;
            auth = req.Headers.Authorization?.ToString();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(sse, Encoding.UTF8, "text/event-stream"),
            };
        }));

        var translator = new OpenAiCompatibleTextTranslator(http, () => new OpenAiTextOptions
        {
            BaseUrl = "https://api.deepseek.com/v1",
            ApiKey = "sk-test",
            Model = "deepseek-chat",
        });

        var items = new List<TextBatchTranslation>();
        TokenUsage? usage = null;
        await foreach (var update in translator.TranslateBatchAsync([new(0, "Settings"), new(1, "Save")], "简体中文"))
        {
            if (update is TextItemTranslated t) items.Add(t.Item);
            else if (update is TextBatchCompleted c) usage = c.Usage;
        }

        Assert.Equal("https://api.deepseek.com/v1/chat/completions", uri?.ToString());
        Assert.Equal("Bearer sk-test", auth);
        Assert.Equal(2, items.Count);
        Assert.Equal("设置", items[0].Translation);
        Assert.Equal("保存", items[1].Translation);
        Assert.Equal(40, usage?.TotalTokens);
    }

    [Fact]
    public void SettingsStore_ProtectsAndClonesOpenAiApiKey()
    {
        var tmpFile = Path.Combine(Path.GetTempPath(), $"pintrans-openai-test-{Guid.NewGuid():N}.json");
        try
        {
            var store = new SettingsStore(tmpFile, new PrefixProtector());
            var settings = new AppSettings();
            settings.Translation.DefaultMode = TranslationMode.OcrText;
            settings.Translation.MaxConcurrency = 4;
            settings.Translation.TextBackend = TextTranslationBackend.OpenAiCompatible;
            settings.Translation.OpenAiApiKey = "sk-deepseek-123";

            var clone = settings.DeepClone();
            Assert.Equal("sk-deepseek-123", clone.Translation.OpenAiApiKey);
            Assert.Equal(4, clone.Translation.MaxConcurrency);

            store.Save(settings);
            var json = File.ReadAllText(tmpFile);
            Assert.DoesNotContain("\"openAiApiKey\":", json);
            Assert.Contains("ENC:sk-deepseek-123", json);

            var loaded = store.Load();
            Assert.Equal("sk-deepseek-123", loaded.Translation.OpenAiApiKey);
            Assert.Equal(TextTranslationBackend.OpenAiCompatible, loaded.Translation.TextBackend);
        }
        finally
        {
            if (File.Exists(tmpFile)) File.Delete(tmpFile);
        }
    }

    private static OcrLineResult MakeLine(string text, PixelRect bounds)
        => new(text, bounds, [new OcrWordBox(text, bounds)]);

    private sealed class StubHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }

    private sealed class PrefixProtector : ISecretProtector
    {
        public string Protect(string plainText) => "ENC:" + plainText;
        public string Unprotect(string protectedText) => protectedText.StartsWith("ENC:") ? protectedText[4..] : protectedText;
    }
}
