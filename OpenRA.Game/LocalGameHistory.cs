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
using System.IO;
using System.Linq;
using System.Text.Json;
using OpenRA.Network;

namespace OpenRA
{
	public enum LocalLaunch { None, Setup, Rematch, Editor, Scenario }

	/// <summary>Last local choices and a one-shot recovery hint. Never a savegame or a command file.</summary>
	public sealed class LocalGameHistory : IDisposable
	{
		const int Version = 1;
		const int MaxBytes = 128 * 1024;

		sealed record History(int Version, SkirmishSetup Setup = null, SkirmishSetup Match = null, string Editor = null,
			LocalLaunch Active = LocalLaunch.None, bool Launching = false);

		readonly string file;
		readonly Action<string> log;
		readonly FileStream owner;
		History history = new(Version);
		byte[] previous;
		LocalLaunch requested;
		string scenario;
		bool disposed;

		public LocalLaunch Recovery { get; private set; }
		public bool CanForget { get; private set; }
		public bool Available => owner != null && !disposed;

		internal LocalGameHistory(string directory, bool offerRecovery, Action<string> log = null)
		{
			this.log = log;
			file = Path.Combine(directory, "local-game.json");
			try
			{
				Directory.CreateDirectory(directory);

				// A second client sharing this profile must not consume the first client's recovery marker.
				owner = new FileStream(file + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None, 1);
				CanForget = File.Exists(file) || File.Exists(file + ".tmp");
				if (!File.Exists(file))
					return;

				using var source = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
				if (source.Length is <= 0 or > MaxBytes)
					return;

				previous = source.ReadBytes((int)source.Length);
				var saved = JsonSerializer.Deserialize<History>(previous);
				if (saved is not { Version: Version })
					return;

				history = saved;
				if (offerRecovery && saved.Active is LocalLaunch.Setup or LocalLaunch.Editor)
					Recovery = saved.Active;
			}
			catch (Exception ex) when (IsStorageError(ex) || ex is JsonException)
			{
				log?.Invoke("Local launch history unavailable. Continuing with the normal menu.");
			}
		}

		static bool IsStorageError(Exception ex) => ex is IOException or UnauthorizedAccessException or System.Security.SecurityException;

		internal void Configure(LaunchArguments launch)
		{
			scenario = launch.Scenario;
			requested = launch.Startup?.ToLowerInvariant() switch
			{
				"setup" => LocalLaunch.Setup,
				"rematch" => LocalLaunch.Rematch,
				"editor" => LocalLaunch.Editor,
				"scenario" => LocalLaunch.Scenario,
				null or "" when !string.IsNullOrWhiteSpace(scenario) => LocalLaunch.Scenario,
				_ => LocalLaunch.None
			};

			// A previous interrupted automatic launch always falls back to a manual choice.
			if (history.Launching || owner == null)
				requested = LocalLaunch.None;
		}

		public LocalLaunch TakeRequest()
		{
			var result = requested;
			requested = LocalLaunch.None;
			return result;
		}

		public bool HasChoice(LocalLaunch mode) => Available && !string.IsNullOrWhiteSpace(SavedId(mode));

		string SavedId(LocalLaunch mode) => mode switch
		{
			LocalLaunch.Setup => history.Setup?.Map,
			LocalLaunch.Rematch => history.Match?.Map,
			LocalLaunch.Editor => history.Editor,
			LocalLaunch.Scenario => scenario,
			_ => null
		};

		// Resolve only installed catalog entries. Never open a path, URI, command or replay from history.
		public MapPreview Resolve(LocalLaunch mode, MapCache maps, string scenarioId = null)
		{
			var id = mode == LocalLaunch.Scenario && scenarioId != null ? scenarioId : SavedId(mode);

			if (string.IsNullOrWhiteSpace(id))
				return null;

			var candidates = maps.Where(p => p.Status == MapStatus.Available && p.Class != MapClassification.Generated &&
				(p.Uid == id || (mode == LocalLaunch.Scenario && Path.GetFileName(p.Path) == id))).Take(2).ToArray();
			if (candidates.Length != 1)
				return null;

			var map = candidates[0];
			if (mode is LocalLaunch.Setup or LocalLaunch.Rematch && !map.Visibility.HasFlag(MapVisibility.Lobby))
				return null;
			if (mode == LocalLaunch.Scenario && ((map.Visibility & (MapVisibility.MissionSelector | MapVisibility.Lobby)) == 0 ||
				!CanPlaySolo(map.Players)))
				return null;
			return map;
		}

		// The local server assigns the first playable slot. A scenario has no lobby
		// in which to fill any other required slot or move the player.
		internal static bool CanPlaySolo(MapPlayers players)
		{
			if (players == null)
				return false;

			var assigned = false;
			foreach (var player in players.Players.Values)
			{
				if (!player.Playable)
					continue;

				if (assigned && player.Required)
					return false;

				assigned = true;
			}

			return assigned;
		}

		/// <summary>Record a launch attempt before starting it, so a failed launch cannot loop.</summary>
		public bool BeginLaunch()
		{
			Recovery = LocalLaunch.None;
			return Save(history with { Launching = true, Active = LocalLaunch.None });
		}

		internal SkirmishSetup SetupFor(LocalLaunch mode) => mode switch
		{
			LocalLaunch.Setup => history.Setup,
			LocalLaunch.Rematch => history.Match,
			_ => null
		};

		internal void RememberSkirmish(Session lobby, bool playing, bool offerRecovery)
		{
			if (owner == null || SkirmishSetup.Capture(lobby) is not { } setup)
				return;

			Save(history with
			{
				Setup = setup,
				Match = playing ? setup : history.Match,
				Active = offerRecovery ? LocalLaunch.Setup : LocalLaunch.None
			});
		}

		public void RememberEditor(Map map)
		{
			if (owner != null && !string.IsNullOrEmpty(map.Uid) && map.Package != null)
				Save(history with { Editor = map.Uid, Active = Game.Settings.Game.OfferCrashRecovery ? LocalLaunch.Editor : LocalLaunch.None });
		}

		internal void EndSession()
		{
			Recovery = LocalLaunch.None;
			if (history.Active != LocalLaunch.None || history.Launching)
				Save(history with { Active = LocalLaunch.None, Launching = false });
		}

		/// <summary>Delete only the last local choices and recovery marker, while retaining the profile lease.</summary>
		public bool Forget()
		{
			if (!Available)
				return false;

			try
			{
				File.Delete(file + ".tmp");
				File.Delete(file);
			}
			catch (Exception ex) when (IsStorageError(ex))
			{
				log?.Invoke("Could not remove local launch history.");
				return false;
			}

			history = new History(Version);
			previous = null;
			requested = LocalLaunch.None;
			Recovery = LocalLaunch.None;
			scenario = null;
			CanForget = false;
			return true;
		}

		bool Save(History next)
		{
			if (!Available)
				return false;

			try
			{
				var bytes = JsonSerializer.SerializeToUtf8Bytes(next);
				if (bytes.Length > MaxBytes)
					return false;
				if (!bytes.AsSpan().SequenceEqual(previous))
				{
					var temporary = file + ".tmp";
					File.WriteAllBytes(temporary, bytes);
					File.Move(temporary, file, true);
					previous = bytes;
					CanForget = true;
				}

				history = next;
				return true;
			}
			catch (Exception ex) when (IsStorageError(ex))
			{
				log?.Invoke("Could not update the local launch history.");
				return false;
			}
		}

		public void Dispose()
		{
			disposed = true;
			CanForget = false;
			owner?.Dispose();
		}
	}
}
