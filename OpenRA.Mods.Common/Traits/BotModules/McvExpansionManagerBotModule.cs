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
using System.Collections.Immutable;
using System.Linq;
using OpenRA.Mods.Common.Activities;
using OpenRA.Support;
using OpenRA.Traits;

namespace OpenRA.Mods.Common.Traits
{
	public enum BotMcvExpansionMode { CheckResource, CheckBase, CheckCurrentLocation }

	[TraitLocation(SystemActors.Player)]
	[Desc("Manages AI MCVs and expansion.")]
	public class McvExpansionManagerBotModuleInfo : ConditionalTraitInfo, Requires<ResourceMapBotModuleInfo>, NotBefore<ResourceMapBotModuleInfo>
	{
		[Desc("Actor types that are considered MCVs (deploy into base builders).")]
		public readonly FrozenSet<string> McvTypes = [];

		[Desc("MCV types that may be produced to satisfy the construction-yard quota.",
			"Leave empty to use McvTypes.")]
		public readonly FrozenSet<string> ConstructionMcvTypes = FrozenSet<string>.Empty;

		[Desc("Actor types that are considered construction yards (base builders).")]
		public readonly FrozenSet<string> ConstructionYardTypes = [];

		[Desc("Actor types that are able to produce MCVs.")]
		public readonly FrozenSet<string> McvFactoryTypes = [];

		[Desc("Try to maintain at least this many ConstructionYardTypes, build an MCV if number is below this.")]
		public readonly int MinimumConstructionYardCount = 1;

		[Desc("Try to maintain at additional this many ConstructionYardTypes.")]
		public readonly int AdditionalConstructionYardCount = 0;

		[Desc("Build additional MCV if cash is above this.")]
		public readonly int BuildAdditionalMCVCashAmount = 5000;

		[Desc("Delay (in ticks) for giving orders to idle MCVs.")]
		public readonly int ScanForNewMcvInterval = 20;

		[Desc("Delay (in ticks) for checking and building a MCV.")]
		public readonly int BuildMcvInterval = 101;

		[Desc("Delay (in ticks) for moving a conyard to better expansion. Only works with more than 1 conyard.",
			"Set to 0 or less to disable periodic conyard relocation.")]
		public readonly int MoveConyardTick = 5700;

		[Desc("Allow generic base-expansion requests to relocate an existing conyard.",
			"Disable to reserve conyard relocation for exact stuck-placement recovery.")]
		public readonly bool RelocateConyardsForExpansion = true;

		[Desc("Minimum distance in cells that an existing conyard must move when relocating.")]
		public readonly int MinimumConyardRelocationDistance = 0;

		[Desc("Maximum failed destination searches before abandoning an exact conyard relocation request.")]
		public readonly int MaximumConyardRelocationAttempts = 5;

		[Desc("Maximum ticks allowed for an existing conyard relocation, including pre-move waits.")]
		public readonly int ConyardRelocationTimeout = 300;

		[Desc("Should moving the oldest or newest conyard be preferred? Random ordering if unset.")]
		public readonly bool? MoveOldConyardFirst = null;

		[Desc("Initial expansion mode chosen by AI.")]
		public readonly BotMcvExpansionMode InitialExpansionMode = BotMcvExpansionMode.CheckResource;

		[Desc("Allow the bot to switch expansion mode automatically on enough failure or successful attempts.")]
		public readonly bool ExpansionModeAutoSwitch = true;

		/* those are CheckResource mode options */
		[Desc("Minimum distance (in cells) from the found resource creator location when checking for MCV deployment location.")]
		public readonly int CRmodeMinDeployRadius = 2;

		[Desc("Maximum distance (in cells) the found resource creator location when checking for MCV deployment location.")]
		public readonly int CRmodeMaxDeployRadius = 20;

		[Desc("When moving to a resource, what distance (in cells) to resource should we attempt to maintain?")]
		public readonly int CRmodeTryMaintainRange = 8;

		[ConsumedConditionReference]
		[Desc("Condition enabling search past unreachable deployment cells.",
			"Null or false preserves the legacy search and produces no rejection diagnostics.")]
		public readonly BooleanExpression SkipUnreachableDeployCellsCondition = null;

		[Desc("Distance (in cells) to avoid a friendly conyard when choosing an expansion location.",
					"Recommended to set it equal or larger than ResourceMapStrideRadius.")]
		public readonly int CRmodeFriendlyConyardDislikeRange = 14;

		[Desc("Distance (in cells) to avoid a friendly refinery when choosing an expansion location.",
					"Recommended to set it equal or larger than ResourceMapStrideRadius.")]
		public readonly int CRmodeFriendlyRefineryDislikeRange = 14;

		/* those are CheckBase mode options */
		[Desc("Minimum distance (in cells) from center of the base expansion when checking for MCV deployment location.")]
		public readonly int CBmodeMinDeployRadius = 2;

		[Desc("Maximum distance (in cells) from center of the base expansion when checking for MCV deployment location.")]
		public readonly int CBmodeMaxDeployRadius = 20;

		[Desc("Perf/latency budget: after a site provider revokes an open MCV plan, the next idle-MCV scan runs within this many ticks",
			"(never later than the regular scan). Lower reacts faster; each early scan costs one DeployMcvs pass.")]
		public readonly int RevokeRescanTicks = 5;

		public override object Create(ActorInitializer init) { return new McvExpansionManagerBotModule(init.Self, this); }

		public override void RulesetLoaded(Ruleset rules, ActorInfo ai)
		{
			base.RulesetLoaded(rules, ai);

			if (MinimumConyardRelocationDistance < 0)
				throw new YamlException("MinimumConyardRelocationDistance cannot be negative.");

			if (MaximumConyardRelocationAttempts <= 0)
				throw new YamlException("MaximumConyardRelocationAttempts must be greater than zero.");

			if (ConyardRelocationTimeout <= 0)
				throw new YamlException("ConyardRelocationTimeout must be greater than zero.");

			if (RevokeRescanTicks <= 0)
				throw new YamlException("RevokeRescanTicks must be greater than zero.");
		}
	}

	public partial class McvExpansionManagerBotModule :
		ConditionalTrait<McvExpansionManagerBotModuleInfo>,
		IBotTick,
		IBotRespondToAttack,
		IBotBaseExpansion,
		INotifyActorDisposing
#if CAMEO_DEV_LOGGING
		, IBotDevSpans
#endif
	{
		// When ExpansionModeAutoSwitch is true, if the AI fails to find a deploy spot enough time even in CheckBase mode
		// NegativeMaxFailedAttempts is applied to make AI switch bettween modes more frequently until a successful attempt
		const int CRmodPositiveMaxFailedAttempts = 3;
		const int CBmodPositiveMaxFailedAttempts = 2;
		const int NegativeMaxFailedAttempts = 0;

		readonly World world;
		readonly Player player;
		readonly MersenneTwister random;
		readonly ActorIndex.OwnerAndNamesAndTrait<TransformsInfo> mcvs;
		readonly ActorIndex.OwnerAndNamesAndTrait<TransformsInfo> constructionMcvs;
		readonly ActorIndex.OwnerAndNamesAndTrait<BuildingInfo> constructionYards;
		readonly ActorIndex.OwnerAndNamesAndTrait<BuildingInfo> mcvFactories;
		readonly FrozenSet<string> constructionMcvTypes;

		/// <summary>Derived from the optional deployment-search condition; never enabled by default.</summary>
		public bool SkipUnreachableDeployCells { get; private set; }

		IBotPositionsUpdated[] notifyPositionsUpdated;
		IBotRequestUnitProduction[] requestUnitProduction;
		IBotSuggestRefineryProduction[] suggestRefineryProduction;
		IBotPlacementVeto[] placementVetoes = [];
		IBotMcvExpansionSiteProvider[] siteProviders;

		readonly Dictionary<Actor, CPos?> activeMCVs = [];
		readonly Dictionary<Actor, int> conyardRelocationTimeouts = [];

		// Plans a provider gave for orders this module queued, until the MCV transforms, is lost or goes idle again.
		readonly Dictionary<Actor, (int Provider, BotMcvPlan Plan)> issuedPlans = [];
		readonly McvRejectionLogGate<Actor> rejectionLog = new();

		// Reused snapshot of the issuedPlans keys for the per-tick revoke pass (no allocation per tick).
		readonly List<Actor> revokeSnapshot = [];

#if CAMEO_DEV_LOGGING
		// M6_TIME_SPANS_01 (DEV only, record only): see BotDevSpans.
		readonly BotDevSpans devSpans = new();
		BotDevSpans IBotDevSpans.DevSpans => devSpans;
#endif

		PathFinder pathfinder;
		ResourceMapBotModule resourceMapModule;
		PlayerResources playerResources;
		Actor mustUndeployCoyard;

		int scanInterval;
		int buildMCVInterval;
		int moveConyardInterval;
		int exactConyardRelocationInterval = -1;
		int exactConyardRelocationAttempts;
		bool firstTick = true;
		bool undeployEvenNoBase = false;
		bool allowfallback = true;

		BotMcvExpansionMode mcvExpansionMode;
		int mcvDeploymentMinDeployRadius;
		int mcvDeploymentMaxDeployRadius;
		int mcvDeploymentTryMaintainRange;
		int maxFailedAttempts;

		int failedAttempts;
		CPos? lastFailedCheckSpot;

		// It is unnecessary to respond every tick, we only need to respond once in a while.
		int attackrespondcooldown = 20;

		// Re-read from the resource map whenever its generation moves (the grid was built, or its readiness changed). It is never 0.
		int pathDistanceSquareFactor = 1;
		int factorGeneration = -1;

		// The unknown-ground fallback path-searches at most this many regions per call (nearest by straight distance first).
		const int UnknownRegionPathCandidates = 4;

		/// <summary>How many times the CheckResource fallback chose an unknown (never observed) region. A DEV logger reads it for the post-game
		/// <c>picks_on_unknown</c> count; the engine writes no rows. It is a counter, not saved, and nothing in the engine reads it.</summary>
		public int UnknownRegionPicks { get; private set; }

		public McvExpansionManagerBotModule(Actor self, McvExpansionManagerBotModuleInfo info)
			: base(info)
		{
			world = self.World;
			player = self.Owner;
			random = BotRandom.Create(world, player, 0x10); // deterministic per-module stream (lobby seed + client index + module salt)
			constructionMcvTypes = info.ConstructionMcvTypes.Count > 0 ? info.ConstructionMcvTypes : info.McvTypes;
			mcvs = new ActorIndex.OwnerAndNamesAndTrait<TransformsInfo>(world, info.McvTypes, player);
			constructionMcvs = new ActorIndex.OwnerAndNamesAndTrait<TransformsInfo>(world, constructionMcvTypes, player);
			constructionYards = new ActorIndex.OwnerAndNamesAndTrait<BuildingInfo>(world, info.ConstructionYardTypes, player);
			mcvFactories = new ActorIndex.OwnerAndNamesAndTrait<BuildingInfo>(world, info.McvFactoryTypes, player);
		}

		public override IEnumerable<VariableObserver> GetVariableObservers()
		{
			foreach (var observer in base.GetVariableObservers())
				yield return observer;

			if (Info.SkipUnreachableDeployCellsCondition != null)
				yield return new VariableObserver(DeploySearchConditionsChanged, Info.SkipUnreachableDeployCellsCondition.Variables);
		}

		void DeploySearchConditionsChanged(Actor self, IReadOnlyDictionary<string, int> conditions)
		{
			SkipUnreachableDeployCells = Info.SkipUnreachableDeployCellsCondition.Evaluate(conditions);
		}

		// REFSCAN D-6: engine placement legality, then every IBotPlacementVeto on the player actor.
		// With no implementer this is exactly CanPlaceBuilding: the loop is empty and draws nothing.
		bool CanDeployAt(CPos topLeft, ActorInfo building, BuildingInfo buildingInfo, Actor mcv)
		{
			if (!world.CanPlaceBuilding(topLeft, building, buildingInfo, mcv))
				return false;

			foreach (var veto in placementVetoes)
				if (veto.VetoesPlacement(player, topLeft, building))
					return false;

			return true;
		}

		protected override void Created(Actor self)
		{
			// Special case handling is required for the Player actor.
			// Created is called before Player.PlayerActor is assigned,
			// so we must query player traits from self, which refers
			// for bot modules always to the Player actor.
			notifyPositionsUpdated = self.TraitsImplementing<IBotPositionsUpdated>().ToArray();
			requestUnitProduction = self.TraitsImplementing<IBotRequestUnitProduction>().ToArray();
			suggestRefineryProduction = self.TraitsImplementing<IBotSuggestRefineryProduction>().ToArray();
			placementVetoes = self.TraitsImplementing<IBotPlacementVeto>().ToArray();
			pathfinder = world.WorldActor.Trait<PathFinder>();
			playerResources = self.Owner.PlayerActor.Trait<PlayerResources>();
		}

		protected override void TraitEnabled(Actor self)
		{
			// Avoid all AIs reevaluating assignments on the same tick, randomize their initial evaluation delay.
			scanInterval = random.Next(Info.ScanForNewMcvInterval, Info.ScanForNewMcvInterval << 1);
			buildMCVInterval = random.Next(Info.BuildMcvInterval, Info.BuildMcvInterval << 1);
			moveConyardInterval = Info.MoveConyardTick > 0
				? random.Next(Info.MoveConyardTick, Info.MoveConyardTick << 1)
				: -1;
		}

		void SwitchExpansionMode(BotMcvExpansionMode nextMode)
		{
			mcvExpansionMode = nextMode;
			switch (nextMode)
			{
				case BotMcvExpansionMode.CheckResource:
					mcvDeploymentMinDeployRadius = Info.CRmodeMinDeployRadius;
					mcvDeploymentMaxDeployRadius = Info.CRmodeMaxDeployRadius;
					mcvDeploymentTryMaintainRange = Info.CRmodeTryMaintainRange;
					break;

				case BotMcvExpansionMode.CheckBase:
					mcvDeploymentMinDeployRadius = Info.CBmodeMinDeployRadius;
					mcvDeploymentMaxDeployRadius = Info.CBmodeMaxDeployRadius;
					mcvDeploymentTryMaintainRange = (Info.CBmodeMaxDeployRadius + Info.CBmodeMinDeployRadius) >> 1;
					break;

				case BotMcvExpansionMode.CheckCurrentLocation:
					mcvDeploymentMinDeployRadius = Info.CBmodeMinDeployRadius;
					mcvDeploymentMaxDeployRadius = Info.CBmodeMaxDeployRadius;
					mcvDeploymentTryMaintainRange = 0;
					break;

				default:
					break;
			}
		}

		void FindBadDeploySpot(CPos? failedSpot)
		{
			lastFailedCheckSpot = failedSpot;

			if (!Info.ExpansionModeAutoSwitch)
			{
				if (++failedAttempts >= maxFailedAttempts)
					failedAttempts = maxFailedAttempts;
				return;
			}

			if (++failedAttempts >= maxFailedAttempts)
			{
				failedAttempts = 0;
				switch (mcvExpansionMode)
				{
					case BotMcvExpansionMode.CheckResource:
						SwitchExpansionMode(BotMcvExpansionMode.CheckBase);
						break;

					case BotMcvExpansionMode.CheckBase:
						SwitchExpansionMode(BotMcvExpansionMode.CheckResource);
						maxFailedAttempts = NegativeMaxFailedAttempts;
						break;

					case BotMcvExpansionMode.CheckCurrentLocation:
						SwitchExpansionMode(BotMcvExpansionMode.CheckResource);
						maxFailedAttempts = NegativeMaxFailedAttempts;
						break;
				}
			}
		}

		void FindGoodDeploySpot()
		{
			lastFailedCheckSpot = null;

			if (!Info.ExpansionModeAutoSwitch)
			{
				if (--failedAttempts <= -maxFailedAttempts)
					failedAttempts = -maxFailedAttempts;
				return;
			}

			if (--failedAttempts <= -maxFailedAttempts)
			{
				switch (mcvExpansionMode)
				{
					case BotMcvExpansionMode.CheckResource:
						maxFailedAttempts = CRmodPositiveMaxFailedAttempts;
						failedAttempts = -maxFailedAttempts;
						break;

					case BotMcvExpansionMode.CheckBase:
						maxFailedAttempts = CRmodPositiveMaxFailedAttempts;
						failedAttempts = maxFailedAttempts - 1;
						SwitchExpansionMode(BotMcvExpansionMode.CheckResource);
						break;

					case BotMcvExpansionMode.CheckCurrentLocation:
						maxFailedAttempts = CBmodPositiveMaxFailedAttempts;
						failedAttempts = maxFailedAttempts - 1;
						SwitchExpansionMode(BotMcvExpansionMode.CheckBase);
						break;
				}
			}
		}

		public (CPos? ExpandLocation, int Attraction, CPos? CheckSpot) GetExpansionCenter(Actor mcv, Mobile mobile, bool allowfallback)
		{
			/*
			 * indiceSideLengthSquare (which is equal to indiceSideLength * indiceSideLength) is used as the basic unit to calculate the attraction of a candidate,
			 * we  compare the attraction on the same scale on different factors, such as candidate's distance to current MCV and ally construction yard & refinery within range, etc:
			 *
			 * 1). the weight of candidate's distance-square to current MCV
			 *
			 *     a) if not Mobile: range from 0 to -indiceSideLengthSquare.
			 *
			 *     The reason why:
			 *
			 *     It is calculated as "(candidate - mcv.Location).LengthSquared / pathDistanceSquareFactor".
			 *     note that: pathDistanceSquareFactor = resourceMapIndicesColumnCount * resourceMapIndicesColumnCount + resourceMapIndicesRowCount * resourceMapIndicesRowCount,
			 *
			 *     Consider a map, we divide it at the length of indiceSideLength = r, and then its resourceMapIndicesColumnCount = a, resourceMapIndicesRowCount = b,
			 *     so the map.width ≈ a*r, map.height ≈ b*r,
			 *     the maximum euclid distance-square between two points on the map is (a*r)(a*r) + (b*r)(b*r),
			 *     so the maximum "weight of candidate's distance to current MCV" is from 0 to -((a*r)(a*r) + (b*r)(b*r)) / (a*a + b*b) = -r*r = -indiceSideLengthSquare.
			 *
			 *     b) if Mobile: range depends on pathfinding distance in cell.
			 *
			 *     It is calculated as "pathfindDistance * pathfindDistance / pathDistanceSquareFactor".
			 *
			 * 2). the weight of friendly construction yard within range: -indiceSideLengthSquare. If it belongs to an ally, -indiceSideLengthSquare/2.
			 *
			 * 3). the weight of enemy within range: -indiceSideLengthSquare*8 for base building, otherwise -indiceSideLengthSquare/64
			 *
			 * 4). the weight of friendly refinery within range (not for CheckBase mode): -indiceSideLengthSquare. If it belongs to an ally, -indiceSideLengthSquare/2.
			 *
			 * 5). the weight of resource amount (only for CheckResource mode): from 0 to +indiceSideLengthSquare/8.
			 *
			 *     The reason why:
			 *
			 *     The maximum resource amount in a indice of resource map is approximately indiceSideLengthSquare (full of it), but a stride full of resources is less likely to
			 *     have room for buildings. So we prefer the indice have half of resource cells the most, which may give us enough room to place buildings.
			 *
			 *     so the weight can be: (indiceSideLengthSquare/2) - |(indiceResourceCellCount - (indiceSideLengthSquare/2))|, range from (0 to +indiceSideLengthSquare/2).
			 *
			 *     Note: In practive resource weight is not very important, we cannot let MCV go a long way just for a rich resource spot.
			 *     We have to take only 1/4 of it, wich is (0 to +indiceSideLengthSquare/8),
			 *     and apply some additional method to filter the indice for acceptable resource (not too low).
			 */
			var indiceSideLengthSquare = resourceMapModule.GetIndiceSideLength() * resourceMapModule.GetIndiceSideLength();
			RefreshDistanceFactor();
			switch (mcvExpansionMode)
			{
				/*
				 * CheckBase mode only considers the distance to current MCV, ally construction yard within range and enemy buildings within range.
				 * Attaction has a base value of indiceSideLengthSquare >> 1 (1/2 of the maximum distance weight, 1/ sqrt(2) ≈ 1/1.4 of maximum euclid distance in map)
				 */
				case BotMcvExpansionMode.CheckBase:
					var cb_conyardlocs = world.ActorsHavingTrait<Building>()
						.Where(a => a.Owner.IsAlliedWith(player) && Info.ConstructionYardTypes.Contains(a.Info.Name))
						.Select(a => (a.Location, a.Owner == player))
						.ToArray();
					CPos? cb_suitablespot = null;
					CPos? cb_checkspot = null;
					var cb_best = int.MinValue;

					for (var i = 0; i < resourceMapModule.GetIndicesLength(); i++)
					{
						var cb_indice = resourceMapModule.GetIndice(i);
						var indiceCenter = cb_indice.IndiceCenter;

						// Unknown ground reads zero threat because nothing was seen there, which is not "safe": it is not a candidate here.
						if (cb_indice.Knowledge == RegionKnowledge.NotReady || lastFailedCheckSpot == indiceCenter)
							continue;

						var attraction = indiceSideLengthSquare >> 1;

						attraction -= (indiceCenter - mcv.Location).LengthSquared / pathDistanceSquareFactor;

						attraction -= CalculateThreats(indiceSideLengthSquare, i);

						foreach (var (location, isAlly) in cb_conyardlocs)
						{
							var sdistance = (indiceCenter - location).LengthSquared;
							if (sdistance <= indiceSideLengthSquare)
							{
								if (isAlly)
									attraction -= indiceSideLengthSquare;
								else
									attraction -= indiceSideLengthSquare << 1;
							}
						}

						foreach (var (othermcv, dest) in activeMCVs)
						{
							if (dest == indiceCenter && othermcv != mcv)
								attraction -= indiceSideLengthSquare << 1;
						}

						if (!allowfallback)
						{
							var sdistance = (indiceCenter - mcv.Location).LengthSquared;
							if (sdistance <= indiceSideLengthSquare)
								attraction -= indiceSideLengthSquare << 1;
						}

						if (attraction > cb_best)
						{
							cb_best = attraction;
							cb_checkspot = indiceCenter;
							cb_suitablespot = indiceCenter;
						}
					}

					// No known candidate: stay and deploy where the MCV is, as before (USER rule: an MCV never wanders). The unknown-ground
					// fallback belongs to CheckResource only.
					return (cb_suitablespot ?? mcv.Location, cb_best, cb_checkspot);

				/*
				 * CheckResource mode considers the distance to current MCV, ally construction yard & refinery within range,
				 * Attaction has a base value of:
				 * 1. if not Mobile: indiceSideLengthSquare >> 2 (1/4 of the maximum distance weight, = 0.5 of the maximum euclid distance in map)
				 * 2. if Mobile: indiceSideLengthSquare >> 1 (1/2 of the maximum distance weight, ≈ 0.71 of the maximum euclid distance in map)
				 */
				case BotMcvExpansionMode.CheckResource:

					// No regions (no resource layer, or a degenerate map): there is nothing to rank and nothing to average over.
					// Answer "no site" before anything is divided or scanned, exactly like a ranking that rejected every region.
					var cr_regionCount = resourceMapModule.GetIndicesLength();
					if (cr_regionCount == 0)
						return (null, int.MinValue, null);

					var cr_refinarylocs = world.ActorsHavingTrait<Refinery>()
						.Where(a => a.Owner == player && resourceMapModule.Info.RefineryTypes.Contains(a.Info.Name))
						.Select(a => a.Location)
						.ToArray();

					var cr_conyardlocs = world.ActorsHavingTrait<Building>()
						.Where(a => a.Owner.IsAlliedWith(player) && Info.ConstructionYardTypes.Contains(a.Info.Name))
						.Select(a => (a.Location, a.Owner != player))
						.ToArray();

					// We only take indice has more than the half of average indice value (in weight calculation), to skip the indice with very poor resource
					// when failedAttempts is acceptable.
					var thresholdRes = 0;
					for (var i = 0; i < resourceMapModule.GetIndicesLength(); i++)
					{
						var resourceCellCounts = resourceMapModule.GetIndice(i).ResourceCellsCount;
						thresholdRes += (indiceSideLengthSquare >> 1) - Math.Abs(resourceCellCounts - (indiceSideLengthSquare >> 1));
					}

					thresholdRes = (thresholdRes / cr_regionCount) >> 1;

					CPos? cr_suitablespot = null;
					CPos? cr_checkspot = null;
					var cr_best = int.MinValue;

					for (var i = 0; i < resourceMapModule.GetIndicesLength(); i++)
					{
						var indice = resourceMapModule.GetIndice(i);
						var indiceCenter = indice.IndiceCenter;
						var resourceCellsCount = indice.ResourceCellsCount;
						var resourceCreatorLocs = indice.ResourceCreatorLocs;

						if ((failedAttempts > maxFailedAttempts >> 1 && resourceCellsCount <= thresholdRes) || lastFailedCheckSpot == indiceCenter)
							continue;

						// Nothing was ever seen of this region: it is not ranked on what a stray actor might say, and it is not "empty".
						// RankUnknownRegions covers it, last and by distance only, when no known region is left.
						if (indice.Knowledge == RegionKnowledge.NotReady)
							continue;

						// A region with neither resource cells nor a creator has no place to go: its (0,0) centre is not a destination.
						if (!indice.TryGetAnchor(out var anchor))
							continue;

						var attraction = 0;
						if (mobile == null)
						{
							attraction = indiceSideLengthSquare >> 2;
							attraction -= (anchor - mcv.Location).LengthSquared / pathDistanceSquareFactor;
						}
						else
						{
							attraction = indiceSideLengthSquare >> 1;

							var path = pathfinder.FindPathToTargetCells(mcv, mcv.Location, [anchor], BlockedByActor.None);

							if (path == PathFinder.NoPath)
								continue;

							attraction -= path.Count * path.Count / pathDistanceSquareFactor;
						}

						// it is better that resource cells takes only half of the indice cells, which give us the place to place building.
						attraction += ((indiceSideLengthSquare >> 1) - Math.Abs(resourceCellsCount - (indiceSideLengthSquare >> 1))) >> 2;
						attraction += 8 * resourceCreatorLocs.Length;

						var resCenter = resourceCreatorLocs.Length == 0 || random.Next(2) > 0 ? anchor : resourceCreatorLocs.Random(random);

						attraction -= CalculateThreats(indiceSideLengthSquare, i);

						// Own refineries only (the filter above), so the penalty is always the full one.
						foreach (var location in cr_refinarylocs)
						{
							var sdistance = (resCenter - location).LengthSquared;
							if (sdistance <= Info.CRmodeFriendlyRefineryDislikeRange * Info.CRmodeFriendlyRefineryDislikeRange)
								attraction -= indiceSideLengthSquare << 1;
						}

						foreach (var (location, isAlly) in cr_conyardlocs)
						{
							var sdistance = (resCenter - location).LengthSquared;
							if (sdistance <= Info.CRmodeFriendlyConyardDislikeRange * Info.CRmodeFriendlyConyardDislikeRange)
							{
								if (isAlly)
									attraction -= indiceSideLengthSquare;
								else
									attraction -= indiceSideLengthSquare << 1;
							}
						}

						foreach (var (othermcv, dest) in activeMCVs)
						{
							if (dest == indiceCenter && othermcv != mcv)
								attraction -= indiceSideLengthSquare << 1;
						}

						if (!allowfallback)
						{
							var sdistance = (resCenter - mcv.Location).LengthSquared;
							if (sdistance <= Info.CRmodeFriendlyConyardDislikeRange * Info.CRmodeFriendlyConyardDislikeRange)
								attraction -= indiceSideLengthSquare << 1;
						}

						if (attraction > cr_best)
						{
							cr_best = attraction;
							cr_checkspot = indiceCenter;
							cr_suitablespot = resCenter;
						}
					}

					// C-3: with no region the bot knows anything about to rank, it is not stranded: unknown ground is ranked last, by distance only.
					if (cr_suitablespot == null)
						return RankUnknownRegions(mcv, mobile, indiceSideLengthSquare);

					return (cr_suitablespot, cr_best, cr_checkspot);

				case BotMcvExpansionMode.CheckCurrentLocation:
					return (mcv.Location, int.MaxValue, null);

				default:
					return (null, int.MinValue, null);
			}
		}

		// C-3. CheckResource's fallback when no region with known content is a candidate: the NotReady regions (nothing of them was ever seen)
		// ranked by distance alone, so a classic bot on a shrouded map still has somewhere to go, and going there is scouting. NO content is read:
		// no resource count, creator, threat or refinery (reading them would be reading what the bot has not seen), and no random draw.
		// Cost (C1, no lag spike): every unknown region is ranked by STRAIGHT distance (arithmetic only); only the UnknownRegionPathCandidates
		// nearest are path-searched, nearest first, and the first reachable one is taken. At most that many path searches per call.
		(CPos? Location, int Attraction, CPos? CheckSpot) RankUnknownRegions(Actor mcv, Mobile mobile, int indiceSideLengthSquare)
		{
			Span<int> nearestIndex = stackalloc int[UnknownRegionPathCandidates];
			Span<int> nearestAttraction = stackalloc int[UnknownRegionPathCandidates];
			var found = 0;
			for (var i = 0; i < resourceMapModule.GetIndicesLength(); i++)
			{
				var indice = resourceMapModule.GetIndice(i);
				if (indice.Knowledge != RegionKnowledge.NotReady || lastFailedCheckSpot == indice.IndiceCenter)
					continue;

				var attraction = (indiceSideLengthSquare >> 1) - (indice.IndiceCenter - mcv.Location).LengthSquared / pathDistanceSquareFactor;
				foreach (var (othermcv, dest) in activeMCVs)
				{
					if (dest == indice.IndiceCenter && othermcv != mcv)
						attraction -= indiceSideLengthSquare << 1;
				}

				// Keep the best UnknownRegionPathCandidates, best first; on a tie the earlier region stays ahead.
				ResourceRegionMath.KeepBest(nearestIndex, nearestAttraction, ref found, attraction, i);
			}

			for (var n = 0; n < found; n++)
			{
				var center = resourceMapModule.GetIndice(nearestIndex[n]).IndiceCenter;
				if (mobile != null && pathfinder.FindPathToTargetCells(mcv, mcv.Location, [center], BlockedByActor.None) == PathFinder.NoPath)
					continue;

				UnknownRegionPicks++;
				return (center, nearestAttraction[n], center);
			}

			return (null, int.MinValue, null);
		}

		int CalculateThreats(int indiceSideLengthSquare, int index)
		{
			var baseIndice = resourceMapModule.GetIndice(index);

			var (indiceCount, nearbyEnemyThreat, nearbyEnemyBaseThreat) = resourceMapModule.GetNearbyIndicesThreat(index);

			var indiceEnemyBaseThreat = Math.Max(baseIndice.EnemyBaseCount - baseIndice.FriendlyBaseCount, 0);

			var indiceEnemyUnitThreat = Math.Max(baseIndice.EnemyUnitCount - baseIndice.FriendlyUnitCount, 0);

			if (indiceCount == 0)
				return (indiceEnemyUnitThreat * indiceSideLengthSquare >> 6) + (indiceEnemyBaseThreat * indiceSideLengthSquare << 3);

			return ((indiceEnemyUnitThreat * indiceSideLengthSquare + nearbyEnemyThreat * indiceSideLengthSquare / indiceCount) >> 6) +
							((indiceEnemyBaseThreat * indiceSideLengthSquare + nearbyEnemyBaseThreat * indiceSideLengthSquare / indiceCount) << 3);
		}

		void IBotTick.BotTick(IBot bot)
		{
#if CAMEO_DEV_LOGGING
			devSpans.Begin();
#endif
			TickConyardRelocationTimeouts();
			TickYardLossRecovery(bot);
			RevokeOpenPlans(bot);
			TickBoundYardOrders(bot);
#if CAMEO_DEV_LOGGING
			devSpans.End("span_plans_us");
#endif

			attackrespondcooldown--;

			if (firstTick)
			{
				resourceMapModule = bot.Player.PlayerActor.TraitsImplementing<ResourceMapBotModule>().FirstOrDefault(t => t.IsTraitEnabled());
				siteProviders = bot.Player.PlayerActor.TraitsImplementing<IBotMcvExpansionSiteProvider>().ToArray();
				SwitchExpansionMode(Info.InitialExpansionMode);

				DeployMcvs(bot, false);
				firstTick = false;
#if CAMEO_DEV_LOGGING
				devSpans.End("span_first_us");
#endif
			}

			if (--scanInterval <= 0)
			{
				CleanActiveMcvs();
#if CAMEO_DEV_LOGGING
				devSpans.End("span_clean_us");
#endif

				scanInterval = Info.ScanForNewMcvInterval;
				DeployMcvs(bot, true);
			}

			if (--buildMCVInterval <= 0)
			{
				buildMCVInterval = Info.BuildMcvInterval;
				BuildMCV(bot);
#if CAMEO_DEV_LOGGING
				devSpans.End("span_build_us");
#endif
			}

			if (exactConyardRelocationInterval > 0 && --exactConyardRelocationInterval <= 0)
			{
				RelocateRequiredConyard(bot);
#if CAMEO_DEV_LOGGING
				devSpans.End("span_relocate_us");
#endif
			}

			if (moveConyardInterval > 0 && --moveConyardInterval <= 0)
			{
				CleanActiveMcvs();
#if CAMEO_DEV_LOGGING
				devSpans.End("span_clean_us");
#endif

				moveConyardInterval = Info.MoveConyardTick;
				UnDeployConyard(bot);
#if CAMEO_DEV_LOGGING
				devSpans.End("span_undeploy_us");
#endif
			}
		}

		void CleanActiveMcvs()
		{
			SettleIssuedPlans();

			foreach (var amcv in activeMCVs.Keys.ToList())
			{
				if (!amcv.IsDead && amcv.IsInWorld)
					continue;

				var replacement = amcv.ReplacedByActor;
				var destination = activeMCVs[amcv];
				activeMCVs.Remove(amcv);
				conyardRelocationTimeouts.Remove(amcv);
				if (replacement != null && !replacement.IsDead && replacement.IsInWorld && Info.McvTypes.Contains(replacement.Info.Name))
					activeMCVs[replacement] = destination;
			}
		}

		void TickConyardRelocationTimeouts()
		{
			foreach (var conyard in conyardRelocationTimeouts.Keys.ToList())
			{
				var remaining = conyardRelocationTimeouts[conyard] - 1;
				if (!conyard.IsInWorld || conyard.IsDead)
				{
					conyardRelocationTimeouts.Remove(conyard);
					if (activeMCVs.Remove(conyard, out var destination))
					{
						var replacement = conyard.ReplacedByActor;
						if (replacement != null && !replacement.IsDead && replacement.IsInWorld &&
							Info.McvTypes.Contains(replacement.Info.Name))
						{
							activeMCVs[replacement] = destination;
							conyardRelocationTimeouts[replacement] = remaining;
						}
					}

					if (mustUndeployCoyard == conyard)
					{
						mustUndeployCoyard = null;
						exactConyardRelocationInterval = -1;
						exactConyardRelocationAttempts = 0;
					}
				}
				else if (remaining <= 0)
				{
					conyardRelocationTimeouts.Remove(conyard);
					activeMCVs.Remove(conyard);
					if (mustUndeployCoyard == conyard)
					{
						mustUndeployCoyard = null;
						exactConyardRelocationInterval = -1;
						exactConyardRelocationAttempts = 0;
					}
				}
				else
					conyardRelocationTimeouts[conyard] = remaining;
			}
		}

		void BuildMCV(IBot bot)
		{
			if (Info.McvTypes.Count <= 0)
				return;
			if (AIUtils.CountActorByCommonName(mcvFactories) <= 0)
				return;
			var mcvNum = AIUtils.CountActorByCommonName(constructionMcvs);
			var conyardNum = AIUtils.CountActorByCommonName(constructionYards);

			var mcvShouldHave = playerResources.GetCashAndResources() >= Info.BuildAdditionalMCVCashAmount
				? Info.MinimumConstructionYardCount + Info.AdditionalConstructionYardCount : Info.MinimumConstructionYardCount;

			// If we only have 1 MCV and no conyard, we should be allowed to build another MCV.
			// Otherwise, when an mcv is on the move and we should wait.
			if ((conyardNum <= 0 && mcvNum > 1) || (conyardNum > 0 && mcvNum > 0))
				return;

			if (conyardNum + mcvNum >= mcvShouldHave)
				return;

			// We have MCV in production queue, let's wait.
			if (mcvFactories.Actors
				.Any(a => !a.IsDead && a.TraitsImplementing<ProductionQueue>().Any(t => t.Enabled && t.AllQueued().Any(q => constructionMcvTypes.Contains(q.Item)))))
				return;

			// We have MCV in production queue, let's wait.
			if (player.PlayerActor.TraitsImplementing<ProductionQueue>()
				.Any(t => t.Enabled && t.AllQueued().Any(q => constructionMcvTypes.Contains(q.Item))))
				return;
			var unitBuilder = requestUnitProduction.FirstEnabledTraitOrDefault();
			if (unitBuilder == null)
				return;

			var producibleMcvTypes = world.ActorsWithTrait<ProductionQueue>()
				.Where(a => a.Actor.Owner == player && a.Trait.Enabled)
				.SelectMany(a => a.Trait.BuildableItems())
				.Select(a => a.Name)
				.Where(constructionMcvTypes.Contains)
				.Distinct()
				.ToArray();
			if (producibleMcvTypes.Length == 0)
				return;

			var mcvType = producibleMcvTypes.Random(random);

			// Make sure we only request one MCV at a time.
			if (unitBuilder.RequestedProductionCount(bot, mcvType) <= 0)
				unitBuilder.RequestUnitProduction(bot, mcvType);
		}

		// Hovering MCVs keep FlyIdle while waiting for orders. Only accept stationary hover
		// with no pending or child activity; other aircraft may circle during FlyIdle.
		static bool IsIdleHover(Actor actor) =>
			actor.CurrentActivity is FlyIdle { NextActivity: null, ChildActivity: null, IsCanceling: false } &&
			actor.TraitOrDefault<Aircraft>()?.Info is { CanHover: true, IdleSpeed: <= 0 };

		void DeployMcvs(IBot bot, bool chooseLocation)
		{
			var newMCVs = world.ActorsHavingTrait<Transforms>()
				.Where(a => (a.Owner == player && a.IsIdle && Info.McvTypes.Contains(a.Info.Name)) ||
					(a.Owner == player && Info.McvTypes.Contains(a.Info.Name) && IsIdleHover(a)));

			foreach (var mcv in newMCVs)
			{
				if (!ReferenceEquals(mcv, yardLossSubject) && !yardOrders.ContainsKey(mcv) && !YardRescanHeld(mcv))
					DeployMcv(bot, mcv, chooseLocation);
#if CAMEO_DEV_LOGGING
				devSpans.End("span_deploy_us");
#endif
			}
		}

		void UnDeployConyard(IBot bot)
		{
			if (activeMCVs.Count > 0)
				return;

			var conyards = constructionYards.Actors
				.Where(a => !a.IsDead);

			var moveOldConyardFirst = Info.MoveOldConyardFirst ?? random.Next(2) > 0;

			if (moveOldConyardFirst)
				conyards = conyards.OrderBy(a => a.ActorID);
			else
				conyards = conyards.OrderByDescending(a => a.ActorID);

			var conyardslist = conyards.ToList();

			if (conyardslist.Count > 1 || undeployEvenNoBase)
			{
				// We don't want to interrupt refinery production, otherwise it may cause a dead loop of deploy/undeploy.
				var movableMCV = conyardslist.FirstOrDefault(a => !a.TraitsImplementing<ProductionQueue>()
				.Any(t => t.Enabled && t.AllQueued().Any(q => resourceMapModule.Info.RefineryTypes.Contains(q.Item))));

				if (movableMCV != null)
					TryQueueConyardRelocation(bot, movableMCV, allowfallback);

				undeployEvenNoBase = false;
			}
		}

		void RelocateRequiredConyard(IBot bot)
		{
			if (mustUndeployCoyard == null)
				return;

			if (!mustUndeployCoyard.IsInWorld || mustUndeployCoyard.IsDead || mustUndeployCoyard.Owner != player)
			{
				conyardRelocationTimeouts.Remove(mustUndeployCoyard);
				mustUndeployCoyard = null;
				exactConyardRelocationInterval = -1;
				return;
			}

			// Do not let the relocation policy or destination be consumed by a different MCV.
			CleanActiveMcvs();
			if (activeMCVs.Count > 0 || mcvs.Actors.Any(a => !a.IsDead))
			{
				exactConyardRelocationInterval = 20;
				return;
			}

			// Placement recovery cancels the blocked production first. Wait for that order to resolve
			// instead of interrupting another active production item.
			if (mustUndeployCoyard.TraitsImplementing<ProductionQueue>()
				.Any(t => t.Enabled && t.AllQueued().Any()))
			{
				exactConyardRelocationInterval = 20;
				return;
			}

			if (TryQueueConyardRelocation(bot, mustUndeployCoyard, false))
			{
				mustUndeployCoyard = null;
				exactConyardRelocationInterval = -1;
				exactConyardRelocationAttempts = 0;
			}
			else if (++exactConyardRelocationAttempts >= Info.MaximumConyardRelocationAttempts)
			{
				conyardRelocationTimeouts.Remove(mustUndeployCoyard);
				mustUndeployCoyard = null;
				exactConyardRelocationInterval = -1;
				exactConyardRelocationAttempts = 0;
			}
			else
				exactConyardRelocationInterval = 100;
		}

		bool TryQueueConyardRelocation(IBot bot, Actor conyard, bool fallback)
		{
			var transformsIntoMobile = conyard.TraitsImplementing<TransformsIntoMobile>()
				.FirstOrDefault(t => !t.IsTraitDisabled && t.Info.RedeployAfterMove);
			if (transformsIntoMobile == null)
				return false;

			// Match the same first enabled transform that TransformsIntoMobile will resolve.
			var transform = conyard.TraitsImplementing<Transforms>()
				.FirstOrDefault(t => !t.IsTraitDisabled && !t.IsTraitPaused);
			if (transform == null || !Info.McvTypes.Contains(transform.Info.IntoActor)
				|| !world.Map.Rules.Actors.TryGetValue(transform.Info.IntoActor, out var mcvInfo))
				return false;

			var redeployInfo = mcvInfo.TraitInfoOrDefault<TransformsInfo>();
			var buildingInfo = conyard.Info.TraitInfoOrDefault<BuildingInfo>();
			if (redeployInfo == null || buildingInfo == null)
				return false;

			// Providers are asked before the manager's own search. A yard takes no plan of its own: Deferred and NoLegalSite
			// (and any kind it cannot take) answer false before any search, bookkeeping, request or order; the callers' false
			// handling (retry at the next interval, or the bounded relocation attempts) is the way out.
			var yardPlan = AskSiteProviders(conyard, out var yardProvider);
			var yardEffects = McvPlanRouter.Route(yardPlan.Kind, true);
			if (!yardEffects.RunsLegacyPath)
			{
				RejectPlan(conyard, yardPlan, yardProvider, yardEffects.Rejection);
				return false;
			}

			var (deployLocation, resourceLocation, checkLocation, attraction) =
				ChooseMcvDeployLocation(conyard, conyard.Info, buildingInfo, redeployInfo.Offset, fallback, yardPlan);
			if (!deployLocation.HasValue || attraction <= 0)
				return false;

			var minimumDistance = Info.MinimumConyardRelocationDistance;
			if ((deployLocation.Value - conyard.Location).LengthSquared < minimumDistance * minimumDistance)
			{
				FindBadDeploySpot(checkLocation);
				return false;
			}

			var locomotor = world.WorldActor.TraitsImplementing<Locomotor>()
				.FirstOrDefault(l => l.Info.Name == transformsIntoMobile.Info.Locomotor);
			if (locomotor == null ||
				!pathfinder.PathMightExistForLocomotorBlockedByImmovable(locomotor, conyard.Location, deployLocation.Value))
			{
				FindBadDeploySpot(checkLocation);
				return false;
			}

			activeMCVs[conyard] = checkLocation;
			if (!conyardRelocationTimeouts.ContainsKey(conyard))
				conyardRelocationTimeouts[conyard] = Info.ConyardRelocationTimeout;
			if (resourceLocation.HasValue)
			{
				foreach (var srp in suggestRefineryProduction)
					srp.RequestLocation(resourceLocation.Value, deployLocation.Value, conyard);
			}

			// TransformsIntoMobile persists this destination through the transform and queues the
			// matching redeploy order, avoiding a second location search from the unpacked MCV.
			bot.QueueOrder(new Order("Move", conyard, Target.FromCell(world, deployLocation.Value), false));
			return true;
		}

		// Find any MCV and deploy them at a sensible location.
		void DeployMcv(IBot bot, Actor mcv, bool move)
		{
			CPos? desiredLocation;
			var transformsInfo = mcv.Info.TraitInfo<TransformsInfo>();
			var actorInfo = world.Map.Rules.Actors[transformsInfo.IntoActor];
			var bi = actorInfo.TraitInfoOrDefault<BuildingInfo>();
			if (bi == null)
				return;

			if (move)
			{
				if (!mcv.Info.HasTraitInfo<IMoveInfo>())
					return;

				// An MCV that is idle again with a plan still open did not finish it: close that plan before asking again.
				CloseOpenPlan(mcv, BotMcvPlanOutcome.Abandoned);

#if CAMEO_DEV_LOGGING
				devSpans.End("span_deploy_us");
#endif
				var plan = AskSiteProviders(mcv, out var provider);
#if CAMEO_DEV_LOGGING
				devSpans.End("span_ask_us");
#endif
				var effects = McvPlanRouter.Route(plan.Kind, false);
				var yardSafety = YardSafety(mcv);
				var field = plan.RecoveryFieldCentre ?? (plan.Kind == BotMcvPlanKind.FieldSite ? plan.Cell : null);
				if (yardSafety != null && field.HasValue && yardSafety.YardFieldBlocked(mcv, field.Value))
				{
					RejectPlan(mcv, plan, provider, BotMcvPlanRejection.IllegalCell);
					return;
				}
				if (effects.Action == McvPlanAction.RetreatMove)
				{
					QueueRetreat(bot, mcv, plan, provider);
					return;
				}

				if (effects.Action == McvPlanAction.DeployAtCell)
				{
					if (QueueDeployAtCell(bot, mcv, plan, provider, effects, actorInfo, bi, transformsInfo.Offset))
					{
						if (yardSafety != null)
							BeginYardOrder(mcv, yardSafety, plan.Cell.Value, field, "exact_plan");
						else
							QueueDeployTransform(bot, mcv, plan.Cell.Value);
					}

					return;
				}

				if (!effects.RunsLegacyPath)
				{
					RejectPlan(mcv, plan, provider, effects.Rejection);
					return;
				}

				// A FieldSite waypoint off the map is refused before the search (never true for an empty Via).
				if (!ViaOnMap(plan.Via))
				{
					RejectPlan(mcv, plan, provider, BotMcvPlanRejection.OffMap);
					return;
				}

				var (deployLocation, resLoc, checkloc, _) = ChooseMcvDeployLocation(mcv, actorInfo, bi, transformsInfo.Offset, allowfallback, plan);
				allowfallback = true;
				desiredLocation = deployLocation;
				if (desiredLocation == null)
				{
					if (plan.ReportNoDeployCell)
						RejectPlan(mcv, plan, provider, BotMcvPlanRejection.NoDeployCell);

					return;
				}

				field ??= resLoc;
				if (yardSafety != null && field.HasValue && yardSafety.YardFieldBlocked(mcv, field.Value))
				{
					RejectPlan(mcv, plan, provider, BotMcvPlanRejection.IllegalCell);
					return;
				}

				activeMCVs[mcv] = checkloc;
				if (resLoc != null)
				{
					foreach (var srp in suggestRefineryProduction)
						srp.RequestLocation(resLoc.Value, desiredLocation.Value, mcv);
				}

				QueueViaOrders(bot, mcv, plan.Via);
				bot.QueueOrder(new Order("Move", mcv, Target.FromCell(world, desiredLocation.Value), true));
				if (effects.RecordsPlan)
				{
					issuedPlans[mcv] = (provider, plan);
					SendReceipt(provider, mcv, plan, BotMcvPlanOutcome.Ordered, BotMcvPlanRejection.None, null);
				}

				if (yardSafety != null)
				{
					BeginYardOrder(mcv, yardSafety, desiredLocation.Value, field, "field_plan");
					return;
				}
			}
			else
			{
				if (!CanDeployAt(mcv.Location + transformsInfo.Offset, actorInfo, bi, mcv))
					return;
				desiredLocation = mcv.Location;
			}

			QueueDeployTransform(bot, mcv, desiredLocation.Value);
		}

		// The deploy order and the base notice shared by every deploying path (search, DeployHere, in place).
		void QueueDeployTransform(IBot bot, Actor mcv, CPos desiredLocation)
		{
			bot.QueueOrder(new Order("DeployTransform", mcv, true));
			NoteYardDeployPosition(desiredLocation);
		}

		void NoteYardDeployPosition(CPos desiredLocation)
		{
			// When we don't have a construction yard, we notify the new location to other traits for defence,
			// If not, we only notify sometimes, because we are not sure if mcv can successfully deploy at the desired location.
			// TODO: This could be addressed via INotifyTransform.
			if (constructionYards.Actors.All(a => a.IsDead) || random.Next(2) > 0)
			{
				foreach (var n in notifyPositionsUpdated)
				{
					n.UpdatedBaseCenter(desiredLocation);
					n.UpdatedDefenseCenter(desiredLocation);
				}
			}
		}

		// The plan's waypoints as Move orders: the first replaces the current activity, the rest queue behind it. None for an empty Via.
		void QueueViaOrders(IBot bot, Actor mcv, ImmutableArray<CPos> via)
		{
			foreach (var (cell, queued) in McvPlanRouter.ViaOrders(via))
				bot.QueueOrder(new Order("Move", mcv, Target.FromCell(world, cell), queued));
		}

		bool ViaOnMap(ImmutableArray<CPos> via)
		{
			if (via.IsDefaultOrEmpty)
				return true;

			foreach (var cell in via)
				if (!world.Map.Contains(cell))
					return false;

			return true;
		}

		// Retreat: one non-queued Move out of reach. No open plan, no receipt, no activeMCVs entry; an off-map cell is Rejected.
		void QueueRetreat(IBot bot, Actor mcv, in BotMcvPlan plan, int provider)
		{
			if (!plan.Cell.HasValue || !world.Map.Contains(plan.Cell.Value))
			{
				RejectPlan(mcv, plan, provider, BotMcvPlanRejection.OffMap);
				return;
			}

			bot.QueueOrder(new Order("Move", mcv, Target.FromCell(world, plan.Cell.Value), false));
		}

		// DeployHere: found the base on exactly the plan's cell. Refused (Rejected receipt, nothing ordered) when the cell or a waypoint
		// is off the map, or the yard cannot be placed there. Otherwise the waypoints, the Move to the cell, the bookkeeping and the
		// Ordered receipt of the search path; the caller then queues the deploy.
		bool QueueDeployAtCell(IBot bot, Actor mcv, in BotMcvPlan plan, int provider, in McvPlanEffects effects, ActorInfo actorInfo, BuildingInfo bi, CVec offset)
		{
			if (!plan.Cell.HasValue || !world.Map.Contains(plan.Cell.Value) || !ViaOnMap(plan.Via))
			{
				RejectPlan(mcv, plan, provider, BotMcvPlanRejection.OffMap);
				return false;
			}

			var cell = plan.Cell.Value;
			if (!CanDeployAt(cell + offset, actorInfo, bi, mcv))
			{
				RejectPlan(mcv, plan, provider, BotMcvPlanRejection.IllegalCell);
				return false;
			}

			if (plan.RecoveryFieldCentre is CPos fieldCentre)
			{
				if (!world.Map.Contains(fieldCentre))
				{
					RejectPlan(mcv, plan, provider, BotMcvPlanRejection.OffMap);
					return false;
				}

				var mobile = mcv.TraitOrDefault<Mobile>();
				if (mobile == null)
				{
					RejectPlan(mcv, plan, provider, BotMcvPlanRejection.NotMobile);
					return false;
				}

				// The provider certified the earlier legs. Recheck the final leg from the last waypoint or the current cell.
				var source = plan.Via.IsDefaultOrEmpty ? mcv.Location : plan.Via[^1];
				if (source != cell && !pathfinder.PathMightExistForLocomotorBlockedByImmovable(mobile.Locomotor, source, cell))
				{
					RejectPlan(mcv, plan, provider, BotMcvPlanRejection.Unreachable);
					return false;
				}

				if (mcvExpansionMode == BotMcvExpansionMode.CheckResource)
					foreach (var srp in suggestRefineryProduction)
						srp.RequestLocation(fieldCentre, cell, mcv);
			}

			// The final Move is skipped only when it would be a no-op: the MCV stands on the cell and has no waypoints to drive first.
			QueueViaOrders(bot, mcv, plan.Via);
			if (cell != mcv.Location || !plan.Via.IsDefaultOrEmpty)
				bot.QueueOrder(new Order("Move", mcv, Target.FromCell(world, cell), true));

			activeMCVs[mcv] = cell;
			if (effects.RecordsPlan)
			{
				issuedPlans[mcv] = (provider, plan);
				SendReceipt(provider, mcv, plan, BotMcvPlanOutcome.Ordered, BotMcvPlanRejection.None, null);
			}

			return true;
		}

		// First, find a suitable expansion location according to current mode,
		// Then, find a deployable cell around it.
		(CPos? DeployLoc, CPos? ResourceLoc, CPos? CheckLoc, int Attraction) ChooseMcvDeployLocation(
			Actor mcv,
			ActorInfo transformIntoInfo,
			BuildingInfo transformIntoBuildingInfo,
			CVec offset,
			bool allowfallback,
			BotMcvPlan plan)
		{
			var mobile = mcv.TraitOrDefault<Mobile>();

			var (expandCenter, attraction, checkspot) = GetExpansionCenter(mcv, mobile, allowfallback);

			// A site provider (Cameo's expansion planner) chooses where the MCV goes; this module still decides when.
			// The providers were asked by the caller; a FieldSite plan names the field the search runs around.
			if (plan.Kind == BotMcvPlanKind.FieldSite)
			{
				expandCenter = plan.Cell;
				attraction = Math.Max(attraction, 1);
			}

			// Find the deployable cell
			CPos? FindDeployCell(CPos? sourceCell, CPos? targetCell, int minRange, int maxRange, int tryMaintainRange)
			{
				if (!sourceCell.HasValue || !targetCell.HasValue)
					return null;

				var target = targetCell.Value;
				var source = sourceCell.Value;

				var cells = world.Map.FindTilesInAnnulus(target, minRange, maxRange);

				/* First, sort the cells that keep tryMaintainRange to target (meanwhile direction is from center to target) the first to be considered
				 * by using following code. The idea is to use a linear combination of two distances-square for sorting weight.
				 *
				 * See comments in https://github.com/OpenRA/OpenRA/pull/22028#issuecomment-3242518793 for explaination.
				 */
				if (source != target)
				{
					var theta = tryMaintainRange;
					var deta = (target - source).Length - tryMaintainRange;
					cells = cells.OrderBy(c => deta * (c - target).LengthSquared + theta * (c - source).LengthSquared);
				}
				else
					cells = cells.Shuffle(random);

				if (SkipUnreachableDeployCells)
				{
					var result = McvDeployCellSearch.Find(cells, source, target, tryMaintainRange,
						cell => CanDeployAt(cell + offset, transformIntoInfo, transformIntoBuildingInfo, mcv),
						cell => mobile == null || pathfinder.PathMightExistForLocomotorBlockedByImmovable(mobile.Locomotor, source, cell),
						out var tally);
					if (!result.HasValue)
						Log.Write("debug", $"AI ({player.ClientIndex}): MCV deploy search failed actor={mcv.ActorID} tick={world.WorldTick} source={source} target={target} scanned={tally.Scanned} placeable={tally.Placeable} Placement={tally.PlacementRejected} Unreachable={tally.Unreachable} None=0");

					return result;
				}

				CPos? bestcell = null;
				foreach (var cell in cells)
				{
					if (CanDeployAt(cell + offset, transformIntoInfo, transformIntoBuildingInfo, mcv))
					{
						bestcell = cell;
						break;
					}
				}

				// If no deployble cell found, return null
				if (bestcell == null)
					return null;

				if (source != target && mobile != null && !pathfinder.PathMightExistForLocomotorBlockedByImmovable(mobile.Locomotor, source, bestcell.Value))
					bestcell = null;

				// If the best deploy cell is not ideal ( >= tryMaintainRange + 2), which means there might be some huge blockers
				// so we fall back to default behavior, which is the directly closest cell to target
				if (!bestcell.HasValue || (source != target && (bestcell.Value - target).LengthSquared >= (tryMaintainRange + 2) * (tryMaintainRange + 2)))
				{
					cells = cells.OrderBy(c => (c - target).LengthSquared);
					foreach (var cell in cells)
					{
						if (CanDeployAt(cell + offset, transformIntoInfo, transformIntoBuildingInfo, mcv))
						{
							if (mobile != null && !pathfinder.PathMightExistForLocomotorBlockedByImmovable(mobile.Locomotor, source, cell))
								return null;

							return (!bestcell.HasValue) || (cell - target).LengthSquared < (bestcell.Value - target).LengthSquared ? cell : bestcell;
						}
					}
				}

				return bestcell;
			}

			var bc = FindDeployCell(mcv.Location, expandCenter, mcvDeploymentMinDeployRadius, mcvDeploymentMaxDeployRadius, mcvDeploymentTryMaintainRange);

			// At last, if the attraction of the found expansion location is good enough (>0) and deploy cell found,
			// we consider it as a good expansion, otherwise, we consider it as a bad expansion.
			if (bc.HasValue && attraction > 0)
				FindGoodDeploySpot();
			else
				FindBadDeploySpot(bc.HasValue ? null : checkspot);

			if (mcvExpansionMode == BotMcvExpansionMode.CheckResource && expandCenter.HasValue && bc.HasValue)
				return (bc, expandCenter, checkspot, attraction);

			return (bc, null, checkspot, attraction);
		}

		// The distance divisor follows the region grid: read again when the resource map's generation moves (grid built, readiness changed).
		void RefreshDistanceFactor()
		{
			if (resourceMapModule.Generation == factorGeneration)
				return;

			factorGeneration = resourceMapModule.Generation;
			pathDistanceSquareFactor = resourceMapModule.RegionDistanceSquareFactor;
		}

		// Providers in trait order; the first answer that is not NoOpinion wins and later providers are not asked.
		BotMcvPlan AskSiteProviders(Actor mcv, out int provider)
		{
			provider = -1;
			if (siteProviders == null || siteProviders.Length == 0)
				return default;

			return McvPlanRouter.Resolve(siteProviders.Length, i => siteProviders[i].McvExpansionPlan(mcv), out provider);
		}

		void SendReceipt(int provider, Actor mcv, in BotMcvPlan plan, BotMcvPlanOutcome outcome, BotMcvPlanRejection rejection, Actor yard)
		{
			if (siteProviders != null && provider >= 0 && provider < siteProviders.Length)
				siteProviders[provider].McvPlanReceipt(mcv, plan, outcome, rejection, yard);
		}

		// A plan the manager does not act on: nothing is ordered or recorded. Rejected only when the contract names a reason;
		// Deferred and NoLegalSite are silent (no receipt, no log).
		void RejectPlan(Actor mcv, in BotMcvPlan plan, int provider, BotMcvPlanRejection rejection)
		{
			if (rejection == BotMcvPlanRejection.None)
				return;

			// The manager asks again for every idle MCV each scan: write the line only when the rejection changed (M4). The receipt is not gated.
			if (rejectionLog.ShouldLog(mcv, plan.Kind, plan.Cell, rejection))
			{
				rejectionLog.ForgetWhere(a => a.IsDead);
				Log.Write("debug", $"AI ({player.ClientIndex}): MCV plan rejected actor={mcv.ActorID} kind={plan.Kind} cell={plan.Cell} reason={rejection}");
			}

			SendReceipt(provider, mcv, plan, BotMcvPlanOutcome.Rejected, rejection, null);
		}

		void CloseOpenPlan(Actor mcv, BotMcvPlanOutcome outcome)
		{
			if (issuedPlans.Remove(mcv, out var open))
			{
				// An accepted plan re-arms the rejection line for this MCV.
				rejectionLog.Forget(mcv);
				SendReceipt(open.Provider, mcv, open.Plan, outcome, BotMcvPlanRejection.None, null);
			}
		}

		// Every bot tick, nothing when no plan is open: a provider may take back a plan it gave. The MCV is stopped, the plan is
		// closed with Revoked, its destination is dropped (a stale activeMCVs entry would block UnDeployConyard) and the next scan
		// comes early. A dead, out-of-world or captured MCV is left to SettleIssuedPlans.
		void RevokeOpenPlans(IBot bot)
		{
			if (issuedPlans.Count == 0)
				return;

			revokeSnapshot.Clear();
			revokeSnapshot.AddRange(issuedPlans.Keys);
			foreach (var mcv in revokeSnapshot)
			{
				if (mcv.IsDead || !mcv.IsInWorld || mcv.Owner != player)
					continue;

				var provider = issuedPlans[mcv].Provider;
				if (siteProviders == null || provider < 0 || provider >= siteProviders.Length)
					continue;

				if ((yardOrders.TryGetValue(mcv, out var bound) && (bound.DeployTick >= 0 || bound.Issuer == YardLossIssuer))
					|| !siteProviders[provider].McvPlanRevoked(mcv))
					continue;

				bot.QueueOrder(new Order("Stop", mcv, false));
				EndYardOrder(mcv, "revoked");
				CloseOpenPlan(mcv, BotMcvPlanOutcome.Revoked);
				activeMCVs.Remove(mcv);
				scanInterval = Math.Min(scanInterval, Info.RevokeRescanTicks);
			}

			revokeSnapshot.Clear();
		}

		// Same cadence as CleanActiveMcvs: no clock of its own, nothing when no plan is open.
		void SettleIssuedPlans()
		{
			if (issuedPlans.Count == 0)
				return;

			foreach (var mcv in issuedPlans.Keys.ToList())
			{
				var replacement = mcv.ReplacedByActor;
				var replacementAlive = replacement != null && !replacement.IsDead && replacement.IsInWorld;
				var settlement = McvPlanRouter.Settle(new McvPlanSubject(
					mcv.IsDead,
					mcv.IsInWorld,
					mcv.Owner == player,
					replacementAlive,
					replacementAlive && Info.McvTypes.Contains(replacement.Info.Name)));

				if (settlement == McvPlanSettlement.Open)
					continue;

				var open = issuedPlans[mcv];
				issuedPlans.Remove(mcv);
				switch (settlement)
				{
					case McvPlanSettlement.Rekeyed:
						issuedPlans[replacement] = open;
						break;
					case McvPlanSettlement.Deployed:
						// The new yard's region is refreshed next (at most every second refresh, ResourceRefreshCursor), so the map learns it quickly.
						resourceMapModule?.MarkDirty(replacement.Location);
						SendReceipt(open.Provider, mcv, open.Plan, BotMcvPlanOutcome.Deployed, BotMcvPlanRejection.None, replacement);
						break;
					default:
						SendReceipt(open.Provider, mcv, open.Plan, BotMcvPlanOutcome.Lost, BotMcvPlanRejection.None, null);
						break;
				}
			}
		}

		void IBotRespondToAttack.RespondToAttack(IBot bot, Actor self, AttackInfo e)
		{
			if (AnswerYardLossDamage(bot, self))
				return;

			if (attackrespondcooldown <= 0 && Info.McvTypes.Contains(self.Info.Name))
			{
				attackrespondcooldown = 20;
				if (ReferenceEquals(self, yardLossSubject))
					CloseYardLossDecision();

				if (!TryYardDamageOrder(bot, self))
					DeployMcv(bot, self, false);

				if (AIUtils.CountActorByCommonName(constructionYards) == 0)
				{
					foreach (var n in notifyPositionsUpdated)
						n.UpdatedBaseCenter(self.Location);
				}
			}
		}

		void INotifyActorDisposing.Disposing(Actor self)
		{
			mcvs.Dispose();
			constructionMcvs.Dispose();
			constructionYards.Dispose();
			mcvFactories.Dispose();
		}

		void IBotBaseExpansion.UpdateExpansionParams(IBot bot, bool fallback, bool undeployEvenNoBase, Actor mustUndeploy)
		{
			if (mustUndeploy != null)
			{
				if (conyardRelocationTimeouts.Count > 0)
					return;

				mustUndeployCoyard = mustUndeploy;
				exactConyardRelocationInterval = 20;
				exactConyardRelocationAttempts = 0;
				conyardRelocationTimeouts[mustUndeploy] = Info.ConyardRelocationTimeout;
				return;
			}

			if (!Info.RelocateConyardsForExpansion)
				return;

			moveConyardInterval = 20; // allow some order latency
			allowfallback = fallback;
			this.undeployEvenNoBase = undeployEvenNoBase;
		}

		bool IBotBaseExpansion.IsConyardRelocationPending(Actor conyard)
		{
			return conyard != null && conyardRelocationTimeouts.ContainsKey(conyard);
		}
	}
}
