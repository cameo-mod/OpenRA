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
using System.Diagnostics;

namespace OpenRA.Support
{
	// Simulation thread only. No path, actor or activity reference survives a scope.
	public static class MoveSearchMetrics
	{
		public enum Cause { Initial, Displaced, Blocked, WithoutSelf }
		public struct Sample
		{
			public uint Actor;
			public int Tick, Activity, Parent, Policy, Length, RawLength, MaxDepth, Queries, Stale, Expanded, Edges, Relaxed, Matches, Mismatches, Reused;
			public bool AtGoal;
			public Cause Trigger;
			public long Start, Elapsed, Bytes;
		}

		static readonly Sample[] Rows = new Sample[2048];
		static int count, dropped, serial;
		[ThreadStatic] static int depth;
		[ThreadStatic] static Sample current;
		public static ref Sample Current => ref current;
		public static bool Active => depth == 1;
		public static int NextId() => ++serial;

		public static void Begin(Actor self, int id, int parent, Cause cause, int policy)
		{
			if (++depth != 1)
			{
				current.MaxDepth = Math.Max(current.MaxDepth, depth);
				return;
			}

			current = new Sample { Tick = self.World.WorldTick, Actor = self.ActorID, Activity = id, Parent = parent,
				Trigger = cause, Policy = policy, Length = -1, RawLength = -1, MaxDepth = 1, Start = Stopwatch.GetTimestamp(), Bytes = GC.GetAllocatedBytesForCurrentThread() };
		}

		public static void End()
		{
			if (--depth != 0)
				return;

			current.Elapsed = Stopwatch.GetTimestamp() - current.Start;
			current.Bytes = GC.GetAllocatedBytesForCurrentThread() - current.Bytes;
			if (count < Rows.Length)
				Rows[count++] = current;
			else
				dropped++;
		}

		public static void Reset() => count = dropped = 0;

		public static void Drain(List<string> lines)
		{
			for (var i = 0; i < count; i++)
			{
				ref var r = ref Rows[i];
				lines.Add(FormattableString.Invariant($"move_search tick={r.Tick} actor={r.Actor} activity={r.Activity} parent={r.Parent} cause={r.Trigger} policy={r.Policy} path={r.Length} raw={r.RawLength} max_depth={r.MaxDepth} at_goal={r.AtGoal} queries={r.Queries} pops={r.Expanded + r.Stale} stale={r.Stale} expanded={r.Expanded} edges={r.Edges} relaxed={r.Relaxed} matches={r.Matches} mismatch={r.Mismatches} reused={r.Reused} elapsed={r.Elapsed} frequency={Stopwatch.Frequency} bytes={r.Bytes}"));
			}

			if (dropped > 0)
				lines.Add(FormattableString.Invariant($"move_search dropped={dropped}"));

			Reset();
		}
	}
}
#endif
