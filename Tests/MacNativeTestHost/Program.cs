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
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reactive.Disposables;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Input;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Platform;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.ReactiveUI;
using Avalonia.Styling;
using Avalonia.Themes.Fluent;
using Avalonia.Threading;
using CrabCommander;
using CrabCommander.Common;
using CrabCommander.UI.Themes;
using CrabCommander.UI.Utils;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using HanumanInstitute.MvvmDialogs.Avalonia;

namespace MacNativeTestHost;

internal static class Program
{
    private const int DisplayLinkUnavailableExitCode = 75;
    private static string _scenario = string.Empty;
    private static string _tempRoot = string.Empty;
    private static int _exitCode = 1;

    [STAThread]
    public static int Main(string[] args)
    {
        if (!OperatingSystem.IsMacOS())
        {
            Console.Error.WriteLine("MacNativeTestHost requires macOS.");
            return 3;
        }

        if (args.Length < 2)
        {
            Console.Error.WriteLine("Usage: MacNativeTestHost <scenario> <tempRoot>");
            return 3;
        }

        _scenario = args[0];
        _tempRoot = args[1];

        AppDomain.CurrentDomain.UnhandledException += (_, e) =>
        {
            Console.Error.WriteLine($"Unhandled domain exception: {e.ExceptionObject}");
            Environment.Exit(2);
        };

        try
        {
            AppBuilder.Configure<HarnessApp>()
                .UsePlatformDetect()
                .WithInterFont()
                .UseReactiveUI()
                .StartWithClassicDesktopLifetime(Array.Empty<string>());
        }
        catch (InvalidOperationException ex) when (
            ex.Message.Contains("RenderTimer", StringComparison.Ordinal) &&
            ex.Message.Contains("-6661", StringComparison.Ordinal))
        {
            Console.Error.WriteLine($"MAC_DESKTOP_DISPLAY_UNAVAILABLE: {ex.Message}");
            return DisplayLinkUnavailableExitCode;
        }

        return _exitCode;
    }

    private sealed class HarnessApp : Application
    {
        public override void Initialize()
        {
            RequestedThemeVariant = ThemeVariant.Light;
            Styles.Add(new FluentTheme());
            Resources["NunitoFont"] = new FontFamily("avares://UI/Assets/Fonts#Nunito");
            Resources["FontAwesomeSolidFont"] = new FontFamily("avares://UI/Assets/Fonts/fa-solid-900.ttf#Font Awesome 6 Free Solid");
        }

        public override void OnFrameworkInitializationCompleted()
        {
            if (ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
            {
                throw new InvalidOperationException($"Expected classic desktop lifetime, got {ApplicationLifetime?.GetType().Name}.");
            }

            desktop.ShutdownMode = ShutdownMode.OnExplicitShutdown;

            Dispatcher.UIThread.UnhandledException += (_, e) =>
            {
                Console.Error.WriteLine($"Unhandled UI dispatcher exception: {e.Exception}");
                _exitCode = 2;
                e.Handled = true;
                desktop.Shutdown(2);
            };

            Dispatcher.UIThread.Post(async () =>
            {
                try
                {
                    switch (_scenario)
                    {
                        case "startup-and-refresh":
                            await RunStartupAndRefreshAsync(_tempRoot);
                            break;
                        case "structural-transitions":
                            await RunStructuralTransitionsAsync();
                            break;
                        case "verify-exporter-guard":
                            await RunVerifyExporterGuardAsync();
                            break;
                        default:
                            throw new ArgumentException($"Unknown scenario '{_scenario}'.", nameof(_scenario));
                    }

                    Console.WriteLine($"SCENARIO_OK: {_scenario}");
                    _exitCode = 0;
                }
                catch (Exception ex)
                {
                    Console.Error.WriteLine($"SCENARIO_FAILED ({_scenario}): {ex}");
                    _exitCode = 1;
                }
                finally
                {
                    desktop.Shutdown(_exitCode);
                }
            });

            base.OnFrameworkInitializationCompleted();
        }
    }

    private static async Task FlushNativeMenuLayoutAsync()
    {
        // AvaloniaNativeMenuExporter.QueueReset() schedules DoLayoutReset() at DispatcherPriority.Background.
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
        await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.ContextIdle);
    }

    private static async Task WaitUntilAsync(Func<bool> predicate, string description, int timeoutMs = 15000)
    {
        var deadline = Environment.TickCount64 + timeoutMs;
        while (!predicate())
        {
            if (Environment.TickCount64 >= deadline)
            {
                throw new TimeoutException($"Timed out after {timeoutMs}ms waiting for: {description}");
            }

            await FlushNativeMenuLayoutAsync();
            await Task.Delay(15);
            await FlushNativeMenuLayoutAsync();
        }
    }

    private static void Assert(bool condition, string message)
    {
        if (!condition)
        {
            throw new InvalidOperationException($"Assertion failed: {message}");
        }
    }

    private static void AssertRealMacNativeExporter(Window window)
    {
        var exporter = window.PlatformImpl?.TryGetFeature<ITopLevelNativeMenuExporter>();
        Assert(exporter is not null, "Window does not expose an ITopLevelNativeMenuExporter.");
        var typeName = exporter!.GetType().FullName ?? exporter.GetType().Name;
        Assert(
            typeName.Contains("AvaloniaNativeMenuExporter", StringComparison.Ordinal),
            $"Expected AvaloniaNativeMenuExporter, got '{typeName}'.");
        Assert(
            NativeMenu.GetIsNativeMenuExported(window),
            "Expected NativeMenu.GetIsNativeMenuExported(window) to be true.");
    }

    private static async Task RunStartupAndRefreshAsync(string tempRoot)
    {
        var subDir = Path.Combine(tempRoot, "subdir");
        var sampleFile = Path.Combine(tempRoot, "sample.txt");
        System.IO.Directory.CreateDirectory(subDir);
        File.WriteAllText(sampleFile, "macOS native menu integration test");

        var themeCatalog = new ThemeCatalog(Path.Combine(AppContext.BaseDirectory, "themes"), userDirectory: null);
        var provider = new AsyncVolumeSpaceLocalProvider(tempRoot);
        using var vm = new MainViewModel(
            provider,
            Disposable.Empty,
            new DialogService(),
            settingsService: null,
            themeCatalog: themeCatalog,
            isCompactMenuBarSupportedOverride: false);

        var view = new MainView
        {
            ShowActivated = false,
            Width = 960,
            Height = 560,
            DataContext = vm,
        };

        view.Show();
        await WaitUntilAsync(
            () => !vm.IsLoading && !vm.Left.IsLoading && !vm.Right.IsLoading && vm.Left.VolumeSpace is not null,
            "initial MainViewModel load and async volume space apply");
        await FlushNativeMenuLayoutAsync();

        AssertRealMacNativeExporter(view);

        var rootMenu = NativeMenu.GetMenu(view);
        Assert(rootMenu is not null, "Root NativeMenu is null.");
        Assert(rootMenu!.Items.Count == 7, $"Expected 7 top-level menus, got {rootMenu.Items.Count}.");

        var topItems = rootMenu.Items.Cast<NativeMenuItem>().ToList();
        var topSubmenus = topItems.Select(i => i.Menu).ToList();
        Assert(topSubmenus.All(m => m is not null), "All top-level items must have submenus.");

        var fileMenu = topItems.Single(i => i.Header == "File").Menu!;
        var editMenu = topItems.Single(i => i.Header == "Edit").Menu!;
        var viewMenu = topItems.Single(i => i.Header == "View").Menu!;
        var goMenu = topItems.Single(i => i.Header == "Go").Menu!;
        var sortByMenu = viewMenu.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Sort By").Menu!;
        var themeMenu = viewMenu.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Theme").Menu!;

        // Search Suite menu items and Meta gestures on the real exported NativeMenu.
        var jumpItem = goMenu.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Jump to Anywhere...");
        Assert(Equals(jumpItem.Gesture, new KeyGesture(Key.P, KeyModifiers.Meta)), $"Expected Jump to Anywhere gesture Meta+P, got '{jumpItem.Gesture}'.");
        var findItem = goMenu.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Find Files in Pane");
        Assert(Equals(findItem.Gesture, new KeyGesture(Key.F, KeyModifiers.Meta)), $"Expected Find Files gesture Meta+F, got '{findItem.Gesture}'.");
        var fullTextItem = goMenu.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Full-Text Search in Pane");
        Assert(Equals(fullTextItem.Gesture, new KeyGesture(Key.F, KeyModifiers.Meta | KeyModifiers.Shift)), $"Expected Full-Text Search gesture Meta+Shift+F, got '{fullTextItem.Gesture}'.");
        var revealInFolderItem = goMenu.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Reveal in Folder");
        Assert(!revealInFolderItem.IsEnabled, "Expected Go -> Reveal in Folder to be disabled outside inline search.");
        var revealInOppositeItem = goMenu.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Reveal in Opposite Pane");
        Assert(!revealInOppositeItem.IsEnabled, "Expected Go -> Reveal in Opposite Pane to be disabled outside inline search.");

        // Cocoa responder chord safety: never bind Cut/Copy/Paste/Select All or Open/Preview as NSMenu keyEquivalents.
        foreach (var header in new[] { "Cut", "Copy", "Paste", "Select All" })
        {
            var item = editMenu.Items.OfType<NativeMenuItem>().Single(i => i.Header == header);
            Assert(item.Gesture is null, $"Expected Edit -> {header} Gesture to be null for Cocoa responder safety, got '{item.Gesture}'.");
        }
        foreach (var header in new[] { "Open", "Preview" })
        {
            var item = fileMenu.Items.OfType<NativeMenuItem>().Single(i => i.Header == header);
            Assert(item.Gesture is null, $"Expected File -> {header} Gesture to be null for Cocoa responder safety, got '{item.Gesture}'.");
        }

        void AssertMenuIdentitiesIntact()
        {
            Assert(ReferenceEquals(rootMenu, NativeMenu.GetMenu(view)), "Root NativeMenu instance changed.");
            Assert(rootMenu.Items.Count == topItems.Count, $"Expected {topItems.Count} top-level items, got {rootMenu.Items.Count}.");
            for (var i = 0; i < topItems.Count; i++)
            {
                Assert(ReferenceEquals(topItems[i], rootMenu.Items[i]), $"Top-level item {i} instance changed.");
                Assert(ReferenceEquals(topSubmenus[i], topItems[i].Menu), $"Top-level submenu {i} instance changed.");
            }

            Assert(
                ReferenceEquals(sortByMenu, viewMenu.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Sort By").Menu),
                "View -> Sort By submenu instance changed.");
            Assert(
                ReferenceEquals(themeMenu, viewMenu.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Theme").Menu),
                "View -> Theme submenu instance changed.");
        }

        // Repeated RefreshCommandStates() (the exact startup crash path).
        vm.RefreshCommandStates();
        await FlushNativeMenuLayoutAsync();
        vm.RefreshCommandStates();
        await FlushNativeMenuLayoutAsync();
        AssertMenuIdentitiesIntact();

        // Selection toggle: subdir -> sample.txt flips File -> Preview IsEnabled in-place.
        var folderVm = vm.Left.Files.Single(f => f.Name == "subdir");
        var fileVm = vm.Left.Files.Single(f => f.Name == "sample.txt");

        vm.Left.PickedItems = new StaticQueryAdaptor([folderVm]);
        vm.Left.CursorItem = folderVm;
        vm.RefreshCommandStates();
        await FlushNativeMenuLayoutAsync();
        AssertMenuIdentitiesIntact();
        var previewItem = fileMenu.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Preview");
        Assert(!previewItem.IsEnabled, "Expected File -> Preview to be disabled on a directory.");

        vm.Left.PickedItems = new StaticQueryAdaptor([fileVm]);
        vm.Left.CursorItem = fileVm;
        vm.RefreshCommandStates();
        await FlushNativeMenuLayoutAsync();
        AssertMenuIdentitiesIntact();
        Assert(ReferenceEquals(previewItem, fileMenu.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Preview")), "Preview NativeMenuItem instance changed.");
        Assert(previewItem.IsEnabled, "Expected File -> Preview to be enabled on a single file.");

        // Theme switch updates View -> Theme checkmark in-place.
        var targetThemeName = vm.Themes.ThemeNames.First(n =>
            !string.Equals(n, vm.Themes.ThemeName, StringComparison.OrdinalIgnoreCase));
        vm.Themes.Save(targetThemeName);
        await FlushNativeMenuLayoutAsync();
        AssertMenuIdentitiesIntact();
        Assert(
            themeMenu.Items.OfType<NativeMenuItem>().Single(i => i.Header == targetThemeName).IsChecked,
            $"Expected theme '{targetThemeName}' to be checked in View -> Theme.");

        // View mode toggle updates checkmarks in-place.
        vm.ViewThumbnailsCommand.Execute(null);
        await FlushNativeMenuLayoutAsync();
        AssertMenuIdentitiesIntact();
        Assert(viewMenu.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Thumbnails").IsChecked, "Expected Thumbnails checked.");
        Assert(!viewMenu.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Details").IsChecked, "Expected Details unchecked.");

        vm.ViewDetailsCommand.Execute(null);
        await FlushNativeMenuLayoutAsync();
        AssertMenuIdentitiesIntact();
        Assert(viewMenu.Items.OfType<NativeMenuItem>().Single(i => i.Header == "Details").IsChecked, "Expected Details checked.");

        // Inline search mode toggles File -> New Folder... in-place while keeping Go submenu instance intact.
        var newFolderItem = fileMenu.Items.OfType<NativeMenuItem>().Single(i => i.Header == "New Folder...");
        Assert(newFolderItem.IsEnabled, "Expected File -> New Folder... enabled before inline search.");
        vm.Left.OpenOrFocusInlineSearch(seedContentPrefix: false);
        vm.RefreshCommandStates();
        await FlushNativeMenuLayoutAsync();
        AssertMenuIdentitiesIntact();
        Assert(!newFolderItem.IsEnabled, "Expected File -> New Folder... disabled during inline search.");
        Assert(ReferenceEquals(goMenu, topItems.Single(i => i.Header == "Go").Menu), "Go submenu instance changed during inline search.");

        vm.Left.ExitInlineSearch();
        vm.RefreshCommandStates();
        await FlushNativeMenuLayoutAsync();
        AssertMenuIdentitiesIntact();
        Assert(newFolderItem.IsEnabled, "Expected File -> New Folder... re-enabled after exiting inline search.");

        // Real NeedsUpdate event reconciles in-place.
        var raiseNeedsUpdate = typeof(INativeMenuExporterEventsImplBridge).GetMethod(
            "RaiseNeedsUpdate",
            BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
        Assert(raiseNeedsUpdate is not null, "Could not locate INativeMenuExporterEventsImplBridge.RaiseNeedsUpdate.");
        raiseNeedsUpdate!.Invoke(rootMenu, null);
        await FlushNativeMenuLayoutAsync();
        AssertMenuIdentitiesIntact();

        // DataContext rebind: null clears items while keeping root menu instance attached, then vm2 repopulates.
        view.DataContext = null;
        await FlushNativeMenuLayoutAsync();
        Assert(ReferenceEquals(rootMenu, NativeMenu.GetMenu(view)), "Root NativeMenu changed after DataContext = null.");
        Assert(rootMenu.Items.Count == 0, $"Expected 0 items after DataContext = null, got {rootMenu.Items.Count}.");

        var provider2 = new AsyncVolumeSpaceLocalProvider(tempRoot);
        using var vm2 = new MainViewModel(
            provider2,
            Disposable.Empty,
            new DialogService(),
            settingsService: null,
            themeCatalog: themeCatalog,
            isCompactMenuBarSupportedOverride: false);
        view.DataContext = vm2;
        await WaitUntilAsync(
            () => !vm2.IsLoading && !vm2.Left.IsLoading && !vm2.Right.IsLoading && vm2.Left.VolumeSpace is not null,
            "second MainViewModel load and async volume space apply");
        await FlushNativeMenuLayoutAsync();
        Assert(ReferenceEquals(rootMenu, NativeMenu.GetMenu(view)), "Root NativeMenu changed after rebind to vm2.");
        Assert(rootMenu.Items.Count == 7, $"Expected 7 top-level menus after rebind to vm2, got {rootMenu.Items.Count}.");

        // Close clears items without detaching/swapping the NativeMenu instance.
        view.Close();
        await FlushNativeMenuLayoutAsync();
        Assert(ReferenceEquals(rootMenu, NativeMenu.GetMenu(view)), "Root NativeMenu changed on Close().");
        Assert(rootMenu.Items.Count == 0, $"Expected 0 items after Close(), got {rootMenu.Items.Count}.");
    }

    private static async Task RunStructuralTransitionsAsync()
    {
        var cmdA = new AlwaysEnabledCommand();
        var cmdB = new AlwaysEnabledCommand();

        var menu = MenuBarBuilder.BuildNativeMenu(
        [
            new MenuItemSpec { Header = "Leaf", Command = cmdA, IsEnabled = true, InputGestureText = "Cmd+T" },
            MenuItemSpec.Separator(),
            new MenuItemSpec
            {
                Header = "Submenu",
                Children = [new MenuItemSpec { Header = "ChildA", Command = cmdA, IsEnabled = true }],
            },
            new MenuItemSpec { Header = "Trailing", IsEnabled = true },
        ]);

        var window = new Window
        {
            ShowActivated = false,
            Width = 320,
            Height = 200,
        };
        NativeMenu.SetMenu(window, menu);
        window.Show();
        await FlushNativeMenuLayoutAsync();
        AssertRealMacNativeExporter(window);

        var originalLeaf = (NativeMenuItem)menu.Items[0];
        var originalSubmenuItem = (NativeMenuItem)menu.Items[2];
        var originalSubmenu = originalSubmenuItem.Menu!;

        // 1. In-place property updates, child growth, and tail trim.
        MenuBarBuilder.PopulateNativeMenu(menu,
        [
            new MenuItemSpec { Header = "LeafUpdated", Command = cmdB, IsEnabled = false, IsCheckable = true, IsChecked = true },
            MenuItemSpec.Separator(),
            new MenuItemSpec
            {
                Header = "SubmenuUpdated",
                Children =
                [
                    new MenuItemSpec { Header = "ChildAUpdated", Command = cmdB, IsEnabled = false },
                    new MenuItemSpec { Header = "ChildB", IsEnabled = true },
                ],
            },
        ]);
        await FlushNativeMenuLayoutAsync();
        Assert(ReferenceEquals(originalLeaf, menu.Items[0]), "Expected leaf item to be reused.");
        Assert(!originalLeaf.IsEnabled, "Expected IsEnabled=false to win over CanExecute=true.");
        Assert(ReferenceEquals(originalSubmenu, ((NativeMenuItem)menu.Items[2]).Menu), "Expected submenu instance to be reused.");

        // 2. Structural transitions: leaf -> submenu, separator -> leaf, submenu -> leaf, leaf -> separator.
        MenuBarBuilder.PopulateNativeMenu(menu,
        [
            new MenuItemSpec
            {
                Header = "NowSubmenu",
                Children = [new MenuItemSpec { Header = "Nested", IsEnabled = true }],
            },
            new MenuItemSpec { Header = "WasSeparator", IsEnabled = true },
            new MenuItemSpec { Header = "NowLeaf", IsEnabled = true },
            MenuItemSpec.Separator(),
        ]);
        await FlushNativeMenuLayoutAsync();
        Assert(!ReferenceEquals(originalLeaf, menu.Items[0]), "Expected leaf->submenu replacement.");
        Assert(menu.Items[1] is NativeMenuItem and not NativeMenuItemSeparator, "Expected separator->leaf replacement.");
        Assert(!ReferenceEquals(originalSubmenuItem, menu.Items[2]), "Expected submenu->leaf replacement.");
        Assert(menu.Items[3] is NativeMenuItemSeparator, "Expected trailing separator.");

        // 3. Transition back (re-creating submenu proxies after teardown).
        MenuBarBuilder.PopulateNativeMenu(menu,
        [
            new MenuItemSpec { Header = "BackToLeaf", IsEnabled = true },
            MenuItemSpec.Separator(),
            new MenuItemSpec
            {
                Header = "BackToSubmenu",
                Children = [new MenuItemSpec { Header = "Recreated", IsEnabled = true }],
            },
        ]);
        await FlushNativeMenuLayoutAsync();

        // Transition index 0 back to submenu as well.
        MenuBarBuilder.PopulateNativeMenu(menu,
        [
            new MenuItemSpec
            {
                Header = "SubmenuAgain",
                Children = [new MenuItemSpec { Header = "Again", IsEnabled = true }],
            },
            MenuItemSpec.Separator(),
            new MenuItemSpec
            {
                Header = "BackToSubmenu",
                Children = [new MenuItemSpec { Header = "Recreated", IsEnabled = true }],
            },
        ]);
        await FlushNativeMenuLayoutAsync();

        // 4. Clear completely, then repopulate.
        MenuBarBuilder.PopulateNativeMenu(menu, Array.Empty<MenuItemSpec>());
        await FlushNativeMenuLayoutAsync();
        Assert(menu.Items.Count == 0, "Expected empty menu after clearing.");

        MenuBarBuilder.PopulateNativeMenu(menu,
        [
            new MenuItemSpec
            {
                Header = "Repopulated",
                Children = [new MenuItemSpec { Header = "Item", IsEnabled = true }],
            },
        ]);
        await FlushNativeMenuLayoutAsync();
        Assert(menu.Items.Count == 1, "Expected 1 item after repopulating.");

        window.Close();
        await FlushNativeMenuLayoutAsync();
    }

    private static async Task RunVerifyExporterGuardAsync()
    {
        var window = new Window
        {
            ShowActivated = false,
            Width = 320,
            Height = 200,
        };
        NativeMenu.SetMenu(window, new NativeMenu { new NativeMenuItem("First") });
        window.Show();
        await FlushNativeMenuLayoutAsync();
        AssertRealMacNativeExporter(window);

        ArgumentException? caught = null;
        try
        {
            NativeMenu.SetMenu(window, new NativeMenu { new NativeMenuItem("Second") });
        }
        catch (ArgumentException ex)
        {
            caught = ex;
        }

        Assert(caught is not null, "Expected ArgumentException when swapping NativeMenu instance on Avalonia.Native.");
        Assert(string.Equals(caught!.ParamName, "menu", StringComparison.Ordinal), $"Expected ParamName 'menu', got '{caught.ParamName}'.");
        Assert(
            caught.Message.Contains("The menu being updated does not match", StringComparison.Ordinal),
            $"Unexpected exception message: {caught.Message}");

        window.Close();
        await FlushNativeMenuLayoutAsync();
    }

    private sealed class AlwaysEnabledCommand : ICommand
    {
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) { }
    }

    private sealed class StaticQueryAdaptor(IEnumerable<FileViewModel> items) : IQueryAdaptor<FileViewModel>
    {
        private readonly IReadOnlyList<FileViewModel> _items = items.ToList();
        public IEnumerable<FileViewModel> GetItems() => _items;
    }

    private sealed class AsyncVolumeSpaceLocalProvider(string defaultPath) : IFileProvider
    {
        private readonly LocalFileProvider _inner = new();

        public Task<IEnumerable<FileOrDirectory>> GetFiles(string fullPath) => _inner.GetFiles(fullPath);

        public Task<DirectoryListing> GetDirectoryListing(string fullPath) => _inner.GetDirectoryListing(fullPath);

        public Task<DirectoryListing> GetDirectoryListing(string fullPath, CancellationToken cancellationToken) =>
            _inner.GetDirectoryListing(fullPath, cancellationToken);

        public Task<TransferResult> TransferFiles(
            TransferRequest request,
            IProgress<TransferProgress>? progress = null,
            CancellationToken cancellationToken = default) =>
            _inner.TransferFiles(request, progress, cancellationToken);

        public string GetDefaultPathSync() => defaultPath;

        public Task<string> GetDefaultPath() => Task.FromResult(defaultPath);

        public Task<string> GetDefaultPath(CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            return Task.FromResult(defaultPath);
        }

        public Task Connect() => _inner.Connect();

        public Task<string> CreateDirectory(
            string parentPath,
            string name,
            CancellationToken cancellationToken = default) =>
            _inner.CreateDirectory(parentPath, name, cancellationToken);

        public Task<string> Rename(
            string sourceFullPath,
            string newName,
            CancellationToken cancellationToken = default) =>
            _inner.Rename(sourceFullPath, newName, cancellationToken);

        public Task<DeleteResult> DeleteFiles(
            DeleteRequest request,
            IProgress<DeleteProgress>? progress = null,
            CancellationToken cancellationToken = default) =>
            _inner.DeleteFiles(request, progress, cancellationToken);

        // Complete asynchronously off the UI thread so PaneViewModel.RefreshVolumeSpaceCoreAsync
        // dispatches Apply() -> StatusTelemetryChanged -> RefreshCommandStates() -> RefreshMenus()
        // on the UI thread after MainView has already exported its NativeMenu.
        public Task<VolumeSpaceInfo?> GetVolumeSpace(string path, CancellationToken cancellationToken = default) =>
            Task.Run(async () =>
            {
                await Task.Delay(15, cancellationToken).ConfigureAwait(false);
                return (VolumeSpaceInfo?)new VolumeSpaceInfo("/", 500L * 1024 * 1024 * 1024, 100L * 1024 * 1024 * 1024);
            }, cancellationToken);
    }
}
