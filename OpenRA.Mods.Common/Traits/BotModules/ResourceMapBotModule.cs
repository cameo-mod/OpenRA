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

		public override object Create(ActorInitializer init) { return new ResourceMapBotModule(init.Self, this); }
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

		public ResourceIndice(int2 indiceIndex, CPos indiceCenter)
		{
			IndiceIndex = indiceIndex;
			IndiceCenter = indiceCenter;
			ResourceCreatorLocs = [];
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

		int updateResourceMapIndex = 0;
		int updateResourceMapInterval;
		bool firstTick = true;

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

					for (var i = 0; i < resourceMapIndices.Length; i++)
						UpdateResourceMap(i);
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
					UpdateResourceMap(updateResourceMapIndex);
					updateResourceMapIndex = (updateResourceMapIndex + 1) % resourceMapIndices.Length;
				}
			}
		}

		void UpdateResourceMap(int index)
		{
			if (resourceLayer == null || resourceMapIndices == null || resourceMapIndices.Length == 0)
				return;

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
			if (!IsReady)
				return null;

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

			return GetIndice(best);
		}
	}
}
