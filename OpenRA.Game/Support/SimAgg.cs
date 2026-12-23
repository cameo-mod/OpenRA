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
using System.Diagnostics;
using System.Globalization;

namespace OpenRA.Support
{
	/// <summary>The phases SIM-AGG separates. WorldTick is the root span around the simulation step; the passes flagged below run inside it.</summary>
	public enum SimPass
	{
		/// <summary>Activity.TickOuter, per actor (inside WorldTick).</summary>
		Activity,

		/// <summary>ITick traits (inside WorldTick).</summary>
		Trait,

		/// <summary>Projectiles and other effects (inside WorldTick).</summary>
		Effect,

		/// <summary>Bot modules, timed by the mod with Begin/End (inside the owning bot trait's Trait row).</summary>
		BotModule,

		/// <summary>World.AddFrameEndTask actions (inside WorldTick).</summary>
		FrameEnd,

		/// <summary>The whole simulation step.</summary>
		WorldTick,

		/// <summary>ITickRender traits (outside WorldTick).</summary>
		Render,

		/// <summary>ScreenMap.TickRender and other spatial/shroud bookkeeping timed explicitly (outside WorldTick).</summary>
		Spatial,

		/// <summary>Order exchange and processing (outside WorldTick).</summary>
		Orders,

		/// <summary>World.SyncHash (inside Orders).</summary>
		SyncHash,

		/// <summary>A chain label SimAgg does not know.</summary>
		Other,
		/// <summary>One UnitProducedByOther callback, keyed by its listener type.</summary>
		ProductionListener,
	}

	/// <summary>
	/// SIM-AGG-01: per-window aggregation of simulation time by pass and by trait/activity/effect type.
	///
	/// Off by default. When off, every entry point is one static bool read and returns at once; nothing is
	/// allocated (the tables are created by the first Enable). When on, the existing PerfTickLogger hooks feed
	/// the Activity/Trait/Effect/Render passes (chain timing: each LogLongTick closes the previous item and
	/// opens the next), and explicit Begin/End spans feed the others (orders, sync hash, frame-end, spatial,
	/// bot modules, the whole world tick). Counters are preallocated arrays keyed by a numeric slot per
	/// concrete type, so a recorded call is a dictionary lookup and a few array writes.
	///
	/// Every row has an inclusive and an exclusive time. Exclusive = inclusive minus the explicit spans that
	/// ran directly inside it. Known limit: a chain item that runs another chain loop (an activity run from
	/// inside a trait tick) is counted in both rows, so the outer exclusive time is an upper bound there.
	///
	/// Slow-call records rotate with the window: the K slowest single calls of the current window, cleared at
	/// every flush, so a burst in the opening cannot fill a global cap and hide the rest of the game.
	/// The simulation thread is the only caller; there is no locking.
	/// </summary>
	public static class SimAgg
	{
		const int Capacity = 2048;
		const int PassCount = (int)SimPass.ProductionListener + 1;
		const int MaxDepth = 64;
		const int SlowRecords = 16;

		static bool enabled;

		static long[] inclusive;
		static long[] exclusive;
		static long[] maxTicks;
		static int[] calls;

		static readonly Dictionary<Type, int> SlotOf = new(256);
		static readonly Type[] SlotType = new Type[Capacity];
		static int slotCount = 1; // slot 0: no owner, or the table is full
		static long overflowCalls;
#if CAMEO_DEV_LOGGING
		// M5/M6 DEV: per-world-tick bot-module time (microseconds) and bytes, summed over every bot and module of the tick.
		static SimAggBuckets tickMicros;
		static SimAggBuckets tickBytes;
		static long tickBotTicks;
		static long tickBotBytes;
		static long windowBotBytes;
		static long[] moduleBytes;

		// ALLOC-TRAIT-PROBE-01 (DEV, off unless EnableAllocProbe(true)): the bytes the game thread allocated in each span and chain item,
		// without the spans inside it. One GC.GetAllocatedBytesForCurrentThread read at each Begin, End, StartChain and RecordChain.
		// A window has about 7 million chain items, so only every ProbeTickPeriod-th world tick is read (7: no common factor with the
		// bot intervals 2, 4, 25, 50, 150). allocProbeArmed = switched on; allocProbe = the tick in progress is a sampled one.
		const int ProbeTickPeriod = 7;
		static bool allocProbeArmed;
		static bool allocProbe;
		static int probeTicks;
		static long[] exclusiveBytes;
		static readonly long[] ByteStart = new long[MaxDepth];
		static readonly long[] ByteChild = new long[MaxDepth];
		static int[] sampledCalls;
		static long chainBytesStart = -1;
		static long chainBytesFirst = -1;
		static long chainBytesChild;
		static long probeReads;
		static long probeWorldBytes;
		static double probeNsPerRead;

		// M5 DEV: named gauges (pending-work age, deferred count, ...). Each window keeps the max and the last sample, and the
		// names in first-seen order (no sort).
		sealed class GaugeWindow
		{
			public string Name;
			public long Max;
			public long Last;
			public int Samples;
		}

		static readonly Dictionary<string, GaugeWindow> gaugeByName = new();
		static readonly List<GaugeWindow> gaugeInOrder = new();
#endif

		static readonly long[] ChildStack = new long[MaxDepth];
		static int depth;
		static long chainChild;
		static int chainDepth;

		static Dictionary<string, (long DirtyGrids, long GridTicks, long DomainTicks, long DomainCalls)> pathRebuilds;

		struct SlowCall
		{
			public long Ticks;
			public int Slot;
			public SimPass Pass;
			public int Tick;
		}

		static readonly SlowCall[] SlowTable = new SlowCall[SlowRecords];
		static int slowCount;
		static long slowMinTicks;

		static int currentTick;
		static int windowNumber;
		static int windowStartTick;
		static int windowWorldTicks;
		static long windowStartStamp;
		static long gcStartPauseTicks;
		static long gcStartAllocated;
		static int gcStartGen0;
		static int gcStartGen1;
		static int gcStartGen2;

#if CAMEO_DEV_LOGGING
		// Independent of the span stack. Keep the 16 longest qualifying callbacks in this window.
		static readonly CallbackRow[] callbacks = new CallbackRow[SlowRecords];
		static int callbackCount;
		readonly record struct CallbackRow(string Family, int Tick, long Us, long JitUs, long PauseUs);

		internal readonly record struct CallbackClock(string Family, int Tick, long Stamp, long Jit, long Pause)
		{
			internal static CallbackClock Begin(int tick, Delegate action, object effect)
			{
				if (!enabled || tick <= 10)
					return default;

				string family;
				if (action == null)
					family = effect?.GetType().FullName == "OpenRA.Mods.Common.Projectiles.Bullet" ? "Bullet" : null;
				else
				{
					var type = OwnerOf(action);
					family = (type?.DeclaringType ?? type)?.FullName switch
					{
						"OpenRA.Mods.Common.Activities.Transform" => "Transform",
						"OpenRA.Mods.Common.Activities.CaptureActor" => "CaptureActor",
						"OpenRA.Mods.Common.Traits.ProductionQueue" => "ProductionQueue",
						"OpenRA.Mods.Common.Traits.PlaceBuilding" => "PlaceBuilding",
						_ => null
					};
				}

				return family == null ? default : Sample(family, tick);
			}

			internal static CallbackClock Sample(string family, int tick) =>
				new(family, tick, Stopwatch.GetTimestamp(), System.Runtime.JitInfo.GetCompilationTime(currentThread: true).Ticks,
					GC.GetTotalPauseDuration().Ticks);

			internal void Finish(CallbackClock end)
			{
				var us = (end.Stamp - Stamp) * 1000000L / Stopwatch.Frequency;
				if (us < 5000 || !enabled)
					return;

				var slot = callbackCount;
				if (slot == callbacks.Length)
				{
					slot = 0;
					for (var i = 1; i < callbacks.Length; i++)
						if (callbacks[i].Us < callbacks[slot].Us)
							slot = i;

					if (us <= callbacks[slot].Us)
						return;
				}
				else
					callbackCount++;

				callbacks[slot] = new CallbackRow(Family, Tick, us, (end.Jit - Jit) / 10, (end.Pause - Pause) / 10);
			}
		}

		// One synchronous action at a time. Never retain actors or issue a second SimAgg span.
		[ThreadStatic]
		static Boarding boarding;

		public struct Boarding
		{
			readonly record struct Stamp(long Wall, long Pause, long Jit)
			{
				public static Stamp Read() => new(Stopwatch.GetTimestamp(), GC.GetTotalPauseDuration().Ticks,
					System.Runtime.JitInfo.GetCompilationTime(currentThread: true).Ticks);
			}

			int tick;
			string passenger, host, outcome;
			Stamp start, guards, loading, load, remove;

			public Boarding(int worldTick)
			{
				this = default;
				if (Enabled && worldTick > 10)
				{
					tick = worldTick;
					start = Stamp.Read();
				}
			}

			public void Guarded()
			{
				if (tick != 0)
					guards = Stamp.Read();
			}

			public void Notified()
			{
				if (tick != 0)
					loading = Stamp.Read();
			}

			public void Loaded()
			{
				if (tick != 0)
					load = Stamp.Read();
			}

			public void Finish(Actor rider, Actor target, string result)
			{
				if (tick == 0)
					return;

				remove = Stamp.Read();
				if (guards.Wall == 0)
					guards = loading = load = remove;

				passenger = rider.Info.Name;
				host = target.Info.Name;
				outcome = result;
				boarding = this;
			}

			static long Us(long ticks) => ticks * 1000000L / Stopwatch.Frequency;

			static string Phase(string name, Stamp a, Stamp b) => FormattableString.Invariant(
				$" {name}_us={Us(b.Wall - a.Wall)} {name}_gc_us={(b.Pause - a.Pause) / 10} {name}_jit_us={(b.Jit - a.Jit) / 10}");

			internal static void Flush(long parentStart, long elapsed)
			{
				if (boarding.tick == 0)
					return;

				var row = boarding;
				boarding = default;
				// Exclude a stale marker from an unmeasured disposal drain.
				if (row.start.Wall < parentStart || elapsed * 1000L < 5L * Stopwatch.Frequency)
					return;

				WriteSlow(row, elapsed);
			}

			static void WriteSlow(Boarding row, long elapsed)
			{
				var rest = elapsed - (row.remove.Wall - row.start.Wall);
				Log.Write("debug", FormattableString.Invariant(
					$"RIDE-BOARD tick={row.tick} passenger={row.passenger} host={row.host} outcome={row.outcome} parent_us={Us(elapsed)} rest_us={Us(rest)}")
					+ Phase("guards", row.start, row.guards) + Phase("loading", row.guards, row.loading)
					+ Phase("load", row.loading, row.load) + Phase("remove", row.load, row.remove));
			}
		}

#endif
		public static bool Enabled => enabled;
#if CAMEO_DEV_LOGGING
		/// <summary>DEV only: how many spans are open on the span stack. Tests use it to check that a flush leaves open spans alone.</summary>
		public static int OpenSpanDepth => depth;
#endif

		/// <summary>Switches aggregation on or off. The first Enable allocates the tables; Enable(true) starts a fresh window.</summary>
		public static void Enable(bool on)
		{
			if (on)
			{
				if (inclusive == null)
				{
					inclusive = new long[Capacity * PassCount];
					exclusive = new long[Capacity * PassCount];
					maxTicks = new long[Capacity * PassCount];
					calls = new int[Capacity * PassCount];
#if CAMEO_DEV_LOGGING
					tickMicros = new SimAggBuckets();
					tickBytes = new SimAggBuckets();
					moduleBytes = new long[Capacity];
#endif
				}

				enabled = true;
				windowNumber = 0;
				Reset();
			}
			else
				enabled = false;
		}

		/// <summary>Clears every counter, the slow records and the open-span state, and starts a new window.</summary>
		public static void Reset()
		{
#if CAMEO_DEV_LOGGING
			MoveSearchMetrics.Reset();
			allocationCount = allocationDropped = 0;
			orderBytes = renderBytes = 0;
			orderCalls = renderCalls = 0;
			ResetProbeStack();
#endif
			depth = 0;
			chainChild = 0;
			chainDepth = 0;
			ClearWindow();
		}

		/// <summary>
		/// Starts a new window and leaves the span stack alone. TakeWindow uses this. A flush runs inside the WorldTick span and the
		/// trait span that calls it, and those spans keep their place, so their exclusive time stays right. Each span is recorded in
		/// the window it closes in. The tick in progress keeps its bot accumulators (tickBotTicks, tickBotBytes), so a tick is
		/// counted once, at EndTick, whichever actors ticked before the flush.
		/// </summary>
		static void ClearWindow()
		{
			if (inclusive != null)
			{
				Array.Clear(inclusive);
				Array.Clear(exclusive);
				Array.Clear(maxTicks);
				Array.Clear(calls);
#if CAMEO_DEV_LOGGING
				tickMicros?.Clear();
				tickBytes?.Clear();
				if (moduleBytes != null)
					Array.Clear(moduleBytes);

				if (exclusiveBytes != null)
				{
					Array.Clear(exclusiveBytes);
					Array.Clear(sampledCalls);
				}
#endif
			}

			pathRebuilds?.Clear();
			Array.Clear(SlowTable);
			slowCount = 0;
			slowMinTicks = 0;
			overflowCalls = 0;
			windowWorldTicks = 0;
#if CAMEO_DEV_LOGGING
			callbackCount = 0;
			// tickBotTicks and tickBotBytes belong to the tick in progress (BeginTick and EndTick clear them), so they are kept here.
			windowBotBytes = 0;
			probeReads = 0;
			probeWorldBytes = 0;
			probeTicks = 0;
			gaugeByName.Clear();
			gaugeInOrder.Clear();
#endif
			windowStartTick = currentTick;
			windowStartStamp = Stopwatch.GetTimestamp();
			gcStartPauseTicks = GC.GetTotalPauseDuration().Ticks;
			gcStartAllocated = GC.GetTotalAllocatedBytes(false);
			gcStartGen0 = GC.CollectionCount(0);
			gcStartGen1 = GC.CollectionCount(1);
			gcStartGen2 = GC.CollectionCount(2);
		}

		// ---- explicit spans -----------------------------------------------------------------------------

		/// <summary>Opens a span. Returns 0 when aggregation is off; pass the result to End unchanged.</summary>
		public static long Begin()
		{
			if (!enabled)
				return 0;

			if (depth < MaxDepth)
				ChildStack[depth] = 0;

#if CAMEO_DEV_LOGGING
			if (allocProbe && depth < MaxDepth)
			{
				ByteChild[depth] = 0;
				ByteStart[depth] = GC.GetAllocatedBytesForCurrentThread();
				probeReads++;
			}
#endif
			depth++;
			return Stopwatch.GetTimestamp();
		}

		public static void End(long start, SimPass pass, object owner)
		{
			if (start != 0)
				End(start, pass, owner?.GetType());
		}

		/// <summary>Closes a span opened by Begin. A span that was opened while aggregation was on is closed even if it has been switched off since.</summary>
		public static void End(long start, SimPass pass, Type type)
		{
			if (start == 0)
				return;

			var incl = Stopwatch.GetTimestamp() - start;
			long child = 0;
#if CAMEO_DEV_LOGGING
			long exclBytes = -1;
#endif
			if (depth > 0)
			{
				depth--;
				if (depth < MaxDepth)
				{
					child = ChildStack[depth];
#if CAMEO_DEV_LOGGING
					if (allocProbe && ByteStart[depth] >= 0)
					{
						var inclBytes = GC.GetAllocatedBytesForCurrentThread() - ByteStart[depth];
						probeReads++;
						ByteStart[depth] = -1;
						exclBytes = Math.Max(0, inclBytes - ByteChild[depth]);
						if (depth > 0 && depth - 1 < MaxDepth)
							ByteChild[depth - 1] += inclBytes;

						if (depth == chainDepth)
							chainBytesChild += inclBytes;

						if (pass == SimPass.WorldTick)
							probeWorldBytes += inclBytes;
					}
#endif
				}
			}

			if (depth > 0 && depth - 1 < MaxDepth)
				ChildStack[depth - 1] += incl;

			// A span directly inside the running chain item is that item's child; deeper ones are already inside a span that is.
			if (depth == chainDepth)
				chainChild += incl;

			if (!enabled)
				return;

			var slot = SlotFor(type);
			Record(pass, slot, incl, Math.Max(0, incl - child));
#if CAMEO_DEV_LOGGING
			if (exclBytes >= 0)
			{
				exclusiveBytes[slot * PassCount + (int)pass] += exclBytes;
				sampledCalls[slot * PassCount + (int)pass]++;
			}

			if (pass == SimPass.FrameEnd)
				Boarding.Flush(start, incl);
#endif
		}

		/// <summary>The type that identifies a frame-end action: its closure class (nested in the declaring type) or its declaring type.</summary>
		public static Type OwnerOf(Delegate action)
		{
			return action.Target?.GetType() ?? action.Method.DeclaringType;
		}

		public static long BeginPathRebuild() => enabled ? Stopwatch.GetTimestamp() : 0;

		public static void EndPathRebuild(long start, string caller, int dirtyGrids)
		{
			if (start == 0)
				return;

			var elapsed = Stopwatch.GetTimestamp() - start;
			pathRebuilds ??= new(StringComparer.Ordinal);
			var totals = pathRebuilds.GetValueOrDefault(caller);
			if (dirtyGrids > 0)
			{
				totals.DirtyGrids += dirtyGrids;
				totals.GridTicks += elapsed;
			}
			else
			{
				totals.DomainTicks += elapsed;
				totals.DomainCalls++;
			}

			pathRebuilds[caller] = totals;
		}

		// ---- the simulation step -----------------------------------------------------------------------

		/// <summary>Opens the WorldTick root span for the given world tick. Returns 0 when off.</summary>
		public static long BeginTick(int worldTick)
		{
			if (!enabled)
				return 0;

			// A span left open by an exception must not leak into the next tick.
			depth = 0;
			chainChild = 0;
			chainDepth = 0;
			currentTick = worldTick;
#if CAMEO_DEV_LOGGING
			allocationStart = GC.GetAllocatedBytesForCurrentThread();
			tickBotTicks = 0;
			tickBotBytes = 0;
			if (allocProbeArmed)
			{
				allocProbe = worldTick % ProbeTickPeriod == 0;
				if (allocProbe)
				{
					ResetProbeStack();
					probeTicks++;
				}
			}
#endif
			return Begin();
		}

		public static void EndTick(long start)
		{
			if (start == 0)
				return;

			End(start, SimPass.WorldTick, typeof(World));
			windowWorldTicks++;
#if CAMEO_DEV_LOGGING
			if (allocationCount < allocationRows.Length)
				allocationRows[allocationCount++] = (currentTick, GC.GetAllocatedBytesForCurrentThread() - allocationStart,
					orderBytes, orderCalls, renderBytes, renderCalls);
			else
				allocationDropped++;

			orderBytes = renderBytes = 0;
			orderCalls = renderCalls = 0;
			tickMicros.Add(tickBotTicks * 1000000 / Stopwatch.Frequency);
			tickBytes.Add(tickBotBytes);
			windowBotBytes += tickBotBytes;
			tickBotTicks = 0;
			tickBotBytes = 0;
#endif
		}

#if CAMEO_DEV_LOGGING
		/// <summary>DEV only (M5/M6): the bytes this thread has allocated, read at a bot-module span start; 0 when aggregation is off.</summary>
		public static long BeginBotModuleBytes() => enabled ? GC.GetAllocatedBytesForCurrentThread() : 0;

		/// <summary>
		/// DEV only (M5/M6): closes a bot-module span opened by Begin and BeginBotModuleBytes. The span's time and bytes
		/// join the current world tick (summed over every bot and module of that tick) and the module type's byte total.
		/// </summary>
		public static void EndBotModule(long start, long bytesStart, object owner)
		{
			if (start == 0)
				return;

			var now = Stopwatch.GetTimestamp();
			var bytes = GC.GetAllocatedBytesForCurrentThread() - bytesStart;
			End(start, SimPass.BotModule, owner);
			tickBotTicks += now - start;
			tickBotBytes += bytes;
			moduleBytes[SlotFor(owner?.GetType())] += bytes;
		}

		/// <summary>ALLOC-TRAIT-PROBE-01, DEV only: true while the per-type allocation rows are being collected.</summary>
		public static bool AllocProbeOn => allocProbeArmed;

		/// <summary>
		/// ALLOC-TRAIT-PROBE-01, DEV only. Switches the per-type allocation rows on or off; off by default, and off when aggregation
		/// has never been enabled. Call it after Enable(true). It reads allocation counters only and no game state.
		/// Only every seventh world tick is read, so the rows are a sample: multiply by the period for a window total.
		/// </summary>
		public static void EnableAllocProbe(bool on)
		{
			allocProbe = allocProbeArmed = false;
			if (!on || inclusive == null)
				return;

			exclusiveBytes ??= new long[Capacity * PassCount];
			sampledCalls ??= new int[Capacity * PassCount];
			Array.Clear(exclusiveBytes);
			Array.Clear(sampledCalls);
			ResetProbeStack();
			probeReads = 0;
			probeWorldBytes = 0;
			probeTicks = 0;

			// The cost of one read on this machine, measured once, so that every window can state what the probe cost.
			const int Samples = 100000;
			long sum = 0;
			var start = Stopwatch.GetTimestamp();
			for (var i = 0; i < Samples; i++)
				sum += GC.GetAllocatedBytesForCurrentThread();

			probeNsPerRead = sum < 0 ? 0 : (Stopwatch.GetTimestamp() - start) * 1e9 / Stopwatch.Frequency / Samples;
			// Until the first BeginTick decides, spans are read: a test or a caller without world ticks still gets rows.
			allocProbe = allocProbeArmed = true;
		}

		/// <summary>
		/// ALLOC-TRAIT-PROBE-01, DEV only. A chain that runs inside another chain's item (a child activity ticked by its parent) calls this
		/// before it starts and RestoreChainBytes when it has ended, so the outer item keeps its own bytes. No counter is read.
		/// </summary>
		public static (long Start, long First, long Child) SaveChainBytes() =>
			allocProbe ? (chainBytesStart, chainBytesFirst, chainBytesChild) : (-1, -1, 0);

		/// <summary>Puts the outer chain item back; everything the inner chain covered counts as a child of the outer item.</summary>
		public static void RestoreChainBytes((long Start, long First, long Child) outer)
		{
			if (!allocProbe || outer.Start < 0 || chainBytesFirst < 0)
				return;

			var inner = chainBytesStart - chainBytesFirst;
			chainBytesStart = outer.Start;
			chainBytesFirst = outer.First;
			chainBytesChild = outer.Child + Math.Max(0, inner);
		}

		// No span or chain item is open as far as the probe knows: an End or RecordChain without its own start records no bytes.
		static void ResetProbeStack()
		{
			Array.Fill(ByteStart, -1L);
			chainBytesStart = chainBytesFirst = -1;
			chainBytesChild = 0;
		}

		// The rows by exclusive bytes, how much of the world tick they explain, and what the probe itself cost in this window.
		// The cost counts every read of the window (also those outside the world tick) against the world tick time, so it is an upper bound.
		static void AddAllocRows(List<string> lines, List<int> cells, int topRows, long worldTicks)
		{
			long listed = 0;
			foreach (var i in cells)
				if (RunsInsideWorldTick((SimPass)(i % PassCount)))
					listed += exclusiveBytes[i];

			var costMs = probeReads * probeNsPerRead / 1e6;
			var worldMs = Ms(worldTicks);
			lines.Add(FormattableString.Invariant($"alloc_probe world_b={probeWorldBytes} listed_b={listed} reads={probeReads} sample_ticks={probeTicks} period={ProbeTickPeriod}")
				+ " ns_per_read=" + F(probeNsPerRead) + " est_cost_ms=" + F(costMs)
				+ " pct_of_world_tick=" + F(worldMs > 0 ? costMs * 100 / worldMs : 0));

			cells.Sort((a, b) => exclusiveBytes[b].CompareTo(exclusiveBytes[a]));
			for (var k = 0; k < cells.Count && k < topRows && exclusiveBytes[cells[k]] > 0; k++)
			{
				var i = cells[k];
				lines.Add(FormattableString.Invariant(
					$"alloc_row {(SimPass)(i % PassCount)} {TypeName(i / PassCount)} calls={calls[i]} sampled_calls={sampledCalls[i]} excl_b={exclusiveBytes[i]} per_call_b={exclusiveBytes[i] / Math.Max(1, sampledCalls[i])}"));
			}
		}

		/// <summary>DEV only (M5): records one sample of a named gauge for the current window. Keeps the max and the last sample; no-op when off.</summary>
		public static void Gauge(string name, long value)
		{
			if (!enabled)
				return;

			if (!gaugeByName.TryGetValue(name, out var g))
			{
				g = new GaugeWindow { Name = name };
				gaugeByName.Add(name, g);
				gaugeInOrder.Add(g);
			}

			if (g.Samples == 0 || value > g.Max)
				g.Max = value;

			g.Last = value;
			g.Samples++;
		}

		static void AddGauges(List<string> lines)
		{
			foreach (var g in gaugeInOrder)
				lines.Add("gauge " + g.Name + " samples=" + g.Samples.ToString(CultureInfo.InvariantCulture)
					+ " max=" + g.Max.ToString(CultureInfo.InvariantCulture)
					+ " last=" + g.Last.ToString(CultureInfo.InvariantCulture));
		}

		// Record a completed world step and all order attempts and frames since the previous step.
		static readonly (int Tick, long World, long Orders, int Attempts, long Render, int Frames)[] allocationRows =
			new (int, long, long, int, long, int)[1024];
		static long allocationStart, orderBytes, renderBytes;
		static int allocationCount, allocationDropped, orderCalls, renderCalls;

		internal static long StartPassBytes() => enabled ? GC.GetAllocatedBytesForCurrentThread() : -1;

		internal static void EndPassBytes(long start, SimPass pass)
		{
			if (!enabled || start < 0)
				return;

			var bytes = GC.GetAllocatedBytesForCurrentThread() - start;
			if (pass == SimPass.Orders)
			{
				orderBytes += bytes;
				orderCalls++;
			}
			else if (pass == SimPass.Render)
			{
				renderBytes += bytes;
				renderCalls++;
			}
		}

		static void AddBotTickAggregate(List<string> lines)
		{
			for (var i = 0; i < allocationCount; i++)
			{
				var r = allocationRows[i];
				lines.Add(FormattableString.Invariant($"tick_alloc tick={r.Tick} world_b={r.World} orders_b={r.Orders} attempts={r.Attempts} render_b={r.Render} frames={r.Frames}"));
			}

			if (allocationDropped != 0)
				lines.Add(FormattableString.Invariant($"tick_alloc_cap dropped={allocationDropped}"));

			allocationCount = allocationDropped = 0;
			lines.Add("bot_tick_agg ticks=" + tickMicros.Total.ToString(CultureInfo.InvariantCulture)
				+ " overflow_ticks=" + tickMicros.Overflow.ToString(CultureInfo.InvariantCulture)
				+ " max_us=" + tickMicros.Max.ToString(CultureInfo.InvariantCulture)
				+ " p50_us_le=" + tickMicros.Percentile(50).ToString(CultureInfo.InvariantCulture)
				+ " p95_us_le=" + tickMicros.Percentile(95).ToString(CultureInfo.InvariantCulture)
				+ " p99_us_le=" + tickMicros.Percentile(99).ToString(CultureInfo.InvariantCulture));

			lines.Add("bot_tick_agg_alloc total_b=" + windowBotBytes.ToString(CultureInfo.InvariantCulture)
				+ " overflow_ticks=" + tickBytes.Overflow.ToString(CultureInfo.InvariantCulture)
				+ " max_b=" + tickBytes.Max.ToString(CultureInfo.InvariantCulture)
				+ " p50_b_le=" + tickBytes.Percentile(50).ToString(CultureInfo.InvariantCulture)
				+ " p95_b_le=" + tickBytes.Percentile(95).ToString(CultureInfo.InvariantCulture)
				+ " p99_b_le=" + tickBytes.Percentile(99).ToString(CultureInfo.InvariantCulture));

			// Top 16 module types by bytes: a selection pass, no sort.
			var taken = new bool[slotCount];
			for (var k = 0; k < 16; k++)
			{
				var best = -1;
				for (var slot = 0; slot < slotCount; slot++)
					if (!taken[slot] && moduleBytes[slot] > 0 && (best < 0 || moduleBytes[slot] > moduleBytes[best]))
						best = slot;
				if (best < 0)
					break;

				taken[best] = true;
				lines.Add("bot_module_alloc type=" + TypeName(best)
					+ " bytes=" + moduleBytes[best].ToString(CultureInfo.InvariantCulture)
					+ " calls=" + calls[best * PassCount + (int)SimPass.BotModule].ToString(CultureInfo.InvariantCulture)
					+ " total_ms=" + F(Ms(inclusive[best * PassCount + (int)SimPass.BotModule])));
			}
		}
#endif

		// ---- chain timing (PerfTickLogger) -----------------------------------------------------------

		/// <summary>Called by PerfTickLogger.GetTimestamp when on: a new chain loop starts here.</summary>
		public static void StartChain()
		{
			chainChild = 0;
			chainDepth = depth;
#if CAMEO_DEV_LOGGING
			if (allocProbe)
			{
				chainBytesChild = 0;
				chainBytesStart = chainBytesFirst = GC.GetAllocatedBytesForCurrentThread();
				probeReads++;
			}
#endif
		}

		/// <summary>Called by PerfTickLogger.LogLongTick when on: closes the chain item that ran for the given ticks.</summary>
		public static void RecordChain(string passName, object item, long incl)
		{
			var excl = incl - chainChild;
			chainChild = 0;
			var pass = PassFromName(passName);
			var slot = SlotFor(item?.GetType());
			Record(pass, slot, incl, excl < 0 ? 0 : excl);
#if CAMEO_DEV_LOGGING
			if (allocProbe && chainBytesStart >= 0)
			{
				var now = GC.GetAllocatedBytesForCurrentThread();
				probeReads++;
				exclusiveBytes[slot * PassCount + (int)pass] += Math.Max(0, now - chainBytesStart - chainBytesChild);
				sampledCalls[slot * PassCount + (int)pass]++;
				chainBytesStart = now;
				chainBytesChild = 0;
			}
#endif
		}

		static SimPass PassFromName(string name)
		{
			switch (name)
			{
				case "Activity": return SimPass.Activity;
				case "Trait": return SimPass.Trait;
				case "Effect": return SimPass.Effect;
				case "Render": return SimPass.Render;
				default: return SimPass.Other;
			}
		}

		// ---- recording ------------------------------------------------------------------------------------

		static int SlotFor(Type type)
		{
			if (type == null)
				return 0;

			if (SlotOf.TryGetValue(type, out var slot))
				return slot;

			if (slotCount >= Capacity)
				return 0;

			slot = slotCount++;
			SlotType[slot] = type;
			SlotOf[type] = slot;
			return slot;
		}

		static void Record(SimPass pass, int slot, long incl, long excl)
		{
			if (slot == 0 && slotCount >= Capacity)
				overflowCalls++;

			var i = slot * PassCount + (int)pass;
			calls[i]++;
			inclusive[i] += incl;
			exclusive[i] += excl;
			if (incl > maxTicks[i])
				maxTicks[i] = incl;

			if (incl > slowMinTicks)
				InsertSlow(incl, slot, pass);
		}

		static void InsertSlow(long ticks, int slot, SimPass pass)
		{
			var entry = new SlowCall { Ticks = ticks, Slot = slot, Pass = pass, Tick = currentTick };
			if (slowCount < SlowRecords)
				SlowTable[slowCount++] = entry;
			else
			{
				var min = 0;
				for (var k = 1; k < SlowRecords; k++)
					if (SlowTable[k].Ticks < SlowTable[min].Ticks)
						min = k;

				SlowTable[min] = entry;
			}

			if (slowCount < SlowRecords)
			{
				slowMinTicks = 0;
				return;
			}

			var lowest = SlowTable[0].Ticks;
			for (var k = 1; k < SlowRecords; k++)
				if (SlowTable[k].Ticks < lowest)
					lowest = SlowTable[k].Ticks;

			slowMinTicks = lowest;
		}

		// ---- reading --------------------------------------------------------------------------------------

		/// <summary>Per-pass totals of the current window. Exclusive sums do not double count; the WorldTick row is the whole step.</summary>
		public static (long Calls, long InclusiveTicks, long ExclusiveTicks, long MaxTicks) PassTotals(SimPass pass)
		{
			if (inclusive == null)
				return default;

			long c = 0, incl = 0, excl = 0, max = 0;
			for (var slot = 0; slot < slotCount; slot++)
			{
				var i = slot * PassCount + (int)pass;
				c += calls[i];
				incl += inclusive[i];
				excl += exclusive[i];
				if (maxTicks[i] > max)
					max = maxTicks[i];
			}

			return (c, incl, excl, max);
		}

		static bool RunsInsideWorldTick(SimPass pass)
		{
			return pass == SimPass.Activity || pass == SimPass.Trait || pass == SimPass.Effect
				|| pass == SimPass.BotModule || pass == SimPass.FrameEnd || pass == SimPass.ProductionListener;
		}

		static double Ms(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

		static string F(double value) => value.ToString("F3", CultureInfo.InvariantCulture);

		static string TypeName(int slot)
		{
			if (slot == 0)
				return "(none)";

			return SlotType[slot]?.FullName ?? "(unknown)";
		}

		/// <summary>
		/// Formats the current window as single-line key=value records and starts the next window.
		/// The caller adds its own scale fields (actor counts, trigger counts) through <paramref name="scale"/>.
		/// Lines: window, gc, scale, pass (one per pass), row (top rows by exclusive time), slow (rotating records), unattributed.
		/// </summary>
		public static List<string> TakeWindow(int topRows, IEnumerable<KeyValuePair<string, long>> scale)
		{
			var lines = new List<string>();
			if (inclusive == null)
				return lines;

			var now = Stopwatch.GetTimestamp();
			var wallMs = Ms(now - windowStartStamp);
			var world = PassTotals(SimPass.WorldTick);
			windowNumber++;

			lines.Add("window n=" + windowNumber.ToString(CultureInfo.InvariantCulture)
				+ " tick_from=" + windowStartTick.ToString(CultureInfo.InvariantCulture)
				+ " tick_to=" + currentTick.ToString(CultureInfo.InvariantCulture)
				+ " world_ticks=" + windowWorldTicks.ToString(CultureInfo.InvariantCulture)
				+ " wall_ms=" + F(wallMs)
				+ " world_tick_total_ms=" + F(Ms(world.InclusiveTicks))
				+ " world_tick_mean_ms=" + F(world.Calls == 0 ? 0 : Ms(world.InclusiveTicks) / world.Calls)
				+ " world_tick_max_ms=" + F(Ms(world.MaxTicks)));

			var pause = TimeSpan.FromTicks(GC.GetTotalPauseDuration().Ticks - gcStartPauseTicks).TotalMilliseconds;
			var heap = GC.GetGCMemoryInfo();
			lines.Add("gc gen0=" + (GC.CollectionCount(0) - gcStartGen0).ToString(CultureInfo.InvariantCulture)
				+ " gen1=" + (GC.CollectionCount(1) - gcStartGen1).ToString(CultureInfo.InvariantCulture)
				+ " gen2=" + (GC.CollectionCount(2) - gcStartGen2).ToString(CultureInfo.InvariantCulture)
				+ " pause_ms=" + F(pause)
				+ " alloc_mb=" + F((GC.GetTotalAllocatedBytes(false) - gcStartAllocated) / 1048576.0)
				+ " heap_mb=" + F(heap.HeapSizeBytes / 1048576.0)
				+ " fragmented_mb=" + F(heap.FragmentedBytes / 1048576.0));

			if (scale != null)
			{
				var scaleLine = "scale";
				foreach (var kv in scale)
					scaleLine += " " + kv.Key + "=" + kv.Value.ToString(CultureInfo.InvariantCulture);

				lines.Add(scaleLine);
			}

			long insideExcl = 0;
			for (var p = 0; p < PassCount; p++)
			{
				var pass = (SimPass)p;
				var t = PassTotals(pass);
				if (t.Calls == 0)
					continue;

				if (RunsInsideWorldTick(pass))
					insideExcl += t.ExclusiveTicks;

				lines.Add("pass " + pass + " calls=" + t.Calls.ToString(CultureInfo.InvariantCulture)
					+ " incl_ms=" + F(Ms(t.InclusiveTicks)) + " excl_ms=" + F(Ms(t.ExclusiveTicks)) + " max_ms=" + F(Ms(t.MaxTicks)));
			}

			// What World.Tick spent that no row accounts for: the per-actor loop itself, delegates, anything not hooked.
			lines.Add("unattributed world_tick_ms=" + F(Ms(world.InclusiveTicks - insideExcl))
				+ " attributed_ms=" + F(Ms(insideExcl)));

			var cells = new List<int>();
			for (var slot = 0; slot < slotCount; slot++)
				for (var p = 0; p < PassCount; p++)
				{
					var i = slot * PassCount + p;
					if (calls[i] > 0 && p != (int)SimPass.WorldTick)
						cells.Add(i);
				}

			cells.Sort((a, b) => exclusive[b].CompareTo(exclusive[a]));
			for (var k = 0; k < cells.Count && k < topRows; k++)
			{
				var i = cells[k];
				lines.Add("row " + (SimPass)(i % PassCount) + " " + TypeName(i / PassCount)
					+ " calls=" + calls[i].ToString(CultureInfo.InvariantCulture)
					+ " incl_ms=" + F(Ms(inclusive[i])) + " excl_ms=" + F(Ms(exclusive[i]))
					+ " max_ms=" + F(Ms(maxTicks[i]))
					+ " mean_us=" + F(Ms(inclusive[i]) * 1000.0 / calls[i]));
			}

#if CAMEO_DEV_LOGGING
			if (allocProbeArmed)
				AddAllocRows(lines, cells, topRows, world.InclusiveTicks);
#endif

			if (pathRebuilds != null)
				foreach (var (caller, totals) in pathRebuilds)
					lines.Add("path_rebuild caller=" + caller
						+ " dirty_grids=" + totals.DirtyGrids.ToString(CultureInfo.InvariantCulture)
						+ " grid_rebuild_ms=" + F(Ms(totals.GridTicks))
						+ " domain_rebuilds=" + totals.DomainCalls.ToString(CultureInfo.InvariantCulture)
						+ " domain_rebuild_ms=" + F(Ms(totals.DomainTicks)));

			for (var slot = 0; slot < slotCount; slot++)
			{
				var i = slot * PassCount + (int)SimPass.ProductionListener;
				if (calls[i] > 0)
					lines.Add("production_listener type=" + TypeName(slot)
						+ " calls=" + calls[i].ToString(CultureInfo.InvariantCulture)
						+ " total_ms=" + F(Ms(inclusive[i])) + " max_ms=" + F(Ms(maxTicks[i])));
			}

			var slow = new List<SlowCall>(SlowTable.AsSpan(0, slowCount).ToArray());
			slow.Sort((a, b) => b.Ticks.CompareTo(a.Ticks));
			foreach (var s in slow)
				lines.Add("slow " + s.Pass + " " + TypeName(s.Slot) + " ms=" + F(Ms(s.Ticks))
					+ " tick=" + s.Tick.ToString(CultureInfo.InvariantCulture));

			if (overflowCalls > 0)
				lines.Add("overflow calls=" + overflowCalls.ToString(CultureInfo.InvariantCulture) + " capacity=" + Capacity.ToString(CultureInfo.InvariantCulture));

#if CAMEO_DEV_LOGGING
			for (var i = 0; i < callbackCount; i++)
			{
				var row = callbacks[i];
				lines.Add(FormattableString.Invariant($"callback family={row.Family} tick={row.Tick} us={row.Us} jit_us={row.JitUs} gc_pause_us={row.PauseUs}"));
			}

			AddBotTickAggregate(lines);
			AddGauges(lines);
			MoveSearchMetrics.Drain(lines);
#endif
			ClearWindow();
			return lines;
		}
	}
}
