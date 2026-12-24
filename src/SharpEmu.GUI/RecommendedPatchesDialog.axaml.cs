// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using Avalonia.Controls;
using Avalonia.Media;
using SharpEmu.Core.Patches;

namespace SharpEmu.GUI;

public partial class RecommendedPatchesDialog : SheetView
{
    public RecommendedPatchesDialog()
    {
        InitializeComponent();
        CancelButton.Click += (_, _) => Close();
        SkipButton.Click += (_, _) => Close(Array.Empty<GamePatch>());
    }

    public RecommendedPatchesDialog(string gameName, IReadOnlyList<GamePatch> patches) : this()
    {
        GameNameText.Text = gameName;
        var choices = new List<(CheckBox Box, GamePatch Patch)>();
        foreach (var patch in patches)
        {
            var box = new CheckBox
            {
                IsChecked = true,
                Content = new StackPanel
                {
                    Spacing = 4,
                    Children =
                    {
                        new TextBlock { Text = patch.Name, FontWeight = FontWeight.SemiBold, TextWrapping = TextWrapping.Wrap },
                        new TextBlock { Classes = { "patchNote" }, Text = patch.Note.Replace("\\n", "\n") },
                    },
                },
            };
            Avalonia.Automation.AutomationProperties.SetName(box, patch.Name);
            box.IsCheckedChanged += (_, _) => EnableButton.IsEnabled = choices.Exists(choice => choice.Box.IsChecked == true);
            choices.Add((box, patch));
            PatchList.Children.Add(box);
        }

        EnableButton.Click += (_, _) => Close(choices.Where(choice => choice.Box.IsChecked == true).Select(choice => choice.Patch).ToArray());
    }

    public override Control? InitialFocus => EnableButton;
}
