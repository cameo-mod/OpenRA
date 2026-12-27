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
using System.IO;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using OpenRA.Network;
using OpenRA.Primitives;

namespace OpenRA.Test
{
	[TestFixture]
	public class LocalGameHistoryTest
	{
		string directory;
		string FilePath => Path.Combine(directory, "local-game.json");

		[SetUp]
		public void SetUp()
		{
			directory = Path.Combine(Path.GetTempPath(), $"OpenRA-history-{Guid.NewGuid():N}");
			Directory.CreateDirectory(directory);
		}

		[TearDown]
		public void TearDown() => Directory.Delete(directory, true);

		[Test]
		public void ClosingHistoryLeavesExistingLockContentsIntact()
		{
			File.WriteAllText(FilePath + ".lock", "reserved");
			using (var history = new LocalGameHistory(directory, true))
				Assert.That(history.Available, Is.True);

			Assert.That(File.ReadAllText(FilePath + ".lock"), Is.EqualTo("reserved"));
		}

		static Session Lobby()
		{
			return new Session
			{
				GlobalSettings = new Session.Global
				{
					Map = "installed-map",
					RandomSeed = 64814513,
					GameUid = "private-uid",
					LobbyOptions = new() { ["fog"] = new() { Value = "True" } }
				},
				Clients =
				[
					new()
					{
						IsAdmin = true, Slot = "A", Color = Color.Red, Team = 1, Handicap = 15, SpawnPoint = 1,
						Faction = "Random", State = Session.ClientState.NotReady, Name = "PrivateName",
						AnonymizedIPAddress = "PrivateAddress", Fingerprint = "PrivateFingerprint", Location = "PrivateLocation"
					},
					new()
					{
						Index = 1, Slot = "B", Color = Color.Blue, Bot = "easy", Team = 2, SpawnPoint = 2,
						Faction = "Random", State = Session.ClientState.NotReady
					}
				],
				Slots = new()
				{
					["A"] = new() { PlayerReference = "A" },
					["B"] = new() { PlayerReference = "B", AllowBots = true },
					["C"] = new() { PlayerReference = "C", Closed = true }
				},
				DisabledSpawnPoints = [3]
			};
		}

		static Session Fresh()
		{
			var lobby = Lobby();
			lobby.Clients.RemoveAt(1);
			lobby.Clients[0].Team = 0;
			lobby.Clients[0].Name = "current";
			lobby.Slots["C"].Closed = false;
			lobby.DisabledSpawnPoints.Clear();
			lobby.GlobalSettings.RandomSeed = -1;
			lobby.GlobalSettings.GameUid = "current-game";
			lobby.GlobalSettings.LobbyOptions["fog"].Value = "False";
			return lobby;
		}

		static bool Restore(SkirmishSetup setup, Session lobby)
		{
			var reference = PlayerSlot(false);
			return setup.TryRestore(lobby, () => 1, 3, new Dictionary<string, PlayerReference> { ["A"] = reference, ["B"] = reference },
				new HashSet<string> { "Random" }, new Dictionary<string, string> { ["easy"] = "Computer" },
				new Dictionary<string, IReadOnlyDictionary<string, string>>
				{
					["fog"] = new Dictionary<string, string> { ["True"] = "On", ["False"] = "Off" }
				});
		}

		// PlayerReference normally reads DefaultPlayer from the loaded mod in its field initializer.
		static PlayerReference PlayerSlot(bool playable)
		{
			var player = (PlayerReference)RuntimeHelpers.GetUninitializedObject(typeof(PlayerReference));
			player.Playable = playable;
			return player;
		}

		[Test]
		public void ScenarioMustBePlayableFromTheFirstSlotWithoutOtherClients()
		{
			var players = new MapPlayers();
			players.Players.Add("Neutral", PlayerSlot(false));
			players.Players["Neutral"].Required = true;
			Assert.That(LocalGameHistory.CanPlaySolo(null), Is.False);
			Assert.That(LocalGameHistory.CanPlaySolo(players), Is.False);
			players.Players.Add("A", PlayerSlot(true));
			players.Players.Add("B", PlayerSlot(true));
			Assert.That(LocalGameHistory.CanPlaySolo(players), Is.True);
			players.Players["B"].Required = true;
			Assert.That(LocalGameHistory.CanPlaySolo(players), Is.False);
			players.Players["A"].Required = true;
			Assert.That(LocalGameHistory.CanPlaySolo(players), Is.False);
			players.Players["B"].Required = false;
			Assert.That(LocalGameHistory.CanPlaySolo(players), Is.True);
		}

		[Test]
		public void RestoresOnlyTheAllowedSettingsWithFreshIdentity()
		{
			var original = SkirmishSetup.Capture(Lobby());
			var fresh = Fresh();
			Assert.That(Restore(original, fresh), Is.True);
			Assert.That(original.Matches(fresh), Is.True);
			Assert.That(fresh.Clients[0].Name, Is.EqualTo("current"));
			Assert.That(fresh.Clients[1].Name, Is.EqualTo("Computer"));
			Assert.That(fresh.GlobalSettings.GameUid, Is.EqualTo("current-game"));
			fresh.Clients[0].Handicap = 20;
			Assert.That(original.Matches(fresh), Is.False);
			fresh.Clients[0].Handicap = 15;
			fresh.GlobalSettings.Map = "changed";
			Assert.That(original.Matches(fresh), Is.False);
		}

		[TestCase("bot")]
		[TestCase("faction")]
		[TestCase("team")]
		[TestCase("handicap")]
		[TestCase("spawn")]
		[TestCase("disabled")]
		[TestCase("missing")]
		[TestCase("color")]
		[TestCase("missing-color")]
		[TestCase("missing-options")]
		[TestCase("missing-players")]
		[TestCase("missing-disabled")]
		[TestCase("missing-closed")]
		[TestCase("map")]
		[TestCase("option")]
		[TestCase("closed")]
		[TestCase("spectator")]
		public void InvalidOrStaleSettingsCannotPartiallyAlterTheLobby(string problem)
		{
			var setup = SkirmishSetup.Capture(Lobby());
			var bot = setup.Players[1];
			switch (problem)
			{
				case "bot": setup.Players[1] = bot with { Bot = "unknown" }; break;
				case "faction": setup.Players[1] = bot with { Faction = "unknown" }; break;
				case "team": setup.Players[1] = bot with { Team = int.MaxValue }; break;
				case "handicap": setup.Players[1] = bot with { Handicap = 13 }; break;
				case "spawn": setup.Players[1] = bot with { Spawn = 1 }; break;
				case "disabled": setup.Players[1] = bot with { Spawn = 3 }; break;
				case "missing": setup.Players[1] = null; break;
				case "color": setup.Players[1] = bot with { Color = "invalid" }; break;
				case "missing-color": setup.Players[1] = bot with { Color = null }; break;
				case "missing-options": setup = setup with { Options = null }; break;
				case "missing-players": setup = setup with { Players = null }; break;
				case "missing-disabled": setup = setup with { Disabled = null }; break;
				case "missing-closed": setup = setup with { Closed = null }; break;
				case "map": setup = setup with { Map = "stale" }; break;
				case "option": setup.Options["fog"] = "bad"; break;
				case "closed": setup = setup with { Closed = ["B"] }; break;
				case "spectator": setup.Players[0] = setup.Players[0] with { Slot = null, Spawn = 0 }; break;
			}

			Assert.That(setup.Matches(Lobby()), Is.False);
			var fresh = Fresh();
			Assert.That(Restore(setup, fresh), Is.False);
			Assert.That(fresh.Clients.Count, Is.EqualTo(1));
			Assert.That(fresh.Clients[0].Team, Is.Zero);
			Assert.That(fresh.DisabledSpawnPoints, Is.Empty);
			Assert.That(fresh.GlobalSettings.RandomSeed, Is.EqualTo(-1));
			Assert.That(fresh.GlobalSettings.LobbyOptions["fog"].Value, Is.EqualTo("False"));
		}

		[Test]
		public void InterruptedLaunchFallsBackToManualRecoveryAndExcludesConnectionData()
		{
			using (var history = new LocalGameHistory(directory, true))
			{
				Assert.That(history.BeginLaunch(), Is.True);
				history.RememberSkirmish(Lobby(), true, true);
			}

			var data = File.ReadAllText(FilePath);
			Assert.That(data, Does.Not.Contain("Private"));
			Assert.That(data, Does.Not.Contain("private-uid"));
			using (var history = new LocalGameHistory(directory, true))
			{
				history.Configure(new LaunchArguments(null) { Startup = "Rematch" });
				Assert.That(history.TakeRequest(), Is.EqualTo(LocalLaunch.None));
				Assert.That(history.Recovery, Is.EqualTo(LocalLaunch.Setup));
				history.EndSession();
				Assert.That(history.Recovery, Is.EqualTo(LocalLaunch.None));
			}

			using var clean = new LocalGameHistory(directory, true);
			clean.Configure(new LaunchArguments(null) { Startup = "Rematch" });
			Assert.That(clean.TakeRequest(), Is.EqualTo(LocalLaunch.Rematch));
			Assert.That(clean.TakeRequest(), Is.EqualTo(LocalLaunch.None));
			Assert.That(clean.Recovery, Is.EqualTo(LocalLaunch.None));
		}

		[Test]
		public void EditingANewSetupCannotChangeTheLastPlayedMatch()
		{
			var lobby = Lobby();
			using (var history = new LocalGameHistory(directory, true))
			{
				history.RememberSkirmish(lobby, true, true);
				lobby.GlobalSettings.RandomSeed++;
				history.RememberSkirmish(lobby, false, false);
			}

			using var next = new LocalGameHistory(directory, true);
			Assert.That(next.Recovery, Is.EqualTo(LocalLaunch.None));
			Assert.That(next.SetupFor(LocalLaunch.Setup).Matches(lobby), Is.True);
			Assert.That(next.SetupFor(LocalLaunch.Rematch).Matches(lobby), Is.False);
			lobby.GlobalSettings.RandomSeed--;
			Assert.That(next.SetupFor(LocalLaunch.Rematch).Matches(lobby), Is.True);
		}

		[Test]
		public void SecondProcessCannotConsumeActiveProfileOrAutoStart()
		{
			using var first = new LocalGameHistory(directory, true);
			first.RememberSkirmish(Lobby(), true, true);
			using var second = new LocalGameHistory(directory, true);
			second.Configure(new LaunchArguments(null) { Startup = "Editor" });
			Assert.That(second.TakeRequest(), Is.EqualTo(LocalLaunch.None));
			Assert.That(second.BeginLaunch(), Is.False);
			Assert.That(second.Recovery, Is.EqualTo(LocalLaunch.None));
		}

		[Test]
		public void ForgetClearsLocalChoicesAndRecoveryButRetainsTheLease()
		{
			var neighbor = Path.Combine(directory, "keep.yaml");
			File.WriteAllText(neighbor, "untouched");
			using (var first = new LocalGameHistory(directory, true))
			{
				Assert.That(first.CanForget, Is.False);
				first.RememberSkirmish(Lobby(), true, true);
				Assert.That(first.HasChoice(LocalLaunch.Rematch), Is.True);
			}

			using (var history = new LocalGameHistory(directory, true))
			{
				history.Configure(new LaunchArguments(null) { Startup = "Setup" });
				File.WriteAllText(FilePath + ".tmp", "abandoned");
				Assert.That(history.Recovery, Is.EqualTo(LocalLaunch.Setup));
				Assert.That(history.CanForget, Is.True);
				using var other = new LocalGameHistory(directory, true);
				Assert.That(other.Forget(), Is.False);
				Assert.That(File.Exists(FilePath), Is.True);
				Assert.That(history.Forget(), Is.True);
				Assert.That(history.TakeRequest(), Is.EqualTo(LocalLaunch.None));
				Assert.That(history.Recovery, Is.EqualTo(LocalLaunch.None));
				Assert.That(history.HasChoice(LocalLaunch.Setup), Is.False);
				Assert.That(history.HasChoice(LocalLaunch.Rematch), Is.False);
				Assert.That(history.CanForget, Is.False);
				Assert.That(File.Exists(FilePath), Is.False);
				Assert.That(File.Exists(FilePath + ".tmp"), Is.False);
				Assert.That(File.ReadAllText(neighbor), Is.EqualTo("untouched"));
				using var third = new LocalGameHistory(directory, true);
				Assert.That(third.Available, Is.False);
				history.RememberSkirmish(Lobby(), true, false);
			}

			using var reopened = new LocalGameHistory(directory, true);
			Assert.That(reopened.HasChoice(LocalLaunch.Rematch), Is.True);
		}

		[Test]
		public void TruncatedAndOversizedDataAreOptional()
		{
			foreach (var bad in new[] { "{", new string('x', 131073) })
			{
				File.WriteAllText(FilePath, bad);
				using var history = new LocalGameHistory(directory, true);
				Assert.That(history.SetupFor(LocalLaunch.Rematch), Is.Null);
				Assert.That(history.Recovery, Is.EqualTo(LocalLaunch.None));
			}
		}
	}
}
