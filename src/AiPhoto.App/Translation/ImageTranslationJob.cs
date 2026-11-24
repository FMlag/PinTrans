using System.Runtime.CompilerServices;
using System.Threading.Channels;
using System.Windows.Media.Imaging;
using AiPhoto.App.Imaging;
using AiPhoto.Core.Imaging;
using AiPhoto.Core.Settings;
using AiPhoto.Core.Stitching;
using AiPhoto.Core.Translation;

namespace AiPhoto.App.Translation;

/// <summary>
/// Prepares an image for the multimodal translator (down-scaling, fast JPEG encoding, splitting very tall
/// images with concurrent streaming) and maps the returned boxes back to original image pixels.
/// </summary>
public sealed class ImageTranslationJob
{
    private readonly IImageTranslator _translator;
    private readonly TranslationSettings _settings;
    private readonly object _usageGate = new();

    public ImageTranslationJob(IImageTranslator translator, TranslationSettings settings)
    {
        _translator = translator;
        _settings = settings;
    }

    public TokenUsage? TotalUsage { get; private set; }

    /// <summary>Streams translated blocks whose bounds are in pixels of <paramref name="image"/>.</summary>
    public async IAsyncEnumerable<TranslationBlock> RunAsync(Bgra32Image image, [EnumeratorCancellation] CancellationToken ct)
    {
        var chunkHeight = LongImageSplitter.SuggestChunkHeight(image.Width);
        var chunks = image.Height > chunkHeight * 1.3
            ? LongImageSplitter.Split(image, chunkHeight)
            : [image.Bounds];

        var maxConcurrency = Math.Clamp(_settings.MaxConcurrency, 1, 6);

        if (chunks.Count == 1 || maxConcurrency == 1)
        {
            foreach (var chunk in chunks)
            {
                ct.ThrowIfCancellationRequested();
                await foreach (var block in TranslateChunkAsync(image, chunk, isSingleChunk: chunks.Count == 1, ct).ConfigureAwait(true))
                {
                    yield return block;
                }
            }
            yield break;
        }

        // Concurrent multi-chunk streaming for tall/long screenshots: up to MaxConcurrency chunks run in parallel
        // while blocks stream directly to the UI as soon as any chunk produces output.
        var channel = Channel.CreateUnbounded<TranslationBlock>(new UnboundedChannelOptions { SingleReader = true });
        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var gate = new SemaphoreSlim(maxConcurrency, maxConcurrency);

        var producerTask = Task.Run(async () =>
        {
            try
            {
                var workers = chunks.Select(async chunk =>
                {
                    await gate.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                    try
                    {
                        await foreach (var block in TranslateChunkAsync(image, chunk, isSingleChunk: false, linkedCts.Token).ConfigureAwait(false))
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

    private async IAsyncEnumerable<TranslationBlock> TranslateChunkAsync(
        Bgra32Image image,
        PixelRect chunk,
        bool isSingleChunk,
        [EnumeratorCancellation] CancellationToken ct)
    {
        var part = isSingleChunk ? image : image.Crop(chunk);
        var upload = part.DownscaleToFit(Math.Max(256, _settings.MaxImageEdge));
        var (bytes, mime) = await Task.Run(() => Encode(upload), ct).ConfigureAwait(false);

        var request = new TranslationRequest(bytes, mime, upload.Width, upload.Height, _settings.TargetLanguage);
        var sx = (double)part.Width / upload.Width;
        var sy = (double)part.Height / upload.Height;

        await foreach (var update in _translator.TranslateAsync(request, ct).ConfigureAwait(false))
        {
            switch (update)
            {
                case BlockTranslated { Block: var block }:
                    yield return block with { Bounds = MapBack(block.Bounds, sx, sy, chunk.Y, image) };
                    break;
                case TranslationCompleted { Usage: { } usage }:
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

    private static PixelRect? MapBack(PixelRect? bounds, double sx, double sy, int offsetY, Bgra32Image image)
    {
        if (bounds is not { } b) return null;
        var r = PixelRect.FromLTRB(
            (int)Math.Floor(b.X * sx), (int)Math.Floor(b.Y * sy) + offsetY,
            (int)Math.Ceiling(b.Right * sx), (int)Math.Ceiling(b.Bottom * sy) + offsetY);
        r = r.Intersect(image.Bounds);
        return r.IsEmpty ? null : r;
    }

    /// <summary>
    /// Tiny crops stay lossless PNG; normal and large screenshots use high-quality JPEG (Q86) to shrink
    /// upload payload by 5–10× and significantly cut upload latency over proxies while keeping text crisp.
    /// </summary>
    private static (byte[] Bytes, string Mime) Encode(Bgra32Image image)
    {
        var bitmap = image.ToBitmapSource();
        if ((long)image.Width * image.Height <= 200_000) return (WpfImaging.EncodePng(bitmap), "image/png");

        var encoder = new JpegBitmapEncoder { QualityLevel = 86 };
        encoder.Frames.Add(BitmapFrame.Create(new FormatConvertedBitmap(bitmap, System.Windows.Media.PixelFormats.Bgr24, null, 0)));
        using var ms = new System.IO.MemoryStream();
        encoder.Save(ms);
        return (ms.ToArray(), "image/jpeg");
    }
}
