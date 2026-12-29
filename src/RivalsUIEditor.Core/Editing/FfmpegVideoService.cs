using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using RivalsUIEditor.Core.Atlas;
using RivalsUIEditor.Core.Models;

namespace RivalsUIEditor.Core.Editing;

public sealed class VideoImportResult
{
    public bool Success { get; init; }
    public bool NeedsFfmpeg { get; init; }
    public string? ErrorMessage { get; init; }
    public List<SpriteSheetFrame> Frames { get; init; } = new();
}

/// <summary>
/// Auto-detects FFmpeg (PATH, WinGet Links/Packages, common folders), supports 1-click installation
/// via <c>winget install -e --id Gyan.FFmpeg</c>, and extracts video frames for sprite-sheet authoring.
/// </summary>
public static class FfmpegVideoService
{
    public static readonly string[] ImageExtensions = [".png", ".jpg", ".jpeg", ".webp", ".bmp"];
    public static readonly string[] VideoExtensions = [".mp4", ".webm", ".mov", ".mkv", ".avi"];

    public static string? FindFfmpegPath(string? configuredPath = null)
    {
        if (!string.IsNullOrWhiteSpace(configuredPath) && File.Exists(configuredPath))
            return configuredPath;

        // 1. Check PATH
        if (FindOnPath(OperatingSystem.IsWindows() ? "ffmpeg.exe" : "ffmpeg") is { } onPath) return onPath;

        // 2. Check WinGet Links & Packages (works immediately after winget install without restarting!)
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
        {
            string wingetLink = Path.Combine(localAppData, "Microsoft", "WinGet", "Links", "ffmpeg.exe");
            if (File.Exists(wingetLink)) return wingetLink;

            string wingetPkgs = Path.Combine(localAppData, "Microsoft", "WinGet", "Packages");
            if (Directory.Exists(wingetPkgs))
            {
                try
                {
                    foreach (string dir in Directory.EnumerateDirectories(wingetPkgs, "*FFmpeg*"))
                    {
                        string? found = Directory.EnumerateFiles(dir, "ffmpeg.exe", SearchOption.AllDirectories).FirstOrDefault();
                        if (!string.IsNullOrEmpty(found)) return found;
                    }
                }
                catch { }
            }
        }

        // 3. Common manual install locations
        string[] fallbacks =
        [
            @"C:\ffmpeg\bin\ffmpeg.exe",
            @"C:\Program Files\ffmpeg\bin\ffmpeg.exe",
            @"C:\Program Files (x86)\ffmpeg\bin\ffmpeg.exe"
        ];
        foreach (string fb in fallbacks)
            if (File.Exists(fb)) return fb;

        return null;
    }

    /// <summary>Also reads the saved user and system PATH, because this process keeps the PATH it started with.</summary>
    private static string? FindOnPath(string exe)
    {
        foreach (var target in new[] { EnvironmentVariableTarget.Process, EnvironmentVariableTarget.User, EnvironmentVariableTarget.Machine })
        {
            string pathEnv = Environment.GetEnvironmentVariable("PATH", target) ?? string.Empty;
            foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string candidate = Path.Combine(dir.Trim(), exe);
                if (File.Exists(candidate)) return candidate;
            }
        }
        return null;
    }

    /// <summary>WinGet only exists on Windows; elsewhere the user installs FFmpeg with the package manager.</summary>
    public static bool CanInstall => OperatingSystem.IsWindows();

    private static string? FindWingetPath()
    {
        if (FindOnPath("winget.exe") is { } onPath) return onPath;
        string alias = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Microsoft", "WindowsApps", "winget.exe");
        return File.Exists(alias) ? alias : null;
    }

    /// <summary>True for files that need FFmpeg; GIFs and images are decoded natively.</summary>
    public static bool IsVideoFile(string filePath)
    {
        return !Path.GetExtension(filePath).Equals(".gif", StringComparison.OrdinalIgnoreCase)
            && !AtlasTextureLoader.IsSupportedImageExtension(filePath);
    }

    public static async Task<(bool Success, string? FfmpegPath, string Message)> InstallViaWingetAsync(
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (FindWingetPath() is not { } winget)
            return (false, null, "WinGet is not available on this system. Please install FFmpeg manually and add it to PATH.");
        return await RunWingetInstallAsync(winget, progress, ct);
    }

    internal static async Task<(bool Success, string? FfmpegPath, string Message)> RunWingetInstallAsync(
        string winget, IProgress<string>? progress, CancellationToken ct = default)
    {
        progress?.Report("Installing FFmpeg via WinGet (Gyan.FFmpeg)...");
        var psi = new ProcessStartInfo
        {
            FileName = winget,
            Arguments = "install -e --id Gyan.FFmpeg --accept-source-agreements --accept-package-agreements",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };

        Process? started;
        try { started = Process.Start(psi); }
        catch (Win32Exception) { started = null; } // the WinGet alias can exist while the app behind it is missing or broken
        using var proc = started;
        if (proc == null)
            return (false, null, "WinGet could not be started on this system. Please install FFmpeg manually and add it to PATH.");

        string lastLine = string.Empty;
        var outTask = Task.Run(async () =>
        {
            while (await proc.StandardOutput.ReadLineAsync(ct) is { } line)
            {
                string trimmed = line.Trim();
                if (!string.IsNullOrEmpty(trimmed))
                {
                    lastLine = trimmed;
                    progress?.Report(trimmed);
                }
            }
        }, ct);

        var errTask = proc.StandardError.ReadToEndAsync(ct);
        await proc.WaitForExitAsync(ct);
        await outTask;
        string errText = await errTask;

        string? found = FindFfmpegPath();
        if (!string.IsNullOrEmpty(found))
            return (true, found, $"FFmpeg installed successfully ({found}).");

        if (proc.ExitCode == 0)
            return (false, null, "WinGet finished, but ffmpeg.exe was not found yet. Try restarting the app.");

        string detail = string.IsNullOrWhiteSpace(errText) ? lastLine : errText.Trim();
        return (false, null, $"FFmpeg was not installed: {detail} (0x{proc.ExitCode:X8}). Check your internet connection and try again, or install it manually.");
    }

    /// <summary>
    /// Loads animation frames from a GIF (native), static image (native), or video file (via FFmpeg).
    /// </summary>
    public static async Task<VideoImportResult> LoadMediaFramesAsync(
        string filePath,
        int targetFrames = 32,
        string? configuredFfmpegPath = null,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        if (!File.Exists(filePath))
            return new VideoImportResult { Success = false, ErrorMessage = $"File not found: {filePath}" };

        string ext = Path.GetExtension(filePath).ToLowerInvariant();

        // 1. Native GIF decode (zero external dependencies)
        if (ext == ".gif")
        {
            return await Task.Run(() =>
            {
                try
                {
                    var decoded = GifDecoder.DecodeFile(filePath);
                    var frames = decoded.Frames.Select(f => new SpriteSheetFrame
                    {
                        Width = decoded.Width,
                        Height = decoded.Height,
                        RgbaBytes = f.RgbaBytes,
                        DelayMs = Math.Max(20, (int)MathF.Round(f.DurationSec * 1000f))
                    }).ToList();
                    return new VideoImportResult { Success = frames.Count > 0, Frames = frames, ErrorMessage = frames.Count == 0 ? "GIF contained no frames." : null };
                }
                catch (Exception ex)
                {
                    return new VideoImportResult { Success = false, ErrorMessage = $"GIF decode failed: {ex.Message}" };
                }
            }, ct);
        }

        // 2. Native static image decode
        if (!IsVideoFile(filePath))
        {
            return await Task.Run(() =>
            {
                try
                {
                    if (ext is not (".tga" or ".dds"))
                        return new VideoImportResult { Success = true, Frames = [SpriteSheetCompositor.LoadImageFile(filePath)] };
                    var tex = AtlasTextureLoader.LoadFromFile(filePath); // Skia reads neither
                    var frame = new SpriteSheetFrame { Width = tex.Width, Height = tex.Height, RgbaBytes = tex.RgbaBytes };
                    return new VideoImportResult { Success = true, Frames = [frame] };
                }
                catch (Exception ex)
                {
                    return new VideoImportResult { Success = false, ErrorMessage = $"Image decode failed: {ex.Message}" };
                }
            }, ct);
        }

        // 3. Video decode via FFmpeg
        string? ffmpeg = FindFfmpegPath(configuredFfmpegPath);
        if (string.IsNullOrEmpty(ffmpeg))
        {
            return new VideoImportResult
            {
                Success = false,
                NeedsFfmpeg = true,
                ErrorMessage = "FFmpeg is required to import video files (.mp4, .webm, .mov, .mkv)."
            };
        }

        return await ExtractVideoFramesAsync(filePath, Math.Clamp(targetFrames, 4, 120), ffmpeg, progress, ct);
    }

    /// <summary>Pictures per second so that <paramref name="maxFrames"/> pictures cover the whole video, however long it is.</summary>
    public static double SampleFps(double durationSeconds, int maxFrames) =>
        durationSeconds > 0.05 ? Math.Min(maxFrames / durationSeconds, 30.0) : 15.0;

    // Every sampled frame stays in memory as RGBA while the texture is open.
    private const long MaxFramePixelsTotal = 512L * 1024 * 1024 / 4;

    /// <summary>Samples at <paramref name="fps"/> and shrinks frames that together would need more than 512 MB; smaller ones keep their size.</summary>
    internal static string VideoFilter(double fps, int maxFrames)
    {
        long maxPixels = MaxFramePixelsTotal / maxFrames;
        return string.Create(CultureInfo.InvariantCulture, $"fps={fps:0.######},scale='trunc(iw*min(1,sqrt({maxPixels}/(iw*ih))))':-1");
    }

    private const int MaxClipFrames = 300; // ten seconds at 30 fps; longer videos get fewer frames per second

    /// <summary>
    /// Turns a video into an animated WebP, which <see cref="GifDecoder"/> reads like a GIF but with all colors and soft edges.
    /// Projects store it instead of the video, so they open without FFmpeg.
    /// </summary>
    public static async Task<byte[]> ConvertToAnimatedWebpAsync(string videoPath, CancellationToken ct = default)
    {
        string ffmpeg = FindFfmpegPath() ?? throw new InvalidOperationException("FFmpeg is required to import video files.");
        string info = await ProbeAsync(videoPath, ffmpeg, ct);
        // FFmpeg's own WebM decoders drop the transparency; these keep it
        string[] decoder = !info.Contains("alpha_mode", StringComparison.OrdinalIgnoreCase) ? []
            : info.Contains("Video: vp8", StringComparison.Ordinal) ? ["-c:v", "libvpx"] : ["-c:v", "libvpx-vp9"];
        string output = Path.Combine(Path.GetTempPath(), $"RivalsUIEditor_Vid_{Guid.NewGuid():N}.webp");
        try
        {
            var psi = new ProcessStartInfo(ffmpeg) { UseShellExecute = false, CreateNoWindow = true, RedirectStandardError = true };
            foreach (string arg in (string[])["-v", "error", .. decoder, "-i", videoPath,
                "-vf", VideoFilter(SampleFps(ParseDurationSeconds(info), MaxClipFrames), MaxClipFrames), "-frames:v", $"{MaxClipFrames}",
                "-an", "-c:v", "libwebp_anim", "-q:v", "90", "-compression_level", "2", "-loop", "0", output])
                psi.ArgumentList.Add(arg);
            using var proc = Process.Start(psi) ?? throw new InvalidOperationException("Failed to launch FFmpeg.");
            string stderr = await proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            if (proc.ExitCode != 0 || !File.Exists(output))
                throw new InvalidDataException($"FFmpeg could not read the video: {stderr.Trim().Split('\n')[^1].Trim()}");
            return await File.ReadAllBytesAsync(output, ct);
        }
        finally
        {
            try { File.Delete(output); }
            catch { }
        }
    }

    public static async Task<VideoImportResult> ExtractVideoFramesAsync(
        string videoPath,
        int maxFrames,
        string ffmpegPath,
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        string tempDir = Path.Combine(Path.GetTempPath(), "RivalsUIEditor_Vid_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(tempDir);

        try
        {
            progress?.Report("Extracting frames with FFmpeg...");
            double duration = ParseDurationSeconds(await ProbeAsync(videoPath, ffmpegPath, ct));
            double fps = SampleFps(duration, maxFrames);

            string outPattern = Path.Combine(tempDir, "frame_%04d.png");

            var psi = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                Arguments = $"-y -i \"{videoPath}\" -vf \"{VideoFilter(fps, maxFrames)}\" -frames:v {maxFrames} \"{outPattern}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true
            };

            using var proc = Process.Start(psi);
            if (proc == null)
                return new VideoImportResult { Success = false, ErrorMessage = "Failed to launch FFmpeg." };

            string stderr = await proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);

            var pngFiles = Directory.EnumerateFiles(tempDir, "frame_*.png")
                .OrderBy(p => p, StringComparer.OrdinalIgnoreCase)
                .ToList();

            if (pngFiles.Count == 0)
            {
                return new VideoImportResult
                {
                    Success = false,
                    ErrorMessage = $"FFmpeg produced no frames (exit {proc.ExitCode}): {stderr.Split('\n').LastOrDefault()?.Trim()}"
                };
            }

            var frames = new List<SpriteSheetFrame>(pngFiles.Count);
            int delayMs = (int)Math.Max(20, Math.Round(1000.0 / fps));
            foreach (string png in pngFiles)
            {
                ct.ThrowIfCancellationRequested();
                var f = SpriteSheetCompositor.LoadImageFile(png);
                f.DelayMs = delayMs;
                frames.Add(f);
            }

            return new VideoImportResult { Success = true, Frames = frames };
        }
        catch (Exception ex)
        {
            return new VideoImportResult { Success = false, ErrorMessage = $"FFmpeg extraction failed: {ex.Message}" };
        }
        finally
        {
            try { if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true); }
            catch { }
        }
    }

    /// <summary>What FFmpeg says about the file; empty when it can't be started.</summary>
    private static async Task<string> ProbeAsync(string videoPath, string ffmpegPath, CancellationToken ct)
    {
        try
        {
            var psi = new ProcessStartInfo
            {
                FileName = ffmpegPath,
                Arguments = $"-i \"{videoPath}\"",
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true
            };
            using var proc = Process.Start(psi);
            if (proc == null) return "";
            string stderr = await proc.StandardError.ReadToEndAsync(ct);
            await proc.WaitForExitAsync(ct);
            return stderr;
        }
        catch { return ""; }
    }

    /// <summary>Reads "Duration: HH:MM:SS.ff"; 0 when it is missing.</summary>
    private static double ParseDurationSeconds(string info)
    {
        int idx = info.IndexOf("Duration:", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return 0;
        string slice = info[(idx + 9)..].Trim();
        int comma = slice.IndexOf(',');
        if (comma > 0) slice = slice[..comma].Trim();
        return TimeSpan.TryParse(slice, CultureInfo.InvariantCulture, out var ts) ? ts.TotalSeconds : 0;
    }
}
