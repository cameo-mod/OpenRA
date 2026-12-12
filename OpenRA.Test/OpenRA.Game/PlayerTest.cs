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
using NUnit.Framework;
using OpenRA.Traits;

namespace OpenRA.Test
{
	sealed class MockBotInfo : TraitInfo, IBotInfo
	{
		public string Type { get; }
		public string Name { get; }

		public MockBotInfo(string type, string name)
		{
			Type = type;
			Name = name;
		}

		public override object Create(ActorInitializer init)
		{
			return null;
		}
	}

	[TestFixture]
	sealed class PlayerTest
	{
		[TestCase(TestName = "Bot player name falls back to the player name when the bot type is unregistered")]
		public void BotPlayerNameFallsBackForUnregisteredType()
		{
			var botInfos = new IBotInfo[] { new MockBotInfo("hard", "bot_ai.hard") };
			var name = Player.ResolveBotPlayerName(botInfos, "hard_control", "Multi0", 1);
			Assert.That(name, Is.EqualTo("Multi0"));
		}

		[TestCase(TestName = "Bot player name falls back to the player name when no bot types are registered")]
		public void BotPlayerNameFallsBackForEmptyBotInfos()
		{
			var name = Player.ResolveBotPlayerName(new IBotInfo[0], "hard_control", "Multi0", 1);
			Assert.That(name, Is.EqualTo("Multi0"));
		}

		[TestCase(TestName = "Twelve bots of one type are numbered 1 to 12 in seat order")]
		public void TwelveBotsOfOneTypeAreNumberedInSeatOrder()
		{
			var seats = Enumerable.Repeat("hard", 12).ToArray();
			for (var i = 0; i < seats.Length; i++)
				Assert.That(Player.BotNumberIn(seats, "hard", i), Is.EqualTo(i + 1));
		}

		[TestCase(TestName = "A bot seat not yet in World.Players has no number and must not be cached")]
		public void SeatNotInWorldPlayersHasNoNumber()
		{
			var seats = Enumerable.Repeat("hard", 12).ToArray();
			Assert.That(Player.BotNumberIn(seats, "hard", -1), Is.Zero);
			Assert.That(Player.BotNumberIn(seats, "hard", seats.Length), Is.Zero);
			Assert.That(Player.BotNumberIn(new string[0], "hard", 0), Is.Zero);
		}

		[TestCase(TestName = "Bot numbers count each bot type separately")]
		public void BotNumbersCountEachTypeSeparately()
		{
			var seats = new string[] { "hard", null, "easy", "hard", "easy" };
			Assert.That(Player.BotNumberIn(seats, "hard", 0), Is.EqualTo(1));
			Assert.That(Player.BotNumberIn(seats, "hard", 3), Is.EqualTo(2));
			Assert.That(Player.BotNumberIn(seats, "easy", 2), Is.EqualTo(1));
			Assert.That(Player.BotNumberIn(seats, "easy", 4), Is.EqualTo(2));
		}

		// Stand-in for the Player.ResolvedPlayerName resolver: the same numbering rule, over a seat list that fills in later.
		static (string Name, bool Settled) ResolveSeat(List<string> seats, int seatIndex)
		{
			var number = Player.BotNumberIn(seats.ToArray(), "hard", seatIndex);
			return number > 0 ? ($"Hard AI {number}", true) : ("Multi" + seatIndex, false);
		}

		static (string Name, bool Settled) ResolveSeatState((List<string> Seats, int Index) state)
		{
			return ResolveSeat(state.Seats, state.Index);
		}

		[TestCase(TestName = "A bot name read before World.Players is set is not cached, and later reads give 1 to N")]
		public void BotNameReadEarlyIsNotCachedAndLaterReadsNumberFromOne()
		{
			var seats = new List<string>();
			string early = null;

			// Read before World.Players holds the seat: raw name, nothing cached.
			var earlyName = Player.ReadCachedName(ref early, (seats, 0), ResolveSeatState);
			Assert.That(earlyName, Is.EqualTo("Multi0"));
			Assert.That(early, Is.Null);

			// World.Players now holds twelve hard bots. Each seat's first read after this numbers it 1 to 12.
			seats.AddRange(Enumerable.Repeat("hard", 12));
			var caches = new string[12];
			for (var i = 0; i < caches.Length; i++)
			{
				var index = i;
				var name = Player.ReadCachedName(ref caches[index], (seats, index), ResolveSeatState);
				Assert.That(name, Is.EqualTo($"Hard AI {index + 1}"));
				Assert.That(caches[index], Is.EqualTo($"Hard AI {index + 1}"));
			}

			// A settled name stays put when the seat list changes.
			seats.Clear();
			var kept = Player.ReadCachedName(ref caches[0], (seats, 0), ResolveSeatState);
			Assert.That(kept, Is.EqualTo("Hard AI 1"));
		}
	}
}
