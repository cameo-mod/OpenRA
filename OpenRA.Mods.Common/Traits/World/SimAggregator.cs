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
using System.Globalization;
using System.Linq;
using OpenRA.Graphics;
using OpenRA.Support;
using OpenRA.Traits;

namespace OpenRA.Mods.Common.Traits
{
	[TraitLocation(SystemActors.World)]
	[Desc("DEV only (SIM-AGG-01). Aggregates simulation time by pass and by trait, activity and effect type, and writes one window of",
		"records to its own log channel every WindowTicks ticks (one flush per window, nothing per tick). Does nothing unless Enabled;",
		"a release build leaves it off and pays one static bool read per timed call.")]
	public class SimAggregatorInfo : TraitInfo
	{
		[Desc("Switch the aggregation on. Off by default; only the DEV build's yaml turns it on.")]
		public readonly bool Enabled = false;

		[Desc("World ticks per window. A flush costs a few hundred microseconds once per window.")]
		public readonly int WindowTicks = 600;

		[Desc("How many rows by exclusive time each window lists.")]
		public readonly int TopRows = 40;

		[Desc("Log channel and file name stem.")]
		public readonly string LogChannel = "sim_agg";

		[Desc("ALLOC-TRAIT-PROBE-01, DEV builds only: also list the bytes allocated per trait, activity and effect type in each window.",
			"Off by default. The environment variable CAMEO_SIMAGG_ALLOC=1 switches it on for one run without a yaml change.")]
		public readonly bool AllocByType = false;

		public override object Create(ActorInitializer init) { return new SimAggregator(this); }
	}

	public class SimAggregator : IWorldLoaded, ITick, INotifyActorDisposing
	{
		readonly SimAggregatorInfo info;
		int ticksInWindow;
		bool running;

		public SimAggregator(SimAggregatorInfo info)
		{
			this.info = info;
		}

		void IWorldLoaded.WorldLoaded(World w, WorldRenderer wr)
		{
			// The shellmap and the editor tick too; only a game is measured.
			if (!info.Enabled || w.Type != WorldType.Regular)
				return;

			Log.AddChannel(info.LogChannel, info.LogChannel + ".log");

			// SimAgg is static and outlives a world: Enable(true) clears every counter, the slow records, the open spans and
			// the window number, so nothing from the shellmap or an earlier game leaks into this one.
			SimAgg.Enable(true);
			running = true;
#if CAMEO_DEV_LOGGING
			SimAgg.EnableAllocProbe(info.AllocByType || System.Environment.GetEnvironmentVariable("CAMEO_SIMAGG_ALLOC") == "1");
#endif
			Log.Write(info.LogChannel, "start window_ticks=" + info.WindowTicks.ToString(CultureInfo.InvariantCulture)
				+ " top_rows=" + info.TopRows.ToString(CultureInfo.InvariantCulture)
				+ " timestamp_frequency=" + System.Diagnostics.Stopwatch.Frequency.ToString(CultureInfo.InvariantCulture));
		}

		void ITick.Tick(Actor self)
		{
			if (!running || ++ticksInWindow < info.WindowTicks)
				return;

			ticksInWindow = 0;
			Flush(self.World);
		}

		void INotifyActorDisposing.Disposing(Actor self)
		{
			if (!running)
				return;

			// The partial last window, then off: nothing keeps timing after the game.
			Flush(self.World);
			running = false;
#if CAMEO_DEV_LOGGING
			SimAgg.EnableAllocProbe(false);
#endif
			SimAgg.Enable(false);
		}

		void Flush(World world)
		{
			foreach (var line in SimAgg.TakeWindow(info.TopRows, Scale(world)))
				Log.Write(info.LogChannel, line);
		}

		// The scale of the game this window ran at, so a time can be read per actor, per effect, per trigger.
		static IEnumerable<KeyValuePair<string, long>> Scale(World world)
		{
			yield return new KeyValuePair<string, long>("actors", world.Actors.Count());
			yield return new KeyValuePair<string, long>("effects", world.Effects.Count());
			yield return new KeyValuePair<string, long>("players", world.Players.Length);
			yield return new KeyValuePair<string, long>("map_cells", (long)world.Map.MapSize.Width * world.Map.MapSize.Height);

			if (world.ActorMap is ActorMap actorMap)
			{
				yield return new KeyValuePair<string, long>("trig_prox_active", actorMap.ActiveProximityTriggers);
				yield return new KeyValuePair<string, long>("trig_cell_active", actorMap.ActiveCellTriggers);
				yield return new KeyValuePair<string, long>("trig_created", actorMap.CreatedTriggers);
				yield return new KeyValuePair<string, long>("trig_prox_removed", actorMap.RemovedProximityTriggers);
				yield return new KeyValuePair<string, long>("trig_cell_removed", actorMap.RemovedCellTriggers);
			}
		}
	}
}
