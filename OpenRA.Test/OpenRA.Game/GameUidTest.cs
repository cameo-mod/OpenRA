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
using NUnit.Framework;
using OpenRA.Network;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class GameUidTest
	{
		[TestCase(TestName = "NewGameUid assigns a valid GUID")]
		public void NewGameUid_AssignsGuid()
		{
			var global = new Session.Global();
			global.NewGameUid();

			Assert.That(Guid.TryParse(global.GameUid, out _), Is.True);
		}

		[TestCase(TestName = "Each game start gets a different GameUid")]
		public void NewGameUid_IsFreshPerGame()
		{
			var global = new Session.Global();
			global.NewGameUid();
			var first = global.GameUid;
			global.NewGameUid();

			Assert.That(global.GameUid, Is.Not.EqualTo(first));
		}

		[TestCase(TestName = "GameUid survives lobby serialization")]
		public void NewGameUid_RoundTripsThroughLobbySerialization()
		{
			var global = new Session.Global();
			global.NewGameUid();

			var loaded = Session.Global.Deserialize(global.Serialize().Value);

			Assert.That(loaded.GameUid, Is.EqualTo(global.GameUid));
		}

		[TestCase(TestName = "World does not read GameUid, so it is outside the sync hash and simulation")]
		public void World_DoesNotReadGameUid()
		{
			Assert.That(Source("OpenRA.Game/World.cs"), Does.Not.Contain("GameUid"));
		}

		[TestCase(TestName = "StartGame assigns a fresh GameUid before the lobby sync")]
		public void StartGame_AssignsFreshGameUidBeforeLobbySync()
		{
			var body = Body(Source("OpenRA.Game/Server/Server.cs"), "public void StartGame()", "var gameSpeeds = Game.ModData");

			Assert.That(body, Does.Contain("LobbyInfo.GlobalSettings.NewGameUid();"));
			Assert.That(body.IndexOf("NewGameUid();", StringComparison.Ordinal),
				Is.LessThan(body.IndexOf("SyncLobbyInfo();", StringComparison.Ordinal)));
		}

		[TestCase(TestName = "LoadGameSave assigns a fresh GameUid to the loaded save")]
		public void LoadGameSave_AssignsFreshGameUid()
		{
			var body = Body(Source("OpenRA.Game/Server/Server.cs"), "case \"LoadGameSave\":", "// Reassign clients to slots");

			Assert.That(body, Does.Contain("LobbyInfo.GlobalSettings.NewGameUid();"));
			Assert.That(body.IndexOf("LobbyInfo.GlobalSettings = GameSave.GlobalSettings;", StringComparison.Ordinal),
				Is.LessThan(body.IndexOf("NewGameUid();", StringComparison.Ordinal)));
		}

		[TestCase(TestName = "RestartGame assigns a fresh GameUid before the sync_lobby payload is built")]
		public void RestartGame_AssignsFreshGameUidBeforeSyncLobbyPayload()
		{
			var body = Body(Source("OpenRA.Game/Game.cs"), "public static void RestartGame()", "public static void CreateAndStartLocalServer");

			Assert.That(body, Does.Contain("lobbyInfo.GlobalSettings.NewGameUid();"));
			Assert.That(body.IndexOf("NewGameUid();", StringComparison.Ordinal),
				Is.LessThan(body.IndexOf("Command($\"sync_lobby", StringComparison.Ordinal)));
		}

		static string Source(string relativePath)
		{
			for (var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory); dir != null; dir = dir.Parent)
			{
				var candidate = Path.Combine(dir.FullName, relativePath);
				if (File.Exists(candidate))
					return File.ReadAllText(candidate);
			}

			Assert.Fail($"source file {relativePath} was not found above {TestContext.CurrentContext.TestDirectory}");
			return null;
		}

		static string Body(string source, string startMarker, string endMarker)
		{
			var start = source.IndexOf(startMarker, StringComparison.Ordinal);
			Assert.That(start, Is.GreaterThanOrEqualTo(0), $"{startMarker} not found");

			var end = source.IndexOf(endMarker, start, StringComparison.Ordinal);
			Assert.That(end, Is.GreaterThan(start), $"{endMarker} not found after {startMarker}");

			return source.Substring(start, end - start);
		}
	}
}
