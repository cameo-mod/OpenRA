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

#if CAMEO_DEV_LOGGING
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using NUnit.Framework;
using OpenRA.Support;

namespace OpenRA.Test
{
	// ALLOC-TRAIT-PROBE-01. The probe reads the real per-thread allocation counter, so the tests assert lower bounds and
	// the exclusive rule (a span does not count what the spans inside it allocated), never exact byte counts.
	[TestFixture]
	sealed class SimAggAllocProbeTest
	{
		sealed class ProbeOuter { }
		sealed class ProbeInner { }
		sealed class ProbeItem { }

		static byte[] keep;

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
			GC.KeepAlive(keep);
			keep = null;
			SimAgg.EnableAllocProbe(false);
			SimAgg.Enable(false);
		}

		static string[] Rows(List<string> lines, string prefix) => lines.Where(l => l.StartsWith(prefix, StringComparison.Ordinal)).ToArray();

		static long Field(string line, string name)
		{
			var at = line.IndexOf(" " + name + "=", StringComparison.Ordinal);
			Assert.That(at, Is.GreaterThanOrEqualTo(0), name + " in: " + line);
			var rest = line[(at + name.Length + 2)..];
			var end = rest.IndexOf(' ');
			return long.Parse(end < 0 ? rest : rest[..end], CultureInfo.InvariantCulture);
		}

		static string RowOf(List<string> lines, Type type) =>
			Rows(lines, "alloc_row ").Single(l => l.Contains(" " + type.FullName + " ", StringComparison.Ordinal));

		[Test]
		public void OffByDefaultWritesNoAllocLine()
		{
			Assert.That(SimAgg.AllocProbeOn, Is.False);
			var span = SimAgg.Begin();
			keep = new byte[4096];
			SimAgg.End(span, SimPass.Trait, typeof(ProbeOuter));

			var lines = SimAgg.TakeWindow(10, null);
			Assert.That(Rows(lines, "alloc_"), Is.Empty);
			Assert.That(Rows(lines, "row Trait "), Has.Length.EqualTo(1), "the time row is still there");
		}

		[Test]
		public void SwitchingOnAndOffIsReported()
		{
			SimAgg.EnableAllocProbe(false);
			Assert.That(SimAgg.AllocProbeOn, Is.False);
			SimAgg.EnableAllocProbe(true);
			Assert.That(SimAgg.AllocProbeOn, Is.True);
			SimAgg.EnableAllocProbe(false);
			Assert.That(SimAgg.AllocProbeOn, Is.False);
		}

		[Test]
		public void ASpanCountsItsOwnBytesAndNotThoseOfTheSpanInside()
		{
			SimAgg.EnableAllocProbe(true);
			var tick = SimAgg.BeginTick(14);
			var outer = SimAgg.Begin();
			keep = new byte[10000];
			var inner = SimAgg.Begin();
			keep = new byte[50000];
			SimAgg.End(inner, SimPass.Trait, typeof(ProbeInner));
			SimAgg.End(outer, SimPass.Trait, typeof(ProbeOuter));
			SimAgg.EndTick(tick);

			var lines = SimAgg.TakeWindow(10, null);
			var innerBytes = Field(RowOf(lines, typeof(ProbeInner)), "excl_b");
			var outerBytes = Field(RowOf(lines, typeof(ProbeOuter)), "excl_b");
			Assert.That(innerBytes, Is.GreaterThanOrEqualTo(50000));
			Assert.That(outerBytes, Is.GreaterThanOrEqualTo(10000));
			Assert.That(outerBytes, Is.LessThan(50000), "the inner span's array is not counted twice");

			var probe = Rows(lines, "alloc_probe ").Single();
			Assert.That(Field(probe, "world_b"), Is.GreaterThanOrEqualTo(60000));
			Assert.That(Field(probe, "listed_b"), Is.EqualTo(innerBytes + outerBytes));
			Assert.That(Field(probe, "reads"), Is.EqualTo(6), "two reads per span: the tick, the outer and the inner one");
			Assert.That(Rows(lines, "alloc_row WorldTick"), Is.Empty, "the root span is not a row, as in the time rows");
		}

		[Test]
		public void OnlyEverySeventhWorldTickIsRead()
		{
			SimAgg.EnableAllocProbe(true);
			foreach (var worldTick in new[] { 15, 16, 21 })
			{
				var tick = SimAgg.BeginTick(worldTick);
				var span = SimAgg.Begin();
				keep = new byte[worldTick == 21 ? 9000 : 90000];
				SimAgg.End(span, SimPass.Trait, typeof(ProbeOuter));
				SimAgg.EndTick(tick);
			}

			var lines = SimAgg.TakeWindow(10, null);
			var probe = Rows(lines, "alloc_probe ").Single();
			Assert.That(Field(probe, "sample_ticks"), Is.EqualTo(1));
			Assert.That(Field(probe, "period"), Is.EqualTo(7));
			Assert.That(Field(probe, "reads"), Is.EqualTo(4));
			var bytes = Field(RowOf(lines, typeof(ProbeOuter)), "excl_b");
			Assert.That(bytes, Is.GreaterThanOrEqualTo(9000));
			Assert.That(bytes, Is.LessThan(90000), "ticks 15 and 16 are not read");
			Assert.That(Field(RowOf(lines, typeof(ProbeOuter)), "calls"), Is.EqualTo(3), "the time rows still count every tick");
			Assert.That(Field(RowOf(lines, typeof(ProbeOuter)), "sampled_calls"), Is.EqualTo(1));
			Assert.That(Field(RowOf(lines, typeof(ProbeOuter)), "per_call_b"), Is.GreaterThanOrEqualTo(9000), "bytes per read call, not per call of every tick");
		}

		[Test]
		public void AChainItemCountsItsBytesWithoutTheSpanInsideIt()
		{
			SimAgg.EnableAllocProbe(true);
			var item = new ProbeItem();
			SimAgg.StartChain();
			keep = new byte[20000];
			var inner = SimAgg.Begin();
			keep = new byte[70000];
			SimAgg.End(inner, SimPass.BotModule, typeof(ProbeInner));
			SimAgg.RecordChain("Trait", item, 5000);
			keep = new byte[30000];
			SimAgg.RecordChain("Trait", item, 5000);

			var lines = SimAgg.TakeWindow(10, null);
			var itemRow = RowOf(lines, typeof(ProbeItem));
			Assert.That(Field(itemRow, "calls"), Is.EqualTo(2));
			var itemBytes = Field(itemRow, "excl_b");
			Assert.That(itemBytes, Is.GreaterThanOrEqualTo(50000), "both items: 20,000 and 30,000");
			Assert.That(itemBytes, Is.LessThan(70000), "without the span inside the first item");
			Assert.That(Field(RowOf(lines, typeof(ProbeInner)), "excl_b"), Is.GreaterThanOrEqualTo(70000));
		}

		[Test]
		public void AnInnerChainDoesNotTakeTheOuterItemsOwnBytes()
		{
			// Activity.TickChild: the parent's chain item allocates, ticks its child (an inner chain), then allocates again.
			SimAgg.EnableAllocProbe(true);
			var parent = new ProbeOuter();
			var child = new ProbeInner();
			SimAgg.StartChain();
			keep = new byte[20000];
			var outer = SimAgg.SaveChainBytes();
			SimAgg.StartChain();
			keep = new byte[70000];
			SimAgg.RecordChain("Activity", child, 5000);
			SimAgg.RestoreChainBytes(outer);
			keep = new byte[30000];
			SimAgg.RecordChain("Activity", parent, 5000);

			var lines = SimAgg.TakeWindow(10, null);
			var parentBytes = Field(RowOf(lines, typeof(ProbeOuter)), "excl_b");
			Assert.That(parentBytes, Is.GreaterThanOrEqualTo(50000), "20,000 before the child and 30,000 after it");
			Assert.That(parentBytes, Is.LessThan(70000), "without the child");
			Assert.That(Field(RowOf(lines, typeof(ProbeInner)), "excl_b"), Is.GreaterThanOrEqualTo(70000));
		}

		[Test]
		public void WithTheProbeOffSaveAndRestoreDoNothing()
		{
			var outer = SimAgg.SaveChainBytes();
			Assert.That(outer.Start, Is.EqualTo(-1));
			SimAgg.RestoreChainBytes(outer);
			Assert.That(Rows(SimAgg.TakeWindow(10, null), "alloc_"), Is.Empty);
		}

		[Test]
		public void AWindowStartsAtZeroAndRowsAreSortedByBytes()
		{
			SimAgg.EnableAllocProbe(true);
			var a = SimAgg.Begin();
			keep = new byte[8000];
			SimAgg.End(a, SimPass.Trait, typeof(ProbeOuter));
			var b = SimAgg.Begin();
			keep = new byte[64000];
			SimAgg.End(b, SimPass.Trait, typeof(ProbeInner));

			var rows = Rows(SimAgg.TakeWindow(10, null), "alloc_row ");
			Assert.That(rows, Has.Length.EqualTo(2));
			Assert.That(rows[0], Does.Contain(typeof(ProbeInner).FullName), "largest first");
			Assert.That(Rows(SimAgg.TakeWindow(10, null), "alloc_row "), Is.Empty, "the next window has no bytes of the last one");
		}

		[Test]
		public void AnEndWithoutItsOwnStartRecordsNoBytes()
		{
			// Aggregation on, probe off: the span opens without a byte stamp. The probe is switched on before it closes.
			var span = SimAgg.Begin();
			SimAgg.EnableAllocProbe(true);
			keep = new byte[40000];
			SimAgg.End(span, SimPass.Trait, typeof(ProbeOuter));
			SimAgg.RecordChain("Trait", new ProbeItem(), 5000);

			var lines = SimAgg.TakeWindow(10, null);
			Assert.That(Rows(lines, "alloc_row "), Is.Empty);
			Assert.That(Rows(lines, "alloc_probe ").Single(), Does.Contain("listed_b=0 "));
		}
	}
}
#endif
