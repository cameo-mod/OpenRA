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

		readonly (Key Query, CPos[] Path, int Length)[] slots = new (Key, CPos[], int)[256];

		public MovePathReuse()
		{
			for (var i = 0; i < slots.Length; i++)
				slots[i].Path = new CPos[256];
		}

		public long Revision { get; private set; }

		public void Invalidate(CPos cell)
		{
			if (Revision < long.MaxValue)
				Revision++;
		}

		public void CostChanged(CPos cell, short oldCost, short newCost) => Invalidate(cell);

		bool Match(Key key)
		{
			ref var slot = ref slots[key.Actor % (uint)slots.Length];
			return key.Revision == Revision && Revision != long.MaxValue && slot.Length > 0 && slot.Query == key;
		}

		public List<CPos> Copy(Key key)
		{
			if (key.Policy != BlockedByActor.None || !Match(key))
				return null;

			ref var slot = ref slots[key.Actor % (uint)slots.Length];
			var copy = new List<CPos>(slot.Length);
			for (var i = 0; i < slot.Length; i++)
				copy.Add(slot.Path[i]);
			return copy;
		}

		public void Remember(Key key, List<CPos> path)
		{
			if (key.Revision != Revision || Revision == long.MaxValue)
				return;

			ref var slot = ref slots[key.Actor % (uint)slots.Length];
#if CAMEO_DEV_LOGGING
			if (OpenRA.Support.MoveSearchMetrics.Active && Match(key))
			{
				OpenRA.Support.MoveSearchMetrics.Current.Matches++;
				var same = slot.Length == path.Count;
				for (var i = 0; same && i < slot.Length; i++)
					same = slot.Path[i] == path[i];
				if (!same)
					OpenRA.Support.MoveSearchMetrics.Current.Mismatches++;
			}
#endif
			if (path.Count is > 0 and <= 256)
			{
				path.CopyTo(slot.Path);
				slot.Query = key;
				slot.Length = path.Count;
			}
			else
				slot.Length = 0;
		}
	}
}
