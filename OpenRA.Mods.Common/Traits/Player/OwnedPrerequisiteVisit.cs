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

namespace OpenRA.Mods.Common.Traits
{
	/// <summary>
	/// PERF-PREREQ-SCAN-01: holds the owned prerequisites of one bot visit for TechTree. It owns no world access and no rule:
	/// the answer is kept only while the scope is open and the world tick is the one the scope was opened in.
	/// </summary>
	public sealed class OwnedPrerequisiteVisit
	{
		Dictionary<string, int> owned;
		int tick = -1;
		bool open;

		/// <summary>Opens the scope for this world tick and drops any earlier answer. A negative tick leaves it closed.</summary>
		public void Begin(int worldTick)
		{
			open = worldTick >= 0;
			tick = worldTick;
			owned = null;
		}

		public void End()
		{
			open = false;
			owned = null;
		}

		/// <summary>Drops the answer and keeps the scope: the next question scans again.</summary>
		public void Invalidate()
		{
			owned = null;
		}

		/// <summary>The kept answer, or null when the scope is closed, the tick has moved on or nothing is kept.</summary>
		public Dictionary<string, int> Cached(int worldTick)
		{
			return open && worldTick == tick ? owned : null;
		}

		/// <summary>Keeps a fresh scan while the scope is open in this tick, and returns it either way.</summary>
		public Dictionary<string, int> Keep(int worldTick, Dictionary<string, int> fresh)
		{
			if (open && worldTick == tick)
				owned = fresh;

			return fresh;
		}

		/// <summary>True when both scans hold the same prerequisites with the same counts.</summary>
		public static bool Same(Dictionary<string, int> a, Dictionary<string, int> b)
		{
			if (a.Count != b.Count)
				return false;

			foreach (var pair in a)
				if (!b.TryGetValue(pair.Key, out var count) || count != pair.Value)
					return false;

			return true;
		}
	}
}
