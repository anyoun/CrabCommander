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

using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using CrabCommander.Common.Security;
using CrabCommander.Common.Settings;
using CrabCommander.Common.Startup;
using CrabCommander.UI.Themes;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using HanumanInstitute.MvvmDialogs;
using HanumanInstitute.MvvmDialogs.Avalonia;
using Microsoft.Extensions.Logging;
using Splat;
using System;
using ILogger = CrabCommander.Common.ILogger;
using LogLevel = Microsoft.Extensions.Logging.LogLevel;

namespace CrabCommander.UI;

public partial class App : Application
{
	private readonly static ILogger Logger = CrabCommander.Common.LoggerFactory.CreateLogger();
    
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
        
#if DEBUG
        this.AttachDeveloperTools();
#endif

        ILoggerFactory factory = LoggerFactory.Create(builder => builder.SetMinimumLevel(LogLevel.Trace));
        
        var build = Locator.CurrentMutable;
        build.RegisterLazySingleton(() => (IDialogService)new DialogService(
            new DialogManager(
                viewLocator: new ViewLocator(),
                logger: factory.CreateLogger<DialogManager>(),
                dialogFactory: new DialogFactory()),
            viewModelFactory: x => Locator.Current.GetService(x)));
        
        // Register SettingsService as a lazy singleton, loading on first access.
        build.RegisterLazySingleton<SettingsService>(() =>
        {
            var svc = new SettingsService();
            svc.Load();
            return svc;
        });

        // The themes shipped with the app, plus any the user has added next to settings.db.
        build.RegisterLazySingleton<ThemeCatalog>(() => ThemeCatalog.CreateDefault());

        SplatRegistrations.Register<MainViewModel>();
        SplatRegistrations.Register<TransferConfirmViewModel>();
        SplatRegistrations.Register<TextInputDialogViewModel>();
        SplatRegistrations.Register<PaneViewModel>();
        SplatRegistrations.Register<ServerSelectorViewModel>();
        SplatRegistrations.Register<FileViewModel>();
        SplatRegistrations.SetupIOC();
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime == null)
        {
            // Design-time
        }
        else if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.Exit += (sender, args) =>
            {
                Logger.Info("Application is exiting...");
                if (Locator.Current is IDisposable d)
                {
                    Logger.Info("Disposing Splat...");
                    d.Dispose();
                }
            };
        }
        else
        {
            throw new Exception("Unsupported ApplicationLifetime: " + ApplicationLifetime?.GetType().Name);
        }

        var preflight = ClientStartupPreflight.Run();
        Logger.Info($"Local runtime capabilities: {preflight.CapabilitiesSummary}");
        foreach (var warning in preflight.Warnings)
        {
            Logger.Warn($"Startup preflight warning: {warning}");
        }
        foreach (var error in preflight.Errors)
        {
            Logger.Error($"Startup preflight error: {error}");
        }
        
        GC.KeepAlive(typeof(DialogService));
        Locator.Current.GetService<IDialogService>().Show(null, 
            Locator.Current.GetService<ServerSelectorViewModel>());

        base.OnFrameworkInitializationCompleted();
    }
}
