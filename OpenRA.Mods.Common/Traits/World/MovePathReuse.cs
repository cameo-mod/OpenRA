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
using OpenRA.Traits;

namespace OpenRA.Mods.Common.Traits
{
	// One direct-mapped table per world. Collisions can only lose opportunities.
	// Only the terrain-only policy may skip work. Other policies are shadow observations.
	public sealed class MovePathReuse
	{
		public readonly record struct Key(int Tick, uint Actor, Player Owner, Locomotor Locomotor, CPos From, SubCell Sub,
			CPos To, BlockedByActor Policy, int Weight, bool Bias, long Revision);

		readonly (Key Query, CPos[] Path)[] slots = new (Key, CPos[])[256];
		public long Revision { get; private set; }

		public void Invalidate(CPos cell)
		{
			if (Revision < long.MaxValue)
				Revision++;
		}

		public void CostChanged(CPos cell, short oldCost, short newCost) => Invalidate(cell);

		CPos[] Match(Key key)
		{
			ref var slot = ref slots[key.Actor % (uint)slots.Length];
			return key.Revision == Revision && Revision != long.MaxValue && slot.Path != null && slot.Query == key ? slot.Path : null;
		}

		public List<CPos> Copy(Key key)
		{
			if (key.Policy != BlockedByActor.None)
				return null;

			var path = Match(key);
			return path == null ? null : new List<CPos>(path);
		}

		public void Remember(Key key, List<CPos> path)
		{
			if (key.Revision != Revision || Revision == long.MaxValue)
				return;

			ref var slot = ref slots[key.Actor % (uint)slots.Length];
#if CAMEO_DEV_LOGGING
			if (OpenRA.Support.MoveSearchMetrics.Active && Match(key) is { } prior)
			{
				OpenRA.Support.MoveSearchMetrics.Current.Matches++;
				var same = prior.Length == path.Count;
				for (var i = 0; same && i < prior.Length; i++)
					same = prior[i] == path[i];
				if (!same)
					OpenRA.Support.MoveSearchMetrics.Current.Mismatches++;
			}
#endif
			if (path.Count is > 0 and <= 256)
				slot = (key, path.ToArray());
			else
				slot = default;
		}
	}
}
