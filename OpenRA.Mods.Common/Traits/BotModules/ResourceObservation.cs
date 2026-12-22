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
using System.Collections;
using System.Collections.Generic;
using OpenRA.Traits;

namespace OpenRA.Mods.Common.Traits
{
	/// <summary>
	/// What one player has OBSERVED about the resources of the map (E-RMAP-C, C-1). Two bits per cell, allocated once at load:
	/// <c>observed</c> (the player sampled the cell while it was visible) and <c>hadResource</c> (a valuable resource was there
	/// when it did). A cell that was never sampled while visible is UNKNOWN, which is not the same as known-empty. Pure data: no
	/// World, no shroud, no layer; the module decides what to feed it. Coordinates are map-bounds-relative (x, y).
	/// </summary>
	public sealed class RegionObservationMemory
	{
		readonly int width;
		readonly int height;
		readonly BitArray observed;
		readonly BitArray hadResource;

		public RegionObservationMemory(int width, int height)
		{
			this.width = Math.Max(width, 0);
			this.height = Math.Max(height, 0);
			var count = this.width * this.height;
			observed = new BitArray(count);
			hadResource = new BitArray(count);
		}

		public int Width => width;
		public int Height => height;
		public int CellCount => width * height;

		public bool Contains(int x, int y) => x >= 0 && y >= 0 && x < width && y < height;

		/// <summary>True when the cell was sampled while visible at least once.</summary>
		public bool IsObserved(int x, int y) => Contains(x, y) && observed[y * width + x];

		/// <summary>True when the cell was observed AND held a valuable resource at that sight. A never-observed cell never "had" one.</summary>
		public bool HadResource(int x, int y)
		{
			if (!Contains(x, y))
				return false;

			var index = y * width + x;
			return observed[index] && hadResource[index];
		}

		/// <summary>Records a sighting: the cell is now observed and holds (or does not hold) a valuable resource. False when outside.</summary>
		public bool Observe(int x, int y, bool hasResource)
		{
			if (!Contains(x, y))
				return false;

			var index = y * width + x;
			observed[index] = true;
			hadResource[index] = hasResource;
			return true;
		}

		/// <summary>
		/// Writes every cell that <paramref name="isKnown"/> reports (visible or explored at the start, E-RMAP-C C5) as observed, with the resource
		/// content <paramref name="hasResource"/> reports for it at that moment. A cell that is not known is left UNKNOWN. One pass over all
		/// cells; returns how many were written. The caller runs it once, so nothing here is a per-tick scan.
		/// </summary>
		public int Seed(Func<int, int, bool> isKnown, Func<int, int, bool> hasResource)
		{
			var written = 0;
			for (var y = 0; y < height; y++)
			{
				for (var x = 0; x < width; x++)
				{
					if (!isKnown(x, y))
						continue;

					var index = y * width + x;
					observed[index] = true;
					hadResource[index] = hasResource(x, y);
					written++;
				}
			}

			return written;
		}

		/// <summary>The two bit arrays as bytes, for the game save (N2: they are saved with the game, so a loaded game is not all-unknown).</summary>
		public (byte[] Observed, byte[] HadResource) ToBytes()
		{
			var length = (CellCount + 7) / 8;
			var observedBytes = new byte[length];
			var resourceBytes = new byte[length];
			if (CellCount > 0)
			{
				observed.CopyTo(observedBytes, 0);
				hadResource.CopyTo(resourceBytes, 0);
			}

			return (observedBytes, resourceBytes);
		}

		/// <summary>
		/// Loads saved bits. Refuses (false, nothing changed) when the dimensions differ from this memory or a byte array has the wrong
		/// length, so a save from another map or another grid can never leak into this one. A resource bit without an observed bit is dropped.
		/// </summary>
		public bool TryLoad(int savedWidth, int savedHeight, byte[] observedBytes, byte[] resourceBytes)
		{
			var expected = (CellCount + 7) / 8;
			if (savedWidth != width || savedHeight != height || observedBytes == null || resourceBytes == null
				|| observedBytes.Length != expected || resourceBytes.Length != expected)
				return false;

			var loadedObserved = new BitArray(observedBytes) { Length = CellCount };
			var loadedResource = new BitArray(resourceBytes) { Length = CellCount }.And(loadedObserved);
			for (var i = 0; i < CellCount; i++)
			{
				observed[i] = loadedObserved[i];
				hadResource[i] = loadedResource[i];
			}

			return true;
		}
	}

	/// <summary>
	/// A FIFO of region indices that holds each region at most once (E-RMAP-C, C-2). The flag is tested first, so a burst of events for
	/// one region costs one array read each, and the queue can never hold more than the region count.
	/// </summary>
	public sealed class RegionFlagQueue
	{
		readonly bool[] flagged;
		readonly Queue<int> queue = new();

		public RegionFlagQueue(int length)
		{
			flagged = new bool[Math.Max(length, 0)];
		}

		public int Length => flagged.Length;
		public int Count => queue.Count;

		public bool IsFlagged(int index) => index >= 0 && index < flagged.Length && flagged[index];

		/// <summary>False when the index is outside or the region is already queued.</summary>
		public bool TryEnqueue(int index)
		{
			if (index < 0 || index >= flagged.Length || flagged[index])
				return false;

			flagged[index] = true;
			queue.Enqueue(index);
			return true;
		}

		/// <summary>The region that has waited longest, without taking it. False when nothing is queued.</summary>
		public bool TryPeek(out int index)
		{
			if (queue.Count == 0)
			{
				index = -1;
				return false;
			}

			index = queue.Peek();
			return true;
		}

		public bool TryDequeue(out int index)
		{
			if (queue.Count == 0)
			{
				index = -1;
				return false;
			}

			index = queue.Dequeue();
			flagged[index] = false;
			return true;
		}
	}

	/// <summary>Pure arithmetic of the region grid and of the knowledge classes (E-RMAP-C).</summary>
	public static class ResourceRegionMath
	{
		/// <summary>
		/// The region containing map-bounds coordinate (u, v), or -1 outside the grid. The grid starts at (originU, originV), regions
		/// are <paramref name="side"/> cells square, row-major, <paramref name="columns"/> x <paramref name="rows"/>. O(1), no allocation.
		/// </summary>
		public static int RegionIndexOf(int u, int v, int originU, int originV, int side, int columns, int rows)
		{
			if (side <= 0 || columns <= 0 || rows <= 0)
				return -1;

			var du = u - originU;
			var dv = v - originV;
			if (du < 0 || dv < 0)
				return -1;

			var column = du / side;
			var row = dv / side;
			return column >= columns || row >= rows ? -1 : row * columns + column;
		}

		/// <summary>
		/// Knowledge from COVERAGE (C-1): NotReady when no cell of the scan area was ever observed; Ready when at least
		/// <paramref name="readyPercent"/> of the area was observed AND the region was seen visible within <paramref name="freshTicks"/>;
		/// Partial otherwise. Coverage counts observed cells, never merely explored ones. <paramref name="ticksSinceVisible"/> is
		/// <see cref="int.MaxValue"/> when the region was never seen visible.
		/// </summary>
		public static RegionKnowledge ClassifyCoverage(int observedCells, int scanCells, int readyPercent, int ticksSinceVisible, int freshTicks)
		{
			if (scanCells <= 0 || observedCells <= 0)
				return RegionKnowledge.NotReady;

			var covered = (long)observedCells * 100 >= (long)readyPercent * scanCells;
			return covered && ticksSinceVisible <= freshTicks ? RegionKnowledge.Ready : RegionKnowledge.Partial;
		}

		/// <summary>
		/// Keeps the largest <paramref name="value"/>s seen so far in two parallel spans, best first; on a tie the earlier one stays ahead.
		/// <paramref name="count"/> is how many slots are filled. Returns false when the value did not make it. No allocation; the caller sizes the
		/// spans, so the number of candidates a later step may inspect is bounded by that size.
		/// </summary>
		public static bool KeepBest(Span<int> keptIndex, Span<int> keptValue, ref int count, int value, int index)
		{
			var capacity = Math.Min(keptIndex.Length, keptValue.Length);
			if (capacity <= 0 || (count >= capacity && value <= keptValue[capacity - 1]))
				return false;

			var slot = count < capacity ? count : capacity - 1;
			while (slot > 0 && keptValue[slot - 1] < value)
			{
				keptValue[slot] = keptValue[slot - 1];
				keptIndex[slot] = keptIndex[slot - 1];
				slot--;
			}

			keptValue[slot] = value;
			keptIndex[slot] = index;
			if (count < capacity)
				count++;

			return true;
		}

		/// <summary>The weaker of two classes (the enum is ordered weakest first).</summary>
		public static RegionKnowledge Weaker(RegionKnowledge a, RegionKnowledge b) => a < b ? a : b;

		/// <summary>R3 (S19): a cell counts as seen when it is in view AND explored. With fog off the shroud reports every cell visible, so visible alone would reveal the unexplored.</summary>
		public static bool IsSeen(bool visible, bool explored) => visible && explored;

		/// <summary>
		/// Whether a REMEMBERED (frozen) actor is counted as an enemy: only when its remembered owner is an enemy (E2: allied and own
		/// frozen copies count nowhere) and it is not already counted live, i.e. its backing actor is not alive and viewable (E1: with fog
		/// off the same building is both live-viewable and frozen).
		/// </summary>
		public static bool ShouldCountRemembered(PlayerRelationship rememberedOwner, bool backingAlive, bool backingViewable)
		{
			return rememberedOwner == PlayerRelationship.Enemy && !(backingAlive && backingViewable);
		}
	}

	/// <summary>
	/// Reads the resource content of one cell for the observation memory. The module's reader goes to the resource layer; a test's reader is an
	/// array. Only <see cref="ObservationIngest"/> calls it, and only for a cell the player has SEEN.
	/// </summary>
	public interface IValuableCellReader
	{
		bool IsValuable(int x, int y);
	}

	public enum CellRead
	{
		/// <summary>Never in view: nothing is known, and nothing was read.</summary>
		Unknown,

		/// <summary>Not in view now, but remembered from an earlier sighting.</summary>
		Remembered,

		/// <summary>In view now: read live and written to the memory.</summary>
		Live,
	}

	/// <summary>
	/// S20-R3: the ONE path from the resource layer to the observation memory. Every site that reads or records resource content (the region
	/// refresh, the resource-change event, the capture drain, the explored-map seed excepted by design) goes through these three methods, and every
	/// method opens with the same fog predicate (<see cref="ResourceRegionMath.IsSeen"/>). A cell that is not seen is never read, so what the
	/// bot decides cannot depend on a resource it has not seen (a paired-world test proves it).
	/// </summary>
	public static class ObservationIngest
	{
		/// <summary>Refresh read: a seen cell is read live and remembered, a fogged cell answers from memory, a never-seen cell is unknown (and counts as nothing).</summary>
		public static CellRead ReadCell(RegionObservationMemory memory, IValuableCellReader reader, int x, int y, bool visible, bool explored, out bool valuable)
		{
			if (ResourceRegionMath.IsSeen(visible, explored))
			{
				valuable = reader.IsValuable(x, y);
				memory.Observe(x, y, valuable);
				return CellRead.Live;
			}

			if (memory.IsObserved(x, y))
			{
				valuable = memory.HadResource(x, y);
				return CellRead.Remembered;
			}

			valuable = false;
			return CellRead.Unknown;
		}

		/// <summary>Capture read: records the cell when it is seen now. False (and no read) otherwise.</summary>
		public static bool ObserveSeen(RegionObservationMemory memory, IValuableCellReader reader, int x, int y, bool visible, bool explored)
		{
			if (!ResourceRegionMath.IsSeen(visible, explored))
				return false;

			memory.Observe(x, y, reader.IsValuable(x, y));
			return true;
		}

		/// <summary>Resource-change event: the new content is recorded only when the cell is seen now. A change nobody can see teaches nothing.</summary>
		public static bool ObserveChange(RegionObservationMemory memory, int x, int y, bool visible, bool explored, bool valuable)
		{
			if (!ResourceRegionMath.IsSeen(visible, explored))
				return false;

			memory.Observe(x, y, valuable);
			return true;
		}
	}
}
