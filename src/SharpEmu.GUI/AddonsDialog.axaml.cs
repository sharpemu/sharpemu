// Copyright (C) 2026 SharpEmu Emulator Project
// SPDX-License-Identifier: GPL-2.0-or-later

using Avalonia.Controls;
using Avalonia.Layout;
using SharpEmu.HLE.FileSystem;

namespace SharpEmu.GUI;

// The update and the DLC packages found for one game. They are searched when the sheet opens, off the UI thread,
// from package headers only.
public partial class AddonsDialog : SheetView
{
    public AddonsDialog()
    {
        InitializeComponent();
        CloseButton.Click += (_, _) => Close();
    }

    public AddonsDialog(GameEntry game) : this()
    {
        GameNameText.Text = game.Name;
        var text = Localization.Instance;
        UpdateHeader.Text = text.Get("Library.Addons.Update");
        UpdateText.Text = text.Get("Library.Addons.Scanning");
        ContentHeader.Text = text.Format("Library.Addons.Content", 0);

        Opened += async (_, _) =>
        {
            var found = await Task.Run(() => Search(game));
            Show(found.Patch, found.Addons);
        };
    }

    public override Control? InitialFocus => CloseButton;

    private static (AppliedPatch? Patch, IReadOnlyList<AddonPackage> Addons) Search(GameEntry game)
    {
        try
        {
            var patch = GamePatches.Find(game.Path, Environment.GetEnvironmentVariable(GamePatches.PatchDirectoryVariable));
            var packages = string.IsNullOrWhiteSpace(game.TitleId) ? [] : AddonPackages.Find(game.Path, game.TitleId);
            // One entry per label. A folder wins over a package of the same label because the runtime
            // serves the addcont folder first and only mounts the package when no folder exists.
            var folders = AddonPackages.FindFolders(game.Path, game.TitleId);
            var addons = folders.Concat(packages.Where(p => folders.All(f => !string.Equals(f.Label, p.Label, StringComparison.Ordinal)))).ToList();
            return (patch, addons);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return (null, []);
        }
    }

    private void Show(AppliedPatch? patch, IReadOnlyList<AddonPackage> addons)
    {
        var text = Localization.Instance;
        UpdateText.Text = patch is null
            ? text.Get("Library.Addons.UpdateNone")
            : $"v{patch.Version} ({patch.Path})";
        if (patch is not null)
        {
            ToolTip.SetTip(UpdateText, patch.Path);
        }

        ContentHeader.Text = text.Format("Library.Addons.Content", addons.Count);
        ContentList.Children.Clear();
        if (addons.Count == 0)
        {
            ContentList.Children.Add(new TextBlock { Classes = { "addonDetail" }, Text = text.Get("Library.Addons.ContentNone") });
            return;
        }

        foreach (var addon in addons.OrderBy(a => a.Title ?? a.Label, StringComparer.CurrentCultureIgnoreCase))
        {
            var details = new StackPanel { Spacing = 2 };
            details.Children.Add(new TextBlock { Classes = { "addonName" }, Text = string.IsNullOrWhiteSpace(addon.Title) ? addon.Label : addon.Title });
            details.Children.Add(new TextBlock { Classes = { "addonDetail" }, Text = addon.Label });
            var row = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto"), ColumnSpacing = 18 };
            row.Children.Add(details);
            var kind = new TextBlock
            {
                Classes = { "addonDetail" },
                Text = text.Get(addon.HasData ? "Library.Addons.WithData" : "Library.Addons.KeyOnly"),
                VerticalAlignment = VerticalAlignment.Center,
            };
            Grid.SetColumn(kind, 1);
            row.Children.Add(kind);
            ToolTip.SetTip(row, addon.Path);
            ContentList.Children.Add(row);
        }
    }
}
