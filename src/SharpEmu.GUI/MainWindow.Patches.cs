// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using System.Text.Json;
using SharpEmu.Core.Patches;

namespace SharpEmu.GUI;

public partial class MainWindow
{
    private bool _offeringPatches;

    private async Task<bool> OfferRecommendedPatchesAsync(GameEntry game)
    {
        if (_offeringPatches || _isRunning || _isClosing)
        {
            return false;
        }

        if (string.IsNullOrWhiteSpace(game.TitleId))
        {
            return true;
        }

        _offeringPatches = true;
        try
        {
            void Warn(string message) => AppendConsoleLine($"[PATCH][WARN] {message}", WarningLineBrush);
            var recommendations = new RecommendedPatches(new GamePatchRepository(), game.TitleId, game.Version, game.CompatibilityMode);
            var patches = await recommendations.FindAsync(_settings.CheckForUpdatesOnStartup, Warn);
            if (patches.Count != 0 && !_isClosing && !_isRunning && Sheets.Top is null)
            {
                if (await Sheets.ShowAsync(new RecommendedPatchesDialog(game.Name, patches)) is not GamePatch[] chosen)
                {
                    return false;
                }

                try
                {
                    recommendations.Answer(patches, chosen);
                }
                catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
                {
                    Warn(exception.Message);
                }
            }

            return !_isClosing && !_isRunning;
        }
        finally
        {
            _offeringPatches = false;
        }
    }

    private async Task OpenSelectedGamePatchesAsync()
    {
        if (GameList.SelectedItem is not GameEntry selected || string.IsNullOrWhiteSpace(selected.TitleId) ||
            await SelectGameVersionAsync(selected) is not { } game)
        {
            return;
        }

        var dialog = new GamePatchesDialog(game, _isRunning);
        dialog.Warning += message => AppendConsoleLine($"[PATCH][WARN] {message}", WarningLineBrush);
        await Sheets.ShowAsync(dialog);
    }
}
