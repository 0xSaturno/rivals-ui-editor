using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Threading.Tasks;
using CommunityToolkit.Mvvm.ComponentModel;
using RivalsUIEditor.App.Services;
using RivalsUIEditor.Core.Runtime;
using RivalsUIEditor.Core.Sources;

namespace RivalsUIEditor.App.ViewModels;

public sealed partial class UiTextureWorkspaceViewModel
{
    // Real in-game Nameplate Widget assets for Static Banner preview
    private readonly WidgetAssetLoader _widgetLoader;
    private bool _widgetSettingsLoaded;
    private bool _suppressWidgetEvents;

    public ObservableCollection<WidgetFrameOption> WidgetFrameOptions { get; } = new();

    // In-Game Nameplate Widget Preview (Static Banners)
    [ObservableProperty] private bool _showWidgetPreview;
    [ObservableProperty] private bool _showExportWidgetPreview = true;
    [ObservableProperty] private string _widgetLevel = "68";
    [ObservableProperty] private string _widgetPlayerName = "Player";
    [ObservableProperty] private bool _widgetIsSelf = true;
    [ObservableProperty] private string _widgetTitle = "RIVALS' DAY 2026";
    [ObservableProperty] private int _widgetTitleQualityIndex = 1;
    [ObservableProperty] private WidgetFrameOption? _selectedWidgetFrame;
    private string _widgetFrameId = string.Empty;

    public bool CanShowWidgetPreview => IsStaticBanner && (SelectedSlotRow?.IsPrimary ?? true);
    public bool IsWidgetPreviewActive => CanShowWidgetPreview && ShowWidgetPreview;
    public bool IsExportWidgetPreviewActive => CanShowWidgetPreview && ShowExportWidgetPreview;
    public string WidgetSelfLabel => WidgetIsSelf ? "Self" : "Other";

    partial void OnShowWidgetPreviewChanged(bool value)
    {
        OnPropertyChanged(nameof(IsWidgetPreviewActive));
        if (value && IsStaticBanner)
        {
            LoadWidgetSettingsFromApp();
            _ = EnsureWidgetAssetsLoadedAsync();
        }
        PreviewRefreshRequested?.Invoke();
    }

    partial void OnShowExportWidgetPreviewChanged(bool value)
    {
        OnPropertyChanged(nameof(IsExportWidgetPreviewActive));
        if (value && IsStaticBanner)
        {
            LoadWidgetSettingsFromApp();
            _ = EnsureWidgetAssetsLoadedAsync();
        }
        PreviewRefreshRequested?.Invoke();
    }

    partial void OnWidgetLevelChanged(string value) { SaveWidgetSettingsToApp(); PreviewRefreshRequested?.Invoke(); }
    partial void OnWidgetPlayerNameChanged(string value) { SaveWidgetSettingsToApp(); PreviewRefreshRequested?.Invoke(); }
    partial void OnWidgetTitleChanged(string value) { SaveWidgetSettingsToApp(); PreviewRefreshRequested?.Invoke(); }
    partial void OnWidgetTitleQualityIndexChanged(int value) { SaveWidgetSettingsToApp(); PreviewRefreshRequested?.Invoke(); }
    partial void OnWidgetIsSelfChanged(bool value)
    {
        OnPropertyChanged(nameof(WidgetSelfLabel));
        SaveWidgetSettingsToApp();
        PreviewRefreshRequested?.Invoke();
    }

    partial void OnSelectedWidgetFrameChanged(WidgetFrameOption? value)
    {
        if (_suppressWidgetEvents) return;
        _widgetFrameId = value?.RowId ?? string.Empty;
        SaveWidgetSettingsToApp();
        _ = SelectWidgetFrameAsync(value?.Descriptor);
    }

    private void LoadWidgetSettingsFromApp()
    {
        var s = _getSettings();
        _suppressWidgetEvents = true;
        try
        {
            WidgetLevel = string.IsNullOrWhiteSpace(s.WidgetLevel) ? "68" : s.WidgetLevel;
            WidgetPlayerName = string.IsNullOrWhiteSpace(s.WidgetPlayerName) ? "Player" : s.WidgetPlayerName;
            WidgetIsSelf = s.WidgetIsSelf;
            WidgetTitle = s.WidgetTitle ?? "RIVALS' DAY 2026";
            WidgetTitleQualityIndex = Math.Clamp(s.WidgetTitleQuality, 0, 2);
            _widgetFrameId = s.WidgetFrameId ?? string.Empty;
            _widgetSettingsLoaded = true;
        }
        finally
        {
            _suppressWidgetEvents = false;
        }
    }

    private void SaveWidgetSettingsToApp()
    {
        if (_suppressWidgetEvents || !_widgetSettingsLoaded) return;
        var s = _getSettings();
        s.WidgetLevel = WidgetLevel;
        s.WidgetPlayerName = WidgetPlayerName;
        s.WidgetIsSelf = WidgetIsSelf;
        s.WidgetTitle = WidgetTitle;
        s.WidgetTitleQuality = Math.Clamp(WidgetTitleQualityIndex, 0, 2);
        s.WidgetFrameId = _widgetFrameId;
        s.Save();
    }

    public (bool Active, NameplateWidgetState? State, NameplateWidgetCommonAssets? CommonAssets) GetWidgetPreviewData(bool forExport = false, bool force = false)
    {
        bool active = force || (forExport ? IsExportWidgetPreviewActive : IsWidgetPreviewActive);
        if (!active)
            return (false, null, null);

        var state = new NameplateWidgetState(
            WidgetLevel,
            WidgetPlayerName,
            WidgetIsSelf,
            WidgetTitle,
            (TitleQuality)Math.Clamp(WidgetTitleQualityIndex, 0, 2),
            _widgetLoader.ActiveFrame);
        return (true, state, _widgetLoader.CommonAssets);
    }

    private async Task EnsureWidgetAssetsLoadedAsync()
    {
        if (await _widgetLoader.EnsureLoadedAsync(_getPaksSource(), _widgetFrameId, ShowWidgetFrameOptions))
            PreviewRefreshRequested?.Invoke();
    }

    private void ShowWidgetFrameOptions(IReadOnlyList<WidgetFrameOption> options, WidgetFrameOption selected)
    {
        _suppressWidgetEvents = true;
        try
        {
            WidgetFrameOptions.Clear();
            foreach (var option in options)
                WidgetFrameOptions.Add(option);
            SelectedWidgetFrame = selected;
        }
        finally
        {
            _suppressWidgetEvents = false;
        }
    }

    private async Task SelectWidgetFrameAsync(NameplateFrameDescriptor? desc)
    {
        if (await _widgetLoader.SelectFrameAsync(_getPaksSource(), desc))
            PreviewRefreshRequested?.Invoke();
    }
}
