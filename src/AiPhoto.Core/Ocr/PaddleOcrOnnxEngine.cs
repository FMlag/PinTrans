using System.Text;
using AiPhoto.Core.Imaging;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;

namespace AiPhoto.Core.Ocr;

/// <summary>
/// Selectable offline neural OCR model tiers (ranging from lightweight mobile models to full server-grade models).
/// </summary>
public enum OcrModelVariant
{
    PpOcrV4Mobile = 0,
    PpOcrV5Mobile = 1,
    PpOcrV4Server = 2,
    PpOcrV5Server = 3,
}

public sealed record OcrModelSpec(
    OcrModelVariant Variant,
    string Subfolder,
    string DisplayName,
    string ShortName,
    string SizeText,
    string DetFileName,
    long DetMinBytes,
    string RecFileName,
    long RecMinBytes,
    string? DictFileName,
    long DictMinBytes,
    IReadOnlyList<string> MirrorBaseUrls);

/// <summary>
/// Manages discovery and on-demand downloading of multi-tier PP-OCRv4 / PP-OCRv5 ONNX detection and recognition models.
/// </summary>
public static class PaddleOcrModelManager
{
    public const string DetModelFileName = "ch_PP-OCRv4_det_infer.onnx";
    public const string RecModelFileName = "ch_PP-OCRv4_rec_infer.onnx";

    private static readonly string[] V4Mirrors =
    [
        "https://huggingface.co/SWHL/RapidOCR/resolve/main/PP-OCRv4",
        "https://hf-mirror.com/SWHL/RapidOCR/resolve/main/PP-OCRv4",
    ];

    private static readonly string[] V5Mirrors =
    [
        "https://huggingface.co/bukuroo/PPOCRv5-ONNX/resolve/main",
        "https://hf-mirror.com/bukuroo/PPOCRv5-ONNX/resolve/main",
    ];

    private static readonly IReadOnlyDictionary<OcrModelVariant, OcrModelSpec> Specs =
        new Dictionary<OcrModelVariant, OcrModelSpec>
        {
            [OcrModelVariant.PpOcrV4Mobile] = new(
                OcrModelVariant.PpOcrV4Mobile,
                Subfolder: "ppocrv4-mobile",
                DisplayName: "PP-OCRv4 Mobile · 轻量极速版 (~15.6 MB，中英高速)",
                ShortName: "PP-OCRv4 Mobile (轻量版)",
                SizeText: "~15.6 MB",
                DetFileName: "ch_PP-OCRv4_det_infer.onnx",
                DetMinBytes: 1_000_000,
                RecFileName: "ch_PP-OCRv4_rec_infer.onnx",
                RecMinBytes: 2_000_000,
                DictFileName: null,
                DictMinBytes: 0,
                MirrorBaseUrls: V4Mirrors),

            [OcrModelVariant.PpOcrV5Mobile] = new(
                OcrModelVariant.PpOcrV5Mobile,
                Subfolder: "ppocrv5-mobile",
                DisplayName: "PP-OCRv5 Mobile · 新一代多语均衡版 (~21.2 MB，简/繁/英/日/生僻字，推荐)",
                ShortName: "PP-OCRv5 Mobile (多语均衡版)",
                SizeText: "~21.2 MB",
                DetFileName: "ppocrv5-mobile-det.onnx",
                DetMinBytes: 1_000_000,
                RecFileName: "ppocrv5-mobile-rec.onnx",
                RecMinBytes: 5_000_000,
                DictFileName: "ppocrv5_dict.txt",
                DictMinBytes: 20_000,
                MirrorBaseUrls: V5Mirrors),

            [OcrModelVariant.PpOcrV4Server] = new(
                OcrModelVariant.PpOcrV4Server,
                Subfolder: "ppocrv4-server",
                DisplayName: "PP-OCRv4 Server · 服务端高精度版 (~194 MB，ResNet50+SVTR)",
                ShortName: "PP-OCRv4 Server (高精度版)",
                SizeText: "~194 MB",
                DetFileName: "ch_PP-OCRv4_det_server_infer.onnx",
                DetMinBytes: 20_000_000,
                RecFileName: "ch_PP-OCRv4_rec_server_infer.onnx",
                RecMinBytes: 20_000_000,
                DictFileName: null,
                DictMinBytes: 0,
                MirrorBaseUrls: V4Mirrors),

            [OcrModelVariant.PpOcrV5Server] = new(
                OcrModelVariant.PpOcrV5Server,
                Subfolder: "ppocrv5-server",
                DisplayName: "PP-OCRv5 Server · 旗舰高精度大模型 (~164 MB，简/繁/英/日/手写/小字最高精度)",
                ShortName: "PP-OCRv5 Server (旗舰大模型)",
                SizeText: "~164 MB",
                DetFileName: "ppocrv5-server-det.onnx",
                DetMinBytes: 20_000_000,
                RecFileName: "ppocrv5-server-rec.onnx",
                RecMinBytes: 20_000_000,
                DictFileName: "ppocrv5_dict.txt",
                DictMinBytes: 20_000,
                MirrorBaseUrls: V5Mirrors),
        };

    private static readonly OcrModelVariant[] FallbackOrder =
    [
        OcrModelVariant.PpOcrV5Server,
        OcrModelVariant.PpOcrV4Server,
        OcrModelVariant.PpOcrV5Mobile,
        OcrModelVariant.PpOcrV4Mobile,
    ];

    public static OcrModelSpec GetSpec(OcrModelVariant variant)
        => Specs.TryGetValue(variant, out var spec) ? spec : Specs[OcrModelVariant.PpOcrV5Mobile];

    public static IReadOnlyList<OcrModelSpec> AllSpecs => FallbackOrder.Select(v => Specs[v]).ToList();

    /// <summary>
    /// Resolves paths for a specific <paramref name="variant"/> inside <paramref name="modelsRootDir"/>
    /// (plus legacy <c>ppocrv4</c> folder compatibility).
    /// </summary>
    public static bool TryResolveVariantPaths(
        OcrModelVariant variant,
        string? modelsRootDir,
        out string detPath,
        out string recPath,
        out string? dictPath)
    {
        var spec = GetSpec(variant);
        var candidateDirs = new List<string>(6);

        if (!string.IsNullOrWhiteSpace(modelsRootDir))
        {
            candidateDirs.Add(Path.Combine(modelsRootDir, spec.Subfolder));
            if (variant == OcrModelVariant.PpOcrV4Mobile)
            {
                candidateDirs.Add(Path.Combine(modelsRootDir, "ppocrv4"));
            }
            candidateDirs.Add(modelsRootDir);
        }

        var baseDir = AppContext.BaseDirectory;
        if (!string.IsNullOrWhiteSpace(baseDir))
        {
            candidateDirs.Add(Path.Combine(baseDir, "models", spec.Subfolder));
            if (variant == OcrModelVariant.PpOcrV4Mobile)
            {
                candidateDirs.Add(Path.Combine(baseDir, "models", "ppocrv4"));
            }
            candidateDirs.Add(Path.Combine(baseDir, "models"));
        }

        foreach (var dir in candidateDirs)
        {
            var d = Path.Combine(dir, spec.DetFileName);
            var r = Path.Combine(dir, spec.RecFileName);
            if (!IsValidModelFile(d, spec.DetMinBytes) || !IsValidModelFile(r, spec.RecMinBytes))
                continue;

            string? dict = null;
            if (spec.DictFileName is not null)
            {
                dict = Path.Combine(dir, spec.DictFileName);
                if (!IsValidModelFile(dict, spec.DictMinBytes))
                    continue;
            }

            detPath = d;
            recPath = r;
            dictPath = dict;
            return true;
        }

        detPath = "";
        recPath = "";
        dictPath = null;
        return false;
    }

    /// <summary>
    /// Resolves the user's preferred model variant first; if not yet downloaded, falls back to any already-downloaded
    /// offline OCR model variant in <paramref name="modelsRootDir"/>.
    /// </summary>
    public static bool TryResolveBestAvailable(
        OcrModelVariant preferred,
        string? modelsRootDir,
        out OcrModelVariant resolvedVariant,
        out string detPath,
        out string recPath,
        out string? dictPath)
    {
        if (TryResolveVariantPaths(preferred, modelsRootDir, out detPath, out recPath, out dictPath))
        {
            resolvedVariant = preferred;
            return true;
        }

        foreach (var candidate in FallbackOrder)
        {
            if (candidate == preferred) continue;
            if (TryResolveVariantPaths(candidate, modelsRootDir, out detPath, out recPath, out dictPath))
            {
                resolvedVariant = candidate;
                return true;
            }
        }

        resolvedVariant = preferred;
        detPath = "";
        recPath = "";
        dictPath = null;
        return false;
    }

    /// <summary>
    /// Backward-compatible overload that searches for any valid offline OCR model in <paramref name="userModelsRootDir"/>.
    /// </summary>
    public static bool TryResolveModelPaths(string? userModelsRootDir, out string detPath, out string recPath)
        => TryResolveBestAvailable(OcrModelVariant.PpOcrV4Mobile, userModelsRootDir, out _, out detPath, out recPath, out _);

    public static bool IsValidModelFile(string path, long minBytes = 1_000_000)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists && info.Length >= minBytes;
        }
        catch
        {
            return false;
        }
    }

    public static string GetVariantDirectory(string modelsRootDir, OcrModelVariant variant)
        => Path.Combine(modelsRootDir, GetSpec(variant).Subfolder);

    public static async Task DownloadVariantAsync(
        HttpClient http,
        OcrModelVariant variant,
        string modelsRootDir,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(http);
        var spec = GetSpec(variant);
        var targetDirectory = GetVariantDirectory(modelsRootDir, variant);
        Directory.CreateDirectory(targetDirectory);

        if (spec.DictFileName is not null)
        {
            var dictTarget = Path.Combine(targetDirectory, spec.DictFileName);
            if (!IsValidModelFile(dictTarget, spec.DictMinBytes))
            {
                progress?.Report($"正在下载 {spec.ShortName} 字符集字典…");
                await DownloadFileWithFallbackAsync(http, spec.MirrorBaseUrls, spec.DictFileName, dictTarget, progress, "字符集字典", cancellationToken).ConfigureAwait(false);
            }
        }

        var detTarget = Path.Combine(targetDirectory, spec.DetFileName);
        if (!IsValidModelFile(detTarget, spec.DetMinBytes))
        {
            progress?.Report($"正在下载 {spec.ShortName} 文本检测模型…");
            await DownloadFileWithFallbackAsync(http, spec.MirrorBaseUrls, spec.DetFileName, detTarget, progress, $"{spec.ShortName} 检测模型", cancellationToken).ConfigureAwait(false);
        }

        var recTarget = Path.Combine(targetDirectory, spec.RecFileName);
        if (!IsValidModelFile(recTarget, spec.RecMinBytes))
        {
            progress?.Report($"正在下载 {spec.ShortName} 文本识别模型…");
            await DownloadFileWithFallbackAsync(http, spec.MirrorBaseUrls, spec.RecFileName, recTarget, progress, $"{spec.ShortName} 识别模型", cancellationToken).ConfigureAwait(false);
        }

        progress?.Report($"{spec.ShortName} 离线模型已就绪（储存路径：{targetDirectory}）。");
    }

    public static Task DownloadModelsAsync(
        HttpClient http,
        string targetDirectory,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
        => DownloadVariantAsync(http, OcrModelVariant.PpOcrV4Mobile, targetDirectory, progress, cancellationToken);

    private static async Task DownloadFileWithFallbackAsync(
        HttpClient http,
        IReadOnlyList<string> mirrorBaseUrls,
        string fileName,
        string destinationPath,
        IProgress<string>? progress,
        string label,
        CancellationToken ct)
    {
        Exception? lastError = null;
        var tmpPath = destinationPath + ".tmp";

        foreach (var baseUrl in mirrorBaseUrls)
        {
            var url = $"{baseUrl}/{fileName}";
            try
            {
                using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                var totalBytes = response.Content.Headers.ContentLength;

                await using (var networkStream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
                await using (var fs = new FileStream(tmpPath, FileMode.Create, FileAccess.Write, FileShare.None, 65536, useAsync: true))
                {
                    var buffer = new byte[65536];
                    long downloaded = 0;
                    var lastReportTick = 0L;
                    int read;
                    while ((read = await networkStream.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
                    {
                        await fs.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                        downloaded += read;
                        var now = Environment.TickCount64;
                        if (progress is not null && now - lastReportTick >= 200)
                        {
                            lastReportTick = now;
                            var mb = downloaded / (1024.0 * 1024.0);
                            if (totalBytes is > 0)
                            {
                                var totalMb = totalBytes.Value / (1024.0 * 1024.0);
                                var pct = (int)Math.Clamp(downloaded * 100L / totalBytes.Value, 0, 100);
                                progress.Report($"正在下载 {label}：{mb:F1} / {totalMb:F1} MB ({pct}%)…");
                            }
                            else
                            {
                                progress.Report($"正在下载 {label}：已下载 {mb:F1} MB…");
                            }
                        }
                    }
                }
                File.Move(tmpPath, destinationPath, overwrite: true);
                return;
            }
            catch (OperationCanceledException)
            {
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
                throw;
            }
            catch (Exception ex)
            {
                lastError = ex;
                try { if (File.Exists(tmpPath)) File.Delete(tmpPath); } catch { }
            }
        }

        throw new InvalidOperationException($"下载离线 OCR 模型 {fileName} 失败：{lastError?.Message}", lastError);
    }
}

/// <summary>
/// High-accuracy local neural offline OCR engine powered by PaddleOCR PP-OCRv4 / PP-OCRv5 ONNX
/// (<c>DBNet</c> text detector + <c>SVTR</c> text recognizer via <see cref="Microsoft.ML.OnnxRuntime"/>).
/// </summary>
public sealed class PaddleOcrOnnxEngine : IDisposable
{
    private const int DetMaxSideLen = 960;
    private const float DetBinThreshold = 0.30f;
    private const float DetBoxThreshold = 0.48f;
    private const float DetUnclipRatio = 1.65f;
    private const int RecImageHeight = 48;
    private const float RecMinScore = 0.45f;

    private readonly InferenceSession _detSession;
    private readonly InferenceSession _recSession;
    private readonly string _detInputName;
    private readonly string _recInputName;
    private readonly string[] _dictionary;
    private readonly object _gate = new();
    private bool _disposed;

    public PaddleOcrOnnxEngine(string detModelPath, string recModelPath, string? dictPath = null)
    {
        var options = new SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
            IntraOpNumThreads = Math.Clamp(Environment.ProcessorCount / 2, 1, 4),
            InterOpNumThreads = 1,
        };

        _detSession = new InferenceSession(detModelPath, options);
        _recSession = new InferenceSession(recModelPath, options);
        _detInputName = _detSession.InputMetadata.Keys.First();
        _recInputName = _recSession.InputMetadata.Keys.First();
        _dictionary = LoadDictionary(_recSession, dictPath, recModelPath);
    }

    private static string[] LoadDictionary(InferenceSession recSession, string? dictPath, string recModelPath)
    {
        if (!string.IsNullOrWhiteSpace(dictPath) && File.Exists(dictPath))
        {
            return File.ReadAllLines(dictPath, Encoding.UTF8)
                .Where(l => l.Length > 0)
                .ToArray();
        }

        if (recSession.ModelMetadata.CustomMetadataMap.TryGetValue("character", out var raw) &&
            !string.IsNullOrEmpty(raw))
        {
            return raw.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries);
        }

        var dir = Path.GetDirectoryName(recModelPath);
        if (!string.IsNullOrEmpty(dir))
        {
            var sidecar = Path.Combine(dir, "ppocrv5_dict.txt");
            if (File.Exists(sidecar))
            {
                return File.ReadAllLines(sidecar, Encoding.UTF8)
                    .Where(l => l.Length > 0)
                    .ToArray();
            }
        }

        throw new InvalidOperationException("OCR 识别模型缺少字符集元数据或字典文件 (ppocrv5_dict.txt)。");
    }

    /// <summary>
    /// Runs full PP-OCRv4 detection + recognition + XY-Cut reading-order layout analysis on <paramref name="image"/>.
    /// </summary>
    public IReadOnlyList<OcrLineResult> RecognizeLines(Bgra32Image image, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(image);
        if (image.Width < 4 || image.Height < 4) return [];

        lock (_gate)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            cancellationToken.ThrowIfCancellationRequested();

            var boxes = DetectTextBoxes(image);
            if (boxes.Count == 0)
            {
                // Tight single-line crop fallback: if the user selected a small single line directly, recognize the whole crop.
                if (image.Height <= 80 && image.Width >= image.Height)
                {
                    boxes.Add(image.Bounds);
                }
                else
                {
                    return [];
                }
            }

            var results = new List<OcrLineResult>(boxes.Count);
            foreach (var box in boxes)
            {
                cancellationToken.ThrowIfCancellationRequested();
                if (box.Width < 6 || box.Height < 6) continue;

                var lineResult = RecognizeSingleLine(image, box);
                if (lineResult is not null)
                {
                    results.Add(lineResult);
                }
            }

            return OcrLayoutAnalyzer.SortLinesInReadingOrder(results);
        }
    }

    // ------------------------------------------------------------------ Stage 1: DBNet Text Detection

    private List<PixelRect> DetectTextBoxes(Bgra32Image source)
    {
        // Pad perimeter so characters touching the crop boundary have room for DBNet unclipping.
        const int pad = 16;
        var borderColor = SampleBorderColor(source);
        var paddedW = source.Width + pad * 2;
        var paddedH = source.Height + pad * 2;
        var padded = new Bgra32Image(paddedW, paddedH);
        FillColor(padded, borderColor);
        padded.Blit(source, pad, pad);

        // Compute target dimensions (multiples of 32). Upscale small crops up to 2x so small 12px glyphs have strong DBNet activation.
        var maxSide = Math.Max(paddedW, paddedH);
        var minSide = Math.Min(paddedW, paddedH);
        var scale = 1.0;
        if (maxSide > DetMaxSideLen)
        {
            scale = (double)DetMaxSideLen / maxSide;
        }
        else if (minSide < 96 && maxSide * 2 <= DetMaxSideLen)
        {
            scale = 2.0;
        }

        var detW = Math.Max(32, (int)Math.Round(paddedW * scale / 32.0) * 32);
        var detH = Math.Max(32, (int)Math.Round(paddedH * scale / 32.0) * 32);

        var resized = ResizeBilinear(padded, detW, detH);
        var inputTensor = new DenseTensor<float>([1, 3, detH, detW]);

        // ImageNet mean/std normalization on BGR channels (RapidOCR / PaddleOCR standard).
        const float meanB = 0.485f, meanG = 0.456f, meanR = 0.406f;
        const float stdB = 0.229f, stdG = 0.224f, stdR = 0.225f;

        var planeSize = detH * detW;
        var span = inputTensor.Buffer.Span;
        for (var y = 0; y < detH; y++)
        {
            var rowOffset = y * resized.Stride;
            var tRow = y * detW;
            for (var x = 0; x < detW; x++)
            {
                var p = rowOffset + x * 4;
                var b = resized.Pixels[p] / 255f;
                var g = resized.Pixels[p + 1] / 255f;
                var r = resized.Pixels[p + 2] / 255f;

                var idx = tRow + x;
                span[idx] = (b - meanB) / stdB;
                span[planeSize + idx] = (g - meanG) / stdG;
                span[planeSize * 2 + idx] = (r - meanR) / stdR;
            }
        }

        var inputs = new List<NamedOnnxValue>(1)
        {
            NamedOnnxValue.CreateFromTensor(_detInputName, inputTensor),
        };

        using var outputs = _detSession.Run(inputs);
        var probTensor = outputs[0].AsTensor<float>();
        var probSpan = probTensor is DenseTensor<float> dt ? dt.Buffer.Span : probTensor.ToArray().AsSpan();

        var rawBoxes = ExtractBoxesFromProbabilityMap(probSpan, detW, detH, paddedW, paddedH, pad, source.Bounds);
        return MergeCollinearBoxes(rawBoxes, source.Bounds);
    }

    private static List<PixelRect> ExtractBoxesFromProbabilityMap(
        ReadOnlySpan<float> probMap,
        int mapW,
        int mapH,
        int paddedW,
        int paddedH,
        int pad,
        PixelRect sourceBounds)
    {
        var total = mapW * mapH;
        var visited = new bool[total];
        var queue = new int[total];
        var boxes = new List<PixelRect>();

        var scaleX = (double)paddedW / mapW;
        var scaleY = (double)paddedH / mapH;

        for (var idx = 0; idx < total; idx++)
        {
            if (visited[idx] || probMap[idx] < DetBinThreshold) continue;

            // BFS 8-connected component labeling
            var head = 0;
            var tail = 0;
            queue[tail++] = idx;
            visited[idx] = true;

            int minX = idx % mapW, maxX = minX;
            int minY = idx / mapW, maxY = minY;
            var scoreSum = 0.0;
            var count = 0;

            while (head < tail)
            {
                var cur = queue[head++];
                var cy = cur / mapW;
                var cx = cur - cy * mapW;

                if (cx < minX) minX = cx;
                if (cx > maxX) maxX = cx;
                if (cy < minY) minY = cy;
                if (cy > maxY) maxY = cy;

                scoreSum += probMap[cur];
                count++;

                var nyMin = Math.Max(0, cy - 1);
                var nyMax = Math.Min(mapH - 1, cy + 1);
                var nxMin = Math.Max(0, cx - 1);
                var nxMax = Math.Min(mapW - 1, cx + 1);

                for (var ny = nyMin; ny <= nyMax; ny++)
                {
                    var nRow = ny * mapW;
                    for (var nx = nxMin; nx <= nxMax; nx++)
                    {
                        var nIdx = nRow + nx;
                        if (!visited[nIdx] && probMap[nIdx] >= DetBinThreshold)
                        {
                            visited[nIdx] = true;
                            queue[tail++] = nIdx;
                        }
                    }
                }
            }

            if (count < 6) continue;
            var meanScore = scoreSum / count;
            if (meanScore < DetBoxThreshold) continue;

            var bw = maxX - minX + 1;
            var bh = maxY - minY + 1;
            if (bw < 2 || bh < 2) continue;

            // DBNet polygon unclip distance: d = Area * unclip_ratio / Perimeter
            var area = (double)(bw * bh);
            var perimeter = 2.0 * (bw + bh);
            var unclipDist = area * DetUnclipRatio / perimeter;
            var expandX = Math.Max(2.0, unclipDist + bh * 0.18);
            var expandY = Math.Max(1.5, unclipDist);

            var l = (int)Math.Floor((minX - expandX) * scaleX) - pad;
            var t = (int)Math.Floor((minY - expandY) * scaleY) - pad;
            var r = (int)Math.Ceiling((maxX + 1 + expandX) * scaleX) - pad;
            var b = (int)Math.Ceiling((maxY + 1 + expandY) * scaleY) - pad;

            var rect = PixelRect.FromLTRB(l, t, r, b).Intersect(sourceBounds);
            if (rect.Width >= 6 && rect.Height >= 6)
            {
                boxes.Add(rect);
            }
        }

        return boxes;
    }

    private static List<PixelRect> MergeCollinearBoxes(List<PixelRect> boxes, PixelRect bounds)
    {
        if (boxes.Count <= 1) return boxes;
        boxes.Sort(static (a, b) =>
        {
            var cmp = a.Y.CompareTo(b.Y);
            return cmp != 0 ? cmp : a.X.CompareTo(b.X);
        });

        var merged = new List<PixelRect>(boxes.Count);
        var used = new bool[boxes.Count];

        for (var i = 0; i < boxes.Count; i++)
        {
            if (used[i]) continue;
            var cur = boxes[i];
            used[i] = true;

            var changed = true;
            while (changed)
            {
                changed = false;
                for (var j = 0; j < boxes.Count; j++)
                {
                    if (used[j]) continue;
                    var other = boxes[j];

                    // Merge if on the same visual line and horizontally overlapping or separated by less than 0.8 * lineHeight
                    var minH = Math.Min(cur.Height, other.Height);
                    var maxH = Math.Max(cur.Height, other.Height);
                    if (maxH > minH * 1.8) continue;

                    var vOverlap = Math.Min(cur.Bottom, other.Bottom) - Math.Max(cur.Y, other.Y);
                    if (vOverlap < minH * 0.55) continue;

                    var hGap = Math.Max(cur.X, other.X) - Math.Min(cur.Right, other.Right);
                    if (hGap <= minH * 0.85)
                    {
                        cur = cur.Union(other).Intersect(bounds);
                        used[j] = true;
                        changed = true;
                    }
                }
            }
            merged.Add(cur);
        }

        return merged;
    }

    // ------------------------------------------------------------------ Stage 2: SVTR_LCNet Text Recognition

    private OcrLineResult? RecognizeSingleLine(Bgra32Image fullImage, PixelRect box)
    {
        var crop = fullImage.Crop(box);
        if (crop.Width <= 0 || crop.Height <= 0) return null;

        var recW = Math.Clamp((int)Math.Round(crop.Width * (double)RecImageHeight / Math.Max(1, crop.Height)), 32, 3200);
        var paddedRecW = recW + 8; // small right margin for CTC trailing character stability
        var resized = ResizeBilinear(crop, recW, RecImageHeight);

        var borderColor = SampleBorderColor(crop);
        var inputTensor = new DenseTensor<float>([1, 3, RecImageHeight, paddedRecW]);
        var planeSize = RecImageHeight * paddedRecW;
        var span = inputTensor.Buffer.Span;

        var normBorderB = (borderColor.B / 255f - 0.5f) / 0.5f;
        var normBorderG = (borderColor.G / 255f - 0.5f) / 0.5f;
        var normBorderR = (borderColor.R / 255f - 0.5f) / 0.5f;

        for (var y = 0; y < RecImageHeight; y++)
        {
            var rowOffset = y * resized.Stride;
            var tRow = y * paddedRecW;
            for (var x = 0; x < paddedRecW; x++)
            {
                var idx = tRow + x;
                if (x < recW)
                {
                    var p = rowOffset + x * 4;
                    span[idx] = (resized.Pixels[p] / 255f - 0.5f) / 0.5f;
                    span[planeSize + idx] = (resized.Pixels[p + 1] / 255f - 0.5f) / 0.5f;
                    span[planeSize * 2 + idx] = (resized.Pixels[p + 2] / 255f - 0.5f) / 0.5f;
                }
                else
                {
                    span[idx] = normBorderB;
                    span[planeSize + idx] = normBorderG;
                    span[planeSize * 2 + idx] = normBorderR;
                }
            }
        }

        var inputs = new List<NamedOnnxValue>(1)
        {
            NamedOnnxValue.CreateFromTensor(_recInputName, inputTensor),
        };

        using var outputs = _recSession.Run(inputs);
        var outTensor = outputs[0].AsTensor<float>();
        var dims = outTensor.Dimensions;
        if (dims.Length < 3) return null;

        var timeSteps = dims[1];
        var numClasses = dims[2];
        var logits = outTensor is DenseTensor<float> dt ? dt.Buffer.Span : outTensor.ToArray().AsSpan();

        var sb = new StringBuilder();
        var words = new List<OcrWordBox>();
        var scoreSum = 0.0;
        var charCount = 0;
        var prevClass = 0;

        var activeSteps = Math.Max(1, (int)Math.Round((double)timeSteps * recW / paddedRecW));

        for (var t = 0; t < timeSteps; t++)
        {
            var rowBase = t * numClasses;
            var bestClass = 0;
            var bestProb = logits[rowBase];
            for (var c = 1; c < numClasses; c++)
            {
                var v = logits[rowBase + c];
                if (v > bestProb)
                {
                    bestProb = v;
                    bestClass = c;
                }
            }

            if (bestClass > 0 && bestClass != prevClass)
            {
                var ch = DecodeClassIndex(bestClass);
                if (ch.Length > 0)
                {
                    sb.Append(ch);
                    scoreSum += bestProb;
                    charCount++;

                    var x0 = box.X + (int)Math.Floor((double)t / activeSteps * box.Width);
                    var x1 = box.X + (int)Math.Ceiling((double)(t + 1) / activeSteps * box.Width);
                    var charRect = PixelRect.FromLTRB(
                        Math.Clamp(x0, box.X, box.Right - 1),
                        box.Y,
                        Math.Clamp(Math.Max(x0 + 1, x1), box.X + 1, box.Right),
                        box.Bottom);
                    words.Add(new OcrWordBox(ch, charRect));
                }
            }
            prevClass = bestClass;
        }

        if (charCount == 0 || scoreSum / charCount < RecMinScore) return null;
        var text = sb.ToString().Trim();
        if (string.IsNullOrWhiteSpace(text)) return null;

        return new OcrLineResult(text, box, words);
    }

    private string DecodeClassIndex(int classIdx)
    {
        // Index 0 is CTC blank; indices 1 .. _dictionary.Length map to _dictionary[classIdx - 1];
        // index _dictionary.Length + 1 is space ' '.
        var dictIdx = classIdx - 1;
        if (dictIdx >= 0 && dictIdx < _dictionary.Length) return _dictionary[dictIdx];
        if (dictIdx == _dictionary.Length) return " ";
        return "";
    }

    // ------------------------------------------------------------------ image helpers

    private static Bgra32Image ResizeBilinear(Bgra32Image src, int dstW, int dstH)
    {
        if (src.Width == dstW && src.Height == dstH) return src;
        var dst = new Bgra32Image(dstW, dstH);
        var scaleX = (double)src.Width / dstW;
        var scaleY = (double)src.Height / dstH;

        for (var dy = 0; dy < dstH; dy++)
        {
            var fy = (dy + 0.5) * scaleY - 0.5;
            var y0 = Math.Clamp((int)Math.Floor(fy), 0, src.Height - 1);
            var y1 = Math.Clamp(y0 + 1, 0, src.Height - 1);
            var wy = Math.Clamp(fy - y0, 0.0, 1.0);
            var dstRow = dy * dst.Stride;

            for (var dx = 0; dx < dstW; dx++)
            {
                var fx = (dx + 0.5) * scaleX - 0.5;
                var x0 = Math.Clamp((int)Math.Floor(fx), 0, src.Width - 1);
                var x1 = Math.Clamp(x0 + 1, 0, src.Width - 1);
                var wx = Math.Clamp(fx - x0, 0.0, 1.0);

                var c00 = src.GetPixel(x0, y0);
                var c10 = src.GetPixel(x1, y0);
                var c01 = src.GetPixel(x0, y1);
                var c11 = src.GetPixel(x1, y1);

                var o = dstRow + dx * 4;
                dst.Pixels[o] = Lerp2D(c00.B, c10.B, c01.B, c11.B, wx, wy);
                dst.Pixels[o + 1] = Lerp2D(c00.G, c10.G, c01.G, c11.G, wx, wy);
                dst.Pixels[o + 2] = Lerp2D(c00.R, c10.R, c01.R, c11.R, wx, wy);
                dst.Pixels[o + 3] = 255;
            }
        }
        return dst;
    }

    private static byte Lerp2D(byte v00, byte v10, byte v01, byte v11, double wx, double wy)
    {
        var top = v00 * (1.0 - wx) + v10 * wx;
        var bot = v01 * (1.0 - wx) + v11 * wx;
        return (byte)Math.Clamp((int)Math.Round(top * (1.0 - wy) + bot * wy), 0, 255);
    }

    private static Bgra32 SampleBorderColor(Bgra32Image img)
    {
        long r = 0, g = 0, b = 0, n = 0;
        for (var x = 0; x < img.Width; x++)
        {
            var cTop = img.GetPixel(x, 0);
            var cBot = img.GetPixel(x, img.Height - 1);
            b += cTop.B + cBot.B;
            g += cTop.G + cBot.G;
            r += cTop.R + cBot.R;
            n += 2;
        }
        return n == 0 ? new Bgra32(255, 255, 255) : new Bgra32((byte)(b / n), (byte)(g / n), (byte)(r / n));
    }

    private static void FillColor(Bgra32Image img, Bgra32 color)
    {
        for (var y = 0; y < img.Height; y++)
        {
            var row = y * img.Stride;
            for (var x = 0; x < img.Width; x++)
            {
                var o = row + x * 4;
                img.Pixels[o] = color.B;
                img.Pixels[o + 1] = color.G;
                img.Pixels[o + 2] = color.R;
                img.Pixels[o + 3] = color.A;
            }
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _detSession.Dispose();
            _recSession.Dispose();
        }
    }
}
