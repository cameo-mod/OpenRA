#region Copyright & License Information
/*
 * Copyright (c) The OpenRA Developers and Contributors
 * This file is part of OpenRA, which is free software. It is made
 * available to you under the terms of the GNU General Public License
 * as published by the Free Software Foundation, either version 3 of
 * the License, or (at your option) any later version. For more
 * information, see COPYING.
 */
#endregion

using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using OpenRA.Graphics;
using OpenRA.Network;
using OpenRA.Server;
using OpenRA.Support;
using OpenRA.Widgets;

namespace OpenRA
{
	/// <summary>Opt in to displaying a menu independently of the first game world.</summary>
	public interface IStartupMenu
	{
		bool SplashComplete { get; }
		void DrawMenuBackground(Renderer renderer);
		void StartMenuMusic(Ruleset rules);
		void EndMenuMusic();
	}

	public enum MenuLoadStage { Maps, Music, Scenery }

	public enum MenuRequest
	{
		WhenReady,
		Panel,
		LeaveMenu
	}

	public static partial class Game
	{
		sealed class MenuStartup : IInputHandler
		{
			readonly DefaultInputHandler input = new(null);

			public IStartupMenu Screen;
			public Widget Root;
			public Action Pending;
			public Action AfterFrame;
			public MenuRequest Request;
			public bool MusicReady;
			public bool ShowShellmap;
			public MenuLoadStage Stage;
			public long NextFrame;
			public bool Presented;
			public bool Drawing;
			public bool CatalogReady;
			public Thread CatalogThread;
			public CancellationTokenSource ShellmapRules;
			public long LastInput;

			public void ModifierKeys(Modifiers mods) => input.ModifierKeys(mods);

			public void OnKeyInput(KeyInput key)
			{
				LastInput = RunTime;
				input.OnKeyInput(key);
			}

			public void OnTextInput(string text)
			{
				LastInput = RunTime;
				input.OnTextInput(text);
			}

			public void OnMouseInput(MouseInput mouse)
			{
				if (mouse.Event != MouseInputEvent.Move || mouse.Location != Viewport.LastMousePos)
					LastInput = RunTime;

				input.OnMouseInput(mouse);
			}
		}

		static MenuStartup startup;
		static bool deferCatalog;
		static bool startupMenuPresented;

		/// <summary>The world behind the menu, absent for standalone menus.</summary>
		public static World MenuWorld => MenuRenderer?.World;
		public static WorldRenderer MenuRenderer => MenuLoading ? null : worldRenderer;
		public static Widget LoadingMenuRoot => startup?.Root;
		public static bool MenuLoading => startup != null;
		internal static bool StartupCancelled => startup != null && state != RunStatus.Running;
		public static bool LoadingCatalog => startup is { CatalogReady: false };
		public static MenuLoadStage MenuStage => startup?.Stage ?? MenuLoadStage.Maps;
		public static bool PreparingShellmap => startup is { ShowShellmap: true };
		public static bool MenuActionPending => startup?.Pending != null;
		internal static bool LeavingStartupMenu => startup is { Request: MenuRequest.LeaveMenu, Pending: not null };

		/// <summary>Called by a local skirmish lobby after a server update or just before play.</summary>
		public static void RememberLocalSkirmish(OrderManager manager, bool playing)
		{
			if (ModData.LocalHistory == null || manager != OrderManager || server is not { Type: ServerType.Skirmish } local ||
				manager.LocalClient is not { IsAdmin: true, IsInvalid: false })
				return;

			var info = manager.LobbyInfo;
			if (info.GlobalSettings.MapStatus.HasFlag(Session.MapStatus.Playable))
				ModData.LocalHistory.RememberSkirmish(info, playing, Settings.Game.OfferCrashRecovery);

			// Only the exact validated lobby may start automatically. Cancel permanently on any
			// difference, including a user switching away from a map that was still being validated.
			if (local.PendingRematch is not { } request)
				return;

			var unchanged = !playing && local.SkirmishRestored && request.Matches(info);
			if (unchanged && info.GlobalSettings.MapStatus is Session.MapStatus.Unknown or Session.MapStatus.Validating)
				return;

			local.PendingRematch = null;
			if (unchanged && info.GlobalSettings.MapStatus == Session.MapStatus.Playable)
				manager.IssueOrder(Order.Command("startgame"));
		}

		/// <summary>Resume game navigation once the files required for it are ready.</summary>
		public static void WhenMenuReady(Action action, MenuRequest request = MenuRequest.WhenReady)
		{
			if (startup == null)
			{
				action();
				return;
			}

			startup.Pending = action;
			startup.Request = request;
			if (request == MenuRequest.LeaveMenu)
				startup.ShellmapRules?.Cancel();
			TryOpenMenuPanel();
		}

		internal static void PrepareMenuMusic(Ruleset rules)
		{
			startup.Screen.StartMenuMusic(rules);
			startup.MusicReady = true;
			TryOpenMenuPanel();
		}

		static void TryOpenMenuPanel()
		{
			if (startup is not { MusicReady: true, Request: MenuRequest.Panel, Pending: { } open })
				return;

			startup.Pending = null;
			open();
		}

		/// <summary>Apply layout changes outside input dispatch without advancing simulation callbacks.</summary>
		public static void AfterMenuFrame(Action action)
		{
			if (startup == null)
				RunAfterTick(action);
			else
				startup.AfterFrame += action;
		}

		public static void CancelMenuAction()
		{
			if (startup != null)
				startup.Pending = null;
		}

		static bool CanOpenStartupMenu(Arguments args)
		{
			if (ModData.LoadScreen is not IStartupMenu)
				return false;

			// Direct launch arguments keep the existing synchronous catalog and dispatch order.
			var launch = new LaunchArguments(args);
			return string.IsNullOrEmpty(launch.Map) && string.IsNullOrEmpty(launch.Replay) &&
				string.IsNullOrEmpty(launch.URI) && string.IsNullOrEmpty(launch.Connect) &&
				string.IsNullOrEmpty(launch.Benchmark);
		}

		static void LoadCatalog()
		{
			try
			{
				using (new PerfTimer("LoadMaps"))
					ModData.MapCache.LoadMaps(ModData);
			}
			catch (OperationCanceledException) when (StartupCancelled) { }
		}

		// The first map can spend seconds constructing the entire default ruleset. Only the
		// dedicated catalog worker may unwind it, and only when we are exiting the client.
		internal static void CheckCatalogCancellation()
		{
			if (StartupCancelled && startup?.CatalogThread == Thread.CurrentThread)
				throw new OperationCanceledException();
		}

		// The loader has sole use of the catalog until it returns. UI, input, audio and
		// renderer operations stay on the main thread. A request never joins a server here.
		static void PrepareInBackground(Action load)
		{
			var task = Task.Factory.StartNew(() =>
			{
				try
				{
					Thread.CurrentThread.Priority = ThreadPriority.BelowNormal;
				}
				catch (Exception ex) when (ex is PlatformNotSupportedException or ThreadStateException or System.Security.SecurityException)
				{
					// Priority is a scheduling hint. Keep loading on platforms that cannot set it.
					Log.Write("debug", "Startup catalog worker is using normal thread priority.");
				}

				startup.CatalogThread = Thread.CurrentThread;
				try
				{
					load();
				}
				finally
				{
					startup.CatalogThread = null;
				}
			}, CancellationToken.None, TaskCreationOptions.LongRunning, TaskScheduler.Default);
			try
			{
				while (!task.IsCompleted)
				{
					PumpStartupMenu();
					Thread.Sleep(8);
				}
			}
			finally
			{
				task.GetAwaiter().GetResult();
			}
		}

		static void LoadStartupMenu(IStartupMenu screen, Widget existingMenu = null)
		{
			var initial = deferCatalog;
			deferCatalog = false;
			worldRenderer?.Dispose();
			worldRenderer = null;
			if (!initial && existingMenu == null)
			{
				screen.EndMenuMusic();
				Ui.ResetAll();
				ModData.InitializeLoaders(ModData.DefaultFileSystem);
			}

			// A preference changed during startup applies the next time the menu is loaded.
			var menu = new MenuStartup { Screen = screen, ShowShellmap = Settings.Game.ShowShellmap, CatalogReady = !initial };
			startup = menu;
			try
			{
				menu.Root = existingMenu ?? LoadWidget(null, "MAINMENU", Ui.Root, []);
				if (initial)
					Renderer.Window.ShowDefaultCursor();
				else
					Cursor.SetCursor(ChromeMetrics.Get<string>("DefaultCursor"));
				PumpStartupMenu();

				if (initial)
				{
					if (ModData.StartupCache is { Enabled: true } store)
						ModData.StartupRules = new StartupRules(store, ModData.Manifest.Rules);
					PrepareInBackground(LoadCatalog);
					if (StartupCancelled)
						return;

					menu.CatalogReady = true;
					Cursor = new CursorManager(ModData);
					Cursor.SetCursor(ChromeMetrics.Get<string>("DefaultCursor"));
					Log.Write("debug", $"Startup.CatalogReady {RunTime} ms");
				}

				while (!StartupCancelled)
				{
					if (menu.ShowShellmap && !LeavingStartupMenu)
					{
						menu.Stage = MenuLoadStage.Scenery;
						using var preparation = new CancellationTokenSource();
						menu.ShellmapRules = preparation;
						try
						{
							StartShellmap();
						}
						catch (OperationCanceledException ex) when (preparation.IsCancellationRequested && ex.CancellationToken == preparation.Token)
						{
							// No world or loaders own the map yet. Recheck the user's latest
							// choice before loading default music or retrying the scene.
							Log.Write("debug", $"Startup.ShellmapRulesInterrupted {RunTime} ms");
							continue;
						}
						finally
						{
							menu.ShellmapRules = null;
						}

						if (!StartupCancelled)
						{
							var ready = worldRenderer != null ? "ShellmapReady" : "StandaloneMenuReady";
							Log.Write("debug", $"Startup.{ready} {RunTime} ms");
						}

						break;
					}

					menu.Stage = MenuLoadStage.Music;
					var rules = ModData.DefaultRules;
					foreach (var song in rules.Music.Values)
					{
						if (StartupCancelled)
							return;

						song.Load(ModData.DefaultFileSystem);
						PumpStartupMenu();
					}

					// Cancel, Back or a replacement request can invalidate the decision to skip the scene.
					if (menu.ShowShellmap && !LeavingStartupMenu)
						continue;

					if (StartupCancelled)
						return;

					PrepareMenuMusic(rules);
					OnShellmapLoaded();
					Log.Write("debug", $"Startup.StandaloneMenuReady {RunTime} ms");
					break;
				}
			}
			finally
			{
				ModData.StartupRules = null;
				startup = null;
			}

			if (ModData.StartupCache is { } cache)
				Log.Write("debug", $"Startup.Cache {cache.Summary}");

			if (state == RunStatus.Running && menu.Pending != null)
				RunAfterTick(menu.Pending);
		}

		// The first world tick and render can occupy the UI thread for several frames.
		// Continue dispatching input until the player pauses. Never stall an explicit
		// request or allow continuous pointer motion to postpone the handoff indefinitely.
		static void WaitForMenuIdle()
		{
			var menu = startup;
			var start = RunTime;
			menu.NextFrame = 0;
			PumpStartupMenu();
			while (!StartupCancelled && menu.Pending == null && RunTime - start < 2000 &&
				(RunTime - menu.LastInput < 350 || Ui.MouseFocusWidget != null))
			{
				Thread.Sleep(8);
				PumpStartupMenu();
			}

			if (RunTime - start > 32)
				Log.Write("debug", $"Startup.ShellmapIdleWait {RunTime - start} ms");
		}

		/// <summary>Attach scenery to the current menu without losing its navigation or text fields.</summary>
		public static void ResumeMenuBackground(Widget menu)
		{
			if (MenuLoading || worldRenderer != null || !Settings.Game.ShowShellmap || ModData.LoadScreen is not IStartupMenu screen)
				return;

			RunAfterTick(() =>
			{
				if (worldRenderer == null && state == RunStatus.Running && Ui.CurrentWindow() == null &&
					Ui.Root.Children.Contains(menu) && Settings.Game.ShowShellmap)
					LoadStartupMenu(screen, menu);
			});
		}

		// Preserve the original enumerable and avoid per-trait work in regular games.
		internal static IEnumerable<T> WithStartupUpdates<T>(IEnumerable<T> items)
		{
			return MenuLoading ? WithUpdates(items) : items;

			static IEnumerable<T> WithUpdates(IEnumerable<T> source)
			{
				foreach (var item in source)
				{
					yield return item;
					PumpStartupMenu();
				}
			}
		}

		/// <summary>Let the menu continue receiving real input during CPU and sprite preparation.</summary>
		public static bool PumpStartupMenu()
		{
			var menu = startup;
			if (menu?.Root == null || !ModData.IsOnMainThread)
				return false;

			var now = RunTime;
			if (menu.Drawing || now < menu.NextFrame)
				return true;

			menu.NextFrame = now + 32;
			menu.Drawing = true;
			try
			{
				if (StartupCancelled)
				{
					menu.ShellmapRules?.Cancel();
					Renderer.Window.PumpInput(new NullInputHandler());
					return true;
				}

				if (!menu.Screen.SplashComplete)
				{
					ModData.LoadScreen.Display();
					return true;
				}

				if (Ui.LastTickTime.ShouldAdvance(now))
				{
					Ui.LastTickTime.AdvanceTickTime(now);
					Ui.Tick();
					Cursor?.Tick();
					Sound.Tick();
				}

				Ui.PrepareRenderables();
				Renderer.BeginUI();
				if (menu.ShowShellmap)
					menu.Screen.DrawMenuBackground(Renderer);

				Ui.Draw();
				Cursor?.SetCursor(Ui.Root.GetCursorOuter(Viewport.LastMousePos) ?? "default");
				Cursor?.Render(Renderer);
				Renderer.EndFrame(menu);
				CapturePendingScreenshot();
				var afterFrame = menu.AfterFrame;
				menu.AfterFrame = null;
				afterFrame?.Invoke();
				if (!menu.Presented)
				{
					menu.Presented = true;
					startupMenuPresented = true;
					Log.Write("debug", $"Startup.MenuPresented {RunTime} ms");
				}
			}
			finally
			{
				menu.Drawing = false;
			}

			return true;
		}
	}
}
