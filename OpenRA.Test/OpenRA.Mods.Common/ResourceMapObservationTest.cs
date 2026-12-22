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
using OpenRA.Traits;

namespace OpenRA.Test
{
	// E-RMAP-C: what the player has observed (a never-observed state, C-1), sightings kept between refreshes by a bounded capture path
	// (C-2), the census qualified by what the player sees and remembers (E1, E2), knowledge from coverage, the per-neighbour clamp (RM8),
	// the exit for unknown ground (C-3) and the saved bits (N2). Pure fixtures on the new classes, reflection on an uninitialised module,
	// and source pins. No World, no game.
	[TestFixture]
	public sealed class ResourceMapObservationTest
	{
		const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
		const string ResourceMapSource = "OpenRA.Mods.Common/Traits/BotModules/ResourceMapBotModule.cs";
		const string ObservationSource = "OpenRA.Mods.Common/Traits/BotModules/ResourceObservation.cs";
		const string ManagerSource = "OpenRA.Mods.Common/Traits/BotModules/McvExpansionManagerBotModule.cs";
		const string HarvesterSource = "OpenRA.Mods.Common/Traits/BotModules/HarvesterBotModule.cs";

		static void Set(object target, string name, object value) => target.GetType().GetField(name, Fields).SetValue(target, value);
		static object Get(object target, string name) => target.GetType().GetField(name, Fields).GetValue(target);

		static ResourceMapBotModule GridModule(int columns, int rows, Action<int, ResourceIndice> fill = null)
		{
			var module = (ResourceMapBotModule)RuntimeHelpers.GetUninitializedObject(typeof(ResourceMapBotModule));
			Set(module, "Info", new ResourceMapBotModuleInfo());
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

		// ---- C-1: the observation memory has a never-observed state ---------------------------------------------------------

		[Test]
		public void AnUnseenCellIsUnknownAndNeverHadAResource()
		{
			var memory = new RegionObservationMemory(8, 4);
			Assert.That(memory.CellCount, Is.EqualTo(32));
			for (var y = 0; y < 4; y++)
				for (var x = 0; x < 8; x++)
				{
					Assert.That(memory.IsObserved(x, y), Is.False);
					Assert.That(memory.HadResource(x, y), Is.False);
				}
		}

		[Test]
		public void ASightingIsKeptAndTheLastSightingWins()
		{
			var memory = new RegionObservationMemory(8, 4);
			Assert.That(memory.Observe(2, 1, true), Is.True);
			Assert.That(memory.IsObserved(2, 1), Is.True);
			Assert.That(memory.HadResource(2, 1), Is.True);

			// Seen again after the resource was harvested away: the memory follows what was seen, not what was first seen.
			Assert.That(memory.Observe(2, 1, false), Is.True);
			Assert.That(memory.IsObserved(2, 1), Is.True);
			Assert.That(memory.HadResource(2, 1), Is.False);

			// A neighbour is untouched.
			Assert.That(memory.IsObserved(3, 1), Is.False);
		}

		[TestCase(-1, 0)]
		[TestCase(0, -1)]
		[TestCase(8, 0)]
		[TestCase(0, 4)]
		public void ACellOutsideTheMapIsIgnoredAndNeverObserved(int x, int y)
		{
			var memory = new RegionObservationMemory(8, 4);
			Assert.That(memory.Contains(x, y), Is.False);
			Assert.That(memory.Observe(x, y, true), Is.False);
			Assert.That(memory.IsObserved(x, y), Is.False);
			Assert.That(memory.HadResource(x, y), Is.False);
		}

		[Test]
		public void AnEmptyMemoryIsHarmless()
		{
			var memory = new RegionObservationMemory(0, 0);
			Assert.That(memory.Observe(0, 0, true), Is.False);
			var (observed, resource) = memory.ToBytes();
			Assert.That(observed, Is.Empty);
			Assert.That(resource, Is.Empty);
			Assert.That(new RegionObservationMemory(-3, 5).CellCount, Is.Zero);
		}

		// ---- C-2: a sighting between two refreshes is remembered (the capture path, pure) ----------------------------------

		[Test]
		public void AFieldVisibleFor200TicksBetweenTwoRefreshesOfItsRegionIsRemembered()
		{
			// Two 24-cell regions side by side on a 48 x 24 map. Region 0 is in view for ticks 0..199 and then fogged; region 1 is never in view.
			var memory = new RegionObservationMemory(48, 24);
			var queue = new RegionFlagQueue(2);
			var field = new HashSet<(int X, int Y)> { (5, 5), (6, 5), (7, 5), (30, 5) };
			bool Visible(int tick, int x) => x < 24 && tick < 200;

			// The shroud event flags the region once, however many of its cells changed (the flag is tested first).
			for (var cell = 0; cell < 50; cell++)
				queue.TryEnqueue(0);

			Assert.That(queue.Count, Is.EqualTo(1));

			// One capture per tick, bounded: the cells of the region that are visible are recorded.
			for (var tick = 0; tick < 300; tick++)
			{
				if (!queue.TryDequeue(out var region))
					continue;

				for (var y = 0; y < 24; y++)
					for (var x = region * 24; x < region * 24 + 24; x++)
						if (Visible(tick, x))
							memory.Observe(x, y, field.Contains((x, y)));
			}

			// A refresh of each region at tick 300, when nothing is in view: the rule of UpdateResourceMap for a fogged cell.
			(int Observed, int Resources) Refresh(int firstColumn)
			{
				var observed = 0;
				var resources = 0;
				for (var y = 0; y < 24; y++)
					for (var x = firstColumn; x < firstColumn + 24; x++)
					{
						Assert.That(Visible(300, x), Is.False);
						if (!memory.IsObserved(x, y))
							continue;

						observed++;
						if (memory.HadResource(x, y))
							resources++;
					}

				return (observed, resources);
			}

			Assert.That(Refresh(0), Is.EqualTo((24 * 24, 3)), "the field seen for 200 ticks is remembered, and the empty cells are known to be empty");
			Assert.That(Refresh(24), Is.EqualTo((0, 0)), "a region that was never in view stays unknown: it is not 'known empty'");
		}

		[Test]
		public void WithFogOffEveryCellIsObservedAtTheSeed()
		{
			var memory = new RegionObservationMemory(16, 16);
			for (var y = 0; y < 16; y++)
				for (var x = 0; x < 16; x++)
					memory.Observe(x, y, false);

			var observed = 0;
			for (var y = 0; y < 16; y++)
				for (var x = 0; x < 16; x++)
					if (memory.IsObserved(x, y))
						observed++;

			Assert.That(observed, Is.EqualTo(256));
		}

		[Test]
		public void TheCaptureQueueIsAFifoThatHoldsEachRegionOnceAndNeverMoreThanTheRegionCount()
		{
			var queue = new RegionFlagQueue(4);
			Assert.That(queue.Length, Is.EqualTo(4));
			Assert.That(queue.TryEnqueue(2), Is.True);
			Assert.That(queue.IsFlagged(2), Is.True);
			Assert.That(queue.TryEnqueue(2), Is.False);
			Assert.That(queue.TryEnqueue(-1), Is.False);
			Assert.That(queue.TryEnqueue(4), Is.False);
			Assert.That(queue.TryEnqueue(0), Is.True);
			Assert.That(queue.TryEnqueue(3), Is.True);

			for (var i = 0; i < 100; i++)
				queue.TryEnqueue(i % 4);

			Assert.That(queue.Count, Is.EqualTo(4));

			var order = new List<int>();
			while (queue.TryDequeue(out var region))
				order.Add(region);

			Assert.That(order, Is.EqualTo(new[] { 2, 0, 3, 1 }));
			Assert.That(queue.IsFlagged(2), Is.False, "a dequeued region can be queued again");
			Assert.That(queue.TryDequeue(out var none), Is.False);
			Assert.That(none, Is.EqualTo(-1));
			Assert.That(queue.TryEnqueue(2), Is.True);
		}

		[Test]
		public void AQueueOfNoRegionsHoldsNothing()
		{
			var queue = new RegionFlagQueue(0);
			Assert.That(queue.TryEnqueue(0), Is.False);
			Assert.That(queue.TryDequeue(out _), Is.False);
			Assert.That(queue.IsFlagged(0), Is.False);
		}

		// ---- region arithmetic ------------------------------------------------------------------------------------------------

		[TestCase(0, 0, 0)]
		[TestCase(23, 23, 0)]
		[TestCase(24, 0, 1)]
		[TestCase(0, 24, 2)]
		[TestCase(47, 47, 3)]
		[TestCase(48, 0, -1)]
		[TestCase(0, 48, -1)]
		[TestCase(-1, 0, -1)]
		[TestCase(0, -1, -1)]
		public void ACellMapsToItsRegionOrToNone(int u, int v, int expected)
		{
			// A 2 x 2 grid of 24-cell regions starting at (0, 0).
			Assert.That(ResourceRegionMath.RegionIndexOf(u, v, 0, 0, 24, 2, 2), Is.EqualTo(expected));
		}

		[Test]
		public void TheGridOriginShiftsTheRegionsAndABadGridHasNoRegions()
		{
			// The grid is centred on the map, so its origin can be negative.
			Assert.That(ResourceRegionMath.RegionIndexOf(-6, -6, -6, -6, 24, 2, 2), Is.EqualTo(0));
			Assert.That(ResourceRegionMath.RegionIndexOf(18, -6, -6, -6, 24, 2, 2), Is.EqualTo(1));
			Assert.That(ResourceRegionMath.RegionIndexOf(0, 0, 0, 0, 0, 2, 2), Is.EqualTo(-1));
			Assert.That(ResourceRegionMath.RegionIndexOf(0, 0, 0, 0, 24, 0, 2), Is.EqualTo(-1));
			Assert.That(ResourceRegionMath.RegionIndexOf(0, 0, 0, 0, 24, 2, 0), Is.EqualTo(-1));
		}

		// ---- knowledge from coverage -------------------------------------------------------------------------------------------

		[TestCase(0, 600, 90, 0, 1500, RegionKnowledge.NotReady)]
		[TestCase(50, 0, 90, 0, 1500, RegionKnowledge.NotReady)]
		[TestCase(1, 600, 90, 0, 1500, RegionKnowledge.Partial)]
		[TestCase(539, 600, 90, 0, 1500, RegionKnowledge.Partial)]
		[TestCase(540, 600, 90, 0, 1500, RegionKnowledge.Ready)]
		[TestCase(600, 600, 90, 1500, 1500, RegionKnowledge.Ready)]
		[TestCase(600, 600, 90, 1501, 1500, RegionKnowledge.Partial)]
		[TestCase(600, 600, 90, int.MaxValue, 1500, RegionKnowledge.Partial)]
		[TestCase(int.MaxValue, int.MaxValue, 100, 0, 1500, RegionKnowledge.Ready)]
		public void CoverageCountsObservedCellsAndRecentSight(int observed, int scan, int readyPercent, int sinceVisible, int fresh, RegionKnowledge expected)
		{
			Assert.That(ResourceRegionMath.ClassifyCoverage(observed, scan, readyPercent, sinceVisible, fresh), Is.EqualTo(expected));
		}

		[Test]
		public void TheWeakerOfTwoClassesWins()
		{
			Assert.That(ResourceRegionMath.Weaker(RegionKnowledge.Ready, RegionKnowledge.Partial), Is.EqualTo(RegionKnowledge.Partial));
			Assert.That(ResourceRegionMath.Weaker(RegionKnowledge.NotReady, RegionKnowledge.Ready), Is.EqualTo(RegionKnowledge.NotReady));
			Assert.That(ResourceRegionMath.Weaker(RegionKnowledge.Ready, RegionKnowledge.Ready), Is.EqualTo(RegionKnowledge.Ready));
		}

		[Test]
		public void WithAMemoryTheModuleReadsTheWeakerOfAgeAndCoverage()
		{
			var module = GridModule(4, 1);
			Set(module, "memory", new RegionObservationMemory(8, 8));
			var info = new ResourceMapBotModuleInfo();
			const int now = 200000; // far enough from 0 that "now - 100000" below is a real tick, not the "never refreshed" sentinel (< 0)
			void Region(int i, int refreshed, int visible, int observed)
			{
				var r = module.GetIndice(i);
				r.LastRefreshTick = refreshed;
				r.LastVisibleTick = visible;
				r.ScanCellCount = 600;
				r.ObservedCellCount = observed;
			}

			Region(0, now - 100, now - 100, 570); // ready: refreshed, seen lately, 95% observed
			Region(1, now - 100, now - 100, 300); // half observed
			Region(2, now - 100, now - info.RegionVisibleFreshTicks - 1, 600); // all observed but not seen lately
			Region(3, now - 100, -1, 0); // never observed

			module.RefreshKnowledge(now);
			Assert.That(module.GetIndice(0).Knowledge, Is.EqualTo(RegionKnowledge.Ready));
			Assert.That(module.GetIndice(1).Knowledge, Is.EqualTo(RegionKnowledge.Partial));
			Assert.That(module.GetIndice(2).Knowledge, Is.EqualTo(RegionKnowledge.Partial));
			Assert.That(module.GetIndice(3).Knowledge, Is.EqualTo(RegionKnowledge.NotReady));
			Assert.That(module.Knowledge, Is.EqualTo(RegionKnowledge.NotReady));
			Assert.That(module.GetKnowledge(0), Is.EqualTo(RegionKnowledge.Ready));

			// A region refreshed long ago is not Ready however much of it was observed.
			Region(0, now - 100000, now - 100, 600);
			module.RefreshKnowledge(now);
			Assert.That(module.GetIndice(0).Knowledge, Is.EqualTo(RegionKnowledge.Partial));
		}

		[Test]
		public void WithFogOnAndNoFrozenActorLayerNothingCanBeReady()
		{
			var module = GridModule(2, 1);
			Set(module, "memory", new RegionObservationMemory(8, 8));
			Set(module, "failedClosed", true);
			foreach (var i in new[] { 0, 1 })
			{
				var r = module.GetIndice(i);
				r.LastRefreshTick = 100;
				r.LastVisibleTick = 100;
				r.ScanCellCount = 600;
				r.ObservedCellCount = 600;
			}

			module.RefreshKnowledge(150);
			Assert.That(module.GetIndice(0).Knowledge, Is.EqualTo(RegionKnowledge.NotReady));
			Assert.That(module.GetIndice(1).Knowledge, Is.EqualTo(RegionKnowledge.NotReady));
			Assert.That(module.Knowledge, Is.EqualTo(RegionKnowledge.NotReady));
		}

		[Test]
		public void TheDefaultsAreTheDesignPriorsAndTheStaleWindowHasSlack()
		{
			var info = new ResourceMapBotModuleInfo();
			Assert.That(info.ObservationCapturesPerTick, Is.EqualTo(1));
			Assert.That(info.RegionReadyObservedPercent, Is.EqualTo(90));
			Assert.That(info.RegionVisibleFreshTicks, Is.EqualTo(1500));
			Assert.That(info.ObservationTiming, Is.False, "measurement is off unless a DEV build asks for it");
			Assert.That(info.RegionStaleCycles, Is.GreaterThan(2), "the refresh order's own bound is two cycles");
		}

		[TestCase("ObservationCapturesPerTick", 0)]
		[TestCase("ObservationCapturesPerTick", -1)]
		[TestCase("RegionReadyObservedPercent", 0)]
		[TestCase("RegionReadyObservedPercent", 101)]
		[TestCase("RegionVisibleFreshTicks", 0)]
		public void ABadObservationValueFailsAtLoadAndNamesTheField(string field, int value)
		{
			var info = new ResourceMapBotModuleInfo();
			typeof(ResourceMapBotModuleInfo).GetField(field).SetValue(info, value);
			var exception = Assert.Throws<YamlException>(() => info.RulesetLoaded(null, null));
			Assert.That(exception.Message, Does.Contain(field));
		}

		// ---- the census: what the player sees and remembers (E1, E2) ---------------------------------------------------------

		[Test]
		public void AnActorTheBotCannotSeeContributesNothing()
		{
			var census = new ResourceIndiceCensus();
			census.CountLive(PlayerRelationship.Enemy, false, true, false, false);
			census.CountLive(PlayerRelationship.Enemy, false, false, false, false);
			census.CountLive(PlayerRelationship.Ally, false, true, true, false);
			Assert.That((census.EnemyBaseCount, census.EnemyUnitCount, census.FriendlyBaseCount, census.PlayerRefineryCount), Is.EqualTo((0, 0, 0, 0)));

			census.CountLive(PlayerRelationship.Enemy, true, false, false, false);
			Assert.That(census.EnemyUnitCount, Is.EqualTo(1));
		}

		[Test]
		public void AHiddenEnemyChangesNothingThePairedWorldsReadTheSame()
		{
			// The same player knowledge, once with an enemy army and base standing in a place the bot cannot see and once without them.
			static ResourceIndiceCensus Pass(bool withHiddenEnemy)
			{
				var census = new ResourceIndiceCensus();
				census.CountLive(PlayerRelationship.Ally, true, false, false, true);
				census.CountLive(PlayerRelationship.Enemy, true, false, false, false);
				if (withHiddenEnemy)
				{
					for (var i = 0; i < 9; i++)
						census.CountLive(PlayerRelationship.Enemy, false, i == 0, false, false);
				}

				return census;
			}

			var with = Pass(true);
			var without = Pass(false);
			Assert.That((with.EnemyUnitCount, with.EnemyBaseCount, with.FriendlyUnitCount, with.PlayerHarvesterCount),
				Is.EqualTo((without.EnemyUnitCount, without.EnemyBaseCount, without.FriendlyUnitCount, without.PlayerHarvesterCount)));
		}

		[Test]
		public void ARememberedEnemyStructureCountsOnceAndIsMarkedAsRemembered()
		{
			var census = new ResourceIndiceCensus();
			census.CountRemembered(PlayerRelationship.Enemy, true, false, false);
			census.CountRemembered(PlayerRelationship.Enemy, false, true, false);
			Assert.That((census.EnemyBaseCount, census.EnemyUnitCount), Is.EqualTo((1, 1)));
			Assert.That((census.RememberedEnemyBaseCount, census.RememberedEnemyUnitCount), Is.EqualTo((1, 1)));
		}

		[Test]
		public void WithFogOffABuildingBothLiveAndFrozenCountsOnce()
		{
			// E1: fog off, the building is viewable live AND has a valid frozen copy. The live pass counts it; the frozen pass must skip it.
			var census = new ResourceIndiceCensus();
			census.CountLive(PlayerRelationship.Enemy, true, true, false, false);
			census.CountRemembered(PlayerRelationship.Enemy, true, backingAlive: true, backingViewable: true);
			Assert.That(census.EnemyBaseCount, Is.EqualTo(1));
			Assert.That(census.RememberedEnemyBaseCount, Is.Zero);

			// With fog on and the building out of view, the backing actor is alive but NOT viewable: the remembered copy counts.
			census.CountRemembered(PlayerRelationship.Enemy, true, backingAlive: true, backingViewable: false);
			Assert.That(census.EnemyBaseCount, Is.EqualTo(2));

			// A destroyed building that was remembered (backing dead) still counts until its copy is refreshed.
			census.CountRemembered(PlayerRelationship.Enemy, true, backingAlive: false, backingViewable: false);
			Assert.That(census.EnemyBaseCount, Is.EqualTo(3));
		}

		[TestCase(PlayerRelationship.Ally)]
		[TestCase(PlayerRelationship.Neutral)]
		[TestCase(PlayerRelationship.None)]
		public void OnlyAnEnemyFrozenCopyIsCountedNeverAnAlliedOwnOrNeutralOne(PlayerRelationship remembered)
		{
			var census = new ResourceIndiceCensus();
			census.CountRemembered(remembered, true, false, false);
			census.CountRemembered(remembered, false, false, false);
			Assert.That((census.EnemyBaseCount, census.EnemyUnitCount, census.FriendlyBaseCount, census.FriendlyUnitCount, census.RememberedEnemyBaseCount),
				Is.EqualTo((0, 0, 0, 0, 0)));
		}

		[Test]
		public void PublishAssignsTheRememberedCountsAndCoverageAndNeverAccumulates()
		{
			var indice = new ResourceIndice(new int2(0, 0), CPos.Zero);
			var census = new ResourceIndiceCensus();
			census.CountRemembered(PlayerRelationship.Enemy, true, false, false);
			for (var refresh = 0; refresh < 5; refresh++)
			{
				ResourceMapBotModule.Publish(indice, 3, new CPos(1, 1), Array.Empty<CPos>(), census);
				ResourceMapBotModule.PublishCoverage(indice, 600, 400, 100, 20, 1000 + refresh);
			}

			Assert.That((indice.EnemyBaseCount, indice.RememberedEnemyBaseCount, indice.RememberedEnemyUnitCount), Is.EqualTo((1, 1, 0)));
			Assert.That((indice.ScanCellCount, indice.ObservedCellCount, indice.VisibleCellCount, indice.RememberedResourceCells), Is.EqualTo((600, 400, 100, 20)));
			Assert.That(indice.LastVisibleTick, Is.EqualTo(1004));

			// A refresh that sees nothing of the region keeps the last time it was seen.
			ResourceMapBotModule.PublishCoverage(indice, 600, 400, 0, 20, 5000);
			Assert.That(indice.LastVisibleTick, Is.EqualTo(1004));
		}

		// ---- RM8, the unknown-neighbour read ---------------------------------------------------------------------------------

		[Test]
		public void EachNeighbourIsClampedAtZeroBeforeTheSum()
		{
			// Region 0 has an enemy base; region 1 (a neighbour of the centre) has a friendly surplus. The old sum let the surplus hide the base.
			var module = GridModule(3, 3, (i, r) =>
			{
				if (i == 0)
				{
					r.EnemyBaseCount = 2;
					r.EnemyUnitCount = 4;
				}

				if (i == 1)
				{
					r.FriendlyBaseCount = 5;
					r.FriendlyUnitCount = 9;
				}
			});

			Assert.That(module.TryGetNearbyIndicesThreat(4, out var threat), Is.True);
			Assert.That(threat, Is.EqualTo((8, 4, 2)));
		}

		[Test]
		public void TheNeighbourSumNoLongerClampsAfterAddingUp()
		{
			Assert.That(Source(ResourceMapSource), Does.Not.Contain("Math.Max(nearbyEnemyUnit, 0)"));
			Assert.That(Source(ResourceMapSource), Does.Not.Contain("Math.Max(nearbyEnemyBase, 0)"));
		}

		[Test]
		public void UnknownNeighboursAreCountedAndAnUnreadMapSaysSo()
		{
			var module = GridModule(3, 3, (i, r) => r.Knowledge = i % 2 == 0 ? RegionKnowledge.Ready : RegionKnowledge.NotReady);

			// Region 4's neighbours are 0..3 and 5..8: the odd ones (1, 3, 5, 7) are NotReady.
			Assert.That(module.TryGetNearbyKnowledge(4, out var unknown), Is.True);
			Assert.That(unknown, Is.EqualTo(4));

			Assert.That(module.TryGetNearbyKnowledge(0, out unknown), Is.True);
			Assert.That(unknown, Is.EqualTo(2), "a corner has three neighbours: 1 and 3 are NotReady, 4 is Ready");

			Assert.That(module.TryGetNearbyKnowledge(9, out _), Is.False);
			Assert.That(module.TryGetNearbyKnowledge(-1, out _), Is.False);

			var noGrid = (ResourceMapBotModule)RuntimeHelpers.GetUninitializedObject(typeof(ResourceMapBotModule));
			Assert.That(noGrid.TryGetNearbyKnowledge(0, out _), Is.False);
			Assert.That(noGrid.GetKnowledge(0), Is.EqualTo(RegionKnowledge.NotReady), "no grid: unknown, never safe");
			Assert.That(module.GetKnowledge(99), Is.EqualTo(RegionKnowledge.NotReady));
		}

		// ---- N2: the saved bits ----------------------------------------------------------------------------------------------

		[Test]
		public void TheBitsSurviveASaveAndLoad()
		{
			var memory = new RegionObservationMemory(13, 7);
			memory.Observe(0, 0, true);
			memory.Observe(12, 6, false);
			memory.Observe(5, 3, true);

			var (observed, resource) = memory.ToBytes();
			Assert.That(observed.Length, Is.EqualTo((13 * 7 + 7) / 8));

			var loaded = new RegionObservationMemory(13, 7);
			Assert.That(loaded.TryLoad(13, 7, observed, resource), Is.True);
			for (var y = 0; y < 7; y++)
				for (var x = 0; x < 13; x++)
				{
					Assert.That(loaded.IsObserved(x, y), Is.EqualTo(memory.IsObserved(x, y)), $"observed {x},{y}");
					Assert.That(loaded.HadResource(x, y), Is.EqualTo(memory.HadResource(x, y)), $"resource {x},{y}");
				}

			Assert.That(loaded.IsObserved(12, 6), Is.True);
			Assert.That(loaded.HadResource(12, 6), Is.False);
			Assert.That(loaded.IsObserved(1, 1), Is.False, "a loaded game does not start all-unknown, and unseen cells stay unknown");
		}

		[Test]
		public void ASaveFromAnotherMapOrAGridOfAnotherSizeIsRefusedAndChangesNothing()
		{
			var source = new RegionObservationMemory(8, 8);
			source.Observe(1, 1, true);
			var (observed, resource) = source.ToBytes();

			var target = new RegionObservationMemory(16, 8);
			Assert.That(target.TryLoad(8, 8, observed, resource), Is.False, "other dimensions");
			Assert.That(target.TryLoad(16, 8, observed, resource), Is.False, "a byte array of the wrong length");
			Assert.That(target.TryLoad(16, 8, null, resource), Is.False);
			Assert.That(target.IsObserved(1, 1), Is.False);
		}

		[Test]
		public void AResourceBitWithoutAnObservedBitIsDropped()
		{
			var memory = new RegionObservationMemory(8, 1);
			var observed = new byte[] { 0b0000_0001 };
			var resource = new byte[] { 0b0000_0011 };
			Assert.That(memory.TryLoad(8, 1, observed, resource), Is.True);
			Assert.That(memory.HadResource(0, 0), Is.True);
			Assert.That(memory.IsObserved(1, 0), Is.False);
			Assert.That(memory.HadResource(1, 0), Is.False, "never observed, so it never had a resource");
		}

		[Test]
		public void TheModuleAppliesSavedBitsToItsMemoryOnceAndClearsThem()
		{
			var source = new RegionObservationMemory(4, 4);
			source.Observe(2, 2, true);
			var (observed, resource) = source.ToBytes();

			var module = GridModule(1, 1);
			Set(module, "memory", new RegionObservationMemory(4, 4));
			Set(module, "savedWidth", 4);
			Set(module, "savedHeight", 4);
			Set(module, "savedObserved", observed);
			Set(module, "savedResource", resource);
			typeof(ResourceMapBotModule).GetMethod("ApplySavedObservation", Fields).Invoke(module, null);

			var memory = (RegionObservationMemory)Get(module, "memory");
			Assert.That(memory.IsObserved(2, 2), Is.True);
			Assert.That(memory.HadResource(2, 2), Is.True);
			Assert.That(Get(module, "savedObserved"), Is.Null);
			Assert.That(Get(module, "savedResource"), Is.Null);
		}

		[Test]
		public void TheModuleSavesBothBitArraysUnderTheirOwnKeys()
		{
			var save = Block(Source(ResourceMapSource), "List<MiniYamlNode> IGameSaveTraitData.IssueTraitData(Actor self)");
			foreach (var key in new[] { "\"Width\"", "\"Height\"", "\"Observed\"", "\"HadResource\"" })
				Assert.That(save, Does.Contain(key));

			var resolve = Block(Source(ResourceMapSource), "void IGameSaveTraitData.ResolveTraitData(Actor self, MiniYaml data)");
			Assert.That(resolve, Does.Contain("savedObserved"));
			Assert.That(resolve, Does.Contain("self.World.IsReplay"));
		}

		// ---- source pins: the census, the handler, the capture path ---------------------------------------------------------

		[Test]
		public void TheCensusCountsLiveActorsOnlyInViewAndHasNoBareWorldCensus()
		{
			var refresh = Block(Source(ResourceMapSource), "bool UpdateResourceMap(int index)");
			Assert.That(Regex.Matches(refresh, @"FindActorsInCircle\(").Count, Is.EqualTo(1));
			Assert.That(IndexIn(refresh, "a.CanBeViewedByPlayer(player)"), Is.LessThan(IndexIn(refresh, "census.CountLive(")));
			Assert.That(refresh, Does.Contain("var isOwn = a.Owner == player;"));
			Assert.That(IndexIn(refresh, "if (!isOwn && !a.CanBeViewedByPlayer(player))"), Is.LessThan(IndexIn(refresh, "census.CountLive(")));
		}

		[Test]
		public void TheRememberedPassUsesTheSameCircleAndTheRememberedOwner()
		{
			var refresh = Block(Source(ResourceMapSource), "bool UpdateResourceMap(int index)");

			// E3: one origin and one radius feed both passes.
			Assert.That(refresh, Does.Contain("world.FindActorsInCircle(origin, radius)"));
			Assert.That(refresh, Does.Contain("frozenActors.FrozenActorsInCircle(world, origin, radius)"));

			// E2 + E1: the remembered owner decides, and the backing actor is read only through the player's own visibility.
			Assert.That(refresh, Does.Contain("census.CountRemembered(fa.Owner.RelationshipWith(player),"));
			Assert.That(refresh, Does.Contain("backing != null && backing.CanBeViewedByPlayer(player)"));
			Assert.That(refresh, Does.Contain("if (frozenActors != null)"));
		}

		[Test]
		public void AResourceIsReadLiveOnlyForACellInViewAndAFoggedCellUsesTheMemory()
		{
			var refresh = Block(Source(ResourceMapSource), "bool UpdateResourceMap(int index)");
			Assert.That(refresh, Does.Not.Contain("GetResource("), "the module reads the layer in one place, the cell reader");
			Assert.That(refresh, Does.Contain("ObservationIngest.ReadCell(memory, reader, x, y, fog.Visible, fog.Explored, out var valuable)"));

			// The ingest: the fog predicate first, the live read only inside it, then the memory, then unknown (counts as nothing).
			var ingest = Block(Source(ObservationSource), "public static CellRead ReadCell(");
			var seen = IndexIn(ingest, "ResourceRegionMath.IsSeen(visible, explored)");
			var live = IndexIn(ingest, "reader.IsValuable(x, y)");
			var remembered = IndexIn(ingest, "memory.IsObserved(x, y)");
			var unknown = IndexIn(ingest, "valuable = false;");
			Assert.That(seen, Is.LessThan(live));
			Assert.That(live, Is.LessThan(remembered), "the live read is inside the seen branch");
			Assert.That(remembered, Is.LessThan(IndexIn(ingest, "valuable = memory.HadResource(x, y);")));
			Assert.That(IndexIn(ingest, "valuable = memory.HadResource(x, y);"), Is.LessThan(unknown), "a cell never seen counts as nothing");
		}

		[Test]
		public void TheShroudHandlerIsConstantTimeAndTestsTheFlagFirst()
		{
			var handler = Block(Source(ResourceMapSource), "void OnShroudChanged(PPos puv)");
			Assert.That(IndexIn(handler, "captureQueue.IsFlagged(region)"), Is.LessThan(IndexIn(handler, "InView(puv)")));
			Assert.That(IndexIn(handler, "InView(puv)"), Is.LessThan(IndexIn(handler, "captureQueue.TryEnqueue(region)")));
			Assert.That(handler, Does.Not.Contain("GetResource"));
			Assert.That(handler, Does.Not.Contain("FindActorsInCircle"));
			Assert.That(handler, Does.Not.Contain("FrozenActor"));
			Assert.That(handler, Does.Not.Contain(" new "));
			Assert.That(handler, Does.Not.Contain("foreach"));
			Assert.That(handler, Does.Not.Contain("for ("));

			// The summed time of all calls in the tick is what the slow-call row needs (Fable N1): measured only when the DEV build asks.
			Assert.That(handler, Does.Contain("Info.ObservationTiming ? Stopwatch.GetTimestamp() : 0"));
			Assert.That(handler, Does.Contain("stats.HandlerTimestampTicks +="));
		}

		[Test]
		public void CapturesAreBoundedPerTickAndOnlyTheTickCapturesARegion()
		{
			var source = Source(ResourceMapSource);
			var tick = Block(source, "void CaptureTick()");
			Assert.That(tick, Does.Contain("n < Info.ObservationCapturesPerTick"));
			Assert.That(Regex.Matches(source, @"\bCaptureRegion\(").Count, Is.EqualTo(2), "the definition and the one call in CaptureTick");

			// The first tick queues every region; it never captures them in one go (no spike, no per-tick full-map scan).
			var first = Block(source, "void IBotTick.BotTick(IBot bot)");
			Assert.That(first, Does.Contain("captureQueue.TryEnqueue(i);"));
			Assert.That(first, Does.Not.Contain("CaptureRegion("));
		}

		[Test]
		public void AResourceChangeOutOfViewNeitherTeachesTheBotNorReordersItsRefreshes()
		{
			var change = Block(Source(ResourceMapSource), "void OnResourceCellChanged(CPos cell, string resourceType)");
			Assert.That(change, Does.Not.Contain("memory.Observe("), "a change is recorded only through the ingest, which opens with the fog predicate");
			var recorded = IndexIn(change, "ObservationIngest.ObserveChange(memory");
			Assert.That(recorded, Is.LessThan(IndexIn(change, "MarkDirty(region)")));
			Assert.That(change, Does.Not.Contain("MarkDirty(cell)"), "no nearest-region scan per event: the region comes from arithmetic");
		}

		[Test]
		public void KnowledgeIsReclassifiedOncePerRefreshIntervalNeverPerTick()
		{
			var source = Source(ResourceMapSource);
			Assert.That(Regex.Matches(source, @"UpdateKnowledge\(world\.WorldTick\)").Count, Is.EqualTo(2), "the first full pass and the interval refresh");
			Assert.That(Regex.Matches(source, @"\bSampleVisibility\(").Count, Is.EqualTo(2), "the definition and the one call in UpdateKnowledge");

			var tick = Block(source, "void IBotTick.BotTick(IBot bot)");
			var interval = tick.Substring(IndexIn(tick, "if (--updateResourceMapInterval <= 0)"));
			Assert.That(IndexIn(interval, "UpdateResourceMap(index)"), Is.LessThan(IndexIn(interval, "UpdateKnowledge(world.WorldTick)")));
		}

		[Test]
		public void NothingInTheObservationPathReadsWhoIsRendering()
		{
			foreach (var file in new[] { ResourceMapSource, ObservationSource })
			{
				var source = Source(file);
				foreach (var forbidden in new[] { "RenderPlayer", "FogObscures", "ShroudObscures", "resourceLayer.IsVisible" })
					Assert.That(source, Does.Not.Contain(forbidden), $"{file} reads {forbidden}");
			}
		}

		[Test]
		public void TheEngineWritesNoDevRowsAndTheMemoryIsAllocatedAtLoad()
		{
			// DEV rows (rmap_census, rmap_pick) belong to the mod's logger: the engine only exposes the numbers.
			var source = Source(ResourceMapSource);
			Assert.That(Regex.Matches(source, @"Log\.Write\(").Count, Is.EqualTo(1), "the one fail-closed debug line, once");
			Assert.That(source, Does.Not.Contain("omniscient"));
			// One allocation site (the helper), reached from the load-time seed and from the grid build in the first tick, never from a later tick.
			Assert.That(Block(source, "void EnsureMemory()"), Does.Contain("memory ??= new RegionObservationMemory(world.Map.Bounds.Width, world.Map.Bounds.Height);"));
			Assert.That(Regex.Matches(source, @"new RegionObservationMemory\(").Count, Is.EqualTo(1));
			Assert.That(Regex.Matches(source, @"\bEnsureMemory\(").Count, Is.EqualTo(3), "the definition, the load-time seed and the grid build");
			Assert.That(Block(source, "void IBotTick.BotTick(IBot bot)"), Does.Contain("EnsureMemory();"));
		}

		// ---- C-3: the exit for unknown ground, and the harvester ---------------------------------------------------------

		[Test]
		public void UnknownGroundIsRankedLastByDistanceOnlyAndReadsNoContent()
		{
			var source = Source(ManagerSource);
			var rank = Block(source, "(CPos? Location, int Attraction, CPos? CheckSpot) RankUnknownRegions(");
			Assert.That(rank, Does.Contain("indice.Knowledge != RegionKnowledge.NotReady"));
			foreach (var content in new[] { "ResourceCellsCount", "ResourceCellsCenter", "ResourceCreatorLocs", "CalculateThreats", "EnemyBaseCount", "EnemyUnitCount",
				"TryGetAnchor", "random", "PlayerRefineryCount", "GetNearbyIndicesThreat" })
				Assert.That(rank, Does.Not.Contain(content), $"the unknown-ground ranking reads {content}");

			Assert.That(rank, Does.Contain("indice.IndiceCenter"));
			Assert.That(rank, Does.Contain("pathDistanceSquareFactor"));
		}

		[Test]
		public void TheUnknownGroundFallbackPathSearchesAtMostAFewRegionsNearestFirst()
		{
			// C1 (no lag spike): every unknown region is ranked by straight distance; only the nearest few are path-searched.
			var source = Source(ManagerSource);
			Assert.That(source, Does.Contain("const int UnknownRegionPathCandidates = 4;"));

			var rank = Block(source, "(CPos? Location, int Attraction, CPos? CheckSpot) RankUnknownRegions(");
			Assert.That(rank, Does.Contain("stackalloc int[UnknownRegionPathCandidates]"));
			Assert.That(Regex.Matches(rank, @"FindPathToTargetCells\(").Count, Is.EqualTo(1));
			Assert.That(Regex.Matches(rank, @"\bfor \(").Count, Is.EqualTo(2), "one ranking pass over the regions, one bounded pass over the kept few");
			Assert.That(IndexIn(rank, "ResourceRegionMath.KeepBest("), Is.LessThan(IndexIn(rank, "for (var n = 0; n < found; n++)")));
			Assert.That(IndexIn(rank, "for (var n = 0; n < found; n++)"), Is.LessThan(IndexIn(rank, "FindPathToTargetCells(")), "the path search is only inside the bounded pass");
			Assert.That(rank, Does.Contain("UnknownRegionPicks++;"));
		}

		[Test]
		public void TheBestFewAreKeptBestFirstAndTheEarlierOneWinsATie()
		{
			var index = new int[3];
			var value = new int[3];
			var count = 0;

			Assert.That(ResourceRegionMath.KeepBest(index, value, ref count, 10, 0), Is.True);
			Assert.That(ResourceRegionMath.KeepBest(index, value, ref count, 30, 1), Is.True);
			Assert.That(ResourceRegionMath.KeepBest(index, value, ref count, 20, 2), Is.True);
			Assert.That(count, Is.EqualTo(3));
			Assert.That(value, Is.EqualTo(new[] { 30, 20, 10 }));
			Assert.That(index, Is.EqualTo(new[] { 1, 2, 0 }));

			// A better one pushes the worst out; a worse or equal one never enters a full list (so an earlier tie stays ahead).
			Assert.That(ResourceRegionMath.KeepBest(index, value, ref count, 25, 3), Is.True);
			Assert.That(ResourceRegionMath.KeepBest(index, value, ref count, 5, 4), Is.False);
			Assert.That(ResourceRegionMath.KeepBest(index, value, ref count, 20, 5), Is.False, "ties the third-best of three, the earlier one stays");
			Assert.That(count, Is.EqualTo(3));
			Assert.That(value, Is.EqualTo(new[] { 30, 25, 20 }));
			Assert.That(index, Is.EqualTo(new[] { 1, 3, 2 }));

			// Equal values keep arrival order.
			var tieIndex = new int[2];
			var tieValue = new int[2];
			var tieCount = 0;
			ResourceRegionMath.KeepBest(tieIndex, tieValue, ref tieCount, 7, 8);
			ResourceRegionMath.KeepBest(tieIndex, tieValue, ref tieCount, 7, 9);
			ResourceRegionMath.KeepBest(tieIndex, tieValue, ref tieCount, 7, 10);
			Assert.That(tieCount, Is.EqualTo(2));
			Assert.That(tieIndex, Is.EqualTo(new[] { 8, 9 }));
		}

		[Test]
		public void KeepingNothingIsHarmlessAndALargeFieldNeverKeepsMoreThanTheSpan()
		{
			var count = 0;
			Assert.That(ResourceRegionMath.KeepBest(new int[0], new int[0], ref count, 1, 0), Is.False);
			Assert.That(count, Is.Zero);

			var index = new int[4];
			var value = new int[4];
			for (var i = 0; i < 10000; i++)
				ResourceRegionMath.KeepBest(index, value, ref count, i % 977, i);

			Assert.That(count, Is.EqualTo(4));
			Assert.That(value, Is.EqualTo(new[] { 976, 976, 976, 976 }), "the first four arrivals of the best value stay; later equal ones never enter");
		}

		[Test]
		public void KnownRegionsAreRankedFirstAndTheUnknownOnesOnlyInCheckResourceWhenNoKnownCandidateIsLeft()
		{
			var expansion = Block(Source(ManagerSource), "GetExpansionCenter(Actor mcv, Mobile mobile, bool allowfallback)");

			// CheckBase (C2, USER rule: an MCV never wanders): unknown regions are skipped in the main loop and there is NO unknown fallback; with no
			// known candidate the answer is still "stay where the MCV is" (deploy in place), exactly as before.
			var baseMode = expansion.Substring(IndexIn(expansion, "case BotMcvExpansionMode.CheckBase:"), IndexIn(expansion, "case BotMcvExpansionMode.CheckResource:") - IndexIn(expansion, "case BotMcvExpansionMode.CheckBase:"));
			Assert.That(baseMode, Does.Contain("cb_indice.Knowledge == RegionKnowledge.NotReady"));
			Assert.That(baseMode, Does.Not.Contain("RankUnknownRegions"));
			Assert.That(baseMode, Does.Contain("return (cb_suitablespot ?? mcv.Location, cb_best, cb_checkspot);"));
			Assert.That(Regex.Matches(Source(ManagerSource), @"\bRankUnknownRegions\(").Count, Is.EqualTo(2), "the definition and the one CheckResource call");

			// CheckResource: unknown regions are skipped in the main loop, and the fallback is the return of the "no candidate" case.
			var resourceMode = expansion.Substring(IndexIn(expansion, "case BotMcvExpansionMode.CheckResource:"));
			Assert.That(IndexIn(resourceMode, "indice.Knowledge == RegionKnowledge.NotReady"), Is.LessThan(IndexIn(resourceMode, "indice.TryGetAnchor(out var anchor)")));
			Assert.That(Regex.IsMatch(resourceMode, @"if \(cr_suitablespot == null\)\s*return RankUnknownRegions\(mcv, mobile, indiceSideLengthSquare\);"), Is.True);

			// The random stream of the known ranking is untouched: still exactly one draw there.
			Assert.That(Regex.Matches(resourceMode, @"random\.Next\(2\)").Count, Is.EqualTo(1));
		}

		// ---- C4: the capture backlog is visible ------------------------------------------------------------------------------

		[Test]
		public void ThePeakDepthOfTheCaptureQueueIsCountedSoABacklogShowsInTheStats()
		{
			var source = Source(ResourceMapSource);
			var handler = Block(source, "void OnShroudChanged(PPos puv)");
			Assert.That(handler, Does.Contain("stats.PeakQueueDepth"));
			Assert.That(IndexIn(handler, "captureQueue.TryEnqueue(region)"), Is.LessThan(IndexIn(handler, "captureQueue.Count > stats.PeakQueueDepth")));
			Assert.That(handler, Does.Not.Contain("for ("), "the handler stays O(1)");

			// The window starts at the backlog it inherits, so a deep queue shows even in a tick without new events.
			Assert.That(Block(source, "void IBotTick.BotTick(IBot bot)"), Does.Contain("stats.PeakQueueDepth = captureQueue?.Count ?? 0;"));
			Assert.That(new ObservationStats().PeakQueueDepth, Is.Zero);
		}

		// ---- C5 (Orchestrator ruling, R1): a bot's game that starts on the lobby's explored-map option remembers every cell as seen at the start, seeded at load --------------

		[Test]
		public void AnExploredMapStartGivesTheRankingAFreshHumanViewWouldAllow()
		{
			// A 40 x 20 map, a field of 12 cells at x 5..7, y 4..7, all explored at the start but NOT visible (fog on).
			bool Field(int x, int y) => x >= 5 && x <= 7 && y >= 4 && y <= 7;
			var memory = new RegionObservationMemory(40, 20);
			var written = memory.Seed((x, y) => true, Field);
			Assert.That(written, Is.EqualTo(40 * 20));

			// The remembered content equals the live content for every cell, so a region counts exactly the resource a human would see.
			var counted = 0;
			for (var y = 0; y < 20; y++)
				for (var x = 0; x < 40; x++)
				{
					Assert.That(memory.IsObserved(x, y), Is.True);
					Assert.That(memory.HadResource(x, y), Is.EqualTo(Field(x, y)), $"cell {x},{y}");
					if (memory.HadResource(x, y))
						counted++;
				}

			Assert.That(counted, Is.EqualTo(12));

			// Every region of the scan then reads Partial at worst (observed, never seen visible yet), never NotReady.
			Assert.That(ResourceRegionMath.ClassifyCoverage(40 * 20, 40 * 20, 90, int.MaxValue, 1500), Is.EqualTo(RegionKnowledge.Partial));
		}

		[Test]
		public void ALaterDepletionUnderFogDoesNotChangeTheMemoryUntilItIsSeen()
		{
			var field = new HashSet<(int X, int Y)> { (5, 5), (6, 5), (7, 5) };
			var memory = new RegionObservationMemory(20, 20);
			memory.Seed((x, y) => true, (x, y) => field.Contains((x, y)));

			// The enemy harvests (6, 5) out while it is fogged: the live content changes, the memory does not.
			field.Remove((6, 5));
			Assert.That(memory.HadResource(6, 5), Is.True, "still what was last seen");

			// Seen again: the memory follows what was seen, and only for that cell. An empty cell disproves its own location, not the field.
			memory.Observe(6, 5, field.Contains((6, 5)));
			Assert.That(memory.HadResource(6, 5), Is.False);
			Assert.That(memory.HadResource(5, 5), Is.True);
			Assert.That(memory.HadResource(7, 5), Is.True);
		}

		[Test]
		public void AnUnexploredMapStartKeepsEveryCellUnknown()
		{
			var memory = new RegionObservationMemory(20, 20);
			var read = 0;
			var written = memory.Seed((x, y) => false, (x, y) => { read++; return true; });
			Assert.That(written, Is.Zero);
			Assert.That(read, Is.Zero, "a cell that is not known is never even read");
			for (var y = 0; y < 20; y++)
				for (var x = 0; x < 20; x++)
				{
					Assert.That(memory.IsObserved(x, y), Is.False);
					Assert.That(memory.HadResource(x, y), Is.False);
				}
		}

		[Test]
		public void OnlyTheExploredPartOfAPartlyExploredMapIsWritten()
		{
			var memory = new RegionObservationMemory(20, 10);
			var written = memory.Seed((x, y) => x < 8, (x, y) => y == 3);
			Assert.That(written, Is.EqualTo(8 * 10));
			Assert.That(memory.IsObserved(7, 3), Is.True);
			Assert.That(memory.HadResource(7, 3), Is.True);
			Assert.That(memory.IsObserved(8, 3), Is.False, "outside the explored part: unknown, not empty");
		}

		[Test]
		public void TheSeedRunsAtLoadFromTheLobbyOptionWithNoDelayAndNoShroudRead()
		{
			var source = Source(ResourceMapSource);

			// No delay, no pending flag, no second tick that could fall outside the first ticks of a staggered seat.
			Assert.That(source, Does.Not.Contain("SeedDelayTicks"));
			Assert.That(source, Does.Not.Contain("seedPending"));
			Assert.That(source, Does.Not.Contain("seedTick"));

			// Load time (PERF rule): the module is an IWorldLoaded (the player actor's run after the world actor's, where the resource layer fills),
			// and the seed is called from there and nowhere else.
			Assert.That(source, Does.Contain("INotifyActorDisposing, IWorldLoaded"));
			Assert.That(Regex.Matches(source, @"\bSeedFromExploredOption\(").Count, Is.EqualTo(2), "the definition and the one call at load");
			var load = Block(source, "void IWorldLoaded.WorldLoaded(World w, WorldRenderer wr)");
			Assert.That(load, Does.Contain("if (!player.IsBot || w.IsLoadingGameSave || !player.Shroud.ExploreMapEnabled)"), "a human, a loaded game and a start without the option never seed");
			Assert.That(IndexIn(load, "resourceLayer == null"), Is.LessThan(IndexIn(load, "EnsureMemory();")));
			Assert.That(IndexIn(load, "EnsureMemory();"), Is.LessThan(IndexIn(load, "SeedFromExploredOption();")));

			// The first tick no longer seeds and never reads the option: it builds the grid, applies saved bits (a loaded game only) and does the one refresh.
			var tick = Block(source, "void IBotTick.BotTick(IBot bot)");
			Assert.That(tick, Does.Not.Contain("SeedFromExploredOption"));
			Assert.That(tick, Does.Not.Contain("ExploreMapEnabled"));
			Assert.That(tick, Does.Contain("ApplySavedObservation();"));
			Assert.That(Regex.Matches(tick, @"\bRefreshAllRegions\(").Count, Is.EqualTo(1), "one full refresh, in the first tick, as before");
			Assert.That(IndexIn(tick, "RefreshAllRegions();"), Is.LessThan(IndexIn(tick, "firstTick = false;")));

			// The seed reads the lobby option's effect only: the live resource layer. It never reads the shroud's resolved state (written only on
			// the shroud's own throttled ticks), a render player, or an actor.
			var seed = Block(source, "void SeedFromExploredOption()");
			Assert.That(seed, Does.Contain("(x, y) => true,"));
			Assert.That(seed, Does.Not.Contain("IsExplored"));
			Assert.That(seed, Does.Not.Contain("IsVisible"));
			Assert.That(seed, Does.Not.Contain("shroud"));
			Assert.That(seed, Does.Not.Contain("FindActorsInCircle"));
			Assert.That(seed, Does.Not.Contain("FrozenActor"));
		}

		// ---- S19-R3: fog off is not explored. S19-R4: a short sighting is counted, never invented ---------------------------------

		[Test]
		public void FogOffNeverRevealsAnUnexploredCellInAllFourFogByExploredCombinations()
		{
			// The engine's Shroud: IsVisible = !FogEnabled || resolved Visible; IsExplored = resolved above Shroud. With the lobby's explored-map option every
			// cell is explored; without it only cells the player's sight has revealed are. A cell in sight is always explored.
			static bool Visible(bool fogOn, bool inSight) => !fogOn || inSight;

			foreach (var fogOn in new[] { true, false })
				foreach (var exploredOption in new[] { true, false })
					foreach (var revealed in new[] { true, false })
						foreach (var inSight in new[] { true, false })
						{
							var explored = exploredOption || revealed || inSight;
							var seen = ResourceRegionMath.IsSeen(Visible(fogOn, inSight), explored);
							Assert.That(seen, Is.EqualTo(fogOn ? inSight : explored), $"fog on {fogOn}, explored option {exploredOption}, revealed {revealed}, in sight {inSight}");
					}

			// The R3 case itself: fog off, no explored option, a cell nobody has revealed. Visible alone said yes; seen says no.
			Assert.That(Visible(false, false), Is.True);
			Assert.That(ResourceRegionMath.IsSeen(Visible(false, false), false), Is.False);
			// Fog off with the explored option: everything is seen. Fog on: only what is in sight.
			Assert.That(ResourceRegionMath.IsSeen(Visible(false, false), true), Is.True);
			Assert.That(ResourceRegionMath.IsSeen(Visible(true, false), true), Is.False);
			Assert.That(ResourceRegionMath.IsSeen(Visible(true, true), true), Is.True);
		}

		// The fifth state of the matrix (S19 note N1, Fable): the player's shroud is DISABLED (an observer, a defeated player, shroud switched off). The engine
		// then answers "in the map" for both questions, whatever the lobby's fog and explored options say.
		[Test]
		public void ADisabledShroudSeesEveryCellOfTheMapAndNothingOutsideItWhateverTheLobbyOptionsSay()
		{
			// The engine's own text, so the model below cannot drift from it.
			var shroud = Source("OpenRA.Game/Traits/Player/Shroud.cs");
			Assert.That(shroud, Does.Contain("public bool FogEnabled => !Disabled && fogEnabled;"));
			var explored = Block(shroud, "public bool IsExplored(PPos puv)");
			Assert.That(IndexIn(explored, "if (Disabled)"), Is.LessThan(IndexIn(explored, "resolvedType")));
			Assert.That(explored, Does.Contain("return map.Contains(puv);"));
			var visible = Block(shroud, "public bool IsVisible(PPos puv)");
			Assert.That(IndexIn(visible, "if (!FogEnabled)"), Is.LessThan(IndexIn(visible, "resolvedType")));
			Assert.That(visible, Does.Contain("return map.Contains(puv);"));

			static (bool Visible, bool Explored) DisabledShroud(bool insideMap) => (insideMap, insideMap);

			foreach (var fogOption in new[] { true, false })
				foreach (var exploredOption in new[] { true, false })
					foreach (var insideMap in new[] { true, false })
					{
						var (isVisible, isExplored) = DisabledShroud(insideMap);
						Assert.That(ResourceRegionMath.IsSeen(isVisible, isExplored), Is.EqualTo(insideMap),
							$"disabled shroud, lobby fog {fogOption}, explored option {exploredOption}, inside the map {insideMap}");
					}

			// The case that differs from the enabled shroud: fog off and nothing explored hides an unrevealed cell (the R3 case); a disabled shroud shows it.
			Assert.That(ResourceRegionMath.IsSeen(true, false), Is.False, "enabled shroud, fog off, cell not explored");
			Assert.That(ResourceRegionMath.IsSeen(DisabledShroud(true).Visible, DisabledShroud(true).Explored), Is.True, "disabled shroud, same lobby options");

			// Through the real ingest: a cell inside the map is read live and remembered; a position outside the map is never read.
			var cells = new bool[PairWidth * PairHeight];
			cells[1 * PairWidth + 1] = true;
			var reader = new GridReader(cells);
			var memory = new RegionObservationMemory(PairWidth, PairHeight);
			var inside = DisabledShroud(true);
			Assert.That(ObservationIngest.ObserveSeen(memory, reader, 1, 1, inside.Visible, inside.Explored), Is.True);
			Assert.That(memory.IsObserved(1, 1) && memory.HadResource(1, 1), Is.True);
			var outside = DisabledShroud(false);
			Assert.That(ObservationIngest.ObserveSeen(memory, reader, 5, 2, outside.Visible, outside.Explored), Is.False);
			Assert.That(reader.Asked, Is.EquivalentTo(new[] { 1 * PairWidth + 1 }), "the position outside the map is never asked about");
		}

		[Test]
		public void EveryReadOfTheShroudInTheModuleGoesThroughInView()
		{
			var source = Source(ResourceMapSource);
			Assert.That(Regex.Matches(source, @"\bInView\(").Count, Is.EqualTo(4), "two definitions, the shroud handler and the visibility sample; the three ingest sites read the fog once, through Fog()");
			Assert.That(Regex.Matches(source, @"\bIsVisible\(").Count, Is.EqualTo(2), "only Fog() and the PPos InView read it");
			Assert.That(Regex.Matches(source, @"\bIsExplored\(").Count, Is.EqualTo(2));
			Assert.That(source, Does.Contain("(bool Visible, bool Explored) Fog(MPos uv) => (player.Shroud.IsVisible(uv), player.Shroud.IsExplored(uv));"));
			Assert.That(source, Does.Contain("ResourceRegionMath.IsSeen(player.Shroud.IsVisible(puv), player.Shroud.IsExplored(puv))"));
			foreach (var marker in new[] { "void OnShroudChanged(PPos puv)", "void SampleVisibility(int now)" })
				Assert.That(Block(source, marker), Does.Contain("InView("), marker);
			foreach (var marker in new[] { "bool UpdateResourceMap(int index)", "void OnResourceCellChanged(CPos cell, string resourceType)", "void CaptureRegion(int index)" })
				Assert.That(Block(source, marker), Does.Contain("Fog("), marker);
		}

		[Test]
		public void AShortSightingIsCountedAsMissedAndNeverInvented()
		{
			Assert.That(new ObservationStats().LostBeforeCapture, Is.Zero);
			var source = Source(ResourceMapSource);
			Assert.That(Block(source, "void OnShroudChanged(PPos puv)"), Does.Contain("queuedInView[region] = true;"));
			var capture = Block(source, "void CaptureRegion(int index)");
			Assert.That(capture, Does.Contain("var queuedWhileInView = queuedInView[index];"));
			Assert.That(capture, Does.Contain("queuedInView[index] = false;"));
			Assert.That(capture, Does.Contain("else if (queuedWhileInView)"));
			Assert.That(capture, Does.Contain("stats.LostBeforeCapture++;"));
			Assert.That(IndexIn(capture, "if (anyVisible)"), Is.LessThan(IndexIn(capture, "else if (queuedWhileInView)")), "a region with a cell in view is a capture, not a miss");
			Assert.That(Regex.Matches(source, @"queuedInView\[").Count, Is.EqualTo(3), "set by the handler, read and cleared by the capture");
			Assert.That(Block(source, "void IBotTick.BotTick(IBot bot)"), Does.Not.Contain("queuedInView["), "the first-tick seed queue is not a sighting");
			// Nothing is read back: the counter only travels through ObservationStats to a DEV reader.
			Assert.That(Regex.Matches(source, @"LostBeforeCapture").Count, Is.EqualTo(2), "the field and the one increment");
		}

		// ---- Fransbot review ruling 2 (F6): an empty cell disproves the location, not the existence of the field ---------------

		[Test]
		public void AnEmptyCellDisprovesItsOwnLocationAndNeverTheFieldAroundIt()
		{
			// Memory is per cell: seeing one remembered resource cell empty clears that cell only; every cell the bot did not look at keeps
			// what it last saw, and a cell it never saw is unknown (not empty).
			var memory = new RegionObservationMemory(20, 20);
			memory.Seed((x, y) => x < 10, (x, y) => x >= 4 && x <= 6 && y == 4);
			memory.Observe(5, 4, false);

			var remembered = 0;
			for (var x = 0; x < 20; x++)
				if (memory.HadResource(x, 4))
					remembered++;

			Assert.That(remembered, Is.EqualTo(2));
			Assert.That(memory.IsObserved(15, 4), Is.False);
			Assert.That(memory.HadResource(15, 4), Is.False);

			// The region's resource count is the sum over its cells, so the field is still there while any cell of it is remembered.
			Assert.That(Regex.IsMatch(Source(ResourceMapSource), @"if \(valuable\)\s*rememberedResourceCells\+\+;"), Is.True);
		}

		[Test]
		public void TheHarvesterLeavesUnknownRegionsOutAndNeverDividesByZero()
		{
			var source = Source(HarvesterSource);
			Assert.That(source, Does.Contain("if (baseIndice.Knowledge == RegionKnowledge.NotReady)"));
			Assert.That(source, Does.Contain("var pathDistanceSquareFactor = resourceMapModule.RegionDistanceSquareFactor;"));
			Assert.That(source, Does.Not.Contain("GetIndiceRowCount()"));
			Assert.That(source, Does.Not.Contain("GetIndiceColumnCount()"));
		}

		// ---- S20-R3: one ingest path, proven by a paired world; S20-R4: the DEV counters; load-stale ---------------------------------

		[Test]
		public void EverySiteThatRecordsAResourceGoesThroughTheOneIngestPath()
		{
			var module = Source(ResourceMapSource);
			Assert.That(Regex.Matches(module, @"memory\.Observe\(").Count, Is.Zero, "the module never writes a cell itself");
			Assert.That(Regex.Matches(module, @"\bGetResource\(").Count, Is.EqualTo(1), "one read of the layer: the cell reader");
			Assert.That(Regex.Matches(module, @"ResourceRegionMath\.IsSeen\(").Count, Is.EqualTo(2), "only the two InView definitions apply the predicate; the ingest applies it itself");
			Assert.That(Regex.Matches(module, @"ObservationIngest\.ReadCell\(").Count, Is.EqualTo(1));
			Assert.That(Regex.Matches(module, @"ObservationIngest\.ObserveSeen\(").Count, Is.EqualTo(1));
			Assert.That(Regex.Matches(module, @"ObservationIngest\.ObserveChange\(").Count, Is.EqualTo(1));
			Assert.That(Block(module, "bool UpdateResourceMap(int index)"), Does.Contain("ObservationIngest.ReadCell("));
			Assert.That(Block(module, "void CaptureRegion(int index)"), Does.Contain("ObservationIngest.ObserveSeen("));
			Assert.That(Block(module, "void OnResourceCellChanged(CPos cell, string resourceType)"), Does.Contain("ObservationIngest.ObserveChange("));

			var ingest = Source(ObservationSource);
			foreach (var marker in new[] { "public static CellRead ReadCell(", "public static bool ObserveSeen(", "public static bool ObserveChange(" })
			{
				var body = Block(ingest, marker);
				Assert.That(IndexIn(body, "ResourceRegionMath.IsSeen(visible, explored)"), Is.LessThan(IndexIn(body, "memory.")), marker);
			}
		}

		// A small world: 3 regions of 4 columns, 4 rows. Columns 8..11 are a field the player never sees.
		const int PairWidth = 12;
		const int PairHeight = 4;

		sealed class GridReader : IValuableCellReader
		{
			readonly bool[] cells;
			public readonly HashSet<int> Asked = new();

			public GridReader(bool[] cells)
			{
				this.cells = cells;
			}

			public bool IsValuable(int x, int y)
			{
				Asked.Add(y * PairWidth + x);
				return cells[y * PairWidth + x];
			}
		}

		// Step 0 looks at columns 0..3, step 1 at 4..7, step 2 at nothing (all fogged), step 3 has the lobby fog OFF (every cell reports visible) with
		// columns 0..7 explored: the hidden field is visible-but-unexplored there, the S19-R3 case.
		static bool PairVisible(int step, int x) => step switch { 0 => x < 4, 1 => x >= 4 && x < 8, 2 => false, _ => true };
		static bool PairExplored(int step, int x) => step == 0 ? x < 4 : x < 8;

		static List<string> PairedRun(bool hiddenFieldPresent, bool leaky, out HashSet<int> asked)
		{
			var cells = new bool[PairWidth * PairHeight];
			cells[1 * PairWidth + 1] = true;
			cells[2 * PairWidth + 5] = true;
			if (hiddenFieldPresent)
			{
				cells[1 * PairWidth + 9] = true;
				cells[2 * PairWidth + 10] = true;
				cells[3 * PairWidth + 8] = true;
			}

			var reader = new GridReader(cells);
			var memory = new RegionObservationMemory(PairWidth, PairHeight);
			var log = new List<string>();

			// The leaky variant is the same path with the fog predicate removed: it proves the test can fail.
			bool Vis(int step, int x) => leaky || PairVisible(step, x);
			bool Exp(int step, int x) => leaky || PairExplored(step, x);

			for (var step = 0; step < 4; step++)
			{
				// Resource-change events: one that gets in view at step 1, one in fog, one in the hidden field (its payload differs between the worlds).
				foreach (var (x, y, valuable) in new[] { (6, 1, true), (2, 2, true), (10, 1, hiddenFieldPresent) })
					ObservationIngest.ObserveChange(memory, x, y, Vis(step, x), Exp(step, x), valuable);

				// Capture drain over every region.
				for (var region = 0; region < 3; region++)
					for (var y = 0; y < PairHeight; y++)
						for (var x = region * 4; x < region * 4 + 4; x++)
							ObservationIngest.ObserveSeen(memory, reader, x, y, Vis(step, x), Exp(step, x));

				// Refresh over every region: the decision the module publishes (counts, centre of the field, knowledge class).
				for (var region = 0; region < 3; region++)
				{
					int observed = 0, live = 0, remembered = 0, count = 0, sumX = 0, sumY = 0;
					for (var y = 0; y < PairHeight; y++)
					{
						for (var x = region * 4; x < region * 4 + 4; x++)
						{
							var read = ObservationIngest.ReadCell(memory, reader, x, y, Vis(step, x), Exp(step, x), out var valuable);
							if (read == CellRead.Live)
							{
								observed++;
								live++;
							}
							else if (read == CellRead.Remembered)
							{
								observed++;
								if (valuable)
									remembered++;
							}

							if (valuable)
							{
								count++;
								sumX += x;
								sumY += y;
							}
						}
					}

					var knowledge = ResourceRegionMath.ClassifyCoverage(observed, 16, 60, live > 0 ? 0 : int.MaxValue, 100);
					log.Add($"step {step} region {region}: observed={observed} live={live} remembered={remembered} resources={count} sum=({sumX},{sumY}) knowledge={knowledge}");
				}
			}

			asked = reader.Asked;
			return log;
		}

		[Test]
		public void HiddenResourcesPresentOrAbsentGiveTheSameDecisionsThroughTheRealIngest()
		{
			var present = PairedRun(true, false, out var askedPresent);
			var absent = PairedRun(false, false, out var askedAbsent);
			Assert.That(present, Is.EqualTo(absent), "what the bot decides never depends on a resource it has not seen");

			// The hidden field (columns 8..11) is never explored, so the layer is never asked about it, not even with the fog OFF (step 3).
			Assert.That(askedPresent.Any(i => i % PairWidth >= 8), Is.False);
			Assert.That(askedAbsent.Any(i => i % PairWidth >= 8), Is.False);

			// The seen part is really read and really remembered: the test is not vacuous.
			Assert.That(present.Any(line => line.StartsWith("step 0 region 0") && line.Contains("observed=16 live=16 remembered=0 resources=1 sum=(1,1)")), Is.True);
			Assert.That(present.Any(line => line.StartsWith("step 2 region 1") && line.Contains("observed=16 live=0 remembered=1 resources=1 sum=(5,2)")), Is.True);
			Assert.That(askedPresent, Does.Contain(1 * PairWidth + 1));
		}

		[Test]
		public void ThePairedWorldTestFailsWhenTheFogPredicateIsRemoved()
		{
			var present = PairedRun(true, true, out var askedPresent);
			var absent = PairedRun(false, true, out _);
			Assert.That(present, Is.Not.EqualTo(absent), "a leaking ingest makes the hidden field change the decisions");
			Assert.That(askedPresent.Any(i => i % PairWidth >= 8), Is.True);
		}

		[Test]
		public void ThePeekShowsTheLongestWaitingRegionWithoutTakingIt()
		{
			var queue = new RegionFlagQueue(4);
			Assert.That(queue.TryPeek(out var none), Is.False);
			Assert.That(none, Is.EqualTo(-1));
			queue.TryEnqueue(2);
			queue.TryEnqueue(0);
			Assert.That(queue.TryPeek(out var head), Is.True);
			Assert.That(head, Is.EqualTo(2));
			Assert.That(queue.Count, Is.EqualTo(2));
			Assert.That(queue.IsFlagged(2), Is.True);
			queue.TryDequeue(out _);
			Assert.That(queue.TryPeek(out head), Is.True);
			Assert.That(head, Is.EqualTo(0));
		}

		[Test]
		public void TheCaptureCountersCoverTheWholeQueuePathAndNothingReadsThemBack()
		{
			var stats = new ObservationStats();
			Assert.That(stats.PeakQueueDepth + stats.LostBeforeCapture + stats.OldestPendingAgeTicks + stats.Coalesced + stats.CellsSampled + stats.BudgetYields, Is.Zero);

			var source = Source(ResourceMapSource);
			var handler = Block(source, "void OnShroudChanged(PPos puv)");
			Assert.That(IndexIn(handler, "captureQueue.IsFlagged(region)"), Is.LessThan(IndexIn(handler, "stats.Coalesced++;")), "an event on a queued region is merged, with no visibility read");
			Assert.That(IndexIn(handler, "queuedTick[region] = world.WorldTick;"), Is.LessThan(IndexIn(handler, "captureQueue.Count > stats.PeakQueueDepth")));

			var tick = Block(source, "void CaptureTick()");
			Assert.That(tick, Does.Contain("var waited = now - queuedTick[region];"));
			Assert.That(tick, Does.Contain("stats.BudgetYields++;"));
			Assert.That(tick, Does.Contain("captureQueue.TryPeek(out var head)"));
			Assert.That(Block(source, "void CaptureRegion(int index)"), Does.Contain("stats.CellsSampled += sampled;"));
			Assert.That(Block(source, "void IBotTick.BotTick(IBot bot)"), Does.Contain("queuedTick[i] = world.WorldTick;"), "the seed queue counts its wait from the first tick");
			Assert.That(Regex.Matches(source, @"queuedTick = new int\[").Count, Is.EqualTo(1));
		}

		[Test]
		public void ObservationsRestoredFromASaveAreAgeUnknownNeverCurrent()
		{
			// A restored cell is observed, but nothing marks its region as seen now: it reads as never seen visible (age unknown, the oldest) and is never Ready.
			var memory = new RegionObservationMemory(8, 8);
			memory.Observe(1, 1, true);
			var (observedBytes, resourceBytes) = memory.ToBytes();
			var loaded = new RegionObservationMemory(8, 8);
			Assert.That(loaded.TryLoad(8, 8, observedBytes, resourceBytes), Is.True);
			Assert.That(loaded.IsObserved(1, 1), Is.True);
			Assert.That(ResourceRegionMath.ClassifyCoverage(64, 64, 60, int.MaxValue, 100), Is.EqualTo(RegionKnowledge.Partial), "full coverage without a live sighting is not Ready");

			var source = Source(ResourceMapSource);
			Assert.That(Block(source, "bool ApplySavedObservation()"), Does.Not.Contain("LastVisibleTick"));
			Assert.That(Regex.Matches(source, @"LastVisibleTick = ").Count, Is.EqualTo(4), "the field, the refresh, the capture and the sample: a load never writes it");
		}
	}
}
