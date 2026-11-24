using System.Diagnostics;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Navigation;
using AiPhoto.App.Diagnostics;
using AiPhoto.App.Infrastructure;
using AiPhoto.App.Ocr;
using AiPhoto.Core.Hotkeys;
using AiPhoto.Core.Imaging;
using AiPhoto.Core.Net;
using AiPhoto.Core.Ocr;
using AiPhoto.Core.Settings;
using AiPhoto.Core.Snapping;
using AiPhoto.Core.Translation;
using AiPhoto.Core.Translation.Gemini;
using Microsoft.Win32;

namespace AiPhoto.App.Settings;

public partial class SettingsWindow : Window
{
    private static readonly string[] SuggestedModels =
    [
        "gemini-2.5-flash-lite", "gemini-2.5-flash", "gemini-flash-latest", "gemini-flash-lite-latest", "gemini-pro-latest",
    ];

    private static readonly string[] SuggestedOpenAiBaseUrls =
    [
        "https://api.deepseek.com/v1",
        "https://dashscope.aliyuncs.com/compatible-mode/v1",
        "https://open.bigmodel.cn/api/paas/v4",
        "https://ark.cn-beijing.volces.com/api/v3",
        "http://127.0.0.1:11434/v1",
    ];

    private static readonly string[] SuggestedOpenAiModels =
    [
        "deepseek-chat",
        "qwen-turbo",
        "qwen-mt-turbo",
        "glm-4-flash",
        "qwen2.5:7b",
    ];

    private static readonly string[] SuggestedOxrBaseUrls =
    [
        OxrOptions.DefaultChinaBaseUrl,
        OxrOptions.DefaultGlobalBaseUrl,
    ];

    private static readonly string[] Languages =
    [
        "简体中文", "繁體中文", "English", "日本語", "한국어", "Français", "Deutsch", "Español", "Русский", "Português", "Italiano", "Tiếng Việt", "ไทย",
    ];

    private readonly AppSettings _settings;
    private readonly Func<AppSettings, string?> _save;

    /// <param name="settings">A copy of the settings that this window may modify.</param>
    /// <param name="save">Persists and applies settings; returns a warning message or null.</param>
    public SettingsWindow(AppSettings settings, Func<AppSettings, string?> save)
    {
        _settings = settings;
        _save = save;
        InitializeComponent();

        DefaultTranslationModeBox.ItemsSource = new Dictionary<TranslationMode, string>
        {
            [TranslationMode.MultimodalImage] = "图片多模态翻译（Gemini 识图直译，推荐，兼顾速度与排版/漫画/小语种）",
            [TranslationMode.OcrText] = "OCR 文本翻译（本地识别 + 纯文本模型，适合接国内快模型或省 token）",
        };
        TextBackendBox.ItemsSource = new Dictionary<TextTranslationBackend, string>
        {
            [TextTranslationBackend.Gemini] = "复用下方 Gemini（纯文本模式，免额外配置）",
            [TextTranslationBackend.OpenAiCompatible] = "OpenAI 兼容接口（DeepSeek / 通义千问 / 豆包 / 智谱 / Ollama）",
        };
        OpenAiBaseUrlBox.ItemsSource = SuggestedOpenAiBaseUrls;
        OpenAiModelBox.ItemsSource = SuggestedOpenAiModels;

        ThinkingBox.ItemsSource = new Dictionary<ThinkingLevel, string>
        {
            [ThinkingLevel.Minimal] = "最少（最快，推荐）",
            [ThinkingLevel.Low] = "低",
            [ThinkingLevel.Medium] = "中",
            [ThinkingLevel.High] = "高（更准但更慢、更贵）",
            [ThinkingLevel.ModelDefault] = "模型默认",
        };
        MediaResolutionBox.ItemsSource = new Dictionary<MediaResolution, string>
        {
            [MediaResolution.Auto] = "自适应（推荐：常规截图用中清晰度提速，大图自动高清晰度）",
            [MediaResolution.High] = "高（小字识别更好，耗时略高）",
            [MediaResolution.Medium] = "中（较快）",
            [MediaResolution.Low] = "低（最快最省 token）",
            [MediaResolution.ModelDefault] = "模型默认",
        };
        ProxyModeBox.ItemsSource = new Dictionary<ProxyMode, string>
        {
            [ProxyMode.System] = "使用系统代理",
            [ProxyMode.None] = "不使用代理（直连）",
            [ProxyMode.Http] = "HTTP 代理",
            [ProxyMode.Socks5] = "SOCKS5 代理",
        };
        ToneMapBox.ItemsSource = new Dictionary<ToneMapOperator, string>
        {
            [ToneMapOperator.Clip] = "保持 SDR 亮度（推荐，高光截断）",
            [ToneMapOperator.Reinhard] = "压缩高光（Reinhard，适合 HDR 游戏/视频）",
            [ToneMapOperator.Aces] = "电影感（ACES）",
        };
        SnapModeBox.ItemsSource = new Dictionary<SnapMode, string>
        {
            [SnapMode.Smart] = "智能识别窗口、控件与文字块（推荐，滚轮 / Tab 切换层级）",
            [SnapMode.WindowOnly] = "仅识别顶层窗口",
            [SnapMode.Disabled] = "关闭自动吸附",
        };
        OcrModelVariantBox.ItemsSource = new Dictionary<OcrModelVariant, string>
        {
            [OcrModelVariant.PpOcrV5Mobile] = PaddleOcrModelManager.GetSpec(OcrModelVariant.PpOcrV5Mobile).DisplayName,
            [OcrModelVariant.PpOcrV4Mobile] = PaddleOcrModelManager.GetSpec(OcrModelVariant.PpOcrV4Mobile).DisplayName,
            [OcrModelVariant.PpOcrV5Server] = PaddleOcrModelManager.GetSpec(OcrModelVariant.PpOcrV5Server).DisplayName,
            [OcrModelVariant.PpOcrV4Server] = PaddleOcrModelManager.GetSpec(OcrModelVariant.PpOcrV4Server).DisplayName,
        };
        OxrBaseUrlBox.ItemsSource = SuggestedOxrBaseUrls;
        OxrTableFormatBox.ItemsSource = new Dictionary<OxrTableFormat, string>
        {
            [OxrTableFormat.Markdown] = "Markdown 表格（推荐，适合笔记/聊天粘贴）",
            [OxrTableFormat.Html] = "HTML 表格（保留复杂合并单元格结构）",
        };
        if (!_settings.Capture.SnapToWindows) _settings.Capture.SnapMode = SnapMode.Disabled;
        ModelBox.ItemsSource = SuggestedModels;
        TargetLanguageBox.ItemsSource = Languages;
        FontBox.ItemsSource = Fonts.SystemFontFamilies.Select(f => f.Source).OrderBy(n => n).ToList();

        DataContext = _settings;
        ApiKeyBox.Password = _settings.Translation.ApiKey;
        OpenAiApiKeyBox.Password = _settings.Translation.OpenAiApiKey;
        ProxyPasswordBox.Password = _settings.Network.ProxyPassword;
        OxrApiKeyBox.Password = _settings.General.OxrApiKey;
        HotkeyCapture.Gesture = Parse(_settings.Hotkeys.Capture);
        HotkeyTranslate.Gesture = Parse(_settings.Hotkeys.CaptureAndTranslate);
        HotkeyOcr.Gesture = Parse(_settings.Hotkeys.CaptureAndOcr);
        HotkeyLong.Gesture = Parse(_settings.Hotkeys.LongCapture);
        HotkeyFull.Gesture = Parse(_settings.Hotkeys.CaptureFullScreen);
        if (string.IsNullOrWhiteSpace(_settings.Capture.SaveDirectory)) SaveDirBox.Text = AppPaths.DefaultSaveDirectory;
        if (string.IsNullOrWhiteSpace(_settings.General.OcrModelDirectory)) OcrModelDirBox.Text = AppPaths.DefaultModelsRootDirectory;

        var version = Assembly.GetExecutingAssembly().GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion ?? "dev";
        VersionText.Text = $"PinTrans {version.Split('+')[0]}  ·  设置文件：{AppPaths.SettingsFile}";
        UpdateProxyDetails();
        UpdateTextBackendDetails();
        UpdateOcrEngineStatus();
    }

    private string EffectiveOcrModelsRootDir
    {
        get
        {
            var raw = OcrModelDirBox?.Text?.Trim();
            return AppPaths.GetEffectiveModelsDirectory(raw);
        }
    }

    private OcrModelVariant SelectedOcrVariant
        => OcrModelVariantBox?.SelectedValue is OcrModelVariant v ? v : _settings.General.OcrModelVariant;

    private void OnOcrModelVariantChanged(object sender, SelectionChangedEventArgs e)
        => UpdateOcrEngineStatus();

    private void UpdateOcrEngineStatus()
    {
        if (OcrEngineStatusText is null || DownloadOcrModelsButton is null) return;

        var variant = SelectedOcrVariant;
        var spec = PaddleOcrModelManager.GetSpec(variant);
        var rootDir = EffectiveOcrModelsRootDir;

        if (PaddleOcrModelManager.TryResolveVariantPaths(variant, rootDir, out var detPath, out _, out _))
        {
            OcrEngineStatusText.Foreground = Brushes.SeaGreen;
            OcrEngineStatusText.Text = $"当前所选模型：{spec.ShortName}（已下载就绪 · {Path.GetDirectoryName(detPath)}）";
            DownloadOcrModelsButton.Content = $"重新校验 / 修复 {spec.ShortName}";
        }
        else if (PaddleOcrModelManager.TryResolveBestAvailable(variant, rootDir, out var fallbackVariant, out var fbDet, out _, out _))
        {
            var fbSpec = PaddleOcrModelManager.GetSpec(fallbackVariant);
            OcrEngineStatusText.Foreground = Brushes.DarkGoldenrod;
            OcrEngineStatusText.Text = $"所选“{spec.ShortName}”尚未下载（当前暂用已下载的 {fbSpec.ShortName} · {Path.GetDirectoryName(fbDet)}）";
            DownloadOcrModelsButton.Content = $"下载 {spec.ShortName} ({spec.SizeText})";
        }
        else
        {
            OcrEngineStatusText.Foreground = Brushes.DarkGoldenrod;
            OcrEngineStatusText.Text = $"当前引擎：Windows 原生离线 OCR（增强版） · 尚未下载 {spec.ShortName}";
            DownloadOcrModelsButton.Content = $"下载 {spec.ShortName} ({spec.SizeText})";
        }
    }

    private static HotkeyGesture Parse(string text) => HotkeyGesture.TryParse(text, out var g) ? g : HotkeyGesture.None;

    private string ApiKeyText => ShowKey.IsChecked == true ? ApiKeyPlain.Text : ApiKeyBox.Password;

    private void OnShowKeyChanged(object sender, RoutedEventArgs e)
    {
        if (ShowKey.IsChecked == true)
        {
            ApiKeyPlain.Text = ApiKeyBox.Password;
            ApiKeyPlain.Visibility = Visibility.Visible;
            ApiKeyBox.Visibility = Visibility.Collapsed;
        }
        else
        {
            ApiKeyBox.Password = ApiKeyPlain.Text;
            ApiKeyBox.Visibility = Visibility.Visible;
            ApiKeyPlain.Visibility = Visibility.Collapsed;
        }
    }

    private void OnProxyModeChanged(object sender, SelectionChangedEventArgs e) => UpdateProxyDetails();

    private void OnTextBackendChanged(object sender, SelectionChangedEventArgs e) => UpdateTextBackendDetails();

    private void UpdateTextBackendDetails()
    {
        if (OpenAiDetails is null) return;
        var backend = TextBackendBox.SelectedValue is TextTranslationBackend b ? b : TextTranslationBackend.Gemini;
        OpenAiDetails.Visibility = backend == TextTranslationBackend.OpenAiCompatible ? Visibility.Visible : Visibility.Collapsed;
    }

    private void UpdateProxyDetails()
    {
        if (ProxyDetails is null) return;
        var mode = ProxyModeBox.SelectedValue is ProxyMode m ? m : ProxyMode.System;
        ProxyDetails.IsEnabled = mode is ProxyMode.Http or ProxyMode.Socks5;
    }

    /// <summary>Copies values that are not data-bound (passwords, hotkeys) into the settings object.</summary>
    private void CollectUnboundValues()
    {
        _settings.Translation.ApiKey = ApiKeyText.Trim();
        _settings.Translation.OpenAiApiKey = OpenAiApiKeyBox.Password.Trim();
        _settings.Translation.MaxConcurrency = Math.Clamp(_settings.Translation.MaxConcurrency, 1, 6);
        _settings.Network.ProxyPassword = ProxyPasswordBox.Password;
        _settings.General.OxrApiKey = OxrApiKeyBox.Password.Trim();
        _settings.Network.ProxyHost = StripScheme(_settings.Network.ProxyHost ?? "");
        _settings.Hotkeys.Capture = HotkeyCapture.Gesture.ToString();
        _settings.Hotkeys.CaptureAndTranslate = HotkeyTranslate.Gesture.ToString();
        _settings.Hotkeys.CaptureAndOcr = HotkeyOcr.Gesture.ToString();
        _settings.Hotkeys.LongCapture = HotkeyLong.Gesture.ToString();
        _settings.Hotkeys.CaptureFullScreen = HotkeyFull.Gesture.ToString();
        // Editable combo boxes only push Text on focus loss; read them directly.
        _settings.Translation.Model = ModelBox.Text.Trim();
        _settings.Translation.OpenAiBaseUrl = OpenAiBaseUrlBox.Text.Trim();
        _settings.Translation.OpenAiModel = OpenAiModelBox.Text.Trim();
        _settings.Translation.TargetLanguage = TargetLanguageBox.Text.Trim();
        _settings.Translation.OverlayFontFamily = FontBox.Text.Trim();
        var oxrUrl = OxrBaseUrlBox.Text.Trim();
        _settings.General.OxrBaseUrl = string.IsNullOrWhiteSpace(oxrUrl) ? OxrOptions.DefaultChinaBaseUrl : oxrUrl;
        _settings.Capture.SnapToWindows = _settings.Capture.SnapMode != SnapMode.Disabled;
        if (SaveDirBox.Text.Trim() == AppPaths.DefaultSaveDirectory) _settings.Capture.SaveDirectory = "";
        var modelDirText = OcrModelDirBox.Text.Trim();
        _settings.General.OcrModelDirectory = string.Equals(modelDirText, AppPaths.DefaultModelsRootDirectory, StringComparison.OrdinalIgnoreCase)
            ? ""
            : modelDirText;
    }

    private static string StripScheme(string host)
    {
        host = host.Trim();
        var idx = host.IndexOf("://", StringComparison.Ordinal);
        if (idx >= 0) host = host[(idx + 3)..];
        return host.TrimEnd('/');
    }

    private async void OnTestConnection(object sender, RoutedEventArgs e)
    {
        CollectUnboundValues();
        var button = (Button)sender;
        button.IsEnabled = false;
        TestResult.Foreground = Brushes.Gray;
        TestResult.Text = "正在连接…";
        try
        {
            using var http = ProxyHttpClientFactory.Create(_settings.Network.ToProxySettings(), TimeSpan.FromSeconds(Math.Max(5, _settings.Network.TimeoutSeconds)));
            var translator = new GeminiImageTranslator(http, () => _settings.Translation.ToGeminiOptions());
            var models = await translator.ListModelsAsync();
            var current = ModelBox.Text;
            ModelBox.ItemsSource = SuggestedModels.Concat(models.Where(m => m.Contains("gemini", StringComparison.OrdinalIgnoreCase))
                .OrderByDescending(m => m)).Distinct().ToList();
            ModelBox.Text = current;
            TestResult.Text = $"连接成功，可用模型 {models.Count} 个。正在测试模型“{current}”的调用额度…";

            // Listing models works even without billing; a real call reveals quota/tier problems (429).
            await translator.TestGenerateAsync();
            TestResult.Foreground = Brushes.SeaGreen;
            TestResult.Text = $"连接成功，模型“{current}”调用正常。可用模型 {models.Count} 个（已加入下拉列表）。";
        }
        catch (Exception ex)
        {
            TestResult.Foreground = Brushes.Firebrick;
            TestResult.Text = "测试失败：" + ex.Message;
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    private async void OnTestOpenAiConnection(object sender, RoutedEventArgs e)
    {
        CollectUnboundValues();
        var button = (Button)sender;
        button.IsEnabled = false;
        OpenAiTestResult.Foreground = Brushes.Gray;
        OpenAiTestResult.Text = "正在测试文本翻译接口…";
        try
        {
            var sw = Stopwatch.StartNew();
            var proxy = _settings.Translation.OpenAiBypassProxy
                ? new ProxySettings { Mode = ProxyMode.None }
                : _settings.Network.ToProxySettings();
            using var http = ProxyHttpClientFactory.Create(proxy, TimeSpan.FromSeconds(Math.Clamp(_settings.Network.TimeoutSeconds, 10, 60)));
            var translator = new OpenAiCompatibleTextTranslator(http, () => _settings.Translation.ToOpenAiTextOptions());
            await translator.TestConnectionAsync();
            OpenAiTestResult.Foreground = Brushes.SeaGreen;
            OpenAiTestResult.Text = $"连接成功（耗时 {sw.ElapsedMilliseconds} ms），模型“{_settings.Translation.OpenAiModel}”工作正常。";
        }
        catch (Exception ex)
        {
            OpenAiTestResult.Foreground = Brushes.Firebrick;
            OpenAiTestResult.Text = "测试失败：" + ex.Message;
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    private async void OnTestOxrConnection(object sender, RoutedEventArgs e)
    {
        CollectUnboundValues();
        var button = (Button)sender;
        button.IsEnabled = false;
        OxrTestResult.Foreground = Brushes.Gray;
        OxrTestResult.Text = "正在测试 OXR 接口连接…";
        try
        {
            var sw = Stopwatch.StartNew();
            using var http = ProxyHttpClientFactory.Create(
                _settings.Network.ToProxySettings(),
                TimeSpan.FromSeconds(Math.Clamp(_settings.Network.TimeoutSeconds, 10, 60)));
            var client = new OxrOcrClient(http, () => _settings.General.ToOxrOptions());
            var res = await client.TestConnectionAsync();
            var serverMs = res.ProcessingTimeMs is > 0 ? $"，服务端耗时 {res.ProcessingTimeMs} ms" : "";
            OxrTestResult.Foreground = Brushes.SeaGreen;
            OxrTestResult.Text = $"连接成功（总耗时 {sw.ElapsedMilliseconds} ms{serverMs}）。";
        }
        catch (Exception ex)
        {
            OxrTestResult.Foreground = Brushes.Firebrick;
            OxrTestResult.Text = "连接失败：" + ex.Message;
        }
        finally
        {
            button.IsEnabled = true;
        }
    }

    private void OnBrowseSaveDir(object sender, RoutedEventArgs e)
    {
        var dialog = new OpenFolderDialog { InitialDirectory = SaveDirBox.Text, Title = "选择截图保存目录" };
        if (dialog.ShowDialog(this) == true)
        {
            SaveDirBox.Text = dialog.FolderName;
            _settings.Capture.SaveDirectory = dialog.FolderName;
        }
    }

    private void OnBrowseOcrModelDir(object sender, RoutedEventArgs e)
    {
        var initial = EffectiveOcrModelsRootDir;
        try { Directory.CreateDirectory(initial); } catch { }
        var dialog = new OpenFolderDialog { InitialDirectory = initial, Title = "选择离线 OCR 模型下载与储存目录" };
        if (dialog.ShowDialog(this) == true)
        {
            OcrModelDirBox.Text = dialog.FolderName;
            _settings.General.OcrModelDirectory = string.Equals(dialog.FolderName, AppPaths.DefaultModelsRootDirectory, StringComparison.OrdinalIgnoreCase)
                ? ""
                : dialog.FolderName;
            UpdateOcrEngineStatus();
        }
    }

    private void OnOpenOcrModelDir(object sender, RoutedEventArgs e)
    {
        var dir = EffectiveOcrModelsRootDir;
        Directory.CreateDirectory(dir);
        Process.Start(new ProcessStartInfo(dir) { UseShellExecute = true });
    }

    private void OnHyperlink(object sender, RequestNavigateEventArgs e)
    {
        Process.Start(new ProcessStartInfo(e.Uri.AbsoluteUri) { UseShellExecute = true });
        e.Handled = true;
    }

    private void OnOpenDataDir(object sender, RoutedEventArgs e)
    {
        Directory.CreateDirectory(AppPaths.DataDirectory);
        Process.Start(new ProcessStartInfo(AppPaths.DataDirectory) { UseShellExecute = true });
    }

    private void OnOpenLogDir(object sender, RoutedEventArgs e)
        => Process.Start(new ProcessStartInfo(Log.Directory) { UseShellExecute = true });

    private async void OnDownloadOcrModels(object sender, RoutedEventArgs e)
    {
        CollectUnboundValues();
        var variant = SelectedOcrVariant;
        var rootDir = EffectiveOcrModelsRootDir;
        DownloadOcrModelsButton.IsEnabled = false;
        OcrModelVariantBox.IsEnabled = false;
        OcrEngineStatusText.Foreground = Brushes.Gray;
        var progress = new Progress<string>(msg => OcrEngineStatusText.Text = msg);
        try
        {
            using var http = ProxyHttpClientFactory.Create(
                _settings.Network.ToProxySettings(),
                TimeSpan.FromSeconds(Math.Max(300, _settings.Network.TimeoutSeconds)));
            await PaddleOcrModelManager.DownloadVariantAsync(http, variant, rootDir, progress);
            WindowsOfflineOcrService.Configure(() => (_settings.General.OcrModelVariant, _settings.General.OcrModelDirectory));
            WindowsOfflineOcrService.ResetPaddleEngineCache();
            UpdateOcrEngineStatus();
        }
        catch (Exception ex)
        {
            OcrEngineStatusText.Foreground = Brushes.Firebrick;
            OcrEngineStatusText.Text = "模型下载失败：" + ex.Message;
        }
        finally
        {
            DownloadOcrModelsButton.IsEnabled = true;
            OcrModelVariantBox.IsEnabled = true;
        }
    }

    private void OnClearData(object sender, RoutedEventArgs e)
    {
        var result = MessageBox.Show(
            this,
            $"确定要清除 PinTrans 留存的所有配置与缓存数据并退出吗？\n\n将会清除：\n• 开机自启注册表项\n• 配置文件、已保存的 API Key 与日志 ({AppPaths.DataDirectory})\n• 单文件运行释放缓存\n\n（软件本体程序文件与已保存的截图图片将保留）",
            "清除留存数据 — PinTrans",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning);
        if (result != MessageBoxResult.OK) return;
        AppUninstaller.CleanDataAndShutdown(deleteExecutable: false);
    }

    private void OnUninstall(object sender, RoutedEventArgs e)
    {
        var exePath = Environment.ProcessPath ?? "PinTrans.exe";
        var result = MessageBox.Show(
            this,
            $"确定要彻底卸载 PinTrans 并清除所有留存数据吗？\n\n将会执行以下操作：\n1. 移除开机自启注册表项\n2. 删除配置文件、已保存的 API Key 与日志 ({AppPaths.DataDirectory})\n3. 清理单文件运行释放缓存\n4. 退出并自动删除本程序文件 ({exePath})\n\n（注：您在图片文件夹中已保存的截图图片不会被删除）",
            "卸载 PinTrans",
            MessageBoxButton.OKCancel,
            MessageBoxImage.Warning);
        if (result != MessageBoxResult.OK) return;
        AppUninstaller.CleanDataAndShutdown(deleteExecutable: true);
    }

    private void OnCancel(object sender, RoutedEventArgs e) => Close();

    private void OnSave(object sender, RoutedEventArgs e)
    {
        // Push pending edits of the focused text box into the binding source.
        if (Keyboard.FocusedElement is TextBox tb) tb.GetBindingExpression(TextBox.TextProperty)?.UpdateSource();
        CollectUnboundValues();

        var gestures = new[] { HotkeyCapture.Gesture, HotkeyTranslate.Gesture, HotkeyOcr.Gesture, HotkeyLong.Gesture, HotkeyFull.Gesture }
            .Where(g => !g.IsEmpty).Select(g => g.ToString()).ToList();
        if (gestures.Count != gestures.Distinct(StringComparer.OrdinalIgnoreCase).Count())
        {
            MessageBox.Show(this, "有重复的快捷键，请修改。", "PinTrans", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }
        if (_settings.Network.ProxyMode is ProxyMode.Http or ProxyMode.Socks5 &&
            (string.IsNullOrWhiteSpace(_settings.Network.ProxyHost) || _settings.Network.ProxyPort is <= 0 or > 65535))
        {
            MessageBox.Show(this, "代理地址或端口无效。", "PinTrans", MessageBoxButton.OK, MessageBoxImage.Warning);
            return;
        }

        var warning = _save(_settings);
        if (warning is not null)
        {
            MessageBox.Show(this, warning, "PinTrans", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        Close();
    }
}
