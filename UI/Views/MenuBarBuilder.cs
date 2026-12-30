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
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Markup.Xaml.MarkupExtensions;
using Avalonia.Media;
using Avalonia.Styling;
using CrabCommander.UI.ViewModels;

namespace CrabCommander.UI.Views;

public static class MenuBarBuilder
{
    private static readonly FontFamily FontAwesomeSolidFont =
        new("avares://UI/Assets/Fonts/fa-solid-900.ttf#Font Awesome 6 Free Solid");

    public static ContextMenu BuildContextMenu(IReadOnlyList<MenuItemSpec> specs)
    {
        ArgumentNullException.ThrowIfNull(specs);
        var menu = new ContextMenu
        {
            ItemsSource = BuildMenuItems(specs),
        };
        AttachCompactMenuStyles(menu);
        return menu;
    }

    public static ContextMenu OpenTransientContextMenu(
        Control target,
        IReadOnlyList<MenuItemSpec> specs,
        PlacementMode? placement = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(specs);

        var menu = BuildContextMenu(specs);
        if (placement is { } mode)
        {
            menu.Placement = mode;
        }

        menu.Closed += (_, _) =>
        {
            if (ReferenceEquals(target.ContextMenu, menu))
            {
                target.ContextMenu = null;
            }
        };

        target.ContextMenu = menu;
        menu.Open(target);
        return menu;
    }

    private static void AttachCompactMenuStyles(ContextMenu menu)
    {
        var contextMenuStyle = new Style(x => x.OfType<ContextMenu>());
        contextMenuStyle.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, new DynamicResourceExtension("MenuPopupBackgroundBrush")));
        contextMenuStyle.Setters.Add(new Setter(TemplatedControl.BorderBrushProperty, new DynamicResourceExtension("MenuPopupBorderBrush")));
        contextMenuStyle.Setters.Add(new Setter(TemplatedControl.BorderThicknessProperty, new Thickness(1)));
        contextMenuStyle.Setters.Add(new Setter(TemplatedControl.CornerRadiusProperty, new CornerRadius(6)));
        contextMenuStyle.Setters.Add(new Setter(TemplatedControl.PaddingProperty, new Thickness(3)));

        var itemStyle = new Style(x => x.OfType<MenuItem>());
        itemStyle.Setters.Add(new Setter(Layoutable.MinHeightProperty, 24d));
        itemStyle.Setters.Add(new Setter(TemplatedControl.PaddingProperty, new Thickness(8, 3)));
        itemStyle.Setters.Add(new Setter(TemplatedControl.FontSizeProperty, 12.5d));
        itemStyle.Setters.Add(new Setter(TemplatedControl.ForegroundProperty, new DynamicResourceExtension("MenuPopupForegroundBrush")));

        var disabledItemStyle = new Style(x => x.OfType<MenuItem>().Class(":disabled"));
        disabledItemStyle.Setters.Add(new Setter(TemplatedControl.ForegroundProperty, new DynamicResourceExtension("MenuPopupDisabledForegroundBrush")));

        var dangerItemStyle = new Style(x => x.OfType<MenuItem>().Class("danger"));
        dangerItemStyle.Setters.Add(new Setter(TemplatedControl.ForegroundProperty, new DynamicResourceExtension("MenuPopupDangerBrush")));

        var separatorStyle = new Style(x => x.OfType<Separator>());
        separatorStyle.Setters.Add(new Setter(Layoutable.MarginProperty, new Thickness(6, 3)));
        separatorStyle.Setters.Add(new Setter(Layoutable.HeightProperty, 1d));
        separatorStyle.Setters.Add(new Setter(TemplatedControl.BackgroundProperty, new DynamicResourceExtension("MenuPopupSeparatorBrush")));

        menu.Styles.Add(contextMenuStyle);
        menu.Styles.Add(itemStyle);
        menu.Styles.Add(disabledItemStyle);
        menu.Styles.Add(dangerItemStyle);
        menu.Styles.Add(separatorStyle);
    }

    public static IReadOnlyList<object> BuildMenuItems(IReadOnlyList<MenuItemSpec> specs, bool topLevel = false)
    {
        ArgumentNullException.ThrowIfNull(specs);
        var result = new List<object>(specs.Count);

        foreach (var spec in specs)
        {
            if (spec.IsSeparator)
            {
                result.Add(new Separator());
                continue;
            }

            var item = new MenuItem
            {
                Header = spec.Header,
                Command = spec.Command,
                CommandParameter = spec.CommandParameter,
                IsEnabled = spec.IsEnabled,
            };

            if (spec.IsDestructive)
            {
                item.Classes.Add("danger");
            }

            if (!string.IsNullOrWhiteSpace(spec.InputGestureText) && !topLevel)
            {
                item.InputGesture = TryParseFirstGesture(spec.InputGestureText);
            }

            if (spec.IsCheckable)
            {
                item.ToggleType = MenuItemToggleType.CheckBox;
                item.IsChecked = spec.IsChecked;
            }
            else if (!topLevel && !string.IsNullOrWhiteSpace(spec.IconGlyph))
            {
                var iconBlock = new TextBlock
                {
                    Text = spec.IconGlyph,
                    FontFamily = FontAwesomeSolidFont,
                    FontSize = 11.5,
                    Width = 14,
                    TextAlignment = TextAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                    Opacity = 0.85,
                };
                if (spec.IsDestructive)
                {
                    iconBlock[!TextBlock.ForegroundProperty] = new DynamicResourceExtension("MenuPopupDangerBrush");
                }
                item.Icon = iconBlock;
            }

            if (spec.Children.Count > 0)
            {
                item.ItemsSource = BuildMenuItems(spec.Children);
            }

            result.Add(item);
        }

        return result;
    }

    public static NativeMenu BuildNativeMenu(IReadOnlyList<MenuItemSpec> specs)
    {
        ArgumentNullException.ThrowIfNull(specs);
        var menu = new NativeMenu();
        PopulateNativeMenu(menu, specs);
        return menu;
    }

    public static void PopulateNativeMenu(NativeMenu menu, IReadOnlyList<MenuItemSpec> specs)
    {
        ArgumentNullException.ThrowIfNull(menu);
        ArgumentNullException.ThrowIfNull(specs);

        for (var i = 0; i < specs.Count; i++)
        {
            var spec = specs[i];
            var existing = i < menu.Items.Count ? menu.Items[i] : null;

            if (spec.IsSeparator)
            {
                if (existing is not NativeMenuItemSeparator)
                {
                    ReplaceOrAdd(menu, i, new NativeMenuItemSeparator());
                }

                continue;
            }

            var hasChildren = spec.Children.Count > 0;
            if (existing is NativeMenuItem existingItem &&
                existingItem is not NativeMenuItemSeparator &&
                (existingItem.Menu is not null) == hasChildren)
            {
                ApplyNativeMenuItem(existingItem, spec);
                if (hasChildren)
                {
                    // Keep the existing submenu NativeMenu instance intact: Avalonia.Native binds
                    // each __MicroComIAvnMenuProxy to its original ManagedMenu for life.
                    PopulateNativeMenu(existingItem.Menu!, spec.Children);
                }
            }
            else
            {
                var item = new NativeMenuItem();
                ApplyNativeMenuItem(item, spec);
                if (hasChildren)
                {
                    item.Menu = BuildNativeMenu(spec.Children);
                }

                ReplaceOrAdd(menu, i, item);
            }
        }

        while (menu.Items.Count > specs.Count)
        {
            menu.Items.RemoveAt(menu.Items.Count - 1);
        }
    }

    private static void ReplaceOrAdd(NativeMenu menu, int index, NativeMenuItemBase item)
    {
        if (index < menu.Items.Count)
        {
            menu.Items[index] = item;
        }
        else
        {
            menu.Items.Add(item);
        }
    }

    private static void ApplyNativeMenuItem(NativeMenuItem item, MenuItemSpec spec)
    {
        if (!string.Equals(item.Header, spec.Header, StringComparison.Ordinal))
        {
            item.Header = spec.Header;
        }

        if (!ReferenceEquals(item.Command, spec.Command))
        {
            item.Command = spec.Command;
        }

        if (!Equals(item.CommandParameter, spec.CommandParameter))
        {
            item.CommandParameter = spec.CommandParameter;
        }

        // Apply IsEnabled after Command/CommandParameter because setting NativeMenuItem.Command
        // calls CanExecuteChanged() which overwrites IsEnabled via SetCurrentValue.
        if (item.IsEnabled != spec.IsEnabled)
        {
            item.IsEnabled = spec.IsEnabled;
        }

        var gesture = spec.BindNativeGesture && !string.IsNullOrWhiteSpace(spec.InputGestureText)
            ? TryParseNativeMenuGesture(spec.InputGestureText)
            : null;
        if (!Equals(item.Gesture, gesture))
        {
            item.Gesture = gesture;
        }

        var toggleType = spec.IsCheckable ? MenuItemToggleType.CheckBox : MenuItemToggleType.None;
        if (item.ToggleType != toggleType)
        {
            item.ToggleType = toggleType;
        }

        var isChecked = spec.IsCheckable && spec.IsChecked;
        if (item.IsChecked != isChecked)
        {
            item.IsChecked = isChecked;
        }
    }

    internal static KeyGesture? TryParseNativeMenuGesture(string gestureText)
    {
        var parsed = TryParseFirstGesture(gestureText);
        if (parsed is null)
        {
            return null;
        }

        // Never bind unmodified navigation/editing keys (e.g. "Enter", "Num *") as macOS NSMenu
        // keyEquivalents, because Cocoa evaluates them before focused TextBox / overlay inputs.
        if (parsed.KeyModifiers == KeyModifiers.None && parsed.Key is < Key.F1 or > Key.F24)
        {
            return null;
        }

        // Keep standard macOS responder chords (Cmd+C/X/V/A) free so TextBox editing works normally.
        if (parsed.KeyModifiers == KeyModifiers.Meta &&
            parsed.Key is Key.C or Key.X or Key.V or Key.A)
        {
            return null;
        }

        return parsed;
    }

    internal static KeyGesture? TryParseFirstGesture(string gestureText)
    {
        var first = gestureText.Split('/', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)[0];
        var normalized = first
            .Replace("Cmd+", "Meta+", StringComparison.OrdinalIgnoreCase)
            .Replace("Opt+", "Alt+", StringComparison.OrdinalIgnoreCase)
            .Replace("Num *", "Multiply", StringComparison.OrdinalIgnoreCase)
            .Replace("Num +", "Add", StringComparison.OrdinalIgnoreCase)
            .Replace("Num -", "Subtract", StringComparison.OrdinalIgnoreCase);

        var plusIndex = normalized.LastIndexOf('+');
        if (plusIndex >= 0 && plusIndex == normalized.Length - 2 && char.IsAsciiDigit(normalized[^1]))
        {
            normalized = string.Concat(normalized.AsSpan(0, plusIndex + 1), "D", normalized.AsSpan(plusIndex + 1));
        }

        try
        {
            return KeyGesture.Parse(normalized);
        }
        catch
        {
            return null;
        }
    }
}
