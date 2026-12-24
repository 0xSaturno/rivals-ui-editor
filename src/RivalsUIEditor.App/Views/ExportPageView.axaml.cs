using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using RivalsUIEditor.App.Controls;
using RivalsUIEditor.App.Services;
using RivalsUIEditor.App.ViewModels;
using RivalsUIEditor.Core.Codecs;
using RivalsUIEditor.Core.Editing;
using RivalsUIEditor.Core.Export;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.Core.Runtime;
using RivalsUIEditor.Core.Sources;
using SkiaSharp;
using UAssetTool.Texture;
using RigRenderOptions = RivalsUIEditor.Core.Runtime.RenderOptions;

namespace RivalsUIEditor.App.Views;

public sealed class TargetAssetRow
{
    public NameplateCatalogEntry Entry { get; }
    public string DisplayName => Entry.DisplayName;
    public string AssetId => string.IsNullOrEmpty(Entry.AssetId) ? Entry.DisplayName : Entry.AssetId;
    public string CategoryBadge => !string.IsNullOrEmpty(Entry.HeroName) ? Entry.HeroName : Entry.Category;
    public bool IsOriginal { get; init; }

    public TargetAssetRow(NameplateCatalogEntry entry)
    {
        Entry = entry;
    }
}

public partial class ExportPageView : UserControl
{
    private MainViewModel? _vm;
    private RigDocument? _boundDoc;
    private GamePaksSource? _paksSource;

    private readonly List<TargetAssetRow> _allTargets = new();
    private NameplateCatalogEntry? _originalEntry;
    private NameplateCatalogEntry? _selectedTarget;

    private bool _initialized;
    private bool _isActive;
    private bool _isUAssetFormat = true;
    private bool _isGifBakeMonitorMode;
    private bool _suppressSelectionEvents = true;
    private bool _suppressOptimizerEvents = true;
    private bool _userEditedOutputDir;
    private bool _suppressOutputDirDirty;
    private string? _lastOutputDir;

    private CancellationTokenSource? _previewCts;
    private RigDocument? _cachedTrimmedDoc;
    private float _cachedTrimStart = -1f;
    private float _cachedTrimEnd = -1f;
    private string? _cachedTrimAnimation;

    // In-game Nameplate Widget preview state & cached assets
    private GamePaksSource? _widgetAssetsSource;
    private readonly WidgetAssetLoader _widgetLoader;
    private bool _widgetSettingsLoaded;
    private bool _suppressWidgetUiEvents;
    private double _widgetFrameClock;
    private NameplateWidgetTextField _inlineEditingField = NameplateWidgetTextField.None;
    private string _inlineOriginalValue = string.Empty;

    private string _widgetLevel = "68";
    private string _widgetPlayerName = "Player";
    private bool _widgetIsSelf = true;
    private string _widgetTitle = "RIVALS' DAY 2026";
    private TitleQuality _widgetTitleQuality = TitleQuality.Purple;
    private string _widgetFrameId = string.Empty;

    // Both are switched off for assets that are no nameplate, and keep their check mark for the next one that is.
    public bool ExportWithWidgetEnabled => ExportApplyWidgetCheck is { IsChecked: true, IsEnabled: true };
    private bool ShowsWidget => PreviewWidgetToggle is { IsChecked: true, IsEnabled: true };

    public event Action? QuickExportAnimatedGifRequested;
    public event Action? QuickExportPngSequenceRequested;
    public event Action? QuickExportFramePngRequested;
    public event Action? QuickExportAtlasPngRequested;
    public event Action? QuickExportSkelRequested;
    public event Action? QuickExportSpineJsonRequested;
    public event Action? QuickExportAtlasTextRequested;

    private bool HasCustomWorkArea =>
        _boundDoc != null && _boundDoc.WorkAreaEnabled && _boundDoc.WorkAreaEnd > _boundDoc.WorkAreaStart + 0.02f;

    private bool ShouldTrimToWorkArea =>
        HasCustomWorkArea && (TrimToWorkAreaCheck?.IsChecked ?? true);

    private bool HasMediaClips => _boundDoc?.MediaClips.Count > 0;

    public ExportPageView()
    {
        _widgetLoader = new WidgetAssetLoader(SetStatusMessage);
        InitializeComponent();

        ExportViewport.IsReadOnlyPreview = true;
        ExportViewport.WidgetTextFieldClicked += OnWidgetTextFieldClicked;
        ExportViewport.CameraChanged += () =>
        {
            if (_inlineEditingField != NameplateWidgetTextField.None)
                CommitInlineWidgetEdit();
        };

        ExportPlayheadScrubber.ScrubStarted += () =>
        {
            if (_vm != null) _vm.IsPlaying = false;
        };

        OutputDirBox.TextChanged += (_, _) =>
        {
            if (!_suppressOutputDirDirty)
                _userEditedOutputDir = true;
        };

        WidgetInlineTextBox.TextChanged += (_, _) =>
        {
            if (_inlineEditingField != NameplateWidgetTextField.Level) return;
            string cur = WidgetInlineTextBox.Text ?? string.Empty;
            string clean = SanitizeLevelText(cur);
            if (!string.Equals(cur, clean, StringComparison.Ordinal))
            {
                int caret = Math.Min(WidgetInlineTextBox.CaretIndex, clean.Length);
                WidgetInlineTextBox.Text = clean;
                WidgetInlineTextBox.CaretIndex = caret;
            }
        };

        DetachedFromVisualTree += (_, _) =>
        {
            Deactivate();
            _widgetLoader.Clear();
        };
        _initialized = true;
    }

    /// <summary>
    /// Activates the Export page for the currently loaded document and attaches the realtime preview canvas.
    /// </summary>
    public async void Activate(MainViewModel vm, IReadOnlyList<(RigState Rig, bool BehindActive, bool IsBroken)>? compositeLayers)
    {
        _vm = vm;
        _isActive = true;
        var newPaksSource = vm.ActiveSource as GamePaksSource;
        if (!ReferenceEquals(_widgetAssetsSource, newPaksSource))
        {
            _widgetLoader.Clear();
            _widgetAssetsSource = newPaksSource;
        }
        _paksSource = newPaksSource;

        var doc = vm.CurrentDocument;
        bool docChanged = !ReferenceEquals(_boundDoc, doc);
        _boundDoc = doc;

        // Always invalidate cached trimmed copy when re-entering Export because edits may have happened in Editor
        _cachedTrimmedDoc = null;

        if (!_widgetSettingsLoaded)
            LoadWidgetSettingsFromVm(vm.Settings);

        if (doc == null || vm.CurrentRigState == null)
        {
            ExportViewport.SetRigState(null);
            ExportViewport.SetCompositeLayers(null);
            GifPreviewCanvas.SetPreview(null);
            FullGifBakePreview.SetPreview(null);
            return;
        }

        // Attach realtime viewport & composite layers
        ApplyPreviewViewportOptions();
        ExportViewport.SetRigState(vm.CurrentRigState, zoomToFit: true);
        ExportViewport.SetCompositeLayers(compositeLayers);
        ExportViewport.InvalidateWidgetPlacement();
        PushWidgetStateToViewport();

        if (ShowsWidget)
            _ = EnsureWidgetAssetsLoadedAsync();

        if (docChanged)
        {
            _userEditedOutputDir = false;
            _selectedTarget = null;
            _lastOutputDir = null;
            OpenFolderBtn.IsVisible = false;
            StatusOutputText.IsVisible = false;
            StatusOutputText.Text = string.Empty;

            if (!string.IsNullOrWhiteSpace(vm.Settings.LastExportDirectory))
            {
                SetOutputDirProgrammatically(vm.Settings.LastExportDirectory);
                _userEditedOutputDir = true;
            }
            else
            {
                string baseName = SanitizeFolderName(doc.UeMetadata?.DisplayName ?? "CustomNameplate");
                SetOutputDirProgrammatically(Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    baseName + "_export"));
            }

            SetFormatMode(_paksSource != null);
            SetMonitorMode(gifBakeMode: false);
        }

        // Sync Time Range & Work Area immediately
        SyncWorkAreaSummary(expandIfCustom: true);

        // Sync GIF Optimizer section immediately
        SyncGifOptimizerState(resetSlidersFromClip: docChanged);

        // Run format roundtrip check immediately (before any async Pak discovery)
        RunValidationPreview();
        ExportViewport.InvalidateVisual();

        // Populate target catalog (refresh if empty or doc changed)
        if (docChanged || _allTargets.Count == 0)
        {
            PopulateTargetCatalog(vm.AllCatalogEntries);
            if (_allTargets.Count == 0 && _paksSource != null)
                await LoadTargetsFromPaksAsync();
        }
        else
        {
            UpdateTargetStatusBanner();
        }
    }

    /// <summary>
    /// Releases Export monitor Skia GPU/RAM caches and stops preview timers when switching away from Export.
    /// </summary>
    public void Deactivate()
    {
        CommitInlineWidgetEdit();
        _isActive = false;
        _previewCts?.Cancel();
        _widgetLoader.Cancel();
        _cachedTrimmedDoc = null;
        ExportViewport.SetRigState(null);
        ExportViewport.SetCompositeLayers(null);
        GifPreviewCanvas.SetPreview(null);
        FullGifBakePreview.SetPreview(null);
    }

    public void TickWidgetAnimation(double deltaSeconds)
    {
        if (!_isActive || _isGifBakeMonitorMode) return;
        if (!ShowsWidget) return;

        bool hasDynamicFrame = _widgetLoader.ActiveFrame is { Descriptor.IsDynamic: true };
        bool hasAnimatedTitle = _widgetTitleQuality == TitleQuality.Orange && !string.IsNullOrEmpty(_widgetTitle);
        if (!hasDynamicFrame && !hasAnimatedTitle) return;

        bool isPlaying = _vm?.IsPlaying ?? true;
        double speed = _vm?.PlaybackSpeed ?? 1.0;
        if (isPlaying && deltaSeconds > 0.0)
        {
            _widgetFrameClock += deltaSeconds * speed;
            if (hasDynamicFrame)
                _widgetLoader.ActiveFrame!.EvaluateAtTime((float)_widgetFrameClock);
            ExportViewport.SetWidgetAnimationTime((float)_widgetFrameClock);
            ExportViewport.RequestDeferredRedraw();
        }
    }

    public void FlushPreviewRedraw()
    {
        if (!_isActive || _isGifBakeMonitorMode) return;
        ExportViewport.FlushPendingRedraw();
    }

    public void InvalidatePreview()
    {
        if (!_isActive || _isGifBakeMonitorMode) return;
        ExportViewport.InvalidateVisual();
    }

    public void UpdateCompositeLayers(IReadOnlyList<(RigState Rig, bool BehindActive, bool IsBroken)>? layers)
    {
        if (!_isActive) return;
        ExportViewport.SetCompositeLayers(layers);
        PushWidgetStateToViewport();
    }

    public void OnWorkAreaUpdated()
    {
        if (!_isActive) return;
        _cachedTrimmedDoc = null;
        SyncWorkAreaSummary(expandIfCustom: false);
        if (HasMediaClips)
            ScheduleGifPreviewRefresh(immediate: false);
    }

    public void ZoomToFit() => ExportViewport.ZoomToFit();
    public void ZoomTo100() => ExportViewport.ZoomTo100();

    public async Task<byte[]?> CaptureCurrentFramePngAsync(int width = 1600, int height = 800, bool? includeWidgetOverride = null)
    {
        bool useWidget = includeWidgetOverride ?? ExportWithWidgetEnabled;
        if (useWidget)
        {
            CommitInlineWidgetEdit();
            await EnsureWidgetAssetsLoadedAsync();
            PushWidgetStateToViewport();
            return ExportViewport.CaptureCurrentFramePng(width: 1260, height: 500, includeWidget: true, backgroundColor: SKColors.Transparent);
        }
        return ExportViewport.CaptureCurrentFramePng(width, height, includeWidget: false);
    }

    public async Task<MediaWidgetExportContext?> BuildMediaWidgetExportContextAsync()
    {
        if (!ExportWithWidgetEnabled || _vm == null) return null;
        CommitInlineWidgetEdit();
        await EnsureWidgetAssetsLoadedAsync();

        return new MediaWidgetExportContext
        {
            WidgetState = BuildCurrentWidgetState(),
            CommonAssets = _widgetLoader.CommonAssets,
            Is3DNameplate = _vm.HasCompositeGroup,
            PrimaryIsBroken = _vm.IsActiveCompositeLayerBroken,
            CompositeLayers = _vm.BuildWidgetCompositeExportInputs()
        };
    }

    // =========================================================================
    // Realtime Preview Monitor Controls
    // =========================================================================

    private void ApplyPreviewViewportOptions()
    {
        if (!_initialized || ExportViewport == null) return;
        bool isNameplate = GamePaksSource.IsNameplate(_vm?.CurrentDocument?.UeMetadata);
        PreviewCutoutClipToggle.IsEnabled = PreviewSafeFrameToggle.IsEnabled = PreviewWidgetToggle.IsEnabled = ExportApplyWidgetCheck.IsEnabled = isNameplate;
        WidgetControlBar.IsVisible = ShowsWidget;
        bool clipToCutout = isNameplate && (PreviewCutoutClipToggle.IsChecked ?? true);
        bool showSafeFrame = isNameplate && (PreviewSafeFrameToggle.IsChecked ?? true);
        bool useClip = PreviewClipToggle?.IsChecked ?? true;
        var bg = (PreviewBgCombo?.SelectedIndex ?? 1) switch
        {
            0 => ViewportBackgroundMode.Checker,
            2 => ViewportBackgroundMode.Black,
            3 => ViewportBackgroundMode.Light,
            _ => ViewportBackgroundMode.Dark
        };

        var opts = new RigRenderOptions
        {
            ShowImages = true,
            ShowBones = false,
            ShowMeshWireframe = false,
            ShowClippingMasks = false,
            ShowNameplateFrame = showSafeFrame,
            ClipToNameplateCutout = clipToCutout,
            UseClipping = useClip,
            DisableConstraints = _vm?.DisableConstraints ?? false,
            SilhouetteMode = false,
            GhostingEnabled = false,
            FlipX = _vm?.FlipX ?? false,
            SelectedBoneIndex = -1,
            SelectedSlotIndex = -1
        };

        ExportViewport.UpdateOptions(opts, bg);
    }

    private void SetMonitorMode(bool gifBakeMode)
    {
        _isGifBakeMonitorMode = gifBakeMode && HasMediaClips;
        ExportViewport.IsVisible = !_isGifBakeMonitorMode;
        FullGifBakePreview.IsVisible = _isGifBakeMonitorMode;

        MonitorLiveRigBtn.Classes.Set("active", !_isGifBakeMonitorMode);
        MonitorGifBakeBtn.Classes.Set("active", _isGifBakeMonitorMode);
    }

    private void OnPreviewZoomFitClick(object? sender, RoutedEventArgs e) => ExportViewport.ZoomToFit();
    private void OnPreviewZoom100Click(object? sender, RoutedEventArgs e) => ExportViewport.ZoomTo100();
    private void OnPreviewOptionChanged(object? sender, RoutedEventArgs e) => ApplyPreviewViewportOptions();
    private void OnPreviewBgChanged(object? sender, SelectionChangedEventArgs e) => ApplyPreviewViewportOptions();
    private void OnMonitorModeLiveClick(object? sender, RoutedEventArgs e) => SetMonitorMode(gifBakeMode: false);
    private void OnMonitorModeGifBakeClick(object? sender, RoutedEventArgs e) => SetMonitorMode(gifBakeMode: true);

    // =========================================================================
    // In-Game Nameplate Widget Preview & Direct Click-to-Edit Text Fields
    // =========================================================================

    private void LoadWidgetSettingsFromVm(EditorSettings s)
    {
        _widgetSettingsLoaded = true;
        _suppressWidgetUiEvents = true;
        try
        {
            _widgetLevel = SanitizeLevelText(s.WidgetLevel);
            if (string.IsNullOrEmpty(_widgetLevel)) _widgetLevel = "68";
            _widgetPlayerName = string.IsNullOrWhiteSpace(s.WidgetPlayerName) ? "Player" : s.WidgetPlayerName;
            _widgetIsSelf = s.WidgetIsSelf;
            _widgetTitle = s.WidgetTitle ?? string.Empty;
            _widgetTitleQuality = (TitleQuality)Math.Clamp(s.WidgetTitleQuality, 0, 2);
            _widgetFrameId = s.WidgetFrameId ?? string.Empty;

            if (PreviewWidgetToggle != null) PreviewWidgetToggle.IsChecked = s.WidgetPreviewEnabled;
            if (WidgetQualityCombo != null) WidgetQualityCombo.SelectedIndex = (int)_widgetTitleQuality;
            if (WidgetIsSelfToggle != null) WidgetIsSelfToggle.IsChecked = _widgetIsSelf;
            if (WidgetIsSelfLabel != null) WidgetIsSelfLabel.Text = _widgetIsSelf ? "Self" : "Other";
        }
        finally
        {
            _suppressWidgetUiEvents = false;
        }
    }

    private void SaveWidgetSettingsToVm()
    {
        if (_vm?.Settings == null) return;
        var s = _vm.Settings;
        s.WidgetPreviewEnabled = PreviewWidgetToggle?.IsChecked ?? false;
        s.WidgetLevel = _widgetLevel;
        s.WidgetPlayerName = _widgetPlayerName;
        s.WidgetIsSelf = _widgetIsSelf;
        s.WidgetTitle = _widgetTitle;
        s.WidgetTitleQuality = (int)_widgetTitleQuality;
        s.WidgetFrameId = _widgetFrameId;
        s.Save();
    }

    private NameplateWidgetState BuildCurrentWidgetState() =>
        new(_widgetLevel, _widgetPlayerName, _widgetIsSelf, _widgetTitle, _widgetTitleQuality, _widgetLoader.ActiveFrame, AnimationTime: (float)_widgetFrameClock);

    private void PushWidgetStateToViewport()
    {
        if (!_initialized || ExportViewport == null) return;
        ExportViewport.SetWidgetPreview(
            ShowsWidget,
            BuildCurrentWidgetState(),
            _widgetLoader.CommonAssets,
            _vm?.HasCompositeGroup ?? false,
            _vm?.IsActiveCompositeLayerBroken ?? false);
    }

    private async Task EnsureWidgetAssetsLoadedAsync()
    {
        var shownFrame = _widgetLoader.ActiveFrame;
        if (await _widgetLoader.EnsureLoadedAsync(_paksSource, _widgetFrameId, ShowWidgetFrameOptions))
            ShowLoadedWidget(restartFrame: !ReferenceEquals(shownFrame, _widgetLoader.ActiveFrame));
    }

    private void ShowWidgetFrameOptions(IReadOnlyList<WidgetFrameOption> options, WidgetFrameOption selected)
    {
        _suppressWidgetUiEvents = true;
        try
        {
            WidgetFrameCombo.ItemsSource = options;
            WidgetFrameCombo.SelectedItem = selected;
        }
        finally
        {
            _suppressWidgetUiEvents = false;
        }
    }

    private void ShowLoadedWidget(bool restartFrame)
    {
        if (restartFrame)
        {
            _widgetFrameClock = _vm?.CurrentTime ?? 0.0;
            _widgetLoader.ActiveFrame?.EvaluateAtTime((float)_widgetFrameClock);
        }
        PushWidgetStateToViewport();
    }

    private async void OnPreviewWidgetToggled(object? sender, RoutedEventArgs e)
    {
        if (!_initialized || _suppressWidgetUiEvents) return;
        bool on = PreviewWidgetToggle?.IsChecked ?? false;
        if (!on) CommitInlineWidgetEdit();
        if (WidgetControlBar != null) WidgetControlBar.IsVisible = on;
        if (on && ExportApplyWidgetCheck != null)
            ExportApplyWidgetCheck.IsChecked = true;

        SaveWidgetSettingsToVm();
        PushWidgetStateToViewport();

        if (on)
            await EnsureWidgetAssetsLoadedAsync();
    }

    private async void OnWidgetFrameSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_initialized || _suppressWidgetUiEvents) return;
        var opt = WidgetFrameCombo?.SelectedItem as WidgetFrameOption;
        _widgetFrameId = opt?.RowId ?? string.Empty;
        SaveWidgetSettingsToVm();

        if (await _widgetLoader.SelectFrameAsync(_paksSource, opt?.Descriptor))
            ShowLoadedWidget(restartFrame: true);
    }

    private void OnWidgetQualityChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_initialized || _suppressWidgetUiEvents) return;
        _widgetTitleQuality = (TitleQuality)Math.Clamp(WidgetQualityCombo?.SelectedIndex ?? 0, 0, 2);
        SaveWidgetSettingsToVm();
        PushWidgetStateToViewport();
    }

    private void OnWidgetSelfToggled(object? sender, RoutedEventArgs e)
    {
        if (!_initialized || _suppressWidgetUiEvents) return;
        _widgetIsSelf = WidgetIsSelfToggle?.IsChecked ?? true;
        if (WidgetIsSelfLabel != null) WidgetIsSelfLabel.Text = _widgetIsSelf ? "Self" : "Other";
        SaveWidgetSettingsToVm();
        PushWidgetStateToViewport();
    }

    private void OnWidgetTextFieldClicked(NameplateWidgetTextField field, Rect screenRect, float fontSizePx)
    {
        if (field == NameplateWidgetTextField.None) return;
        if (_inlineEditingField != NameplateWidgetTextField.None)
            CommitInlineWidgetEdit();

        _inlineEditingField = field;
        _inlineOriginalValue = field switch
        {
            NameplateWidgetTextField.Level => _widgetLevel,
            NameplateWidgetTextField.PlayerName => _widgetPlayerName,
            NameplateWidgetTextField.Title => _widgetTitle,
            _ => string.Empty
        };

        bool isDarkBg = _widgetLoader.ActiveFrame?.Descriptor.IsDarkBg ?? true;
        string hexColor = field switch
        {
            NameplateWidgetTextField.Level => "#BEBFCB",
            NameplateWidgetTextField.PlayerName => _widgetIsSelf ? "#D0C38C" : "#BEBFCB",
            NameplateWidgetTextField.Title => _widgetTitleQuality switch
            {
                TitleQuality.Purple => isDarkBg ? "#CF96FF" : "#A659E7",
                TitleQuality.Orange => "#FFC400",
                _ => "#BEBFCB"
            },
            _ => "#F1F5F9"
        };

        double boxWidth = field switch
        {
            NameplateWidgetTextField.Level => Math.Max(screenRect.Width + 14, 52),
            NameplateWidgetTextField.PlayerName => Math.Max(screenRect.Width + 32, 160),
            NameplateWidgetTextField.Title => Math.Max(screenRect.Width + 32, 180),
            _ => screenRect.Width
        };
        double maxAvailW = Math.Max(60, ExportViewport.Bounds.Width - 16);
        boxWidth = Math.Min(boxWidth, maxAvailW);

        double left = field == NameplateWidgetTextField.Title
            ? Math.Max(8, screenRect.Right - boxWidth)
            : Math.Clamp(screenRect.X, 8, Math.Max(8, ExportViewport.Bounds.Width - boxWidth - 8));
        double top = Math.Clamp(screenRect.Y - 2, 4, Math.Max(4, ExportViewport.Bounds.Height - screenRect.Height - 4));

        WidgetInlineTextBox.MaxLength = field switch
        {
            NameplateWidgetTextField.Level => 4,
            NameplateWidgetTextField.PlayerName => 32,
            NameplateWidgetTextField.Title => 48,
            _ => 48
        };
        WidgetInlineTextBox.Text = field == NameplateWidgetTextField.Level
            ? SanitizeLevelText(_inlineOriginalValue)
            : _inlineOriginalValue;
        WidgetInlineTextBox.FontSize = Math.Clamp(fontSizePx * 0.78, 11, 56);
        WidgetInlineTextBox.Foreground = new SolidColorBrush(Color.Parse(hexColor));
        WidgetInlineTextBox.Width = boxWidth;
        WidgetInlineTextBox.Height = Math.Max(screenRect.Height + 4, 24);
        WidgetInlineTextBox.HorizontalContentAlignment = field == NameplateWidgetTextField.Title
            ? HorizontalAlignment.Right
            : HorizontalAlignment.Left;
        WidgetInlineTextBox.Watermark = field switch
        {
            NameplateWidgetTextField.Level => "Lv",
            NameplateWidgetTextField.PlayerName => "Player Name",
            NameplateWidgetTextField.Title => "Title",
            _ => string.Empty
        };

        Canvas.SetLeft(WidgetInlineTextBox, left);
        Canvas.SetTop(WidgetInlineTextBox, top);
        WidgetInlineEditorCanvas.IsVisible = true;
        ExportViewport.SetWidgetEditingField(field);

        Dispatcher.UIThread.Post(() =>
        {
            WidgetInlineTextBox.Focus();
            WidgetInlineTextBox.SelectAll();
        }, DispatcherPriority.Input);
    }

    private void OnWidgetInlineKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
        {
            CommitInlineWidgetEdit();
            ExportViewport.Focus();
            e.Handled = true;
        }
        else if (e.Key == Key.Escape)
        {
            CancelInlineWidgetEdit();
            ExportViewport.Focus();
            e.Handled = true;
        }
    }

    private void OnWidgetInlineLostFocus(object? sender, RoutedEventArgs e)
    {
        if (_inlineEditingField != NameplateWidgetTextField.None)
            CommitInlineWidgetEdit();
    }

    private void CommitInlineWidgetEdit()
    {
        if (_inlineEditingField == NameplateWidgetTextField.None) return;
        var field = _inlineEditingField;
        string val = WidgetInlineTextBox?.Text ?? string.Empty;
        _inlineEditingField = NameplateWidgetTextField.None;

        switch (field)
        {
            case NameplateWidgetTextField.Level:
                _widgetLevel = SanitizeLevelText(val);
                break;
            case NameplateWidgetTextField.PlayerName:
                _widgetPlayerName = val.Trim();
                break;
            case NameplateWidgetTextField.Title:
                _widgetTitle = val.Trim();
                break;
        }

        if (WidgetInlineEditorCanvas != null)
            WidgetInlineEditorCanvas.IsVisible = false;
        ExportViewport.SetWidgetEditingField(NameplateWidgetTextField.None);
        SaveWidgetSettingsToVm();
        PushWidgetStateToViewport();
    }

    private static string SanitizeLevelText(string? raw)
    {
        if (string.IsNullOrEmpty(raw)) return string.Empty;
        Span<char> buf = stackalloc char[4];
        int len = 0;
        for (int i = 0; i < raw.Length && len < 4; i++)
        {
            char c = raw[i];
            if (c >= '0' && c <= '9')
                buf[len++] = c;
        }
        return new string(buf[..len]);
    }

    private void CancelInlineWidgetEdit()
    {
        if (_inlineEditingField == NameplateWidgetTextField.None) return;
        _inlineEditingField = NameplateWidgetTextField.None;
        if (WidgetInlineEditorCanvas != null)
            WidgetInlineEditorCanvas.IsVisible = false;
        ExportViewport.SetWidgetEditingField(NameplateWidgetTextField.None);
        PushWidgetStateToViewport();
    }

    private void OnEmptyBrowseExplorerClick(object? sender, RoutedEventArgs e)
    {
        if (_vm != null) _vm.SelectedMainTabIndex = 0;
    }

    // =========================================================================
    // Format, Output Directory & Work Area State
    // =========================================================================

    private void SetFormatMode(bool isUAsset)
    {
        _isUAssetFormat = isUAsset;
        FormatUAssetBtn.Classes.Set("active", isUAsset);
        FormatRawBtn.Classes.Set("active", !isUAsset);

        TargetPickerExpander.IsVisible = isUAsset;
        UAssetOptionsExpander.IsVisible = isUAsset;

        ExportBtnLabel.Text = isUAsset ? "Export UAssets" : "Export Spine";
    }

    private void SetOutputDirProgrammatically(string path)
    {
        _suppressOutputDirDirty = true;
        try
        {
            OutputDirBox.Text = path;
        }
        finally
        {
            _suppressOutputDirDirty = false;
        }
    }

    private void SyncWorkAreaSummary(bool expandIfCustom)
    {
        if (_boundDoc == null) return;

        bool hasCustom = HasCustomWorkArea;
        if (expandIfCustom && hasCustom)
            TimeRangeExpander.IsExpanded = true;

        TrimToWorkAreaCheck.IsEnabled = hasCustom;
        if (!hasCustom)
        {
            double fullDur = _vm?.EffectiveLoopEnd ?? 0;
            TimeRangeHeaderSummary.Text = $"Full ({fullDur:0.00}s)";
            MonitorRangeText.Text = $"Full · {fullDur:0.00}s";
            MonitorRangePill.Background = new SolidColorBrush(Color.Parse("#1A2233"));
            MonitorRangePill.BorderBrush = new SolidColorBrush(Color.Parse("#2E3A54"));
            MonitorRangeText.Foreground = new SolidColorBrush(Color.Parse("#CBD5E1"));
        }
        else
        {
            float span = _boundDoc.WorkAreaEnd - _boundDoc.WorkAreaStart;
            bool trimming = ShouldTrimToWorkArea;
            TimeRangeHeaderSummary.Text = trimming
                ? $"{_boundDoc.WorkAreaStart:0.00}s–{_boundDoc.WorkAreaEnd:0.00}s ({span:0.00}s)"
                : $"Full (Work Area ignored)";
            MonitorRangeText.Text = trimming
                ? $"In {_boundDoc.WorkAreaStart:0.00}s → Out {_boundDoc.WorkAreaEnd:0.00}s"
                : $"Full · {(_vm?.EffectiveLoopEnd ?? 0):0.00}s";
            MonitorRangePill.Background = new SolidColorBrush(Color.Parse(trimming ? "#1814B8A6" : "#1A2233"));
            MonitorRangePill.BorderBrush = new SolidColorBrush(Color.Parse(trimming ? "#552DD4BF" : "#2E3A54"));
            MonitorRangeText.Foreground = new SolidColorBrush(Color.Parse(trimming ? "#5EEAD4" : "#CBD5E1"));
        }
    }

    private RigDocument GetEffectiveSourceDoc() => GetEffectiveSourceDoc(ShouldTrimToWorkArea);

    private RigDocument GetEffectiveSourceDoc(bool trimToWorkArea)
    {
        if (_boundDoc == null) return new RigDocument();
        if (!trimToWorkArea) return _boundDoc;
        string? animation = _vm?.ActiveAnimation?.Name;
        if (_cachedTrimmedDoc != null &&
            _cachedTrimAnimation == animation &&
            MathF.Abs(_cachedTrimStart - _boundDoc.WorkAreaStart) < 1e-4f &&
            MathF.Abs(_cachedTrimEnd - _boundDoc.WorkAreaEnd) < 1e-4f)
            return _cachedTrimmedDoc;

        _cachedTrimStart = _boundDoc.WorkAreaStart;
        _cachedTrimEnd = _boundDoc.WorkAreaEnd;
        _cachedTrimAnimation = animation;
        _cachedTrimmedDoc = AnimationRegionTrimmer.TrimDocumentToRegion(_boundDoc, _boundDoc.WorkAreaStart, _boundDoc.WorkAreaEnd, animation);
        return _cachedTrimmedDoc;
    }

    private void OnSelectFormatUAssetClick(object? sender, RoutedEventArgs e) => SetFormatMode(true);
    private void OnSelectFormatRawClick(object? sender, RoutedEventArgs e) => SetFormatMode(false);

    private void OnWorkAreaTrimChanged(object? sender, RoutedEventArgs e)
    {
        if (!_isActive) return;
        SyncWorkAreaSummary(expandIfCustom: false);
        if (HasMediaClips)
            ScheduleGifPreviewRefresh(immediate: true);
    }

    // =========================================================================
    // Validation
    // =========================================================================

    private void RunValidationPreview()
    {
        if (_boundDoc == null) return;
        var val = RigValidator.ValidateAndSerialize(_boundDoc);
        if (val.HasErrors)
        {
            ValidationBanner.IsVisible = true;
            ValidationBanner.Background = new SolidColorBrush(Color.Parse("#22EF4444"));
            ValidationBanner.BorderBrush = new SolidColorBrush(Color.Parse("#88EF4444"));
            ValidationIcon.Foreground = new SolidColorBrush(Color.Parse("#F87171"));
            ValidationText.Text = "Format roundtrip failed: " + string.Join(" | ", val.Issues.Where(i => i.IsError).Select(i => i.Message));
            ExportBtn.IsEnabled = false;
        }
        else
        {
            ValidationBanner.IsVisible = false;
            ExportBtn.IsEnabled = true;
        }
    }

    private void OnRevalidateClick(object? sender, RoutedEventArgs e) => RunValidationPreview();

    // =========================================================================
    // Target In-Game Asset Catalog
    // =========================================================================

    private void PopulateTargetCatalog(IReadOnlyList<NameplateCatalogEntry>? entries)
    {
        _allTargets.Clear();
        _originalEntry = null;
        ulong origPkgId = _boundDoc?.UeMetadata?.SkeletonPackageId ?? 0;

        if (entries != null)
        {
            foreach (var e in entries)
            {
                if (e.SkeletonPackageId == 0) continue;
                bool isOrig = origPkgId != 0 && e.SkeletonPackageId == origPkgId;
                if (isOrig) _originalEntry = e;
                _allTargets.Add(new TargetAssetRow(e) { IsOriginal = isOrig });
            }
        }

        if (_originalEntry != null)
            _selectedTarget = _originalEntry;

        ApplyTargetFilter();
        UpdateTargetStatusBanner();
    }

    private async Task LoadTargetsFromPaksAsync()
    {
        if (_paksSource == null) return;
        TargetStatusText.Text = "Loading Game Paks...";
        try
        {
            var discovered = await _paksSource.DiscoverAsync();
            if (_isActive)
                PopulateTargetCatalog(discovered);
        }
        catch (Exception ex)
        {
            TargetStatusText.Text = $"Catalog error: {ex.Message}";
        }
    }

    private void ApplyTargetFilter()
    {
        if (TargetAssetListBox == null) return;
        string q = TargetSearchBox?.Text?.Trim() ?? string.Empty;
        int scope = TargetScopeCombo?.SelectedIndex ?? 0;

        IEnumerable<TargetAssetRow> seq = _allTargets;
        seq = scope switch
        {
            0 => seq.Where(r => IsNameplateEntry(r.Entry)),
            2 => seq.Where(r => r.Entry.Category.Equals("Common", StringComparison.OrdinalIgnoreCase)),
            3 => seq.Where(r => r.Entry.Category.Equals("Activity", StringComparison.OrdinalIgnoreCase)),
            4 => seq.Where(r => r.Entry.Category.Equals("Mall", StringComparison.OrdinalIgnoreCase)),
            5 => seq.Where(r => r.Entry.Category.Equals("Mood", StringComparison.OrdinalIgnoreCase)),
            6 => seq.Where(r => r.Entry.Category.Equals("Pendant", StringComparison.OrdinalIgnoreCase)),
            7 => seq.Where(r => r.Entry.Category.Equals("System", StringComparison.OrdinalIgnoreCase)),
            _ => seq
        };

        if (!string.IsNullOrEmpty(q))
        {
            seq = seq.Where(r =>
                r.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.AssetId.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.CategoryBadge.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                r.Entry.SkeletonPath.Contains(q, StringComparison.OrdinalIgnoreCase));
        }

        var filtered = seq.ToList();

        _suppressSelectionEvents = true;
        try
        {
            TargetAssetListBox.ItemsSource = filtered;
            if (_selectedTarget != null)
            {
                var match = filtered.FirstOrDefault(r => r.Entry.SkeletonPackageId == _selectedTarget.SkeletonPackageId);
                TargetAssetListBox.SelectedItem = match;
                if (match != null)
                    TargetAssetListBox.ScrollIntoView(match);
            }
        }
        finally
        {
            _suppressSelectionEvents = false;
        }
    }

    private static bool IsNameplateEntry(NameplateCatalogEntry e)
    {
        if (e.Category.Equals("Mall", StringComparison.OrdinalIgnoreCase) ||
            e.Category.Equals("Mood", StringComparison.OrdinalIgnoreCase) ||
            e.Category.Equals("Pendant", StringComparison.OrdinalIgnoreCase) ||
            e.Category.Equals("Activity", StringComparison.OrdinalIgnoreCase) ||
            e.Category.Equals("System", StringComparison.OrdinalIgnoreCase))
            return false;
        return e.SkeletonPath.Contains("SP_AnimSpine_", StringComparison.OrdinalIgnoreCase);
    }

    private void UpdateTargetStatusBanner()
    {
        if (TargetStatusPill == null || TargetStatusText == null) return;

        bool hasOriginal = (_boundDoc?.UeMetadata?.SkeletonPackageId ?? 0) != 0;
        bool isRetargeted = _selectedTarget != null && (!hasOriginal || _selectedTarget.SkeletonPackageId != _boundDoc!.UeMetadata!.SkeletonPackageId);

        ResetOriginalBtn.IsVisible = hasOriginal && isRetargeted;

        if (_selectedTarget != null)
        {
            string id = string.IsNullOrEmpty(_selectedTarget.AssetId) ? _selectedTarget.DisplayName : _selectedTarget.AssetId;
            if (isRetargeted)
            {
                TargetStatusPill.Background = new SolidColorBrush(Color.Parse("#2222C55E"));
                TargetStatusPill.BorderBrush = new SolidColorBrush(Color.Parse("#6622C55E"));
                TargetStatusText.Foreground = new SolidColorBrush(Color.Parse("#86EFAC"));
                TargetStatusText.Text = $"Replacing: {id}";
            }
            else
            {
                TargetStatusPill.Background = new SolidColorBrush(Color.Parse("#2238BDF8"));
                TargetStatusPill.BorderBrush = new SolidColorBrush(Color.Parse("#6638BDF8"));
                TargetStatusText.Foreground = new SolidColorBrush(Color.Parse("#7DD3FC"));
                TargetStatusText.Text = $"Original: {id}";
            }
        }
        else if (hasOriginal)
        {
            string origName = _boundDoc!.UeMetadata!.SkeletonName;
            TargetStatusPill.Background = new SolidColorBrush(Color.Parse("#2238BDF8"));
            TargetStatusPill.BorderBrush = new SolidColorBrush(Color.Parse("#6638BDF8"));
            TargetStatusText.Foreground = new SolidColorBrush(Color.Parse("#7DD3FC"));
            TargetStatusText.Text = $"Original: {origName}";
        }
        else
        {
            TargetStatusPill.Background = new SolidColorBrush(Color.Parse("#24F59E0B"));
            TargetStatusPill.BorderBrush = new SolidColorBrush(Color.Parse("#88F59E0B"));
            TargetStatusText.Foreground = new SolidColorBrush(Color.Parse("#FCD34D"));
            TargetStatusText.Text = _paksSource == null
                ? "Configure Game Paks"
                : "Required — Pick target";
        }
    }

    private void OnTargetFilterChanged(object? sender, TextChangedEventArgs e)
    {
        if (_isActive) ApplyTargetFilter();
    }

    private void OnTargetScopeChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_isActive) ApplyTargetFilter();
    }

    private void OnTargetSelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_suppressSelectionEvents) return;
        if (TargetAssetListBox.SelectedItem is TargetAssetRow row)
        {
            _selectedTarget = row.Entry;
            UpdateTargetStatusBanner();

            if (!_userEditedOutputDir)
            {
                string folderBase = SanitizeFolderName(row.AssetId);
                SetOutputDirProgrammatically(Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
                    folderBase + "_export"));
            }
        }
    }

    private void OnResetOriginalTargetClick(object? sender, RoutedEventArgs e)
    {
        _selectedTarget = _originalEntry;
        ApplyTargetFilter();
        UpdateTargetStatusBanner();
    }

    // =========================================================================
    // GIF Atlas Optimizer
    // =========================================================================

    private void SyncGifOptimizerState(bool resetSlidersFromClip)
    {
        bool hasGifs = HasMediaClips;
        GifOptimizerExpander.IsVisible = hasGifs;
        MonitorModeGroup.IsVisible = hasGifs;

        if (!hasGifs)
        {
            SetMonitorMode(gifBakeMode: false);
            GifPreviewCanvas.SetPreview(null);
            FullGifBakePreview.SetPreview(null);
            return;
        }

        if (resetSlidersFromClip && _boundDoc != null)
        {
            _suppressOptimizerEvents = true;
            var primary = _boundDoc.MediaClips[0];
            GifFpsSlider.Value = Math.Clamp(Math.Round(primary.TargetFps), 5, 30);
            GifScaleSlider.Value = Math.Clamp(Math.Round(primary.ResolutionScale * 100.0 / 5.0) * 5.0, 20, 100);
            GifDedupSlider.Value = Math.Clamp(Math.Round(primary.DedupThreshold * 100.0 * 2.0) / 2.0, 0, 8);
            GifQuantizeCheck.IsChecked = primary.QuantizeColors;
            _suppressOptimizerEvents = false;
            UpdateOptimizerLabels();
        }

        ScheduleGifPreviewRefresh(immediate: true);
    }

    private GifBakeOptions ReadCurrentBakeOptions()
    {
        int maxAtlas = GifMaxAtlasCombo?.SelectedIndex switch
        {
            0 => 2048,
            2 => 1024,
            _ => 4096
        };
        return new GifBakeOptions
        {
            MaxAtlasSize = maxAtlas,
            TargetFps = (float)(GifFpsSlider?.Value ?? 15.0),
            ResolutionScale = (float)((GifScaleSlider?.Value ?? 100.0) / 100.0),
            DedupThreshold = (float)((GifDedupSlider?.Value ?? 1.5) / 100.0),
            QuantizeColors = GifQuantizeCheck?.IsChecked ?? false
        };
    }

    private void UpdateOptimizerLabels()
    {
        if (GifFpsLabel != null) GifFpsLabel.Text = $"{GifFpsSlider.Value:0} FPS";
        if (GifScaleLabel != null) GifScaleLabel.Text = $"{GifScaleSlider.Value:0}%";
        if (GifDedupLabel != null) GifDedupLabel.Text = $"{GifDedupSlider.Value:0.0}%";
    }

    private void OnGifSliderChanged(object? sender, RangeBaseValueChangedEventArgs e)
    {
        if (!_isActive || _suppressOptimizerEvents || !HasMediaClips) return;
        UpdateOptimizerLabels();
        ScheduleGifPreviewRefresh(immediate: false);
    }

    private void OnGifOptimizerChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (!_isActive || _suppressOptimizerEvents || !HasMediaClips) return;
        ScheduleGifPreviewRefresh(immediate: false);
    }

    private void OnGifQuantizeChanged(object? sender, RoutedEventArgs e)
    {
        if (!_isActive || _suppressOptimizerEvents || !HasMediaClips) return;
        ScheduleGifPreviewRefresh(immediate: false);
    }

    private async void OnGifAutoFitClick(object? sender, RoutedEventArgs e)
    {
        e.Handled = true;
        if (!HasMediaClips || _boundDoc == null) return;
        AutoFitBtn.IsEnabled = false;
        GifStatsText.Text = "Auto-fitting...";
        try
        {
            var cur = ReadCurrentBakeOptions();
            var srcDoc = GetEffectiveSourceDoc();
            var best = await Task.Run(() =>
                GifAtlasBaker.ComputeAutoFitSinglePage(srcDoc, cur.MaxAtlasSize, cur.TargetFps, cur.DedupThreshold, cur.QuantizeColors));

            _suppressOptimizerEvents = true;
            GifFpsSlider.Value = Math.Clamp(Math.Round(best.TargetFps), 5, 30);
            GifScaleSlider.Value = Math.Clamp(Math.Round(best.ResolutionScale * 100.0 / 5.0) * 5.0, 20, 100);
            _suppressOptimizerEvents = false;
            UpdateOptimizerLabels();
            ScheduleGifPreviewRefresh(immediate: true);
        }
        finally
        {
            AutoFitBtn.IsEnabled = true;
        }
    }

    private void ScheduleGifPreviewRefresh(bool immediate)
    {
        if (!HasMediaClips || _boundDoc == null) return;
        _previewCts?.Cancel();
        _previewCts = new CancellationTokenSource();
        var ct = _previewCts.Token;
        var opts = ReadCurrentBakeOptions();
        var docSnapshot = _boundDoc;
        bool useTrim = ShouldTrimToWorkArea;
        string? animation = _vm?.ActiveAnimation?.Name;

        _ = Task.Run(async () =>
        {
            try
            {
                if (!immediate) await Task.Delay(160, ct);
                if (ct.IsCancellationRequested) return;

                var srcDoc = useTrim
                    ? AnimationRegionTrimmer.TrimDocumentToRegion(docSnapshot, docSnapshot.WorkAreaStart, docSnapshot.WorkAreaEnd, animation)
                    : docSnapshot;
                var preview = GifAtlasBaker.AnalyzeAndPreview(srcDoc, opts);
                if (ct.IsCancellationRequested) return;

                Dispatcher.UIThread.Post(() =>
                {
                    if (ct.IsCancellationRequested || !_isActive) return;
                    GifPreviewCanvas.SetPreview(preview);
                    FullGifBakePreview.SetPreview(preview);
                    GifStatsText.Text = preview.SummaryText;
                    if (preview.FitsSinglePage)
                    {
                        GifStatsBanner.Background = new SolidColorBrush(Color.Parse("#1A22C55E"));
                        GifStatsBanner.BorderBrush = new SolidColorBrush(Color.Parse("#6622C55E"));
                    }
                    else
                    {
                        GifStatsBanner.Background = new SolidColorBrush(Color.Parse("#24F59E0B"));
                        GifStatsBanner.BorderBrush = new SolidColorBrush(Color.Parse("#88F59E0B"));
                    }
                });
            }
            catch (OperationCanceledException) { }
            catch (Exception ex)
            {
                Dispatcher.UIThread.Post(() => GifStatsText.Text = $"Preview error: {ex.Message}");
            }
        }, ct);
    }

    // =========================================================================
    // Export Execution & Browse / Open Folder
    // =========================================================================

    private void SetStatusMessage(string message)
    {
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(() => SetStatusMessage(message));
            return;
        }
        StatusOutputText.Text = message;
        StatusOutputText.IsVisible = !string.IsNullOrEmpty(message);
        if (_vm != null && !string.IsNullOrEmpty(message))
            _vm.StatusText = message.Replace('\n', ' ');
    }

    private async void OnBrowseDirClick(object? sender, RoutedEventArgs e)
    {
        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel?.StorageProvider == null) return;
        IStorageFolder? startFolder = null;
        string? probe = (OutputDirBox.Text ?? _vm?.Settings.LastExportDirectory)?.Trim();
        while (!string.IsNullOrWhiteSpace(probe) && !Directory.Exists(probe))
            probe = Path.GetDirectoryName(probe);
        if (!string.IsNullOrWhiteSpace(probe))
        {
            try { startFolder = await topLevel.StorageProvider.TryGetFolderFromPathAsync(probe); }
            catch { }
        }

        var folders = await topLevel.StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = "Select Export Output Folder",
            AllowMultiple = false,
            SuggestedStartLocation = startFolder
        });
        var path = folders.FirstOrDefault()?.TryGetLocalPath();
        if (!string.IsNullOrEmpty(path))
        {
            OutputDirBox.Text = path;
            _userEditedOutputDir = true;
            RememberLastExportDirectory(path);
        }
    }

    private async void OnExportClick(object? sender, RoutedEventArgs e)
    {
        if (_boundDoc == null) return;
        string outDir = OutputDirBox.Text?.Trim() ?? string.Empty;
        if (string.IsNullOrEmpty(outDir))
        {
            SetStatusMessage("Please specify a destination folder.");
            return;
        }

        _previewCts?.Cancel();
        ExportBtn.IsEnabled = false;
        ExportBtnIcon.IsVisible = false;
        ExportBtnSpinner.IsVisible = true;
        ExportBtnSpinner.IsActive = true;
        ExportProgress.IsVisible = true;
        OpenFolderBtn.IsVisible = false;

        try
        {
            RigDocument exportDoc = _boundDoc;
            if (_boundDoc.MotionLayers.Count > 0)
            {
                SetStatusMessage("Baking motion layers into keyframes...");
                var src = _boundDoc;
                exportDoc = await Task.Run(() => MotionLayerBaker.BakeCopy(src));
            }
            bool trimToWorkArea = ShouldTrimToWorkArea;
            if (trimToWorkArea)
            {
                SetStatusMessage($"Trimming composition to Work Area ({_boundDoc.WorkAreaStart:0.00}s – {_boundDoc.WorkAreaEnd:0.00}s)...");
                var baked = exportDoc;
                string? animation = _vm?.ActiveAnimation?.Name;
                exportDoc = ReferenceEquals(baked, _boundDoc)
                    ? await Task.Run(() => GetEffectiveSourceDoc(trimToWorkArea: true))
                    : await Task.Run(() => AnimationRegionTrimmer.TrimDocumentToRegion(baked, baked.WorkAreaStart, baked.WorkAreaEnd, animation));
            }

            if (exportDoc.MediaClips.Count > 0)
            {
                var bakeOpts = ReadCurrentBakeOptions();
                SetStatusMessage($"Baking {exportDoc.MediaClips.Count} GIF clip(s) into optimized atlas ({bakeOpts.TargetFps:0} FPS, {bakeOpts.ResolutionScale * 100f:0}%)...");
                var docToBake = exportDoc;
                var (bakedDoc, bakeStats) = await Task.Run(() => GifAtlasBaker.BakeDocumentForExport(docToBake, bakeOpts));
                exportDoc = bakedDoc;
                SetStatusMessage($"Baked {bakeStats.UniqueBakedFrames} unique GIF frame(s) into {bakeStats.AtlasWidth}×{bakeStats.AtlasHeight} ({bakeStats.AtlasPageCount} page). Exporting...");
            }

            string baseName = SanitizeFolderName(exportDoc.UeMetadata?.DisplayName ?? "CustomNameplate");
            if (!_isUAssetFormat)
            {
                SetStatusMessage("Exporting Spine files (.skel, .atlas, PNGs)...");
                var res = await Task.Run(() => AssetExporter.ExportRawBundle(exportDoc, outDir, baseName));
                if (res.HasErrors)
                {
                    SetStatusMessage("Export failed: " + string.Join("; ", res.Issues.Where(i => i.IsError)));
                    _vm?.ShowToast("EXPORT FAILED", "Spine export had errors", ToastKind.Warning, 2800);
                }
                else
                {
                    _lastOutputDir = outDir;
                    RememberLastExportDirectory(outDir);
                    OpenFolderBtn.IsVisible = true;
                    SetStatusMessage($"Exported Spine files to {outDir}");
                    _vm?.ShowToast("EXPORTED", $"Spine files saved to {Path.GetFileName(outDir)}", ToastKind.Success, 2800);
                }
            }
            else
            {
                if (_paksSource == null)
                {
                    SetStatusMessage("UAsset export requires Game Paks configured in Settings.");
                    return;
                }

                ulong origPkgId = _boundDoc.UeMetadata?.SkeletonPackageId ?? 0;
                bool needsOverride = origPkgId == 0;
                if (needsOverride && _selectedTarget == null)
                {
                    SetStatusMessage("Please select a Target Game Asset to replace.");
                    TargetPickerExpander.IsExpanded = true;
                    return;
                }

                NameplateCatalogEntry? targetOverride =
                    _selectedTarget != null && (_selectedTarget.SkeletonPackageId != origPkgId || needsOverride)
                        ? _selectedTarget
                        : null;

                var texQuality = IspcTextureEncoder.IsAvailable
                    ? TextureEncodeQuality.BestQuality
                    : TextureEncodeQuality.Fast;

                var opts = new UAssetExportOptions
                {
                    IncludeSkeleton = IncludeSkelCheck.IsChecked ?? true,
                    IncludeAtlas = IncludeAtlasCheck.IsChecked ?? true,
                    IncludeTextures = IncludeTexCheck.IsChecked ?? true,
                    PreserveContentHierarchy = PreserveHierarchyCheck.IsChecked ?? true,
                    TextureQuality = texQuality,
                    TargetOverride = targetOverride
                };

                var progress = new Progress<string>(msg => SetStatusMessage(msg));
                var res = await Task.Run(() => AssetExporter.ExportPatchedUAssets(exportDoc, _paksSource, outDir, opts, progress));

                if (!res.Success)
                {
                    SetStatusMessage($"Export failed: {res.ErrorMessage}");
                    _vm?.ShowToast("EXPORT FAILED", res.ErrorMessage ?? "Unknown error", ToastKind.Warning, 3000);
                }
                else
                {
                    _lastOutputDir = outDir;
                    RememberLastExportDirectory(outDir);
                    OpenFolderBtn.IsVisible = true;
                    string targetLabel = targetOverride != null ? $" (replacing {targetOverride.AssetId})" : "";
                    SetStatusMessage($"Exported {res.WrittenFiles.Count} UE asset file(s){targetLabel} to:\n{outDir}"
                        + string.Concat(res.SkippedTextures.Select(s => $"\nSkipped {s}")));
                    if (res.SkippedTextures.Count > 0)
                        _vm?.ShowToast("EXPORT INCOMPLETE", $"{res.SkippedTextures.Count} texture(s) skipped. {res.SkippedTextures[0]}", ToastKind.Warning, 6000);
                    else
                        _vm?.ShowToast("EXPORTED", $"{res.WrittenFiles.Count} UAsset file(s){targetLabel}", ToastKind.Success, 3000);
                }
            }
        }
        catch (Exception ex)
        {
            SetStatusMessage($"Export error: {ex.Message}");
            _vm?.ShowToast("EXPORT ERROR", ex.Message, ToastKind.Warning, 3000);
        }
        finally
        {
            ExportProgress.IsVisible = false;
            ExportBtnSpinner.IsActive = false;
            ExportBtnSpinner.IsVisible = false;
            ExportBtnIcon.IsVisible = true;
            ExportBtn.IsEnabled = true;
        }
    }

    private void RememberLastExportDirectory(string path)
    {
        if (_vm == null || string.IsNullOrWhiteSpace(path)) return;
        string trimmed = path.Trim();
        if (!string.Equals(_vm.Settings.LastExportDirectory, trimmed, StringComparison.OrdinalIgnoreCase))
        {
            _vm.Settings.LastExportDirectory = trimmed;
            _vm.Settings.Save();
        }
    }

    private void OnOpenFolderClick(object? sender, RoutedEventArgs e)
    {
        if (!string.IsNullOrEmpty(_lastOutputDir) && Directory.Exists(_lastOutputDir))
        {
            Process.Start(new ProcessStartInfo { FileName = _lastOutputDir, UseShellExecute = true });
        }
    }

    // Quick Media & Single Raw File Export forwarders
    private void OnQuickAnimatedGifClick(object? sender, RoutedEventArgs e) => QuickExportAnimatedGifRequested?.Invoke();
    private void OnQuickPngSeqClick(object? sender, RoutedEventArgs e) => QuickExportPngSequenceRequested?.Invoke();
    private void OnQuickFramePngClick(object? sender, RoutedEventArgs e) => QuickExportFramePngRequested?.Invoke();
    private void OnQuickAtlasPngClick(object? sender, RoutedEventArgs e) => QuickExportAtlasPngRequested?.Invoke();
    private void OnQuickSkelClick(object? sender, RoutedEventArgs e) => QuickExportSkelRequested?.Invoke();
    private void OnQuickSpineJsonClick(object? sender, RoutedEventArgs e) => QuickExportSpineJsonRequested?.Invoke();
    private void OnQuickAtlasTextClick(object? sender, RoutedEventArgs e) => QuickExportAtlasTextRequested?.Invoke();

    private static string SanitizeFolderName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(name.Select(ch => Array.IndexOf(invalid, ch) >= 0 ? '_' : ch).ToArray()).Trim();
        return string.IsNullOrEmpty(cleaned) ? "CustomNameplate" : cleaned;
    }
}
