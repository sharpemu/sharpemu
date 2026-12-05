// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

namespace SharpEmu.GUI;

public partial class MainWindow
{
    // Shows the update and the DLC packages of the selected game; they are searched when the sheet opens.
    private async Task OpenSelectedGameAddonsAsync()
    {
        if (GameList.SelectedItem is not GameEntry selected ||
            await SelectGameVersionAsync(selected) is not { } game)
        {
            return;
        }

        await Sheets.ShowAsync(new AddonsDialog(game));
    }
}
