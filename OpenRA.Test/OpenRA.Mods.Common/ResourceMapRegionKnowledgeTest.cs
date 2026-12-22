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
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using NUnit.Framework;
using OpenRA.Mods.Common.Traits;

namespace OpenRA.Test
{
	// E-RMAP-B: an empty region has no anchor (B1), region knowledge, age and generation (B2), the dirty-queue cursor that cannot
	// starve the round-robin (B-1), the early refresh after a deployment (B-2), load-time validation (B4), and the rejection line
	// gate (M4). Pure fixtures on the new classes plus source pins on the two modules. No World, no game: the module is built
	// uninitialised with only the region array set, as in ResourceMapBotModuleTest.
	[TestFixture]
	public sealed class ResourceMapRegionKnowledgeTest
	{
		const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
		const string ResourceMapSource = "OpenRA.Mods.Common/Traits/BotModules/ResourceMapBotModule.cs";
		const string ManagerSource = "OpenRA.Mods.Common/Traits/BotModules/McvExpansionManagerBotModule.cs";

		static void Set(object target, string name, object value) => target.GetType().GetField(name, Fields).SetValue(target, value);
		static object Get(object target, string name) => target.GetType().GetField(name, Fields).GetValue(target);

		static ResourceMapBotModule NewModule()
		{
			var module = (ResourceMapBotModule)RuntimeHelpers.GetUninitializedObject(typeof(ResourceMapBotModule));
			Set(module, "Info", new ResourceMapBotModuleInfo());
			return module;
		}

		// Regions sit on a line of centres (0,0), (10,0), (20,0), ... for a one-row grid.
		static ResourceMapBotModule GridModule(int columns, int rows)
		{
			var module = NewModule();
			var indices = new ResourceIndice[columns * rows];
			for (var i = 0; i < indices.Length; i++)
				indices[i] = new ResourceIndice(new int2(i % columns, i / columns), new CPos(i % columns * 10, i / columns * 10));

			Set(module, "resourceMapIndices", indices);
			Set(module, "resourceMapIndicesColumnCount", columns);
			Set(module, "resourceMapIndicesRowCount", rows);
			return module;
		}

		static void Tick(ResourceMapBotModule module, int ticks)
		{
			for (var i = 0; i < ticks; i++)
				((IBotTick)module).BotTick(null);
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

		// The text of the first brace block that follows the marker (the marker's own method or statement block).
		static string Block(string source, string marker)
		{
			var start = source.IndexOf(marker, StringComparison.Ordinal);
			Assert.That(start, Is.GreaterThanOrEqualTo(0), $"marker not found: {marker}");
			Assert.That(source.IndexOf(marker, start + 1, StringComparison.Ordinal), Is.EqualTo(-1), $"marker is not unique: {marker}");
			var open = source.IndexOf('{', start);
			var depth = 0;
			for (var i = open; i < source.Length; i++)
			{
				if (source[i] == '{')
					depth++;
				else if (source[i] == '}' && --depth == 0)
					return source.Substring(open, i - open + 1);
			}

			Assert.Fail($"unbalanced braces after marker: {marker}");
			return null;
		}

		static int IndexIn(string text, string value)
		{
			var index = text.IndexOf(value, StringComparison.Ordinal);
			Assert.That(index, Is.GreaterThanOrEqualTo(0), $"not found: {value}");
			return index;
		}

		// ---- B1: an empty region has no anchor ---------------------------------------------------------------------------

		static ResourceIndice Region(int resourceCells, CPos resourceCentre, params CPos[] creators)
		{
			return new ResourceIndice(new int2(0, 0), new CPos(50, 50))
			{
				ResourceCellsCount = resourceCells,
				ResourceCellsCenter = resourceCentre,
				ResourceCreatorLocs = creators,
			};
		}

		[Test]
		public void TheAnchorIsTheResourceCentreThenTheFirstCreatorThenNone()
		{
			var withBoth = Region(5, new CPos(7, 8), new CPos(1, 1), new CPos(2, 2));
			Assert.That(withBoth.HasResourceCells, Is.True);
			Assert.That(withBoth.TryGetAnchor(out var anchor), Is.True);
			Assert.That(anchor, Is.EqualTo(new CPos(7, 8)));

			var resourcesOnly = Region(5, new CPos(7, 8));
			Assert.That(resourcesOnly.TryGetAnchor(out anchor), Is.True);
			Assert.That(anchor, Is.EqualTo(new CPos(7, 8)));

			var creatorsOnly = Region(0, CPos.Zero, new CPos(3, 4), new CPos(5, 6));
			Assert.That(creatorsOnly.HasResourceCells, Is.False);
			Assert.That(creatorsOnly.TryGetAnchor(out anchor), Is.True);
			Assert.That(anchor, Is.EqualTo(new CPos(3, 4)), "the first creator location, in the order the refresh produced");

			var empty = Region(0, CPos.Zero);
			Assert.That(empty.HasResourceCells, Is.False);
			Assert.That(empty.TryGetAnchor(out anchor), Is.False);
		}

		[Test]
		public void ARegionWithNoCreatorArrayAtAllHasNoAnchorAndDoesNotThrow()
		{
			var region = Region(0, CPos.Zero);
			region.ResourceCreatorLocs = null;
			Assert.DoesNotThrow(() => region.TryGetAnchor(out _));
			Assert.That(region.TryGetAnchor(out _), Is.False);
		}

		[Test]
		public void NoRegionOfAMixedMapYieldsTheOriginAsADestination()
		{
			// A ranking over [empty, creator-only, resourceful] can only rank regions that have an anchor, and none of those is (0,0).
			var regions = new[] { Region(0, CPos.Zero), Region(0, CPos.Zero, new CPos(30, 31)), Region(9, new CPos(12, 13)) };
			var anchors = new List<CPos>();
			foreach (var region in regions)
				if (region.TryGetAnchor(out var anchor))
					anchors.Add(anchor);

			Assert.That(anchors, Is.EqualTo(new[] { new CPos(30, 31), new CPos(12, 13) }));
			Assert.That(anchors, Does.Not.Contain(CPos.Zero));
		}

		[Test]
		public void TheManagerGuardsOnTheAnchorBeforeAnyPathAndNoOriginReachesAScore()
		{
			var expansion = Block(Source(ManagerSource), "GetExpansionCenter(Actor mcv, Mobile mobile, bool allowfallback)");
			var resource = expansion.Substring(IndexIn(expansion, "case BotMcvExpansionMode.CheckResource:"));

			Assert.That(IndexIn(resource, "indice.TryGetAnchor(out var anchor)"), Is.LessThan(IndexIn(resource, "FindPathToTargetCells(")));
			Assert.That(resource, Does.Contain("FindPathToTargetCells(mcv, mcv.Location, [anchor], BlockedByActor.None)"));
			Assert.That(resource, Does.Contain("attraction -= (anchor - mcv.Location).LengthSquared / pathDistanceSquareFactor;"));
			Assert.That(resource, Does.Not.Contain("ResourceCellsCenter"));
			Assert.That(resource, Does.Not.Contain("CPos.Zero"));

			// The random stream is unchanged: still exactly one draw in the candidate loop, still behind the creator-count test.
			Assert.That(Regex.Matches(resource, @"random\.Next\(2\)").Count, Is.EqualTo(1));
			Assert.That(resource, Does.Contain("resourceCreatorLocs.Length == 0 || random.Next(2) > 0 ? anchor : resourceCreatorLocs.Random(random)"));
		}

		// ---- B-1: the refresh cursor and its dirty queue -----------------------------------------------------------------

		static List<int> Take(ResourceRefreshCursor cursor, int count)
		{
			var list = new List<int>();
			for (var i = 0; i < count; i++)
				list.Add(cursor.Next());

			return list;
		}

		[Test]
		public void WithNoMarksTheOrderIsTheOldRoundRobin()
		{
			Assert.That(Take(new ResourceRefreshCursor(4), 10), Is.EqualTo(new[] { 0, 1, 2, 3, 0, 1, 2, 3, 0, 1 }));
		}

		[Test]
		public void AMarkIsServedBeforeTheNextRoundRobinRegionButNeverTwiceInARow()
		{
			var cursor = new ResourceRefreshCursor(10);
			Assert.That(cursor.MarkDirty(5), Is.True);
			Assert.That(cursor.MarkDirty(6), Is.True);
			Assert.That(cursor.MarkDirty(7), Is.True);

			// queue, round-robin, queue, round-robin, queue, round-robin, then the queue is empty.
			Assert.That(Take(cursor, 7), Is.EqualTo(new[] { 5, 0, 6, 1, 7, 2, 3 }));
			Assert.That(cursor.DirtyCount, Is.Zero);
		}

		[TestCase(1)]
		[TestCase(2)]
		[TestCase(5)]
		[TestCase(36)]
		public void AConstantStreamOfMarksNeverStarvesTheRoundRobin(int length)
		{
			// Before EVERY refresh a (different) region is marked: the worst case for a queue that is drained first.
			// The round-robin must still reach every region within 2 x length refreshes.
			var cursor = new ResourceRefreshCursor(length);
			var visited = new HashSet<int>();
			for (var call = 0; call < 2 * length; call++)
			{
				cursor.MarkDirty((call * 7 + 3) % length);
				visited.Add(cursor.Next());
			}

			Assert.That(visited.Count, Is.EqualTo(length));
		}

		[Test]
		public void FiftyMarksInOneBurstStillLetTheRoundRobinAdvanceEverySecondRefresh()
		{
			var cursor = new ResourceRefreshCursor(10);
			for (var i = 0; i < 50; i++)
				cursor.MarkDirty(i % 10);

			var served = Take(cursor, 20);
			var roundRobin = new List<int>();
			for (var i = 1; i < served.Count; i += 2)
				roundRobin.Add(served[i]);

			Assert.That(roundRobin, Is.EqualTo(new[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9 }), "every second refresh is the round-robin");
			Assert.That(served.Where((_, i) => i % 2 == 0).OrderBy(x => x), Is.EqualTo(Enumerable.Range(0, 10)), "and the other half drained each marked region once");
		}

		[Test]
		public void DuplicateMarksCollapseAndOutOfRangeMarksAreIgnored()
		{
			var cursor = new ResourceRefreshCursor(5);
			Assert.That(cursor.MarkDirty(2), Is.True);
			Assert.That(cursor.MarkDirty(2), Is.False);
			Assert.That(cursor.MarkDirty(-1), Is.False);
			Assert.That(cursor.MarkDirty(5), Is.False);
			Assert.That(cursor.DirtyCount, Is.EqualTo(1));

			Assert.That(cursor.Next(), Is.EqualTo(2));
			Assert.That(cursor.MarkDirty(2), Is.True, "a served region can be marked again");
		}

		[Test]
		public void TheQueueNeverHoldsMoreThanTheRegionCount()
		{
			var cursor = new ResourceRefreshCursor(4);
			for (var i = 0; i < 100; i++)
				cursor.MarkDirty(i % 4);

			Assert.That(cursor.DirtyCount, Is.EqualTo(4));
		}

		[Test]
		public void WithNoRegionsNextAnswersMinusOneAndTheCursorNeverMoves()
		{
			var cursor = new ResourceRefreshCursor(0);
			Assert.That(cursor.MarkDirty(0), Is.False);
			Assert.That(Take(cursor, 3), Is.EqualTo(new[] { -1, -1, -1 }));
			Assert.That(cursor.Cursor, Is.Zero);
			Assert.That(new ResourceRefreshCursor(-4).Length, Is.Zero);
		}

		[Test]
		public void TheCursorStartsWhereTheCallerSaysAndWraps()
		{
			Assert.That(new ResourceRefreshCursor(3, 5).Cursor, Is.EqualTo(2));
			Assert.That(new ResourceRefreshCursor(3, -1).Cursor, Is.EqualTo(2));
			Assert.That(Take(new ResourceRefreshCursor(3, 2), 4), Is.EqualTo(new[] { 2, 0, 1, 2 }));
		}

		// ---- B2: knowledge, age, generation, the distance factor -------------------------------------------------------

		[TestCase(-1, 1000, 100, 2, RegionKnowledge.NotReady)]
		[TestCase(0, 200, 100, 2, RegionKnowledge.Ready)]
		[TestCase(0, 201, 100, 2, RegionKnowledge.Partial)]
		[TestCase(500, 500, 100, 2, RegionKnowledge.Ready)]
		[TestCase(0, int.MaxValue, int.MaxValue, 2, RegionKnowledge.Ready)]
		public void ARegionIsReadyUntilItIsOlderThanTheStaleWindow(int last, int now, int cycleTicks, int staleCycles, RegionKnowledge expected)
		{
			Assert.That(ResourceMapBotModule.Classify(last, now, cycleTicks, staleCycles), Is.EqualTo(expected));
		}

		[Test]
		public void TheClassesAreOrderedWeakestFirst()
		{
			Assert.That(RegionKnowledge.NotReady, Is.LessThan(RegionKnowledge.Partial));
			Assert.That(RegionKnowledge.Partial, Is.LessThan(RegionKnowledge.Ready));
			Assert.That(default(RegionKnowledge), Is.EqualTo(RegionKnowledge.NotReady), "an unset value reads as not ready, never as ready");
		}

		[Test]
		public void TheModuleKnowledgeIsTheWeakestRegionAndTheGenerationMovesOnlyWhenItChanges()
		{
			var module = GridModule(3, 1);
			Assert.That(module.Knowledge, Is.EqualTo(RegionKnowledge.NotReady));
			Assert.That(module.Generation, Is.Zero);

			// Nothing refreshed yet: still NotReady, so nothing changed and the generation holds.
			module.RefreshKnowledge(1000);
			Assert.That(module.Knowledge, Is.EqualTo(RegionKnowledge.NotReady));
			Assert.That(module.Generation, Is.Zero);

			// cycle = 3 regions x 67 ticks = 201; the stale window is 2 cycles = 402 ticks.
			foreach (var i in Enumerable.Range(0, 3))
				module.GetIndice(i).LastRefreshTick = 900;

			module.RefreshKnowledge(1000);
			Assert.That(module.Knowledge, Is.EqualTo(RegionKnowledge.Ready));
			Assert.That(module.Generation, Is.EqualTo(1));

			module.RefreshKnowledge(1001);
			Assert.That(module.Generation, Is.EqualTo(1), "an unchanged class does not move the generation");

			// One region left behind: the weakest wins, and each region keeps its own class.
			module.GetIndice(1).LastRefreshTick = 100;
			module.RefreshKnowledge(1000);
			Assert.That(module.Knowledge, Is.EqualTo(RegionKnowledge.Partial));
			Assert.That(module.Generation, Is.EqualTo(2));
			Assert.That(module.GetIndice(0).Knowledge, Is.EqualTo(RegionKnowledge.Ready));
			Assert.That(module.GetIndice(1).Knowledge, Is.EqualTo(RegionKnowledge.Partial));

			// A region that was never refreshed is weaker than a stale one.
			module.GetIndice(2).LastRefreshTick = -1;
			module.RefreshKnowledge(1000);
			Assert.That(module.Knowledge, Is.EqualTo(RegionKnowledge.NotReady));
			Assert.That(module.Generation, Is.EqualTo(3));

			// Everything fresh again.
			foreach (var i in Enumerable.Range(0, 3))
				module.GetIndice(i).LastRefreshTick = 1000;

			module.RefreshKnowledge(1000);
			Assert.That(module.Knowledge, Is.EqualTo(RegionKnowledge.Ready));
			Assert.That(module.Generation, Is.EqualTo(4));
		}

		[Test]
		public void WithNoGridTheKnowledgeStaysNotReadyAndRefreshingItDoesNothing()
		{
			var empty = NewModule();
			Assert.DoesNotThrow(() => empty.RefreshKnowledge(500));
			Assert.That(empty.Knowledge, Is.EqualTo(RegionKnowledge.NotReady));
			Assert.That(empty.Generation, Is.Zero);

			Set(empty, "resourceMapIndices", Array.Empty<ResourceIndice>());
			Assert.DoesNotThrow(() => empty.RefreshKnowledge(500));
			Assert.That(empty.Knowledge, Is.EqualTo(RegionKnowledge.NotReady));
		}

		[Test]
		public void AgeIsTicksSinceTheLastRefreshAndMaxWhenThereWasNone()
		{
			var module = GridModule(2, 1);
			module.GetIndice(0).LastRefreshTick = 100;

			Assert.That(module.AgeTicks(0, 250), Is.EqualTo(150));
			Assert.That(module.AgeTicks(0, 50), Is.Zero, "a clock behind the stamp is not a negative age");
			Assert.That(module.AgeTicks(1, 250), Is.EqualTo(int.MaxValue));
			Assert.That(module.AgeTicks(-1, 250), Is.EqualTo(int.MaxValue));
			Assert.That(module.AgeTicks(2, 250), Is.EqualTo(int.MaxValue));
			Assert.That(NewModule().AgeTicks(0, 250), Is.EqualTo(int.MaxValue));
		}

		[Test]
		public void TheDistanceFactorIsRowsSquaredPlusColumnsSquaredAndNeverZero()
		{
			Assert.That(NewModule().RegionDistanceSquareFactor, Is.EqualTo(1));
			Assert.That(GridModule(1, 1).RegionDistanceSquareFactor, Is.EqualTo(2));
			Assert.That(GridModule(3, 2).RegionDistanceSquareFactor, Is.EqualTo(13));
		}

		// ---- B-2 / B3: MarkDirty(cell) ------------------------------------------------------------------------------

		[Test]
		public void AMarkedCellQueuesItsNearestRegionOnceAndTheNextRefreshServesTheQueueFirst()
		{
			var module = GridModule(3, 1);
			Set(module, "firstTick", false);
			Set(module, "updateResourceMapInterval", 1);
			var interval = new ResourceMapBotModuleInfo().UpdateResourceMapInverval;

			module.MarkDirty(new CPos(19, 0));
			module.MarkDirty(new CPos(21, 3));
			var cursor = (ResourceRefreshCursor)Get(module, "refreshCursor");
			Assert.That(cursor.DirtyCount, Is.EqualTo(1), "both cells are nearest to region 2: one entry");

			module.MarkDirty(new CPos(1, 0));
			Assert.That(cursor.DirtyCount, Is.EqualTo(2), "a cell nearest to region 0 is a second entry");

			// The first refresh serves the queue: the round-robin has not moved. The next one is the round-robin's.
			Tick(module, 1);
			Assert.That(cursor.DirtyCount, Is.EqualTo(1));
			Assert.That(Get(module, "updateResourceMapIndex"), Is.EqualTo(0));
			Tick(module, interval);
			Assert.That(Get(module, "updateResourceMapIndex"), Is.EqualTo(1));
		}

		[Test]
		public void MarkingWhileTheMapIsNotReadyIsIgnored()
		{
			var noGrid = NewModule();
			Assert.DoesNotThrow(() => noGrid.MarkDirty(new CPos(3, 3)));
			Assert.That(Get(noGrid, "refreshCursor"), Is.Null);

			var emptyGrid = NewModule();
			Set(emptyGrid, "resourceMapIndices", Array.Empty<ResourceIndice>());
			Assert.DoesNotThrow(() => emptyGrid.MarkDirty(new CPos(3, 3)));
			Assert.That(Get(emptyGrid, "refreshCursor"), Is.Null);
		}

		[Test]
		public void TheNearestRegionLookupIsUnchangedAndStillNullWhenNotReady()
		{
			var module = GridModule(3, 1);
			Assert.That(module.FindClosestIndiceFromCPos(new CPos(19, 0)), Is.SameAs(module.GetIndice(2)));
			Assert.That(module.FindClosestIndiceFromCPos(new CPos(-100, 0)), Is.SameAs(module.GetIndice(0)));
			Assert.That(NewModule().FindClosestIndiceFromCPos(new CPos(1, 1)), Is.Null);
		}

		[Test]
		public void TheLookupAndTheMarkShareOneNearestRegionRule()
		{
			var source = Source(ResourceMapSource);
			Assert.That(Regex.Matches(source, @"\bClosestIndex\(").Count, Is.EqualTo(3), "the definition, the lookup and MarkDirty");
			Assert.That(Block(source, "public ResourceIndice FindClosestIndiceFromCPos(CPos cpos)"), Does.Contain("ClosestIndex(cpos)"));
			Assert.That(Block(source, "public void MarkDirty(CPos cell)"), Does.Contain("ClosestIndex(cell)"));
		}

		[Test]
		public void TheManagerMarksTheNewYardsRegionWhenAPlanSettlesAsDeployedAndNowhereElse()
		{
			var settle = Block(Source(ManagerSource), "void SettleIssuedPlans()");
			Assert.That(Regex.Matches(settle, "MarkDirty").Count, Is.EqualTo(1));

			var deployed = settle.Substring(IndexIn(settle, "case McvPlanSettlement.Deployed:"));
			deployed = deployed.Substring(0, IndexIn(deployed, "break;"));
			Assert.That(deployed, Does.Contain("resourceMapModule?.MarkDirty(replacement.Location);"));
			Assert.That(IndexIn(settle, "issuedPlans.Remove(mcv);"), Is.LessThan(IndexIn(settle, "MarkDirty")));
		}

		// ---- B2: the manager re-reads the distance factor when the generation moves ---------------------------------

		[Test]
		public void TheManagerReadsTheDistanceFactorByGenerationBeforeAnyRankingAndNeverCachesItAtTheFirstTick()
		{
			var source = Source(ManagerSource);
			var tick = Block(source, "void IBotTick.BotTick(IBot bot)");
			Assert.That(tick, Does.Not.Contain("pathDistanceSquareFactor"));
			Assert.That(tick, Does.Not.Contain("GetIndiceRowCount"));

			var expansion = Block(source, "GetExpansionCenter(Actor mcv, Mobile mobile, bool allowfallback)");
			Assert.That(IndexIn(expansion, "RefreshDistanceFactor();"), Is.LessThan(IndexIn(expansion, "switch (mcvExpansionMode)")));

			var refresh = Block(source, "void RefreshDistanceFactor()");
			Assert.That(refresh, Does.Contain("resourceMapModule.Generation == factorGeneration"));
			Assert.That(refresh, Does.Contain("pathDistanceSquareFactor = resourceMapModule.RegionDistanceSquareFactor;"));
			Assert.That(source, Does.Contain("int pathDistanceSquareFactor = 1;"));
			Assert.That(source, Does.Not.Contain("pathDistanceSquareFactor = resourceMapModule.GetIndiceRowCount()"));
		}

		// ---- B4: load-time validation ---------------------------------------------------------------------------------

		[Test]
		public void TheDefaultsLoad()
		{
			Assert.DoesNotThrow(() => new ResourceMapBotModuleInfo().RulesetLoaded(null, null));
		}

		[TestCase("ResourceMapStrideRadius", 0)]
		[TestCase("ResourceMapStrideRadius", -3)]
		[TestCase("UpdateResourceMapInverval", 0)]
		[TestCase("UpdateResourceMapInverval", -1)]
		[TestCase("RegionStaleCycles", 0)]
		[TestCase("RegionStaleCycles", -2)]
		public void ABadValueFailsAtLoadAndNamesTheField(string field, int value)
		{
			var info = new ResourceMapBotModuleInfo();
			typeof(ResourceMapBotModuleInfo).GetField(field).SetValue(info, value);
			var exception = Assert.Throws<YamlException>(() => info.RulesetLoaded(null, null));
			Assert.That(exception.Message, Does.Contain(field));
		}

		// ---- the module's own source: the refresh path, and nothing that depends on who is rendering --------------------

		[Test]
		public void TheRefreshStampsTheRegionAfterPublishingAndTheKnowledgeIsReclassifiedOncePerRefresh()
		{
			var source = Source(ResourceMapSource);
			Assert.That(Regex.IsMatch(source, @"Publish\(indice, resTilesCount, bestCell, resourceCreatorLocs, census\);\s*indice\.LastRefreshTick = world\.WorldTick;\s*return true;"), Is.True);
			Assert.That(Regex.Matches(source, @"UpdateKnowledge\(world\.WorldTick\)").Count, Is.EqualTo(2), "the first-tick pass and the interval refresh (C: UpdateKnowledge samples visibility, then reclassifies)");

			// Per interval, never per tick: the reclassification sits inside the interval branch, after the refresh.
			var tick = Block(source, "void IBotTick.BotTick(IBot bot)");
			var interval = tick.Substring(IndexIn(tick, "if (--updateResourceMapInterval <= 0)"));
			Assert.That(IndexIn(interval, "RefreshCursor()"), Is.LessThan(IndexIn(interval, "UpdateResourceMap(index)")));
			Assert.That(IndexIn(interval, "UpdateResourceMap(index)"), Is.LessThan(IndexIn(interval, "UpdateKnowledge(world.WorldTick)")));
		}

		[Test]
		public void NothingInTheResourceMapOrItsNewClassesReadsWhoIsRendering()
		{
			// Orchestrator condition (D-C1), holding from B on: no render-player, fog or per-layer visibility read in the path.
			foreach (var file in new[] { ResourceMapSource, "OpenRA.Mods.Common/Traits/BotModules/ResourceRefreshCursor.cs", "OpenRA.Mods.Common/Traits/BotModules/McvRejectionLogGate.cs" })
			{
				var source = Source(file);
				foreach (var forbidden in new[] { "RenderPlayer", "FogObscures", "ShroudObscures", "resourceLayer.IsVisible" })
					Assert.That(source, Does.Not.Contain(forbidden), $"{file} reads {forbidden}");
			}
		}

		// ---- M4: the rejection line is written once per change ---------------------------------------------------------

		[Test]
		public void AnUnchangedRejectionIsWrittenOnceAndAChangedOneAgain()
		{
			var gate = new McvRejectionLogGate<string>();
			Assert.That(gate.ShouldLog("a", BotMcvPlanKind.FieldSite, new CPos(1, 2), BotMcvPlanRejection.Unreachable), Is.True);
			for (var i = 0; i < 5; i++)
				Assert.That(gate.ShouldLog("a", BotMcvPlanKind.FieldSite, new CPos(1, 2), BotMcvPlanRejection.Unreachable), Is.False);

			Assert.That(gate.ShouldLog("a", BotMcvPlanKind.FieldSite, new CPos(1, 2), BotMcvPlanRejection.IllegalCell), Is.True, "a new reason");
			Assert.That(gate.ShouldLog("a", BotMcvPlanKind.FieldSite, new CPos(1, 2), BotMcvPlanRejection.IllegalCell), Is.False);
			Assert.That(gate.ShouldLog("a", BotMcvPlanKind.FieldSite, new CPos(3, 4), BotMcvPlanRejection.IllegalCell), Is.True, "a new cell");
			Assert.That(gate.ShouldLog("a", BotMcvPlanKind.DeployHere, new CPos(3, 4), BotMcvPlanRejection.IllegalCell), Is.True, "a new kind");
			Assert.That(gate.ShouldLog("a", BotMcvPlanKind.DeployHere, null, BotMcvPlanRejection.IllegalCell), Is.True, "a cell that went away");
			Assert.That(gate.ShouldLog("a", BotMcvPlanKind.DeployHere, null, BotMcvPlanRejection.IllegalCell), Is.False);
		}

		[Test]
		public void EachKeyHasItsOwnLineAndForgettingReArmsIt()
		{
			var gate = new McvRejectionLogGate<string>();
			Assert.That(gate.ShouldLog("a", BotMcvPlanKind.FieldSite, new CPos(1, 1), BotMcvPlanRejection.OffMap), Is.True);
			Assert.That(gate.ShouldLog("b", BotMcvPlanKind.FieldSite, new CPos(1, 1), BotMcvPlanRejection.OffMap), Is.True, "another MCV, the same rejection");
			Assert.That(gate.ShouldLog("a", BotMcvPlanKind.FieldSite, new CPos(1, 1), BotMcvPlanRejection.OffMap), Is.False);

			gate.Forget("a");
			Assert.That(gate.ShouldLog("a", BotMcvPlanKind.FieldSite, new CPos(1, 1), BotMcvPlanRejection.OffMap), Is.True, "an accepted plan in between re-arms the line");
			Assert.That(gate.ShouldLog("b", BotMcvPlanKind.FieldSite, new CPos(1, 1), BotMcvPlanRejection.OffMap), Is.False, "b was not forgotten");
		}

		[Test]
		public void KeysThatAreGoneAreDroppedSoTheTableStaysBounded()
		{
			var gate = new McvRejectionLogGate<int>();
			for (var key = 0; key < 20; key++)
				gate.ShouldLog(key, BotMcvPlanKind.FieldSite, null, BotMcvPlanRejection.NotMobile);

			Assert.That(gate.Count, Is.EqualTo(20));
			gate.ForgetWhere(key => key % 2 == 0);
			Assert.That(gate.Count, Is.EqualTo(10));
			Assert.DoesNotThrow(() => new McvRejectionLogGate<int>().ForgetWhere(_ => true));
		}

		[Test]
		public void TheManagerGatesTheDebugLineButNotTheReceiptAndAnAcceptedPlanReArmsIt()
		{
			var source = Source(ManagerSource);
			var reject = Block(source, "void RejectPlan(Actor mcv, in BotMcvPlan plan, int provider, BotMcvPlanRejection rejection)");
			Assert.That(Regex.Matches(reject, @"Log\.Write\(").Count, Is.EqualTo(1));
			Assert.That(IndexIn(reject, "rejectionLog.ShouldLog(mcv, plan.Kind, plan.Cell, rejection)"), Is.LessThan(IndexIn(reject, "Log.Write(")));
			Assert.That(IndexIn(reject, "Log.Write("), Is.LessThan(IndexIn(reject, "SendReceipt(provider, mcv, plan, BotMcvPlanOutcome.Rejected, rejection, null);")));

			var close = Block(source, "void CloseOpenPlan(Actor mcv, BotMcvPlanOutcome outcome)");
			Assert.That(IndexIn(close, "rejectionLog.Forget(mcv);"), Is.LessThan(IndexIn(close, "SendReceipt(")));
		}
	}
}
