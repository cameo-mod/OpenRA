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
using OpenRA.Primitives;
using OpenRA.Traits;

namespace OpenRA.Network
{
	// Only game choices cross process boundaries. Never save a connection, identity,
	// command, player name, replay, path or serialized network session here.
	internal sealed record SkirmishPlayer(string Slot, string Bot, string Faction, string Color, int Team, int Handicap, int Spawn);

	internal sealed record SkirmishSetup(string Map, int Seed, Dictionary<string, string> Options,
		SkirmishPlayer[] Players, string[] Closed, int[] Disabled)
	{
		public static SkirmishSetup Capture(Session lobby)
		{
			var host = lobby.NonBotClients.FirstOrDefault();
			if (host == null || !host.IsAdmin || lobby.NonBotClients.Skip(1).Any() || host.IsInvalid ||
				string.IsNullOrEmpty(lobby.GlobalSettings.Map))
				return null;

			return new(lobby.GlobalSettings.Map, lobby.GlobalSettings.RandomSeed,
				lobby.GlobalSettings.LobbyOptions.ToDictionary(p => p.Key, p => p.Value.Value),
				lobby.Clients.Select(c => new SkirmishPlayer(c.Slot, c.Bot, c.Faction, c.Color.ToString(),
					c.Team, c.Handicap, c.SpawnPoint)).ToArray(),
				lobby.Slots.Where(p => p.Value.Closed).Select(p => p.Key).ToArray(), lobby.DisabledSpawnPoints.ToArray());
		}

		public bool Matches(Session lobby)
		{
			if (Players == null || Options == null || Disabled == null || Closed == null)
				return false;

			var current = Capture(lobby);
			return current != null && current.Map == Map && current.Seed == Seed &&
				current.Players.SequenceEqual(Players) &&
				current.Options.Count == Options.Count && current.Options.All(p => Options.TryGetValue(p.Key, out var v) && p.Value == v) &&
				lobby.DisabledSpawnPoints.SetEquals(Disabled) && current.Closed.ToHashSet().SetEquals(Closed);
		}

		public bool TryRestore(Session lobby, MapPreview map, Func<int> nextIndex)
		{
			if (map.Uid != Map || map.Status != MapStatus.Available || map.Class == MapClassification.Generated ||
				!map.Visibility.HasFlag(MapVisibility.Lobby) || map.PlayerActorInfo == null || map.WorldActorInfo == null)
				return false;

			var factions = map.WorldActorInfo.TraitInfos<FactionInfo>().Where(f => f.Selectable).Select(f => f.InternalName).ToHashSet();
			var bots = new Dictionary<string, string>();
			foreach (var bot in map.PlayerActorInfo.TraitInfos<IBotInfo>())
				bots.TryAdd(bot.Type, bot.Name);

			var options = map.PlayerActorInfo.TraitInfos<ILobbyOptions>()
				.Concat(map.WorldActorInfo.TraitInfos<ILobbyOptions>()).SelectMany(t => t.LobbyOptions(map));
			var allowed = new Dictionary<string, IReadOnlyDictionary<string, string>>();
			foreach (var option in options)
				allowed[option.Id] = option.Values;

			return TryRestore(lobby, nextIndex, map.SpawnPoints.Length, map.Players.Players, factions, bots, allowed);
		}

		// Validate the entire snapshot against this map before touching the newly created loopback lobby.
		internal bool TryRestore(Session lobby, Func<int> nextIndex, int spawns, IReadOnlyDictionary<string, PlayerReference> references,
			IReadOnlySet<string> factions, IReadOnlyDictionary<string, string> bots,
			IReadOnlyDictionary<string, IReadOnlyDictionary<string, string>> allowed)
		{
			if (lobby.Clients.Count != 1 || lobby.Clients[0] is not { IsAdmin: true, IsBot: false } host ||
				string.IsNullOrEmpty(Map) || lobby.GlobalSettings.Map != Map || Options == null || Players == null || Closed == null || Disabled == null ||
				Players.Length == 0 || Players.Length > lobby.Slots.Count + 1 || Players.Count(p => p?.Bot == null) != 1 ||
				Closed.Any(s => s == null || !lobby.Slots.ContainsKey(s)) ||
				Disabled.Any(n => n < 1 || n > spawns))
				return false;

			var settings = lobby.GlobalSettings;
			if (settings.LobbyOptions.Count != Options.Count)
				return false;

			foreach (var (key, value) in Options)
				if (value == null || !settings.LobbyOptions.TryGetValue(key, out var option) ||
					(option.IsLocked && option.Value != value) ||
					(!option.IsLocked && (!allowed.TryGetValue(key, out var values) || !values.ContainsKey(value))))
					return false;

			var occupied = new HashSet<string>(Closed);
			var taken = new HashSet<int>(Disabled);
			var clients = new List<Session.Client>();
			foreach (var player in Players)
			{
				if (player == null || !Color.TryParse(player.Color, out var color) || color.A != 255)
					return false;

				var slotId = player.Slot;
				var bot = player.Bot;
				if (slotId == null)
				{
					if (bot != null || !settings.AllowSpectators || player.Spawn != 0 || player.Team != 0 || player.Handicap != 0 ||
						!factions.Contains(player.Faction))
						return false;
				}
				else
				{
					if (!occupied.Add(slotId) || !lobby.Slots.TryGetValue(slotId, out var slot) ||
						!references.TryGetValue(slot.PlayerReference, out var pr) ||
						(bot != null && (!slot.AllowBots || !bots.ContainsKey(bot))) ||
						(slot.LockFaction ? pr.Faction != player.Faction : !factions.Contains(player.Faction)) ||
						(slot.LockColor && pr.Color != color) ||
						(slot.LockTeam ? pr.Team != player.Team : player.Team < 0 || player.Team > lobby.Slots.Count) ||
						(slot.LockHandicap ? pr.Handicap != player.Handicap : player.Handicap is < 0 or > 95 || player.Handicap % 5 != 0) ||
						(slot.LockSpawn && pr.Spawn != player.Spawn) ||
						player.Spawn < 0 || player.Spawn > spawns || (player.Spawn > 0 && !taken.Add(player.Spawn)) ||
						(player.Spawn > 0 && !slot.LockSpawn && references.Values.Any(p => p.LockSpawn && p.Spawn == player.Spawn)))
						return false;
				}

				clients.Add(new Session.Client
				{
					Slot = slotId, Bot = bot, Faction = player.Faction, Color = color, PreferredColor = color,
					Team = player.Team, Handicap = player.Handicap, SpawnPoint = player.Spawn,
					Name = bot == null ? host.Name : bots[bot], BotControllerClientIndex = host.Index,
					State = Session.ClientState.NotReady
				});
			}

			foreach (var c in clients)
			{
				if (c.IsBot)
				{
					c.Index = nextIndex();
					lobby.Clients.Add(c);
					continue;
				}

				// Keep the real local client's identity, status and connection.
				host.Slot = c.Slot;
				host.Faction = c.Faction;
				host.Color = c.Color;
				host.Team = c.Team;
				host.Handicap = c.Handicap;
				host.SpawnPoint = c.SpawnPoint;
			}

			foreach (var s in Closed)
				lobby.Slots[s].Closed = true;
			lobby.DisabledSpawnPoints = new HashSet<int>(Disabled);
			foreach (var (key, value) in Options)
				settings.LobbyOptions[key].Value = settings.LobbyOptions[key].PreferredValue = value;
			settings.RandomSeed = Seed;
			return true;
		}
	}
}
