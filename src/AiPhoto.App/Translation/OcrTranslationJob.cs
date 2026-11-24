using System.Runtime.CompilerServices;
using System.Threading.Channels;
using AiPhoto.App.Ocr;
using AiPhoto.Core.Imaging;
using AiPhoto.Core.Settings;
using AiPhoto.Core.Translation;

namespace AiPhoto.App.Translation;

/// <summary>
/// Fast two-stage translation pipeline: runs local offline OCR (~100 ms) to obtain pixel-exact boxes and
/// paragraph blocks, then translates only pure text via Gemini or an OpenAI-compatible model (with concurrent
/// batching for dense screenshots).
/// </summary>
public sealed class OcrTranslationJob
{
    private readonly ITextBatchTranslator _translator;
    private readonly TranslationSettings _settings;
    private readonly object _usageGate = new();

    public OcrTranslationJob(ITextBatchTranslator translator, TranslationSettings settings)
    {
        _translator = translator;
        _settings = settings;
    }

    public TokenUsage? TotalUsage { get; private set; }
    public int OcrBlockCount { get; private set; }

    public async IAsyncEnumerable<TranslationBlock> RunAsync(
        Bgra32Image image,
        Action<int>? onOcrCompleted = null,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var ocr = await WindowsOfflineOcrService.RecognizeAsync(image, ct).ConfigureAwait(true);
        var blocks = OcrBlockGrouper.GroupLines(ocr.Lines);
        OcrBlockCount = blocks.Count;
        onOcrCompleted?.Invoke(blocks.Count);
        if (blocks.Count == 0) yield break;

        var maxConcurrency = Math.Clamp(_settings.MaxConcurrency, 1, 6);
        var batches = OcrBlockGrouper.PartitionBatches(blocks, maxConcurrency);

        if (batches.Count == 1)
        {
            await foreach (var translated in TranslateBatchAsync(batches[0], blocks, ct).ConfigureAwait(true))
            {
                yield return translated;
            }
            yield break;
        }

        var channel = Channel.CreateUnbounded<TranslationBlock>(new UnboundedChannelOptions { SingleReader = true });
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var gate = new SemaphoreSlim(maxConcurrency, maxConcurrency);

        var producerTask = Task.Run(async () =>
        {
            try
            {
                var workers = batches.Select(async batch =>
                {
                    await gate.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                    try
                    {
                        await foreach (var block in TranslateBatchAsync(batch, blocks, linkedCts.Token).ConfigureAwait(false))
                        {
                            await channel.Writer.WriteAsync(block, linkedCts.Token).ConfigureAwait(false);
                        }
                    }
                    catch
                    {
                        await linkedCts.CancelAsync().ConfigureAwait(false);
                        throw;
                    }
                    finally
                    {
                        gate.Release();
                    }
                }).ToArray();

                await Task.WhenAll(workers).ConfigureAwait(false);
                channel.Writer.TryComplete();
            }
            catch (Exception ex)
            {
                channel.Writer.TryComplete(ex);
            }
        }, CancellationToken.None);

        await foreach (var block in channel.Reader.ReadAllAsync(ct).ConfigureAwait(true))
        {
            yield return block;
        }

        await producerTask.ConfigureAwait(true);
    }

    private async IAsyncEnumerable<TranslationBlock> TranslateBatchAsync(
        IReadOnlyList<(int Index, OcrTextBlock Block)> batch,
        IReadOnlyList<OcrTextBlock> allBlocks,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var items = batch.Select(x => new TextBatchItem(x.Index, x.Block.SourceText)).ToList();
        var allowedIndices = new HashSet<int>(batch.Select(x => x.Index));

        await foreach (var update in _translator.TranslateBatchAsync(items, _settings.TargetLanguage, ct).ConfigureAwait(false))
        {
            switch (update)
            {
                case TextItemTranslated { Item: var t } when allowedIndices.Contains(t.Index) && t.Index >= 0 && t.Index < allBlocks.Count:
                    var src = allBlocks[t.Index];
                    yield return new TranslationBlock(src.Bounds, src.SourceText, t.Translation);
                    break;
                case TextBatchCompleted { Usage: { } usage }:
                    AddUsage(usage);
                    break;
            }
        }
    }

    private void AddUsage(TokenUsage usage)
    {
        lock (_usageGate)
        {
            TotalUsage = TotalUsage is null
                ? usage
                : new TokenUsage(
                    TotalUsage.PromptTokens + usage.PromptTokens,
                    TotalUsage.OutputTokens + usage.OutputTokens,
                    TotalUsage.ThinkingTokens + usage.ThinkingTokens,
                    TotalUsage.TotalTokens + usage.TotalTokens);
        }
    }
}
