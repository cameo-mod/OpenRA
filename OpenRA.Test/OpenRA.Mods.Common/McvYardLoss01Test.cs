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

using NUnit.Framework;
using OpenRA.Mods.Common.Traits;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class McvYardLoss01Test
	{
		[TestCase(false, 0, false)]
		[TestCase(false, 1, false)]
		[TestCase(true, 2, false)]
		[TestCase(true, 1, true)]
		[TestCase(true, 0, true)]
		public void OwnYardLossMustLeaveAtMostOneStanding(bool lost, int standing, bool recovers)
		{
			Assert.That(McvYardLossCA.Triggered(lost, standing), Is.EqualTo(recovers));
		}

		[Test]
		public void Game4MainYardLossTriggersWhileTheOtherYardAndTheMcvStillExist()
		{
			// Seat 4, actor 788 fell at t13250. Yard 1257 stood until t14150, MCV 1602 died at t13850.
			Assert.That(McvYardLossCA.Triggered(true, 1), Is.True);
			Assert.That(McvYardLossCA.KeepTarget(12, McvYardLossSite.Found, 3), Is.False);
			Assert.That(McvYardLossCA.KeepTarget(2, McvYardLossSite.Found, 3), Is.True);
			Assert.That(McvYardLossCA.KeepTarget(-1, McvYardLossSite.None, 0), Is.False);
			Assert.That(McvYardLossCA.KeepTarget(3, McvYardLossSite.None, 0), Is.True);
		}

		[Test]
		public void ASecondLossWhileBoundAndALossWithoutAFreeMcvDoNotOpenAnotherEpisode()
		{
			Assert.That(McvYardLossCA.StartsEpisode(true, false), Is.False);
			Assert.That(McvYardLossCA.StartsEpisode(false, false), Is.False);
			Assert.That(McvYardLossCA.StartsEpisode(false, true), Is.True);
		}

		[Test]
		public void ThatBatchIsStillSearchingSoItCannotKeepOrInvalidateTheOldTrip()
		{
			Assert.That(McvYardLossCA.KeepTarget(60, McvYardLossSite.Searching, 0), Is.False);
			Assert.That(McvYardLossCA.Release(McvYardLossSite.Searching, 0), Is.False);
			Assert.That(McvYardLossCA.KeepTarget(60, McvYardLossSite.None, 0), Is.True);
		}

		[Test]
		public void AnEmptyPassOrTheThirdFailureReleasesTheMcv()
		{
			Assert.That(McvYardLossCA.Release(McvYardLossSite.None, 0), Is.True);
			Assert.That(McvYardLossCA.Release(McvYardLossSite.Searching, 2), Is.False);
			Assert.That(McvYardLossCA.Release(McvYardLossSite.Searching, 3), Is.True);
		}

		[Test]
		public void TheCurrentCellGoesLastAfterAHit()
		{
			Assert.That(McvYardLossCA.OwnCellAllowed(false, false), Is.True);
			Assert.That(McvYardLossCA.OwnCellAllowed(true, false), Is.False);
			Assert.That(McvYardLossCA.OwnCellAllowed(true, true), Is.True);
		}

		[Test]
		public void RecoveryMayLeaveExistingFireButNeverDriveBackIntoIt()
		{
			var start = new CPos(3, 0);
			var safe = new CPos(6, 0);
			var initialFire = new CPos(4, 0);
			var clear = new CPos(5, 0);
			bool Threatened(CPos cell) => cell == start || cell == initialFire;

			Assert.That(McvYardLossCA.SafeEscape(start, new[] { safe, clear, initialFire }, Threatened), Is.True);
			Assert.That(McvYardLossCA.SafeEscape(start, new[] { safe, initialFire, clear }, Threatened), Is.False);
			Assert.That(McvYardLossCA.SafeEscape(start, new[] { initialFire }, Threatened), Is.False);
			Assert.That(McvYardLossCA.SafeEscape(start, new[] { initialFire }, Threatened, requireClearEnd: false), Is.True, "an earlier waypoint can be inside");
			Assert.That(McvYardLossCA.SafeEscape(clear, new[] { initialFire }, Threatened, requireClearEnd: false), Is.False, "a waypoint cannot permit re-entry");
			Assert.That(McvYardLossCA.SafeEscape(clear, new[] { safe, initialFire }, Threatened), Is.False, "new fire ahead closes the leg");
		}
	}
}
