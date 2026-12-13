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
using System.Linq;
using NUnit.Framework;
#if CAMEO_DEV_LOGGING
using OpenRA.Support;
#endif

namespace OpenRA.Test
{
	// M5/M6 DEV: the per-tick bucket aggregate of SIM-AGG. The bucket tests need CAMEO_DEV_LOGGING; the source pin
	// below runs in every build, so a Release build is checked too.
	[TestFixture]
	sealed class SimAggBucketsTest
	{
		// Identifiers that exist only for the DEV aggregate. Each one may appear only inside a
		// CAMEO_DEV_LOGGING branch of the file that declares or uses it.
		static readonly string[] DevOnlyIdentifiers =
		[
			"SimAggBuckets", "tickMicros", "tickBytes", "tickBotTicks", "tickBotBytes", "windowBotBytes",
			"moduleBytes", "BeginBotModuleBytes", "EndBotModule", "AddBotTickAggregate", "GetAllocatedBytesForCurrentThread",
			"GaugeWindow", "gaugeByName", "gaugeInOrder", "AddGauges", "OpenSpanDepth",
		];

		[Test]
		public void ReleaseSourcesKeepBotTickIdentifiersInsideDevBranches()
		{
			AssertDevOnlyIdentifiersAreGated(FindEngineSource(Path.Combine("OpenRA.Game", "Support", "SimAgg.cs")));
			AssertDevOnlyIdentifiersAreGated(FindEngineSource(Path.Combine("OpenRA.Mods.Common", "Traits", "Player", "ModularBot.cs")));
		}

		static string FindEngineSource(string relative)
		{
			// Walk up from the test binary until the engine tree that holds the file is found.
			var dir = new DirectoryInfo(AppContext.BaseDirectory);
			for (var depth = 0; depth < 10 && dir != null; depth++, dir = dir.Parent)
			{
				var candidate = Path.Combine(dir.FullName, relative);
				if (File.Exists(candidate))
					return candidate;
			}

			Assert.Fail("Could not find " + relative + " above " + AppContext.BaseDirectory);
			return null;
		}

		static void AssertDevOnlyIdentifiersAreGated(string path)
		{
			// Each stack frame is one #if; a frame counts as DEV while it is an #if CAMEO_DEV_LOGGING and has not reached #else.
			var frames = new Stack<(bool IsDev, bool InElse)>();
			var lines = File.ReadAllLines(path);
			for (var i = 0; i < lines.Length; i++)
			{
				var line = lines[i].Trim();
				if (line.StartsWith("#if", StringComparison.Ordinal))
					frames.Push((line.StartsWith("#if CAMEO_DEV_LOGGING", StringComparison.Ordinal), false));
				else if (line.StartsWith("#else", StringComparison.Ordinal) && frames.Count > 0)
					frames.Push((frames.Pop().IsDev, true));
				else if (line.StartsWith("#endif", StringComparison.Ordinal) && frames.Count > 0)
					frames.Pop();
				else if (!line.StartsWith("//", StringComparison.Ordinal))
				{
					var inDev = frames.Any(f => f.IsDev && !f.InElse);
					foreach (var id in DevOnlyIdentifiers)
						if (!inDev && lines[i].Contains(id, StringComparison.Ordinal))
							Assert.Fail(path + ":" + (i + 1) + " uses " + id + " outside CAMEO_DEV_LOGGING");
				}
			}
		}

#if CAMEO_DEV_LOGGING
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

		[Test]
		public void EmptyBucketsReportZero()
		{
			var b = new SimAggBuckets();
			Assert.That(b.Total, Is.Zero);
			Assert.That(b.Overflow, Is.Zero);
			Assert.That(b.Max, Is.Zero);
			Assert.That(b.Percentile(50), Is.Zero);
		}

		[Test]
		public void BucketUpperBoundsAreBitLengthCeilings()
		{
			Assert.That(SimAggBuckets.UpperBound(0), Is.Zero);
			Assert.That(SimAggBuckets.UpperBound(1), Is.EqualTo(1));
			Assert.That(SimAggBuckets.UpperBound(2), Is.EqualTo(3));
			Assert.That(SimAggBuckets.UpperBound(3), Is.EqualTo(7));
			Assert.That(SimAggBuckets.UpperBound(40), Is.EqualTo((1L << 40) - 1));
		}

		[Test]
		public void PercentilesAreNearestRankBucketUpperBounds()
		{
			var b = new SimAggBuckets();
			b.Add(1);    // bucket 1, upper bound 1
			b.Add(2);    // bucket 2, upper bound 3
			b.Add(3);    // bucket 2
			b.Add(100);  // bucket 7 (64 to 127), upper bound 127

			Assert.That(b.Total, Is.EqualTo(4));
			Assert.That(b.Percentile(25), Is.EqualTo(1));
			Assert.That(b.Percentile(50), Is.EqualTo(3));
			Assert.That(b.Percentile(75), Is.EqualTo(3));
			Assert.That(b.Percentile(100), Is.EqualTo(127));
			Assert.That(b.Max, Is.EqualTo(100), "the maximum is exact, not the bucket bound");
		}

		[Test]
		public void ZeroAndNegativeSamplesLandInBucketZero()
		{
			var b = new SimAggBuckets();
			b.Add(0);
			b.Add(-5);
			Assert.That(b.Total, Is.EqualTo(2));
			Assert.That(b.Max, Is.Zero);
			Assert.That(b.Percentile(100), Is.Zero);
		}

		[Test]
		public void ValuesAtOrAbove2To40AreCountedAsOverflowAndMaxStaysExact()
		{
			var b = new SimAggBuckets();
			b.Add(1);
			b.Add(2);
			b.Add(1L << 40);          // first overflow value
			b.Add((1L << 40) + 7);    // second overflow value, and the maximum

			Assert.That(b.Total, Is.EqualTo(4));
			Assert.That(b.Overflow, Is.EqualTo(2));
			Assert.That(b.Max, Is.EqualTo((1L << 40) + 7));
			Assert.That(b.Percentile(50), Is.EqualTo(3), "rank 2 is still inside the buckets");
			Assert.That(b.Percentile(100), Is.EqualTo(-1), "rank 4 is in the overflow region");
		}

		[Test]
		public void ValueBelowOverflowIsBucketedNotOverflow()
		{
			var b = new SimAggBuckets();
			b.Add((1L << 40) - 1);
			Assert.That(b.Overflow, Is.Zero);
			Assert.That(b.Percentile(100), Is.EqualTo((1L << 40) - 1));
		}

		[Test]
		public void ClearResetsEveryCounter()
		{
			var b = new SimAggBuckets();
			b.Add(9);
			b.Add(1L << 41);
			b.Clear();
			Assert.That(b.Total, Is.Zero);
			Assert.That(b.Overflow, Is.Zero);
			Assert.That(b.Max, Is.Zero);
			Assert.That(b.Percentile(99), Is.Zero);
		}

		[Test]
		public void TakeWindowReportsOneBucketedTickPerWorldTick()
		{
			var start = SimAgg.BeginTick(1);
			SimAgg.EndTick(start);
			var lines = SimAgg.TakeWindow(0, null);
			var agg = lines.FirstOrDefault(l => l.StartsWith("bot_tick_agg ticks=", StringComparison.Ordinal));
			Assert.That(agg, Is.Not.Null);
			Assert.That(agg, Does.StartWith("bot_tick_agg ticks=1 overflow_ticks=0 "));
		}

		[Test]
		public void PercentileRankIsExactIntegerArithmetic()
		{
			// 7 of 100 samples are 1 (bucket upper bound 1). The 7th rank is on them; the 8th rank is not.
			var b = new SimAggBuckets();
			for (var i = 0; i < 7; i++)
				b.Add(1);
			for (var i = 0; i < 93; i++)
				b.Add(100);

			Assert.That(b.Percentile(7), Is.EqualTo(1));
			Assert.That(b.Percentile(8), Is.EqualTo(127));
		}

		[Test]
		public void PercentileClampsThePercentToZeroAndHundred()
		{
			var b = new SimAggBuckets();
			b.Add(1);
			b.Add(100);

			Assert.That(b.Percentile(101), Is.EqualTo(127));
			Assert.That(b.Percentile(-5), Is.EqualTo(1));
		}

		[Test]
		public void GaugeKeepsMaxAndLastPerWindowInFirstSeenOrder()
		{
			SimAgg.Gauge("pending_age_ticks", 5);
			SimAgg.Gauge("deferred", 2);
			SimAgg.Gauge("pending_age_ticks", 7);
			SimAgg.Gauge("pending_age_ticks", 2);

			var gauges = SimAgg.TakeWindow(0, null).Where(l => l.StartsWith("gauge ", StringComparison.Ordinal)).ToArray();
			Assert.That(gauges, Is.EqualTo(new[]
			{
				"gauge pending_age_ticks samples=3 max=7 last=2",
				"gauge deferred samples=1 max=2 last=2",
			}));

			Assert.That(SimAgg.TakeWindow(0, null).Any(l => l.StartsWith("gauge ", StringComparison.Ordinal)), Is.False,
				"gauges start empty in the next window");
		}

		[Test]
		public void FlushInsideAnOpenTickKeepsTheSpanStackAndCountsTheTickOnce()
		{
			var tick = SimAgg.BeginTick(1);
			var trait = SimAgg.Begin(); // the trait span that calls the flush, as SimAggregator does
			Assert.That(SimAgg.OpenSpanDepth, Is.EqualTo(2));

			SimAgg.TakeWindow(0, null); // the flush runs with the WorldTick and trait spans open
			Assert.That(SimAgg.OpenSpanDepth, Is.EqualTo(2), "a flush must not clear open spans");

			SimAgg.End(trait, SimPass.BotModule, typeof(SimAggBucketsTest));
			SimAgg.EndTick(tick);
			Assert.That(SimAgg.OpenSpanDepth, Is.Zero);

			var lines = SimAgg.TakeWindow(0, null);
			Assert.That(lines.First(l => l.StartsWith("bot_tick_agg ticks=", StringComparison.Ordinal)), Does.StartWith("bot_tick_agg ticks=1 "));
			Assert.That(lines.First(l => l.StartsWith("window ", StringComparison.Ordinal)), Does.Contains(" world_ticks=1 "));
		}
#endif
	}
}
