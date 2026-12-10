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
using System.Diagnostics;
using System.Linq;
using NUnit.Framework;
using OpenRA.Support;

namespace OpenRA.Test
{
	// SIM-AGG-01. The aggregator is static state with the real Stopwatch behind it, so the tests assert counts and
	// identities between recorded ticks (exclusive = inclusive - children), never wall-clock durations.
	[TestFixture]
	sealed class SimAggTest
	{
		sealed class TraitA { }
		sealed class TraitB { }

		static readonly long Big = Stopwatch.Frequency * 10;

		[SetUp]
		public void Fresh()
		{
			SimAgg.Enable(true);
			SimAgg.Enable(false);
			SimAgg.Enable(true);
		}

		[TearDown]
		public void Off()
		{
			SimAgg.Enable(false);
		}

		static string Line(List<string> lines, string prefix) => lines.FirstOrDefault(l => l.StartsWith(prefix, System.StringComparison.Ordinal));

		[Test]
		public void OffMeansBeginReturnsZeroAndNothingIsRecorded()
		{
			SimAgg.Enable(false);
			Assert.That(SimAgg.Enabled, Is.False);
			Assert.That(SimAgg.Begin(), Is.Zero);
			Assert.That(SimAgg.BeginTick(5), Is.Zero);

			SimAgg.End(0, SimPass.Trait, typeof(TraitA));
			SimAgg.EndTick(0);

			SimAgg.Enable(true);
			Assert.That(SimAgg.PassTotals(SimPass.Trait).Calls, Is.Zero);
			Assert.That(SimAgg.PassTotals(SimPass.WorldTick).Calls, Is.Zero);
		}

		[Test]
		public void SwitchingOnStartsAFreshWindowEvenIfItWasAlreadyOnFromAnEarlierWorld()
		{
			// The tables are static, so they outlive a world (shellmap, then a game, then the next game). A world that
			// switches aggregation on gets zero counters, window number 1 and no slow records from the world before.
			SimAgg.StartChain();
			SimAgg.RecordChain("Trait", new TraitA(), 5000);
			SimAgg.TakeWindow(5, null);
			SimAgg.RecordChain("Trait", new TraitA(), 7000);

			SimAgg.Enable(true);

			Assert.That(SimAgg.PassTotals(SimPass.Trait).Calls, Is.Zero);
			var lines = SimAgg.TakeWindow(5, null);
			Assert.That(Line(lines, "window n="), Does.StartWith("window n=1 "));
			Assert.That(lines.Any(l => l.StartsWith("slow ", System.StringComparison.Ordinal)), Is.False);
		}

		[Test]
		public void ChainItemsAreCountedPerPassAndPerType()
		{
			SimAgg.StartChain();
			SimAgg.RecordChain("Trait", new TraitA(), 100);
			SimAgg.RecordChain("Trait", new TraitA(), 300);
			SimAgg.RecordChain("Trait", new TraitB(), 50);
			SimAgg.RecordChain("Effect", new TraitA(), 7);
			SimAgg.RecordChain("Something else", new TraitB(), 9);

			var trait = SimAgg.PassTotals(SimPass.Trait);
			Assert.That(trait.Calls, Is.EqualTo(3));
			Assert.That(trait.InclusiveTicks, Is.EqualTo(450));
			Assert.That(trait.ExclusiveTicks, Is.EqualTo(450), "no explicit child ran inside, so exclusive equals inclusive");
			Assert.That(trait.MaxTicks, Is.EqualTo(300));
			Assert.That(SimAgg.PassTotals(SimPass.Effect).InclusiveTicks, Is.EqualTo(7));
			Assert.That(SimAgg.PassTotals(SimPass.Other).Calls, Is.EqualTo(1), "an unknown chain label is not lost");
		}

		// OrderManager.TryTick opens the Orders span and ProcessOrders runs World.SyncHash inside it as a SyncHash span.
		[Test]
		public void SyncHashInsideOrdersIsSubtractedFromTheOrdersExclusiveTime()
		{
			var outer = SimAgg.Begin();
			var inner = SimAgg.Begin();
			SimAgg.End(inner, SimPass.SyncHash, typeof(TraitB));
			SimAgg.End(outer, SimPass.Orders, typeof(TraitA));

			var orders = SimAgg.PassTotals(SimPass.Orders);
			var sync = SimAgg.PassTotals(SimPass.SyncHash);
			Assert.That(orders.Calls, Is.EqualTo(1));
			Assert.That(sync.Calls, Is.EqualTo(1));
			Assert.That(sync.ExclusiveTicks, Is.EqualTo(sync.InclusiveTicks));
			Assert.That(orders.ExclusiveTicks, Is.EqualTo(orders.InclusiveTicks - sync.InclusiveTicks));
		}

		[Test]
		public void AnExplicitSpanRunInsideAChainItemIsSubtractedFromThatItem()
		{
			// The bot trait's Tick (a chain item) runs its modules as explicit BotModule spans.
			SimAgg.StartChain();
			var module = SimAgg.Begin();
			SimAgg.End(module, SimPass.BotModule, typeof(TraitB));
			SimAgg.RecordChain("Trait", new TraitA(), Big);

			var botModule = SimAgg.PassTotals(SimPass.BotModule);
			var trait = SimAgg.PassTotals(SimPass.Trait);
			Assert.That(trait.InclusiveTicks, Is.EqualTo(Big));
			Assert.That(trait.ExclusiveTicks, Is.EqualTo(Big - botModule.InclusiveTicks));
		}

		[Test]
		public void ASpanNestedDeeperInsideAChainItemIsNotSubtractedTwice()
		{
			SimAgg.StartChain();
			var outer = SimAgg.Begin();
			var inner = SimAgg.Begin();
			SimAgg.End(inner, SimPass.Spatial, typeof(TraitB));
			SimAgg.End(outer, SimPass.BotModule, typeof(TraitB));
			SimAgg.RecordChain("Trait", new TraitA(), Big);

			var outerOnly = SimAgg.PassTotals(SimPass.BotModule).InclusiveTicks;
			Assert.That(SimAgg.PassTotals(SimPass.Trait).ExclusiveTicks, Is.EqualTo(Big - outerOnly),
				"only the span directly inside the chain item is its child; the inner one is already inside that span");
		}

		[Test]
		public void TheNextChainItemStartsWithNoChildTime()
		{
			SimAgg.StartChain();
			var span = SimAgg.Begin();
			SimAgg.End(span, SimPass.BotModule, typeof(TraitB));
			SimAgg.RecordChain("Trait", new TraitA(), Big);
			SimAgg.RecordChain("Trait", new TraitB(), 1234);

			Assert.That(SimAgg.PassTotals(SimPass.Trait).Calls, Is.EqualTo(2));
			Assert.That(SimAgg.PassTotals(SimPass.Trait).ExclusiveTicks - (Big - SimAgg.PassTotals(SimPass.BotModule).InclusiveTicks), Is.EqualTo(1234));
		}

		[Test]
		public void SlowRecordsRotateWithTheWindowAndNeverFillAGlobalCap()
		{
			SimAgg.StartChain();
			for (var i = 1; i <= 100; i++)
				SimAgg.RecordChain("Trait", new TraitA(), i * 1000);

			var first = SimAgg.TakeWindow(5, null);
			var slow1 = first.Where(l => l.StartsWith("slow ", System.StringComparison.Ordinal)).ToList();
			Assert.That(slow1.Count, Is.EqualTo(16), "the sixteen slowest of the window, not the first sixteen");

			// A small call in the next window is still recorded: the table was cleared with the window.
			SimAgg.StartChain();
			SimAgg.RecordChain("Trait", new TraitB(), 1);
			var second = SimAgg.TakeWindow(5, null);
			var slow2 = second.Where(l => l.StartsWith("slow ", System.StringComparison.Ordinal)).ToList();
			Assert.That(slow2.Count, Is.EqualTo(1));
			Assert.That(slow2[0], Does.Contain(typeof(TraitB).FullName));
		}

		[Test]
		public void TheWindowListsPassesRowsGcAndScaleAndThenStartsAgain()
		{
			var tick = SimAgg.BeginTick(42);
			SimAgg.StartChain();
			SimAgg.RecordChain("Trait", new TraitA(), 5000);
			SimAgg.RecordChain("Trait", new TraitA(), 3000);
			SimAgg.RecordChain("Effect", new TraitB(), 2000);
			SimAgg.EndTick(tick);

			var scale = new[] { new KeyValuePair<string, long>("actors", 990), new KeyValuePair<string, long>("trig_created", 7) };
			var lines = SimAgg.TakeWindow(10, scale);

			Assert.That(Line(lines, "window n=1 "), Does.Contain("tick_to=42").And.Contain("world_ticks=1"));
			Assert.That(Line(lines, "gc gen0="), Does.Contain("pause_ms=").And.Contain("alloc_mb=").And.Contain("heap_mb="));
			Assert.That(Line(lines, "scale "), Is.EqualTo("scale actors=990 trig_created=7"));
			Assert.That(Line(lines, "pass Trait "), Does.Contain("calls=2"));
			Assert.That(Line(lines, "pass WorldTick "), Does.Contain("calls=1"));
			Assert.That(Line(lines, "unattributed "), Does.Contain("world_tick_ms=").And.Contain("attributed_ms="));
			Assert.That(Line(lines, "row Trait " + typeof(TraitA).FullName), Does.Contain("calls=2"));

			// Rows are ordered by exclusive time: TraitA's two calls come before TraitB's one.
			var rows = lines.Where(l => l.StartsWith("row ", System.StringComparison.Ordinal)).ToList();
			Assert.That(rows[0], Does.Contain(typeof(TraitA).FullName));

			// The window is over: counters are clear and the next one is number 2.
			Assert.That(SimAgg.PassTotals(SimPass.Trait).Calls, Is.Zero);
			Assert.That(Line(SimAgg.TakeWindow(10, null), "window n="), Does.StartWith("window n=2 "));
		}

		[Test]
		public void TopRowsLimitsTheRowListButNotThePassTotals()
		{
			SimAgg.StartChain();
			SimAgg.RecordChain("Trait", new TraitA(), 10);
			SimAgg.RecordChain("Trait", new TraitB(), 20);
			var lines = SimAgg.TakeWindow(1, null);

			Assert.That(lines.Count(l => l.StartsWith("row ", System.StringComparison.Ordinal)), Is.EqualTo(1));
			Assert.That(Line(lines, "pass Trait "), Does.Contain("calls=2"));
		}

		[Test]
		public void ASpanOpenedWhileOnIsClosedSafelyAfterSwitchingOff()
		{
			var open = SimAgg.Begin();
			Assert.That(open, Is.Not.Zero);
			SimAgg.Enable(false);
			Assert.DoesNotThrow(() => SimAgg.End(open, SimPass.Orders, typeof(TraitA)));

			SimAgg.Enable(true);
			Assert.That(SimAgg.PassTotals(SimPass.Orders).Calls, Is.Zero, "nothing from the span that straddled the switch-off");
		}

		[Test]
		public void ASpanLeftOpenByAnExceptionDoesNotLeakIntoTheNextTick()
		{
			SimAgg.BeginTick(1);
			SimAgg.Begin(); // never closed: the tick threw

			var next = SimAgg.BeginTick(2);
			SimAgg.StartChain();
			SimAgg.RecordChain("Trait", new TraitA(), 100);
			SimAgg.EndTick(next);

			Assert.That(SimAgg.PassTotals(SimPass.Trait).ExclusiveTicks, Is.EqualTo(100));
			Assert.That(SimAgg.PassTotals(SimPass.WorldTick).Calls, Is.EqualTo(1));
		}

		[Test]
		public void FrameEndActionsAreKeyedByTheirClosureOrDeclaringType()
		{
			var captured = 0;
			System.Action<int> closure = x => captured += x;
			System.Action<int> staticLambda = static x => { _ = x; };

			Assert.That(SimAgg.OwnerOf(closure), Is.Not.Null);
			Assert.That(SimAgg.OwnerOf(closure).FullName, Does.Contain(nameof(SimAggTest)));
			Assert.That(SimAgg.OwnerOf(staticLambda).FullName, Does.Contain(nameof(SimAggTest)));
		}

		// Not run by default: prints what an instrumented call costs against an uninstrumented one. The zero-cost-off claim
		// is that the disabled path is the static bool read and nothing else. Run with --filter TestCategory=Benchmark.
		[Test, Explicit("benchmark"), Category("Benchmark")]
		public void PrintTheCostOfTheDisabledAndTheEnabledPaths()
		{
			const int N = 20_000_000;
			var sink = 0L;

			var sw = Stopwatch.StartNew();
			for (var i = 0; i < N; i++)
				sink += i;
			var baseline = sw.Elapsed.TotalMilliseconds;

			SimAgg.Enable(false);
			sw.Restart();
			for (var i = 0; i < N; i++)
			{
				var t = SimAgg.Begin();
				SimAgg.End(t, SimPass.Trait, typeof(TraitA));
				sink += i;
			}

			var off = sw.Elapsed.TotalMilliseconds;

			SimAgg.Enable(true);
			sw.Restart();
			for (var i = 0; i < N / 10; i++)
			{
				var t = SimAgg.Begin();
				SimAgg.End(t, SimPass.Trait, typeof(TraitA));
				sink += i;
			}

			var on = sw.Elapsed.TotalMilliseconds * 10;

			var item = new TraitA();
			sw.Restart();
			for (var i = 0; i < N / 10; i++)
			{
				SimAgg.RecordChain("Trait", item, 100);
				sink += i;
			}

			var chain = sw.Elapsed.TotalMilliseconds * 10;
			TestContext.Out.WriteLine($"per call over {N}: loop only {baseline * 1e6 / N:F2} ns, off (Begin+End) {off * 1e6 / N:F2} ns, on (Begin+End) {on * 1e6 / N:F2} ns, on (RecordChain) {chain * 1e6 / N:F2} ns (sink {sink})");
			Assert.That(off * 1e6 / N, Is.LessThan(25), "the disabled path must stay a bool read, not a stopwatch or a lookup");
		}
	}
}
