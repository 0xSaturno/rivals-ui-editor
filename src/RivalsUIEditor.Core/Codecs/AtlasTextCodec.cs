using System;
using System.Globalization;
using System.IO;
using RivalsUIEditor.Core.Models;

namespace RivalsUIEditor.Core.Codecs;

/// <summary>
/// Parses v4.0 compact (and legacy v3.8) .atlas text descriptors.
/// Enforces the Marvel Rivals cooked texture UV invariant: normalized UVs always divide
/// by the atlas header declared size, never physical PNG dimensions.
/// </summary>
public static class AtlasTextCodec
{
    public static AtlasDocument Parse(string atlasText)
    {
        var doc = new AtlasDocument { RawAtlasText = atlasText ?? string.Empty };
        if (string.IsNullOrWhiteSpace(atlasText))
            return doc;

        using var reader = new StringReader(atlasText);
        AtlasPage? currentPage = null;
        AtlasRegion? currentRegion = null;

        string? rawLine;
        while ((rawLine = reader.ReadLine()) != null)
        {
            string line = rawLine.Trim();
            if (line.Length == 0)
            {
                FinalizeRegion(currentPage, currentRegion, doc);
                currentRegion = null;
                currentPage = null;
                continue;
            }

            int colon = line.IndexOf(':');
            if (colon < 0)
            {
                if (currentPage == null)
                {
                    currentPage = new AtlasPage
                    {
                        PageIndex = doc.Pages.Count,
                        Name = line
                    };
                    doc.Pages.Add(currentPage);
                }
                else
                {
                    FinalizeRegion(currentPage, currentRegion, doc);
                    currentRegion = new AtlasRegion
                    {
                        PageIndex = currentPage.PageIndex,
                        Name = line
                    };
                }
            }
            else
            {
                string key = line[..colon].Trim();
                string valStr = line[(colon + 1)..].Trim();
                string[] parts = valStr.Split(',', StringSplitOptions.TrimEntries);

                if (currentRegion == null && currentPage != null)
                {
                    ApplyPageField(currentPage, key, parts);
                }
                else if (currentRegion != null)
                {
                    ApplyRegionField(currentRegion, key, parts);
                }
            }
        }

        FinalizeRegion(currentPage, currentRegion, doc);
        return doc;
    }

    private static void ApplyPageField(AtlasPage page, string key, string[] parts)
    {
        switch (key)
        {
            case "size" when parts.Length >= 2:
                page.DeclaredWidth = ParseInt(parts[0]);
                page.DeclaredHeight = ParseInt(parts[1]);
                break;
            case "format" when parts.Length >= 1:
                page.Format = parts[0];
                break;
            case "filter" when parts.Length >= 2:
                page.MinFilter = parts[0];
                page.MagFilter = parts[1];
                break;
            case "repeat" when parts.Length >= 1:
                page.Repeat = parts[0];
                break;
            case "pma" when parts.Length >= 1:
                page.Pma = parts[0].Equals("true", StringComparison.OrdinalIgnoreCase);
                break;
            case "scale" when parts.Length >= 1:
                page.Scale = ParseFloat(parts[0], 1f);
                break;
        }
    }

    private static void ApplyRegionField(AtlasRegion region, string key, string[] parts)
    {
        switch (key)
        {
            case "bounds" when parts.Length >= 4:
                region.X = ParseInt(parts[0]);
                region.Y = ParseInt(parts[1]);
                region.Width = ParseInt(parts[2]);
                region.Height = ParseInt(parts[3]);
                break;
            case "offsets" when parts.Length >= 4:
                region.OffsetX = ParseInt(parts[0]);
                region.OffsetY = ParseInt(parts[1]);
                region.OriginalWidth = ParseInt(parts[2]);
                region.OriginalHeight = ParseInt(parts[3]);
                break;
            case "xy" when parts.Length >= 2: // legacy v3.8
                region.X = ParseInt(parts[0]);
                region.Y = ParseInt(parts[1]);
                break;
            case "size" when parts.Length >= 2: // legacy v3.8
                region.Width = ParseInt(parts[0]);
                region.Height = ParseInt(parts[1]);
                break;
            case "orig" when parts.Length >= 2: // legacy v3.8
                region.OriginalWidth = ParseInt(parts[0]);
                region.OriginalHeight = ParseInt(parts[1]);
                break;
            case "offset" when parts.Length >= 2: // legacy v3.8
                region.OffsetX = ParseInt(parts[0]);
                region.OffsetY = ParseInt(parts[1]);
                break;
            case "rotate" when parts.Length >= 1:
                if (parts[0].Equals("true", StringComparison.OrdinalIgnoreCase))
                    region.Degrees = 90;
                else if (parts[0].Equals("false", StringComparison.OrdinalIgnoreCase))
                    region.Degrees = 0;
                else
                    region.Degrees = ParseInt(parts[0]);
                break;
            case "index" when parts.Length >= 1:
                region.Index = ParseInt(parts[0], -1);
                break;
            case "split" when parts.Length >= 4:
                region.Splits = new[] { ParseInt(parts[0]), ParseInt(parts[1]), ParseInt(parts[2]), ParseInt(parts[3]) };
                break;
            case "pad" when parts.Length >= 4:
                region.Pads = new[] { ParseInt(parts[0]), ParseInt(parts[1]), ParseInt(parts[2]), ParseInt(parts[3]) };
                break;
        }
    }

    private static void FinalizeRegion(AtlasPage? page, AtlasRegion? region, AtlasDocument doc)
    {
        if (page == null || region == null) return;

        if (region.OriginalWidth <= 0) region.OriginalWidth = region.Width;
        if (region.OriginalHeight <= 0) region.OriginalHeight = region.Height;

        float pageW = page.DeclaredWidth > 0 ? page.DeclaredWidth : 1f;
        float pageH = page.DeclaredHeight > 0 ? page.DeclaredHeight : 1f;

        region.U = region.X / pageW;
        region.V = region.Y / pageH;
        if (region.Degrees == 90 || region.Degrees == 270)
        {
            region.U2 = (region.X + region.Height) / pageW;
            region.V2 = (region.Y + region.Width) / pageH;
        }
        else
        {
            region.U2 = (region.X + region.Width) / pageW;
            region.V2 = (region.Y + region.Height) / pageH;
        }

        page.Regions.Add(region);
        doc.Regions.Add(region);
        doc.RegionsByName[region.Name] = region;
    }

    private static int ParseInt(string s, int fallback = 0) =>
        int.TryParse(s, NumberStyles.Integer, CultureInfo.InvariantCulture, out int v) ? v : fallback;

    private static float ParseFloat(string s, float fallback = 0f) =>
        float.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out float v) ? v : fallback;
}
