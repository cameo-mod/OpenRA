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

namespace OpenRA.Mods.Common.Traits
{
	/// <summary>
	/// The order in which <see cref="ResourceMapBotModule"/> refreshes its regions (E-RMAP-B, B-1). A plain state machine with no World.
	/// Regions are refreshed round-robin, one per interval. A region marked dirty (for example the one a new construction yard
	/// stands in) is served from a deduplicated FIFO queue, but AT MOST EVERY SECOND refresh may come from that queue, so a stream of
	/// marks can never starve the round-robin: every region is still visited within <c>2 x Length</c> refreshes. With no marks the
	/// sequence is exactly <c>0, 1, 2, ...</c>, as before.
	/// </summary>
	public sealed class ResourceRefreshCursor
	{
		readonly int length;
		readonly Queue<int> dirty = new();
		readonly bool[] queued;
		bool lastFromQueue;
		int cursor;

		public ResourceRefreshCursor(int length, int cursor = 0)
		{
			this.length = Math.Max(length, 0);
			queued = new bool[this.length];
			this.cursor = this.length == 0 ? 0 : ((cursor % this.length) + this.length) % this.length;
		}

		/// <summary>The number of regions. Zero means there is nothing to refresh.</summary>
		public int Length => length;

		/// <summary>The region the NEXT round-robin refresh will take (the dirty queue is separate).</summary>
		public int Cursor => cursor;

		/// <summary>How many regions are waiting in the dirty queue. Never more than <see cref="Length"/>.</summary>
		public int DirtyCount => dirty.Count;

		/// <summary>Queues a region for an early refresh. False when it is outside the grid or already queued (duplicates collapse).</summary>
		public bool MarkDirty(int index)
		{
			if (index < 0 || index >= length || queued[index])
				return false;

			queued[index] = true;
			dirty.Enqueue(index);
			return true;
		}

		/// <summary>The region to refresh now, or -1 when there are no regions (the cursor then never moves).</summary>
		public int Next()
		{
			if (length == 0)
				return -1;

			if (dirty.Count > 0 && !lastFromQueue)
			{
				var index = dirty.Dequeue();
				queued[index] = false;
				lastFromQueue = true;
				return index;
			}

			lastFromQueue = false;
			var next = cursor;
			cursor = (cursor + 1) % length;
			return next;
		}
	}
}
