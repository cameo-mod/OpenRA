using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using NUnit.Framework;
using OpenRA.Mods.Common.Traits;
using OpenRA.Traits;

namespace OpenRA.Test
{
	// E-RMAP-A: region-grid arithmetic and guards of ResourceMapBotModule (RM1/E4, RM4, RM5, RM6), the not-ready read,
	// and the zero-region guard of McvExpansionManagerBotModule.GetExpansionCenter. No World, no game: the module is
	// built uninitialised with only the region array set.
	[TestFixture]
	public sealed class ResourceMapBotModuleTest
	{
		const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

		static void Set(object target, string name, object value) => target.GetType().GetField(name, Fields).SetValue(target, value);
		static object Get(object target, string name) => target.GetType().GetField(name, Fields).GetValue(target);

		static ResourceMapBotModule NewModule()
		{
			var module = (ResourceMapBotModule)RuntimeHelpers.GetUninitializedObject(typeof(ResourceMapBotModule));
			Set(module, "Info", new ResourceMapBotModuleInfo());
			return module;
		}

		static ResourceMapBotModule GridModule(int columns, int rows, Action<int, ResourceIndice> fill = null)
		{
			var module = NewModule();
			var indices = new ResourceIndice[columns * rows];
			for (var i = 0; i < indices.Length; i++)
			{
				indices[i] = new ResourceIndice(new int2(i % columns, i / columns), new CPos(i % columns * 10, i / columns * 10));
				fill?.Invoke(i, indices[i]);
			}

			Set(module, "resourceMapIndices", indices);
			Set(module, "resourceMapIndicesColumnCount", columns);
			Set(module, "resourceMapIndicesRowCount", rows);
			return module;
		}

		static HashSet<int> Expected(int index, int columns, int rows)
		{
			// Brute force over every other cell: Chebyshev distance exactly 1 in (x, y) space.
			var x = index % columns;
			var y = index / columns;
			var set = new HashSet<int>();
			for (var other = 0; other < columns * rows; other++)
				if (other != index && Math.Max(Math.Abs(other % columns - x), Math.Abs(other / columns - y)) == 1)
					set.Add(other);

			return set;
		}

		static int[] Neighbours(int index, int columns, int rows)
		{
			var buffer = new int[8];
			var count = ResourceMapBotModule.GetNeighbourIndices(index, columns, rows, buffer);
			return buffer.Take(count).ToArray();
		}

		static string Source(string relativePath)
		{
			for (var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory); dir != null; dir = dir.Parent)
			{
				var candidate = Path.Combine(dir.FullName, relativePath);
				if (File.Exists(candidate))
					return File.ReadAllText(candidate);
			}

			Assert.Fail($"source file {relativePath} was not found above {TestContext.CurrentContext.TestDirectory}");
			return null;
		}

		const string ResourceMapSource = "OpenRA.Mods.Common/Traits/BotModules/ResourceMapBotModule.cs";
		const string ManagerSource = "OpenRA.Mods.Common/Traits/BotModules/McvExpansionManagerBotModule.cs";

		// ---- RM4: neighbours -------------------------------------------------------------------------------

		[TestCase(1, 1)]
		[TestCase(1, 6)]
		[TestCase(6, 1)]
		[TestCase(2, 2)]
		[TestCase(3, 3)]
		[TestCase(4, 7)]
		[TestCase(11, 11)]
		public void EveryRegionHasExactlyItsUniqueInGridChebyshevNeighbours(int columns, int rows)
		{
			for (var index = 0; index < columns * rows; index++)
			{
				var actual = Neighbours(index, columns, rows);
				Assert.That(actual, Is.Unique, $"{columns}x{rows} region {index}");
				Assert.That(actual, Does.Not.Contain(index), $"{columns}x{rows} region {index} lists itself");
				Assert.That(actual, Is.All.InRange(0, columns * rows - 1), $"{columns}x{rows} region {index}");
				Assert.That(actual, Is.EquivalentTo(Expected(index, columns, rows)), $"{columns}x{rows} region {index}");
			}
		}

		[Test]
		public void NeighbourCountsOfSmallGridsAreTheKnownOnes()
		{
			Assert.That(Neighbours(0, 1, 1), Is.Empty);
			Assert.That(Enumerable.Range(0, 4).Select(i => Neighbours(i, 2, 2).Length), Is.All.EqualTo(3));
			Assert.That(Neighbours(4, 3, 3).Length, Is.EqualTo(8));
			Assert.That(new[] { 0, 2, 6, 8 }.Select(i => Neighbours(i, 3, 3).Length), Is.All.EqualTo(3));
			Assert.That(new[] { 1, 3, 5, 7 }.Select(i => Neighbours(i, 3, 3).Length), Is.All.EqualTo(5));
		}

		[Test]
		public void AnEdgeRegionNeverReadsTheNeighbouringRowOnTheOtherSide()
		{
			// The flat-index version wrapped: x - 1 at column 0 landed on the end of the previous row (3 read 2 and 5),
			// x + 1 at the last column on the start of the next row (2 read 3).
			Assert.That(Neighbours(3, 3, 3), Is.EquivalentTo(new[] { 0, 1, 4, 6, 7 }));
			Assert.That(Neighbours(2, 3, 3), Is.EquivalentTo(new[] { 1, 4, 5 }));
			Assert.That(Neighbours(5, 3, 3), Is.EquivalentTo(new[] { 1, 2, 4, 7, 8 }));
		}

		[TestCase(-1, 3, 3)]
		[TestCase(9, 3, 3)]
		[TestCase(0, 0, 3)]
		[TestCase(0, 3, 0)]
		[TestCase(0, -1, 2)]
		[TestCase(0, 2, -1)]
		public void AnInvalidGridOrIndexHasNoNeighbours(int index, int columns, int rows)
		{
			Assert.That(Neighbours(index, columns, rows), Is.Empty);
		}

		[Test]
		public void TheThreatSumsOnlyTheRealNeighbours()
		{
			// Region i reads 100 + i enemy units and i enemy bases, no friendlies: every neighbour is identifiable in the sums.
			var module = GridModule(3, 3, (i, r) => { r.EnemyUnitCount = 100 + i; r.EnemyBaseCount = i; });

			Assert.That(module.TryGetNearbyIndicesThreat(0, out var corner), Is.True);
			Assert.That(corner, Is.EqualTo((3, 101 + 103 + 104, 1 + 3 + 4)));

			Assert.That(module.TryGetNearbyIndicesThreat(3, out var edge), Is.True);
			Assert.That(edge, Is.EqualTo((5, 5 * 100 + 0 + 1 + 4 + 6 + 7, 0 + 1 + 4 + 6 + 7)), "regions 2 and 5 are not neighbours of 3");

			Assert.That(module.TryGetNearbyIndicesThreat(4, out var centre), Is.True);
			Assert.That(centre, Is.EqualTo((8, 8 * 100 + (36 - 4), 36 - 4)), "centre: all eight others (0..8 summed, minus the centre 4)");

			// The original signature gives the same values on a ready map.
			Assert.That(module.GetNearbyIndicesThreat(3), Is.EqualTo(edge));
		}

		[Test]
		public void TheSignedNetIsStillClampedAtZeroPerNeighbourhood()
		{
			// The arithmetic of the original is unchanged here (RM8 is a design point of a later slice): net = enemy - friendly, clamped.
			var module = GridModule(3, 3, (i, r) => { r.EnemyUnitCount = 1; r.FriendlyUnitCount = 5; r.EnemyBaseCount = 2; r.FriendlyBaseCount = 0; });
			Assert.That(module.TryGetNearbyIndicesThreat(4, out var t), Is.True);
			Assert.That(t, Is.EqualTo((8, 0, 16)));
		}

		// ---- RM6 + the explicit not-ready read -----------------------------------------------------------------

		[Test]
		public void ANullGridIsNotReadyAndNothingReadsItAsSafe()
		{
			var module = NewModule();
			Assert.That(module.IsReady, Is.False);
			Assert.That(module.GetIndicesLength(), Is.Zero);
			Assert.That(module.TryGetNearbyIndicesThreat(0, out var threat), Is.False);
			Assert.That(threat, Is.EqualTo(default((int, int, int))));
			Assert.Throws<InvalidOperationException>(() => module.GetNearbyIndicesThreat(0));
			Assert.That(module.GetIndice(0), Is.Null);
			Assert.That(module.GetIndice(-1), Is.Null);
			Assert.That(module.FindClosestIndiceFromCPos(new CPos(3, 4)), Is.Null);
		}

		[Test]
		public void AnEmptyGridIsNotReadyEither()
		{
			var module = NewModule();
			Set(module, "resourceMapIndices", Array.Empty<ResourceIndice>());
			Assert.That(module.IsReady, Is.False);
			Assert.That(module.TryGetNearbyIndicesThreat(0, out _), Is.False);
			Assert.Throws<InvalidOperationException>(() => module.GetNearbyIndicesThreat(0));
			Assert.That(module.GetIndice(0), Is.Null);
			Assert.That(module.FindClosestIndiceFromCPos(CPos.Zero), Is.Null);
		}

		[Test]
		public void AnIndexOutsideAReadyGridIsNotReadableAndNegativeIndicesAreNull()
		{
			var module = GridModule(2, 2);
			Assert.That(module.IsReady, Is.True);
			Assert.That(module.TryGetNearbyIndicesThreat(-1, out _), Is.False);
			Assert.That(module.TryGetNearbyIndicesThreat(4, out _), Is.False);
			Assert.Throws<InvalidOperationException>(() => module.GetNearbyIndicesThreat(4));
			Assert.That(module.GetIndice(-1), Is.Null);
			Assert.That(module.GetIndice(4), Is.Null);
			Assert.That(module.GetIndice(3), Is.Not.Null);
		}

		[Test]
		public void AGridThatDisagreesWithItsArrayIsNotReadable()
		{
			var module = GridModule(2, 2);
			Set(module, "resourceMapIndicesRowCount", 3);
			Assert.That(module.TryGetNearbyIndicesThreat(0, out _), Is.False);
		}

		[Test]
		public void TheClosestRegionIsStillFoundOnAReadyGrid()
		{
			var module = GridModule(3, 3);
			Assert.That(module.FindClosestIndiceFromCPos(new CPos(11, 21)).IndiceIndex, Is.EqualTo(new int2(1, 2)));
			Assert.That(module.FindClosestIndiceFromCPos(new CPos(-5, -5)).IndiceIndex, Is.EqualTo(new int2(0, 0)));
		}

		// ---- RM1 / E4: the census is assigned, never accumulated -----------------------------------------------

		static ResourceIndiceCensus Roster(int enemyUnits, int enemyBases, int allyUnits, int allyBases, bool ownRefinery, bool ownHarvester)
		{
			var census = new ResourceIndiceCensus();
			for (var i = 0; i < enemyUnits; i++)
				census.Count(PlayerRelationship.Enemy, false, false, false);
			for (var i = 0; i < enemyBases; i++)
				census.Count(PlayerRelationship.Enemy, true, false, false);
			for (var i = 0; i < allyUnits; i++)
				census.Count(PlayerRelationship.Ally, false, false, false);
			for (var i = 0; i < allyBases; i++)
				census.Count(PlayerRelationship.Ally, true, false, false);
			if (ownRefinery)
				census.Count(PlayerRelationship.Ally, true, true, false);
			if (ownHarvester)
				census.Count(PlayerRelationship.Ally, false, false, true);

			// Neither neutral nor unrelated actors are counted anywhere.
			census.Count(PlayerRelationship.Neutral, true, true, true);
			census.Count(PlayerRelationship.None, false, true, true);
			return census;
		}

		static void Refresh(ResourceIndice indice, in ResourceIndiceCensus census) =>
			ResourceMapBotModule.Publish(indice, 7, new CPos(2, 3), new[] { new CPos(1, 1) }, census);

		[Test]
		public void TheSameRosterRefreshedOneHundredTimesStaysConstant()
		{
			var indice = new ResourceIndice(new int2(0, 0), CPos.Zero);
			for (var refresh = 0; refresh < 100; refresh++)
			{
				Refresh(indice, Roster(3, 1, 4, 2, true, true));
				Assert.That(indice.EnemyUnitCount, Is.EqualTo(3), $"refresh {refresh}");
				Assert.That(indice.EnemyBaseCount, Is.EqualTo(1), $"refresh {refresh}");
				Assert.That(indice.FriendlyUnitCount, Is.EqualTo(5), $"refresh {refresh}: 4 allied units + the own harvester");
				Assert.That(indice.FriendlyBaseCount, Is.EqualTo(3), $"refresh {refresh}: 2 allied bases + the own refinery");
				Assert.That(indice.PlayerRefineryCount, Is.EqualTo(1), $"refresh {refresh}");
				Assert.That(indice.PlayerHarvetserCount, Is.EqualTo(1), $"refresh {refresh}");
			}
		}

		[Test]
		public void ARosterThatLeavesTheRegionDecreasesEveryCount()
		{
			var indice = new ResourceIndice(new int2(0, 0), CPos.Zero);
			Refresh(indice, Roster(6, 2, 5, 3, true, true));
			Refresh(indice, Roster(2, 1, 2, 1, false, false));
			Assert.That((indice.EnemyUnitCount, indice.EnemyBaseCount, indice.FriendlyUnitCount, indice.FriendlyBaseCount), Is.EqualTo((2, 1, 2, 1)));
			Assert.That((indice.PlayerRefineryCount, indice.PlayerHarvetserCount), Is.EqualTo((0, 0)));

			Refresh(indice, Roster(0, 0, 0, 0, false, false));
			Assert.That((indice.EnemyUnitCount, indice.EnemyBaseCount, indice.FriendlyUnitCount, indice.FriendlyBaseCount), Is.EqualTo((0, 0, 0, 0)));
		}

		[Test]
		public void APublishWritesTheWholeRefreshTogether()
		{
			var indice = new ResourceIndice(new int2(0, 0), CPos.Zero);
			var creators = new[] { new CPos(8, 9) };
			ResourceMapBotModule.Publish(indice, 12, new CPos(4, 5), creators, Roster(1, 0, 0, 0, false, false));
			Assert.That(indice.ResourceCellsCount, Is.EqualTo(12));
			Assert.That(indice.ResourceCellsCenter, Is.EqualTo(new CPos(4, 5)));
			Assert.That(indice.ResourceCreatorLocs, Is.SameAs(creators));
			Assert.That(indice.EnemyUnitCount, Is.EqualTo(1));
		}

		[Test]
		public void NoRefreshAccumulatesOnTheIndiceItself()
		{
			// E4 pin: the six counts are assigned from a fresh census; no "indice.X++" or "indice.X +=" anywhere in the module.
			var source = Source(ResourceMapSource);
			Assert.That(Regex.IsMatch(source, @"\bindice\.\w+\s*(\+\+|\+=)"), Is.False);
			Assert.That(source, Does.Contain("Publish(indice, resTilesCount, bestCell, resourceCreatorLocs, census);"));
		}

		// ---- RM5: the cursor ------------------------------------------------------------------------------------

		static void Tick(ResourceMapBotModule module, int ticks)
		{
			for (var i = 0; i < ticks; i++)
				((IBotTick)module).BotTick(null);
		}

		[Test]
		public void WithNoResourceLayerTheTicksPastTheFirstIntervalDoNothing()
		{
			var module = NewModule();
			Set(module, "firstTick", false);
			Set(module, "updateResourceMapInterval", 1);
			Assert.DoesNotThrow(() => Tick(module, 500));
			Assert.That(Get(module, "updateResourceMapIndex"), Is.EqualTo(0));
			Assert.That(module.GetIndicesLength(), Is.Zero);
		}

		[Test]
		public void WithAnEmptyGridTheTicksPastTheFirstIntervalDoNothing()
		{
			var module = NewModule();
			Set(module, "firstTick", false);
			Set(module, "updateResourceMapInterval", 1);
			Set(module, "resourceMapIndices", Array.Empty<ResourceIndice>());
			Assert.DoesNotThrow(() => Tick(module, 500));
			Assert.That(Get(module, "updateResourceMapIndex"), Is.EqualTo(0));
		}

		[Test]
		public void OnAReadyGridTheCursorStillVisitsEveryRegionInTurn()
		{
			var module = GridModule(3, 1);
			Set(module, "firstTick", false);
			Set(module, "updateResourceMapInterval", 1);
			var interval = new ResourceMapBotModuleInfo().UpdateResourceMapInverval;

			Tick(module, 1);
			Assert.That(Get(module, "updateResourceMapIndex"), Is.EqualTo(1));
			Tick(module, interval);
			Assert.That(Get(module, "updateResourceMapIndex"), Is.EqualTo(2));
			Tick(module, interval);
			Assert.That(Get(module, "updateResourceMapIndex"), Is.EqualTo(0));
		}

		[Test]
		public void TheModuleIsNotAConditionalTraitSoItsRowConditionIsNotEnforcedOnTheInstance()
		{
			// RM9 evidence, a pin of today's fact: ai.yaml's RequiresCondition on the ResourceMapBotModule row has no effect on
			// the runtime instance, because the class is an IBotTick and not an IDisabledTrait. Making it conditional would change
			// which bots tick it and needs its own review: this test fails then, on purpose.
			Assert.That(typeof(IDisabledTrait).IsAssignableFrom(typeof(ResourceMapBotModule)), Is.False);
			Assert.That(typeof(IBotTick).IsAssignableFrom(typeof(ResourceMapBotModule)), Is.True);
		}

		// ---- the MCV manager: zero regions ---------------------------------------------------------------------

		static McvExpansionManagerBotModule ManagerOver(ResourceMapBotModule map, BotMcvExpansionMode mode)
		{
			var manager = (McvExpansionManagerBotModule)RuntimeHelpers.GetUninitializedObject(typeof(McvExpansionManagerBotModule));
			Set(manager, "resourceMapModule", map);
			Set(manager, "mcvExpansionMode", mode);
			return manager;
		}

		[Test]
		public void CheckResourceModeAnswersNoSiteWhenThereAreNoRegions()
		{
			// A null grid (no resource layer) and an empty grid both used to divide by the region count. Now: "no site",
			// the same answer as a ranking that rejected every region, and nothing is scanned or divided first.
			var emptyGrid = NewModule();
			Set(emptyGrid, "resourceMapIndices", Array.Empty<ResourceIndice>());
			foreach (var map in new[] { NewModule(), emptyGrid })
			{
				var manager = ManagerOver(map, BotMcvExpansionMode.CheckResource);
				(CPos? Location, int Attraction, CPos? CheckSpot) answer = default;
				Assert.DoesNotThrow(() => answer = manager.GetExpansionCenter(null, null, true));
				Assert.That(answer.Location, Is.Null);
				Assert.That(answer.Attraction, Is.EqualTo(int.MinValue));
				Assert.That(answer.CheckSpot, Is.Null);
			}
		}

		[Test]
		public void TheZeroRegionGuardComesBeforeAnyScanAndTheDivisionUsesTheGuardedCount()
		{
			var source = Source(ManagerSource);
			var method = source.IndexOf("GetExpansionCenter(Actor mcv, Mobile mobile, bool allowfallback)", StringComparison.Ordinal);
			var guard = source.IndexOf("if (cr_regionCount == 0)", method, StringComparison.Ordinal);
			var scan = source.IndexOf("world.ActorsHavingTrait<Refinery>()", method, StringComparison.Ordinal);
			Assert.That(method, Is.GreaterThan(0));
			Assert.That(guard, Is.GreaterThan(method));
			Assert.That(guard, Is.LessThan(scan));
			Assert.That(source, Does.Contain("thresholdRes = (thresholdRes / cr_regionCount) >> 1;"));
			Assert.That(source, Does.Not.Contain("thresholdRes / resourceMapModule.GetIndicesLength()"));
		}

		[Test]
		public void TheInitialYardDeploysInPlaceWithoutTouchingTheResourceMap()
		{
			// The first tick deploys every idle MCV in place (move = false) BEFORE any location search. That path must not read the
			// resource map, so a map with no regions cannot leave a yard-less bot waiting for a site.
			var source = Source(ManagerSource);
			Assert.That(Regex.IsMatch(source, @"if \(firstTick\)\s*\{[^{}]*DeployMcvs\(bot, false\);[^{}]*firstTick = false;"), Is.True);

			var deployMcv = source.IndexOf("void DeployMcv(IBot bot, Actor mcv, bool move)", StringComparison.Ordinal);
			Assert.That(deployMcv, Is.GreaterThan(0));
			var inPlace = Regex.Match(source.Substring(deployMcv, 4000), @"\belse\s*\{(?<body>[^{}]*)\}");
			Assert.That(inPlace.Success, Is.True);
			Assert.That(inPlace.Groups["body"].Value, Does.Contain("CanDeployAt(mcv.Location + transformsInfo.Offset"));
			Assert.That(inPlace.Groups["body"].Value, Does.Not.Contain("resourceMapModule"));
			Assert.That(inPlace.Groups["body"].Value, Does.Not.Contain("ChooseMcvDeployLocation"));
			Assert.That(inPlace.Groups["body"].Value, Does.Not.Contain("GetExpansionCenter"));
		}
	}
}
