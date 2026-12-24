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
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using OpenRA.Graphics;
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

		[Desc("A region not refreshed for more than this many full cycles (regions x refresh interval) reads as Partial instead of Ready.",
			"The refresh order visits every region within two cycles even under a constant stream of early refreshes, so 2 would sit exactly on that bound.")]
		public readonly int RegionStaleCycles = 3;

		[Desc("At most this many regions are captured per tick: every cell of the region that is visible is recorded in the observation memory.")]
		public readonly int ObservationCapturesPerTick = 1;

		[Desc("A region reads Ready only when at least this percent of the cells its refresh scans were observed (seen while visible at least once).")]
		public readonly int RegionReadyObservedPercent = 90;

		[Desc("A region reads Ready only when it was seen visible within this many ticks (units are not remembered, so an old sight says little about them).")]
		public readonly int RegionVisibleFreshTicks = 1500;

		[Desc("Measure the time of the shroud event handler and of each capture batch (for the DEV build's slow-call rows). Off in release.")]
		public readonly bool ObservationTiming = false;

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

			if (ObservationCapturesPerTick <= 0)
				throw new YamlException("ObservationCapturesPerTick must be greater than zero.");

			if (RegionReadyObservedPercent <= 0 || RegionReadyObservedPercent > 100)
				throw new YamlException("RegionReadyObservedPercent must be between 1 and 100.");

			if (RegionVisibleFreshTicks <= 0)
				throw new YamlException("RegionVisibleFreshTicks must be greater than zero.");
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

		/// <summary>Kept up to date by the module once per refresh interval. NotReady until the region has been refreshed and observed.</summary>
		public RegionKnowledge Knowledge;

		/// <summary>Cells the last refresh scanned (the scan circle). The denominator of coverage.</summary>
		public int ScanCellCount;

		/// <summary>Of those, cells the player has observed (seen while visible at least once): visible now, or remembered. Never merely explored.</summary>
		public int ObservedCellCount;

		/// <summary>Of those, cells visible at the last refresh.</summary>
		public int VisibleCellCount;

		/// <summary>Resource cells counted from memory only (fogged, seen before). Resource cells in view are <c>ResourceCellsCount - RememberedResourceCells</c>.</summary>
		public int RememberedResourceCells;

		/// <summary>The world tick this region was last seen with at least one visible cell. -1 = never.</summary>
		public int LastVisibleTick = -1;

		/// <summary>Of the enemy counts, those that come from remembered (frozen) actors rather than from actors in view right now.</summary>
		public int RememberedEnemyUnitCount;
		public int RememberedEnemyBaseCount;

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

		/// <summary>Subsets of the enemy counts that came from REMEMBERED (frozen) actors. A unit is never remembered: only structures have frozen copies.</summary>
		public int RememberedEnemyUnitCount;
		public int RememberedEnemyBaseCount;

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

		/// <summary>
		/// Counts an actor of the LIVE world only if the player can see it right now (<c>Actor.CanBeViewedByPlayer</c>): an actor in the
		/// fog or the shroud contributes nothing. The caller passes the viewable fact; nothing here reads who is rendering (D-C1).
		/// </summary>
		public void CountLive(PlayerRelationship relationship, bool viewable, bool isBaseBuilding, bool isOwnRefinery, bool isOwnHarvester)
		{
			if (viewable)
				Count(relationship, isBaseBuilding, isOwnRefinery, isOwnHarvester);
		}

		/// <summary>
		/// Counts a REMEMBERED (frozen) enemy actor (E1, E2): never an allied or own frozen copy, and never one already counted live.
		/// The remembered counts are kept as subsets so a reader can tell "seen now" from "remembered".
		/// </summary>
		public void CountRemembered(PlayerRelationship rememberedOwner, bool isBaseBuilding, bool backingAlive, bool backingViewable)
		{
			if (!ResourceRegionMath.ShouldCountRemembered(rememberedOwner, backingAlive, backingViewable))
				return;

			if (isBaseBuilding)
			{
				EnemyBaseCount++;
				RememberedEnemyBaseCount++;
			}
			else
			{
				EnemyUnitCount++;
				RememberedEnemyUnitCount++;
			}
		}
	}

	/// <summary>
	/// Work done by the observation path in one window (between two bot ticks). The counts are always kept; the timestamp sums are filled
	/// only when <see cref="ResourceMapBotModuleInfo.ObservationTiming"/> is on, so a release build pays no timing cost. A DEV logger turns the
	/// sums into its slow-call row (<see cref="Stopwatch.Frequency"/> ticks per second); the engine writes no rows.
	/// </summary>
	public struct ObservationStats
	{
		/// <summary>How many times the shroud-changed handler ran. It fires once per changed cell, so a big reveal is hundreds of calls.</summary>
		public int HandlerCalls;

		/// <summary>The summed time of all handler calls in the window (the handler's total per tick, not the cost of one call).</summary>
		public long HandlerTimestampTicks;

		public int CapturedRegions;
		public long CaptureTimestampTicks;

		/// <summary>The most regions waiting in the capture queue at any point of the window (it starts at the backlog the window began with). A queued
		/// region ignores later shroud events until it is captured, so a queue that stays deep means <c>ObservationCapturesPerTick</c> is too small.</summary>
		public int PeakQueueDepth;

		// S20-R4: DEV counters of the capture path. Nothing reads any of them back and nothing is invented for a missed region.

		/// <summary>Regions the shroud handler queued because a cell was in view, whose capture then found no cell in view (a short sighting between
		/// the event and the drain: visibility lost before capture).</summary>
		public int LostBeforeCapture;

		/// <summary>The longest wait, in ticks, of a region in the capture queue: the wait of every region captured in the window, or the age of the
		/// queue head when the budget left a backlog. The first-tick seed queue counts from the first tick.</summary>
		public int OldestPendingAgeTicks;

		/// <summary>Shroud events that found their region already waiting in the queue (merged into that region's one pending capture).</summary>
		public int Coalesced;

		/// <summary>Cells recorded by the capture drains of the window (cells that were in view when their region was captured).</summary>
		public int CellsSampled;

		/// <summary>Ticks whose capture budget (<c>ObservationCapturesPerTick</c>) ended with regions still waiting.</summary>
		public int BudgetYields;
	}

	public class ResourceMapBotModule : IBotTick, IGameSaveTraitData, INotifyActorDisposing, IWorldLoaded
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

		// E-RMAP-C. What this player has OBSERVED of the resources (C-1) and the bounded path that records sightings between two refreshes
		// of a region (C-2). All of it is allocated once, when the grid is built.
		RegionObservationMemory memory;
		RegionFlagQueue captureQueue;

		// Per region: queued by the shroud handler (a cell in view) and not captured yet; the one bit that tells a missed sighting from the first-tick seed queue.
		bool[] queuedInView;

		// Per region: the tick it was queued (S20-R4: how long a region waited). Allocated and cleared with the queue.
		int[] queuedTick;
		CellReader cellReader;
		int gridOriginU;
		int gridOriginV;
		bool subscribed;
		bool failedClosed;
		bool failedClosedLogged;

		// A loaded game hands its saved bits over before the grid exists; they are applied when the memory is built.
		int savedWidth;
		int savedHeight;
		byte[] savedObserved;
		byte[] savedResource;

		ObservationStats stats;
		ObservationStats lastStats;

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

		// C5 (Orchestrator ruling, R1 by Fable, load-time by the PERF rule): a bot's new game that starts on the lobby's "explored map" option writes the
		// live content of every cell to the memory once, here, while the game loads (static work belongs before the game shows as ready, not in a
		// tick). World.LoadComplete runs the world actor's IWorldLoaded first (the resource layer fills its content there) and the players' after, so
		// the layer is populated; the option is set in the shroud's Created, before any of it. No shroud state is read (the shroud resolves its own cells
		// only on throttled ticks). Without the option nothing is seeded: what the start vision shows goes through the normal capture. A human's module,
		// a loaded game (it keeps its saved bits) and a module without a resource layer never seed.
		void IWorldLoaded.WorldLoaded(World w, WorldRenderer wr)
		{
			if (!player.IsBot || w.IsLoadingGameSave || !player.Shroud.ExploreMapEnabled)
				return;

			resourceLayer = w.WorldActor.TraitOrDefault<IResourceLayer>();
			if (resourceLayer == null)
				return;

			EnsureMemory();
			SeedFromExploredOption();
		}

		// Geometry only. This can run at world load before observation and region refreshes start.
		static readonly ConditionalWeakTable<Map, Dictionary<int, CellLayer<int>>> HarvestRegionIndexes = new();
		CellLayer<int> harvestRegionIndex;

		(int Columns, int Rows, int U, int V) ResourceGridLayout(Map map)
		{
			var width = map.Bounds.Width;
			var height = map.Bounds.Height;
			var columns = (width + indiceSideLength - 1) / indiceSideLength;
			var rows = (height + indiceSideLength - 1) / indiceSideLength;
			return (columns, rows, map.Bounds.X - ((columns * indiceSideLength - width) >> 1),
				map.Bounds.Y - ((rows * indiceSideLength - height) >> 1));
		}

		CPos RegionCentre(Map map, (int Columns, int Rows, int U, int V) layout, int index) =>
			new MPos(layout.U + index % layout.Columns * indiceSideLength + (indiceSideLength >> 1),
				layout.V + index / layout.Columns * indiceSideLength + (indiceSideLength >> 1)).ToCPos(map);

		public void PrepareHarvestRegionIndex()
		{
			var map = world.Map;
			var indexes = HarvestRegionIndexes.GetValue(map, _ => new Dictionary<int, CellLayer<int>>());
			lock (indexes)
			{
				if (indexes.TryGetValue(indiceSideLength, out harvestRegionIndex))
					return;

				var layout = ResourceGridLayout(map);
				var centres = Exts.MakeArray(layout.Columns * layout.Rows, i => RegionCentre(map, layout, i));
				var index = new CellLayer<int>(map);
				foreach (var cell in map.AllCells)
				{
					var best = -1;
					var distance = int.MaxValue;
					for (var i = 0; i < centres.Length; i++)
					{
						var candidate = (centres[i] - cell).LengthSquared;
						if (candidate < distance)
						{
							distance = candidate;
							best = i;
						}
					}

					index[cell] = best;
				}

				indexes.Add(indiceSideLength, index);
				harvestRegionIndex = index;
			}
		}

		public int HarvestRegionCount
		{
			get
			{
				var layout = ResourceGridLayout(world.Map);
				return layout.Columns * layout.Rows;
			}
		}

		public int HarvestRegionAt(CPos cell) =>
			harvestRegionIndex != null && world.Map.AllCells.Contains(cell) ? harvestRegionIndex[cell] : -1;

		// The one place the observation memory is allocated (at load for a seeded game, else when the grid is built).
		void EnsureMemory()
		{
			memory ??= new RegionObservationMemory(world.Map.Bounds.Width, world.Map.Bounds.Height);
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
					var layout = ResourceGridLayout(map);
					resourceMapIndicesColumnCount = layout.Columns;
					resourceMapIndicesRowCount = layout.Rows;
					var xoffset = layout.U;
					var yoffset = layout.V;
					resourceMapIndices = Exts.MakeArray(layout.Columns * layout.Rows,
						i => new ResourceIndice(new int2(i % layout.Columns, i / layout.Columns), RegionCentre(map, layout, i)));

					// A new grid is a new generation: readers that cached something derived from the grid shape re-read it.
					generation++;

					// What the player has observed starts as all-unknown (or as the saved bits of a loaded game), is allocated here once,
					// and is kept current from now on by the shroud and resource events below.
					gridOriginU = xoffset;
					gridOriginV = yoffset;
					EnsureMemory();
					captureQueue = new RegionFlagQueue(resourceMapIndices.Length);
					queuedInView = new bool[resourceMapIndices.Length];
					queuedTick = new int[resourceMapIndices.Length];
					ApplySavedObservation();
					SubscribeObservation();

					// The capture queue holds every region once, drained a few per tick (ObservationCapturesPerTick): the seed costs no spike.
					for (var i = 0; i < resourceMapIndices.Length; i++)
					{
						captureQueue.TryEnqueue(i);
						queuedTick[i] = world.WorldTick;
					}

					// The one full refresh of the first tick, as before. A bot's new game on the lobby's explored-map option was seeded at load
					// (IWorldLoaded above), so this refresh already counts its remembered content.
					RefreshAllRegions();
				}

				firstTick = false;
			}

			// The window of the observation counters is one bot tick: what the handler and the captures did since the last one.
			lastStats = stats;
			stats = default;
			stats.PeakQueueDepth = captureQueue?.Count ?? 0;

			CaptureTick();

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
						UpdateKnowledge(world.WorldTick);
				}
			}
		}

		/// <summary>The counters of the last completed window (see <see cref="ObservationStats"/>).</summary>
		public ObservationStats LastObservationStats => lastStats;

		// Once per refresh interval and after the first full pass, never per tick: which regions are in view right now, then the classes.
		void UpdateKnowledge(int now)
		{
			failedClosed = player.Shroud.FogEnabled && player.FrozenActorLayer == null;
			if (failedClosed && !failedClosedLogged)
			{
				failedClosedLogged = true;
				Log.Write("debug", $"AI ({player.ClientIndex}): ResourceMap: fog is on and the player has no FrozenActorLayer, so remembered structures cannot be recorded; every region reads NotReady.");
			}

			SampleVisibility(now);
			RefreshKnowledge(now);
		}

		// One refresh of every region (the first pass of a game): a one-time cost inside the first ticks, never repeated.
		void RefreshAllRegions()
		{
			var refreshed = false;
			for (var i = 0; i < resourceMapIndices.Length; i++)
				refreshed |= UpdateResourceMap(i);

			if (refreshed)
				UpdateKnowledge(world.WorldTick);
		}

		// The lobby's "explored map" option marks every cell explored, so every cell gets the resource content it has now written to the memory,
		// once ("seen at the start"). Fogged cells then keep that value until they are seen again. The caller checks the option; no shroud state is
		// read here. One pass at load; no per-tick scan.
		void SeedFromExploredOption()
		{
			if (resourceLayer == null || memory == null)
				return;

			var reader = Reader;
			memory.Seed((x, y) => true, (x, y) => reader.IsValuable(x, y));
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
			var map = world.Map;
			var bounds = map.Bounds;
			var sumCellsX = 0;
			var sumCellsY = 0;
			var scanCells = 0;
			var observedCells = 0;
			var visibleCells = 0;
			var rememberedResourceCells = 0;
			var resTiles = new List<CPos>();
			var reader = Reader;

			// C-1: a cell in view is read live and remembered; a fogged cell uses what was remembered of it; a cell that was never in view is
			// UNKNOWN and counts as nothing (it is not "empty"). With fog or shroud off every cell is in view, so this is today's live read.
			foreach (var c in map.FindTilesInAnnulus(indice.IndiceCenter, 0, indiceResourceScanRadius))
			{
				scanCells++;
				var uv = c.ToMPos(map);
				var x = uv.U - bounds.X;
				var y = uv.V - bounds.Y;

				// S20-R3: the one ingest path (fog predicate first; a live read only for a seen cell), the same three methods at every site.
				var fog = Fog(uv);
				var read = ObservationIngest.ReadCell(memory, reader, x, y, fog.Visible, fog.Explored, out var valuable);
				if (read == CellRead.Live)
				{
					observedCells++;
					visibleCells++;
				}
				else if (read == CellRead.Remembered)
				{
					observedCells++;
					if (valuable)
						rememberedResourceCells++;
				}

				if (valuable)
				{
					sumCellsX += c.X;
					sumCellsY += c.Y;
					resTiles.Add(c);
				}
			}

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
			var creators = new List<CPos>();
			var origin = map.CenterOfCell(indice.IndiceCenter);
			var radius = WDist.FromCells(indiceResourceScanRadius);

			// RM2 (D-C1). The player's census has two parts and no third: (a) actors it can see right now, and (b) structures it remembers
			// (its own FrozenActorLayer). Nothing is read from an actor the player cannot see, and nothing asks who is rendering.
			// Named limit: a UNIT is never remembered (only structures have frozen copies), so a fogged region reads zero enemy units even if an
			// army stands there. The answer to "is zero real?" is the region's Knowledge, not the count.
			foreach (var a in world.FindActorsInCircle(origin, radius))
			{
				// The player always knows its own actors; anything else must be in view (own vision, shared vision or a detected cloak).
				var isOwn = a.Owner == player;
				if (!isOwn && !a.CanBeViewedByPlayer(player))
					continue;

				var relationship = a.Owner.RelationshipWith(player);
				census.CountLive(relationship, true, Info.EnemyBaseBuildingTypes.Contains(a.Info.Name),
					isOwn && Info.RefineryTypes.Contains(a.Info.Name),
					isOwn && Info.HarvesterTypes.Contains(a.Info.Name));

				if (Info.ResourceCreatorTypes.Contains(a.Info.Name))
					creators.Add(a.Location);
			}

			var frozenActors = player.FrozenActorLayer;
			if (frozenActors != null)
			{
				// E3: the same origin and radius as the live pass (FrozenActorsInCircle and FindActorsInCircle use the same distance test).
				foreach (var fa in frozenActors.FrozenActorsInCircle(world, origin, radius))
				{
					// E1: the backing actor is read only to skip a duplicate (counted live above), through the player's own visibility.
					var backing = fa.Actor;
					var backingViewable = backing != null && backing.CanBeViewedByPlayer(player);

					// E2: the remembered owner decides; an allied or own frozen copy counts nowhere.
					census.CountRemembered(fa.Owner.RelationshipWith(player), Info.EnemyBaseBuildingTypes.Contains(fa.Info.Name), backing != null, backingViewable);

					if (!backingViewable && Info.ResourceCreatorTypes.Contains(fa.Info.Name))
						creators.Add(map.CellContaining(fa.CenterPosition));
				}
			}

			var resourceCreatorLocs = creators.ToArray();
			PublishCoverage(indice, scanCells, observedCells, visibleCells, rememberedResourceCells, world.WorldTick);
			Publish(indice, resTilesCount, bestCell, resourceCreatorLocs, census);
			indice.LastRefreshTick = world.WorldTick;
			return true;
		}

		/// <summary>
		/// Writes the coverage of one refresh (C-1): how many of the scanned cells were observed (never merely explored), how many are in view
		/// now, and how many resource cells come from memory. The region counts as seen now when any scanned cell is in view.
		/// </summary>
		public static void PublishCoverage(ResourceIndice indice, int scanCells, int observedCells, int visibleCells, int rememberedResourceCells, int now)
		{
			indice.ScanCellCount = scanCells;
			indice.ObservedCellCount = observedCells;
			indice.VisibleCellCount = visibleCells;
			indice.RememberedResourceCells = rememberedResourceCells;
			if (visibleCells > 0)
				indice.LastVisibleTick = now;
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
				// Age says how old the census is. Once the observation memory exists, coverage says how much of the region was ever seen and how
				// recently; the region reads as the weaker of the two. Fog on without a FrozenActorLayer: nothing can be Ready.
				var known = Classify(indice.LastRefreshTick, now, cycleTicks, Info.RegionStaleCycles);
				if (memory != null)
				{
					var sinceVisible = indice.LastVisibleTick < 0 ? int.MaxValue : Math.Max(0, now - indice.LastVisibleTick);
					known = ResourceRegionMath.Weaker(known, failedClosed
						? RegionKnowledge.NotReady
						: ResourceRegionMath.ClassifyCoverage(indice.ObservedCellCount, indice.ScanCellCount,
							Info.RegionReadyObservedPercent, sinceVisible, Info.RegionVisibleFreshTicks));
				}

				indice.Knowledge = known;
				if (indice.Knowledge < weakest)
					weakest = indice.Knowledge;
			}

			if (weakest != knowledge)
			{
				knowledge = weakest;
				generation++;
			}
		}

		// ---- E-RMAP-C: recording sightings between two refreshes, bounded (C-2) ------------------------------------------

		void SubscribeObservation()
		{
			if (subscribed)
				return;

			subscribed = true;
			player.Shroud.OnShroudChanged += OnShroudChanged;
			resourceLayer.CellChanged += OnResourceCellChanged;
		}

		void INotifyActorDisposing.Disposing(Actor self)
		{
			if (!subscribed)
				return;

			subscribed = false;
			player.Shroud.OnShroudChanged -= OnShroudChanged;
			resourceLayer.CellChanged -= OnResourceCellChanged;
		}

		// R3 (S19): with the lobby's fog OFF the shroud reports every cell visible, explored or not, so "in view" is visible AND explored: a cell the
		// player has never explored is never read, whatever the fog option says. With fog on a visible cell is always explored, so nothing changes.
		(bool Visible, bool Explored) Fog(MPos uv) => (player.Shroud.IsVisible(uv), player.Shroud.IsExplored(uv));

		bool InView(MPos uv)
		{
			var fog = Fog(uv);
			return ResourceRegionMath.IsSeen(fog.Visible, fog.Explored);
		}

		bool InView(PPos puv) => ResourceRegionMath.IsSeen(player.Shroud.IsVisible(puv), player.Shroud.IsExplored(puv));

		CellReader Reader => cellReader ??= new CellReader(resourceLayer, world.Map, Info);

		// The one place the module asks the resource layer what a cell holds. Only ObservationIngest (and the one-time explored-map seed) call it.
		sealed class CellReader : IValuableCellReader
		{
			readonly IResourceLayer layer;
			readonly Map map;
			readonly ResourceMapBotModuleInfo info;

			public CellReader(IResourceLayer layer, Map map, ResourceMapBotModuleInfo info)
			{
				this.layer = layer;
				this.map = map;
				this.info = info;
			}

			public bool IsValuable(int x, int y)
			{
				var bounds = map.Bounds;
				return info.ValuableResourceTypes.Contains(layer.GetResource(new MPos(x + bounds.X, y + bounds.Y).ToCPos(map)).Type);
			}
		}

		// Fires ONCE PER CHANGED CELL (a big reveal is hundreds of calls in one tick), so the body is O(1): the region flag is tested first,
		// and only a region that is not queued yet pays for the visibility read and the enqueue. No allocation, no actor or layer read.
		void OnShroudChanged(PPos puv)
		{
			var timing = Info.ObservationTiming ? Stopwatch.GetTimestamp() : 0;
			stats.HandlerCalls++;

			var region = ResourceRegionMath.RegionIndexOf(puv.U, puv.V, gridOriginU, gridOriginV, indiceSideLength,
				resourceMapIndicesColumnCount, resourceMapIndicesRowCount);
			if (region >= 0 && captureQueue.IsFlagged(region))
				stats.Coalesced++;
			else if (region >= 0 && InView(puv))
			{
				captureQueue.TryEnqueue(region);
				queuedInView[region] = true;
				queuedTick[region] = world.WorldTick;
				if (captureQueue.Count > stats.PeakQueueDepth)
					stats.PeakQueueDepth = captureQueue.Count;
			}

			if (timing != 0)
				stats.HandlerTimestampTicks += Stopwatch.GetTimestamp() - timing;
		}

		// A resource that changes IN VIEW updates the memory of that one cell at once and moves its region to the front of the refresh order.
		// A change nobody can see neither teaches the bot nor reorders its refreshes.
		void OnResourceCellChanged(CPos cell, string resourceType)
		{
			var map = world.Map;
			var uv = cell.ToMPos(map);
			var region = ResourceRegionMath.RegionIndexOf(uv.U, uv.V, gridOriginU, gridOriginV, indiceSideLength,
				resourceMapIndicesColumnCount, resourceMapIndicesRowCount);
			if (region < 0)
				return;

			var fog = Fog(uv);
			if (!ObservationIngest.ObserveChange(memory, uv.U - map.Bounds.X, uv.V - map.Bounds.Y, fog.Visible, fog.Explored,
				Info.ValuableResourceTypes.Contains(resourceType)))
				return;

			RefreshCursor().MarkDirty(region);
		}

		// At most ObservationCapturesPerTick regions per tick, so a first sight of the whole map is spread over regions-many ticks, not one spike.
		void CaptureTick()
		{
			if (captureQueue == null || captureQueue.Count == 0)
				return;

			var timing = Info.ObservationTiming ? Stopwatch.GetTimestamp() : 0;
			var now = world.WorldTick;
			for (var n = 0; n < Info.ObservationCapturesPerTick && captureQueue.TryDequeue(out var region); n++)
			{
				var waited = now - queuedTick[region];
				if (waited > stats.OldestPendingAgeTicks)
					stats.OldestPendingAgeTicks = waited;

				CaptureRegion(region);
				stats.CapturedRegions++;
			}

			// The budget ended with a backlog: one yield. The region that has waited longest is the head of the queue.
			if (captureQueue.Count > 0)
			{
				stats.BudgetYields++;
				if (captureQueue.TryPeek(out var head) && now - queuedTick[head] > stats.OldestPendingAgeTicks)
					stats.OldestPendingAgeTicks = now - queuedTick[head];
			}

			if (timing != 0)
				stats.CaptureTimestampTicks += Stopwatch.GetTimestamp() - timing;
		}

		// Records every cell of the region's square that is visible now. Cells outside the map bounds are skipped.
		void CaptureRegion(int index)
		{
			if (resourceLayer == null || memory == null || resourceMapIndices == null || index < 0 || index >= resourceMapIndices.Length)
				return;

			var bounds = world.Map.Bounds;
			var u0 = gridOriginU + index % resourceMapIndicesColumnCount * indiceSideLength;
			var v0 = gridOriginV + index / resourceMapIndicesColumnCount * indiceSideLength;
			var reader = Reader;
			var sampled = 0;
			var anyVisible = false;
			for (var v = v0; v < v0 + indiceSideLength; v++)
			{
				for (var u = u0; u < u0 + indiceSideLength; u++)
				{
					if (!memory.Contains(u - bounds.X, v - bounds.Y))
						continue;

					var fog = Fog(new MPos(u, v));
					if (!ObservationIngest.ObserveSeen(memory, reader, u - bounds.X, v - bounds.Y, fog.Visible, fog.Explored))
						continue;

					anyVisible = true;
					sampled++;
				}
			}

			stats.CellsSampled += sampled;
			var queuedWhileInView = queuedInView[index];
			queuedInView[index] = false;

			if (anyVisible)
				resourceMapIndices[index].LastVisibleTick = world.WorldTick;
			else if (queuedWhileInView)
				stats.LostBeforeCapture++;
		}

		// Which regions are in view right now, from nine fixed sample cells per region (once per refresh interval, not per tick). This keeps a
		// region that is watched continuously from reading as "not seen lately" between two refreshes of it.
		void SampleVisibility(int now)
		{
			if (memory == null)
				return;

			var bounds = world.Map.Bounds;
			for (var i = 0; i < resourceMapIndices.Length; i++)
			{
				var u0 = gridOriginU + i % resourceMapIndicesColumnCount * indiceSideLength;
				var v0 = gridOriginV + i / resourceMapIndicesColumnCount * indiceSideLength;
				for (var k = 0; k < 9; k++)
				{
					var u = u0 + indiceSideLength * (2 * (k % 3) + 1) / 6;
					var v = v0 + indiceSideLength * (2 * (k / 3) + 1) / 6;
					if (!memory.Contains(u - bounds.X, v - bounds.Y) || !InView(new MPos(u, v)))
						continue;

					resourceMapIndices[i].LastVisibleTick = now;
					break;
				}
			}
		}

		// ---- the game save (N2): the two bit arrays are saved, so a loaded game does not start all-unknown ---------------------

		List<MiniYamlNode> IGameSaveTraitData.IssueTraitData(Actor self)
		{
			if (memory == null)
				return null;

			var (observedBytes, resourceBytes) = memory.ToBytes();
			return
			[
				new MiniYamlNode("Width", FieldSaver.FormatValue(memory.Width)),
				new MiniYamlNode("Height", FieldSaver.FormatValue(memory.Height)),
				new MiniYamlNode("Observed", Convert.ToBase64String(observedBytes)),
				new MiniYamlNode("HadResource", Convert.ToBase64String(resourceBytes)),
			];
		}

		void IGameSaveTraitData.ResolveTraitData(Actor self, MiniYaml data)
		{
			if (self.World.IsReplay)
				return;

			var width = data.NodeWithKeyOrDefault("Width");
			var height = data.NodeWithKeyOrDefault("Height");
			var observed = data.NodeWithKeyOrDefault("Observed");
			var resource = data.NodeWithKeyOrDefault("HadResource");
			if (width == null || height == null || observed == null || resource == null)
				return;

			try
			{
				savedWidth = FieldLoader.GetValue<int>("Width", width.Value.Value);
				savedHeight = FieldLoader.GetValue<int>("Height", height.Value.Value);
				savedObserved = Convert.FromBase64String(observed.Value.Value);
				savedResource = Convert.FromBase64String(resource.Value.Value);
			}
			catch (Exception e) when (e is FormatException || e is YamlException)
			{
				// A damaged save loads as all-unknown, which is the safe answer.
				savedObserved = null;
				savedResource = null;
			}

			// The game may already be running (the grid built): apply at once; otherwise the first tick applies it.
			ApplySavedObservation();
		}

		/// <summary>True when saved bits were applied. The saved bytes are dropped either way.</summary>
		bool ApplySavedObservation()
		{
			if (memory == null || savedObserved == null)
				return false;

			var loaded = memory.TryLoad(savedWidth, savedHeight, savedObserved, savedResource);
			savedObserved = null;
			savedResource = null;
			return loaded;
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
			indice.RememberedEnemyUnitCount = census.RememberedEnemyUnitCount;
			indice.RememberedEnemyBaseCount = census.RememberedEnemyBaseCount;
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

				// RM8: each neighbour is clamped at zero BEFORE the sum. An allied army next door must not cancel an enemy base that is
				// really there (the old sum let a friendly surplus in one region hide an enemy in another).
				nearbyEnemyBase += Math.Max(indice.EnemyBaseCount - indice.FriendlyBaseCount, 0);
				nearbyEnemyUnit += Math.Max(indice.EnemyUnitCount - indice.FriendlyUnitCount, 0);
			}

			threat = (indiceCount, nearbyEnemyUnit, nearbyEnemyBase);
			return true;
		}

		/// <summary>
		/// How much region <paramref name="index"/> may be trusted (see <see cref="RegionKnowledge"/>). NotReady for an index outside the grid
		/// or while there is no grid, so a caller that forgets the check still reads "unknown", never "safe".
		/// </summary>
		public RegionKnowledge GetKnowledge(int index)
		{
			return GetIndice(index)?.Knowledge ?? RegionKnowledge.NotReady;
		}

		/// <summary>
		/// How many of the (up to eight) neighbours of region <paramref name="index"/> are NotReady. Their counts are 0 because nothing was
		/// seen there, not because nothing is there. False when the map is not ready or the index is outside the grid.
		/// </summary>
		public bool TryGetNearbyKnowledge(int index, out int unknownNeighbours)
		{
			unknownNeighbours = 0;
			if (!IsReady || index < 0 || index >= resourceMapIndices.Length
				|| resourceMapIndicesColumnCount * resourceMapIndicesRowCount != resourceMapIndices.Length)
				return false;

			Span<int> neighbours = stackalloc int[8];
			var count = GetNeighbourIndices(index, resourceMapIndicesColumnCount, resourceMapIndicesRowCount, neighbours);
			for (var n = 0; n < count; n++)
				if (resourceMapIndices[neighbours[n]].Knowledge == RegionKnowledge.NotReady)
					unknownNeighbours++;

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
