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

namespace CrabCommander.Common.Settings;

/// <summary>
/// Singleton service responsible for loading and saving user settings.
/// The SQLite schema is created and versioned by <see cref="SettingsDbContext.MigrateSchema"/>;
/// no EF Core migrations are used for this simple model.
/// </summary>
public class SettingsService
{
    private readonly static ILogger Logger = LoggerFactory.CreateLogger();

    private readonly Func<SettingsDbContext> _dbFactory;

    public UserSettings Current { get; private set; } = new();

    /// <summary>
    /// How to reach the settings database. Exposed so other stores — currently the command-palette
    /// history — read and write the same file as the settings instead of opening their own
    /// connection, and so tests keep injecting one temporary database for everything.
    /// </summary>
    public Func<SettingsDbContext> DbContextFactory => _dbFactory;

    /// <summary>Production constructor — uses the default ApplicationData DbContext.</summary>
    public SettingsService() : this(() => new SettingsDbContext()) { }

    /// <summary>
    /// Testable constructor — accepts a factory so tests can inject an
    /// in-memory or temp-file DbContext without touching the real settings DB.
    /// </summary>
    public SettingsService(Func<SettingsDbContext> dbFactory)
    {
        _dbFactory = dbFactory;
    }

    /// <summary>
    /// Loads settings from the database. If no row exists (first run),
    /// Current is left as a default-initialized UserSettings.
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The database is in a state this build does not understand (for example a schema
    /// version written by a newer build). This is deliberately not swallowed: running on
    /// silent defaults would hide a database that needs attention.
    /// </exception>
    public void Load()
    {
        try
        {
            using var db = _dbFactory();
            db.MigrateSchema();
            Current = db.UserSettings.Find(1) ?? new UserSettings();
            Logger.Info("Settings loaded.");
        }
        catch (InvalidOperationException ex)
        {
            Logger.Error($"Refusing to load settings from an unexpected database: {ex.Message}");
            throw;
        }
        catch (Exception ex)
        {
            Logger.Error($"Failed to load settings, using defaults: {ex.Message}");
            Current = new UserSettings();
        }
    }

    /// <summary>
    /// Saves Current settings to the database (upsert on Id = 1).
    /// </summary>
    /// <exception cref="InvalidOperationException">
    /// The database is in a state this build does not understand — see <see cref="Load"/>.
    /// </exception>
    public void Save()
    {
        try
        {
            using var db = _dbFactory();
            db.MigrateSchema();

            var existing = db.UserSettings.Find(1);
            if (existing == null)
            {
                db.UserSettings.Add(Current);
            }
            else
            {
                db.Entry(existing).CurrentValues.SetValues(Current);
            }

            db.SaveChanges();
            Logger.Info("Settings saved.");
        }
        catch (InvalidOperationException ex)
        {
            Logger.Error($"Refusing to save settings into an unexpected database: {ex.Message}");
            throw;
        }
        catch (Exception ex)
        {
            Logger.Error($"Failed to save settings: {ex.Message}");
        }
    }
}
