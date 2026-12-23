using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;

namespace RivalsUIEditor.Core.Sources;

public sealed class UsmapFetchResult
{
    public bool Success { get; init; }
    public string LocalPath { get; init; } = string.Empty;
    public string FileName { get; init; } = string.Empty;
    public bool Downloaded { get; init; }
    public string? ErrorMessage { get; init; }
}

/// <summary>
/// Fetches and caches Marvel Rivals .usmap mapping files from
/// https://github.com/SpaceDepot/rivals-depot/tree/main/usmap.
/// </summary>
public static class UsmapRemoteFetcher
{
    public const string RepoContentsApiUrl = "https://api.github.com/repos/SpaceDepot/rivals-depot/contents/usmap";

    private static readonly Regex BuildVersionRegex = new(
        @"(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)-(?<cl>\d+)",
        RegexOptions.Compiled);

    private static readonly HttpClient SharedHttp = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var client = new HttpClient
        {
            Timeout = TimeSpan.FromSeconds(25)
        };
        client.DefaultRequestHeaders.UserAgent.Add(new ProductInfoHeaderValue("RivalsUIEditor", "1.0"));
        client.DefaultRequestHeaders.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));
        return client;
    }

    public static string CacheDirectory
    {
        get
        {
            string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            return Path.Combine(appData, "RivalsUIEditor", "usmap");
        }
    }

    /// <summary>
    /// Compares two .usmap filenames by parsed UE build version (Major.Minor.Patch-Changelist),
    /// preferring standard Marvel builds over PY variants when tied on the same changelist.
    /// Returns &gt; 0 when <paramref name="a"/> is newer than <paramref name="b"/>.
    /// </summary>
    public static int CompareUsmapFileNames(string? a, string? b)
    {
        string nameA = string.IsNullOrWhiteSpace(a) ? string.Empty : Path.GetFileName(a);
        string nameB = string.IsNullOrWhiteSpace(b) ? string.Empty : Path.GetFileName(b);

        var keyA = ParseSortKey(nameA);
        var keyB = ParseSortKey(nameB);

        int cmp = keyA.HasVersion.CompareTo(keyB.HasVersion);
        if (cmp != 0) return cmp;
        cmp = keyA.Major.CompareTo(keyB.Major);
        if (cmp != 0) return cmp;
        cmp = keyA.Minor.CompareTo(keyB.Minor);
        if (cmp != 0) return cmp;
        cmp = keyA.Patch.CompareTo(keyB.Patch);
        if (cmp != 0) return cmp;
        cmp = keyA.Changelist.CompareTo(keyB.Changelist);
        if (cmp != 0) return cmp;
        cmp = keyA.IsStandardBuild.CompareTo(keyB.IsStandardBuild);
        if (cmp != 0) return cmp;

        return string.Compare(nameA, nameB, StringComparison.OrdinalIgnoreCase);
    }

    private readonly record struct UsmapSortKey(
        bool HasVersion,
        int Major,
        int Minor,
        int Patch,
        long Changelist,
        bool IsStandardBuild);

    private static UsmapSortKey ParseSortKey(string fileName)
    {
        if (string.IsNullOrEmpty(fileName))
            return default;

        var m = BuildVersionRegex.Match(fileName);
        if (!m.Success)
            return default;

        int major = int.Parse(m.Groups["major"].Value, CultureInfo.InvariantCulture);
        int minor = int.Parse(m.Groups["minor"].Value, CultureInfo.InvariantCulture);
        int patch = int.Parse(m.Groups["patch"].Value, CultureInfo.InvariantCulture);
        long cl = long.Parse(m.Groups["cl"].Value, CultureInfo.InvariantCulture);

        bool isPy = fileName.StartsWith("PY_", StringComparison.OrdinalIgnoreCase)
            || fileName.Contains("+PY", StringComparison.OrdinalIgnoreCase);

        return new UsmapSortKey(true, major, minor, patch, cl, !isPy);
    }

    /// <summary>
    /// Queries GitHub for the latest .usmap in SpaceDepot/rivals-depot/usmap and downloads it
    /// to <see cref="CacheDirectory"/> if not already cached locally.
    /// </summary>
    public static async Task<UsmapFetchResult> FetchLatestUsmapAsync(
        IProgress<string>? progress = null,
        CancellationToken ct = default)
    {
        try
        {
            progress?.Report("Checking SpaceDepot/rivals-depot for latest .usmap mappings...");
            using var resp = await SharedHttp.GetAsync(RepoContentsApiUrl, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                return new UsmapFetchResult
                {
                    Success = false,
                    ErrorMessage = $"GitHub API returned HTTP {(int)resp.StatusCode} ({resp.ReasonPhrase})."
                };
            }

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            var candidates = new List<(string Name, string DownloadUrl, long Size)>();

            using (var doc = JsonDocument.Parse(json))
            {
                if (doc.RootElement.ValueKind != JsonValueKind.Array)
                {
                    return new UsmapFetchResult
                    {
                        Success = false,
                        ErrorMessage = "Unexpected GitHub API response format."
                    };
                }

                foreach (var item in doc.RootElement.EnumerateArray())
                {
                    string? type = item.TryGetProperty("type", out var t) ? t.GetString() : null;
                    string? name = item.TryGetProperty("name", out var n) ? n.GetString() : null;
                    string? url = item.TryGetProperty("download_url", out var u) ? u.GetString() : null;
                    long size = item.TryGetProperty("size", out var s) && s.TryGetInt64(out long sz) ? sz : 0;

                    if (string.Equals(type, "file", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(name) &&
                        name.EndsWith(".usmap", StringComparison.OrdinalIgnoreCase) &&
                        !string.IsNullOrWhiteSpace(url))
                    {
                        candidates.Add((name, url, size));
                    }
                }
            }

            if (candidates.Count == 0)
            {
                return new UsmapFetchResult
                {
                    Success = false,
                    ErrorMessage = "No .usmap files found in SpaceDepot/rivals-depot/usmap."
                };
            }

            var latest = candidates
                .OrderByDescending(c => c.Name, Comparer<string>.Create(CompareUsmapFileNames))
                .First();

            string cacheDir = CacheDirectory;
            Directory.CreateDirectory(cacheDir);
            string localPath = Path.Combine(cacheDir, latest.Name);

            // Reuse cached file when already downloaded with matching size
            if (File.Exists(localPath))
            {
                var fi = new FileInfo(localPath);
                if (fi.Length > 1024 && (latest.Size <= 0 || fi.Length == latest.Size))
                {
                    progress?.Report($"Using cached mappings: {latest.Name}");
                    return new UsmapFetchResult
                    {
                        Success = true,
                        LocalPath = localPath,
                        FileName = latest.Name,
                        Downloaded = false
                    };
                }
            }

            progress?.Report($"Downloading mappings: {latest.Name}...");
            using var fileResp = await SharedHttp.GetAsync(latest.DownloadUrl, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
            if (!fileResp.IsSuccessStatusCode)
            {
                return new UsmapFetchResult
                {
                    Success = false,
                    ErrorMessage = $"Failed to download {latest.Name}: HTTP {(int)fileResp.StatusCode}."
                };
            }

            string tmpPath = localPath + ".tmp";
            await using (var remoteStream = await fileResp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false))
            await using (var localStream = File.Create(tmpPath))
            {
                await remoteStream.CopyToAsync(localStream, ct).ConfigureAwait(false);
            }

            var tmpInfo = new FileInfo(tmpPath);
            if (tmpInfo.Length < 1024)
            {
                try { File.Delete(tmpPath); } catch { }
                return new UsmapFetchResult
                {
                    Success = false,
                    ErrorMessage = $"Downloaded file {latest.Name} was unexpectedly small ({tmpInfo.Length} bytes)."
                };
            }

            File.Move(tmpPath, localPath, overwrite: true);
            progress?.Report($"Downloaded mappings: {latest.Name}");
            return new UsmapFetchResult
            {
                Success = true,
                LocalPath = localPath,
                FileName = latest.Name,
                Downloaded = true
            };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new UsmapFetchResult
            {
                Success = false,
                ErrorMessage = $"Failed to fetch mappings: {ex.Message}"
            };
        }
    }
}
