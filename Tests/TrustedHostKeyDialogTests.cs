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
using Avalonia.Controls;
using Avalonia.VisualTree;
using CrabCommander.Common.Security;
using CrabCommander.Common.Settings;
using CrabCommander.UI.ViewModels;
using CrabCommander.UI.Views;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace CrabCommander.Tests;

[Collection(HeadlessAvaloniaCollection.Name)]
public sealed class TrustedHostKeyDialogTests : IDisposable
{
	private readonly HeadlessAvaloniaFixture _avalonia;
	private readonly string _root;
	private readonly string _dbPath;

	public TrustedHostKeyDialogTests(HeadlessAvaloniaFixture avalonia)
	{
		_avalonia = avalonia;
		_root = Path.Combine(Path.GetTempPath(), $"CrabCommander.HostKeyUi.{Guid.NewGuid():N}");
		System.IO.Directory.CreateDirectory(_root);
		_dbPath = Path.Combine(_root, "settings.db");
	}

	public void Dispose()
	{
		try { System.IO.Directory.Delete(_root, true); } catch { }
	}

	private TrustedHostKeyStore CreateStore() =>
		new(() => new SettingsDbContext(
			new DbContextOptionsBuilder<SettingsDbContext>().UseSqlite($"Data Source={_dbPath}").Options));

	[Fact]
	public void FirstUsePrompt_DisplaysDetails_And_DefaultsToReject()
	{
		var unknown = new SshHostKeyUnknownException(
			"prod.example.com",
			2222,
			"203.0.113.10",
			"ssh-ed25519",
			[1, 2, 3, 4],
			"SHA256:abcdef");
		var vm = new TrustedHostKeyViewModel(unknown);

		var (rejectIsCancel, trustIsDefault, texts) = _avalonia.OnUiThread(() =>
		{
			var view = new TrustedHostKeyView { DataContext = vm };
			view.Show();
			var buttons = view.GetVisualDescendants().OfType<Button>().ToList();
			var reject = buttons.Single(b => b.Name == "RejectButton");
			var trust = buttons.Single(b => b.Name == "TrustButton");
			var shown = view.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
			view.Close();
			return (reject.IsCancel, trust.IsDefault, shown);
		});

		Assert.True(rejectIsCancel);
		Assert.False(trustIsDefault);
		Assert.Contains("prod.example.com:2222", texts);
		Assert.Contains("203.0.113.10", texts);
		Assert.Contains("ssh-ed25519", texts);
		Assert.Contains("SHA256:abcdef", texts);

		vm.RejectCommand.Execute().Subscribe();
		Assert.False(vm.DialogResult);
	}

	[Fact]
	public void TrustedHostsView_ListsAndForgetsPinnedKeys()
	{
		var store = CreateStore();
		store.Remember("host-a.example.com", 22, "ssh-ed25519", [1, 2, 3]);
		store.Remember("host-b.example.com", 2222, "ssh-rsa", [4, 5, 6]);

		var vm = new TrustedHostsViewModel(store, "host-b.example.com", 2222);
		Assert.Equal(2, vm.Entries.Count);
		Assert.True(vm.Entries.Single(e => e.Host == "host-b.example.com").IsHighlighted);

		var shown = _avalonia.OnUiThread(() =>
		{
			var view = new TrustedHostsView { DataContext = vm };
			view.Show();
			var texts = view.GetVisualDescendants().OfType<TextBlock>().Select(t => t.Text).ToList();
			view.Close();
			return texts;
		});
		Assert.Contains("host-a.example.com:22", shown);
		Assert.Contains("host-b.example.com:2222", shown);

		_avalonia.OnUiThread(() =>
		{
			vm.Entries[0].ForgetCommand.Execute().Subscribe();
			Assert.Single(vm.Entries);
			Assert.True(vm.AnyForgotten);
			Assert.Single(store.GetAll());

			vm.ForgetAllCommand.Execute().Subscribe();
			Assert.True(vm.IsEmpty);
			Assert.Empty(store.GetAll());
			return true;
		});
	}
}
