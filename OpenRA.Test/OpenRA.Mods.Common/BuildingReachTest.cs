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
using OpenRA.Mods.Common.Traits;

namespace OpenRA.Test
{
	[TestFixture]
	public sealed class BuildingReachTest
	{
		// The rule before the early stop: collect every giving cell of the window, then look for a pair in reach.
		static bool CollectAll(CPos start, CPos end, List<CPos> footprint, int adjacent, bool isCircular, Func<CPos, bool> gives)
		{
			var candidates = new List<CPos>();
			for (var y = start.Y; y < end.Y; y++)
				for (var x = start.X; x < end.X; x++)
					if (gives(new CPos(x, y)))
						candidates.Add(new CPos(x, y));

			var adjacentSq = adjacent * adjacent;
			return candidates.Any(a => footprint.Any(b => isCircular
				? (a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y) <= adjacentSq
				: Math.Abs(a.X - b.X) <= adjacent && Math.Abs(a.Y - b.Y) <= adjacent));
		}

		[Test]
		public void TheEarlyStopGivesTheSameAnswer()
		{
			var random = new Random(20261222);
			var yes = 0;
			var no = 0;
			for (var i = 0; i < 4000; i++)
			{
				var adjacent = random.Next(0, 6);
				var isCircular = random.Next(2) == 0;
				var width = random.Next(1, 5);
				var height = random.Next(1, 5);
				var topLeft = new CPos(random.Next(-3, 12), random.Next(-3, 12));

				// Footprints with holes, also empty ones.
				var footprint = new List<CPos>();
				for (var y = 0; y < height; y++)
					for (var x = 0; x < width; x++)
						if (random.Next(3) > 0)
							footprint.Add(topLeft + new CVec(x, y));

				var start = topLeft - new CVec(adjacent, adjacent);
				var end = topLeft + new CVec(width + adjacent, height + adjacent);

				var giving = new HashSet<CPos>();
				for (var n = random.Next(0, 4); n > 0; n--)
					giving.Add(new CPos(random.Next(start.X - 1, end.X + 1), random.Next(start.Y - 1, end.Y + 1)));

				var expected = CollectAll(start, end, footprint, adjacent, isCircular, giving.Contains);
				var actual = BuildingInfo.AnyGivingCellInReach(start, end, footprint, adjacent, isCircular, giving.Contains);
				if (actual != expected)
					Assert.Fail($"case {i}: adjacent {adjacent}, circular {isCircular}, top left {topLeft}, expected {expected}");

				if (expected)
					yes++;
				else
					no++;
			}

			Assert.That(yes, Is.GreaterThan(0), "some cases are in reach");
			Assert.That(no, Is.GreaterThan(0), "some cases are out of reach");
		}

		[Test]
		public void TheScanStopsAtTheFirstCellInReach()
		{
			var asked = 0;
			var inReach = BuildingInfo.AnyGivingCellInReach(new CPos(0, 0), new CPos(5, 5), [new CPos(2, 2)], 2, false, c =>
			{
				asked++;
				return true;
			});

			Assert.That(inReach, Is.True);
			Assert.That(asked, Is.EqualTo(1));
		}

		[Test]
		public void AGivingCellOutOfReachDoesNotStopTheScan()
		{
			// Circular reach 2 around (2,2): the corner (0,0) is too far, (2,0) is in reach.
			var giving = new HashSet<CPos> { new(0, 0), new(2, 0) };
			Assert.That(BuildingInfo.AnyGivingCellInReach(new CPos(0, 0), new CPos(5, 5), [new CPos(2, 2)], 2, true, giving.Contains), Is.True);

			giving.Remove(new CPos(2, 0));
			Assert.That(BuildingInfo.AnyGivingCellInReach(new CPos(0, 0), new CPos(5, 5), [new CPos(2, 2)], 2, true, giving.Contains), Is.False);
		}

		[Test]
		public void TheFootprintIsNotReadWhenNoCellGivesArea()
		{
			static IEnumerable<CPos> Unread()
			{
				Assert.Fail("the footprint was read");
				yield break;
			}

			Assert.That(BuildingInfo.AnyGivingCellInReach(new CPos(0, 0), new CPos(5, 5), Unread(), 2, false, c => false), Is.False);
		}
	}
}
