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
using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using CrabCommander.UI.Themes;

namespace CrabCommander.UI.Views;

/// <summary>
/// Theme-aware 2D vector animation rendered inside the loading dialog's 16:9 stage:
/// in the foreground, the CrabCommander crab scuttles back and forth carrying a folder tile
/// while a miniature dual-pane file manager UI assembles piece by piece behind him.
/// </summary>
public sealed class CrabAssemblyAnimationControl : Control
{
	private const double VirtualWidth = 448.0;
	private const double VirtualHeight = 252.0;
	private const double AssemblyCycleSeconds = 4.2;
	private const double CrabCycleSeconds = 2.8;

	public static readonly StyledProperty<FileViewTheme?> ViewThemeProperty =
		AvaloniaProperty.Register<CrabAssemblyAnimationControl, FileViewTheme?>(nameof(ViewTheme));

	public static readonly StyledProperty<double?> FixedTimeSecondsProperty =
		AvaloniaProperty.Register<CrabAssemblyAnimationControl, double?>(nameof(FixedTimeSeconds));

	private readonly Stopwatch _stopwatch = new();
	private readonly DispatcherTimer _frameTimer;

	static CrabAssemblyAnimationControl()
	{
		AffectsRender<CrabAssemblyAnimationControl>(ViewThemeProperty, FixedTimeSecondsProperty);
	}

	public CrabAssemblyAnimationControl()
	{
		ClipToBounds = true;
		_frameTimer = new DispatcherTimer(TimeSpan.FromMilliseconds(16), DispatcherPriority.Render, (_, _) =>
		{
			if (FixedTimeSeconds is null)
			{
				InvalidateVisual();
			}
		});
	}

	public FileViewTheme? ViewTheme
	{
		get => GetValue(ViewThemeProperty);
		set => SetValue(ViewThemeProperty, value);
	}

	/// <summary>
	/// Optional deterministic timestamp in seconds. Used by visual tests to inspect exact
	/// keyframes without relying on wall-clock timing.
	/// </summary>
	public double? FixedTimeSeconds
	{
		get => GetValue(FixedTimeSecondsProperty);
		set => SetValue(FixedTimeSecondsProperty, value);
	}

	protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
	{
		base.OnAttachedToVisualTree(e);
		if (FixedTimeSeconds is null)
		{
			_stopwatch.Start();
			_frameTimer.Start();
		}
	}

	protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
	{
		_frameTimer.Stop();
		_stopwatch.Stop();
		base.OnDetachedFromVisualTree(e);
	}

	public override void Render(DrawingContext context)
	{
		base.Render(context);
		if (Bounds.Width <= 0 || Bounds.Height <= 0)
		{
			return;
		}

		var totalSeconds = FixedTimeSeconds ?? _stopwatch.Elapsed.TotalSeconds;
		var assemblyTime = totalSeconds % AssemblyCycleSeconds;
		if (assemblyTime < 0)
		{
			assemblyTime += AssemblyCycleSeconds;
		}

		var scaleX = Bounds.Width / VirtualWidth;
		var scaleY = Bounds.Height / VirtualHeight;
		using var _ = context.PushTransform(Matrix.CreateScale(scaleX, scaleY));

		var palette = StagePalette.FromTheme(ViewTheme ?? FileViewTheme.Default);
		DrawBlueprintBackdrop(context, palette);
		DrawAssemblingDualPaneWindow(context, palette, assemblyTime);
		DrawScuttlingCrab(context, palette, totalSeconds, assemblyTime);
	}

	private static void DrawBlueprintBackdrop(DrawingContext context, StagePalette palette)
	{
		var gridPen = new Pen(new SolidColorBrush(WithAlpha(palette.InactiveFg, palette.IsDark ? (byte)18 : (byte)16)), 1);
		for (var x = 28.0; x < VirtualWidth; x += 28.0)
		{
			context.DrawLine(gridPen, new Point(x, 0), new Point(x, VirtualHeight));
		}

		for (var y = 28.0; y < VirtualHeight; y += 28.0)
		{
			context.DrawLine(gridPen, new Point(0, y), new Point(VirtualWidth, y));
		}

		// Subtle horizon / track line under the crab's feet.
		var floorPen = new Pen(new SolidColorBrush(WithAlpha(palette.CursorOutline, 0x38)), 1.5);
		context.DrawLine(floorPen, new Point(44, 229), new Point(404, 229));
	}

	private static void DrawAssemblingDualPaneWindow(DrawingContext context, StagePalette palette, double t)
	{
		var loopFade = 1.0 - WindowProgress(t, 3.60, 4.12);
		if (loopFade <= 0.01)
		{
			return;
		}

		var frameP = EaseOutBack(WindowProgress(t, 0.00, 0.40));
		if (frameP <= 0.005)
		{
			return;
		}

		using var fadeScope = context.PushOpacity(loopFade);

		var winY = 16.0 - (1.0 - frameP) * 14.0;
		var windowRect = new Rect(68, winY, 312, 174);
		var frameOpacity = Math.Clamp(WindowProgress(t, 0.00, 0.24), 0.0, 1.0);

		using (context.PushOpacity(frameOpacity))
		{
			// Drop shadow beneath the assembling dual-pane shell.
			var shadowBrush = new SolidColorBrush(WithAlpha(Colors.Black, palette.IsDark ? (byte)70 : (byte)28));
			context.DrawRectangle(shadowBrush, null, new RoundedRect(
				new Rect(windowRect.X + 2, windowRect.Y + 4, windowRect.Width, windowRect.Height), 7));

			// Window surface & outer border.
			var frameBrush = new SolidColorBrush(palette.ActiveBg);
			var framePen = new Pen(new SolidColorBrush(WithAlpha(palette.CursorOutline, 0x90)), 1.5);
			context.DrawRectangle(frameBrush, framePen, new RoundedRect(windowRect, 6));

			// Titlebar strip.
			var titleRect = new Rect(windowRect.X, windowRect.Y, windowRect.Width, 16);
			var titleBrush = new SolidColorBrush(palette.InactiveBg);
			context.DrawRectangle(titleBrush, null, new RoundedRect(titleRect, 6, 6, 0, 0));
			context.DrawLine(
				new Pen(new SolidColorBrush(WithAlpha(palette.InactiveFg, 0x45)), 1),
				new Point(windowRect.X, windowRect.Y + 16),
				new Point(windowRect.Right, windowRect.Y + 16));

			// Window dots.
			var dotY = windowRect.Y + 8;
			context.DrawEllipse(new SolidColorBrush(Color.Parse("#FF5F56")), null, new Point(windowRect.X + 10, dotY), 2.5, 2.5);
			context.DrawEllipse(new SolidColorBrush(Color.Parse("#FFBD2E")), null, new Point(windowRect.X + 19, dotY), 2.5, 2.5);
			context.DrawEllipse(new SolidColorBrush(Color.Parse("#27C93F")), null, new Point(windowRect.X + 28, dotY), 2.5, 2.5);

			// Mini window title pill.
			context.DrawRectangle(
				new SolidColorBrush(WithAlpha(palette.InactiveFg, 0x55)),
				null,
				new RoundedRect(new Rect(windowRect.X + 126, windowRect.Y + 5.5, 60, 5), 2.5));
		}

		// Clip inner content cleanly to window interior.
		using (context.PushClip(new RoundedRect(windowRect, 6)))
		{
			var leftX = windowRect.X + 6;
			var paneWidth = 147.0;
			var rightX = windowRect.X + 159;

			// 2. Tabs strip (Left & Right)
			var tabP = EaseOutCubic(WindowProgress(t, 0.24, 0.62));
			if (tabP > 0.01)
			{
				DrawMiniTabStrip(context, palette, leftX, windowRect.Y + 19, paneWidth, activeFirst: true, slideOffset: -(1.0 - tabP) * 16.0, opacity: tabP);
				DrawMiniTabStrip(context, palette, rightX, windowRect.Y + 19, paneWidth, activeFirst: false, slideOffset: (1.0 - tabP) * 16.0, opacity: tabP);
			}

			// 3. Center split divider & sticky column headers
			var chromeP = EaseOutCubic(WindowProgress(t, 0.46, 0.84));
			if (chromeP > 0.01)
			{
				using var _chromeOp = context.PushOpacity(chromeP);
				var dividerPen = new Pen(new SolidColorBrush(WithAlpha(palette.InactiveFg, 0x55)), 1);
				var divTop = windowRect.Y + 18;
				var divBottom = divTop + 132 * chromeP;
				context.DrawLine(dividerPen, new Point(windowRect.X + 156, divTop), new Point(windowRect.X + 156, divBottom));

				DrawMiniHeaderBar(context, palette, leftX, windowRect.Y + 34, paneWidth);
				DrawMiniHeaderBar(context, palette, rightX, windowRect.Y + 34, paneWidth);
			}

			// 4. Left pane rows (staggered slide-in from left)
			var leftRows = new (double NameWidth, double SizeWidth, Color IconColor, bool Selected)[]
			{
				(54, 16, palette.DirectoryColor, false),
				(72, 22, palette.CodeColor, true),
				(46, 18, palette.ImageColor, false),
				(64, 24, palette.DocumentColor, false),
				(50, 14, palette.ArchiveColor, false),
			};
			DrawAssemblingRows(context, palette, leftRows, leftX, windowRect.Y + 49, paneWidth, t, startAt: 0.68, stagger: 0.16, fromLeft: true);

			// 5. Right pane rows (staggered slide-in from right)
			var rightRows = new (double NameWidth, double SizeWidth, Color IconColor, bool Selected)[]
			{
				(58, 18, palette.DirectoryColor, false),
				(44, 16, palette.DocumentColor, false),
				(68, 22, palette.CodeColor, false),
				(52, 20, palette.ImageColor, false),
				(40, 14, palette.ArchiveColor, false),
			};
			DrawAssemblingRows(context, palette, rightRows, rightX, windowRect.Y + 49, paneWidth, t, startAt: 1.32, stagger: 0.16, fromLeft: false);

			// 6. Bottom F-key strip (F3..F8 mini buttons)
			var fKeyP = EaseOutBack(WindowProgress(t, 2.08, 2.58));
			if (fKeyP > 0.01)
			{
				var barOpacity = Math.Clamp(WindowProgress(t, 2.08, 2.34), 0.0, 1.0);
				using var _fOp = context.PushOpacity(barOpacity);
				var fY = windowRect.Y + 155 + (1.0 - fKeyP) * 12.0;
				var btnBrush = new SolidColorBrush(palette.InactiveBg);
				var btnPen = new Pen(new SolidColorBrush(WithAlpha(palette.InactiveFg, 0x55)), 0.8);
				var labelBrush = new SolidColorBrush(WithAlpha(palette.ActiveFg, 0x80));
				var btnW = 47.0;
				for (var i = 0; i < 6; i++)
				{
					var bx = windowRect.X + 7 + i * 50.0;
					context.DrawRectangle(btnBrush, btnPen, new RoundedRect(new Rect(bx, fY, btnW, 13), 2.5));
					context.DrawRectangle(labelBrush, null, new RoundedRect(new Rect(bx + 10, fY + 4.5, 27, 4), 2));
				}
			}

			// 7. Completion shimmer sweep across assembled window
			var shimmerP = WindowProgress(t, 2.65, 3.25);
			if (shimmerP > 0.0 && shimmerP < 1.0)
			{
				var sweepX = windowRect.X - 60 + (windowRect.Width + 120) * shimmerP;
				var shimmer = new StreamGeometry();
				using (var gc = shimmer.Open())
				{
					gc.BeginFigure(new Point(sweepX, windowRect.Y), true);
					gc.LineTo(new Point(sweepX + 34, windowRect.Y));
					gc.LineTo(new Point(sweepX - 18, windowRect.Bottom));
					gc.LineTo(new Point(sweepX - 52, windowRect.Bottom));
					gc.EndFigure(true);
				}

				context.DrawGeometry(new SolidColorBrush(WithAlpha(Colors.White, palette.IsDark ? (byte)22 : (byte)55)), null, shimmer);
			}
		}
	}

	private static void DrawMiniTabStrip(
		DrawingContext context,
		StagePalette palette,
		double x,
		double y,
		double width,
		bool activeFirst,
		double slideOffset,
		double opacity)
	{
		using var _op = context.PushOpacity(opacity);
		var drawX = x + slideOffset;
		var inactiveTab = new SolidColorBrush(palette.InactiveBg);
		var activeTab = new SolidColorBrush(WithAlpha(palette.CursorBg, palette.IsDark ? (byte)220 : (byte)255));
		var border = new Pen(new SolidColorBrush(WithAlpha(palette.InactiveFg, 0x50)), 0.8);
		var accent = new SolidColorBrush(palette.CursorOutline);

		for (var i = 0; i < 2; i++)
		{
			var isActive = activeFirst ? i == 0 : i == 1;
			var tx = drawX + i * 50;
			var tabRect = new Rect(tx, y, 47, 13);
			context.DrawRectangle(isActive ? activeTab : inactiveTab, border, new RoundedRect(tabRect, 3, 3, 0, 0));
			if (isActive)
			{
				context.DrawRectangle(accent, null, new Rect(tx + 1, y, 45, 2));
			}

			context.DrawRectangle(
				new SolidColorBrush(WithAlpha(isActive ? palette.ActiveFg : palette.InactiveFg, 0xA0)),
				null,
				new RoundedRect(new Rect(tx + 7, y + 5, 28, 3.5), 1.75));
		}

		context.DrawLine(border, new Point(x, y + 13), new Point(x + width, y + 13));
	}

	private static void DrawMiniHeaderBar(DrawingContext context, StagePalette palette, double x, double y, double width)
	{
		context.DrawRectangle(
			new SolidColorBrush(WithAlpha(palette.InactiveBg, 0xC8)),
			null,
			new Rect(x, y, width, 12));
		var pill = new SolidColorBrush(WithAlpha(palette.InactiveFg, 0xAA));
		context.DrawRectangle(pill, null, new RoundedRect(new Rect(x + 6, y + 4, 28, 4), 2));
		context.DrawRectangle(pill, null, new RoundedRect(new Rect(x + width - 54, y + 4, 18, 4), 2));
		context.DrawRectangle(pill, null, new RoundedRect(new Rect(x + width - 26, y + 4, 20, 4), 2));
		// Small sort triangle beside Name header.
		context.DrawRectangle(new SolidColorBrush(palette.CursorOutline), null, new RoundedRect(new Rect(x + 37, y + 4.5, 4, 3), 1));
	}

	private static void DrawAssemblingRows(
		DrawingContext context,
		StagePalette palette,
		(double NameWidth, double SizeWidth, Color IconColor, bool Selected)[] rows,
		double x,
		double startY,
		double width,
		double t,
		double startAt,
		double stagger,
		bool fromLeft)
	{
		for (var i = 0; i < rows.Length; i++)
		{
			var rowStart = startAt + i * stagger;
			var p = EaseOutCubic(WindowProgress(t, rowStart, rowStart + 0.28));
			if (p <= 0.01)
			{
				continue;
			}

			var row = rows[i];
			var ry = startY + i * 20.0;
			var slide = (fromLeft ? -22.0 : 22.0) * (1.0 - p);
			var rx = x + slide;

			using var _op = context.PushOpacity(p);

			if (row.Selected)
			{
				context.DrawRectangle(
					new SolidColorBrush(palette.CursorBg),
					new Pen(new SolidColorBrush(palette.CursorOutline), 1),
					new RoundedRect(new Rect(rx, ry, width, 17), 3));
			}
			else if (i % 2 == 1)
			{
				context.DrawRectangle(
					new SolidColorBrush(WithAlpha(palette.InactiveBg, 0x55)),
					null,
					new RoundedRect(new Rect(rx, ry, width, 17), 3));
			}

			// File-type icon square
			context.DrawRectangle(
				new SolidColorBrush(row.IconColor),
				null,
				new RoundedRect(new Rect(rx + 6, ry + 4.5, 8, 8), 2));

			// Filename bar
			context.DrawRectangle(
				new SolidColorBrush(WithAlpha(palette.ActiveFg, row.Selected ? (byte)245 : (byte)195)),
				null,
				new RoundedRect(new Rect(rx + 19, ry + 6.5, row.NameWidth, 4), 2));

			// Size / date bars
			context.DrawRectangle(
				new SolidColorBrush(WithAlpha(palette.InactiveFg, 0xB5)),
				null,
				new RoundedRect(new Rect(rx + width - row.SizeWidth - 6, ry + 6.5, row.SizeWidth, 4), 2));
		}
	}

	private static void DrawScuttlingCrab(DrawingContext context, StagePalette palette, double totalSeconds, double assemblyTime)
	{
		// Traverse back and forth smoothly across [106, 342] over CrabCycleSeconds (2.8s).
		var omega = 2.0 * Math.PI / CrabCycleSeconds;
		var phase = omega * totalSeconds;
		var x = 224.0 - 118.0 * Math.Cos(phase);
		var velocity = 118.0 * omega * Math.Sin(phase);
		var dir = velocity >= 0 ? 1.0 : -1.0;

		var stride = totalSeconds * 18.0;
		var bounce = Math.Abs(Math.Sin(stride)) * 3.0;
		var rockRadians = Math.Sin(stride) * (5.5 * Math.PI / 180.0);
		var crabCenterY = 209.0 - bounce;

		// Soft floor shadow tracks crab X and shrinks slightly when jumping/stepping.
		var shadowRadiusX = 24.0 - bounce * 1.1;
		var shadowBrush = new SolidColorBrush(WithAlpha(Colors.Black, palette.IsDark ? (byte)95 : (byte)42));
		context.DrawEllipse(shadowBrush, null, new Point(x, 229.5), shadowRadiusX, 4.2);

		// Tiny trailing dust puffs opposite to travel direction.
		DrawDustPuffs(context, palette, x, dir, stride);

		var shellColor = Color.Parse("#E84C3D");
		var shellDark = Color.Parse("#B52D20");
		var shellHighlight = Color.Parse("#FF8B78");
		var clawColor = Color.Parse("#F05A4B");

		var shellBrush = new SolidColorBrush(shellColor);
		var shellOutlinePen = new Pen(new SolidColorBrush(shellDark), 1.6);
		var legPen = new Pen(new SolidColorBrush(shellDark), 2.5, lineCap: PenLineCap.Round);
		var armPen = new Pen(new SolidColorBrush(shellDark), 2.6, lineCap: PenLineCap.Round);

		var transform =
			Matrix.CreateRotation(rockRadians) *
			Matrix.CreateTranslation(x, crabCenterY);

		using var _crabTransform = context.PushTransform(transform);

		// 6 articulated legs (3 left, 3 right) alternating diagonal tripod gait.
		var legSpecs = new (double RootX, double KneeX, double FootX, double PhaseOffset)[]
		{
			(-14, -24, -29, 0.0),
			(-16, -27, -33, Math.PI),
			(-12, -23, -27, 0.4),
			(14, 24, 29, Math.PI),
			(16, 27, 33, 0.0),
			(12, 23, 27, Math.PI + 0.4),
		};

		for (var i = 0; i < legSpecs.Length; i++)
		{
			var leg = legSpecs[i];
			var s = Math.Sin(stride + leg.PhaseOffset);
			var lift = Math.Max(0.0, s) * 4.2;
			var swing = Math.Cos(stride + leg.PhaseOffset) * 2.5;
			var rootY = 4.0 + (i % 3) * 2.6;
			var kneeY = rootY + 4.5 - lift * 0.5;
			var footY = 17.5 - lift + bounce * 0.35;

			var legGeo = new StreamGeometry();
			using (var gc = legGeo.Open())
			{
				gc.BeginFigure(new Point(leg.RootX, rootY), false);
				gc.LineTo(new Point(leg.KneeX + swing * 0.4, kneeY));
				gc.LineTo(new Point(leg.FootX + swing, footY));
				gc.EndFigure(false);
			}

			context.DrawGeometry(null, legPen, legGeo);
		}

		// Left and right pincer arms + animated snipping claws.
		var snip = (0.5 + 0.5 * Math.Sin(totalSeconds * 9.5)) * 0.38;
		DrawClawArm(context, armPen, new SolidColorBrush(clawColor), shellOutlinePen, side: -1, snip);
		DrawClawArm(context, armPen, new SolidColorBrush(clawColor), shellOutlinePen, side: 1, snip);

		// While the dual-pane UI is actively assembling (first ~2.6s), the leading claw holds a tiny golden folder tile!
		if (assemblyTime < 2.65)
		{
			var carryX = dir * 24.0;
			var carryY = -17.0 + Math.Sin(totalSeconds * 11.0) * 1.2;
			var folderBrush = new SolidColorBrush(palette.DirectoryColor);
			var folderPen = new Pen(new SolidColorBrush(Color.Parse("#B37B00")), 1.0);
			context.DrawRectangle(folderBrush, folderPen, new RoundedRect(new Rect(carryX - 6, carryY - 4, 12, 9), 2));
			context.DrawRectangle(folderBrush, null, new RoundedRect(new Rect(carryX - 5.5, carryY - 6, 5.5, 3), 1));
		}

		// Main coral-red shell body.
		context.DrawEllipse(shellBrush, shellOutlinePen, new Point(0, 1.5), 18.5, 12.0);

		// Top glossy highlight arc.
		context.DrawEllipse(
			new SolidColorBrush(WithAlpha(shellHighlight, 0x99)),
			null,
			new Point(-4, -3.5),
			8.5,
			3.2);

		// Subtle smile.
		var smileGeo = new StreamGeometry();
		using (var gc = smileGeo.Open())
		{
			gc.BeginFigure(new Point(-5, 4.5), false);
			gc.QuadraticBezierTo(new Point(0, 7.8), new Point(5, 4.5));
			gc.EndFigure(false);
		}
		context.DrawGeometry(null, new Pen(new SolidColorBrush(shellDark), 1.4, lineCap: PenLineCap.Round), smileGeo);

		// Two eye stalks + eyes looking toward travel direction, with an occasional quick blink.
		var blinkWindow = totalSeconds % 2.6;
		var isBlinking = blinkWindow > 2.48;
		var gazeShift = dir * 1.3;

		foreach (var side in new[] { -1.0, 1.0 })
		{
			var stalkX = side * 6.5;
			context.DrawLine(new Pen(new SolidColorBrush(shellDark), 2.4, lineCap: PenLineCap.Round),
				new Point(stalkX, -8.0),
				new Point(stalkX + side * 1.5, -13.5));

			var eyeCenter = new Point(stalkX + side * 1.5, -15.5);
			if (isBlinking)
			{
				context.DrawLine(new Pen(new SolidColorBrush(shellDark), 1.8, lineCap: PenLineCap.Round),
					new Point(eyeCenter.X - 3.5, eyeCenter.Y),
					new Point(eyeCenter.X + 3.5, eyeCenter.Y));
			}
			else
			{
				context.DrawEllipse(Brushes.White, new Pen(new SolidColorBrush(shellDark), 1.2), eyeCenter, 4.3, 4.3);
				context.DrawEllipse(
					new SolidColorBrush(Color.Parse("#181C24")),
					null,
					new Point(eyeCenter.X + gazeShift, eyeCenter.Y),
					2.0,
					2.1);
				context.DrawEllipse(
					Brushes.White,
					null,
					new Point(eyeCenter.X + gazeShift - 0.7, eyeCenter.Y - 0.8),
					0.8,
					0.8);
			}
		}
	}

	private static void DrawClawArm(
		DrawingContext context,
		Pen armPen,
		IBrush clawBrush,
		Pen outlinePen,
		double side,
		double snipAngle)
	{
		var armGeo = new StreamGeometry();
		using (var gc = armGeo.Open())
		{
			gc.BeginFigure(new Point(side * 14, -2), false);
			gc.QuadraticBezierTo(new Point(side * 23, -8), new Point(side * 22, -16));
			gc.EndFigure(false);
		}
		context.DrawGeometry(null, armPen, armGeo);

		// Two pincer halves opening/closing slightly around claw pivot.
		var pivot = new Point(side * 22, -17);
		var upperSweep = -0.35 - snipAngle;
		var lowerSweep = 0.35 + snipAngle;

		DrawPincerHalf(context, clawBrush, outlinePen, pivot, side, upperSweep, topHalf: true);
		DrawPincerHalf(context, clawBrush, outlinePen, pivot, side, lowerSweep, topHalf: false);
	}

	private static void DrawPincerHalf(
		DrawingContext context,
		IBrush fill,
		Pen outline,
		Point pivot,
		double side,
		double angle,
		bool topHalf)
	{
		var t = Matrix.CreateRotation(side * angle) * Matrix.CreateTranslation(pivot.X, pivot.Y);
		using var _ = context.PushTransform(t);

		var clawGeo = new StreamGeometry();
		using (var gc = clawGeo.Open())
		{
			gc.BeginFigure(new Point(0, 0), true);
			if (topHalf)
			{
				gc.QuadraticBezierTo(new Point(side * 4, -8), new Point(side * 9, -4));
				gc.QuadraticBezierTo(new Point(side * 4, -2), new Point(0, 0));
			}
			else
			{
				gc.QuadraticBezierTo(new Point(side * 5, 6), new Point(side * 9, 1.5));
				gc.QuadraticBezierTo(new Point(side * 4, 0.5), new Point(0, 0));
			}
			gc.EndFigure(true);
		}

		context.DrawGeometry(fill, outline, clawGeo);
	}

	private static void DrawDustPuffs(DrawingContext context, StagePalette palette, double crabX, double dir, double stride)
	{
		var puffBaseColor = palette.IsDark ? Colors.White : palette.InactiveFg;
		for (var i = 0; i < 3; i++)
		{
			var life = ((stride * 0.22) + i * 0.33) % 1.0;
			var px = crabX - dir * (22.0 + life * 26.0);
			var py = 225.0 - life * 7.0;
			var radius = 2.8 * (1.0 - life * 0.45);
			var alpha = (byte)Math.Clamp((int)((1.0 - life) * (palette.IsDark ? 75 : 55)), 0, 255);
			context.DrawEllipse(new SolidColorBrush(WithAlpha(puffBaseColor, alpha)), null, new Point(px, py), radius, radius * 0.75);
		}
	}

	private static double WindowProgress(double t, double start, double end) =>
		Math.Clamp((t - start) / Math.Max(0.0001, end - start), 0.0, 1.0);

	private static double EaseOutCubic(double u)
	{
		var inv = 1.0 - u;
		return 1.0 - inv * inv * inv;
	}

	private static double EaseOutBack(double u)
	{
		const double c1 = 1.70158;
		const double c3 = c1 + 1.0;
		var x = u - 1.0;
		return 1.0 + c3 * x * x * x + c1 * x * x;
	}

	private static Color WithAlpha(Color c, byte alpha) => Color.FromArgb(alpha, c.R, c.G, c.B);

	private sealed record StagePalette(
		Color ActiveBg,
		Color InactiveBg,
		Color ActiveFg,
		Color InactiveFg,
		Color CursorBg,
		Color CursorOutline,
		Color DirectoryColor,
		Color CodeColor,
		Color ImageColor,
		Color DocumentColor,
		Color ArchiveColor,
		bool IsDark)
	{
		public static StagePalette FromTheme(FileViewTheme theme)
		{
			var activeBg = ParseColor(theme.ActiveBackground, Colors.White);
			var inactiveBg = ParseColor(theme.InactiveBackground, Color.Parse("#D3D3D3"));
			var activeFg = ParseColor(theme.ActiveForeground, Colors.Black);
			var inactiveFg = ParseColor(theme.InactiveForeground, Color.Parse("#525252"));
			var cursorBg = ParseColor(theme.CursorBackground, Color.Parse("#B8E4FA"));
			var cursorOutline = ParseColor(theme.CursorOutline, Color.Parse("#005A8D"));
			var isDark = (0.2126 * activeBg.R + 0.7152 * activeBg.G + 0.0722 * activeBg.B) / 255.0 < 0.5;

			return new StagePalette(
				activeBg,
				inactiveBg,
				activeFg,
				inactiveFg,
				cursorBg,
				cursorOutline,
				PickIcon(theme.Icons, "Directory", isDark ? "#FFD166" : "#E09F1F"),
				PickIcon(theme.Icons, "Code", isDark ? "#9FA8DA" : "#5C6BC0"),
				PickIcon(theme.Icons, "Image", isDark ? "#6FCF97" : "#2E8B57"),
				PickIcon(theme.Icons, "Document", isDark ? "#82B1FF" : "#1E88E5"),
				PickIcon(theme.Icons, "Archive", isDark ? "#C9A66B" : "#A67C52"),
				isDark);
		}

		private static Color PickIcon(Dictionary<string, string>? icons, string key, string fallbackHex) =>
			icons is not null && icons.TryGetValue(key, out var hex) && Color.TryParse(hex, out var parsed)
				? parsed
				: Color.Parse(fallbackHex);

		private static Color ParseColor(string? value, Color fallback) =>
			Color.TryParse(value, out var parsed) ? parsed : fallback;
	}
}
