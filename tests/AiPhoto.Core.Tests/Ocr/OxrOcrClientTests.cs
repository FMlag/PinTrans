using System.Net;
using System.Text;
using AiPhoto.Core.Imaging;
using AiPhoto.Core.Ocr;
using AiPhoto.Core.Settings;

namespace AiPhoto.Core.Tests.Ocr;

public sealed class OxrOcrClientTests
{
    [Fact]
    public void BuildSyncEndpoint_NormalizesTrailingSlashAndSuffix()
    {
        Assert.Equal("https://free-oxr.somark.cn/api/v1/parse/sync", OxrOcrClient.BuildSyncEndpoint("https://free-oxr.somark.cn/api/v1/"));
        Assert.Equal("https://free-oxr.somark.ai/api/v1/parse/sync", OxrOcrClient.BuildSyncEndpoint("https://free-oxr.somark.ai/api/v1"));
        Assert.Equal("http://localhost:8000/v1/parse/sync", OxrOcrClient.BuildSyncEndpoint("http://localhost:8000/v1/parse/sync"));
        Assert.Equal("https://free-oxr.somark.cn/api/v1/parse/sync", OxrOcrClient.BuildSyncEndpoint(""));
    }

    [Fact]
    public void ParseResponseJson_ParsesMarkdownAndScalesBlockCoordinates()
    {
        const string json = """
            {
              "code": 0,
              "message": "任务成功",
              "warnings": [],
              "data": {
                "task_id": "abc123",
                "error": null,
                "metadata": { "file_type": ".png", "page_num": 1, "processing_time_ms": 142 },
                "result": {
                  "outputs": {
                    "markdown": "# Heading\n\n$$E = mc^2$$\n\n| A | B |\n|---|---|\n| 1 | 2 |",
                    "json": {
                      "pages": [
                        {
                          "page_num": 0,
                          "page_size": { "w": 400, "h": 200 },
                          "blocks": [
                            { "idx": 0, "type": "Title", "bbox": [10, 10, 200, 40], "content": "Heading", "format": "text" },
                            { "idx": 1, "type": "Formula", "bbox": [20, 60, 180, 110], "content": "E = mc^2", "format": "latex" },
                            { "idx": 2, "type": "Picture", "bbox": [0, 0, 50, 50], "content": "", "format": "text" },
                            { "idx": 3, "type": "Table", "bbox": [20, 120, 380, 190], "content": "| A | B |\n|---|---|\n| 1 | 2 |", "format": "markdown" }
                          ]
                        }
                      ]
                    }
                  }
                }
              }
            }
            """;

        // Image is 800x400 while page_size is 400x200 => coordinates scale by 2x.
        var parsed = OxrOcrClient.ParseResponseJson(json, imageWidth: 800, imageHeight: 400);

        Assert.Equal(142, parsed.ProcessingTimeMs);
        Assert.Contains("$$E = mc^2$$", parsed.FullText);
        Assert.Equal(3, parsed.Blocks.Count); // empty Picture block is skipped
        Assert.Equal("Heading", parsed.Blocks[0].Text);
        Assert.Equal(new PixelRect(20, 20, 380, 60), parsed.Blocks[0].Bounds);
        Assert.Equal("E = mc^2", parsed.Blocks[1].Text);
        Assert.Equal(new PixelRect(40, 120, 320, 100), parsed.Blocks[1].Bounds);
        Assert.Contains("| A | B |", parsed.Blocks[2].Text);
    }

    [Fact]
    public void ParseResponseJson_FallsBackToBlocksWhenMarkdownIsEmpty()
    {
        const string json = """
            {
              "code": 0,
              "message": "ok",
              "data": {
                "result": {
                  "outputs": {
                    "markdown": "",
                    "json": {
                      "pages": [
                        {
                          "page_size": { "w": 300, "h": 100 },
                          "blocks": [
                            { "idx": 0, "type": "Text", "bbox": [5, 5, 100, 30], "content": "Line One", "format": "text" },
                            { "idx": 1, "type": "Text", "bbox": [5, 40, 120, 70], "content": "Line Two", "format": "text" }
                          ]
                        }
                      ]
                    }
                  }
                }
              }
            }
            """;

        var parsed = OxrOcrClient.ParseResponseJson(json, 300, 100);
        Assert.Equal("Line One\n\nLine Two", parsed.FullText);
        Assert.Equal(2, parsed.Blocks.Count);
    }

    [Fact]
    public void ParseResponseJson_NonZeroCode_ThrowsOxrException()
    {
        const string json = """{ "code": 1133, "message": "rate limit exceeded", "data": null }""";
        var ex = Assert.Throws<OxrException>(() => OxrOcrClient.ParseResponseJson(json, 100, 100));
        Assert.Contains("rate limit exceeded", ex.Message);
    }

    [Fact]
    public async Task ParseAsync_SendsMultipartPayloadWithDummyKeyAndMarkdownTableFormat()
    {
        Uri? capturedUri = null;
        string? capturedBody = null;
        var handler = new StubHttpMessageHandler(async req =>
        {
            capturedUri = req.RequestUri;
            capturedBody = await req.Content!.ReadAsStringAsync();
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"code":0,"message":"ok","data":{"metadata":{"processing_time_ms":30},"result":{"outputs":{"markdown":"hello","json":{"pages":[{"page_size":{"w":100,"h":50},"blocks":[{"idx":0,"type":"Text","bbox":[0,0,50,20],"content":"hello","format":"text"}]}]}}}}}""",
                    Encoding.UTF8,
                    "application/json"),
            };
        });

        using var http = new HttpClient(handler);
        var client = new OxrOcrClient(http, () => new OxrOptions
        {
            BaseUrl = OxrOptions.DefaultChinaBaseUrl,
            ApiKey = "",
            TableFormat = OxrTableFormat.Markdown,
        });

        var result = await client.ParseAsync([0x89, 0x50, 0x4E, 0x47], 100, 50);

        Assert.Equal("https://free-oxr.somark.cn/api/v1/parse/sync", capturedUri?.ToString());
        Assert.NotNull(capturedBody);
        Assert.Contains("name=api_key", capturedBody.Replace("\"", ""));
        Assert.Contains("dummy", capturedBody);
        Assert.Contains("\"table\":\"markdown\"", capturedBody);
        Assert.Contains("\"keep_header_footer\":true", capturedBody);
        Assert.Equal("hello", result.FullText);
        Assert.Single(result.Blocks);
    }

    [Fact]
    public void SettingsStore_ProtectsAndDeepClonesOxrApiKey()
    {
        var tmpFile = Path.Combine(Path.GetTempPath(), $"pintrans-oxr-test-{Guid.NewGuid():N}.json");
        try
        {
            var store = new SettingsStore(tmpFile, new PrefixProtector());
            var settings = new AppSettings();
            settings.General.OxrBaseUrl = OxrOptions.DefaultGlobalBaseUrl;
            settings.General.OxrApiKey = "secret-oxr-key";
            settings.General.OxrTableFormat = OxrTableFormat.Html;

            var cloned = settings.DeepClone();
            Assert.Equal("secret-oxr-key", cloned.General.OxrApiKey);
            Assert.Equal(OxrOptions.DefaultGlobalBaseUrl, cloned.General.OxrBaseUrl);
            Assert.Equal(OxrTableFormat.Html, cloned.General.OxrTableFormat);

            store.Save(settings);
            var diskJson = File.ReadAllText(tmpFile);
            Assert.DoesNotContain("\"oxrApiKey\":", diskJson);
            Assert.Contains("ENC:secret-oxr-key", diskJson);

            var loaded = store.Load();
            Assert.Equal("secret-oxr-key", loaded.General.OxrApiKey);
            Assert.Equal(OxrOptions.DefaultGlobalBaseUrl, loaded.General.OxrBaseUrl);
            Assert.Equal(OxrTableFormat.Html, loaded.General.OxrTableFormat);
        }
        finally
        {
            if (File.Exists(tmpFile)) File.Delete(tmpFile);
        }
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => responder(request);
    }

    private sealed class PrefixProtector : ISecretProtector
    {
        public string Protect(string plainText) => "ENC:" + plainText;
        public string Unprotect(string protectedText) => protectedText.StartsWith("ENC:") ? protectedText[4..] : protectedText;
    }
}
