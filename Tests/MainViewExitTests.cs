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
using System.Linq;
using System.Reactive.Disposables;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using CrabCommander.Common;
using CrabCommander.Common.Settings;
using CrabCommander.UI.Commands;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Google.Protobuf.WellKnownTypes;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CrabCommander.Tests;

/// <summary>
/// Regression tests for the bottom-strip Exit button and the <c>app.exit</c> command: activating
/// either closes <see cref="MainView"/> so tabs are saved and the server handle is disposed.
/// </summary>
[Collection(HeadlessAvaloniaCollection.Name)]
public class MainViewExitTests : IDisposable
{
    private readonly HeadlessAvaloniaFixture _avalonia;
    private readonly string _root;
    private readonly string _dbPath;

    public MainViewExitTests(HeadlessAvaloniaFixture avalonia)
    {
        _avalonia = avalonia;
        _root = Path.Combine(Path.GetTempPath(), $"CrabCommander.ExitTests.{Guid.NewGuid():N}");
        System.IO.Directory.CreateDirectory(_root);
        _dbPath = Path.Combine(_root, "settings.db");
    }

    public void Dispose()
    {
        try { System.IO.Directory.Delete(_root, true); } catch (IOException) { }
    }

    private SettingsService CreateSettingsService()
    {
        var service = new SettingsService(() => new SettingsDbContext(
            new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={_dbPath}").Options));
        service.Load();
        return service;
    }

    private static FakeFileProvider CreateProvider()
    {
        var now = Timestamp.FromDateTime(new DateTime(2026, 11, 28, 12, 0, 0, DateTimeKind.Utc));
        return new FakeFileProvider([
            new FileOrDirectory { Name = "alpha", FullPath = "/alpha", LastWriteTime = now, Directory = new CrabCommander.Directory() },
        ]);
    }

    private static void WaitUntil(Func<bool> condition, int timeoutMs = 4000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (Environment.TickCount64 < deadline)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition())
            {
                return;
            }

            Thread.Sleep(10);
        }

        Dispatcher.UIThread.RunJobs();
        Assert.True(condition(), $"Condition was not met within {timeoutMs}ms.");
    }

    [Fact]
    public void Clicking_the_exit_button_closes_MainView_saves_tabs_and_disposes_server()
    {
        var settings = CreateSettingsService();
        var serverDisposed = false;

        var (closed, boundCommandMatches) = _avalonia.OnUiThread(() =>
        {
            var provider = CreateProvider();
            var vm = new MainViewModel(
                provider,
                Disposable.Create(() => serverDisposed = true),
                new DialogService(),
                settings,
                themeCatalog: null,
                serverKey: ServerScopeKey.Local);
            var view = new MainView { DataContext = vm, Width = 960, Height = 540 };
            var wasClosed = false;
            view.Closed += (_, _) => wasClosed = true;

            view.Show();
            WaitUntil(() => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading
                && vm.Left.Files.Count > 0 && vm.Right.Files.Count > 0);
            vm.Left.OpenNewTab("/alpha");
            WaitUntil(() => !vm.Left.IsLoading && vm.Left.Tabs.Count == 2);

            var exitButton = view.GetVisualDescendants().OfType<Button>().Single(b => b.Name == "ExitButton");
            var matches = ReferenceEquals(exitButton.Command, vm.ExitCommand);

            var topLeft = exitButton.TranslatePoint(new Point(0, 0), view)
                ?? throw new InvalidOperationException("ExitButton has no position in MainView.");
            var center = new Point(
                topLeft.X + exitButton.Bounds.Width / 2,
                topLeft.Y + exitButton.Bounds.Height / 2);

            view.MouseDown(center, MouseButton.Left);
            view.MouseUp(center, MouseButton.Left);
            Dispatcher.UIThread.RunJobs();

            return (wasClosed, matches);
        });

        Assert.True(boundCommandMatches);
        Assert.True(closed);
        Assert.True(serverDisposed);

        var saved = new TabSessionStore(settings.DbContextFactory).Load(ServerScopeKey.Local);
        Assert.NotNull(saved);
        Assert.Equal(2, saved!.Left.Count);
        Assert.Equal("/alpha", saved.Left[1].Path);
    }

    [Fact]
    public void Running_the_exit_command_from_the_registry_closes_MainView_and_disposes_server()
    {
        var serverDisposed = false;

        var closed = _avalonia.OnUiThread(() =>
        {
            var provider = CreateProvider();
            var vm = new MainViewModel(
                provider,
                Disposable.Create(() => serverDisposed = true),
                new DialogService(),
                settingsService: null,
                themeCatalog: null);
            var view = new MainView { DataContext = vm, Width = 960, Height = 540 };
            var wasClosed = false;
            view.Closed += (_, _) => wasClosed = true;

            view.Show();
            Dispatcher.UIThread.RunJobs();

            vm.Commands.Get(CommandIds.ExitApplication).Command.Execute(null);
            Dispatcher.UIThread.RunJobs();

            return wasClosed;
        });

        Assert.True(closed);
        Assert.True(serverDisposed);
    }

    [Fact]
    public void Rebinding_DataContext_detaches_exit_handler_from_previous_view_model()
    {
        var (closedAfterOldCommand, closedAfterNewCommand) = _avalonia.OnUiThread(() =>
        {
            using var first = new MainViewModel(
                CreateProvider(), Disposable.Empty, new DialogService(), settingsService: null, themeCatalog: null);
            using var second = new MainViewModel(
                CreateProvider(), Disposable.Empty, new DialogService(), settingsService: null, themeCatalog: null);
            var view = new MainView { DataContext = first, Width = 960, Height = 540 };
            var wasClosed = false;
            view.Closed += (_, _) => wasClosed = true;

            view.Show();
            view.DataContext = second;
            Dispatcher.UIThread.RunJobs();

            first.ExitCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            var afterFirst = wasClosed;

            second.ExitCommand.Execute(null);
            Dispatcher.UIThread.RunJobs();
            var afterSecond = wasClosed;

            return (afterFirst, afterSecond);
        });

        Assert.False(closedAfterOldCommand);
        Assert.True(closedAfterNewCommand);
    }
}
