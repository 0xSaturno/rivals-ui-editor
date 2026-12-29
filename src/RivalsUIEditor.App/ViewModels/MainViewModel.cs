using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using RenderOptions = RivalsUIEditor.Core.Runtime.RenderOptions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RivalsUIEditor.App.Controls;
using RivalsUIEditor.App.Services;
using RivalsUIEditor.Core.Atlas;
using RivalsUIEditor.Core.Codecs;
using RivalsUIEditor.Core.Editing;
using RivalsUIEditor.Core.Export;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.Core.Runtime;
using RivalsUIEditor.Core.Sources;
using SkiaSharp;

namespace RivalsUIEditor.App.ViewModels;

public sealed partial class ExplorerCardViewModel : ObservableObject
{
    public NameplateCatalogEntry Entry { get; }
    public string DisplayName => Entry.DisplayName;
    public string AssetId => string.IsNullOrEmpty(Entry.AssetId) ? Entry.DisplayName : Entry.AssetId;
    public string HeroName => Entry.HeroName;
    public string AssetType => Entry.AssetType;
    public string Subtitle => string.IsNullOrEmpty(Entry.Subtitle) ? Entry.Category : Entry.Subtitle;
    public string Category => Entry.Category;
    public string SubGroup => Entry.SubGroup;
    public bool Is3DComposite => Entry.Is3DComposite;
    public ItemQuality Quality => Entry.Quality;
    public bool HasQuality => Entry.Quality != ItemQuality.None;
    public string QualityLabel => Entry.Quality switch
    {
        ItemQuality.Blue => "Rare",
        ItemQuality.Purple => "Epic",
        ItemQuality.Orange => "Legendary",
        ItemQuality.Red => "Mythic",
        _ => string.Empty
    };

    // Exact game UIAssetColorTable flat quality palette (item_quality_*_normal, linear -> sRGB)
    // In-game img_item_qualitybg (240x20) is pure flat #FFFFFF tinted by a single SlateColor (no gradient).
    private static readonly IBrush BrushBlueSolid = new SolidColorBrush(Color.Parse("#65AFE3"));
    private static readonly IBrush BrushPurpleSolid = new SolidColorBrush(Color.Parse("#BE85EF"));
    private static readonly IBrush BrushOrangeSolid = new SolidColorBrush(Color.Parse("#FFA72E"));
    private static readonly IBrush BrushRedSolid = new SolidColorBrush(Color.Parse("#FF5042"));

    private static readonly Geometry FallbackGeomTriangle = StreamGeometry.Parse("M 8,1 L 15,14 L 1,14 Z");
    private static readonly Geometry FallbackGeomDiamond = StreamGeometry.Parse("M 8,1 L 15,8 L 8,15 L 1,8 Z");
    private static readonly Geometry FallbackGeomPentagon = StreamGeometry.Parse("M 8,1 L 15,6 L 12.4,14.5 L 3.6,14.5 L 1,6 Z");
    private static readonly Geometry FallbackGeomHexagon = StreamGeometry.Parse("M 8,1 L 14.5,4.5 L 14.5,11.5 L 8,15 L 1.5,11.5 L 1.5,4.5 Z");

    public IBrush QualityColorBrush => Entry.Quality switch
    {
        ItemQuality.Blue => BrushBlueSolid,
        ItemQuality.Purple => BrushPurpleSolid,
        ItemQuality.Orange => BrushOrangeSolid,
        ItemQuality.Red => BrushRedSolid,
        _ => Brushes.Transparent
    };

    public IBrush QualityBarBrush => QualityColorBrush;

    public Geometry QualityIconFallbackGeometry => Entry.Quality switch
    {
        ItemQuality.Blue => FallbackGeomTriangle,
        ItemQuality.Purple => FallbackGeomDiamond,
        ItemQuality.Orange => FallbackGeomPentagon,
        ItemQuality.Red => FallbackGeomHexagon,
        _ => FallbackGeomTriangle
    };

    public string SourceBadge => Entry.Is3DComposite
        ? "3D Nameplate"
        : Entry.AssetType switch
        {
            "Nameplates" => "Nameplate",
            "Moods" => "Mood",
            "Pendants" => "Pendant",
            { Length: > 0 } t => t,
            _ => "PAK"
        };

    [ObservableProperty] private bool _isFavorite;
    [ObservableProperty] private Bitmap? _thumbnail;
    [ObservableProperty] private Bitmap? _qualityIcon;
    [ObservableProperty] private bool _isLoadingThumbnail;
    [ObservableProperty] private bool _isThumbnailFresh;
    private int _requested;
    private volatile bool _isPrepared;

    public bool HasQualityIconBitmap => QualityIcon != null;

    partial void OnQualityIconChanged(Bitmap? value) => OnPropertyChanged(nameof(HasQualityIconBitmap));

    public ExplorerCardViewModel(NameplateCatalogEntry entry)
    {
        Entry = entry;
    }

    public void RequestThumbnail(INameplateAssetSource source, ThumbnailService service, CancellationToken ct)
    {
        _isPrepared = true;
        if (Thumbnail != null) return;
        var cached = service.TryGetCached(Entry);
        if (cached != null)
        {
            Thumbnail = cached;
            return;
        }
        if (Interlocked.Exchange(ref _requested, 1) != 0) return;

        IsLoadingThumbnail = true;
        _ = Task.Run(async () =>
        {
            var bmp = await service.GetOrRenderAsync(source, Entry, ct, isStillNeeded: () => _isPrepared).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                if (_isPrepared && bmp != null)
                {
                    ShowFreshThumbnail(bmp);
                }
                else
                {
                    Interlocked.Exchange(ref _requested, 0);
                }
                IsLoadingThumbnail = false;
            });
        }, ct);
    }

    /// <summary>Shows a just-rendered thumbnail with a fade; cached ones set <see cref="Thumbnail"/> directly.</summary>
    public void ShowFreshThumbnail(Bitmap bmp)
    {
        IsThumbnailFresh = true;
        Thumbnail = bmp;
        // Cleared once the fade is over, so a recycled card doesn't replay it.
        DispatcherTimer.RunOnce(() => IsThumbnailFresh = false, TimeSpan.FromMilliseconds(300));
    }

    public void ReleaseOffscreenThumbnail()
    {
        IsThumbnailFresh = false;
        _isPrepared = false;
        Thumbnail = null;
        IsLoadingThumbnail = false;
        Interlocked.Exchange(ref _requested, 0);
    }
}

public sealed partial class HeroCategoryItemViewModel : ObservableObject
{
    public string Name { get; }
    public int? HeroId { get; }
    public bool IsAll => string.Equals(Name, "All", StringComparison.OrdinalIgnoreCase);
    public bool IsNonHeroGroup => !IsAll && !HeroId.HasValue;
    public bool IsHeroFallback => !IsAll && HeroId.HasValue && Icon == null;

    [ObservableProperty] private Bitmap? _icon;
    [ObservableProperty] private bool _isSelected;
    private int _requested;

    public bool HasIcon => Icon != null;

    public HeroCategoryItemViewModel(string name, int? heroId, bool isSelected = false)
    {
        Name = name;
        HeroId = heroId;
        _isSelected = isSelected;
    }

    partial void OnIconChanged(Bitmap? value)
    {
        OnPropertyChanged(nameof(HasIcon));
        OnPropertyChanged(nameof(IsHeroFallback));
    }

    public void ResetIcon()
    {
        Interlocked.Exchange(ref _requested, 0);
        Icon = null;
    }

    public void RequestIcon(GamePaksSource source, ThumbnailService service, CancellationToken ct)
    {
        if (!HeroId.HasValue || Icon != null) return;
        var cached = service.TryGetCachedHeroIcon(Name);
        if (cached != null)
        {
            Icon = cached;
            return;
        }
        if (Interlocked.Exchange(ref _requested, 1) != 0) return;

        int heroId = HeroId.Value;
        _ = Task.Run(async () =>
        {
            var bmp = await service.GetOrDecodeHeroIconAsync(source, Name, heroId, ct).ConfigureAwait(false);
            Dispatcher.UIThread.Post(() =>
            {
                Icon = bmp;
                if (bmp == null) Interlocked.Exchange(ref _requested, 0);
            });
        }, ct);
    }
}

public sealed partial class SlotRowViewModel : ObservableObject
{
    public SlotState Slot { get; }
    public int Index => Slot.Data.Index;
    public string Name => Slot.Data.Name;
    public string BoneName => Slot.Bone.Data.Name;

    public void NotifyNameChanged()
    {
        OnPropertyChanged(nameof(Name));
        OnPropertyChanged(nameof(BoneName));
        OnPropertyChanged(nameof(HasDistinctSubtitle));
    }
    public string BlendModeText => Slot.Data.BlendMode.ToString();
    public bool IsAdditive => Slot.Data.BlendMode == SlotBlendMode.Additive;

    public string ActiveAttachmentName => Slot.Attachment?.Name ?? Slot.SetupAttachment?.Name ?? string.Empty;
    public bool HasDistinctSubtitle =>
        !string.IsNullOrEmpty(ActiveAttachmentName) &&
        !string.Equals(ActiveAttachmentName, Name, StringComparison.Ordinal);

    public bool IsClippingMask =>
        Slot.Attachment is ClippingAttachment || Slot.SetupAttachment is ClippingAttachment;
    public bool IsMesh =>
        Slot.Attachment is MeshAttachment || Slot.SetupAttachment is MeshAttachment;
    public bool IsGifClip => Slot.MediaClipOwned;

    [ObservableProperty] private Bitmap? _thumbnail;
    public bool HasThumbnail => Thumbnail != null;
    public bool ShowClipIcon => !HasThumbnail && IsClippingMask;
    public bool ShowGifIcon => !HasThumbnail && !IsClippingMask && IsGifClip;
    public bool ShowEmptyIcon => !HasThumbnail && !IsClippingMask && !IsGifClip;

    public string? BlendBadgeText => Slot.Data.BlendMode switch
    {
        SlotBlendMode.Additive => "ADD",
        SlotBlendMode.Multiply => "MUL",
        SlotBlendMode.Screen => "SCR",
        _ => null
    };
    public bool HasBlendBadge => BlendBadgeText != null;

    public string? TypeBadgeText =>
        IsClippingMask ? "CLIP" :
        IsGifClip ? "MEDIA" :
        IsMesh ? "MESH" : null;
    public bool HasTypeBadge => TypeBadgeText != null;

    public string? OpacityBadgeText =>
        Slot.Data.Color.A < 0.995f ? $"{Math.Round(Slot.Data.Color.A * 100f):0}%" : null;
    public bool HasOpacityBadge => OpacityBadgeText != null;

    [ObservableProperty] private bool _isVisible;
    public double RowContentOpacity => IsVisible ? 1.0 : 0.40;

    public SlotRowViewModel(SlotState slot, Bitmap? thumbnail)
    {
        Slot = slot;
        _thumbnail = thumbnail;
        _isVisible = !slot.Data.IsHidden;
        slot.Visible = _isVisible;
    }

    partial void OnThumbnailChanged(Bitmap? value)
    {
        OnPropertyChanged(nameof(HasThumbnail));
        OnPropertyChanged(nameof(ShowClipIcon));
        OnPropertyChanged(nameof(ShowGifIcon));
        OnPropertyChanged(nameof(ShowEmptyIcon));
    }

    partial void OnIsVisibleChanged(bool value)
    {
        Slot.Visible = value;
        OnPropertyChanged(nameof(RowContentOpacity));
    }

    public void SyncFromState(Bitmap? refreshedThumb = null, bool updateThumbnail = false)
    {
        IsVisible = !Slot.Data.IsHidden;
        if (updateThumbnail)
            Thumbnail = refreshedThumb;
        OnPropertyChanged(nameof(ActiveAttachmentName));
        OnPropertyChanged(nameof(HasDistinctSubtitle));
        OnPropertyChanged(nameof(IsClippingMask));
        OnPropertyChanged(nameof(IsMesh));
        OnPropertyChanged(nameof(IsGifClip));
        OnPropertyChanged(nameof(BlendBadgeText));
        OnPropertyChanged(nameof(HasBlendBadge));
        OnPropertyChanged(nameof(TypeBadgeText));
        OnPropertyChanged(nameof(HasTypeBadge));
        OnPropertyChanged(nameof(OpacityBadgeText));
        OnPropertyChanged(nameof(HasOpacityBadge));
        OnPropertyChanged(nameof(ShowClipIcon));
        OnPropertyChanged(nameof(ShowGifIcon));
        OnPropertyChanged(nameof(ShowEmptyIcon));
    }
}

public sealed partial class BoneRowViewModel : ObservableObject
{
    public int Index { get; init; }
    [ObservableProperty] private string _name = string.Empty;
    [ObservableProperty] private string _displayLabel = string.Empty;
    public string TransformModeText { get; init; } = string.Empty;
    public float Length { get; init; }

    public void RefreshName(string newName)
    {
        if (string.Equals(Name, newName, StringComparison.Ordinal)) return;
        int idx = DisplayLabel.LastIndexOf(Name, StringComparison.Ordinal);
        string prefix = idx >= 0 ? DisplayLabel[..idx] : string.Empty;
        Name = newName;
        DisplayLabel = prefix + newName;
    }
}

/// <summary>One bone in the weights list: its pie color and its share of the picked vertex.</summary>
public sealed partial class WeightBoneRowViewModel : ObservableObject
{
    public int Index { get; init; }
    public string Label { get; init; } = string.Empty;
    public Action<WeightBoneRowViewModel, double>? Edited { get; init; }
    [ObservableProperty] private IBrush? _swatch;
    [ObservableProperty] private bool _hasVertex;
    [ObservableProperty] private bool _canEdit;

    private double _percent;
    /// <summary>Set only by the user's edit; the app shows a value with <see cref="Show"/>.</summary>
    public double Percent { get => _percent; set { if (value != _percent) Edited?.Invoke(this, value); } }

    public void Show(double percent)
    {
        _percent = percent;
        OnPropertyChanged(nameof(Percent));
    }
}

public sealed class ConstraintRowViewModel
{
    public int Order { get; init; }
    public string Kind { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Summary { get; init; } = string.Empty;
}

public sealed class AtlasPageRowViewModel : ObservableObject
{
    private int _textureRevision;

    public AtlasPage Page { get; }
    public int PageIndex => Page.PageIndex;
    public string HeaderName => Page.Name;
    public string TextureObjectName => string.IsNullOrEmpty(Page.TextureObjectName) ? Page.Name : Page.TextureObjectName;
    public string TexturePackagePath => Page.TexturePackagePath;
    public string PhysicalSizeText => Page.PhysicalWidth > 0 ? $"{Page.PhysicalWidth} × {Page.PhysicalHeight}" : "Not decoded";
    public string DeclaredSizeText => $"{Page.DeclaredWidth} × {Page.DeclaredHeight}";
    public string ScaleInfoText => !Page.IsDownscaled
        ? "1.000× native"
        : (Page.CookScaleX > 1.001f || Page.CookScaleY > 1.001f
            ? $"{Page.CookScaleX:0.000}× upscaled"
            : $"{Page.CookScaleX:0.000}× UE cooked downscale");
    public int RegionCount => Page.Regions.Count;
    public string? ErrorText => Page.TextureLoadError;
    public bool HasError => !string.IsNullOrEmpty(Page.TextureLoadError);
    public int TextureRevision => _textureRevision;

    public AtlasPageRowViewModel(AtlasPage page) => Page = page;

    public void NotifyTextureChanged()
    {
        _textureRevision++;
        OnPropertyChanged(nameof(PhysicalSizeText));
        OnPropertyChanged(nameof(ScaleInfoText));
        OnPropertyChanged(nameof(ErrorText));
        OnPropertyChanged(nameof(HasError));
        OnPropertyChanged(nameof(TextureRevision));
    }
}

public sealed partial class MainViewModel : ObservableObject, IDisposable
{
    private readonly ThumbnailService _thumbnailService = new();
    private readonly LayerThumbnailService _layerThumbnailService = new();
    private INameplateAssetSource? _activeSource;
    private CancellationTokenSource? _discoverCts;
    private CancellationTokenSource? _thumbCts;

    private List<ExplorerCardViewModel> _allCards = new();
    public IReadOnlyList<NameplateCatalogEntry> AllCatalogEntries => _allCards.Select(c => c.Entry).ToList();
    // 3-entry LRU cache of decoded full-res RigDocuments for fast switching without excess RAM
    private readonly LinkedList<(string Key, RigDocument Doc)> _rigLru = new();
    private const int MaxCachedRigs = 3;

    public EditorSettings Settings { get; }
    public RigDocument? CurrentDocument { get; private set; }
    public RigState? CurrentRigState { get; private set; }

    public event Action<RigState?, bool>? RigStateChanged;
    public event Action? ViewportRedrawRequested;
    /// <summary>A hint to show, and what its button does.</summary>
    public event Action<string, Action>? ArtHidden;
    public event Action<RenderOptions, ViewportBackgroundMode>? RenderOptionsChanged;

    // Navigation & Source State
    [ObservableProperty] private int _selectedMainTabIndex = 0; // 0 = Explorer, 1 = Editor, 2 = Export
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string _statusText = "Ready";
    [ObservableProperty] private string _sourceSummaryText = "";

    // Explorer Filters
    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private string _selectedCategory = "All";
    [ObservableProperty] private string _selectedAssetTypeFilter = "All";
    [ObservableProperty] private ItemQuality _selectedQualityFilter = ItemQuality.None;
    [ObservableProperty] private int _totalCatalogCount;
    [ObservableProperty] private int _filteredCatalogCount;
    [ObservableProperty] private ExplorerCardViewModel? _selectedExplorerCard;
    [ObservableProperty] private Bitmap? _qualityIconBlue;
    [ObservableProperty] private Bitmap? _qualityIconPurple;
    [ObservableProperty] private Bitmap? _qualityIconOrange;

    public bool HasQualityIconBlue => QualityIconBlue != null;
    public bool HasQualityIconPurple => QualityIconPurple != null;
    public bool HasQualityIconOrange => QualityIconOrange != null;

    partial void OnQualityIconBlueChanged(Bitmap? value) => OnPropertyChanged(nameof(HasQualityIconBlue));
    partial void OnQualityIconPurpleChanged(Bitmap? value) => OnPropertyChanged(nameof(HasQualityIconPurple));
    partial void OnQualityIconOrangeChanged(Bitmap? value) => OnPropertyChanged(nameof(HasQualityIconOrange));

    public bool IsQualityBlue => SelectedQualityFilter == ItemQuality.Blue;
    public bool IsQualityPurple => SelectedQualityFilter == ItemQuality.Purple;
    public bool IsQualityOrange => SelectedQualityFilter == ItemQuality.Orange;

    public bool IsTypeAll => SelectedAssetTypeFilter == "All";
    public bool IsTypeFavorites => SelectedAssetTypeFilter == "Favorites";
    public bool IsTypeRecent => SelectedAssetTypeFilter == "Recent";
    public bool IsTypeNameplates => SelectedAssetTypeFilter == "Nameplates";
    public bool IsTypeMall => SelectedAssetTypeFilter == "Mall";
    public bool IsTypeMoods => SelectedAssetTypeFilter == "Moods";
    public bool IsTypePendants => SelectedAssetTypeFilter == "Pendants";
    public bool IsTypeCommon => SelectedAssetTypeFilter == "Common";
    public bool IsTypeActivity => SelectedAssetTypeFilter == "Activity";
    public bool IsTypeSystem => SelectedAssetTypeFilter == "System";
    public bool IsType3D => SelectedAssetTypeFilter == "3D";
    public bool IsTypeStatic => SelectedAssetTypeFilter == "Static";
    public bool IsTypeAnimated => SelectedAssetTypeFilter == "Animated";

    public ObservableCollection<string> Categories { get; } = new() { "All" };
    public ObservableCollection<HeroCategoryItemViewModel> HeroCategories { get; } = new()
    {
        new HeroCategoryItemViewModel("All", null, isSelected: true)
    };
    public ObservableCollection<ExplorerCardViewModel> FilteredCards { get; } = new();

    // Viewer Header & Cooked Badge
    [ObservableProperty] private string _activeAssetTitle = "No asset loaded";
    [ObservableProperty] private string _activeAssetSubtitle = "Choose an asset from the Explorer or open a UE .json bundle";
    [ObservableProperty] private string _cookedScaleBadge = "";
    [ObservableProperty] private string _cookedScaleTooltip = "";
    [ObservableProperty] private bool _hasLoadedRig;
    [ObservableProperty] private string _hudStatsText = "";

    // Playback State
    [ObservableProperty] private bool _isPlaying = true;
    [ObservableProperty] private bool _isLooping = true;
    [ObservableProperty] private bool _isSteppedPlayback;
    [ObservableProperty] private double _playbackSpeed = 1.0;
    [ObservableProperty] private double _currentTime;
    [ObservableProperty] private double _animationDuration = 1.0;
    private double _workspaceScrubFloor = 3.0;
    private bool _suppressWorkAreaSync;

    // Composition Work Area / Export Region (Loop + Export bounds)
    [ObservableProperty] private bool _workAreaEnabled;
    [ObservableProperty] private double _workAreaStart;
    [ObservableProperty] private double _workAreaEnd = 3.0;

    public double ScrubberDuration
    {
        get
        {
            double content = CurrentDocument != null
                ? CurrentDocument.ComputeContentDuration(_activeAnimation)
                : AnimationDuration;
            double maxDur = Math.Max(AnimationDuration, content);
            if (WorkAreaEnabled) maxDur = Math.Max(maxDur, WorkAreaEnd);
            return maxDur > 0.01 ? maxDur : _workspaceScrubFloor;
        }
    }

    public double EffectiveLoopStart => WorkAreaEnabled && WorkAreaEnd > WorkAreaStart + 0.02 ? Math.Max(0.0, WorkAreaStart) : 0.0;

    public double EffectiveLoopEnd
    {
        get
        {
            if (WorkAreaEnabled && WorkAreaEnd > WorkAreaStart + 0.02)
                return WorkAreaEnd;
            double content = CurrentDocument != null
                ? CurrentDocument.ComputeContentDuration(_activeAnimation)
                : AnimationDuration;
            return Math.Max(AnimationDuration, content);
        }
    }

    partial void OnAnimationDurationChanged(double value)
    {
        if (value > 0.01)
            _workspaceScrubFloor = value;
        if (!WorkAreaEnabled)
        {
            _suppressWorkAreaSync = true;
            WorkAreaStart = 0.0;
            WorkAreaEnd = Math.Round(Math.Max(0.1, ScrubberDuration), 2);
            _suppressWorkAreaSync = false;
        }
        OnPropertyChanged(nameof(ScrubberDuration));
        OnPropertyChanged(nameof(EffectiveLoopStart));
        OnPropertyChanged(nameof(EffectiveLoopEnd));
    }

    partial void OnWorkAreaEnabledChanged(bool value) => SyncWorkAreaToDocumentAndTimeline();

    partial void OnWorkAreaStartChanged(double value)
    {
        if (_suppressWorkAreaSync) return;
        double clamped = Math.Max(0.0, value);
        if (clamped >= WorkAreaEnd - 0.05)
        {
            _suppressWorkAreaSync = true;
            WorkAreaEnd = Math.Round(clamped + 0.1, 2);
            _suppressWorkAreaSync = false;
        }
        if (Math.Abs(clamped - value) > 1e-4)
        {
            _suppressWorkAreaSync = true;
            WorkAreaStart = Math.Round(clamped, 2);
            _suppressWorkAreaSync = false;
        }
        if (!WorkAreaEnabled) WorkAreaEnabled = true;
        else SyncWorkAreaToDocumentAndTimeline();
    }

    partial void OnWorkAreaEndChanged(double value)
    {
        if (_suppressWorkAreaSync) return;
        double clamped = Math.Max(WorkAreaStart + 0.05, value);
        if (Math.Abs(clamped - value) > 1e-4)
        {
            _suppressWorkAreaSync = true;
            WorkAreaEnd = Math.Round(clamped, 2);
            _suppressWorkAreaSync = false;
        }
        if (!WorkAreaEnabled) WorkAreaEnabled = true;
        else SyncWorkAreaToDocumentAndTimeline();
    }

    public event Action<bool, float, float>? WorkAreaSyncRequested;

    private void SyncWorkAreaToDocumentAndTimeline()
    {
        if (CurrentDocument != null)
        {
            // Tolerance: the view model rounds to 2 decimals
            if (CurrentDocument.WorkAreaEnabled != WorkAreaEnabled
                || (WorkAreaEnabled && (Math.Abs(CurrentDocument.WorkAreaStart - WorkAreaStart) > 0.006
                                        || Math.Abs(CurrentDocument.WorkAreaEnd - WorkAreaEnd) > 0.006)))
                UndoStack.MarkDirty();
            CurrentDocument.WorkAreaEnabled = WorkAreaEnabled;
            CurrentDocument.WorkAreaStart = (float)WorkAreaStart;
            CurrentDocument.WorkAreaEnd = (float)WorkAreaEnd;
        }
        OnPropertyChanged(nameof(ScrubberDuration));
        OnPropertyChanged(nameof(EffectiveLoopStart));
        OnPropertyChanged(nameof(EffectiveLoopEnd));
        UpdateTimeReadout(_exactAnimTime);
        WorkAreaSyncRequested?.Invoke(WorkAreaEnabled, (float)WorkAreaStart, (float)WorkAreaEnd);
    }

    public void ApplyWorkAreaFromTimeline(float start, float end, bool enabled)
    {
        _suppressWorkAreaSync = true;
        WorkAreaStart = Math.Round(Math.Max(0f, start), 2);
        WorkAreaEnd = Math.Round(Math.Max(WorkAreaStart + 0.05, end), 2);
        WorkAreaEnabled = enabled;
        _suppressWorkAreaSync = false;
        SyncWorkAreaToDocumentAndTimeline();
    }

    public void SyncWorkAreaFromDocument()
    {
        _suppressWorkAreaSync = true;
        if (CurrentDocument != null && CurrentDocument.WorkAreaEnabled && CurrentDocument.WorkAreaEnd > CurrentDocument.WorkAreaStart + 0.02f)
        {
            WorkAreaEnabled = true;
            WorkAreaStart = Math.Round(CurrentDocument.WorkAreaStart, 2);
            WorkAreaEnd = Math.Round(CurrentDocument.WorkAreaEnd, 2);
        }
        else
        {
            WorkAreaEnabled = false;
            WorkAreaStart = 0.0;
            double dur = CurrentDocument != null ? CurrentDocument.ComputeContentDuration(_activeAnimation) : AnimationDuration;
            WorkAreaEnd = Math.Round(dur > 0.05 ? dur : _workspaceScrubFloor, 2);
        }
        _suppressWorkAreaSync = false;
        SyncWorkAreaToDocumentAndTimeline();
    }

    [RelayCommand]
    public void SetWorkAreaStartToPlayhead()
    {
        double t = Math.Round(Math.Max(0.0, CurrentTime), 2);
        double end = WorkAreaEnabled ? WorkAreaEnd : Math.Max(t + 0.5, EffectiveLoopEnd);
        if (end <= t + 0.05) end = t + 0.5;
        ApplyWorkAreaFromTimeline((float)t, (float)end, true);
        ShowToast("WORK AREA", $"Region In set to {t:0.00}s", ToastKind.Info, 1600);
    }

    [RelayCommand]
    public void SetWorkAreaEndToPlayhead()
    {
        double t = Math.Round(Math.Max(0.1, CurrentTime), 2);
        double start = WorkAreaEnabled ? Math.Min(WorkAreaStart, t - 0.05) : 0.0;
        if (start < 0) start = 0;
        ApplyWorkAreaFromTimeline((float)start, (float)t, true);
        ShowToast("WORK AREA", $"Region Out set to {t:0.00}s", ToastKind.Info, 1600);
    }

    [RelayCommand]
    public void ResetWorkArea()
    {
        if (CurrentDocument != null)
        {
            if (CurrentDocument.WorkAreaEnabled) UndoStack.MarkDirty();
            CurrentDocument.WorkAreaEnabled = false;
            CurrentDocument.WorkAreaStart = 0f;
            CurrentDocument.WorkAreaEnd = 0f;
        }
        SyncWorkAreaFromDocument();
        ShowToast("WORK AREA", "Reset to full timeline", ToastKind.Info, 1600);
    }
    [ObservableProperty] private string _timeReadoutText = "0.00s / 0.00s (Frame 0)";
    [ObservableProperty] private string? _selectedAnimationName;
    [ObservableProperty] private string? _selectedSkinName;

    public ObservableCollection<string> AnimationNames { get; } = new();
    public ObservableCollection<string> SkinNames { get; } = new();
    public bool HasMultipleSkins => SkinNames.Count > 1;
    public double[] SpeedPresets { get; } = { 0.25, 0.5, 1.0, 1.5, 2.0 };

    // Viewport Overlays
    [ObservableProperty] private bool _showImages = true;
    [ObservableProperty] private bool _showBones;
    [ObservableProperty] private bool _showMeshWireframe;
    [ObservableProperty] private bool _showClippingMasks;
    [ObservableProperty] private bool _showNameplateFrame;
    [ObservableProperty] private bool _useClipping = true;
    [ObservableProperty] private bool _disableConstraints;
    [ObservableProperty] private bool _silhouetteMode;
    [ObservableProperty] private bool _flipX;
    [ObservableProperty] private bool _showHudStats;
    public bool ShowViewportHudOverlay => HasLoadedRig && ShowHudStats;
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(ViewportOverlayMargin))]
    private bool _showRulers;
    /// <summary>Keeps the labels and buttons that float on the view clear of its rulers.</summary>
    public Thickness ViewportOverlayMargin => ShowRulers
        ? new Thickness(10 + NameplateViewportControl.RulerLeft, 10 + NameplateViewportControl.RulerTop, 10, 10)
        : new Thickness(10);
    [ObservableProperty] private int _selectedBackgroundIndex = 0; // Checker, Dark, Black, Light
    [ObservableProperty] private bool _showAllAtlasRegionBoxes = true;

    // Inspector Collections
    public ObservableCollection<AtlasPageRowViewModel> AtlasPages { get; } = new();
    public ObservableCollection<AtlasRegion> FilteredAtlasRegions { get; } = new();
    public ObservableCollection<SlotRowViewModel> Slots { get; } = new();
    public ObservableCollection<BoneRowViewModel> Bones { get; } = new();
    public ObservableCollection<ConstraintRowViewModel> Constraints { get; } = new();

    [ObservableProperty] private AtlasPageRowViewModel? _selectedAtlasPage;
    [ObservableProperty] private AtlasRegion? _selectedAtlasRegion;
    [ObservableProperty] private string _regionSearchQuery = string.Empty;
    [ObservableProperty] private BoneRowViewModel? _selectedBone;

    private AnimationData? _activeAnimation;
    private bool _isLoadingDocument;
    private bool _suppressTimeApply;
    private double _exactAnimTime;
    private double _uiSyncAccum;
    private int _lastDisplayedFrame = -1;

    public UiTextureWorkspaceViewModel UiTextures { get; }

    [ObservableProperty] private int _explorerAssetTypeIndex;
    [ObservableProperty] private bool _isEditingUiTexture;

    public bool IsExplorerSpineMode => ExplorerAssetTypeIndex == 0;
    public bool IsExplorerUiTextureMode => ExplorerAssetTypeIndex > 0;
    public bool IsExplorerBannersTab => ExplorerAssetTypeIndex == 1;
    public bool IsExplorerSpraysTab => ExplorerAssetTypeIndex == 2;
    public bool IsExplorerEmojisTab => ExplorerAssetTypeIndex == 3;
    public bool IsExplorerChampionIconsTab => ExplorerAssetTypeIndex == 4;
    public bool IsExplorerVectorsTab => ExplorerAssetTypeIndex == 5;
    public bool ShowExplorerHeroScroller => !IsExplorerEmojisTab;
    public bool ShowUiAnimatedTypeChips => IsExplorerSpraysTab || IsExplorerEmojisTab;
    public bool ShowExplorerQualityChips => ExplorerAssetTypeIndex < 4; // champion icons and vectors have no quality
    public bool IsSpineEditorView => IsEditorView && !IsEditingUiTexture;
    public bool IsUiTextureEditorView => IsEditorView && IsEditingUiTexture;
    public bool IsSpineExportView => IsExportView && !IsEditingUiTexture;
    public bool IsUiTextureExportView => IsExportView && IsEditingUiTexture;
    public bool IsSpineHeaderContext => (IsExplorerView && IsExplorerSpineMode) || (!IsExplorerView && !IsEditingUiTexture);
    public bool ShowSpineHeaderRigControls => IsSpineHeaderContext && HasLoadedRig;
    public bool ShowSpineHeaderUndoControls => !IsExplorerView && ShowSpineHeaderRigControls;

    public MainViewModel()
    {
        Settings = EditorSettings.LoadOrAutoDetect();
        SkinNames.CollectionChanged += (_, _) => OnPropertyChanged(nameof(HasMultipleSkins));
        UiTextures = new UiTextureWorkspaceViewModel(
            () => _activeSource as GamePaksSource,
            () => Settings,
            msg => StatusText = msg,
            (title, body, kind, ms) => ShowToast(title, body, kind, ms),
            () =>
            {
                IsEditingUiTexture = true;
                SelectedMainTabIndex = 1;
            });
        WireAuthoringHooks();
    }

    partial void OnExplorerAssetTypeIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsExplorerSpineMode));
        OnPropertyChanged(nameof(IsExplorerUiTextureMode));
        OnPropertyChanged(nameof(IsExplorerBannersTab));
        OnPropertyChanged(nameof(IsExplorerSpraysTab));
        OnPropertyChanged(nameof(IsExplorerEmojisTab));
        OnPropertyChanged(nameof(IsExplorerChampionIconsTab));
        OnPropertyChanged(nameof(IsExplorerVectorsTab));
        OnPropertyChanged(nameof(ShowExplorerHeroScroller));
        OnPropertyChanged(nameof(ShowUiAnimatedTypeChips));
        OnPropertyChanged(nameof(ShowExplorerQualityChips));
        OnPropertyChanged(nameof(IsSpineHeaderContext));
        OnPropertyChanged(nameof(ShowSpineHeaderRigControls));
        OnPropertyChanged(nameof(ShowSpineHeaderUndoControls));
        if (value == 1) UiTextures.SetBrowseKind(UiTextureAssetKind.StaticBanner);
        else if (value == 2) UiTextures.SetBrowseKind(UiTextureAssetKind.Spray);
        else if (value == 3) UiTextures.SetBrowseKind(UiTextureAssetKind.Emoji);
        else if (value == 4) UiTextures.SetBrowseKind(UiTextureAssetKind.ChampionIcon);
        else if (value == 5) UiTextures.SetBrowseKind(UiTextureAssetKind.VectorTexture);

        // Reset tab-specific chips when switching to an asset type that doesn't have them
        if (value > 0 && SelectedAssetTypeFilter is "Nameplates" or "Mall" or "Moods" or "Pendants" or "Activity" or "System" or "3D")
            SelectedAssetTypeFilter = "All";
        else if ((value is 0 or 1 or 4 or 5) && SelectedAssetTypeFilter is "Static" or "Animated")
            SelectedAssetTypeFilter = "All";

        if (!ShowExplorerQualityChips && SelectedQualityFilter != ItemQuality.None)
            SelectedQualityFilter = ItemQuality.None;

        UiTextures.SetTypeFilter(SelectedAssetTypeFilter);
        UiTextures.SetQualityFilter(SelectedQualityFilter);
    }

    partial void OnIsEditingUiTextureChanged(bool value)
    {
        OnPropertyChanged(nameof(IsSpineEditorView));
        OnPropertyChanged(nameof(IsUiTextureEditorView));
        OnPropertyChanged(nameof(IsSpineExportView));
        OnPropertyChanged(nameof(IsUiTextureExportView));
        OnPropertyChanged(nameof(IsSpineHeaderContext));
        OnPropertyChanged(nameof(ShowSpineHeaderRigControls));
        OnPropertyChanged(nameof(ShowSpineHeaderUndoControls));
    }

    [RelayCommand]
    public void SetExplorerAssetType(string indexStr)
    {
        if (int.TryParse(indexStr, out int idx))
            ExplorerAssetTypeIndex = Math.Clamp(idx, 0, 5);
    }

    partial void OnShowHudStatsChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowViewportHudOverlay));
    }

    /// <summary>False for assets that are no nameplate, and in Rig mode when the setup pose is not on the plate, where its outline would be in the wrong place.</summary>
    [ObservableProperty] private bool _plateOutlineFits = true;
    public string NameplateFrameTip => PlateOutlineFits
        ? "Safe Frame & Cutout Guide"
        : !GamePaksSource.IsNameplate(CurrentDocument?.UeMetadata) ? "Safe Frame & Cutout Guide: only for nameplates"
        : "Safe Frame & Cutout Guide: Animate mode only here, because the animation moves this nameplate into place";

    partial void OnPlateOutlineFitsChanged(bool value) => PushRenderOptions();

    private void UpdatePlateOutlineFits()
    {
        PlateOutlineFits = CurrentDocument == null ||
            GamePaksSource.IsNameplate(CurrentDocument.UeMetadata) && (!IsRigMode || SnapSolver.SetupPoseSitsOnPlate(CurrentDocument));
        OnPropertyChanged(nameof(NameplateFrameTip)); // the reason can change while the outline stays hidden
    }

    partial void OnShowRulersChanged(bool value)
    {
        if (value) StatusText = "Drag out of a ruler to add a guide. Drag a guide back to remove it, or double-click it to type its position.";
    }

    public void SetGuides(IReadOnlyList<RulerGuide> guides, string description)
    {
        if (CurrentDocument == null) return;
        UndoStack.Execute(new SetGuidesCommand(CurrentDocument, guides, description));
        StatusText = description;
    }

    partial void OnHasLoadedRigChanged(bool value)
    {
        if (value) IsEditingUiTexture = false;
        OnPropertyChanged(nameof(ShowSpineHeaderRigControls));
        OnPropertyChanged(nameof(ShowSpineHeaderUndoControls));
        OnPropertyChanged(nameof(ShowViewportHudOverlay));
    }

    public async Task InitializeAsync()
    {
        await ReloadActiveSourceAsync();
    }

    public INameplateAssetSource? ActiveSource => _activeSource;

    public bool IsExplorerView => SelectedMainTabIndex == 0;
    public bool IsEditorView => SelectedMainTabIndex == 1;
    public bool IsExportView => SelectedMainTabIndex == 2;

    partial void OnSelectedMainTabIndexChanged(int value)
    {
        OnPropertyChanged(nameof(IsExplorerView));
        OnPropertyChanged(nameof(IsEditorView));
        OnPropertyChanged(nameof(IsSpineEditorView));
        OnPropertyChanged(nameof(IsUiTextureEditorView));
        OnPropertyChanged(nameof(IsExportView));
        OnPropertyChanged(nameof(IsSpineExportView));
        OnPropertyChanged(nameof(IsUiTextureExportView));
        OnPropertyChanged(nameof(IsSpineHeaderContext));
        OnPropertyChanged(nameof(ShowSpineHeaderRigControls));
        OnPropertyChanged(nameof(ShowSpineHeaderUndoControls));
        // Pause background Explorer thumbnail workers while editing or exporting so CPU/RAM stay lean
        if (value != 0)
        {
            _thumbCts?.Cancel();
        }
        else
        {
            _thumbCts = new CancellationTokenSource();
        }
    }

    public void RequestCardThumbnail(ExplorerCardViewModel card)
    {
        if (SelectedMainTabIndex != 0) return;
        if (_activeSource != null && _thumbCts != null && !_thumbCts.IsCancellationRequested)
            card.RequestThumbnail(_activeSource, _thumbnailService, _thumbCts.Token);
    }

    public void ReleaseCardThumbnail(ExplorerCardViewModel card)
    {
        card.ReleaseOffscreenThumbnail();
    }

    public void RequestHeroIcon(HeroCategoryItemViewModel item)
    {
        if (SelectedMainTabIndex != 0 || !item.HeroId.HasValue || item.Icon != null) return;
        var cached = _thumbnailService.TryGetCachedHeroIcon(item.Name);
        if (cached != null)
            item.Icon = cached;
    }

    private void PreloadQualityIconsInBackground()
    {
        if (_activeSource is not GamePaksSource paks || _thumbCts == null || _thumbCts.IsCancellationRequested)
            return;

        var ct = _thumbCts.Token;
        var cardsSnapshot = _allCards;
        _ = Task.Run(async () =>
        {
            await _thumbnailService.PreloadQualityIconsAsync(paks, (quality, bmp) =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    switch (quality)
                    {
                        case ItemQuality.Blue: QualityIconBlue = bmp; break;
                        case ItemQuality.Purple: QualityIconPurple = bmp; break;
                        case ItemQuality.Orange: QualityIconOrange = bmp; break;
                    }
                    UiTextures.ApplyQualityIcons(QualityIconBlue, QualityIconPurple, QualityIconOrange, quality == ItemQuality.Red ? bmp : null);
                    foreach (var card in cardsSnapshot)
                    {
                        if (card.Quality == quality && card.QualityIcon == null)
                            card.QualityIcon = bmp;
                    }
                });
            }, ct).ConfigureAwait(false);
        }, ct);
    }

    private void PreloadHeroIconsInBackground()
    {
        if (_activeSource is not GamePaksSource paks || _thumbCts == null || _thumbCts.IsCancellationRequested)
            return;

        var ct = _thumbCts.Token;
        var items = HeroCategories
            .Where(h => h.HeroId.HasValue)
            .Select(h => (h.Name, h.HeroId!.Value))
            .ToList();
        if (items.Count == 0) return;

        var byName = HeroCategories.ToDictionary(h => h.Name, StringComparer.OrdinalIgnoreCase);
        _ = Task.Run(async () =>
        {
            await _thumbnailService.PreloadHeroIconsBatchAsync(paks, items, (name, bmp) =>
            {
                Dispatcher.UIThread.Post(() =>
                {
                    if (byName.TryGetValue(name, out var vm))
                        vm.Icon = bmp;
                });
            }, ct).ConfigureAwait(false);

            // Compact and decommit any temporary full-container index created during first-time icon caching
            var info = GC.GetGCMemoryInfo();
            if (info.TotalCommittedBytes > 900L * 1024 * 1024 || info.FragmentedBytes > 200L * 1024 * 1024)
            {
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            }
        }, ct);
    }

    [RelayCommand]
    public void SelectCategory(HeroCategoryItemViewModel? item)
    {
        if (item == null) return;
        if (!string.Equals(item.Name, "All", StringComparison.OrdinalIgnoreCase) &&
            (SelectedAssetTypeFilter == "Activity" || SelectedAssetTypeFilter == "System"))
        {
            SelectedAssetTypeFilter = "All";
        }
        SelectedCategory = item.Name;
    }

    [RelayCommand]
    public async Task ReloadActiveSourceAsync()
    {
        _discoverCts?.Cancel();
        _thumbCts?.Cancel();
        _discoverCts = new CancellationTokenSource();
        _thumbCts = new CancellationTokenSource();
        var ct = _discoverCts.Token;

        if (_activeSource is { } oldSource)
            _ = Task.Run(oldSource.Dispose); // may wait for the old folder to finish loading
        _activeSource = null;
        _rigLru.Clear();

        IsBusy = true;
        FilteredCards.Clear();
        _allCards.Clear();
        Categories.Clear();
        Categories.Add("All");
        HeroCategories.Clear();
        HeroCategories.Add(new HeroCategoryItemViewModel("All", null, isSelected: true));
        SelectedCategory = "All";

        try
        {
            if (string.IsNullOrWhiteSpace(Settings.GamePaksPath) || !Directory.Exists(Settings.GamePaksPath))
            {
                StatusText = "Game Paks folder not configured. Open Settings to set your Game Paks path.";
                SourceSummaryText = "Game Paks: Not found";
                return;
            }

            var progress = new Progress<string>(msg => StatusText = msg);

            if (Settings.AutoFetchRemoteUsmap || string.IsNullOrWhiteSpace(Settings.UsmapPath) || !File.Exists(Settings.UsmapPath))
            {
                var fetchRes = await UsmapRemoteFetcher.FetchLatestUsmapAsync(progress, ct);
                if (fetchRes.Success && !string.IsNullOrEmpty(fetchRes.LocalPath))
                {
                    bool missingCurrent = string.IsNullOrWhiteSpace(Settings.UsmapPath) || !File.Exists(Settings.UsmapPath);
                    bool remoteIsNewer = !missingCurrent && UsmapRemoteFetcher.CompareUsmapFileNames(fetchRes.FileName, Settings.UsmapPath) > 0;
                    if (missingCurrent || remoteIsNewer)
                    {
                        Settings.UsmapPath = fetchRes.LocalPath;
                        Settings.Save();
                    }
                }
            }

            ct.ThrowIfCancellationRequested(); // another folder was picked meanwhile
            _activeSource = new GamePaksSource(Settings.GamePaksPath, Settings.UsmapPath, EditorSettings.DefaultAesKey);

            SourceSummaryText = _activeSource.SourceLabel;
            var entries = await _activeSource.DiscoverAsync(progress, ct);
            ct.ThrowIfCancellationRequested();

            QualityIconBlue = _thumbnailService.TryGetCachedQualityIcon(ItemQuality.Blue);
            QualityIconPurple = _thumbnailService.TryGetCachedQualityIcon(ItemQuality.Purple);
            QualityIconOrange = _thumbnailService.TryGetCachedQualityIcon(ItemQuality.Orange);

            var favSet = new HashSet<string>(Settings.FavoriteAssetIds ?? new(), StringComparer.OrdinalIgnoreCase);
            _allCards = entries.Select(e => new ExplorerCardViewModel(e)
            {
                IsFavorite = favSet.Contains(e.Id),
                QualityIcon = _thumbnailService.TryGetCachedQualityIcon(e.Quality)
            }).ToList();
            TotalCatalogCount = _allCards.Count;

            // Hero-unified scope list: All, Common, Activity, System, plus all named Heroes
            var heroNameToId = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var extraHeroCategories = new List<string>();
            if (_activeSource is GamePaksSource paksSource && paksSource.CatalogMetadata != null)
            {
                UiTextures.PopulateFromMetadata(paksSource.CatalogMetadata);
                if (paksSource.CatalogMetadata.Heroes != null)
                {
                    foreach (var kv in paksSource.CatalogMetadata.Heroes.OrderBy(k => k.Key))
                        heroNameToId.TryAdd(kv.Value, kv.Key);

                    foreach (var champ in (paksSource.CatalogMetadata.ChampionIcons ?? new List<UiTextureCatalogEntry>()).Concat(paksSource.CatalogMetadata.VectorTextures))
                    {
                        if (champ.HeroId > 0 && paksSource.CatalogMetadata.Heroes.TryGetValue(champ.HeroId, out var heroName))
                            extraHeroCategories.Add(heroName);
                    }
                }
            }

            var cats = _allCards
                .SelectMany(c => string.IsNullOrEmpty(c.HeroName) ? new[] { c.Category } : new[] { c.Category, c.HeroName })
                .Concat(extraHeroCategories)
                .Where(c => !string.IsNullOrWhiteSpace(c))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .OrderBy(c => GamePaksSource.GetCategorySortPriority(c))
                .ThenBy(c => c, StringComparer.OrdinalIgnoreCase);
            foreach (var c in cats)
            {
                Categories.Add(c);
                int? heroId = ResolveHeroIdForCategory(c, heroNameToId);
                if (heroId.HasValue)
                    HeroCategories.Add(new HeroCategoryItemViewModel(c, heroId, isSelected: string.Equals(c, SelectedCategory, StringComparison.OrdinalIgnoreCase)));
            }

            ApplyExplorerFilter();
            _ = Task.Run(() => _thumbnailService.PruneStaleCardCache(entries), ct);
            PreloadQualityIconsInBackground();
            PreloadHeroIconsInBackground();
            StatusText = $"Loaded {TotalCatalogCount} Spine assets from Game Paks.";

            // Trim & compact startup LOH buffers from TOC/Usmap parsing so Working Set drops immediately
            _ = Task.Run(() =>
            {
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            });
        }
        catch (OperationCanceledException)
        {
            StatusText = "Scan cancelled.";
        }
        catch (Exception ex)
        {
            StatusText = $"Source load error: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private static int? ResolveHeroIdForCategory(string category, Dictionary<string, int> heroNameToId)
    {
        if (string.Equals(category, "Common", StringComparison.OrdinalIgnoreCase))
            return 0;
        if (heroNameToId.TryGetValue(category, out int heroId))
            return heroId;
        if (category.StartsWith("Hero ", StringComparison.OrdinalIgnoreCase) &&
            int.TryParse(category.AsSpan(5), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out int parsedId))
            return parsedId;
        return null;
    }

    [RelayCommand]
    public void ClearThumbnailCache()
    {
        _thumbnailService.ClearCache();
        UiTextures.ClearThumbnailCache();
        foreach (var c in _allCards) c.Thumbnail = null;
        foreach (var h in HeroCategories) h.ResetIcon();
        PreloadHeroIconsInBackground();
        StatusText = "Thumbnail cache cleared.";
    }

    partial void OnSearchQueryChanged(string value) => ApplyExplorerFilter();
    partial void OnSelectedCategoryChanged(string value)
    {
        HeroCategoryItemViewModel? matched = null;
        foreach (var h in HeroCategories)
        {
            bool sel = string.Equals(h.Name, value, StringComparison.OrdinalIgnoreCase);
            h.IsSelected = sel;
            if (sel) matched = h;
        }
        UiTextures.SetHeroFilter(matched?.HeroId);
        ApplyExplorerFilter();
    }
    partial void OnSelectedAssetTypeFilterChanged(string value)
    {
        OnPropertyChanged(nameof(IsTypeAll));
        OnPropertyChanged(nameof(IsTypeFavorites));
        OnPropertyChanged(nameof(IsTypeRecent));
        OnPropertyChanged(nameof(IsTypeNameplates));
        OnPropertyChanged(nameof(IsTypeMall));
        OnPropertyChanged(nameof(IsTypeMoods));
        OnPropertyChanged(nameof(IsTypePendants));
        OnPropertyChanged(nameof(IsTypeCommon));
        OnPropertyChanged(nameof(IsTypeActivity));
        OnPropertyChanged(nameof(IsTypeSystem));
        OnPropertyChanged(nameof(IsType3D));
        OnPropertyChanged(nameof(IsTypeStatic));
        OnPropertyChanged(nameof(IsTypeAnimated));
        UiTextures.SetTypeFilter(value);
        ApplyExplorerFilter();
    }

    [RelayCommand]
    public void SetAssetTypeFilter(string filter)
    {
        if (string.IsNullOrWhiteSpace(filter)) return;
        if ((filter == "Activity" || filter == "System") && SelectedCategory != "All")
            SelectedCategory = "All";
        SelectedAssetTypeFilter = filter;
    }

    partial void OnSelectedQualityFilterChanged(ItemQuality value)
    {
        OnPropertyChanged(nameof(IsQualityBlue));
        OnPropertyChanged(nameof(IsQualityPurple));
        OnPropertyChanged(nameof(IsQualityOrange));
        UiTextures.SetQualityFilter(value);
        ApplyExplorerFilter();
    }

    [RelayCommand]
    public void ToggleQualityFilter(string qualityName)
    {
        ItemQuality target = qualityName switch
        {
            "Blue" => ItemQuality.Blue,
            "Purple" => ItemQuality.Purple,
            "Orange" => ItemQuality.Orange,
            "Red" => ItemQuality.Red,
            _ => ItemQuality.None
        };
        SelectedQualityFilter = SelectedQualityFilter == target ? ItemQuality.None : target;
    }

    [RelayCommand]
    public void ToggleFavorite(ExplorerCardViewModel? card)
    {
        if (card == null) return;
        card.IsFavorite = !card.IsFavorite;
        Settings.FavoriteAssetIds ??= new();
        Settings.FavoriteAssetIds.RemoveAll(id => string.Equals(id, card.Entry.Id, StringComparison.OrdinalIgnoreCase));
        if (card.IsFavorite)
            Settings.FavoriteAssetIds.Add(card.Entry.Id);
        Settings.Save();
        if (SelectedAssetTypeFilter == "Favorites")
            ApplyExplorerFilter();
        StatusText = card.IsFavorite ? $"Pinned '{card.DisplayName}' to Favorites." : $"Removed '{card.DisplayName}' from Favorites.";
        ShowToast("FAVORITE", card.IsFavorite ? $"Pinned '{card.DisplayName}'" : $"Removed '{card.DisplayName}'", ToastKind.Info, 1700);
    }

    private void RecordRecentAsset(string assetId)
    {
        if (string.IsNullOrWhiteSpace(assetId)) return;
        Settings.RecentAssetIds ??= new();
        Settings.RecentAssetIds.RemoveAll(id => string.Equals(id, assetId, StringComparison.OrdinalIgnoreCase));
        Settings.RecentAssetIds.Insert(0, assetId);
        if (Settings.RecentAssetIds.Count > 24)
            Settings.RecentAssetIds.RemoveRange(24, Settings.RecentAssetIds.Count - 24);
        Settings.Save();
    }

    private void ApplyExplorerFilter()
    {
        FilteredCards.Clear();
        string q = SearchQuery?.Trim() ?? string.Empty;
        string cat = SelectedCategory ?? "All";
        string typeFilter = SelectedAssetTypeFilter ?? "All";

        IEnumerable<ExplorerCardViewModel> source = _allCards;
        if (typeFilter == "Recent")
        {
            var recentOrder = Settings.RecentAssetIds ?? new();
            var byId = _allCards.ToDictionary(c => c.Entry.Id, StringComparer.OrdinalIgnoreCase);
            var ordered = new List<ExplorerCardViewModel>();
            foreach (string id in recentOrder)
            {
                if (byId.TryGetValue(id, out var c))
                    ordered.Add(c);
            }
            source = ordered;
        }

        foreach (var card in source)
        {
            // 1. Asset Type filter chip
            bool typeMatch = typeFilter switch
            {
                "All" => true,
                "Favorites" => card.IsFavorite,
                "Recent" => true,
                "Common" => string.Equals(card.Category, "Common", StringComparison.OrdinalIgnoreCase),
                "Activity" => string.Equals(card.Category, "Activity", StringComparison.OrdinalIgnoreCase),
                "System" => string.Equals(card.Category, "System", StringComparison.OrdinalIgnoreCase),
                "3D" => card.Is3DComposite,
                _ => string.Equals(card.AssetType, typeFilter, StringComparison.OrdinalIgnoreCase)
            };
            if (!typeMatch) continue;

            // 2. Unified Hero / Category scope dropdown
            if (cat != "All" &&
                !string.Equals(card.Category, cat, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(card.HeroName, cat, StringComparison.OrdinalIgnoreCase))
                continue;

            // 3. Quality filter chip
            if (SelectedQualityFilter != ItemQuality.None && card.Quality != SelectedQualityFilter)
                continue;

            // 4. Free-text search
            if (q.Length > 0 &&
                !card.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !card.AssetId.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !card.HeroName.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !card.Subtitle.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !card.Category.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !card.SubGroup.Contains(q, StringComparison.OrdinalIgnoreCase) &&
                !card.QualityLabel.Contains(q, StringComparison.OrdinalIgnoreCase))
                continue;

            FilteredCards.Add(card);
        }
        FilteredCatalogCount = FilteredCards.Count;
    }

    // Goes up with every open, so a slow load can tell that the user has moved on.
    private int _openTicket;

    /// <summary>After a background load: false when something else was opened meanwhile, or the user keeps edits made while it ran.</summary>
    private async Task<bool> CanFinishOpenAsync(int ticket, int revision)
    {
        if (ticket != _openTicket) return false;
        if (UndoStack.Revision == revision || await CanReplaceDocumentAsync()) return ticket == _openTicket;
        StatusText = "Opening was cancelled to keep your changes.";
        return false;
    }

    [RelayCommand]
    public async Task<bool> OpenCardAsync(ExplorerCardViewModel? card)
    {
        if (card == null || _activeSource == null) return false;

        string cacheKey = $"{card.Entry.SourceKind}|{card.Entry.Id}";
        bool alreadyOpen = _rigLru.Any(n => n.Key == cacheKey && ReferenceEquals(n.Doc, CurrentDocument));
        if (!alreadyOpen && !await CanReplaceDocumentAsync()) return false;

        int ticket = ++_openTicket;
        int revision = UndoStack.Revision;
        SelectedExplorerCard = card;
        RecordRecentAsset(card.Entry.Id);
        if (alreadyOpen)
        {
            // Just return to it: reloading would drop its undo history and project link.
            IsEditingUiTexture = false;
            SelectedMainTabIndex = 1;
            return true;
        }

        var cachedNode = _rigLru.First;
        while (cachedNode != null)
        {
            if (cachedNode.Value.Key == cacheKey)
            {
                _rigLru.Remove(cachedNode);
                _rigLru.AddFirst(cachedNode);
                LoadDocumentIntoViewer(cachedNode.Value.Doc);
                SelectedMainTabIndex = 1;
                StatusText = $"Switched to cached {card.DisplayName} (instant).";
                return true;
            }
            cachedNode = cachedNode.Next;
        }

        IsBusy = true;
        StatusText = $"Loading {card.DisplayName} and decoding referenced textures...";

        try
        {
            var doc = await _activeSource.LoadNameplateAsync(card.Entry, maxTextureDimension: 0);
            if (!await CanFinishOpenAsync(ticket, revision)) return false;
            LoadDocumentIntoViewer(doc);

            _rigLru.AddFirst((cacheKey, doc));
            while (_rigLru.Count > MaxCachedRigs)
                _rigLru.RemoveLast();

            SelectedMainTabIndex = 1; // Jump to Viewer
            StatusText = $"Loaded {card.DisplayName} ({doc.Bones.Count} bones, {doc.Slots.Count} slots, {doc.Atlas?.Pages.Count ?? 0} texture page(s)).";
            return true;
        }
        catch (Exception ex)
        {
            if (ticket == _openTicket) StatusText = $"Failed to load {card.DisplayName}: {ex.Message}";
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    [RelayCommand]
    public async Task NewNameplateTemplateAsync()
    {
        if (!await CanReplaceDocumentAsync()) return;
        _openTicket++;
        var doc = NameplateTemplateFactory.CreateBlankNameplateTemplate();
        LoadDocumentIntoViewer(doc);
        ShowNameplateFrame = true;
        ShowClippingMasks = true;
        UseClipping = true;
        IsPlaying = false;
        SelectedMainTabIndex = 1;
        StatusText = "Created Nameplate Template.";
        ShowToast("TEMPLATE", "Nameplate Template ready (848×192 + Cutout Mask)", ToastKind.Success, 2600);
    }

    public async Task OpenExternalFileAsync(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath)) return;
        if (!await CanReplaceDocumentAsync()) return;
        if (filePath.EndsWith(ProjectWorkspace.FileExtension, StringComparison.OrdinalIgnoreCase)
            || filePath.EndsWith(ProjectWorkspace.LegacyFileExtension, StringComparison.OrdinalIgnoreCase))
        {
            await OpenProjectAsync(filePath);
            return;
        }
        int ticket = ++_openTicket;
        int revision = UndoStack.Revision;
        IsBusy = true;
        StatusText = $"Opening {Path.GetFileName(filePath)}...";

        try
        {
            RigDocument doc;
            if (filePath.EndsWith(".json", StringComparison.OrdinalIgnoreCase))
            {
                doc = await Task.Run(() => UeJsonBundleLoader.LoadFromJsonFiles(filePath));
            }
            else
            {
                StatusText = $"Unsupported file type: {Path.GetExtension(filePath)}";
                return;
            }

            if (!await CanFinishOpenAsync(ticket, revision)) return;
            LoadDocumentIntoViewer(doc);
            SelectedMainTabIndex = 1;
            StatusText = $"Opened {Path.GetFileName(filePath)} successfully.";
        }
        catch (Exception ex)
        {
            StatusText = $"Failed to open {Path.GetFileName(filePath)}: {ex.Message}";
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void LoadDocumentIntoViewer(RigDocument doc, RigDocument? providedVanilla = null)
    {
        IsEditingUiTexture = false;
        // The cache is for untouched originals: an edited or saved rig must not come back as the game's version.
        if (UndoStack.CanUndo || UndoStack.CanRedo || UndoStack.IsDirty || CurrentProjectPath != null)
        {
            var edited = _rigLru.FirstOrDefault(n => ReferenceEquals(n.Doc, CurrentDocument));
            if (edited.Doc != null) _rigLru.Remove(edited);
        }
        // Detach from the previous project so Save can't overwrite it with a different document.
        CurrentProjectPath = null;
        _isLoadingDocument = true;
        try
        {
            // Clear stale references from the previous rig BEFORE mutating CurrentRigState or ComboBox collections
            // (otherwise SkinNames.Clear()/SelectedSkinNameChanged can evaluate the previous rig's _activeAnimation on the new rig).
            IsPlaying = false;
            _activeAnimation = null;
            _uncommittedAnimatePoses.Clear();
            MixerEnabled = false;
            Mixer.ResetTimes();

            CurrentDocument = doc;
            CurrentRigState = new RigState(doc);
            HasLoadedRig = true;
            if (doc.Guides.Count > 0) ShowRulers = true; // saved guides must not look lost
            UpdatePlateOutlineFits();

            var meta = doc.UeMetadata;
            ActiveAssetTitle = meta?.DisplayName ?? doc.Header.Version;
            ActiveAssetSubtitle = !string.IsNullOrEmpty(meta?.SkeletonPackage)
                ? meta.SkeletonPackage
                : (meta?.SkeletonDataFileName ?? "");

            // Populate Skins
            SkinNames.Clear();
            foreach (var s in doc.Skins) SkinNames.Add(s.Name);
            SelectedSkinName = CurrentRigState.ActiveSkin?.Name ?? SkinNames.FirstOrDefault();

            // Populate Animations
            AnimationNames.Clear();
            AnimationNames.Add("(Setup Pose)");
            foreach (var a in doc.Animations) AnimationNames.Add(a.Name);
            var defaultAnim = doc.FindAnimation("Anim_Loop") ?? doc.Animations.FirstOrDefault();
            _activeAnimation = defaultAnim;
            SelectedAnimationName = defaultAnim?.Name ?? "(Setup Pose)";
            AnimationDuration = defaultAnim?.Duration ?? 0.0;
            SyncWorkAreaFromDocument();
            _exactAnimTime = EffectiveLoopStart;
            _uiSyncAccum = 0.0;
            _lastDisplayedFrame = -1;
            _suppressTimeApply = true;
            CurrentTime = _exactAnimTime;
            _suppressTimeApply = false;
            IsPlaying = defaultAnim != null && defaultAnim.Duration > 0.001f;

            // Populate Atlas Pages & Referenced Textures
            AtlasPages.Clear();
            if (doc.Atlas != null)
            {
                foreach (var p in doc.Atlas.Pages)
                    AtlasPages.Add(new AtlasPageRowViewModel(p));
            }
            SelectedAtlasPage = AtlasPages.FirstOrDefault();
            RefreshFilteredAtlasRegions();

            // Cooked scale badge
            UpdateCookedScaleBadgeFromAtlas();

            // Populate Slots (Photoshop order: front-most / highest draw index at top)
            _layerThumbnailService.Clear();
            PopulateSlotsListInPhotoshopOrder();

            // Populate Bones (with hierarchy depth indent)
            Bones.Clear();
            var depths = new int[doc.Bones.Count];
            for (int i = 0; i < doc.Bones.Count; i++)
            {
                int p = doc.Bones[i].ParentIndex;
                depths[i] = p >= 0 && p < i ? depths[p] + 1 : 0;
                string indent = new string(' ', Math.Min(depths[i], 12) * 2);
                Bones.Add(new BoneRowViewModel
                {
                    Index = i,
                    Name = doc.Bones[i].Name,
                    DisplayLabel = $"{indent}{(depths[i] > 0 ? "└ " : "")}{doc.Bones[i].Name}",
                    TransformModeText = doc.Bones[i].TransformMode.ToString(),
                    Length = doc.Bones[i].Length
                });
            }

            // Populate Unified Constraints
            Constraints.Clear();
            var cList = new List<ConstraintRowViewModel>();
            foreach (var ik in doc.IkConstraints)
                cList.Add(new ConstraintRowViewModel { Order = ik.Order, Kind = "IK", Name = ik.Name, Summary = $"{ik.BoneIndices.Count}-bone → {doc.Bones[ik.TargetBoneIndex].Name} (mix={ik.Mix:0.##})" });
            foreach (var tc in doc.TransformConstraints)
                cList.Add(new ConstraintRowViewModel { Order = tc.Order, Kind = "Transform", Name = tc.Name, Summary = $"{tc.BoneIndices.Count} bone(s) → {doc.Bones[tc.TargetBoneIndex].Name} (rot={tc.MixRotate:0.##}, x={tc.MixX:0.##}, y={tc.MixY:0.##})" });
            foreach (var pc in doc.PathConstraints)
                cList.Add(new ConstraintRowViewModel { Order = pc.Order, Kind = "Path", Name = pc.Name, Summary = $"{pc.BoneIndices.Count} bone(s) → {doc.Slots[pc.TargetSlotIndex].Name}" });
            foreach (var item in cList.OrderBy(c => c.Order))
                Constraints.Add(item);

            ResetMixerForDocument();
            EvaluatePoseAtCurrentTime();
            PushRenderOptions();
            RigStateChanged?.Invoke(CurrentRigState, true);
            InitializeAuthoringForDocument();

            if (providedVanilla != null)
                SetVanillaSnapshot(providedVanilla);
            else
                CaptureVanillaSnapshotAsync(doc);

            RefreshCompositeGroupForActiveDocument(doc);
        }
        finally
        {
            _isLoadingDocument = false;
        }
    }

    public void TickAnimation(double deltaSeconds)
    {
        if (_isLoadingDocument || !IsPlaying || CurrentRigState == null || _activeAnimation == null)
            return;

        double loopStart = EffectiveLoopStart;
        double loopEnd = EffectiveLoopEnd;
        double loopSpan = loopEnd - loopStart;
        if (loopSpan <= 0.001)
            return;

        double cur = _exactAnimTime;
        if (cur < loopStart - 0.0001 || cur > loopEnd + 0.0001)
            cur = loopStart;

        double next = cur + deltaSeconds * PlaybackSpeed;
        if (IsLooping)
        {
            double offset = (next - loopStart) % loopSpan;
            if (offset < 0) offset += loopSpan;
            next = loopStart + offset;
        }
        else if (next >= loopEnd)
        {
            _exactAnimTime = next = WholeFrame(loopEnd);
            IsPlaying = false;
        }

        _exactAnimTime = next;
        if (MixerEnabled) Mixer.Advance(deltaSeconds);
        EvaluatePoseAt(_exactAnimTime, updateUiText: false);
        ViewportRedrawRequested?.Invoke();

        // Throttle Avalonia Slider + TextBlock binding updates (~20 Hz) to avoid 60-144 Hz full XAML re-layout passes
        _uiSyncAccum += deltaSeconds;
        if (_uiSyncAccum >= 0.05 || !IsPlaying)
        {
            _uiSyncAccum = 0.0;
            _suppressTimeApply = true;
            CurrentTime = _exactAnimTime;
            _suppressTimeApply = false;
            UpdateTimeReadout(_exactAnimTime);
            TimelineTimeSyncRequested?.Invoke((float)_exactAnimTime);
        }
    }

    /// <summary>The time of the frame nearest to <paramref name="time"/>: new keys go to whole frames, so the playhead has to rest on one.</summary>
    private double WholeFrame(double time)
    {
        float fps = CurrentDocument?.Header.Fps > 0 ? CurrentDocument.Header.Fps : 30f;
        double end = EffectiveLoopEnd;
        float frame = TimelineEditor.SnapToFrame((float)time, fps);
        // An end between two frames must not push the playhead past it. 0.006: In and Out are rounded to 2 decimals.
        return time <= end && frame > end + 0.006 ? TimelineEditor.SnapToFrame(frame - 1f / fps, fps) : frame;
    }

    partial void OnIsPlayingChanged(bool value)
    {
        if (value || _isLoadingDocument) return;
        _exactAnimTime = WholeFrame(_exactAnimTime);
        _suppressTimeApply = true; // a pose that is not keyed yet survives a pause
        CurrentTime = _exactAnimTime;
        _suppressTimeApply = false;
        EvaluatePoseAtCurrentTime();
        ViewportRedrawRequested?.Invoke();
    }

    private void EvaluatePoseAtCurrentTime()
    {
        _exactAnimTime = CurrentTime;
        EvaluatePoseAt(_exactAnimTime, updateUiText: true);
    }

    private void EvaluatePoseAt(double timeSec, bool updateUiText, bool applyUncommitted = false)
    {
        if (CurrentRigState == null) return;
        CurrentRigState.SetToSetupPose();
        if (!IsRigMode && _activeAnimation != null)
        {
            float fps = CurrentDocument?.Header.Fps > 0 ? CurrentDocument.Header.Fps : 30f;
            RigEvaluator.ApplyAnimation(
                CurrentRigState,
                _activeAnimation,
                (float)timeSec,
                loop: IsLooping,
                alpha: 1f,
                blend: MixBlend.First,
                stepped: IsSteppedPlayback,
                fps: fps);
            if (MixerEnabled)
                Mixer.ApplyOverlays(CurrentRigState, stepped: IsSteppedPlayback, fps: fps);
        }

        if (!IsRigMode && (applyUncommitted || _uncommittedAnimatePoses.Count > 0))
        {
            foreach (var kv in _uncommittedAnimatePoses)
                if (kv.Key >= 0 && kv.Key < CurrentRigState.Bones.Length)
                    kv.Value.ApplyToState(CurrentRigState.Bones[kv.Key]);
        }

        CurrentRigState.UpdateWorldTransform(disableConstraints: DisableConstraints);
        EvaluateVanillaAndCompositeAtCurrentTime(timeSec);

        if (updateUiText)
        {
            UpdateTimeReadout(timeSec);
            TimelineTimeSyncRequested?.Invoke((float)timeSec);
            PushGhostContext();
            if (!IsPlaying)
            {
                SyncSelectedBoneInspector();
                SyncSelectedSlotInspector();
            }
        }
        else if (GhostingEnabled)
        {
            PushGhostContext();
        }
    }

    private void UpdateTimeReadout(double timeSec)
    {
        float rigFps = CurrentDocument?.Header.Fps > 0 ? CurrentDocument.Header.Fps : 30f;
        int frame = (int)Math.Round(timeSec * rigFps);
        if (frame != _lastDisplayedFrame || !IsPlaying)
        {
            _lastDisplayedFrame = frame;
            double endRef = EffectiveLoopEnd > 0.01 ? EffectiveLoopEnd : AnimationDuration;
            int totalFrames = (int)Math.Round(endRef * rigFps);
            string regionTag = WorkAreaEnabled ? $"  [{WorkAreaStart:0.00}s–{WorkAreaEnd:0.00}s]" : "";
            TimeReadoutText = $"{timeSec:0.00}s / {endRef:0.00}s  (F{frame}/{totalFrames}){regionTag}";
        }
    }

    partial void OnCurrentTimeChanged(double value)
    {
        if (_suppressTimeApply) return;
        _uncommittedAnimatePoses.Clear();
        EvaluatePoseAtCurrentTime();
        ViewportRedrawRequested?.Invoke();
    }

    partial void OnSelectedAnimationNameChanged(string? value)
    {
        if (_isLoadingDocument || CurrentDocument == null) return;
        _uncommittedAnimatePoses.Clear();
        _activeAnimation = string.IsNullOrEmpty(value) || value == "(Setup Pose)"
            ? null
            : CurrentDocument.FindAnimation(value);
        AnimationDuration = _activeAnimation?.Duration ?? 0.0;
        SyncWorkAreaFromDocument();
        _suppressTimeApply = true;
        CurrentTime = WholeFrame(EffectiveLoopStart);
        _suppressTimeApply = false;
        EvaluatePoseAtCurrentTime();
        RefreshDiagnosticsAndFlipbooks();
        TimelineContextRefreshRequested?.Invoke();
        ViewportRedrawRequested?.Invoke();
    }

    partial void OnSelectedSkinNameChanged(string? value)
    {
        if (_isLoadingDocument || CurrentDocument == null || CurrentRigState == null || string.IsNullOrEmpty(value)) return;
        var skin = CurrentDocument.FindSkin(value);
        if (skin != null)
        {
            CurrentRigState.SetSkin(skin);
            EvaluatePoseAtCurrentTime();
            ViewportRedrawRequested?.Invoke();
        }
    }

    partial void OnRegionSearchQueryChanged(string value) => RefreshFilteredAtlasRegions();
    partial void OnSelectedAtlasPageChanged(AtlasPageRowViewModel? value) => RefreshFilteredAtlasRegions();

    private void RefreshFilteredAtlasRegions()
    {
        FilteredAtlasRegions.Clear();
        var page = SelectedAtlasPage?.Page;
        if (page == null) return;
        string q = RegionSearchQuery?.Trim() ?? string.Empty;
        foreach (var r in page.Regions)
        {
            if (q.Length == 0 || r.Name.Contains(q, StringComparison.OrdinalIgnoreCase))
                FilteredAtlasRegions.Add(r);
        }
    }

    partial void OnShowImagesChanged(bool value) => PushRenderOptions();
    partial void OnShowBonesChanged(bool value) => PushRenderOptions();
    partial void OnShowMeshWireframeChanged(bool value) => PushRenderOptions();
    partial void OnShowClippingMasksChanged(bool value) => PushRenderOptions();
    partial void OnShowNameplateFrameChanged(bool value) => PushRenderOptions();
    partial void OnUseClippingChanged(bool value) => PushRenderOptions();
    partial void OnSilhouetteModeChanged(bool value) => PushRenderOptions();
    partial void OnFlipXChanged(bool value) => PushRenderOptions();
    partial void OnSelectedBackgroundIndexChanged(int value) => PushRenderOptions();
    partial void OnSelectedBoneChanged(BoneRowViewModel? value)
    {
        PushRenderOptions();
        SyncSelectedBoneInspector();
        RefreshVertexWeights();
        TimelineContextRefreshRequested?.Invoke();
    }

    partial void OnDisableConstraintsChanged(bool value)
    {
        EvaluatePoseAtCurrentTime();
        PushRenderOptions();
    }

    private void PushRenderOptions()
    {
        var opts = new RenderOptions
        {
            ShowImages = ShowImages,
            ShowBones = ShowBones,
            ShowMeshWireframe = ShowMeshWireframe,
            ShowClippingMasks = ShowClippingMasks,
            ShowNameplateFrame = ShowNameplateFrame && PlateOutlineFits,
            UseClipping = UseClipping,
            DisableConstraints = DisableConstraints,
            SilhouetteMode = SilhouetteMode,
            FlipX = FlipX,
            SelectedBoneIndex = SelectedBone?.Index ?? -1,
            SelectedSlotIndex = SelectedSlot?.Index ?? -1,
            GhostingEnabled = GhostingEnabled,
            GhostBeforeCount = GhostBeforeCount,
            GhostAfterCount = GhostAfterCount,
            GhostStepFrames = GhostStepFrames
        };
        var bg = (ViewportBackgroundMode)Math.Clamp(SelectedBackgroundIndex, 0, 3);
        RenderOptionsChanged?.Invoke(opts, bg);
    }

    public void UpdateFrameMetrics(RenderMetrics m, float zoom, double fps)
    {
        HudStatsText = $"{fps:0} FPS  •  Zoom {zoom * 100f:0}%  •  {m.VisibleSlots} slots  •  {m.TotalTriangles:N0} tris  •  {m.DrawCalls} draws";
    }

    [RelayCommand]
    public void TogglePlayPause()
    {
        if (_activeAnimation == null) return;
        if (IsRigMode) IsRigMode = false; // Rig mode shows the still setup pose
        IsPlaying = !IsPlaying;
    }

    [RelayCommand]
    public void JumpToFirstFrame()
    {
        IsPlaying = false;
        CurrentTime = WholeFrame(EffectiveLoopStart);
    }

    [RelayCommand]
    public void JumpToLastFrame()
    {
        IsPlaying = false;
        CurrentTime = WholeFrame(EffectiveLoopEnd > 0.01 ? EffectiveLoopEnd : ScrubberDuration);
    }

    [RelayCommand]
    public void StepBackward()
    {
        IsPlaying = false;
        float fps = CurrentDocument?.Header.Fps > 0 ? CurrentDocument.Header.Fps : 30f;
        double minT = EffectiveLoopStart;
        double maxT = EffectiveLoopEnd > minT + 0.01 ? EffectiveLoopEnd : ScrubberDuration;
        double t = CurrentTime - 1.0 / fps;
        if (t < minT - 0.006) t = IsLooping ? Math.Max(minT, maxT - 1.0 / fps) : minT; // 0.006: see WholeFrame
        CurrentTime = WholeFrame(t);
    }

    [RelayCommand]
    public void StepForward()
    {
        IsPlaying = false;
        float fps = CurrentDocument?.Header.Fps > 0 ? CurrentDocument.Header.Fps : 30f;
        double minT = EffectiveLoopStart;
        double maxT = EffectiveLoopEnd > minT + 0.01 ? EffectiveLoopEnd : ScrubberDuration;
        double t = CurrentTime + 1.0 / fps;
        if (t > maxT + 0.006) t = IsLooping ? minT : maxT; // 0.006: see WholeFrame
        CurrentTime = WholeFrame(t);
    }

    [RelayCommand]
    public void ShowAllSlots()
    {
        if (CurrentDocument == null) return;
        var changes = new List<(int, bool, bool)>();
        for (int i = 0; i < CurrentDocument.Slots.Count; i++)
        {
            if (CurrentDocument.Slots[i].IsHidden)
                changes.Add((i, true, false));
        }
        if (changes.Count == 0) return;

        UndoStack.Execute(new SetSlotsHiddenCommand(CurrentDocument, changes, "Show All Layers"));
        SyncSlotRowsVisibilityFromDocument();
        StatusText = "All layers visible.";
    }

    public bool ExportSelectedTexturePng(string outputPath, bool regionBoxes = false)
    {
        var page = SelectedAtlasPage?.Page;
        if (page?.RgbaBytes == null || page.PhysicalWidth <= 0 || page.PhysicalHeight <= 0)
            return false;

        AtlasUnpacker.SavePng(regionBoxes ? AtlasUnpacker.DrawRegionBoxes(page) : page.RgbaBytes, page.PhysicalWidth, page.PhysicalHeight, outputPath);
        StatusText = $"Exported texture PNG {(regionBoxes ? "with region boxes " : "")}to {outputPath}";
        return true;
    }

    public bool ExportAtlasText(string outputPath)
    {
        if (CurrentDocument?.Atlas == null) return false;
        File.WriteAllText(outputPath, CurrentDocument.Atlas.RawAtlasText);
        StatusText = $"Exported .atlas to {outputPath}";
        return true;
    }

    public bool ExportBinarySkel(string outputPath)
    {
        if (CurrentDocument == null) return false;
        var validation = RigValidator.ValidateAndSerialize(CurrentDocument);
        if (validation.HasErrors || validation.SerializedSkelBytes == null)
        {
            StatusText = "Export .skel failed: " + string.Join("; ", validation.Issues.Where(i => i.IsError));
            return false;
        }
        File.WriteAllBytes(outputPath, validation.SerializedSkelBytes);
        StatusText = $"Exported validated v4.0.45 .skel ({validation.SerializedSkelBytes.Length:N0} bytes) to {outputPath}";
        return true;
    }

    public async Task<int> UnpackAllSpritesAsync(string outputDirectory)
    {
        if (CurrentDocument?.Atlas == null) return 0;
        var atlas = CurrentDocument.Atlas;
        IsBusy = true;
        StatusText = $"Unpacking {atlas.Regions.Count} sprites to {outputDirectory}...";
        try
        {
            int count = await Task.Run(() => AtlasUnpacker.UnpackAllToDirectory(atlas, outputDirectory, restoreOriginalSize: true));
            StatusText = $"Unpacked {count} untrimmed sprites to {outputDirectory}";
            return count;
        }
        catch (Exception ex)
        {
            StatusText = $"Unpack failed: {ex.Message}";
            return 0;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public bool ExportSelectedSpritePng(string outputPath)
    {
        if (CurrentDocument?.Atlas == null || SelectedAtlasRegion == null) return false;
        try
        {
            var sprite = AtlasUnpacker.ExtractRegion(CurrentDocument.Atlas, SelectedAtlasRegion, restoreOriginalSize: true);
            AtlasUnpacker.SavePng(sprite.RgbaBytes, sprite.Width, sprite.Height, outputPath);
            StatusText = $"Exported sprite '{sprite.Name}' ({sprite.Width}×{sprite.Height}) to {outputPath}";
            return true;
        }
        catch (Exception ex)
        {
            StatusText = $"Sprite export failed: {ex.Message}";
            return false;
        }
    }

    public async Task<bool> ReplaceSelectedAtlasTextureAsync(string imagePath)
    {
        if (CurrentDocument?.Atlas == null) return false;
        var pageRow = SelectedAtlasPage ?? AtlasPages.FirstOrDefault();
        if (pageRow == null)
        {
            StatusText = "No atlas page available to replace.";
            return false;
        }

        var page = pageRow.Page;
        int prevW = page.PhysicalWidth > 0 ? page.PhysicalWidth : page.DeclaredWidth;
        int prevH = page.PhysicalHeight > 0 ? page.PhysicalHeight : page.DeclaredHeight;
        string fileName = Path.GetFileName(imagePath);

        IsBusy = true;
        StatusText = $"Loading replacement atlas texture '{fileName}'...";
        try
        {
            var atlas = CurrentDocument.Atlas;
            var compare = PrepareCompare(CurrentDocument);
            var (decoded, changes) = await Task.Run(() =>
            {
                var image = AtlasTextureLoader.LoadFromFile(imagePath);
                return (image, compare(atlas, atlas.WithPicture(page, image.RgbaBytes, image.Width, image.Height), atlas.Regions.Select(r => r.Name)));
            });
            if (!CanApplyImport(CurrentDocument?.Atlas?.Pages.Contains(page) == true)) return false;

            var cmd = new ReplaceAtlasPageTextureCommand(
                page,
                decoded.RgbaBytes,
                decoded.Width,
                decoded.Height,
                decoded.FormatLabel);
            UndoStack.Execute(cmd);

            if (SelectedAtlasPage != pageRow)
                SelectedAtlasPage = pageRow;

            RefreshAtlasPagesDisplay();
            ViewportRedrawRequested?.Invoke();

            // Check aspect ratio against declared/original atlas dimensions to warn if stretched
            int refW = page.DeclaredWidth > 0 ? page.DeclaredWidth : prevW;
            int refH = page.DeclaredHeight > 0 ? page.DeclaredHeight : prevH;
            bool aspectMismatch = false;
            if (refW > 0 && refH > 0)
            {
                double expectedAspect = (double)refW / refH;
                double actualAspect = (double)decoded.Width / decoded.Height;
                aspectMismatch = Math.Abs(expectedAspect - actualAspect) / Math.Max(expectedAspect, 0.0001) > 0.02;
            }

            string pageLabel = string.IsNullOrEmpty(page.TextureObjectName) ? page.Name : page.TextureObjectName;
            if (aspectMismatch)
            {
                StatusText = $"Replaced '{pageLabel}' with {fileName} ({decoded.Width}×{decoded.Height}) — aspect ratio differs from {refW}×{refH} .atlas layout (Ctrl+Z to undo).";
                ShowToast("ATLAS REPLACED", $"{decoded.Width}×{decoded.Height} (aspect differs from {refW}×{refH})", ToastKind.Warning, 3000);
            }
            else if (prevW > 0 && prevH > 0 && (decoded.Width != prevW || decoded.Height != prevH))
            {
                StatusText = $"Replaced '{pageLabel}' with {fileName} ({decoded.Width}×{decoded.Height}, was {prevW}×{prevH}) — UVs auto-scaled (Ctrl+Z to undo).";
                ShowToast("ATLAS REPLACED", $"{fileName} ({decoded.Width}×{decoded.Height})", ToastKind.Success, 2400);
            }
            else
            {
                StatusText = $"Replaced '{pageLabel}' with {fileName} ({decoded.Width}×{decoded.Height}) — Ctrl+Z to undo.";
                ShowToast("ATLAS REPLACED", $"{fileName} ({decoded.Width}×{decoded.Height})", ToastKind.Success, 2200);
            }

            HintAtHiddenArt(changes.Added);
            return true;
        }
        catch (Exception ex)
        {
            StatusText = $"Replace atlas texture failed: {ex.Message}";
            ShowToast("TEXTURE ERROR", ex.Message, ToastKind.Warning, 3200);
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    internal void RefreshAtlasPagesDisplay()
    {
        foreach (var row in AtlasPages)
            row.NotifyTextureChanged();
        UpdateCookedScaleBadgeFromAtlas();
        RefreshSlotThumbnails();
    }

    /// <summary>Thumbnails have the theme's background baked in.</summary>
    public void RefreshThumbnailsAfterThemeChange()
    {
        foreach (var card in _allCards) card.Thumbnail = null;
        ApplyExplorerFilter();
        RefreshSlotThumbnails();
        SyncSelectedBoneInspector();
        SyncSelectedSlotInspector();
    }

    public void RefreshSlotThumbnails()
    {
        if (CurrentDocument == null || CurrentRigState == null) return;
        _layerThumbnailService.Clear();
        foreach (var row in Slots)
        {
            var thumb = _layerThumbnailService.GetSlotThumbnail(CurrentDocument, CurrentRigState, row.Slot);
            row.SyncFromState(thumb, updateThumbnail: true);
        }
    }

    private void UpdateCookedScaleBadgeFromAtlas()
    {
        var firstPage = CurrentDocument?.Atlas?.Pages.FirstOrDefault();
        if (firstPage != null && firstPage.PhysicalWidth > 0)
        {
            if (firstPage.IsDownscaled)
            {
                CookedScaleBadge = $"{firstPage.PhysicalWidth}×{firstPage.PhysicalHeight} ({firstPage.CookScaleX:0.00}×)";
                CookedScaleTooltip =
                    $"Texture is {firstPage.PhysicalWidth}×{firstPage.PhysicalHeight} " +
                    $"({firstPage.CookScaleX * 100f:0}% of {firstPage.DeclaredWidth}×{firstPage.DeclaredHeight} .atlas layout).\n" +
                    "UVs auto-scale — replacing with a custom or higher-res PNG works seamlessly.";
            }
            else
            {
                CookedScaleBadge = $"{firstPage.PhysicalWidth}×{firstPage.PhysicalHeight}";
                CookedScaleTooltip = $"Atlas texture resolution ({firstPage.PhysicalWidth}×{firstPage.PhysicalHeight}, 1:1 with .atlas).";
            }
        }
        else if (firstPage?.TextureLoadError != null)
        {
            CookedScaleBadge = $"Texture Error: {firstPage.TextureLoadError}";
            CookedScaleTooltip = firstPage.TextureLoadError;
        }
        else
        {
            CookedScaleBadge = "No texture";
            CookedScaleTooltip = "No atlas texture loaded for this Spine asset.";
        }
    }

    public async Task<bool> ReplaceSelectedSpriteAsync(string imagePath)
    {
        if (SelectedAtlasRegion == null) return false;
        return await ReplaceSpriteRegionAsync(SelectedAtlasRegion, imagePath);
    }

    public async Task<bool> ReplaceSpriteRegionAsync(AtlasRegion targetRegion, string imagePath)
    {
        if (CurrentDocument?.Atlas == null) return false;
        string targetRegionName = targetRegion.Name;
        var oldAtlas = CurrentDocument.Atlas;
        int revision = UndoStack.Revision;

        IsBusy = true;
        StatusText = $"Swapping sprite '{targetRegionName}' and repacking atlas...";
        try
        {
            var compare = PrepareCompare(CurrentDocument);
            var (newAtlas, changes) = await Task.Run(() =>
            {
                var sprites = AtlasUnpacker.UnpackAllToMemory(oldAtlas, restoreOriginalSize: true);
                var replacement = AtlasUnpacker.LoadSpriteFromImageFile(
                    imagePath, targetRegionName, oldAtlas.Pages.FirstOrDefault()?.Pma ?? false);

                bool replaced = false;
                for (int i = 0; i < sprites.Count; i++)
                {
                    if (string.Equals(sprites[i].Name, targetRegionName, StringComparison.Ordinal))
                    {
                        sprites[i] = replacement;
                        replaced = true;
                        break;
                    }
                }
                if (!replaced) sprites.Add(replacement);

                var packed = MaxRectsAtlasPacker.Pack(sprites, BuildDefaultPackOptions(oldAtlas));
                return (packed, compare(oldAtlas, packed, new[] { targetRegionName }));
            });

            if (!CanApplyImport(UndoStack.Revision == revision)) return false;
            ApplyRepackedAtlas(newAtlas, $"Replace Sprite '{targetRegionName}'", changes.Grown);
            StatusText = $"Replaced '{targetRegionName}' & repacked atlas ({newAtlas.Pages[0].DeclaredWidth}×{newAtlas.Pages[0].DeclaredHeight}, {newAtlas.Regions.Count} regions).";
            HintAtResizedArt(oldAtlas, changes.Grown);
            HintAtHiddenArt(changes.Added);
            return true;
        }
        catch (Exception ex)
        {
            StatusText = $"Sprite replace failed: {ex.Message}";
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task<bool> RepackAtlasFromDirectoryAsync(string spritesDirectory)
    {
        if (CurrentDocument == null) return false;
        int revision = UndoStack.Revision;
        IsBusy = true;
        StatusText = $"Repacking sprites from {spritesDirectory} via MaxRects...";
        try
        {
            var oldAtlas = CurrentDocument.Atlas;
            var opts = BuildDefaultPackOptions(oldAtlas);
            var compare = PrepareCompare(CurrentDocument);
            var (newAtlas, changes) = await Task.Run(() =>
            {
                var packed = MaxRectsAtlasPacker.PackFromDirectory(spritesDirectory, opts);
                return (packed, compare(oldAtlas, packed, packed.Regions.Select(r => r.Name)));
            });
            if (!CanApplyImport(UndoStack.Revision == revision)) return false;
            ApplyRepackedAtlas(newAtlas, "Repack Atlas From Folder", changes.Grown);
            StatusText = $"Repacked {newAtlas.Regions.Count} regions into {newAtlas.Pages.Count} page(s) ({newAtlas.Pages[0].DeclaredWidth}×{newAtlas.Pages[0].DeclaredHeight}).";
            HintAtResizedArt(oldAtlas, changes.Grown);
            HintAtHiddenArt(changes.Added);
            return true;
        }
        catch (Exception ex)
        {
            StatusText = $"Atlas repack failed: {ex.Message}";
            return false;
        }
        finally
        {
            IsBusy = false;
        }
    }

    /// <summary>
    /// Reads what it needs from the rig now. The function it returns works on atlases only, so it can run in the background: it finds sprites that
    /// got room around the old picture, and the art that was added to sprites with a mesh.
    /// </summary>
    private static Func<AtlasDocument?, AtlasDocument, IEnumerable<string>, (List<CanvasGrowth> Grown, List<SpriteArt> Added)> PrepareCompare(RigDocument doc)
    {
        var cannotGrow = GrowCanvasCommand.CannotGrow(doc);
        var withMesh = doc.Skins.SelectMany(s => s.Attachments.Values).SelectMany(byName => byName.Values).OfType<MeshAttachment>().Select(m => m.Path).ToHashSet();
        return (before, now, sprites) =>
        {
            var both = sprites.Where(s => before?.FindRegion(s) != null).ToList();
            var grown = both.Where(s => !cannotGrow.Contains(s)).Select(s => CanvasGrowth.Find(before, now, s)).OfType<CanvasGrowth>().ToList();
            return (grown, both.Where(withMesh.Contains).Select(s => SpriteArt.Compare(before, now, s, grown.Find(g => g.Sprite == s))).OfType<SpriteArt>().ToList());
        };
    }

    /// <summary>Layers grow when room was added around the old picture. Any other sprite with new proportions gets stretched to fit the layer.</summary>
    private void HintAtResizedArt(AtlasDocument? before, List<CanvasGrowth> grown)
    {
        if (grown.Count > 0)
        {
            string note = $"'{grown[0].Sprite}' grew from {grown[0].OldWidth}×{grown[0].OldHeight} to {grown[0].NewWidth}×{grown[0].NewHeight}{(grown.Count > 1 ? $" ({grown.Count - 1} more too)" : "")}. The old picture stays in place.";
            StatusText += " " + note;
            ShowToast("LAYER RESIZED", note, ToastKind.Success, 4000);
        }
        var stretched = CurrentDocument!.Atlas!.Regions.Select(now => (Now: now, Was: before?.FindRegion(now.Name))).Where(p =>
        {
            if (p.Was == null || grown.Any(g => g.Sprite == p.Now.Name)) return false;
            float w = p.Now.OriginalWidth, h = p.Now.OriginalHeight, fitW = h * p.Was.OriginalWidth / p.Was.OriginalHeight, fitH = w * p.Was.OriginalHeight / p.Was.OriginalWidth;
            return Math.Abs(w / fitW - 1f) > 0.02f && Math.Abs(w - fitW) > 1f && Math.Abs(h - fitH) > 1f; // resizing rounds to whole pixels
        }).ToList();
        if (stretched.Count == 0) return;
        var (now, was) = stretched[0];
        string hint = $"'{now.Name}' was {was!.OriginalWidth}×{was.OriginalHeight} and is now {now.OriginalWidth}×{now.OriginalHeight}, so it looks stretched{(stretched.Count > 1 ? $" ({stretched.Count - 1} more too)" : "")}. Use the same proportions, or Ctrl+Z to undo.";
        StatusText += " " + hint;
        ShowToast("PROPORTIONS CHANGED", hint, ToastKind.Warning, 6000);
    }

    /// <summary>A swapped sprite keeps its old mesh, so art added outside of it doesn't show. Says so, or the swap looks broken.</summary>
    private void HintAtHiddenArt(List<SpriteArt> added)
    {
        var doc = CurrentDocument!;
        var cut = added.Where(a => IsCutOff(doc, a)).ToList();
        if (cut.Count == 0) return;
        string hint = $"Art in '{cut[0].Sprite}'{(cut.Count > 1 ? $" and {cut.Count - 1} more" : "")} is outside the mesh and doesn't show.";
        StatusText += $" {hint} Click Show All Art, or use Auto-Trace or Edit Vertices in the Mesh tab.";
        ArtHidden?.Invoke($"{hint} Show All Art grows the mesh around it.", () => ShowAllArt(doc, cut));
    }

    private static bool IsCutOff(RigDocument doc, SpriteArt art) => MeshEditor.HiddenArt(doc, art).Count > art.VisibleCells * 0.005f; // a few faint edge pixels are no loss

    private void ShowAllArt(RigDocument doc, List<SpriteArt> added)
    {
        // The rig may have been switched, or the swap undone, since the hint came up
        if (CurrentRigState == null || CurrentDocument != doc || added.Any(a => doc.Atlas?.FindRegion(a.Sprite) != a.Region)) { StatusText = "The swapped sprite is no longer there, so nothing was changed."; return; }
        var grown = added.SelectMany(a => MeshEditor.GrowAround(CurrentRigState, a)).ToList();
        if (grown.Count > 0) UndoStack.Execute(new CompositeCommand("Show All Art", grown.Select(g => new EditMeshCommand("Show All Art", g.Mesh, doc.Atlas, g.Before, g.After))));
        EvaluatePoseAtCurrentTime();
        SyncMeshAndWeightsInspector();
        ViewportRedrawRequested?.Invoke();
        StatusText = added.Any(a => IsCutOff(doc, a)) ? "Some art is still cut off. Use Auto-Trace or Edit Vertices in the Mesh tab to include it."
            : grown.Count > 0 ? $"Grew {grown.Count} mesh{(grown.Count == 1 ? "" : "es")}, all new art shows now. Ctrl+Z to undo." : "All new art shows already.";
    }

    private AtlasPackOptions BuildDefaultPackOptions(AtlasDocument? oldAtlas) =>
        AtlasPackOptions.ForRepack(oldAtlas, CurrentDocument?.UeMetadata?.DisplayName ?? "atlas");

    /// <summary>
    /// Imports prepare their data in the background while the window stays usable.
    /// Stops one whose rig was switched or edited meanwhile, instead of applying it to the wrong thing.
    /// </summary>
    private bool CanApplyImport(bool unchanged)
    {
        if (unchanged) return true;
        StatusText = "Import stopped: the rig was switched or edited while it was running. Please import again.";
        ShowToast("IMPORT STOPPED", "The rig changed during the import. Please import again.", ToastKind.Warning, 3600);
        return false;
    }

    private void ApplyRepackedAtlas(AtlasDocument newAtlas, string description, List<CanvasGrowth> grown)
    {
        if (CurrentDocument == null) return;
        var replace = new ReplaceAtlasCommand(CurrentDocument, newAtlas, description);
        UndoStack.Execute(grown.Count == 0 ? replace : new CompositeCommand(description, new IEditorCommand[] { new GrowCanvasCommand(CurrentDocument, grown), replace }));
        SyncMeshAndWeightsInspector(); // shows the size of an image layer

        // Refresh Atlas UI bindings and force renderer GPU texture reload
        AtlasPages.Clear();
        foreach (var p in newAtlas.Pages)
            AtlasPages.Add(new AtlasPageRowViewModel(p));
        SelectedAtlasPage = AtlasPages.FirstOrDefault();
        RefreshFilteredAtlasRegions();
        RefreshSlotThumbnails();

        var p0 = newAtlas.Pages.FirstOrDefault();
        if (p0 != null)
        {
            CookedScaleBadge = $"{p0.PhysicalWidth}×{p0.PhysicalHeight} (Repacked)";
            CookedScaleTooltip = $"Custom repacked atlas texture ({p0.PhysicalWidth}×{p0.PhysicalHeight}), ready to export.";
        }

        RigStateChanged?.Invoke(CurrentRigState, false);
        ViewportRedrawRequested?.Invoke();
    }

    public void Dispose()
    {
        _discoverCts?.Cancel();
        _thumbCts?.Cancel();
        if (_activeSource is { } source)
            _ = Task.Run(source.Dispose); // closing the app must not wait for a folder that is still loading
        _thumbnailService.Dispose();
        _layerThumbnailService.Dispose();
    }
}
