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
using System.Collections.Immutable;
using System.Linq;
using OpenRA.Traits;

namespace OpenRA.Mods.Common.Traits
{
	[TraitLocation(SystemActors.Player)]
	[Desc("Manages build limits and pre-requisites.", " Attach this to the player actor.")]
	public class TechTreeInfo : TraitInfo
	{
		public override object Create(ActorInitializer init) { return new TechTree(init); }
	}

	public class TechTree
	{
		readonly List<Watcher> watchers = [];

		// PERF-PREREQ-SCAN-01: the owned prerequisites of one bot visit. Closed (the default) every question scans the world, as before.
		readonly OwnedPrerequisiteVisit ownedVisit = new();

		public TechTree(ActorInitializer init)
		{
			Owner = init.Self.Owner;
			init.World.ActorAdded += ActorChanged;
			init.World.ActorRemoved += ActorChanged;
		}

		public void ActorChanged(Actor a)
		{
			// PERF-PREREQ-SCAN-01: any actor that enters, leaves or reports a change drops the visit's answer, whoever owns it.
			ownedVisit.Invalidate();
			var bis = a.Info.TraitInfos<BuildableInfo>();
			if (a.Owner == Owner && (a.Info.HasTraitInfo<ITechTreePrerequisiteInfo>() || bis.Any(bi => bi.BuildLimit > 0)))
				Update();
		}

		// JIT-WARM-02: compiled fully at its first call (the first player actors), so its loop is not compiled again during play.
		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
		public void Update()
		{
			ownedVisit.Invalidate();
			var ownedPrerequisites = GatherOwnedPrerequisites(Owner);
			foreach (var w in watchers)
				w.Update(ownedPrerequisites);
		}

		public void Add(string key, ImmutableArray<string> prerequisites, int limit, ITechTreeElement tte)
		{
			watchers.Add(new Watcher(key, prerequisites, limit, tte));
		}

		public void Remove(string key)
		{
			watchers.RemoveAll(x => x.Key == key);
		}

		public void Remove(ITechTreeElement tte)
		{
			watchers.RemoveAll(x => x.RegisteredBy == tte);
		}

		/// <summary>
		/// PERF-PREREQ-SCAN-01: opens the scope of one bot visit for this player. Inside it the first HasPrerequisites scans the world and the
		/// later ones read that answer, until an actor change, Update, EndVisit or the next world tick drops it. Not nested: a second call restarts.
		/// </summary>
		public void BeginVisit()
		{
			ownedVisit.Begin(Owner?.World.WorldTick ?? -1);
		}

		public void EndVisit()
		{
#if CAMEO_DEV_LOGGING
			// DEV proof of the scope: the answer still held at the end of the visit must equal a fresh scan.
			var kept = ownedVisit.Cached(Owner?.World.WorldTick ?? -1);
			if (kept != null && !OwnedPrerequisiteVisit.Same(kept, GatherOwnedPrerequisites(Owner)))
				Log.Write("debug", $"PREREQ-SCAN-01 MISMATCH player={Owner.InternalName} tick={Owner.World.WorldTick}");
#endif
			ownedVisit.End();
		}

		public bool HasPrerequisites(IEnumerable<string> prerequisites)
		{
			var tick = Owner?.World.WorldTick ?? -1;
			var ownedPrereqs = ownedVisit.Cached(tick) ?? ownedVisit.Keep(tick, GatherOwnedPrerequisites(Owner));
			return prerequisites.All(p => !(p.Replace("~", "").StartsWith('!')
					^ !ownedPrereqs.ContainsKey(p.Replace("!", "").Replace("~", ""))));
		}

#if CAMEO_DEV_LOGGING
		[System.ThreadStatic] static long scans;
		[System.ThreadStatic] static long scanBytes;
		[System.ThreadStatic] static int scanDepth;

		public static (long Count, long Bytes) ScanTotals => (scans, scanBytes);

		readonly struct ScanScope : System.IDisposable
		{
			readonly long start;

			public ScanScope(bool active)
			{
				start = active ? System.GC.GetAllocatedBytesForCurrentThread() : -1;
				if (active)
				{
					scans++;
					scanDepth++;
				}
			}

			public void Dispose()
			{
				if (start >= 0 && --scanDepth == 0)
					scanBytes += System.GC.GetAllocatedBytesForCurrentThread() - start;
			}
		}
#endif

		static Dictionary<string, int> GatherOwnedPrerequisites(Player player)
		{
#if CAMEO_DEV_LOGGING
			using var scan = new ScanScope(player != null);
#endif
			var ret = new Dictionary<string, int>();
			if (player == null)
				return ret;

			// Add all actors that provide prerequisites
			var prerequisites = player.World.ActorsWithTrait<ITechTreePrerequisite>()
				.Where(a => a.Actor.Owner == player && a.Actor.IsInWorld && !a.Actor.IsDead);

			foreach (var b in prerequisites)
			{
				foreach (var p in b.Trait.ProvidesPrerequisites)
				{
					// Ignore bogus prerequisites
					if (p == null)
						continue;

					ret.TryGetValue(p, out var count);
					ret[p] = count + 1;
				}
			}

			// Add buildables that have a build limit set and are not already in the list
			var buildables = player.World.ActorsWithTrait<Buildable>()
				.Where(a =>
					a.Actor.Owner == player &&
					a.Actor.IsInWorld &&
					!a.Actor.IsDead &&
					!ret.ContainsKey(a.Actor.Info.Name) &&
					a.Actor.Info.TraitInfos<BuildableInfo>().Any(bi => bi.BuildLimit > 0));

			foreach (var buildable in buildables)
			{
				var name = buildable.Actor.Info.Name;
				ret.TryGetValue(name, out var count);
				ret[name] = count + 1;
			}

			return ret;
		}

		public Player Owner { get; }

		sealed class Watcher
		{
			public readonly string Key;
			public ITechTreeElement RegisteredBy { get; }

			// Strings may be either actor type, or "alternate name" key
			readonly ImmutableArray<string> prerequisites;
			bool hasPrerequisites;
			readonly int limit;
			bool hidden;
			bool initialized = false;

			public Watcher(string key, ImmutableArray<string> prerequisites, int limit, ITechTreeElement watcher)
			{
				Key = key;
				this.prerequisites = prerequisites;
				RegisteredBy = watcher;
				hasPrerequisites = false;
				this.limit = limit;
				hidden = false;
			}

			bool HasPrerequisites(Dictionary<string, int> ownedPrerequisites)
			{
				// PERF: Avoid LINQ.
				foreach (var prereq in prerequisites)
				{
					var withoutTilde = prereq.Replace("~", "");
					if (withoutTilde.StartsWith('!') ^ !ownedPrerequisites.ContainsKey(withoutTilde.Replace("!", "")))
						return false;
				}

				return true;
			}

			bool IsHidden(Dictionary<string, int> ownedPrerequisites)
			{
				// PERF: Avoid LINQ.
				foreach (var prereq in prerequisites)
				{
					if (!prereq.StartsWith('~'))
						continue;
					var withoutTilde = prereq.Replace("~", "");
					if (withoutTilde.StartsWith('!') ^ !ownedPrerequisites.ContainsKey(withoutTilde.Replace("!", "")))
						return true;
				}

				return false;
			}

			public void Update(Dictionary<string, int> ownedPrerequisites)
			{
				var hasReachedLimit = limit > 0 && ownedPrerequisites.TryGetValue(Key, out var count) && count >= limit;

				// The '!' annotation inverts prerequisites: "I'm buildable if this prerequisite *isn't* met"
				var nowHasPrerequisites = !hasReachedLimit && HasPrerequisites(ownedPrerequisites);
				var nowHidden = IsHidden(ownedPrerequisites);

				if (!initialized)
				{
					initialized = true;
					hasPrerequisites = !nowHasPrerequisites;
					hidden = !nowHidden;
				}

				// Hide the item from the UI if a prereq annotated with '~' is not met.
				if (nowHidden && !hidden)
					RegisteredBy.PrerequisitesItemHidden(Key);

				if (!nowHidden && hidden)
					RegisteredBy.PrerequisitesItemVisible(Key);

				if (nowHasPrerequisites && !hasPrerequisites)
					RegisteredBy.PrerequisitesAvailable(Key);

				if (!nowHasPrerequisites && hasPrerequisites)
					RegisteredBy.PrerequisitesUnavailable(Key);

				hidden = nowHidden;
				hasPrerequisites = nowHasPrerequisites;
			}
		}
	}
}
