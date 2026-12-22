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

using System.Collections.Generic;
using NUnit.Framework;
using OpenRA.Mods.Common.Traits;

namespace OpenRA.Test
{
	[TestFixture]
	public sealed class OwnedPrerequisiteVisitTest
	{
		static Dictionary<string, int> Scan(ref int scans, int barracks = 1)
		{
			scans++;
			return new Dictionary<string, int> { ["barracks"] = barracks };
		}

		// The read TechTree.HasPrerequisites makes: the kept answer, or a fresh scan that is offered for keeping.
		static Dictionary<string, int> Ask(OwnedPrerequisiteVisit visit, int tick, ref int scans, int barracks = 1)
		{
			return visit.Cached(tick) ?? visit.Keep(tick, Scan(ref scans, barracks));
		}

		[Test]
		public void AClosedScopeScansOnEveryQuestion()
		{
			var visit = new OwnedPrerequisiteVisit();
			var scans = 0;
			for (var i = 0; i < 19; i++)
				Ask(visit, 100, ref scans);

			Assert.That(scans, Is.EqualTo(19), "outside a bot visit nothing is kept");
		}

		[Test]
		public void AnOpenScopeScansOnceForTheVisit()
		{
			var visit = new OwnedPrerequisiteVisit();
			var scans = 0;
			visit.Begin(100);
			var first = Ask(visit, 100, ref scans);
			for (var i = 0; i < 18; i++)
				Assert.That(Ask(visit, 100, ref scans), Is.SameAs(first));

			Assert.That(scans, Is.EqualTo(1));
		}

		[Test]
		public void AnActorChangeInsideTheVisitGivesAFreshAnswer()
		{
			var visit = new OwnedPrerequisiteVisit();
			var scans = 0;
			visit.Begin(100);
			Assert.That(Ask(visit, 100, ref scans)["barracks"], Is.EqualTo(1));

			// A second barracks enters the world: TechTree.ActorChanged and Update call Invalidate.
			visit.Invalidate();
			Assert.That(Ask(visit, 100, ref scans, 2)["barracks"], Is.EqualTo(2));
			Assert.That(Ask(visit, 100, ref scans, 3)["barracks"], Is.EqualTo(2), "kept again until the next change");
			Assert.That(scans, Is.EqualTo(2));
		}

		[Test]
		public void TheAnswerDoesNotOutliveTheVisitOrTheTick()
		{
			var visit = new OwnedPrerequisiteVisit();
			var scans = 0;
			visit.Begin(100);
			Ask(visit, 100, ref scans);

			// A scope that was never closed: the next world tick does not read the old answer and does not keep a new one.
			Ask(visit, 101, ref scans);
			Ask(visit, 101, ref scans);
			Assert.That(scans, Is.EqualTo(3));

			visit.End();
			Ask(visit, 100, ref scans);
			Ask(visit, 100, ref scans);
			Assert.That(scans, Is.EqualTo(5));
		}

		[Test]
		public void BeginDropsTheAnswerOfAnEarlierVisit()
		{
			var visit = new OwnedPrerequisiteVisit();
			var scans = 0;
			visit.Begin(100);
			Ask(visit, 100, ref scans);
			visit.Begin(100);
			Assert.That(visit.Cached(100), Is.Null);

			visit.Begin(-1);
			Ask(visit, -1, ref scans);
			Ask(visit, -1, ref scans);
			Assert.That(scans, Is.EqualTo(3), "a player without a world keeps nothing");
		}

		[Test]
		public void SameComparesKeysAndCounts()
		{
			var one = new Dictionary<string, int> { ["barracks"] = 1, ["radar"] = 2 };
			Assert.That(OwnedPrerequisiteVisit.Same(one, new Dictionary<string, int> { ["radar"] = 2, ["barracks"] = 1 }), Is.True);
			Assert.That(OwnedPrerequisiteVisit.Same(one, new Dictionary<string, int> { ["barracks"] = 1, ["radar"] = 3 }), Is.False);
			Assert.That(OwnedPrerequisiteVisit.Same(one, new Dictionary<string, int> { ["barracks"] = 1 }), Is.False);
			Assert.That(OwnedPrerequisiteVisit.Same(one, new Dictionary<string, int> { ["barracks"] = 1, ["tech"] = 2 }), Is.False);
		}
	}
}
