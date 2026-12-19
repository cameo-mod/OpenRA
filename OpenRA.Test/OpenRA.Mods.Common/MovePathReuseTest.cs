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
using OpenRA.Traits;

namespace OpenRA.Test
{
	[TestFixture]
	public sealed class MovePathReuseTest
	{
		static readonly MovePathReuse.Key Query = new(12, 42, null, null, new CPos(1, 2), SubCell.FullCell,
			new CPos(6, 2), BlockedByActor.None, 125, true, 0);

		[Test]
		public void OriginalOrderAndMutableCopiesAreIndependent()
		{
			var cache = new MovePathReuse();
			var cells = new System.Collections.Generic.List<CPos> { Query.To, new CPos(4, 1), Query.From };
			var expected = cells.ToArray();
			cache.Remember(Query, cells);
			cells.Clear();
			cache.Copy(Query).Reverse();
			Assert.That(cache.Copy(Query), Is.EqualTo(expected));
			Assert.That(cache.Copy(Query with { Tick = 13 }), Is.Null);
			Assert.That(cache.Copy(Query with { Actor = 43 }), Is.Null);
			Assert.That(cache.Copy(Query with { Bias = false }), Is.Null);
			Assert.That(cache.Copy(Query with { From = new CPos(2, 2) }), Is.Null);
			Assert.That(cache.Copy(Query with { To = new CPos(7, 2) }), Is.Null);
			cache.Invalidate(Query.From);
			Assert.That(cache.Copy(Query), Is.Null);
			cache.Remember(Query, [Query.From]);
			Assert.That(cache.Copy(Query with { Revision = 1 }), Is.Null);
		}

		[Test]
		public void MissStorageDoesNotAllocateAfterSetup()
		{
			var cache = new MovePathReuse();
			var cells = new System.Collections.Generic.List<CPos> { Query.To, Query.From };
			cache.Remember(Query, cells);
			var start = System.GC.GetAllocatedBytesForCurrentThread();
			for (var i = 1; i <= 1024; i++)
				cache.Remember(Query with { Tick = i }, cells);
			var bytes = System.GC.GetAllocatedBytesForCurrentThread() - start;
			Assert.That(bytes, Is.Zero);
			Assert.That(cache.Copy(Query with { Tick = 1024 }), Is.EqualTo(cells));
		}

		[Test]
		public void DynamicBlockersAndFailedOrOversizePathsNeverHit()
		{
			var cache = new MovePathReuse();
			var blocked = Query with { Policy = BlockedByActor.All };
			cache.Remember(blocked, [Query.To, Query.From]);
			Assert.That(cache.Copy(blocked), Is.Null);
			cache.Remember(Query, []);
			Assert.That(cache.Copy(Query), Is.Null);
			cache.Remember(Query, new System.Collections.Generic.List<CPos>(new CPos[257]));
			Assert.That(cache.Copy(Query), Is.Null);
		}
	}
}
