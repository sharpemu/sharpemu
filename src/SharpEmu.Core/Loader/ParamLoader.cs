// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Globalization;
using System.Text.Json;
using SharpEmu.Core;
using SharpEmu.HLE;
using SharpEmu.Libs.Kernel;
using SharpEmu.Libs.VideoOut.Upscaling;
using SharpEmu.Logging;

namespace SharpEmu.Core.Loader;

public sealed record ParamLoader(
    string? TitleId,
    string? ContentId,
    string? ContentVersion,
    string? MasterVersion,
    string? TargetContentVersion,
    LocalizedParameters? LocalizedParameters,
    Disc? Disc
);

public sealed record LocalizedParameters(
    string? DefaultLanguage,
    Dictionary<string, LocalizedLanguage>? Languages
);

public sealed record LocalizedLanguage(string? TitleName);

public sealed record Disc(LocalizedParameters? LocalizedParameters);

public static class Ps5ParamJsonReader
{
    private const uint Ps5ProEnhancedFlag = 0x0040_0000;

    public static (string? Title, string? TitleId, string? Version, string? ConceptId) TryReadPs5Param(IFileSystem fs, string paramJsonPath) =>
        TryReadPs5Param(fs, paramJsonPath, out _);

    internal static (string? Title, string? TitleId, string? Version, string? ConceptId) TryReadPs5Param(
        IFileSystem fs, string paramJsonPath, out bool supportsPs5Pro) =>
        TryReadPs5Param(fs, paramJsonPath, out supportsPs5Pro, out _, readMemoryBudget: false);

    internal static (string? Title, string? TitleId, string? Version, string? ConceptId) TryReadPs5Param(
        IFileSystem fs, string paramJsonPath, out bool supportsPs5Pro, out TitleMemoryBudget? budget, bool readMemoryBudget) =>
        TryReadPs5Param(fs, paramJsonPath, out supportsPs5Pro, out _, out budget, readMemoryBudget);

    internal static (string? Title, string? TitleId, string? Version, string? ConceptId) TryReadPs5Param(
        IFileSystem fs, string paramJsonPath, out bool supportsPs5Pro, out bool homebrew, out TitleMemoryBudget? budget,
        bool readMemoryBudget)
    {
        supportsPs5Pro = false;
        homebrew = false;
        budget = null;
        if (!fs.Exists(paramJsonPath))
            return (null, null, null, null);

        if (!fs.TryReadAllBytes(paramJsonPath, out var data))
            return (null, null, null, null);

        return TryReadPs5Param(data, out supportsPs5Pro, out homebrew, out budget, readMemoryBudget);
    }

    public static (string? Title, string? TitleId, string? Version, string? ConceptId) TryReadPs5Param(byte[] data) =>
        TryReadPs5Param(data, out _);

    internal static (string? Title, string? TitleId, string? Version, string? ConceptId) TryReadPs5Param(
        byte[] data, out bool supportsPs5Pro) =>
        TryReadPs5Param(data, out supportsPs5Pro, out _, readMemoryBudget: false);

    internal static (string? Title, string? TitleId, string? Version, string? ConceptId) TryReadPs5Param(
        byte[] data, out bool supportsPs5Pro, out TitleMemoryBudget? budget, bool readMemoryBudget = true) =>
        TryReadPs5Param(data, out supportsPs5Pro, out _, out budget, readMemoryBudget);

    internal static (string? Title, string? TitleId, string? Version, string? ConceptId) TryReadPs5Param(
        byte[] data, out bool supportsPs5Pro, out bool homebrew, out TitleMemoryBudget? budget, bool readMemoryBudget)
    {
        supportsPs5Pro = false;
        homebrew = false;
        budget = null;
        if (data == null || data.Length == 0)
            return (null, null, null, null);

        try
        {
            ReadOnlyMemory<byte> json = data;
            if (json.Span.StartsWith("\uFEFF"u8))
            {
                json = json[3..];
            }

            using var doc = JsonDocument.Parse(json);
            var root = doc.RootElement;
            supportsPs5Pro = SupportsPs5Pro(root);
            homebrew = IsHomebrew(root);
            if (readMemoryBudget && root.ValueKind == JsonValueKind.Object)
                budget = TitleMemoryBudget.ForPs5(
                    ReadSize(root, "kernel", "flexibleMemorySize"),
                    ReadSize(root, "kernel", "cpuPageTableSize") ?? 0,
                    ReadSize(root, "kernel", "gpuPageTableSize") ?? 0,
                    ReadSize(root, "amm", "pagetableMemorySizeInMib") ?? 0,
                    pro: supportsPs5Pro && SuperResolutionSettings.Enabled);
            return TryReadPs5Param(root);
        }
        catch (JsonException)
        {
            return (null, null, null, null);
        }
    }

    public static bool SupportsPs5Pro(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object &&
        root.TryGetProperty("attribute3", out var attribute) &&
        attribute.ValueKind == JsonValueKind.Number &&
        attribute.TryGetUInt32(out var value) && (value & Ps5ProEnhancedFlag) != 0;

    public static bool IsHomebrew(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object &&
        (HasHomebrewContentId(root) ||
         (IsZeroVersion(root, "sdkVersion") && IsZeroVersion(root, "requiredSystemSoftwareVersion")));

    private static bool HasHomebrewContentId(JsonElement root) =>
        root.TryGetProperty("contentId", out var contentId) && contentId.ValueKind == JsonValueKind.String &&
        contentId.GetString()?.StartsWith("IV", StringComparison.Ordinal) == true;

    private static bool IsZeroVersion(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out var value))
            return false;
        if (value.ValueKind == JsonValueKind.Number)
            return value.TryGetUInt64(out var number) && number == 0;
        if (value.ValueKind != JsonValueKind.String || value.GetString()?.Trim() is not { Length: > 0 } text)
            return false;

        var digits = text.StartsWith("0x", StringComparison.OrdinalIgnoreCase) ? text[2..] : text;
        return digits.Length != 0 &&
            ulong.TryParse(digits, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var parsed) && parsed == 0;
    }

    private static ulong? ReadSize(JsonElement root, string section, string field)
    {
        if (!root.TryGetProperty(section, out var block) || block.ValueKind != JsonValueKind.Object ||
            !block.TryGetProperty(field, out var value)) return null;
        if (value.ValueKind == JsonValueKind.Number && value.TryGetUInt64(out var size)) return size;
        SharpEmuLog.For("LOADER").Warn($"Ignoring {section}.{field}: expected an unsigned size.");
        return null;
    }

    private static (string? Title, string? TitleId, string? Version, string? ConceptId) TryReadPs5Param(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object)
            return (null, null, null, null);

        var titleId = GetString(root, "titleId");

        string? ver =
            GetString(root, "contentVersion")
            ?? GetString(root, "masterVersion")
            ?? GetString(root, "targetContentVersion");

        string? title = ExtractTitleName(root);

        // conceptId is shared by every regional release of one game (param.sfo has none).
        var conceptId = GetString(root, "conceptId");

        return (title, titleId, ver, conceptId);
    }

    private static string? ExtractTitleName(JsonElement root)
    {
        if ((!root.TryGetProperty("localizedParameters", out var lp) || lp.ValueKind != JsonValueKind.Object) &&
            root.TryGetProperty("disc", out var disc) && disc.ValueKind == JsonValueKind.Object)
        {
            disc.TryGetProperty("localizedParameters", out lp);
        }

        if (lp.ValueKind != JsonValueKind.Object)
            return null;

        var defLang = GetString(lp, "defaultLanguage");

        if (!string.IsNullOrEmpty(defLang))
        {
            if (lp.TryGetProperty(defLang, out var langObj) && langObj.ValueKind == JsonValueKind.Object)
            {
                var title = GetString(langObj, "titleName");
                if (!string.IsNullOrWhiteSpace(title))
                    return title;
            }
        }

        if (lp.TryGetProperty("en-US", out var en) && en.ValueKind == JsonValueKind.Object)
        {
            var title = GetString(en, "titleName");
            if (!string.IsNullOrWhiteSpace(title))
                return title;
        }

        foreach (var property in lp.EnumerateObject())
        {
            if (property.Value.ValueKind == JsonValueKind.Object)
            {
                var title = GetString(property.Value, "titleName");
                if (!string.IsNullOrWhiteSpace(title))
                    return title;
            }
        }

        return null;
    }

    private static string? GetString(JsonElement parent, string propertyName) =>
        parent.TryGetProperty(propertyName, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
}
