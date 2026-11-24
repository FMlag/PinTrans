using System.Text.Json.Serialization;
using AiPhoto.Core.Imaging;
using AiPhoto.Core.Net;
using AiPhoto.Core.Ocr;
using AiPhoto.Core.Snapping;
using AiPhoto.Core.Translation;
using AiPhoto.Core.Translation.Gemini;

namespace AiPhoto.Core.Settings;

/// <summary>
/// All user settings. Serialised to JSON; secrets are stored only in encrypted form
/// (see <see cref="SettingsStore"/> and <see cref="ISecretProtector"/>).
/// </summary>
public sealed class AppSettings
{
    public const int CurrentSchemaVersion = 1;

    public int SchemaVersion { get; set; } = CurrentSchemaVersion;
    public GeneralSettings General { get; set; } = new();
    public HotkeySettings Hotkeys { get; set; } = new();
    public CaptureSettings Capture { get; set; } = new();
    public TranslationSettings Translation { get; set; } = new();
    public NetworkSettings Network { get; set; } = new();
    public AnnotationSettings Annotation { get; set; } = new();

    public AppSettings DeepClone() => SettingsStore.Deserialize(SettingsStore.Serialize(this, includeSecretsInMemory: true), keepSecrets: true);
}

public sealed class GeneralSettings
{
    public bool StartWithWindows { get; set; }
    public bool ShowNotifications { get; set; } = true;
    public OcrModelVariant OcrModelVariant { get; set; } = OcrModelVariant.PpOcrV5Mobile;

    /// <summary>Custom root directory for storing downloaded offline OCR models. Empty = "%AppData%\PinTrans\models".</summary>
    public string OcrModelDirectory { get; set; } = "";

    /// <summary>Base URL for OXR document parsing API (Markdown / LaTeX formulas / tables).</summary>
    public string OxrBaseUrl { get; set; } = OxrOptions.DefaultChinaBaseUrl;

    /// <summary>Optional API key for paid SoMark / self-hosted OXR; leave empty to use the free OXR API.</summary>
    [JsonIgnore] public string OxrApiKey { get; set; } = "";
    public string? OxrApiKeyEncrypted { get; set; }

    public OxrTableFormat OxrTableFormat { get; set; } = OxrTableFormat.Markdown;

    public OxrOptions ToOxrOptions() => new()
    {
        BaseUrl = string.IsNullOrWhiteSpace(OxrBaseUrl) ? OxrOptions.DefaultChinaBaseUrl : OxrBaseUrl.Trim(),
        ApiKey = OxrApiKey,
        TableFormat = OxrTableFormat,
    };
}

public sealed class HotkeySettings
{
    public string Capture { get; set; } = "F1";
    public string CaptureAndTranslate { get; set; } = "F2";
    public string CaptureAndOcr { get; set; } = "F3";
    public string LongCapture { get; set; } = "Ctrl+F1";
    public string CaptureFullScreen { get; set; } = "";
}

public sealed class CaptureSettings
{
    /// <summary>Empty = "Pictures\PinTrans".</summary>
    public string SaveDirectory { get; set; } = "";

    /// <summary>File name without extension; <c>{0}</c> is replaced by the timestamp.</summary>
    public string FileNameTemplate { get; set; } = "PinTrans_{0:yyyyMMdd_HHmmss}";

    public bool ShowMagnifier { get; set; } = true;
    public SnapMode SnapMode { get; set; } = SnapMode.Smart;
    public bool SnapToWindows { get; set; } = true;
    public bool CopyAfterSave { get; set; }

    [JsonIgnore]
    public SnapMode EffectiveSnapMode => !SnapToWindows ? SnapMode.Disabled : SnapMode;

    /// <summary>Automatically save a .jxr next to the PNG when the capture comes from an HDR display.</summary>
    public bool AutoSaveHdr { get; set; }

    /// <summary>
    /// Clip keeps SDR content (web pages, apps) exactly as bright as on screen; HDR highlights are clipped.
    /// Reinhard/ACES preserve highlight detail (games, HDR video) at the cost of slightly dimmer SDR white.
    /// </summary>
    public ToneMapOperator HdrToneMapping { get; set; } = ToneMapOperator.Clip;

    /// <summary>0 = read the Windows "SDR content brightness" per monitor.</summary>
    public int HdrSdrWhiteNitsOverride { get; set; }

    public int LongCaptureWheelNotches { get; set; } = 2;
    public int LongCaptureSettleMs { get; set; } = 200;
}

public enum TranslationMode
{
    /// <summary>Fast local OCR (PP-OCRv5/v4 / Windows OCR) + pure-text LLM translation.</summary>
    OcrText = 0,
    /// <summary>Multimodal VLM image translation (Gemini direct image-to-box translation).</summary>
    MultimodalImage = 1,
}

public enum TextTranslationBackend
{
    /// <summary>Reuse Gemini settings in pure-text mode.</summary>
    Gemini = 0,
    /// <summary>OpenAI-compatible /chat/completions endpoint (DeepSeek, Qwen, Doubao, Ollama, etc.).</summary>
    OpenAiCompatible = 1,
}

public sealed class TranslationSettings
{
    public string Provider { get; set; } = "Gemini";

    /// <summary>Default translation mode triggered by F2 / Ctrl+T.</summary>
    public TranslationMode DefaultMode { get; set; } = TranslationMode.MultimodalImage;

    /// <summary>Maximum concurrent API requests for long-image chunks and large OCR text batches (1–6).</summary>
    public int MaxConcurrency { get; set; } = 3;

    /// <summary>When false (default), omits "source" from Gemini image translation JSON to cut output tokens in half.</summary>
    public bool IncludeSourceInImageTranslation { get; set; } = false;

    public TextTranslationBackend TextBackend { get; set; } = TextTranslationBackend.Gemini;
    public string OpenAiBaseUrl { get; set; } = OpenAiTextOptions.DefaultBaseUrl;

    [JsonIgnore] public string OpenAiApiKey { get; set; } = "";
    public string? OpenAiApiKeyEncrypted { get; set; }

    public string OpenAiModel { get; set; } = OpenAiTextOptions.DefaultModel;

    /// <summary>Direct connection bypassing proxy for domestic China APIs (DeepSeek/Qwen/Doubao) or local Ollama.</summary>
    public bool OpenAiBypassProxy { get; set; } = true;

    [JsonIgnore] public string ApiKey { get; set; } = "";
    public string? ApiKeyEncrypted { get; set; }

    public string Model { get; set; } = GeminiOptions.DefaultModel;
    public string BaseUrl { get; set; } = GeminiOptions.DefaultBaseUrl;
    public string TargetLanguage { get; set; } = "简体中文";
    public ThinkingLevel Thinking { get; set; } = ThinkingLevel.Minimal;
    public MediaResolution MediaResolution { get; set; } = MediaResolution.Auto;
    public double? Temperature { get; set; }
    public bool SkipTextInTargetLanguage { get; set; } = true;
    public string CustomInstructions { get; set; } = "";

    /// <summary>Images are down-scaled so their longest edge is at most this many pixels before upload.</summary>
    public int MaxImageEdge { get; set; } = 1536;

    public string OverlayFontFamily { get; set; } = "Microsoft YaHei UI";

    public GeminiOptions ToGeminiOptions() => new()
    {
        ApiKey = ApiKey,
        Model = string.IsNullOrWhiteSpace(Model) ? GeminiOptions.DefaultModel : Model.Trim(),
        BaseUrl = string.IsNullOrWhiteSpace(BaseUrl) ? GeminiOptions.DefaultBaseUrl : BaseUrl.Trim(),
        Thinking = Thinking,
        MediaResolution = MediaResolution,
        Temperature = Temperature,
        SkipTextInTargetLanguage = SkipTextInTargetLanguage,
        IncludeSource = IncludeSourceInImageTranslation,
        CustomInstructions = CustomInstructions,
    };

    public OpenAiTextOptions ToOpenAiTextOptions() => new()
    {
        BaseUrl = string.IsNullOrWhiteSpace(OpenAiBaseUrl) ? OpenAiTextOptions.DefaultBaseUrl : OpenAiBaseUrl.Trim(),
        ApiKey = OpenAiApiKey,
        Model = string.IsNullOrWhiteSpace(OpenAiModel) ? OpenAiTextOptions.DefaultModel : OpenAiModel.Trim(),
        Temperature = Temperature,
        SkipTextInTargetLanguage = SkipTextInTargetLanguage,
        CustomInstructions = CustomInstructions,
    };
}

public sealed class NetworkSettings
{
    public ProxyMode ProxyMode { get; set; } = ProxyMode.System;
    public string ProxyHost { get; set; } = "127.0.0.1";
    public int ProxyPort { get; set; } = 7890;
    public string ProxyUsername { get; set; } = "";

    [JsonIgnore] public string ProxyPassword { get; set; } = "";
    public string? ProxyPasswordEncrypted { get; set; }

    public int TimeoutSeconds { get; set; } = 120;

    public ProxySettings ToProxySettings() => new()
    {
        Mode = ProxyMode,
        Host = ProxyHost.Trim(),
        Port = ProxyPort,
        Username = string.IsNullOrWhiteSpace(ProxyUsername) ? null : ProxyUsername,
        Password = ProxyPassword,
    };
}

public sealed class AnnotationSettings
{
    public string Color { get; set; } = "#FFE53935";
    public double StrokeWidth { get; set; } = 3;
    public double FontSize { get; set; } = 18;
    public int MosaicBlockSize { get; set; } = 10;
    public int BlurRadius { get; set; } = 12;
}
