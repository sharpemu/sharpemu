// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Text.Json;
using System.Xml;
using SharpEmu.Core.Patches;

namespace SharpEmu.GUI;

internal sealed class RecommendedPatches(GamePatchRepository repository, string titleId, string? version, bool compatibilityMode)
{
    private static readonly TimeSpan DownloadTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan RecheckInterval = TimeSpan.FromDays(7);

    private sealed record OfferState(HashSet<string> Answered, DateTime LastCheckUtc);

    private string StatePath => Path.Combine(repository.DirectoryPath, titleId.ToUpperInvariant() + ".offers.json");

    internal async Task<IReadOnlyList<GamePatch>> FindAsync(bool download, Action<string> warning,
        CancellationToken cancellationToken = default, HttpClient? client = null)
    {
        try
        {
            var enabled = repository.LoadEnabled(titleId);
            var state = LoadState();
            var patches = await Task.Run(() => repository.Load(titleId), cancellationToken);
            var sinceCheck = DateTime.UtcNow - state.LastCheckUtc;
            if (download && patches.Count == 0 && (sinceCheck < TimeSpan.Zero || sinceCheck >= RecheckInterval))
            {
                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
                timeout.CancelAfter(DownloadTimeout);
                await GamePatchDownloader.DownloadAsync(titleId, version, repository.DirectoryPath, timeout.Token, client, compatibilityMode);
                SaveState(state with { LastCheckUtc = DateTime.UtcNow });
                patches = await Task.Run(() => repository.Load(titleId), cancellationToken);
            }

            return patches.Where(patch => patch.Recommended && patch.Error is null && patch.MatchesVersion(version) &&
                !enabled.Contains(patch.Id) && !state.Answered.Contains(OfferKey(patch))).ToArray();
        }
        catch (Exception exception) when (exception is HttpRequestException or IOException or UnauthorizedAccessException or
            JsonException or XmlException or FormatException or ArgumentException or OperationCanceledException)
        {
            if (!cancellationToken.IsCancellationRequested)
            {
                warning(exception.Message);
            }

            return [];
        }
    }

    internal void Answer(IReadOnlyList<GamePatch> offered, IReadOnlyCollection<GamePatch> chosen)
    {
        foreach (var patch in chosen)
        {
            repository.SetEnabled(titleId, patch, enabled: true);
        }

        var state = LoadState();
        state.Answered.UnionWith(offered.Select(OfferKey));
        SaveState(state);
    }

    private static string OfferKey(GamePatch patch) => $"{patch.AppVersion}|{patch.Name}";

    private OfferState LoadState() =>
        File.Exists(StatePath) && JsonSerializer.Deserialize<OfferState>(File.ReadAllText(StatePath)) is { Answered: not null } state
            ? state
            : new OfferState([], DateTime.MinValue);

    private void SaveState(OfferState state)
    {
        Directory.CreateDirectory(repository.DirectoryPath);
        var temporary = StatePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(state, new JsonSerializerOptions { WriteIndented = true }));
            File.Move(temporary, StatePath, overwrite: true);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
