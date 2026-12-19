using System.Text;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using TokenSnip.App.Services;
using TokenSnip.Core.Abstractions;
using TokenSnip.Core.Models;
using TokenSnip.Core.Services;
using CorePixelRect = TokenSnip.Core.Models.PixelRect;

namespace TokenSnip.App.ViewModels;

public sealed record LayoutChoice(AppLayoutKind Value, string Label)
{
    public override string ToString() => Label;
}

public interface IMainWindowHost
{
    Task HideForCaptureAsync();
    Task RestoreAfterCaptureAsync();
    Task<byte[]?> ShowRegionOverlayAsync(byte[] fullScreenPngBytes);
    Task<string?> PickOpenImageFileAsync();
    Task<string?> PickSaveOutputFileAsync(string suggestedFileName, string extension, string fileTypeName);
}

public sealed partial class MainWindowViewModel : ObservableObject, IDisposable
{
    private readonly IOcrService _ocrService;
    private readonly IScreenCaptureService _captureService;
    private readonly IImageCompactor _compactor;
    private readonly IClipboardService _clipboardService;
    private readonly ISecureEphemeralStore _ephemeralStore;
    private readonly IMainWindowHost _windowHost;

    private readonly Dictionary<string, RegionOverride> _regionOverrides = new(StringComparer.Ordinal);
    private byte[]? _sourcePngBytes;
    private OcrResult? _cachedOcr;
    private CompactionResult? _lastResult;

    private CancellationTokenSource? _loadCts;
    private CancellationTokenSource? _recompactCts;
    private bool _suppressAutoRecompact;
    private bool _isCapturing;
    private bool _disposed;

    public MainWindowViewModel(
        IOcrService ocrService,
        IScreenCaptureService captureService,
        IImageCompactor compactor,
        IClipboardService clipboardService,
        ISecureEphemeralStore ephemeralStore,
        IMainWindowHost windowHost)
    {
        _ocrService = ocrService ?? throw new ArgumentNullException(nameof(ocrService));
        _captureService = captureService ?? throw new ArgumentNullException(nameof(captureService));
        _compactor = compactor ?? throw new ArgumentNullException(nameof(compactor));
        _clipboardService = clipboardService ?? throw new ArgumentNullException(nameof(clipboardService));
        _ephemeralStore = ephemeralStore ?? throw new ArgumentNullException(nameof(ephemeralStore));
        _windowHost = windowHost ?? throw new ArgumentNullException(nameof(windowHost));

        AvailableLayouts =
        [
            new LayoutChoice(AppLayoutKind.Auto, "Layout: Auto Detect"),
            new LayoutChoice(AppLayoutKind.SidebarAndMain, "Sidebar + Main"),
            new LayoutChoice(AppLayoutKind.BrowserOrAppChrome, "App / Browser Chrome"),
            new LayoutChoice(AppLayoutKind.ModalDialog, "Modal Dialog"),
            new LayoutChoice(AppLayoutKind.CenteredDocument, "Centered Document"),
            new LayoutChoice(AppLayoutKind.MultiPaneDashboard, "Multi-Pane Dashboard"),
            new LayoutChoice(AppLayoutKind.DenseTextOrTerminal, "Dense Text / Terminal")
        ];
        _selectedLayoutChoice = AvailableLayouts[0];
    }

    public IReadOnlyList<LayoutChoice> AvailableLayouts { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasNoCapture))]
    [NotifyCanExecuteChangedFor(nameof(ClearCaptureCommand))]
    [NotifyCanExecuteChangedFor(nameof(CopyPrimaryOutputCommand))]
    [NotifyCanExecuteChangedFor(nameof(CopyHybridTextCommand))]
    [NotifyCanExecuteChangedFor(nameof(CopyHybridVisualCommand))]
    [NotifyCanExecuteChangedFor(nameof(SaveOutputCommand))]
    private bool _hasCapture;

    public bool HasNoCapture => !HasCapture;

    [ObservableProperty]
    private string _globalHotkeyLabel = OperatingSystem.IsMacOS() ? "⌥⇧S" : "Alt+Shift+S";

    [ObservableProperty]
    private string _globalHotkeyStatus = "Global hotkey inactive";

    [ObservableProperty]
    private bool _isGlobalHotkeyActive;

    public string SnipRegionTooltip => IsGlobalHotkeyActive
        ? $"Capture a region snip ({GlobalHotkeyLabel} anywhere, or Cmd/Ctrl+N)"
        : "Capture a region snip (Cmd/Ctrl+N)";

    partial void OnIsGlobalHotkeyActiveChanged(bool value) => OnPropertyChanged(nameof(SnipRegionTooltip));
    partial void OnGlobalHotkeyLabelChanged(string value) => OnPropertyChanged(nameof(SnipRegionTooltip));

    public void ConfigureGlobalHotkeyStatus(string shortcutDisplay, bool isRegistered, string? statusNote)
    {
        GlobalHotkeyLabel = shortcutDisplay;
        IsGlobalHotkeyActive = isRegistered;
        GlobalHotkeyStatus = isRegistered
            ? $"Global Hotkey: {shortcutDisplay}"
            : (string.IsNullOrWhiteSpace(statusNote) ? $"Hotkey {shortcutDisplay} unavailable" : statusNote);
    }

    [ObservableProperty]
    private bool _isProcessing;

    [ObservableProperty]
    private string _processingStatus = string.Empty;

    [ObservableProperty]
    private int _compactness = 55;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsLightPreset))]
    [NotifyPropertyChangedFor(nameof(IsBalancedPreset))]
    [NotifyPropertyChangedFor(nameof(IsAggressivePreset))]
    [NotifyPropertyChangedFor(nameof(IsFocusPreset))]
    private CompactionPreset _selectedPreset = CompactionPreset.Balanced;

    public bool IsLightPreset => SelectedPreset == CompactionPreset.Light;
    public bool IsBalancedPreset => SelectedPreset == CompactionPreset.Balanced;
    public bool IsAggressivePreset => SelectedPreset == CompactionPreset.Aggressive;
    public bool IsFocusPreset => SelectedPreset == CompactionPreset.Focus;

    [ObservableProperty]
    private AppLayoutKind _selectedLayoutOverride = AppLayoutKind.Auto;

    [ObservableProperty]
    private LayoutChoice _selectedLayoutChoice;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsCompactImageMode))]
    [NotifyPropertyChangedFor(nameof(IsHybridMode))]
    [NotifyPropertyChangedFor(nameof(IsOcrMarkdownMode))]
    [NotifyPropertyChangedFor(nameof(PrimaryCopyLabel))]
    [NotifyPropertyChangedFor(nameof(OutputModeMetricNote))]
    private OutputMode _selectedOutputMode = OutputMode.CompactImage;

    public bool IsCompactImageMode => SelectedOutputMode == OutputMode.CompactImage;
    public bool IsHybridMode => SelectedOutputMode == OutputMode.Hybrid;
    public bool IsOcrMarkdownMode => SelectedOutputMode == OutputMode.OcrMarkdown;

    public string PrimaryCopyLabel => SelectedOutputMode switch
    {
        OutputMode.CompactImage => "Copy PNG for AI",
        OutputMode.Hybrid => "Copy Hybrid Text",
        OutputMode.OcrMarkdown => "Copy Markdown",
        _ => "Copy for AI"
    };

    public string OutputModeMetricNote => SelectedOutputMode switch
    {
        OutputMode.CompactImage => "Compact PNG",
        OutputMode.Hybrid => "Markdown + Visual Crop",
        OutputMode.OcrMarkdown => "OCR Markdown Only",
        _ => "Compact PNG"
    };

    [ObservableProperty]
    private bool _showCutMap = true;

    [ObservableProperty]
    private bool _collapseEmptyBands = true;

    [ObservableProperty]
    private bool _trimLayoutChrome = true;

    [ObservableProperty]
    private bool _protectAlertsAndVisuals = true;

    [ObservableProperty]
    private bool _snapToAiTileBoundaries = true;

    [ObservableProperty]
    private bool _enhanceTextContrast = true;

    [ObservableProperty]
    private bool _autoRedactSecrets;

    [ObservableProperty]
    private Bitmap? _sourceBitmap;

    [ObservableProperty]
    private Bitmap? _compactedBitmap;

    [ObservableProperty]
    private Bitmap? _hybridVisualBitmap;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(CopyHybridVisualCommand))]
    private bool _hasHybridVisual;

    [ObservableProperty]
    private int _sourceWidth;

    [ObservableProperty]
    private int _sourceHeight;

    [ObservableProperty]
    private IReadOnlyList<CorePixelRect>? _cutBandsHorizontal;

    [ObservableProperty]
    private IReadOnlyList<CorePixelRect>? _cutBandsVertical;

    [ObservableProperty]
    private IReadOnlyList<AnalyzedRegion>? _regions;

    [ObservableProperty]
    private bool _hasCustomOverrides;

    [ObservableProperty]
    private string _detectedLayoutLabel = "—";

    [ObservableProperty]
    private string _ocrEngineSummary = "Offline OCR ready";

    [ObservableProperty]
    private string _extractedMarkdown = string.Empty;

    [ObservableProperty]
    private bool _hasDetectedSecrets;

    [ObservableProperty]
    private string _secretsBannerText = string.Empty;

    [ObservableProperty]
    private string _dimensionsSummary = "No screenshot loaded";

    [ObservableProperty]
    private string _claudeBeforeAfter = "—";

    [ObservableProperty]
    private string _claudeSavingsText = "0%";

    [ObservableProperty]
    private string _openAiBeforeAfter = "—";

    [ObservableProperty]
    private string _openAiSavingsText = "0%";

    [ObservableProperty]
    private string _geminiBeforeAfter = "—";

    [ObservableProperty]
    private string _geminiSavingsText = "0%";

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasStatusMessage))]
    private string _statusMessage = "Ready • Capture, paste (Cmd/Ctrl+V), or drop a screenshot";

    public bool HasStatusMessage => !string.IsNullOrWhiteSpace(StatusMessage);

    partial void OnCompactnessChanged(int value)
    {
        if (_suppressAutoRecompact)
        {
            return;
        }

        SelectedPreset = CompactionPreset.Custom;
        ScheduleRecompact(debounceMs: 100);
    }

    partial void OnSelectedLayoutChoiceChanged(LayoutChoice value)
    {
        if (value is null)
        {
            return;
        }

        if (SelectedLayoutOverride != value.Value)
        {
            SelectedLayoutOverride = value.Value;
        }
    }

    partial void OnSelectedLayoutOverrideChanged(AppLayoutKind value)
    {
        var matching = AvailableLayouts.FirstOrDefault(x => x.Value == value) ?? AvailableLayouts[0];
        if (!Equals(SelectedLayoutChoice, matching))
        {
            SelectedLayoutChoice = matching;
        }

        if (!_suppressAutoRecompact)
        {
            ScheduleRecompact(debounceMs: 20);
        }
    }

    partial void OnSelectedOutputModeChanged(OutputMode value)
    {
        RefreshTokenMetrics();
    }

    partial void OnCollapseEmptyBandsChanged(bool value) => OnToggleChanged();
    partial void OnTrimLayoutChromeChanged(bool value) => OnToggleChanged();
    partial void OnProtectAlertsAndVisualsChanged(bool value) => OnToggleChanged();
    partial void OnSnapToAiTileBoundariesChanged(bool value) => OnToggleChanged();
    partial void OnEnhanceTextContrastChanged(bool value) => OnToggleChanged();
    partial void OnAutoRedactSecretsChanged(bool value) => OnToggleChanged();

    private void OnToggleChanged()
    {
        if (_suppressAutoRecompact)
        {
            return;
        }

        SelectedPreset = CompactionPreset.Custom;
        ScheduleRecompact(debounceMs: 25);
    }

    [RelayCommand]
    private async Task SnipRegionAsync()
    {
        await CaptureWithWindowHideAsync(async () =>
        {
            if (_captureService.SupportsInteractiveRegion)
            {
                return await _captureService.CaptureAsync(CaptureMode.InteractiveRegion);
            }

            var fullScreen = await _captureService.CaptureAsync(CaptureMode.FullScreen);
            if (fullScreen is null || fullScreen.Length == 0)
            {
                return null;
            }

            return await _windowHost.ShowRegionOverlayAsync(fullScreen);
        }, "Region snip");
    }

    [RelayCommand]
    private async Task SnipWindowAsync()
    {
        await CaptureWithWindowHideAsync(
            () => _captureService.CaptureAsync(CaptureMode.Window),
            "Window capture");
    }

    [RelayCommand]
    private async Task SnipFullScreenAsync()
    {
        await CaptureWithWindowHideAsync(
            () => _captureService.CaptureAsync(CaptureMode.FullScreen),
            "Full screen capture");
    }

    [RelayCommand]
    private async Task PasteFromClipboardAsync()
    {
        try
        {
            var pngBytes = await _clipboardService.GetImagePngBytesAsync();
            if (pngBytes is null || pngBytes.Length == 0)
            {
                StatusMessage = "No image found on clipboard";
                return;
            }

            await LoadCaptureBytesAsync(pngBytes, "Clipboard image");
        }
        catch (Exception ex)
        {
            StatusMessage = $"Could not read clipboard image: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task OpenImageFileAsync()
    {
        try
        {
            var path = await _windowHost.PickOpenImageFileAsync();
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            await LoadImageFromPathAsync(path);
        }
        catch (Exception ex)
        {
            StatusMessage = $"Failed to open image: {ex.Message}";
        }
    }

    public async Task LoadImageFromPathAsync(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
        {
            StatusMessage = "Selected image file could not be found";
            return;
        }

        try
        {
            var rawBytes = await File.ReadAllBytesAsync(filePath);
            var pngBytes = AvaloniaClipboardService.EnsurePngBytes(rawBytes);
            if (pngBytes is null || pngBytes.Length == 0)
            {
                StatusMessage = "Unsupported or corrupted image file";
                return;
            }

            await LoadCaptureBytesAsync(pngBytes, Path.GetFileName(filePath));
        }
        catch (Exception ex)
        {
            StatusMessage = $"Failed to load image: {ex.Message}";
        }
    }

    [RelayCommand]
    private async Task LoadDemoSampleAsync()
    {
        try
        {
            var demoBytes = await Task.Run(DemoScreenshotGenerator.GeneratePngBytes);
            await LoadCaptureBytesAsync(demoBytes, "Demo multi-pane screenshot");
        }
        catch (Exception ex)
        {
            StatusMessage = $"Failed to generate demo screenshot: {ex.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(HasCapture))]
    private void ClearCapture()
    {
        CancelPendingWork();

        if (_sourcePngBytes is not null)
        {
            Array.Clear(_sourcePngBytes, 0, _sourcePngBytes.Length);
            _sourcePngBytes = null;
        }

        _cachedOcr = null;
        _lastResult = null;
        _regionOverrides.Clear();

        ReplaceBitmap(SourceBitmap, null, b => SourceBitmap = b);
        ReplaceBitmap(CompactedBitmap, null, b => CompactedBitmap = b);
        ReplaceBitmap(HybridVisualBitmap, null, b => HybridVisualBitmap = b);

        HasCapture = false;
        HasHybridVisual = false;
        HasCustomOverrides = false;
        HasDetectedSecrets = false;
        SecretsBannerText = string.Empty;
        SourceWidth = 0;
        SourceHeight = 0;
        CutBandsHorizontal = null;
        CutBandsVertical = null;
        Regions = null;
        ExtractedMarkdown = string.Empty;
        DetectedLayoutLabel = "—";
        OcrEngineSummary = "Offline OCR ready";
        DimensionsSummary = "No screenshot loaded";
        ClaudeBeforeAfter = "—";
        ClaudeSavingsText = "0%";
        OpenAiBeforeAfter = "—";
        OpenAiSavingsText = "0%";
        GeminiBeforeAfter = "—";
        GeminiSavingsText = "0%";
        IsProcessing = false;
        ProcessingStatus = string.Empty;

        try
        {
            _ephemeralStore.PurgeAll();
        }
        catch
        {
            // Ignore cleanup errors.
        }

        StatusMessage = "Cleared screenshot from memory";
    }

    [RelayCommand]
    private void ApplyPreset(string? presetName)
    {
        if (string.IsNullOrWhiteSpace(presetName)
            || !Enum.TryParse<CompactionPreset>(presetName, ignoreCase: true, out var preset))
        {
            return;
        }

        var presetOptions = CompactionOptions.FromPreset(preset, SelectedOutputMode);

        _suppressAutoRecompact = true;
        try
        {
            SelectedPreset = preset;
            Compactness = presetOptions.Compactness;
            CollapseEmptyBands = presetOptions.CollapseEmptyBands;
            TrimLayoutChrome = presetOptions.TrimLayoutChrome;
            ProtectAlertsAndVisuals = presetOptions.ProtectAlertsAndVisuals;
            SnapToAiTileBoundaries = presetOptions.SnapToAiTileBoundaries;
            EnhanceTextContrast = presetOptions.EnhanceTextContrast;
        }
        finally
        {
            _suppressAutoRecompact = false;
        }

        StatusMessage = $"Applied {preset} preset ({presetOptions.Compactness}% compactness)";
        ScheduleRecompact(debounceMs: 10);
    }

    [RelayCommand]
    private void SelectOutputMode(string? modeName)
    {
        if (string.IsNullOrWhiteSpace(modeName)
            || !Enum.TryParse<OutputMode>(modeName, ignoreCase: true, out var mode))
        {
            return;
        }

        SelectedOutputMode = mode;
    }

    public void CycleRegionOverride(string regionId)
    {
        if (string.IsNullOrWhiteSpace(regionId) || !HasCapture)
        {
            return;
        }

        var current = _regionOverrides.TryGetValue(regionId, out var existing)
            ? existing
            : RegionOverride.Auto;

        var next = current switch
        {
            RegionOverride.Auto => RegionOverride.Keep,
            RegionOverride.Keep => RegionOverride.Cut,
            RegionOverride.Cut => RegionOverride.Redact,
            _ => RegionOverride.Auto
        };

        if (next == RegionOverride.Auto)
        {
            _regionOverrides.Remove(regionId);
        }
        else
        {
            _regionOverrides[regionId] = next;
        }

        HasCustomOverrides = _regionOverrides.Count > 0;
        StatusMessage = next == RegionOverride.Auto
            ? "Region reset to Auto"
            : $"Region override set to {next}";

        ScheduleRecompact(debounceMs: 10);
    }

    [RelayCommand]
    private void RedactAllSecrets()
    {
        if (_lastResult is not null)
        {
            // Ensure no sensitive region is explicitly pinned to Keep when user clicks Redact All.
            foreach (var region in _lastResult.Regions)
            {
                if (region.Kind == RegionKind.SensitiveData)
                {
                    _regionOverrides[region.Id] = RegionOverride.Redact;
                }
            }

            HasCustomOverrides = _regionOverrides.Count > 0;
        }

        _suppressAutoRecompact = true;
        try
        {
            AutoRedactSecrets = true;
        }
        finally
        {
            _suppressAutoRecompact = false;
        }

        StatusMessage = "Redacting all flagged secrets permanently";
        ScheduleRecompact(debounceMs: 10);
    }

    [RelayCommand]
    private void ResetOverrides()
    {
        if (_regionOverrides.Count == 0)
        {
            return;
        }

        _regionOverrides.Clear();
        HasCustomOverrides = false;
        StatusMessage = "Reset all manual region overrides";
        ScheduleRecompact(debounceMs: 10);
    }

    [RelayCommand(CanExecute = nameof(HasCapture))]
    private async Task CopyPrimaryOutputAsync()
    {
        if (_lastResult is null)
        {
            return;
        }

        try
        {
            var result = _lastResult;
            var origClaude = result.OriginalEstimate.TotalClaude;

            switch (SelectedOutputMode)
            {
                case OutputMode.CompactImage:
                {
                    var ok = await _clipboardService.SetPngImageAsync(result.CompactedPngBytes);
                    if (!ok)
                    {
                        StatusMessage = "Could not copy PNG image to clipboard";
                        return;
                    }

                    var afterClaude = result.CompactedEstimate.TotalClaude;
                    var savedPct = (int)Math.Round(TokenEstimator.SavingsPercent(origClaude, afterClaude));
                    StatusMessage = $"Copied Compact PNG ({afterClaude:N0} Claude tokens, {savedPct}% saved)";
                    break;
                }
                case OutputMode.Hybrid:
                {
                    await _clipboardService.SetTextAsync(result.ExtractedMarkdown);
                    var afterClaude = result.HybridEstimate.TotalClaude;
                    var savedPct = (int)Math.Round(TokenEstimator.SavingsPercent(origClaude, afterClaude));
                    StatusMessage = result.HybridVisualOnlyPngBytes is { Length: > 0 }
                        ? $"Copied Hybrid Markdown ({afterClaude:N0} total Claude tokens, {savedPct}% saved) — copy Visual Crop separately if needed"
                        : $"Copied Hybrid Markdown ({afterClaude:N0} Claude tokens, {savedPct}% saved)";
                    break;
                }
                case OutputMode.OcrMarkdown:
                {
                    await _clipboardService.SetTextAsync(result.ExtractedMarkdown);
                    var afterClaude = result.OcrOnlyEstimate.TotalClaude;
                    var savedPct = (int)Math.Round(TokenEstimator.SavingsPercent(origClaude, afterClaude));
                    StatusMessage = $"Copied OCR Markdown ({afterClaude:N0} tokens, {savedPct}% saved)";
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Clipboard copy failed: {ex.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(HasCapture))]
    private async Task CopyHybridTextAsync()
    {
        if (_lastResult is null)
        {
            return;
        }

        try
        {
            await _clipboardService.SetTextAsync(_lastResult.ExtractedMarkdown);
            StatusMessage = $"Copied Extracted Markdown ({_lastResult.OcrOnlyEstimate.TextTokens:N0} text tokens)";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Failed to copy Markdown: {ex.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(CanCopyHybridVisual))]
    private async Task CopyHybridVisualAsync()
    {
        var visualBytes = _lastResult?.HybridVisualOnlyPngBytes;
        if (visualBytes is null || visualBytes.Length == 0)
        {
            return;
        }

        try
        {
            var ok = await _clipboardService.SetPngImageAsync(visualBytes);
            StatusMessage = ok
                ? $"Copied Hybrid Visual Crop ({_lastResult!.HybridVisualWidth} × {_lastResult.HybridVisualHeight} px)"
                : "Could not copy visual crop to clipboard";
        }
        catch (Exception ex)
        {
            StatusMessage = $"Failed to copy visual crop: {ex.Message}";
        }
    }

    private bool CanCopyHybridVisual() => HasCapture && HasHybridVisual;

    [RelayCommand(CanExecute = nameof(HasCapture))]
    private async Task SaveOutputAsync()
    {
        if (_lastResult is null)
        {
            return;
        }

        try
        {
            var timestamp = DateTime.Now.ToString("yyyyMMdd-HHmmss");
            var isImage = SelectedOutputMode == OutputMode.CompactImage;
            var suggestedName = isImage ? $"tokensnip-{timestamp}.png" : $"tokensnip-{timestamp}.md";
            var extension = isImage ? "png" : "md";
            var typeName = isImage ? "PNG Image" : "Markdown Document";

            var path = await _windowHost.PickSaveOutputFileAsync(suggestedName, extension, typeName);
            if (string.IsNullOrWhiteSpace(path))
            {
                return;
            }

            if (isImage)
            {
                await File.WriteAllBytesAsync(path, _lastResult.CompactedPngBytes);
                StatusMessage = $"Saved compact PNG to {Path.GetFileName(path)}";
            }
            else
            {
                await File.WriteAllTextAsync(path, _lastResult.ExtractedMarkdown, Encoding.UTF8);
                StatusMessage = $"Saved Markdown to {Path.GetFileName(path)}";
            }
        }
        catch (Exception ex)
        {
            StatusMessage = $"Save failed: {ex.Message}";
        }
    }

    private async Task CaptureWithWindowHideAsync(Func<Task<byte[]?>> captureFunc, string sourceLabel)
    {
        if (_isCapturing)
        {
            return;
        }

        _isCapturing = true;
        try
        {
            StatusMessage = $"Waiting for {sourceLabel.ToLowerInvariant()}…";
            await _windowHost.HideForCaptureAsync();

            byte[]? captured;
            try
            {
                // Brief pause so macOS/Windows compositor fully hides the main window before capture.
                await Task.Delay(180);
                captured = await captureFunc();
            }
            finally
            {
                await _windowHost.RestoreAfterCaptureAsync();
            }

            if (captured is null || captured.Length == 0)
            {
                StatusMessage = $"{sourceLabel} cancelled";
                return;
            }

            await LoadCaptureBytesAsync(captured, sourceLabel);
        }
        catch (Exception ex)
        {
            await _windowHost.RestoreAfterCaptureAsync();
            StatusMessage = $"{sourceLabel} failed: {ex.Message}";
        }
        finally
        {
            _isCapturing = false;
        }
    }

    private async Task LoadCaptureBytesAsync(byte[] pngBytes, string sourceLabel)
    {
        CancelPendingWork();

        var cts = new CancellationTokenSource();
        _loadCts = cts;
        var ct = cts.Token;

        // Replace in-memory source buffer and clear previous overrides.
        if (_sourcePngBytes is not null)
        {
            Array.Clear(_sourcePngBytes, 0, _sourcePngBytes.Length);
        }

        _sourcePngBytes = pngBytes;
        _cachedOcr = null;
        _regionOverrides.Clear();
        HasCustomOverrides = false;

        var newSourceBitmap = DecodeAvaloniaBitmap(pngBytes);
        ReplaceBitmap(SourceBitmap, newSourceBitmap, b => SourceBitmap = b);

        HasCapture = true;
        IsProcessing = true;
        ProcessingStatus = $"Running offline OCR ({_ocrService.EngineName})…";
        StatusMessage = $"Loaded {sourceLabel} • Analyzing with {_ocrService.EngineName}…";

        try
        {
            var options = BuildCurrentOptions();

            var (ocrResult, compactionResult) = await Task.Run(async () =>
            {
                OcrResult ocr;
                try
                {
                    ocr = await _ocrService.RecognizeAsync(pngBytes, ct);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch
                {
                    ocr = OcrResult.Empty($"{_ocrService.EngineName} (unavailable)");
                }

                ct.ThrowIfCancellationRequested();
                var compacted = _compactor.Compact(pngBytes, ocr, options);
                return (ocr, compacted);
            }, ct);

            if (ct.IsCancellationRequested)
            {
                return;
            }

            _cachedOcr = ocrResult;
            OcrEngineSummary = $"{ocrResult.EngineName} • {ocrResult.Blocks.Count} text blocks • {ocrResult.Elapsed.TotalMilliseconds:0}ms";
            ApplyCompactionResult(compactionResult);
            StatusMessage = $"Ready • {sourceLabel} compacted in {compactionResult.Elapsed.TotalMilliseconds:0}ms";
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer capture or Clear.
        }
        catch (Exception ex)
        {
            StatusMessage = $"Compaction failed: {ex.Message}";
        }
        finally
        {
            if (ReferenceEquals(_loadCts, cts))
            {
                IsProcessing = false;
                ProcessingStatus = string.Empty;
            }
        }
    }

    private void ScheduleRecompact(int debounceMs)
    {
        if (_sourcePngBytes is null || _cachedOcr is null)
        {
            return;
        }

        _recompactCts?.Cancel();
        _recompactCts?.Dispose();
        var cts = new CancellationTokenSource();
        _recompactCts = cts;
        var ct = cts.Token;

        var sourceSnapshot = _sourcePngBytes;
        var ocrSnapshot = _cachedOcr;
        var optionsSnapshot = BuildCurrentOptions();

        _ = RecompactAsync(sourceSnapshot, ocrSnapshot, optionsSnapshot, debounceMs, ct);
    }

    private async Task RecompactAsync(
        byte[] sourceBytes,
        OcrResult ocr,
        CompactionOptions options,
        int debounceMs,
        CancellationToken ct)
    {
        try
        {
            if (debounceMs > 0)
            {
                await Task.Delay(debounceMs, ct);
            }

            IsProcessing = true;
            ProcessingStatus = "Re-compacting…";

            var result = await Task.Run(() => _compactor.Compact(sourceBytes, ocr, options), ct);

            if (ct.IsCancellationRequested)
            {
                return;
            }

            ApplyCompactionResult(result);
        }
        catch (OperationCanceledException)
        {
            // Superseded by a newer slider/toggle change.
        }
        catch (Exception ex)
        {
            StatusMessage = $"Re-compaction error: {ex.Message}";
        }
        finally
        {
            if (!ct.IsCancellationRequested)
            {
                IsProcessing = false;
                ProcessingStatus = string.Empty;
            }
        }
    }

    private CompactionOptions BuildCurrentOptions()
        => new()
        {
            Compactness = Compactness,
            LayoutOverride = SelectedLayoutOverride,
            Mode = SelectedOutputMode,
            CollapseEmptyBands = CollapseEmptyBands,
            TrimLayoutChrome = TrimLayoutChrome,
            ProtectAlertsAndVisuals = ProtectAlertsAndVisuals,
            SnapToAiTileBoundaries = SnapToAiTileBoundaries,
            EnhanceTextContrast = EnhanceTextContrast,
            AutoRedactSecrets = AutoRedactSecrets,
            RegionOverrides = _regionOverrides.Count > 0
                ? new Dictionary<string, RegionOverride>(_regionOverrides, StringComparer.Ordinal)
                : null
        };

    private void ApplyCompactionResult(CompactionResult result)
    {
        _lastResult = result;

        SourceWidth = result.OriginalWidth;
        SourceHeight = result.OriginalHeight;
        CutBandsHorizontal = result.CutBandsHorizontal;
        CutBandsVertical = result.CutBandsVertical;
        Regions = result.Regions;

        var newCompactedBitmap = DecodeAvaloniaBitmap(result.CompactedPngBytes);
        ReplaceBitmap(CompactedBitmap, newCompactedBitmap, b => CompactedBitmap = b);

        var newHybridBitmap = result.HybridVisualOnlyPngBytes is { Length: > 0 }
            ? DecodeAvaloniaBitmap(result.HybridVisualOnlyPngBytes)
            : null;
        ReplaceBitmap(HybridVisualBitmap, newHybridBitmap, b => HybridVisualBitmap = b);
        HasHybridVisual = newHybridBitmap is not null;

        var layoutFriendly = FormatLayoutName(result.Layout.DetectedLayout);
        var confidencePct = (int)Math.Round(Math.Clamp(result.Layout.Confidence, 0f, 1f) * 100f);
        DetectedLayoutLabel = $"{layoutFriendly} ({confidencePct}%)";

        ExtractedMarkdown = result.ExtractedMarkdown;

        var unredactedSecretCount = result.DetectedSecrets.Count;
        var allRedacted = AutoRedactSecrets || (unredactedSecretCount > 0
            && result.Regions.Where(r => r.Kind == RegionKind.SensitiveData).All(r => r.IsRedacted)
            && result.Regions.Any(r => r.Kind == RegionKind.SensitiveData));

        HasDetectedSecrets = unredactedSecretCount > 0 && !allRedacted;
        if (HasDetectedSecrets)
        {
            var kinds = result.DetectedSecrets
                .Select(s => s.PatternName)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .Take(3);
            var noun = unredactedSecretCount == 1 ? "possible secret" : "possible secrets";
            SecretsBannerText = $"Detected {unredactedSecretCount} {noun} ({string.Join(", ", kinds)}). Redact before sharing with AI.";
        }
        else
        {
            SecretsBannerText = string.Empty;
        }

        var areaSavedPct = (int)Math.Round(result.AreaReductionPercent);
        DimensionsSummary = $"{result.OriginalWidth} × {result.OriginalHeight} → {result.OutputWidth} × {result.OutputHeight} (-{areaSavedPct}% px)";

        RefreshTokenMetrics();
    }

    private void RefreshTokenMetrics()
    {
        if (_lastResult is null)
        {
            return;
        }

        var orig = _lastResult.OriginalEstimate;
        var active = SelectedOutputMode switch
        {
            OutputMode.CompactImage => _lastResult.CompactedEstimate,
            OutputMode.Hybrid => _lastResult.HybridEstimate,
            OutputMode.OcrMarkdown => _lastResult.OcrOnlyEstimate,
            _ => _lastResult.CompactedEstimate
        };

        ClaudeBeforeAfter = $"{orig.TotalClaude:N0} → {active.TotalClaude:N0}";
        ClaudeSavingsText = FormatSavingsPill(orig.TotalClaude, active.TotalClaude);

        OpenAiBeforeAfter = $"{orig.TotalOpenAi:N0} → {active.TotalOpenAi:N0}";
        OpenAiSavingsText = FormatSavingsPill(orig.TotalOpenAi, active.TotalOpenAi);

        GeminiBeforeAfter = $"{orig.TotalGemini:N0} → {active.TotalGemini:N0}";
        GeminiSavingsText = FormatSavingsPill(orig.TotalGemini, active.TotalGemini);
    }

    private static string FormatSavingsPill(int before, int after)
    {
        var pct = (int)Math.Round(TokenEstimator.SavingsPercent(before, after));
        return pct > 0 ? $"-{pct}%" : "0%";
    }

    private static string FormatLayoutName(AppLayoutKind kind) => kind switch
    {
        AppLayoutKind.ModalDialog => "Modal Dialog",
        AppLayoutKind.CenteredDocument => "Centered Document",
        AppLayoutKind.SidebarAndMain => "Sidebar + Main",
        AppLayoutKind.BrowserOrAppChrome => "App / Browser Chrome",
        AppLayoutKind.MultiPaneDashboard => "Multi-Pane Dashboard",
        AppLayoutKind.DenseTextOrTerminal => "Dense Text / Terminal",
        AppLayoutKind.Auto => "Auto",
        _ => "General Screen"
    };

    private static Bitmap DecodeAvaloniaBitmap(byte[] pngBytes)
    {
        using var ms = new MemoryStream(pngBytes, writable: false);
        return new Bitmap(ms);
    }

    private static void ReplaceBitmap(Bitmap? oldBitmap, Bitmap? newBitmap, Action<Bitmap?> setter)
    {
        setter(newBitmap);
        if (oldBitmap is not null && !ReferenceEquals(oldBitmap, newBitmap))
        {
            Dispatcher.UIThread.Post(oldBitmap.Dispose, DispatcherPriority.Background);
        }
    }

    private void CancelPendingWork()
    {
        _loadCts?.Cancel();
        _loadCts?.Dispose();
        _loadCts = null;

        _recompactCts?.Cancel();
        _recompactCts?.Dispose();
        _recompactCts = null;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        CancelPendingWork();

        if (_sourcePngBytes is not null)
        {
            Array.Clear(_sourcePngBytes, 0, _sourcePngBytes.Length);
            _sourcePngBytes = null;
        }

        _cachedOcr = null;
        _lastResult = null;
        _regionOverrides.Clear();

        SourceBitmap?.Dispose();
        SourceBitmap = null;
        CompactedBitmap?.Dispose();
        CompactedBitmap = null;
        HybridVisualBitmap?.Dispose();
        HybridVisualBitmap = null;
    }
}
