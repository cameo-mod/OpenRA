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
using System.Threading;

namespace OpenRA.Mods.Common.Pathfinder
{
	sealed class CellInfoLayerPool
	{
		const int MaxPoolSize = 4;
		readonly Lock poolLock = new();
		readonly Stack<SearchLayer> pool = new(MaxPoolSize);
		readonly Map map;

		public CellInfoLayerPool(Map map)
		{
			this.map = map;
		}

		public PooledCellInfoLayer Get()
		{
			return new PooledCellInfoLayer(this);
		}

		SearchLayer GetLayer()
		{
			SearchLayer layer = null;
			lock (poolLock)
				if (pool.Count > 0)
					layer = pool.Pop();

			// As the default value of CellInfo represents an Unvisited location,
			// we don't need to initialize the values in the layer,
			// we can just clear them to the defaults.
			if (layer == null)
				layer = new SearchLayer(map);
			else
				layer.Clear();

			return layer;
		}

		void ReturnLayer(SearchLayer layer)
		{
			lock (poolLock)
				if (pool.Count < MaxPoolSize)
					pool.Push(layer);
		}

		sealed class SearchLayer
		{
			// A CellInfo is 16 bytes. Clearing layers smaller than 64 KiB is already cheap.
			const int MinimumTrackedCells = 4096;

			// All writes must go through the cell indexer so that CellEntryChanged sees them.
			public readonly CellLayer<CellInfo> Cells;
			readonly CPos[] writes;
			readonly Action<CPos> recordWrite;
			int count;

			public SearchLayer(Map map)
			{
				Cells = new CellLayer<CellInfo>(map);
				var area = map.MapSize.Width * map.MapSize.Height;
				if (area < MinimumTrackedCells)
					return;

				// Keep the write log within 1/64 of the cell storage. Duplicates are harmless.
				// Fall back to a full clear once the log fills.
				writes = new CPos[area / 16];
				recordWrite = RecordWrite;
				Cells.CellEntryChanged += recordWrite;
			}

			void RecordWrite(CPos pos)
			{
				writes[count++] = pos;
				if (count == writes.Length)
					Cells.CellEntryChanged -= recordWrite;
			}

			public void Clear()
			{
				if (writes == null)
				{
					Cells.Clear();
					return;
				}

				if (count == 0)
					return;

				if (count == writes.Length)
					Cells.Clear();
				else
				{
					Cells.CellEntryChanged -= recordWrite;
					for (var i = 0; i < count; i++)
						Cells[writes[i]] = default;
				}

				count = 0;
				Cells.CellEntryChanged += recordWrite;
			}
		}

		public sealed class PooledCellInfoLayer : IDisposable
		{
			CellInfoLayerPool layerPool;
			List<SearchLayer> layers = [];

			public PooledCellInfoLayer(CellInfoLayerPool layerPool)
			{
				this.layerPool = layerPool;
			}

			public CellLayer<CellInfo> GetLayer()
			{
				var layer = layerPool.GetLayer();
				layers.Add(layer);
				return layer.Cells;
			}

			public void Dispose()
			{
				if (layerPool != null)
					foreach (var layer in layers)
						layerPool.ReturnLayer(layer);

				layers = null;
				layerPool = null;
			}
		}
	}
}
