using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RivalsUIEditor.App.Services;
using RivalsUIEditor.Core.Atlas;
using RivalsUIEditor.Core.Codecs;
using RivalsUIEditor.Core.Editing;
using RivalsUIEditor.Core.Models;
using RivalsUIEditor.Core.Runtime;
using RivalsUIEditor.Core.Sources;

namespace RivalsUIEditor.App.ViewModels;

public sealed partial class UiTextureCardViewModel : ObservableObject
{
    public UiTextureCatalogEntry Entry { get; }
    public string FavoriteKey => $"{Entry.Kind}:{Entry.Id}";
    public string DisplayName => Entry.DisplayName;
    public string Subtitle
    {
        get
        {
            if (Entry.Kind == UiTextureAssetKind.ChampionIcon)
            {
                string grids = Entry.SecondaryColumns > 0 && Entry.SecondaryRows > 0
                    ? $"{Entry.Columns}×{Entry.Rows} + {Entry.SecondaryColumns}×{Entry.SecondaryRows}"
                    : $"{Entry.Columns}×{Entry.Rows}";
                return $"{grids} · {Entry.AnimLengthSeconds:0.#}s · {Entry.Id}";
            }
            return Entry.IsAnimated
                ? $"{Entry.Columns}×{Entry.Rows} · {Entry.AnimLengthSeconds:0.#}s · {Entry.Id}"
                : Entry.Id;
        }
    }
    public string KindBadge => Entry.KindBadge;
    public bool IsAnimated => Entry.IsAnimated;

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

    [ObservableProperty] private Bitmap? _thumbnail;
    [ObservableProperty] private Bitmap? _qualityIcon;
    [ObservableProperty] private bool _isFavorite;
    [ObservableProperty] private bool _isThumbnailFresh;
    public bool HasThumbnail => Thumbnail != null;
    public bool HasQualityIconBitmap => QualityIcon != null;
    public bool ThumbnailRequested { get; set; }

    public UiTextureCardViewModel(UiTextureCatalogEntry entry)
    {
        Entry = entry;
    }

    /// <summary>Shows a just-rendered thumbnail with a fade; cached ones set <see cref="Thumbnail"/> directly.</summary>
    public void ShowFreshThumbnail(Bitmap bmp)
    {
        IsThumbnailFresh = true;
        Thumbnail = bmp;
        // Cleared once the fade is over, so a recycled card doesn't replay it.
        DispatcherTimer.RunOnce(() => IsThumbnailFresh = false, TimeSpan.FromMilliseconds(300));
    }

    partial void OnThumbnailChanged(Bitmap? value) => OnPropertyChanged(nameof(HasThumbnail));
    partial void OnQualityIconChanged(Bitmap? value) => OnPropertyChanged(nameof(HasQualityIconBitmap));
}

public sealed partial class UiTextureSlotRowViewModel : ObservableObject
{
    public UiTextureSlotInfo Slot { get; }
    public string Role => Slot.Role;
    public string PackagePath => Slot.PackagePath;
    public string DimensionsText => $"{Slot.Width}×{Slot.Height}" + (Slot.IsFlipbook ? $" ({Slot.Columns}×{Slot.Rows})" : "");
    public bool IsPrimary => Slot.IsPrimary;
    public bool CanAutoGenerate => !Slot.IsPrimary;

    [ObservableProperty] private bool _isIncluded;
    [ObservableProperty] private bool _autoGenerateFromPrimary;
    [ObservableProperty] private bool _isModified;

    private readonly Action _onChanged;

    public UiTextureSlotRowViewModel(UiTextureSlotInfo slot, Action onChanged)
    {
        Slot = slot;
        _onChanged = onChanged;
        _isIncluded = slot.IsIncludedInExport;
        _autoGenerateFromPrimary = slot.AutoGenerateFromPrimary;
        _isModified = slot.IsModified;
    }

    partial void OnIsIncludedChanged(bool value)
    {
        Slot.IsIncludedInExport = value;
        _onChanged();
    }

    partial void OnAutoGenerateFromPrimaryChanged(bool value)
    {
        Slot.AutoGenerateFromPrimary = value;
        _onChanged();
    }

    public void RefreshStatus()
    {
        IsModified = Slot.IsModified;
        OnPropertyChanged(nameof(DimensionsText));
    }
}

public sealed class UiTextureTargetRow
{
    public UiTextureCatalogEntry Entry { get; }
    public bool IsOriginal { get; }
    public string DisplayName => Entry.DisplayName;
    public string Id => Entry.Id;
    public string Badge => IsOriginal
        ? "ORIGINAL"
        : (Entry.IsAnimated ? $"{Entry.Columns}×{Entry.Rows}" : Entry.KindBadge);

    public UiTextureTargetRow(UiTextureCatalogEntry entry, bool isOriginal = false)
    {
        Entry = entry;
        IsOriginal = isOriginal;
    }
}

/// <summary>
/// Dedicated ViewModel powering both the Static Banner Editor and the Sprite-Sheet (Sprays &amp; Emojis) Editor,
/// plus Explorer browsing for all non-Spine UI texture assets.
/// Split across partials: core/editing/playback (.cs), nameplate widget (.Widget.cs), and export (.Export.cs).
/// </summary>
public sealed partial class UiTextureWorkspaceViewModel : ObservableObject
{
    private readonly Func<GamePaksSource?> _getPaksSource;
    private readonly Func<EditorSettings> _getSettings;
    private readonly Action<string> _setStatus;
    private readonly Action<string, string, ToastKind, int> _showToast;
    private readonly Action _openUiTextureEditorTab;

    private readonly List<UiTextureCardViewModel> _allBanners = new();
    private readonly List<UiTextureCardViewModel> _allSprays = new();
    private readonly List<UiTextureCardViewModel> _allEmojis = new();
    private readonly List<UiTextureCardViewModel> _allChampionIcons = new();
    private readonly List<UiTextureCardViewModel> _allVectors = new();
    private Dictionary<int, string> _heroNames = new();
    private int? _selectedHeroIdFilter;
    private string _typeFilter = "All";
    private ItemQuality _qualityFilter = ItemQuality.None;

    private Bitmap? _qualityIconBlue;
    private Bitmap? _qualityIconPurple;
    private Bitmap? _qualityIconOrange;
    private Bitmap? _qualityIconRed;

    private CancellationTokenSource? _thumbCts;
    private readonly SemaphoreSlim _thumbGate = new(4, 4);
    private readonly string _thumbCacheDir;

    public ObservableCollection<UiTextureCardViewModel> FilteredItems { get; } = new();
    public ObservableCollection<UiTextureSlotRowViewModel> SlotRows { get; } = new();

    [ObservableProperty] private UiTextureAssetKind _activeBrowseKind = UiTextureAssetKind.StaticBanner;
    [ObservableProperty] private string _searchQuery = string.Empty;
    [ObservableProperty] private int _filteredCount;
    [ObservableProperty] private int _totalCount;

    // Active loaded document
    [ObservableProperty] private UiTextureDocument? _activeDocument;
    [ObservableProperty] private UiTextureSlotRowViewModel? _selectedSlotRow;
    [ObservableProperty] private string _assetTitle = "No UI Asset Loaded";
    [ObservableProperty] private string _assetSubtitle = string.Empty;
    [ObservableProperty] private string _assetBadge = "UI";
    [ObservableProperty] private bool _isStaticBanner;
    [ObservableProperty] private bool _isFlipbook;
    [ObservableProperty] private bool _isDrawing;
    [ObservableProperty] private bool _showVectorPreview = true;
    [ObservableProperty] private bool _showInGameView;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(MasksLabel))] private bool _showMask;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(MasksLabel))] private bool _showArtMask;
    public string MasksLabel => (ShowArtMask, ShowMask) switch { (true, true) => "Masks: Both", (true, _) => "Masks: Art", (_, true) => "Masks: Background", _ => "Masks: Off" };
    [ObservableProperty] private bool _hasCustomMask;
    [ObservableProperty] private bool _hasCustomArtMask;
    [ObservableProperty] private bool _isBusy;

    // Framing & Trim Controls (Cols, Rows & AnimLengthSeconds are read-only game metadata)
    [ObservableProperty] private int _fitModeIndex;
    [ObservableProperty] private double _zoom = 1.0;
    [ObservableProperty] private double _panX;
    [ObservableProperty] private double _panY;
    [ObservableProperty] private int _columns = 1;
    [ObservableProperty] private int _rows = 1;
    [ObservableProperty] private double _animLengthSeconds = 1.5;
    [ObservableProperty] private int _trimStartFrame;
    [ObservableProperty] private int _trimEndFrame;
    [ObservableProperty] private int _maxSourceFrameIndex;
    [ObservableProperty] private bool _hasMultiSourceFrames;
    [ObservableProperty] private string _sourceMediaSummary = "Original game texture";

    // Preview Display & Playback
    [ObservableProperty] private bool _showFullSheet;
    [ObservableProperty] private bool _showGridOverlay = true;
    [ObservableProperty] private bool _showOriginal;
    [ObservableProperty] private bool _isPlaying = true;
    [ObservableProperty] private int _currentPreviewFrame;
    [ObservableProperty] private double _playbackTime;
    [ObservableProperty] private string _timeReadoutText = "F01/01  ·  0.00s / 1.00s";
    [ObservableProperty] private string _gridReadoutText = "1×1";

    private bool _suppressPlaybackSeek;

    private int ActiveDisplayColumns => SelectedSlotRow?.Slot is { IsFlipbook: true } s ? Math.Max(1, s.Columns) : Math.Max(1, Columns);
    private int ActiveDisplayRows => SelectedSlotRow?.Slot is { IsFlipbook: true } s ? Math.Max(1, s.Rows) : Math.Max(1, Rows);

    public int TotalFlipbookFrames => Math.Max(1, ActiveDisplayColumns * ActiveDisplayRows);
    public double PlaybackDuration => Math.Max(0.1, AnimLengthSeconds);
    public float PlaybackFps => (float)(TotalFlipbookFrames / Math.Max(0.1, AnimLengthSeconds));

    // FFmpeg status
    [ObservableProperty] private bool _hasFfmpeg;
    [ObservableProperty] private bool _isInstallingFfmpeg;
    [ObservableProperty] private string _ffmpegStatusText = "";
    public bool CanInstallFfmpeg => FfmpegVideoService.CanInstall;

    private bool _suppressRecompose;
    private int _editRevision;         // goes up with every edit of the open texture
    private int _exportedEditRevision; // its value at the last complete export, or when the texture was opened or reset
    private int _openTicket;           // goes up with every open, so a slow load can tell that the user has moved on

    /// <summary>Texture edits have no project file, so only a mod export keeps them.</summary>
    public bool HasUnexportedEdits => ActiveDocument != null && _editRevision != _exportedEditRevision;

    /// <summary>Set by the window: asks before unexported edits are dropped, returns false to keep them.</summary>
    public Func<Task<bool>>? ConfirmDiscardEdits { get; set; }

    private async Task<bool> CanReplaceTextureAsync() =>
        !HasUnexportedEdits || ConfirmDiscardEdits == null || await ConfirmDiscardEdits();

    partial void OnActiveDocumentChanged(UiTextureDocument? value) => _exportedEditRevision = _editRevision;

    public bool HasActiveDocument => ActiveDocument != null;
    public bool ShowAnimatedFilterToggle => ActiveBrowseKind is UiTextureAssetKind.Spray or UiTextureAssetKind.Emoji;
    public bool ShowGridToggle => IsFlipbook && ShowFullSheet;
    public bool HasShowcasePreviews => IsStaticBanner || IsFlipbook;

    public event Action? PreviewRefreshRequested;
    public event Action<double>? SeekTimeRequested;
    public event Action? FfmpegInstallPromptRequested;
    private Func<Task>? _importAwaitingFfmpeg;

    public UiTextureWorkspaceViewModel(
        Func<GamePaksSource?> getPaksSource,
        Func<EditorSettings> getSettings,
        Action<string> setStatus,
        Action<string, string, ToastKind, int> showToast,
        Action openUiTextureEditorTab)
    {
        _getPaksSource = getPaksSource;
        _getSettings = getSettings;
        _setStatus = setStatus;
        _showToast = showToast;
        _openUiTextureEditorTab = openUiTextureEditorTab;
        _widgetLoader = new WidgetAssetLoader(setStatus);
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        _thumbCacheDir = Path.Combine(localAppData, "RivalsUIEditor", "thumbcache_v3");
        try { Directory.CreateDirectory(_thumbCacheDir); } catch { }
        RefreshFfmpegStatus();
    }

    public void ClearThumbnailCache()
    {
        foreach (var c in _allBanners.Concat(_allSprays).Concat(_allEmojis).Concat(_allChampionIcons).Concat(_allVectors))
        {
            c.Thumbnail = null;
            c.ThumbnailRequested = false;
        }
        try
        {
            if (Directory.Exists(_thumbCacheDir))
            {
                foreach (var file in Directory.GetFiles(_thumbCacheDir, "uitex_*.png"))
                {
                    try { File.Delete(file); } catch { }
                }
            }
        }
        catch { }
    }

    private string GetThumbCachePath(UiTextureCatalogEntry entry, string targetPkg, int cols, int rows)
    {
        string key = $"{entry.Kind}|{entry.Id}|{targetPkg}|{cols}x{rows}";
        string hex = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(key)))[..24];
        return Path.Combine(_thumbCacheDir, $"uitex_{hex}.png");
    }

    public void RefreshFfmpegStatus()
    {
        string? path = FfmpegVideoService.FindFfmpegPath();
        HasFfmpeg = !string.IsNullOrEmpty(path);
        FfmpegStatusText = HasFfmpeg
            ? "FFmpeg detected (MP4 / WebM / MOV ready)"
            : "FFmpeg is required for video files (GIF & PNG work natively)."
              + (CanInstallFfmpeg ? "" : " Install it with your package manager.");
    }

    public void ApplyQualityIcons(Bitmap? blue, Bitmap? purple, Bitmap? orange, Bitmap? red)
    {
        _qualityIconBlue = blue;
        _qualityIconPurple = purple;
        _qualityIconOrange = orange;
        _qualityIconRed = red;

        foreach (var card in _allBanners.Concat(_allSprays).Concat(_allEmojis).Concat(_allChampionIcons))
            AssignQualityIcon(card);
    }

    private void AssignQualityIcon(UiTextureCardViewModel card)
    {
        card.QualityIcon = card.Quality switch
        {
            ItemQuality.Blue => _qualityIconBlue,
            ItemQuality.Purple => _qualityIconPurple,
            ItemQuality.Orange => _qualityIconOrange,
            ItemQuality.Red => _qualityIconRed ?? _qualityIconOrange,
            _ => null
        };
    }

    public void PopulateFromMetadata(GameCatalogMetadata? meta)
    {
        _thumbCts?.Cancel();
        _thumbCts = new CancellationTokenSource();

        _allBanners.Clear();
        _allSprays.Clear();
        _allEmojis.Clear();
        _allChampionIcons.Clear();
        _allVectors.Clear();

        if (meta != null)
        {
            var favs = new HashSet<string>(_getSettings().FavoriteAssetIds ?? new List<string>(), StringComparer.OrdinalIgnoreCase);
            _heroNames = meta.Heroes != null ? new Dictionary<int, string>(meta.Heroes) : new Dictionary<int, string>();
            foreach (var e in meta.StaticBanners.OrderBy(x => x.HeroId).ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase))
            {
                var card = new UiTextureCardViewModel(e) { IsFavorite = favs.Contains($"{e.Kind}:{e.Id}") };
                AssignQualityIcon(card);
                _allBanners.Add(card);
            }
            foreach (var e in meta.Sprays.OrderByDescending(x => x.IsAnimated).ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase))
            {
                var card = new UiTextureCardViewModel(e) { IsFavorite = favs.Contains($"{e.Kind}:{e.Id}") };
                AssignQualityIcon(card);
                _allSprays.Add(card);
            }
            foreach (var e in meta.Emojis.OrderByDescending(x => x.IsAnimated).ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase))
            {
                var card = new UiTextureCardViewModel(e) { IsFavorite = favs.Contains($"{e.Kind}:{e.Id}") };
                AssignQualityIcon(card);
                _allEmojis.Add(card);
            }
            foreach (var e in (meta.ChampionIcons ?? new List<UiTextureCatalogEntry>()).OrderBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase))
            {
                var card = new UiTextureCardViewModel(e) { IsFavorite = favs.Contains($"{e.Kind}:{e.Id}") };
                AssignQualityIcon(card);
                _allChampionIcons.Add(card);
            }
            foreach (var e in meta.VectorTextures.OrderBy(x => x.HeroId == 0).ThenBy(x => x.DisplayName, StringComparer.OrdinalIgnoreCase))
                _allVectors.Add(new UiTextureCardViewModel(e) { IsFavorite = favs.Contains($"{e.Kind}:{e.Id}") });
        }

        RebuildFilteredItems();
    }

    public void SetBrowseKind(UiTextureAssetKind kind)
    {
        ActiveBrowseKind = kind;
        OnPropertyChanged(nameof(ShowAnimatedFilterToggle));
        RebuildFilteredItems();
    }

    public void SetHeroFilter(int? heroId)
    {
        if (_selectedHeroIdFilter == heroId) return;
        _selectedHeroIdFilter = heroId;
        RebuildFilteredItems();
    }

    public void SetTypeFilter(string filter)
    {
        string normalized = string.IsNullOrWhiteSpace(filter) ? "All" : filter;
        if (string.Equals(_typeFilter, normalized, StringComparison.OrdinalIgnoreCase)) return;
        _typeFilter = normalized;
        RebuildFilteredItems();
    }

    public void SetQualityFilter(ItemQuality quality)
    {
        if (_qualityFilter == quality) return;
        _qualityFilter = quality;
        RebuildFilteredItems();
    }

    public void ToggleFavorite(UiTextureCardViewModel? card)
    {
        if (card == null) return;
        card.IsFavorite = !card.IsFavorite;
        var s = _getSettings();
        s.FavoriteAssetIds ??= new List<string>();
        s.FavoriteAssetIds.RemoveAll(id => string.Equals(id, card.FavoriteKey, StringComparison.OrdinalIgnoreCase));
        if (card.IsFavorite)
            s.FavoriteAssetIds.Add(card.FavoriteKey);
        s.Save();

        if (string.Equals(_typeFilter, "Favorites", StringComparison.OrdinalIgnoreCase))
            RebuildFilteredItems();

        _setStatus(card.IsFavorite ? $"Pinned '{card.DisplayName}' to Favorites." : $"Removed '{card.DisplayName}' from Favorites.");
        _showToast("FAVORITE", card.IsFavorite ? $"Pinned '{card.DisplayName}'" : $"Removed '{card.DisplayName}'", ToastKind.Info, 1700);
    }

    private void RecordRecent(UiTextureCatalogEntry entry)
    {
        string key = $"{entry.Kind}:{entry.Id}";
        var s = _getSettings();
        s.RecentAssetIds ??= new List<string>();
        s.RecentAssetIds.RemoveAll(id => string.Equals(id, key, StringComparison.OrdinalIgnoreCase));
        s.RecentAssetIds.Insert(0, key);
        if (s.RecentAssetIds.Count > 48)
            s.RecentAssetIds.RemoveRange(48, s.RecentAssetIds.Count - 48);
        s.Save();
    }

    partial void OnSearchQueryChanged(string value) => RebuildFilteredItems();

    private void RebuildFilteredItems()
    {
        var baseList = ActiveBrowseKind switch
        {
            UiTextureAssetKind.StaticBanner => _allBanners,
            UiTextureAssetKind.Spray => _allSprays,
            UiTextureAssetKind.Emoji => _allEmojis,
            UiTextureAssetKind.ChampionIcon => _allChampionIcons,
            UiTextureAssetKind.VectorTexture => _allVectors,
            _ => _allBanners
        };

        TotalCount = baseList.Count;
        string q = SearchQuery.Trim();
        FilteredItems.Clear();

        IEnumerable<UiTextureCardViewModel> source = baseList;
        if (string.Equals(_typeFilter, "Recent", StringComparison.OrdinalIgnoreCase))
        {
            var recentOrder = _getSettings().RecentAssetIds ?? new List<string>();
            var byKey = baseList.ToDictionary(c => c.FavoriteKey, StringComparer.OrdinalIgnoreCase);
            var ordered = new List<UiTextureCardViewModel>();
            foreach (string key in recentOrder)
            {
                if (byKey.TryGetValue(key, out var c))
                    ordered.Add(c);
            }
            source = ordered;
        }

        bool applyHeroFilter = _selectedHeroIdFilter.HasValue &&
                               ActiveBrowseKind is UiTextureAssetKind.StaticBanner or UiTextureAssetKind.Spray or UiTextureAssetKind.ChampionIcon or UiTextureAssetKind.VectorTexture;

        foreach (var card in source)
        {
            if (applyHeroFilter && card.Entry.HeroId != _selectedHeroIdFilter!.Value)
                continue;

            if (string.Equals(_typeFilter, "Favorites", StringComparison.OrdinalIgnoreCase) && !card.IsFavorite)
                continue;
            if (string.Equals(_typeFilter, "Animated", StringComparison.OrdinalIgnoreCase) && ShowAnimatedFilterToggle && !card.IsAnimated)
                continue;
            if (string.Equals(_typeFilter, "Static", StringComparison.OrdinalIgnoreCase) && ShowAnimatedFilterToggle && card.IsAnimated)
                continue;

            if (_qualityFilter != ItemQuality.None)
            {
                bool qualityMatch = _qualityFilter == ItemQuality.Orange
                    ? (card.Entry.Quality == ItemQuality.Orange || card.Entry.Quality == ItemQuality.Red)
                    : card.Entry.Quality == _qualityFilter;
                if (!qualityMatch)
                    continue;
            }

            if (!string.IsNullOrEmpty(q))
            {
                bool matchesNameOrId =
                    card.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    card.Entry.Id.Contains(q, StringComparison.OrdinalIgnoreCase);
                bool matchesHero = card.Entry.HeroId > 0 &&
                                   _heroNames.TryGetValue(card.Entry.HeroId, out string? hName) &&
                                   hName.Contains(q, StringComparison.OrdinalIgnoreCase);
                if (!matchesNameOrId && !matchesHero)
                    continue;
            }

            FilteredItems.Add(card);
        }

        FilteredCount = FilteredItems.Count;
    }

    public void RequestCardThumbnail(UiTextureCardViewModel card)
    {
        if (card.ThumbnailRequested || card.HasThumbnail) return;
        var paks = _getPaksSource();
        if (paks == null) return;
        card.ThumbnailRequested = true;

        var ct = _thumbCts?.Token ?? CancellationToken.None;
        _ = Task.Run(async () =>
        {
            try
            {
                bool preferStaticThumb = card.Entry.Kind == UiTextureAssetKind.Emoji &&
                                         card.Entry.IsAnimated &&
                                         !string.IsNullOrWhiteSpace(card.Entry.ThumbnailTexturePackage);

                bool useReduceForChampion = card.Entry.Kind == UiTextureAssetKind.ChampionIcon &&
                                            !string.IsNullOrWhiteSpace(card.Entry.SecondaryTexturePackage);

                int sheetCols = useReduceForChampion && card.Entry.SecondaryColumns > 0
                    ? card.Entry.SecondaryColumns
                    : Math.Max(1, card.Entry.Columns);
                int sheetRows = useReduceForChampion && card.Entry.SecondaryRows > 0
                    ? card.Entry.SecondaryRows
                    : Math.Max(1, card.Entry.Rows);

                string cacheTargetPkg = preferStaticThumb
                    ? card.Entry.ThumbnailTexturePackage!
                    : (useReduceForChampion ? card.Entry.SecondaryTexturePackage! : card.Entry.PrimaryTexturePackage);
                string cachePath = GetThumbCachePath(card.Entry, cacheTargetPkg, sheetCols, sheetRows);

                // 1. Instant disk cache hit (no need to queue behind pak decode semaphore)
                if (File.Exists(cachePath))
                {
                    try
                    {
                        byte[] pngBytes = await File.ReadAllBytesAsync(cachePath, ct);
                        using var ms = new MemoryStream(pngBytes);
                        var cachedBmp = new Bitmap(ms);
                        await Dispatcher.UIThread.InvokeAsync(() => card.Thumbnail = cachedBmp);
                        return;
                    }
                    catch { }
                }

                await _thumbGate.WaitAsync(ct);
                try
                {
                    (bool Success, int Width, int Height, byte[]? RgbaBytes) dec = default;
                    bool decodedSingleCell = false;

                    if (preferStaticThumb)
                    {
                        dec = paks.TryDecodeTextureRgba(card.Entry.ThumbnailTexturePackage!, maxDimension: 180, ct);
                    }
                    else if (card.Entry.Kind == UiTextureAssetKind.ChampionIcon)
                    {
                        // Fast path: decode ONLY cell (0, 0) from the Reduce sheet (~1/40th of the BC7 blocks)
                        decodedSingleCell = true;
                        dec = paks.TryDecodeTextureCellRgba(
                            cacheTargetPkg, sheetCols, sheetRows, cellCol: 0, cellRow: 0, maxCellDimension: 200, ct);
                        if ((!dec.Success || dec.RgbaBytes == null) && useReduceForChampion)
                        {
                            sheetCols = Math.Max(1, card.Entry.Columns);
                            sheetRows = Math.Max(1, card.Entry.Rows);
                            dec = paks.TryDecodeTextureCellRgba(
                                card.Entry.PrimaryTexturePackage, sheetCols, sheetRows, cellCol: 0, cellRow: 0, maxCellDimension: 200, ct);
                        }
                    }

                    if (!dec.Success || dec.RgbaBytes == null)
                    {
                        decodedSingleCell = false;
                        dec = paks.TryDecodeTextureRgba(card.Entry.PrimaryTexturePackage, maxDimension: 180, ct);
                    }

                    if (!dec.Success || dec.RgbaBytes == null) return;

                    // If we decoded an animated spray/emoji sheet directly (not single-cell cropped), crop a representative frame
                    byte[] thumbBytes = dec.RgbaBytes;
                    int tw = dec.Width, th = dec.Height;
                    if (!decodedSingleCell && card.Entry.IsAnimated && !preferStaticThumb && (sheetCols > 1 || sheetRows > 1))
                    {
                        var cells = SpriteSheetCompositor.SliceSheet(dec.RgbaBytes, dec.Width, dec.Height, sheetCols, sheetRows, normalizeToSquare: card.Entry.UsesSquareFlipbookCells);
                        if (cells.Count > 0)
                        {
                            var best = PickMostVisibleFrame(cells);
                            thumbBytes = best.RgbaBytes;
                            tw = best.Width;
                            th = best.Height;
                        }
                    }

                    try { AtlasUnpacker.SavePng(thumbBytes, tw, th, cachePath); } catch { }

                    var bmp = CreateAvaloniaBitmap(thumbBytes, tw, th);
                    await Dispatcher.UIThread.InvokeAsync(() => card.ShowFreshThumbnail(bmp));
                }
                finally
                {
                    _thumbGate.Release();
                }
            }
            catch (OperationCanceledException)
            {
                card.ThumbnailRequested = false;
            }
            catch { }
        }, ct);
    }

    private static SpriteSheetFrame PickMostVisibleFrame(IReadOnlyList<SpriteSheetFrame> cells)
    {
        SpriteSheetFrame best = cells[0];
        long bestAlpha = -1;
        for (int i = 0; i < cells.Count; i++)
        {
            var bytes = cells[i].RgbaBytes;
            long sum = 0;
            for (int a = 3; a < bytes.Length; a += 16) // subsample every 4th pixel for speed
                sum += bytes[a];
            if (sum > bestAlpha)
            {
                bestAlpha = sum;
                best = cells[i];
            }
        }
        return best;
    }

    public async Task OpenAssetAsync(UiTextureCatalogEntry entry)
    {
        var paks = _getPaksSource();
        if (paks == null)
        {
            _setStatus("Mount Game Paks first to open UI texture assets.");
            return;
        }
        if (HasUnexportedEdits && ActiveDocument!.Entry.Kind == entry.Kind && ActiveDocument.Entry.Id == entry.Id)
        {
            _openTicket++;
            _openUiTextureEditorTab(); // just return to it: reloading would drop the edits
            return;
        }
        if (!await CanReplaceTextureAsync()) return;

        int ticket = ++_openTicket;
        int revision = _editRevision;
        IsBusy = true;
        _setStatus($"Loading {entry.KindBadge.ToLowerInvariant()} '{entry.DisplayName}'...");
        try
        {
            var doc = await paks.LoadUiTextureDocumentAsync(entry);
            if (ticket != _openTicket) return;
            if (_editRevision != revision && !await CanReplaceTextureAsync())
            {
                _setStatus("Opening was cancelled to keep your changes.");
                return;
            }
            if (ticket != _openTicket) return;
            _suppressRecompose = true;
            try
            {
                ActiveDocument = doc;
                AssetTitle = doc.Entry.DisplayName;
                AssetBadge = doc.Entry.KindBadge;
                IsStaticBanner = doc.Entry.Kind == UiTextureAssetKind.StaticBanner;
                IsFlipbook = doc.IsFlipbook;
                IsDrawing = doc.PrimarySlot?.OriginalDrawing != null;
                HasCustomMask = doc.PrimarySlot?.SourceMask != null;
                HasCustomArtMask = doc.PrimarySlot?.SourceArtMask != null;
                Columns = doc.Columns;
                Rows = doc.Rows;
                AnimLengthSeconds = Math.Round(doc.AnimLengthSeconds > 0 ? doc.AnimLengthSeconds : 1.5, 2);
                FitModeIndex = (int)doc.FitMode;
                Zoom = 1.0;
                PanX = 0.0;
                PanY = 0.0;
                ShowFullSheet = false;
                ShowOriginal = false;
                IsPlaying = doc.IsFlipbook;
                CurrentPreviewFrame = 0;
                _suppressPlaybackSeek = true;
                PlaybackTime = 0.0;
                _suppressPlaybackSeek = false;
                OnPropertyChanged(nameof(TotalFlipbookFrames));
                OnPropertyChanged(nameof(PlaybackDuration));
                OnPropertyChanged(nameof(PlaybackFps));
                OnPropertyChanged(nameof(ShowGridToggle));
                OnPropertyChanged(nameof(HasShowcasePreviews));
                UpdatePlaybackReadouts();

                MaxSourceFrameIndex = Math.Max(0, doc.SourceFrames.Count - 1);
                TrimStartFrame = 0;
                TrimEndFrame = MaxSourceFrameIndex;
                HasMultiSourceFrames = doc.SourceFrames.Count > 1;
                SourceMediaSummary = doc.IsFlipbook
                    ? $"Original sheet ({doc.Columns}×{doc.Rows} = {doc.Columns * doc.Rows} frames)"
                    : "Original game texture";

                SlotRows.Clear();
                foreach (var s in doc.Slots)
                    SlotRows.Add(new UiTextureSlotRowViewModel(s, () => RecomposeAndRefresh(onlySecondary: true)));
                SelectedSlotRow = SlotRows.FirstOrDefault();

                UpdateHeaderSubtitle();
            }
            finally
            {
                _suppressRecompose = false;
            }

            OnPropertyChanged(nameof(HasActiveDocument));
            OnPropertyChanged(nameof(CanShowWidgetPreview));
            OnPropertyChanged(nameof(IsWidgetPreviewActive));
            OnPropertyChanged(nameof(IsExportWidgetPreviewActive));
            RecordRecent(doc.Entry);
            RebuildExportTargetsForDocument(doc);
            _openUiTextureEditorTab();

            if (IsStaticBanner)
            {
                LoadWidgetSettingsFromApp();
                _ = EnsureWidgetAssetsLoadedAsync();
            }

            PreviewRefreshRequested?.Invoke();
            _setStatus($"Loaded {doc.Entry.KindBadge.ToLowerInvariant()} '{doc.Entry.DisplayName}'" + (IsDrawing ? "." : $" ({doc.Slots.Count} paired texture slot(s))."));
        }
        catch (Exception ex)
        {
            _setStatus($"Failed to load '{entry.DisplayName}': {ex.Message}");
            _showToast("UI TEXTURE", ex.Message, ToastKind.Warning, 3000);
        }
        finally
        {
            IsBusy = false;
        }
    }

    partial void OnFitModeIndexChanged(int value) => RecomposeAndRefresh();
    partial void OnZoomChanged(double value) => RecomposeAndRefresh();
    partial void OnPanXChanged(double value) => RecomposeAndRefresh();
    partial void OnPanYChanged(double value) => RecomposeAndRefresh();
    partial void OnTrimStartFrameChanged(int value)
    {
        if (value > TrimEndFrame) TrimEndFrame = value;
        RecomposeAndRefresh();
    }
    partial void OnTrimEndFrameChanged(int value)
    {
        if (value < TrimStartFrame) TrimStartFrame = value;
        RecomposeAndRefresh();
    }
    partial void OnSelectedSlotRowChanged(UiTextureSlotRowViewModel? value)
    {
        OnPropertyChanged(nameof(CanShowWidgetPreview));
        OnPropertyChanged(nameof(IsWidgetPreviewActive));
        OnPropertyChanged(nameof(IsExportWidgetPreviewActive));
        OnPropertyChanged(nameof(TotalFlipbookFrames));
        OnPropertyChanged(nameof(PlaybackFps));
        int total = TotalFlipbookFrames;
        if (CurrentPreviewFrame >= total)
            CurrentPreviewFrame = 0;
        UpdatePlaybackReadouts();
        UpdateHeaderSubtitle();
        PreviewRefreshRequested?.Invoke();
    }
    partial void OnShowFullSheetChanged(bool value)
    {
        OnPropertyChanged(nameof(ShowGridToggle));
        PreviewRefreshRequested?.Invoke();
    }
    partial void OnShowGridOverlayChanged(bool value) => PreviewRefreshRequested?.Invoke();
    partial void OnShowOriginalChanged(bool value) => PreviewRefreshRequested?.Invoke();
    partial void OnShowVectorPreviewChanged(bool value) => PreviewRefreshRequested?.Invoke();
    partial void OnShowInGameViewChanged(bool value) => PreviewRefreshRequested?.Invoke();
    partial void OnShowMaskChanged(bool value) => PreviewRefreshRequested?.Invoke();
    partial void OnShowArtMaskChanged(bool value) => PreviewRefreshRequested?.Invoke();
    partial void OnIsPlayingChanged(bool value) => PreviewRefreshRequested?.Invoke();

    partial void OnPlaybackTimeChanged(double value)
    {
        if (_suppressPlaybackSeek) return;
        int total = TotalFlipbookFrames;
        double dur = PlaybackDuration;
        double clamped = Math.Clamp(value, 0.0, dur);
        int frame = clamped >= dur - 1e-4
            ? total - 1
            : Math.Clamp((int)Math.Floor((clamped / dur) * total), 0, total - 1);
        double snappedTime = (frame / (double)total) * dur;
        if (Math.Abs(snappedTime - value) > 1e-5)
        {
            _suppressPlaybackSeek = true;
            PlaybackTime = snappedTime;
            _suppressPlaybackSeek = false;
        }
        CurrentPreviewFrame = frame;
        UpdatePlaybackReadouts();
        SeekTimeRequested?.Invoke(snappedTime);
    }

    public void UpdatePlaybackFromControl(double elapsedSec, int frame, int total)
    {
        _suppressPlaybackSeek = true;
        try
        {
            int clampedFrame = Math.Clamp(frame, 0, Math.Max(0, total - 1));
            PlaybackTime = total > 0 ? (clampedFrame / (double)total) * PlaybackDuration : 0.0;
            CurrentPreviewFrame = clampedFrame;
            UpdatePlaybackReadouts();
        }
        finally
        {
            _suppressPlaybackSeek = false;
        }
    }

    public void UpdatePlaybackReadouts()
    {
        int total = TotalFlipbookFrames;
        int f = Math.Clamp(CurrentPreviewFrame, 0, total - 1);
        TimeReadoutText = $"F{f + 1:D2}/{total:D2}  ·  {PlaybackTime:0.00}s / {PlaybackDuration:0.00}s";
        GridReadoutText = $"{ActiveDisplayColumns}×{ActiveDisplayRows} · {PlaybackFps:0.#} FPS";
    }

    [RelayCommand]
    public void TogglePlayPause() => IsPlaying = !IsPlaying;

    [RelayCommand]
    public void JumpToFirstFrame()
    {
        IsPlaying = false;
        PlaybackTime = 0.0;
    }

    [RelayCommand]
    public void JumpToLastFrame()
    {
        IsPlaying = false;
        int total = TotalFlipbookFrames;
        PlaybackTime = total > 1 ? ((total - 1) / (double)total) * PlaybackDuration : 0.0;
    }

    [RelayCommand]
    public void StepBackward()
    {
        IsPlaying = false;
        int total = TotalFlipbookFrames;
        int prev = (CurrentPreviewFrame - 1 + total) % total;
        PlaybackTime = (prev / (double)total) * PlaybackDuration;
    }

    [RelayCommand]
    public void StepForward()
    {
        IsPlaying = false;
        int total = TotalFlipbookFrames;
        int next = (CurrentPreviewFrame + 1) % total;
        PlaybackTime = (next / (double)total) * PlaybackDuration;
    }

    /// <summary>Stops an import whose texture was switched while its file was still being decoded.</summary>
    private bool CanApplyImport(UiTextureDocument startedOn)
    {
        if (ReferenceEquals(ActiveDocument, startedOn)) return true;
        _showToast("IMPORT STOPPED", "Another texture was opened during the import. Please import again.", ToastKind.Warning, 3600);
        return false;
    }

    /// <summary>
    /// True when the file can be read now. Otherwise FFmpeg is missing: this offers the install unless it is already running,
    /// and <paramref name="importLater"/> runs once FFmpeg is installed.
    /// </summary>
    public bool EnsureFfmpeg(string filePath, Func<Task> importLater)
    {
        _importAwaitingFfmpeg = null;
        if (!FfmpegVideoService.IsVideoFile(filePath)) return true;
        // Not looked up during the install: ffmpeg.exe can be there before it is complete
        if (!IsInstallingFfmpeg) RefreshFfmpegStatus();
        if (HasFfmpeg) return true;

        if (!CanInstallFfmpeg)
        {
            _setStatus(FfmpegStatusText);
            _showToast("FFMPEG", "Install FFmpeg with your package manager, then import the video again.", ToastKind.Warning, 7000);
            return false;
        }
        _importAwaitingFfmpeg = importLater;
        if (IsInstallingFfmpeg)
        {
            _showToast("FFMPEG", $"FFmpeg is still installing. '{Path.GetFileName(filePath)}' will be imported when it is done.", ToastKind.Info, 4000);
            return false;
        }
        _setStatus("FFmpeg is needed for video files — install via WinGet in one click.");
        FfmpegInstallPromptRequested?.Invoke();
        return false;
    }

    public void DeclineFfmpegInstall() => _importAwaitingFfmpeg = null;

    public async Task ImportMediaFileAsync(string filePath)
    {
        if (ActiveDocument == null || string.IsNullOrWhiteSpace(filePath)) return;

        var doc = ActiveDocument;
        if (!EnsureFfmpeg(filePath, () => CanApplyImport(doc) ? ImportMediaFileAsync(filePath) : Task.CompletedTask)) return;
        IsBusy = true;
        _setStatus($"Importing '{Path.GetFileName(filePath)}'...");
        try
        {
            if (!ActiveDocument.IsFlipbook)
            {
                var res = await FfmpegVideoService.LoadMediaFramesAsync(filePath, targetFrames: 1);
                if (!CanApplyImport(doc)) return;
                if (!res.Success || res.Frames.Count == 0)
                {
                    _showToast("IMPORT FAILED", res.ErrorMessage ?? "Could not decode image.", ToastKind.Warning, 3000);
                    return;
                }

                ActiveDocument.SourceStaticImage = res.Frames[0];
                SourceMediaSummary = $"{Path.GetFileName(filePath)} ({res.Frames[0].Width}×{res.Frames[0].Height})";
                ShowOriginal = false;
                RecomposeAndRefresh();
                _showToast("IMPORTED", $"Applied '{Path.GetFileName(filePath)}'", ToastKind.Success, 1800);
                return;
            }

            int targetSamples = Math.Max(ActiveDocument.Columns * ActiveDocument.Rows * 2, 24);
            var prog = new Progress<string>(msg => _setStatus(msg));
            var media = await FfmpegVideoService.LoadMediaFramesAsync(filePath, targetSamples, progress: prog);
            if (!CanApplyImport(doc)) return;
            if (!media.Success || media.Frames.Count == 0)
            {
                _showToast("IMPORT FAILED", media.ErrorMessage ?? "Could not decode media.", ToastKind.Warning, 3000);
                return;
            }

            UseSourceFrames(media.Frames, $"{Path.GetFileName(filePath)} ({media.Frames.Count} source frame(s))");
            _showToast("SHEET BAKED", $"Composed {ActiveDocument.Columns}×{ActiveDocument.Rows} sheet from {media.Frames.Count} frame(s)", ToastKind.Success, 2200);
        }
        finally
        {
            IsBusy = false;
        }
    }

    private void UseSourceFrames(List<SpriteSheetFrame> frames, string summary, bool resetFraming = false)
    {
        ActiveDocument!.SourceFrames = frames;
        _suppressRecompose = true;
        try
        {
            if (resetFraming)
            {
                Zoom = 1.0;
                PanX = 0.0;
                PanY = 0.0;
            }
            MaxSourceFrameIndex = Math.Max(0, frames.Count - 1);
            TrimStartFrame = 0;
            TrimEndFrame = MaxSourceFrameIndex;
            HasMultiSourceFrames = frames.Count > 1;
            SourceMediaSummary = summary;
            ShowOriginal = false;
        }
        finally
        {
            _suppressRecompose = false;
        }

        RecomposeAndRefresh();
    }

    /// <summary>Puts a finished sprite sheet in place of the current one. An imported image would be fitted into every cell instead.</summary>
    public async Task SwapSheetAsync(string filePath)
    {
        if (ActiveDocument is not { IsFlipbook: true } doc) return;
        _importAwaitingFfmpeg = null;
        IsBusy = true;
        string name = Path.GetFileName(filePath);
        _setStatus($"Loading sheet '{name}'...");
        try
        {
            var (sheet, frames) = await Task.Run(() =>
            {
                var image = AtlasTextureLoader.LoadFromFile(filePath);
                return (image, SpriteSheetCompositor.SliceSheet(
                    image.RgbaBytes, image.Width, image.Height, doc.Columns, doc.Rows, doc.Entry.UsesSquareFlipbookCells));
            });
            if (!CanApplyImport(doc)) return;

            UseSourceFrames(frames, $"{name} ({doc.Columns}×{doc.Rows} sheet)", resetFraming: true);
            // Sheets with this grid take the picture as it is; going through the frames would soften it
            foreach (var slot in doc.Slots.Where(s => !s.IsThumbnail && (s.IsPrimary || s.AutoGenerateFromPrimary) && s.Columns == doc.Columns && s.Rows == doc.Rows))
                slot.EditedRgbaBytes = sheet.Width == slot.Width && sheet.Height == slot.Height
                    ? sheet.RgbaBytes
                    : SpriteSheetCompositor.RenderFittedRgba(sheet.RgbaBytes, sheet.Width, sheet.Height, slot.Width, slot.Height, ImageFitMode.Stretch);
            PreviewRefreshRequested?.Invoke();

            var primary = doc.PrimarySlot!;
            bool stretched = Math.Abs((double)sheet.Width * primary.Height / ((double)sheet.Height * primary.Width) - 1) > 0.02;
            _setStatus($"Swapped the {doc.Columns}×{doc.Rows} sheet for '{name}'.");
            _showToast("SHEET SWAPPED", stretched
                ? $"{sheet.Width}×{sheet.Height} was stretched to {primary.Width}×{primary.Height}"
                : $"'{name}', read as {doc.Columns}×{doc.Rows} frames", stretched ? ToastKind.Warning : ToastKind.Success, 3000);
        }
        catch (Exception ex)
        {
            _setStatus($"Swap sheet failed: {ex.Message}");
            _showToast("SWAP FAILED", ex.Message, ToastKind.Warning, 3200);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public async Task ImportPngFolderAsync(string folderPath)
    {
        if (ActiveDocument == null || !Directory.Exists(folderPath)) return;

        var doc = ActiveDocument;
        _importAwaitingFfmpeg = null;
        IsBusy = true;
        _setStatus("Loading PNG sequence...");
        try
        {
            var files = FlipbookManager.InFrameOrder(Directory.EnumerateFiles(folderPath)
                .Where(f => FfmpegVideoService.ImageExtensions.Contains(Path.GetExtension(f), StringComparer.OrdinalIgnoreCase)))
                .ToList();

            if (files.Count == 0)
            {
                _showToast("PNG FOLDER", "No PNG/image files found in folder.", ToastKind.Warning, 2500);
                return;
            }

            var frames = await Task.Run(() => files.Select(SpriteSheetCompositor.LoadImageFile).ToList());
            if (!CanApplyImport(doc)) return;
            UseSourceFrames(frames, $"{Path.GetFileName(folderPath)}/ ({frames.Count} image files)");
            _showToast("SEQUENCE IMPORTED", $"Baked {frames.Count} images into {ActiveDocument.Columns}×{ActiveDocument.Rows} sheet", ToastKind.Success, 2200);
        }
        finally
        {
            IsBusy = false;
        }
    }

    public void ReplaceSelectedSlotImage(string filePath)
    {
        if (ActiveDocument == null || SelectedSlotRow == null) return;
        try
        {
            var img = SpriteSheetCompositor.LoadImageFile(filePath);
            var slot = SelectedSlotRow.Slot;
            _editRevision++;
            slot.AutoGenerateFromPrimary = false;
            SelectedSlotRow.AutoGenerateFromPrimary = false;
            slot.EditedRgbaBytes = SpriteSheetCompositor.RenderFittedRgba(
                img.RgbaBytes, img.Width, img.Height, slot.Width, slot.Height, (ImageFitMode)FitModeIndex, (float)Zoom, (float)PanX, (float)PanY, slot.PixelAspect);
            SelectedSlotRow.RefreshStatus();
            ShowOriginal = false;
            PreviewRefreshRequested?.Invoke();
            _ = ConvertToDrawingAsync(slot);
            _showToast("SLOT REPLACED", $"Replaced '{slot.Role}' with {Path.GetFileName(filePath)}", ToastKind.Success, 1800);
        }
        catch (Exception ex)
        {
            _showToast("REPLACE FAILED", ex.Message, ToastKind.Warning, 3000);
        }
    }

    public void ImportMask(string filePath, bool forArt)
    {
        if (ActiveDocument?.PrimarySlot is not { OriginalDrawing: not null } slot) return;
        try
        {
            var mask = SpriteSheetCompositor.LoadImageFile(filePath);
            if (!Enumerable.Range(0, mask.RgbaBytes.Length / 4).Any(i => mask.RgbaBytes[i * 4 + 3] > 128 && mask.RgbaBytes[i * 4] + mask.RgbaBytes[i * 4 + 1] + mask.RgbaBytes[i * 4 + 2] > 384))
                throw new InvalidDataException("The mask has no white area.");
            if (forArt) (slot.SourceArtMask, HasCustomArtMask, ShowArtMask) = (mask, true, true);
            else (slot.SourceMask, HasCustomMask, ShowMask) = (mask, true, true);
            ShowOriginal = false;
            RecomposeAndRefresh();
            _showToast("MASK IMPORTED", $"Applied '{Path.GetFileName(filePath)}'", ToastKind.Success, 1800);
        }
        catch (Exception ex)
        {
            _showToast("MASK FAILED", ex.Message, ToastKind.Warning, 3000);
        }
    }

    [RelayCommand]
    public void UseAutomaticMask()
    {
        if (ActiveDocument?.PrimarySlot is not { } slot) return;
        (slot.SourceMask, HasCustomMask) = (null, false);
        RecomposeAndRefresh();
    }

    [RelayCommand]
    public void UseAutomaticArtMask()
    {
        if (ActiveDocument?.PrimarySlot is not { } slot) return;
        (slot.SourceArtMask, HasCustomArtMask) = (null, false);
        RecomposeAndRefresh();
    }

    [RelayCommand]
    public void ResetToOriginal()
    {
        if (ActiveDocument == null) return;
        foreach (var s in ActiveDocument.Slots)
            (s.EditedRgbaBytes, s.SourceMask, s.MaskRgbaBytes, s.SourceArtMask) = (null, null, null, null);
        HasCustomMask = HasCustomArtMask = false;

        _suppressRecompose = true;
        try
        {
            Zoom = 1.0;
            PanX = 0.0;
            PanY = 0.0;
            var primary = ActiveDocument.PrimarySlot;
            if (ActiveDocument.IsFlipbook && primary?.OriginalRgbaBytes != null)
            {
                ActiveDocument.SourceFrames = SpriteSheetCompositor.SliceSheet(
                    primary.OriginalRgbaBytes, primary.Width, primary.Height, ActiveDocument.Columns, ActiveDocument.Rows,
                    normalizeToSquare: ActiveDocument.Entry.UsesSquareFlipbookCells);
                MaxSourceFrameIndex = Math.Max(0, ActiveDocument.SourceFrames.Count - 1);
                TrimStartFrame = 0;
                TrimEndFrame = MaxSourceFrameIndex;
                HasMultiSourceFrames = ActiveDocument.SourceFrames.Count > 1;
            }
            else if (primary?.OriginalRgbaBytes != null)
            {
                ActiveDocument.SourceStaticImage = new SpriteSheetFrame
                {
                    Width = primary.Width,
                    Height = primary.Height,
                    RgbaBytes = primary.OriginalRgbaBytes
                };
            }
            SourceMediaSummary = "Original game texture";
            _exportedEditRevision = _editRevision;
        }
        finally
        {
            _suppressRecompose = false;
        }

        foreach (var row in SlotRows) row.RefreshStatus();
        PreviewRefreshRequested?.Invoke();
        _setStatus("Reset texture slots back to original game assets.");
    }

    public void SaveCurrentTexturePng(string outputPath)
    {
        var slot = SelectedSlotRow?.Slot ?? ActiveDocument?.PrimarySlot;
        if (slot?.ActiveRgbaBytes == null) return;
        // In the shape the game shows, which an import turns back
        int width = (int)MathF.Round(slot.Width * slot.PixelAspect);
        byte[] picture = width == slot.Width ? slot.ActiveRgbaBytes
            : SpriteSheetCompositor.RenderFittedRgba(slot.ActiveRgbaBytes, slot.Width, slot.Height, width, slot.Height, ImageFitMode.Stretch);
        AtlasUnpacker.SavePng(picture, width, slot.Height, outputPath);
        _showToast("SAVED PNG", $"Saved {Path.GetFileName(outputPath)}", ToastKind.Success, 1800);
    }

    public void UnpackFramesToFolder(string folderPath)
    {
        var slot = SelectedSlotRow?.Slot ?? ActiveDocument?.PrimarySlot;
        if (ActiveDocument == null || slot?.ActiveRgbaBytes == null) return;
        var frames = SpriteSheetCompositor.SliceSheet(
            slot.ActiveRgbaBytes, slot.Width, slot.Height, Math.Max(1, slot.Columns), Math.Max(1, slot.Rows),
            normalizeToSquare: ActiveDocument.Entry.UsesSquareFlipbookCells);
        Directory.CreateDirectory(folderPath);
        for (int i = 0; i < frames.Count; i++)
        {
            string outFile = Path.Combine(folderPath, $"{ActiveDocument.Entry.Id}_frame_{i + 1:D2}.png");
            AtlasUnpacker.SavePng(frames[i].RgbaBytes, frames[i].Width, frames[i].Height, outFile);
        }
        _showToast("UNPACKED", $"Saved {frames.Count} frame PNGs", ToastKind.Success, 2000);
    }

    [RelayCommand]
    public async Task InstallFfmpegViaWingetAsync()
    {
        if (IsInstallingFfmpeg) return;
        IsInstallingFfmpeg = true;
        FfmpegStatusText = "Installing FFmpeg. This can take a few minutes; you can keep working.";
        bool installed = false;
        try
        {
            var prog = new Progress<string>(msg => _setStatus(msg));
            var (ok, _, msg) = await FfmpegVideoService.InstallViaWingetAsync(prog);
            installed = ok;
            _setStatus(msg);
            _showToast("FFMPEG", msg, ok ? ToastKind.Success : ToastKind.Warning, ok ? 3200 : 7000);
        }
        finally
        {
            IsInstallingFfmpeg = false;
            RefreshFfmpegStatus();
        }

        var importNow = _importAwaitingFfmpeg;
        _importAwaitingFfmpeg = null;
        if (installed && importNow != null) await importNow();
    }

    private void RecomposeAndRefresh(bool onlySecondary = false)
    {
        if (_suppressRecompose || ActiveDocument == null) return;
        _editRevision++;

        ActiveDocument.FitMode = (ImageFitMode)Math.Clamp(FitModeIndex, 0, 2);
        ActiveDocument.Zoom = (float)Math.Clamp(Zoom, 0.25, 4.0);
        ActiveDocument.PanX = (float)Math.Clamp(PanX, -1.0, 1.0);
        ActiveDocument.PanY = (float)Math.Clamp(PanY, -1.0, 1.0);
        ActiveDocument.TrimStartFrame = TrimStartFrame;
        ActiveDocument.TrimEndFrame = TrimEndFrame;

        foreach (var slot in ActiveDocument.Slots)
        {
            if (!slot.IsPrimary && !slot.AutoGenerateFromPrimary) continue;
            if (onlySecondary && slot.IsPrimary) continue;

            if (ActiveDocument.IsFlipbook && ActiveDocument.SourceFrames.Count > 0)
            {
                if (slot.IsThumbnail)
                {
                    var first = ActiveDocument.SourceFrames[Math.Clamp(TrimStartFrame, 0, ActiveDocument.SourceFrames.Count - 1)];
                    slot.EditedRgbaBytes = SpriteSheetCompositor.RenderFittedRgba(
                        first.RgbaBytes, first.Width, first.Height, slot.Width, slot.Height,
                        ActiveDocument.FitMode, ActiveDocument.Zoom, ActiveDocument.PanX, ActiveDocument.PanY);
                }
                else
                {
                    slot.EditedRgbaBytes = SpriteSheetCompositor.ComposeSheet(
                        ActiveDocument.SourceFrames, slot.Width, slot.Height,
                        Math.Max(1, slot.Columns), Math.Max(1, slot.Rows),
                        ActiveDocument.FitMode, ActiveDocument.Zoom, ActiveDocument.PanX, ActiveDocument.PanY,
                        TrimStartFrame, TrimEndFrame,
                        squareDisplayCells: ActiveDocument.Entry.UsesSquareFlipbookCells);
                }
            }
            else if (ActiveDocument.SourceStaticImage != null)
            {
                var src = ActiveDocument.SourceStaticImage;
                byte[] Framed(SpriteSheetFrame from, float pixelAspect) => SpriteSheetCompositor.RenderFittedRgba(
                    from.RgbaBytes, from.Width, from.Height, slot.Width, slot.Height,
                    ActiveDocument.FitMode, ActiveDocument.Zoom, ActiveDocument.PanX, ActiveDocument.PanY, pixelAspect);

                slot.MaskRgbaBytes = slot.SourceMask == null ? null : Framed(slot.SourceMask, slot.PixelAspect);
                bool gameArt = slot.OriginalDrawing != null && ReferenceEquals(src.RgbaBytes, slot.OriginalRgbaBytes); // already in the texture's own shape
                if (gameArt && ActiveDocument is { Zoom: 1f, PanX: 0f, PanY: 0f })
                    slot.EditedRgbaBytes = slot.SourceMask == null && slot.SourceArtMask == null ? null : src.RgbaBytes;
                else
                    slot.EditedRgbaBytes = Framed(src, gameArt ? 1f : slot.PixelAspect);
                if (slot.SourceArtMask != null)
                    slot.EditedRgbaBytes = VectorSilhouette.CutTo(slot.EditedRgbaBytes!, Framed(slot.SourceArtMask, slot.PixelAspect));
            }
        }

        foreach (var row in SlotRows) row.RefreshStatus();
        UpdateHeaderSubtitle();
        PreviewRefreshRequested?.Invoke();
        foreach (var slot in ActiveDocument.Slots) _ = ConvertToDrawingAsync(slot);
    }

    /// <summary>
    /// Redraws the edited picture in the game's vector format and shows that, as it is what the game will show. Does nothing for an ordinary texture.
    /// Waits for the framing sliders to rest, and stops when the picture changes meanwhile.
    /// </summary>
    private async Task ConvertToDrawingAsync(UiTextureSlotInfo slot)
    {
        if (slot.OriginalDrawing is not { } original || slot.EditedRgbaBytes is not { } picture || slot.EditedDrawing != null) return;
        byte[]? mask = slot.MaskRgbaBytes;
        bool Changed() => slot.EditedRgbaBytes != picture || slot.MaskRgbaBytes != mask;
        try
        {
            await Task.Delay(200);
            if (Changed()) return;
            _setStatus("Converting the picture to vector shapes...");
            var (drawing, drawn) = await Task.Run(() =>
            {
                byte[] data = VectorSilhouette.Encode(picture, slot.Width, original, mask);
                return (data, VectorSilhouette.Render(data, slot.Width));
            });
            if (Changed()) return;
            slot.EditedRgbaBytes = drawn;
            slot.EditedDrawing = drawing;
            slot.PictureBeforeDrawing = picture;
            PreviewRefreshRequested?.Invoke();
            _setStatus("Converted to vector shapes. Vector Preview shows what the game will draw.");
        }
        catch (Exception ex)
        {
            _setStatus($"Could not convert the picture: {ex.Message}");
            _showToast("CONVERSION FAILED", ex.Message, ToastKind.Warning, 3200);
        }
    }

    private void UpdateHeaderSubtitle()
    {
        if (ActiveDocument == null) { AssetSubtitle = ""; return; }
        var p = SelectedSlotRow?.Slot ?? ActiveDocument.PrimarySlot;
        string dims = p != null ? $"{p.Width}×{p.Height}" : "";
        int displayCols = ActiveDisplayColumns;
        int displayRows = ActiveDisplayRows;
        AssetSubtitle = ActiveDocument.IsFlipbook
            ? $"ID {ActiveDocument.Entry.Id} · {dims} · {displayCols}×{displayRows} ({displayCols * displayRows} frames)"
            : $"ID {ActiveDocument.Entry.Id} · {dims}" + (IsDrawing ? "" : $" · {ActiveDocument.Slots.Count} paired texture(s)");
    }

    private static Bitmap CreateAvaloniaBitmap(byte[] rgba, int width, int height)
    {
        var wb = new WriteableBitmap(new PixelSize(width, height), new Vector(96, 96), PixelFormat.Rgba8888, AlphaFormat.Unpremul);
        using var fb = wb.Lock();
        int rowBytes = width * 4;
        for (int y = 0; y < height; y++)
            Marshal.Copy(rgba, y * rowBytes, fb.Address + y * fb.RowBytes, rowBytes);
        return wb;
    }
}
