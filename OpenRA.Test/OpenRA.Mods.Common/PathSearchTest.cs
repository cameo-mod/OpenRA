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
using System.Linq;
using System.Reflection;
using NUnit.Framework;
using OpenRA.Mods.Common.Pathfinder;
using OpenRA.Mods.Common.Traits;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class PathSearchTest
	{
		// A 128 x 64 layer tracks up to 512 writes before switching to a full clear.
		[TestCase(0)]
		[TestCase(1)]
		[TestCase(511)]
		[TestCase(512)]
		[TestCase(513)]
		[TestCase(8192)]
		public void ReusedLayerContainsNoPreviousSearchState(int writes)
		{
			var (actor, _, locomotor) = LocomotorLayerTest.CreateWorld(width: 128, height: 64);
			PathSearch Empty() => PathSearch.ToTargetCell(actor.World, locomotor, actor, [],
				CPos.Zero, BlockedByActor.None, 100);

			var state = new CellInfo(CellStatus.Closed, 17, 23, new CPos(1, 1));
			using (var first = Empty())
			{
				Assert.Throws<IndexOutOfRangeException>(() => first.Graph[new CPos(0, -1)] = state);
				for (var i = 0; i < writes; i++)
					first.Graph[new CPos(i % 128, i / 128)] = state;
			}

			using (var second = Empty())
			{
				foreach (var cell in actor.World.Map.AllCells)
					if (second.Graph[cell].Status != CellStatus.Unvisited)
						Assert.Fail($"Stale cell {cell} after {writes} writes.");

				// The next search must track changes again after either kind of clear.
				second.Graph[CPos.Zero] = state;
				second.Graph[CPos.Zero] = state;
			}

			using var third = Empty();
			Assert.That(third.Graph[CPos.Zero], Is.EqualTo(default(CellInfo)));
		}

		[Test]
		public void ReusedRectangleClearsAliasedWrites()
		{
			var (actor, _, locomotor) = LocomotorLayerTest.CreateWorld(width: 64, height: 64);
			PathSearch Empty() => PathSearch.ToTargetCell(actor.World, locomotor, actor, [],
				CPos.Zero, BlockedByActor.None, 100);

			// Rectangular cell layers index linearly, so these positions address the same slot.
			var slot = new CPos(0, 1);
			using (var first = Empty())
			{
				first.Graph[new CPos(64, 0)] = new CellInfo(CellStatus.Open, 1, 2, CPos.Zero);
				Assert.That(first.Graph[slot].Status, Is.EqualTo(CellStatus.Open));
			}

			using var second = Empty();
			Assert.That(second.Graph[slot].Status, Is.EqualTo(CellStatus.Unvisited));
		}

		[Test]
		public void OverlappingSearchesKeepTheirOwnGroundAndCustomLayers()
		{
			var (actor, _, locomotor) = LocomotorLayerTest.CreateWorld(true, 128, 64);
			PathSearch Empty() => PathSearch.ToTargetCell(actor.World, locomotor, actor, [],
				CPos.Zero, BlockedByActor.None, 100);

			var other = new CPos(2, 1, CustomMovementLayerType.Subterranean);
			var state = new CellInfo(CellStatus.Open, 31, 37, CPos.Zero);
			using var outer = Empty();
			outer.Graph[CPos.Zero] = state;
			using (var inner = Empty())
			{
				Assert.That(inner.Graph[CPos.Zero].Status, Is.EqualTo(CellStatus.Unvisited));
				inner.Graph[other] = state;
				inner.Graph[CPos.Zero] = state;
			}

			using var next = Empty();
			Assert.That(next.Graph[other].Status, Is.EqualTo(CellStatus.Unvisited));
			Assert.That(next.Graph[CPos.Zero].Status, Is.EqualTo(CellStatus.Unvisited));
			Assert.That(outer.Graph[CPos.Zero], Is.EqualTo(state));
			Assert.That(outer.Graph[other].Status, Is.EqualTo(CellStatus.Unvisited));
		}

		[Test]
		public void RepeatedHeuristicLookupsForAClosedNodeDoNotAllocate()
		{
			var (actor, actors, locomotor) = LocomotorLayerTest.CreateWorld(width: 30, height: 10);
			var finder = new HierarchicalPathFinder(actor.World, locomotor, actors, BlockedByActor.None);
			var graph = finder.GetOverlayData().AbstractGraph;
			var source = graph.Keys.First();
			var target = graph[source][0].Destination;
			using var search = PathSearch.ToTargetCellOverGraph(c => graph[c], locomotor, source, target);
			var heuristic = typeof(HierarchicalPathFinder).GetMethod("Heuristic", BindingFlags.Instance | BindingFlags.NonPublic);
			var estimate = (Func<CPos, bool, int>)heuristic.Invoke(finder, [search, graph.Count, null, null]);

			// The initial estimate expands the abstract search and populates the cost lookup.
			var expected = estimate(target, true);
			Assert.That(search.Graph[target].Status, Is.EqualTo(CellStatus.Closed));
			var start = GC.GetAllocatedBytesForCurrentThread();
			var total = 0;
			for (var i = 0; i < 256; i++)
				total += estimate(target, true);

			var bytes = GC.GetAllocatedBytesForCurrentThread() - start;
			Assert.That(total, Is.EqualTo(256 * expected));
			Assert.That(bytes, Is.Zero);
		}

		[TestCase(true)]
		[TestCase(false)]
		public void TraversalDoesNotAllocatePerCellInACorridor(bool useGrid)
		{
			var (actor, _, locomotor) = LocomotorLayerTest.CreateWorld(width: 128);
			var grid = useGrid ? new Grid(CPos.Zero, new CPos(128, 1), true) : (Grid?)null;
			long Measure(int x)
			{
				using var search = PathSearch.ToTargetCell(actor.World, locomotor, actor,
					[CPos.Zero], new CPos(x, 0), BlockedByActor.None, 100, grid: grid);
				var start = GC.GetAllocatedBytesForCurrentThread();
				var reached = search.ExpandToTarget();
				var bytes = GC.GetAllocatedBytesForCurrentThread() - start;
				Assert.That(reached, Is.True);
				return bytes;
			}

			// No branches means the queue and neighbor list need the same capacity at both distances.
			Measure(127);
			var shortPath = Measure(4);
			Assert.That(Measure(127), Is.LessThanOrEqualTo(shortPath));
		}

		[Test]
		public void PublicConnectionsRemainIndependentAcrossTraversals()
		{
			var (actor, _, locomotor) = LocomotorLayerTest.CreateWorld(true, 5, 5);
			var source = new CPos(2, 2);
			using var search = PathSearch.ToTargetCellByPredicate(actor.World, locomotor, actor,
				[source], c => c == new CPos(1, 1), BlockedByActor.None);
			var first = search.Graph.GetConnections(source, search.TargetPredicate);
			var copy = first.ToArray();
			Assert.That(first, Has.Count.EqualTo(9));
			Assert.That(search.ExpandToTarget(), Is.True);
			var second = search.Graph.GetConnections(source, search.TargetPredicate);
			search.ExpandAll();
			Assert.That(second, Is.Not.SameAs(first));
			Assert.That(first, Is.EqualTo(copy));
		}

		sealed class Recorder(Action<CPos> next) : PathSearch.IRecorder
		{
			public void Add(CPos source, CPos destination, int costSoFar, int estimatedRemainingCost) => next(source);
		}

		[Test]
		public void NestedExpansionKeepsOuterNeighborList()
		{
			var (actor, _, locomotor) = LocomotorLayerTest.CreateWorld(width: 5, height: 5);
			var start = new CPos(2, 2);
			PathSearch current = null;
			var nested = false;
			var recorder = new Recorder(source =>
			{
				if (nested || source == start)
					return;

				nested = true;
				Assert.That(current.ExpandToTarget(), Is.True);
			});

			using var search = PathSearch.ToTargetCellByPredicate(actor.World, locomotor, actor,
				[start], _ => true, BlockedByActor.None, recorder: recorder);
			current = search;
			search.ExpandAll();
			Assert.That(nested, Is.True);
			Assert.That(search.Graph[CPos.Zero].Status, Is.EqualTo(CellStatus.Closed));
		}

		[TestCase(true)]
		[TestCase(false)]
		public void BidirectionalSearchPreservesCallerOwnedSparseEdges(bool sparseFirst)
		{
			const int Length = 12;
			var (actor, _, locomotor) = LocomotorLayerTest.CreateWorld(width: Length);
			var end = new CPos(Length - 1, 0);
			var edges = new List<GraphConnection>[Length];
			edges[0] = [];
			for (var x = 1; x < Length; x++)
				edges[x] = [new GraphConnection(new CPos(x - 1, 0), 1)];

			using var sparse = PathSearch.ToTargetCellOverGraph(c => edges[c.X], locomotor, end, CPos.Zero);
			using var dense = PathSearch.ToTargetCell(actor.World, locomotor, actor, [CPos.Zero], end, BlockedByActor.None, 100);
			var path = sparseFirst ? PathSearch.FindBidiPath(sparse, dense) : PathSearch.FindBidiPath(dense, sparse);
			Assert.That(path, Has.Count.EqualTo(Length));
			for (var x = 1; x < Length; x++)
			{
				Assert.That(edges[x], Has.Count.EqualTo(1));
				Assert.That(edges[x][0].Destination, Is.EqualTo(new CPos(x - 1, 0)));
			}
		}
	}
}
