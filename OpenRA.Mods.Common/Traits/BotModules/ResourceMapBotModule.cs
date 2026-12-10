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
using System.Collections.Frozen;
using System.Linq;
using OpenRA.Support;
using OpenRA.Traits;

namespace OpenRA.Mods.Common.Traits
{
	[TraitLocation(SystemActors.Player)]
	public class ResourceMapBotModuleInfo : ConditionalTraitInfo, NotBefore<IResourceLayerInfo>
	{
		[Desc("Harvestable and valuable resource types.")]
		public readonly FrozenSet<string> ValuableResourceTypes = [];

		[Desc("Tells the AI what types are considered resource creator.")]
		public readonly FrozenSet<string> ResourceCreatorTypes = [];

		[Desc($"Actor types that are considered refineries for {nameof(HarvesterTypes)}.")]
		public readonly FrozenSet<string> RefineryTypes = [];

		[Desc($"Actor types that are considered harvesters for {nameof(ValuableResourceTypes)}.")]
		public readonly FrozenSet<string> HarvesterTypes = [];

		[Desc("Actor types that are considered to be the base building for expansion. Other enemy units will also be recorded",
			"Defence and production building is suggested")]
		public readonly FrozenSet<string> EnemyBaseBuildingTypes = [];

		[Desc("Delay (in ticks) for updating the indicies.")]
		public readonly int UpdateResourceMapInverval = 67;

		[Desc("The size (in cells) of half of the side length of the indice (in square).")]
		public readonly int ResourceMapStrideRadius = 12;

		[Desc("A region not refreshed for more than this many full cycles (regions x refresh interval) reads as Partial instead of Ready.")]
		public readonly int RegionStaleCycles = 2;

		public override object Create(ActorInitializer init) { return new ResourceMapBotModule(init.Self, this); }

		public override void RulesetLoaded(Ruleset rules, ActorInfo ai)
		{
			base.RulesetLoaded(rules, ai);

			// Each of these used to fail late: a zero stride divides by zero when the grid is built at the first tick,
			// a zero interval refreshes a region every tick, and a zero stale window makes every region Partial at once.
			if (ResourceMapStrideRadius <= 0)
				throw new YamlException("ResourceMapStrideRadius must be greater than zero.");

			if (UpdateResourceMapInverval <= 0)
				throw new YamlException("UpdateResourceMapInverval must be greater than zero.");

			if (RegionStaleCycles <= 0)
				throw new YamlException("RegionStaleCycles must be greater than zero.");
		}
	}

	/// <summary>How much a reader may trust the content of a region. Ordered weakest first, so the weakest of a set is the minimum.</summary>
	public enum RegionKnowledge
	{
		/// <summary>Never refreshed, or there is no region grid. The counts are 0 because nothing was read, not because nothing is there.</summary>
		NotReady,

		/// <summary>Refreshed, but not within the stale window.</summary>
		Partial,

		/// <summary>Refreshed within the stale window.</summary>
		Ready,
	}

	public class ResourceIndice
	{
		public int2 IndiceIndex;
		public CPos IndiceCenter;
		public int ResourceCellsCount;
		public CPos ResourceCellsCenter;
		public CPos[] ResourceCreatorLocs;
		public int PlayerRefineryCount;
		public int PlayerHarvetserCount;

		public int EnemyUnitCount;
		public int EnemyBaseCount;
		public int FriendlyBaseCount;
		public int FriendlyUnitCount;

		/// <summary>The world tick of the last refresh of this region. -1 = never refreshed.</summary>
		public int LastRefreshTick = -1;

		/// <summary>Kept up to date by the module after each refresh. Not Ready until the region has been refreshed once.</summary>
		public RegionKnowledge Knowledge;

		public ResourceIndice(int2 indiceIndex, CPos indiceCenter)
		{
			IndiceIndex = indiceIndex;
			IndiceCenter = indiceCenter;
			ResourceCreatorLocs = [];
		}

		/// <summary>True when the last refresh found at least one valuable resource cell.</summary>
		public bool HasResourceCells => ResourceCellsCount > 0;

		/// <summary>
		/// A real cell a reader may path to or rank around: the resource centre when the region has resource cells, else the first
		/// resource-creator location (the order the refresh produced), else none. A region with neither has NO anchor, so its
		/// default (0,0) resource centre is never taken for a destination (E-RMAP-B, B1).
		/// </summary>
		public bool TryGetAnchor(out CPos anchor)
		{
			if (ResourceCellsCount > 0)
			{
				anchor = ResourceCellsCenter;
				return true;
			}

			if (ResourceCreatorLocs != null && ResourceCreatorLocs.Length > 0)
			{
				anchor = ResourceCreatorLocs[0];
				return true;
			}

			anchor = default;
			return false;
		}
	}

	/// <summary>The roster counted by ONE refresh of one region. A new value is built for every refresh.</summary>
	public struct ResourceIndiceCensus
	{
		public int PlayerRefineryCount;
		public int PlayerHarvesterCount;
		public int EnemyUnitCount;
		public int EnemyBaseCount;
		public int FriendlyBaseCount;
		public int FriendlyUnitCount;

		/// <summary>Counts one actor. Only enemies and allies (the own player is an ally) are counted; the own refinery and harvester counts are the caller's own-owner tests.</summary>
		public void Count(PlayerRelationship relationship, bool isBaseBuilding, bool isOwnRefinery, bool isOwnHarvester)
		{
			if (relationship == PlayerRelationship.Enemy)
			{
				if (isBaseBuilding)
					EnemyBaseCount++;
				else
					EnemyUnitCount++;
			}
			else if (relationship == PlayerRelationship.Ally)
			{
				if (isBaseBuilding)
					FriendlyBaseCount++;
				else
					FriendlyUnitCount++;

				if (isOwnRefinery)
					PlayerRefineryCount++;

				if (isOwnHarvester)
					PlayerHarvesterCount++;
			}
		}
	}

	public class ResourceMapBotModule : IBotTick
	{
		readonly World world;
		readonly Player player;
		readonly MersenneTwister random;
		IResourceLayer resourceLayer;
		public readonly ResourceMapBotModuleInfo Info;

		ResourceIndice[] resourceMapIndices = null;
		readonly int indiceSideLength;
		readonly int indiceResourceScanRadius;
		int resourceMapIndicesColumnCount;
		int resourceMapIndicesRowCount;

		// The round-robin position, mirrored from the refresh cursor after every step (the cursor is created lazily, so a module
		// that never refreshes never allocates one).
		int updateResourceMapIndex = 0;
		int updateResourceMapInterval;
		bool firstTick = true;

		ResourceRefreshCursor refreshCursor;
		RegionKnowledge knowledge;
		int generation;

		public ResourceMapBotModule(Actor self, ResourceMapBotModuleInfo info)
		{
			world = self.World;
			player = self.Owner;
			random = BotRandom.Create(world, player, 0x12); // deterministic per-module stream (lobby seed + client index + module salt)
			indiceSideLength = info.ResourceMapStrideRadius << 1;
			Info = info;

			// FindTilesInAnnulus returns cells in a rough circle shape, and resourceMapIndices are divided in square,
			// so we need a larger range to cover cells in the indice approximately, but avoid takes too much other indices' cells.
			indiceResourceScanRadius = info.ResourceMapStrideRadius * 12 / 10; // ≈ * (sqrt(2) + 1) / 2
		}

		void IBotTick.BotTick(IBot bot)
		{
			if (firstTick)
			{
				resourceLayer = world.WorldActor.TraitOrDefault<IResourceLayer>();
				updateResourceMapInterval = random.Next(Info.UpdateResourceMapInverval, Info.UpdateResourceMapInverval << 1);

				if (resourceMapIndices == null && resourceLayer != null)
				{
					var map = world.Map;
					var actualMapWidth = map.Bounds.Width;
					var actualMapHeight = map.Bounds.Height;
					var xoffset = map.Bounds.X;
					var yoffset = map.Bounds.Y;

					resourceMapIndicesColumnCount = (actualMapWidth + indiceSideLength - 1) / indiceSideLength;
					resourceMapIndicesRowCount = (actualMapHeight + indiceSideLength - 1) / indiceSideLength;

					var overallIndiceWidth = resourceMapIndicesColumnCount * indiceSideLength;
					var overallIndiceHeight = resourceMapIndicesRowCount * indiceSideLength;

					xoffset -= (overallIndiceWidth - actualMapWidth) >> 1;
					yoffset -= (overallIndiceHeight - actualMapHeight) >> 1;

					resourceMapIndices = Exts.MakeArray(resourceMapIndicesColumnCount * resourceMapIndicesRowCount,
						i => new ResourceIndice(new int2(i % resourceMapIndicesColumnCount, i / resourceMapIndicesColumnCount),
						new MPos(
						xoffset + i % resourceMapIndicesColumnCount * indiceSideLength + (indiceSideLength >> 1),
						yoffset + i / resourceMapIndicesColumnCount * indiceSideLength + (indiceSideLength >> 1)).ToCPos(map)));

					// A new grid is a new generation: readers that cached something derived from the grid shape re-read it.
					generation++;

					var refreshed = false;
					for (var i = 0; i < resourceMapIndices.Length; i++)
						refreshed |= UpdateResourceMap(i);

					if (refreshed)
						RefreshKnowledge(world.WorldTick);
				}

				firstTick = false;
			}

			if (--updateResourceMapInterval <= 0)
			{
				updateResourceMapInterval = Info.UpdateResourceMapInverval;

				// RM5: with no resource layer the array stays null, and a degenerate map gives an empty one.
				// Neither is refreshed and the cursor does not move (no null dereference, no modulo by zero).
				if (resourceMapIndices != null && resourceMapIndices.Length > 0)
				{
					// B-1: with nothing marked this is the old 0, 1, 2, ... order; a marked region is served first, but never twice in a row.
					var cursor = RefreshCursor();
					var index = cursor.Next();
					updateResourceMapIndex = cursor.Cursor;

					if (UpdateResourceMap(index))
						RefreshKnowledge(world.WorldTick);
				}
			}
		}

		ResourceRefreshCursor RefreshCursor()
		{
			if (refreshCursor == null || refreshCursor.Length != resourceMapIndices.Length)
				refreshCursor = new ResourceRefreshCursor(resourceMapIndices.Length, updateResourceMapIndex);

			return refreshCursor;
		}

		/// <summary>False when nothing was refreshed (no resource layer, no grid, or an index outside the grid).</summary>
		bool UpdateResourceMap(int index)
		{
			if (resourceLayer == null || resourceMapIndices == null || index < 0 || index >= resourceMapIndices.Length)
				return false;

			var indice = resourceMapIndices[index];
			var sumCellsX = 0;
			var sumCellsY = 0;

			var resTiles = world.Map.FindTilesInAnnulus(indice.IndiceCenter, 0, indiceResourceScanRadius).Where(c =>
			{
				if (!Info.ValuableResourceTypes.Contains(resourceLayer.GetResource(c).Type))
					return false;

				sumCellsX += c.X;
				sumCellsY += c.Y;
				return true;
			}).ToList();

			var resTilesCount = resTiles.Count;
			var bestCell = CPos.Zero;
			if (resTilesCount != 0)
			{
				var resAvgCell = new CPos(sumCellsX / resTilesCount, sumCellsY / resTilesCount);
				bestCell = resTiles[0];
				var bestDist = (bestCell - resAvgCell).LengthSquared;
				foreach (var c in resTiles)
				{
					var dist = (c - resAvgCell).LengthSquared;
					if (dist < bestDist)
					{
						bestDist = dist;
						bestCell = c;
					}
				}
			}

			// RM1: the roster of this refresh is counted from zero into a fresh census and published together with
			// the rest of the refresh below. Nothing is accumulated on the indice itself, so a region the roster has
			// left reads lower and a roster counted again reads the same.
			var census = new ResourceIndiceCensus();

			var resourceCreatorLocs = world.FindActorsInCircle(world.Map.CenterOfCell(indice.IndiceCenter), WDist.FromCells(indiceResourceScanRadius))
				.Where(a =>
				{
					var relationship = a.Owner.RelationshipWith(player);
					if (relationship == PlayerRelationship.Enemy || relationship == PlayerRelationship.Ally)
					{
						var isOwn = a.Owner == player;
						census.Count(relationship, Info.EnemyBaseBuildingTypes.Contains(a.Info.Name),
							isOwn && Info.RefineryTypes.Contains(a.Info.Name),
							isOwn && Info.HarvesterTypes.Contains(a.Info.Name));
					}

					return Info.ResourceCreatorTypes.Contains(a.Info.Name);
				}).Select(a => a.Location).ToArray();

			Publish(indice, resTilesCount, bestCell, resourceCreatorLocs, census);
			indice.LastRefreshTick = world.WorldTick;
			return true;
		}

		/// <summary>
		/// What a reader may trust a region for, from its age alone (the census is still the live one until E-RMAP-C):
		/// never refreshed = NotReady, older than <paramref name="staleCycles"/> full cycles (<paramref name="cycleTicks"/> each) = Partial,
		/// else Ready. A region exactly at the limit is still Ready.
		/// </summary>
		public static RegionKnowledge Classify(int lastRefreshTick, int now, int cycleTicks, int staleCycles)
		{
			if (lastRefreshTick < 0)
				return RegionKnowledge.NotReady;

			return (long)now - lastRefreshTick > (long)cycleTicks * staleCycles ? RegionKnowledge.Partial : RegionKnowledge.Ready;
		}

		/// <summary>
		/// Classifies every region at tick <paramref name="now"/>, stores the class on each, and publishes the weakest as the module's
		/// <see cref="Knowledge"/>. The <see cref="Generation"/> moves when that module class changes. One pass over the regions per
		/// refresh interval, so the cost does not grow per tick.
		/// </summary>
		public void RefreshKnowledge(int now)
		{
			if (resourceMapIndices == null || resourceMapIndices.Length == 0)
				return;

			var cycleTicks = resourceMapIndices.Length * Info.UpdateResourceMapInverval;
			var weakest = RegionKnowledge.Ready;
			foreach (var indice in resourceMapIndices)
			{
				indice.Knowledge = Classify(indice.LastRefreshTick, now, cycleTicks, Info.RegionStaleCycles);
				if (indice.Knowledge < weakest)
					weakest = indice.Knowledge;
			}

			if (weakest != knowledge)
			{
				knowledge = weakest;
				generation++;
			}
		}

		/// <summary>Writes every field of one refresh into the indice in one block (RM1): the six census counts are assigned, never added to.</summary>
		public static void Publish(ResourceIndice indice, int resourceCellsCount, CPos resourceCellsCenter,
			CPos[] resourceCreatorLocs, in ResourceIndiceCensus census)
		{
			indice.ResourceCellsCount = resourceCellsCount;
			indice.ResourceCellsCenter = resourceCellsCenter;
			indice.ResourceCreatorLocs = resourceCreatorLocs;
			indice.PlayerRefineryCount = census.PlayerRefineryCount;
			indice.PlayerHarvetserCount = census.PlayerHarvesterCount;
			indice.EnemyUnitCount = census.EnemyUnitCount;
			indice.EnemyBaseCount = census.EnemyBaseCount;
			indice.FriendlyBaseCount = census.FriendlyBaseCount;
			indice.FriendlyUnitCount = census.FriendlyUnitCount;
		}

		public int GetIndicesLength()
		{
			return resourceMapIndices?.Length ?? 0;
		}

		public int GetIndiceSideLength()
		{
			return indiceSideLength;
		}

		public int GetIndiceColumnCount()
		{
			return resourceMapIndicesColumnCount;
		}

		public int GetIndiceRowCount()
		{
			return resourceMapIndicesRowCount;
		}

		public int GetIndiceScanRadius()
		{
			return indiceResourceScanRadius;
		}

		/// <summary>True once the region grid exists. False while there is no resource layer and for a map with no regions.</summary>
		public bool IsReady => resourceMapIndices != null && resourceMapIndices.Length > 0;

		/// <summary>
		/// The weakest <see cref="RegionKnowledge"/> over all regions: NotReady while there is no grid, or while any region has never
		/// been refreshed. Updated once per refresh interval.
		/// </summary>
		public RegionKnowledge Knowledge => knowledge;

		/// <summary>
		/// Moves when the grid is built and whenever <see cref="Knowledge"/> changes. A reader that derived something from the grid shape
		/// (the manager's distance factor) compares it with the generation it read at, and reads again when it differs.
		/// </summary>
		public int Generation => generation;

		/// <summary>
		/// The divisor that turns a squared cell distance into region units: rows^2 + columns^2 of the region grid, never less than 1.
		/// A map with no grid gives 1, not 0, so no reader can divide by zero before the grid exists.
		/// </summary>
		public int RegionDistanceSquareFactor => Math.Max(1, resourceMapIndicesRowCount * resourceMapIndicesRowCount
			+ resourceMapIndicesColumnCount * resourceMapIndicesColumnCount);

		/// <summary>Ticks since region <paramref name="index"/> was last refreshed at tick <paramref name="now"/>; <see cref="int.MaxValue"/> when it never was or does not exist.</summary>
		public int AgeTicks(int index, int now)
		{
			var indice = GetIndice(index);
			if (indice == null || indice.LastRefreshTick < 0)
				return int.MaxValue;

			return Math.Max(0, now - indice.LastRefreshTick);
		}

		/// <summary>
		/// Asks for the region containing <paramref name="cell"/> (the region whose centre is nearest) to be refreshed early, for example
		/// after a construction yard was placed there. At most every second refresh is taken from these marks (see
		/// <see cref="ResourceRefreshCursor"/>), so one refresh per interval stays the cost. Ignored while the map is not ready.
		/// </summary>
		public void MarkDirty(CPos cell)
		{
			var index = ClosestIndex(cell);
			if (index >= 0)
				RefreshCursor().MarkDirty(index);
		}

		/// <summary>
		/// Writes the flat indices of the in-grid Chebyshev neighbours of region <paramref name="index"/> (row-major grid of
		/// <paramref name="columns"/> x <paramref name="rows"/>) into <paramref name="neighbours"/>, which needs room for 8,
		/// and returns how many there are. Both coordinates are validated BEFORE the flat index is formed, so a region on an
		/// edge never reads the previous or next row (RM4). An invalid grid or index has no neighbours.
		/// </summary>
		public static int GetNeighbourIndices(int index, int columns, int rows, Span<int> neighbours)
		{
			if (columns <= 0 || rows <= 0 || index < 0 || index >= columns * rows)
				return 0;

			var x = index % columns;
			var y = index / columns;
			var count = 0;
			for (var dy = -1; dy <= 1; dy++)
			{
				var ny = y + dy;
				if (ny < 0 || ny >= rows)
					continue;

				for (var dx = -1; dx <= 1; dx++)
				{
					var nx = x + dx;
					if ((dx == 0 && dy == 0) || nx < 0 || nx >= columns)
						continue;

					neighbours[count++] = nx + ny * columns;
				}
			}

			return count;
		}

		/// <summary>
		/// The explicit read: false means NOT READY (no region grid, an inconsistent grid, or an index outside it) and the
		/// out value is then default, which must never be read as "no threat". True gives the neighbour count and the
		/// summed signed enemy-minus-friendly counts, each clamped at zero (the arithmetic of the original, RM8 is not changed here).
		/// </summary>
		public bool TryGetNearbyIndicesThreat(int index, out (int IndiceCount, int EnemyUnitCount, int EnemyBaseCount) threat)
		{
			threat = default;
			if (!IsReady || index < 0 || index >= resourceMapIndices.Length
				|| resourceMapIndicesColumnCount * resourceMapIndicesRowCount != resourceMapIndices.Length)
				return false;

			Span<int> neighbours = stackalloc int[8];
			var indiceCount = GetNeighbourIndices(index, resourceMapIndicesColumnCount, resourceMapIndicesRowCount, neighbours);

			var nearbyEnemyBase = 0;
			var nearbyEnemyUnit = 0;
			for (var n = 0; n < indiceCount; n++)
			{
				var indice = resourceMapIndices[neighbours[n]];
				nearbyEnemyBase += indice.EnemyBaseCount - indice.FriendlyBaseCount;
				nearbyEnemyUnit += indice.EnemyUnitCount - indice.FriendlyUnitCount;
			}

			threat = (indiceCount, Math.Max(nearbyEnemyUnit, 0), Math.Max(nearbyEnemyBase, 0));
			return true;
		}

		/// <summary>
		/// The original signature. A ready map and a valid index give the same value as before (without the row wrap).
		/// A map that is not ready, or an index outside it, throws instead of answering all zero, which would read as "safe".
		/// Callers that can meet a map without regions use <see cref="TryGetNearbyIndicesThreat"/>.
		/// </summary>
		public (int IndiceCount, int EnemyUnitCount, int EnemyBaseCount) GetNearbyIndicesThreat(int index)
		{
			if (!TryGetNearbyIndicesThreat(index, out var threat))
				throw new InvalidOperationException($"{nameof(ResourceMapBotModule)}: region {index} cannot be read (regions: {GetIndicesLength()}, ready: {IsReady}); use {nameof(TryGetNearbyIndicesThreat)} where the map may not be ready.");

			return threat;
		}

		/// <summary>The region at <paramref name="i"/>, or null when there is no such region (no grid, negative or past the end).</summary>
		public ResourceIndice GetIndice(int i)
		{
			if (resourceMapIndices == null || i < 0 || i >= resourceMapIndices.Length)
				return null;

			return resourceMapIndices[i];
		}

		/// <summary>The region whose centre is nearest to <paramref name="cpos"/>, or null when the map is not ready (no regions).</summary>
		public ResourceIndice FindClosestIndiceFromCPos(CPos cpos)
		{
			return GetIndice(ClosestIndex(cpos));
		}

		/// <summary>The index of the region whose centre is nearest to <paramref name="cpos"/>, or -1 when the map is not ready. Shared by the lookup and <see cref="MarkDirty"/>.</summary>
		int ClosestIndex(CPos cpos)
		{
			if (!IsReady)
				return -1;

			var maxDist = int.MaxValue;
			var best = 0;

			for (var i = 0; i < resourceMapIndices.Length; i++)
			{
				var index = resourceMapIndices[i];
				var dist = (index.IndiceCenter - cpos).LengthSquared;
				if (dist < maxDist)
				{
					maxDist = dist;
					best = i;
				}
			}

			return best;
		}
	}
}
