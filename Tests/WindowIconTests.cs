// Copyright (C) 2023-2026 Will Thomas
//
// This file is part of Crab Commander.
//
// Crab Commander is free software: you can redistribute it and/or modify
// it under the terms of the GNU Affero General Public License as
// published by the Free Software Foundation, either version 3 of the
// License, or (at your option) any later version.
//
// Crab Commander is distributed in the hope that it will be useful,
// but WITHOUT ANY WARRANTY; without even the implied warranty of
// MERCHANTABILITY or FITNESS FOR A PARTICULAR PURPOSE.  See the
// GNU Affero General Public License for more details.
//
// You should have received a copy of the GNU Affero General Public License
// along with Crab Commander.  If not, see <https://www.gnu.org/licenses/>.

using System;
using System.IO;
using Avalonia.Controls;
using Avalonia.Platform;
using CrabCommander.UI.Views;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// Regression tests verifying that <see cref="MainView"/> and the dialog windows carry the
/// <c>CrabCommanderIcon.ico</c> crab icon rather than the default Avalonia template icon.
/// </summary>
[Collection(HeadlessAvaloniaCollection.Name)]
public class WindowIconTests
{
    private readonly HeadlessAvaloniaFixture _avalonia;

    public WindowIconTests(HeadlessAvaloniaFixture avalonia) => _avalonia = avalonia;

    [Fact]
    public void Template_avalonia_logo_asset_is_removed()
    {
        var exists = _avalonia.OnUiThread(() =>
            AssetLoader.Exists(new Uri("avares://UI/Assets/avalonia-logo.ico")));

        Assert.False(exists);
    }

    [Fact]
    public void All_application_windows_use_CrabCommanderIcon()
    {
        var results = _avalonia.OnUiThread(() =>
        {
            var expectedUri = new Uri("avares://UI/Assets/Icons/CrabCommanderIcon.ico");
            Assert.True(AssetLoader.Exists(expectedUri));

            byte[] expectedBytes;
            using (var stream = AssetLoader.Open(expectedUri))
            using (var ms = new MemoryStream())
            {
                var expectedIcon = new WindowIcon(stream);
                expectedIcon.Save(ms);
                expectedBytes = ms.ToArray();
            }

            Window[] windows =
            [
                new MainView(),
                new ServerSelectorView(),
                new SettingsView(),
                new LoadingDialogView(),
                new ErrorDialogView(),
                new TextInputDialogView(),
                new TransferConfirmView(),
            ];

            var list = new (string Name, bool HasIcon, bool MatchesExpected)[windows.Length];
            for (var i = 0; i < windows.Length; i++)
            {
                var window = windows[i];
                var hasIcon = window.Icon is not null;
                var matches = false;
                if (window.Icon is not null)
                {
                    using var ms = new MemoryStream();
                    window.Icon.Save(ms);
                    matches = expectedBytes.AsSpan().SequenceEqual(ms.ToArray());
                }

                list[i] = (window.GetType().Name, hasIcon, matches);
            }

            return list;
        });

        Assert.All(results, item =>
        {
            Assert.True(item.HasIcon, $"{item.Name} should have a Window.Icon set.");
            Assert.True(item.MatchesExpected, $"{item.Name}.Icon did not match avares://UI/Assets/Icons/CrabCommanderIcon.ico.");
        });
    }
}
