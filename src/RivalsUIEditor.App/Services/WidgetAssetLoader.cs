using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RivalsUIEditor.Core.Runtime;
using RivalsUIEditor.Core.Sources;

namespace RivalsUIEditor.App.Services;

public sealed class WidgetFrameOption(NameplateFrameDescriptor? descriptor)
{
    public NameplateFrameDescriptor? Descriptor { get; } = descriptor;
    public string RowId => Descriptor?.RowId ?? string.Empty;
    public string Label => Descriptor == null ? "No Frame" : Descriptor.DisplayName;
    public string TypeBadge => Descriptor == null ? string.Empty : (Descriptor.IsDynamic ? "Dynamic" : "Static");
    public override string ToString() => Label;
}

/// <summary>
/// Loads and caches the in-game nameplate widget art and frames for a preview.
/// A newer call cancels the one still running; the cancelled call returns false.
/// </summary>
public sealed class WidgetAssetLoader(Action<string> reportError)
{
    private readonly Dictionary<string, NameplateWidgetFrameAssets> _frameCache = new(StringComparer.OrdinalIgnoreCase);
    private NameplateWidgetCommonAssets? _commonAssets;
    private List<WidgetFrameOption>? _frameOptions;
    private CancellationTokenSource? _cts;

    /// <summary>Plain fallback art until the game's own is loaded.</summary>
    public NameplateWidgetCommonAssets CommonAssets => _commonAssets ??= new NameplateWidgetCommonAssets();
    public NameplateWidgetFrameAssets? ActiveFrame { get; private set; }

    /// <param name="showFrameOptions">Called when the frame list was (re)loaded, with the option matching <paramref name="frameId"/>.</param>
    public async Task<bool> EnsureLoadedAsync(
        GamePaksSource? source, string frameId, Action<IReadOnlyList<WidgetFrameOption>, WidgetFrameOption> showFrameOptions)
    {
        var ct = Restart();
        if (_commonAssets == null || (source != null && !_commonAssets.LoadedFromGamePaks))
        {
            try
            {
                var loaded = await Task.Run(() => NameplateWidgetCommonAssets.LoadFromSource(source, ct), ct);
                if (ct.IsCancellationRequested) { loaded.Dispose(); return false; }
                _commonAssets = loaded; // the old art is not disposed, see Clear
            }
            catch (OperationCanceledException) { return false; }
            catch (Exception ex) { reportError($"Widget art failed to load: {ex.Message}"); }
        }

        if (_frameOptions == null)
        {
            var options = new List<WidgetFrameOption> { new(null) };
            if (source != null)
            {
                try
                {
                    var frames = await Task.Run(() => source.GetNameplateFrames(ct), ct);
                    if (ct.IsCancellationRequested) return false;
                    options.AddRange(frames.Select(f => new WidgetFrameOption(f)));
                    _frameOptions = options; // only a complete list is kept, so a failed one is retried next time
                }
                catch (OperationCanceledException) { return false; }
                catch (Exception ex) { reportError($"Widget frame list failed to load: {ex.Message}"); }
            }
            showFrameOptions(options, Find(options, frameId) ?? options[0]);
        }

        if (frameId.Length == 0 || string.Equals(ActiveFrame?.Descriptor.RowId, frameId, StringComparison.OrdinalIgnoreCase))
            return true;
        return Find(_frameOptions, frameId)?.Descriptor is not { } desc || await LoadFrameAsync(source, desc, ct);
    }

    public Task<bool> SelectFrameAsync(GamePaksSource? source, NameplateFrameDescriptor? desc) => LoadFrameAsync(source, desc, Restart());

    public void Cancel() => _cts?.Cancel();

    /// <summary>
    /// Lets go of everything, for example when the game folder changed. The garbage collector frees the pictures:
    /// the render thread can still be drawing them, and drawing a freed one ends the whole app.
    /// </summary>
    public void Clear()
    {
        Cancel();
        ActiveFrame = null;
        _frameCache.Clear();
        _frameOptions = null;
        _commonAssets = null;
    }

    private CancellationToken Restart()
    {
        Cancel();
        _cts = new CancellationTokenSource();
        return _cts.Token;
    }

    private static WidgetFrameOption? Find(List<WidgetFrameOption>? options, string frameId) =>
        options?.FirstOrDefault(o => string.Equals(o.RowId, frameId, StringComparison.OrdinalIgnoreCase));

    private async Task<bool> LoadFrameAsync(GamePaksSource? source, NameplateFrameDescriptor? desc, CancellationToken ct)
    {
        if (desc == null || source == null)
        {
            ActiveFrame = null;
            return true;
        }
        if (!_frameCache.TryGetValue(desc.RowId, out var frame))
        {
            try
            {
                frame = await NameplateWidgetFrameAssets.LoadAsync(source, desc, ct);
                if (ct.IsCancellationRequested) { frame.Dispose(); return false; }
                _frameCache[desc.RowId] = frame;
            }
            catch (OperationCanceledException) { return false; }
            catch (Exception ex)
            {
                reportError($"Frame load failed: {ex.Message}");
                return true;
            }
        }
        ActiveFrame = frame;
        return true;
    }
}
