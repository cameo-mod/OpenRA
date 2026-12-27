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
using System.Reflection;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using OpenRA.Mods.Common.Pathfinder;
using OpenRA.Mods.Common.Traits;
using OpenRA.Primitives;
using OpenRA.Support;
using OpenRA.Traits;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class LocomotorLayerTest
	{
		const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
		const byte Layer = CustomMovementLayerType.Subterranean;

		sealed class CustomLayer(bool enabled) : ICustomMovementLayer
		{
			public byte Index => Layer;
			public bool InteractsWithDefaultLayer => false;
			public bool ReturnToGroundLayerOnIdle => false;
			public bool EnabledForLocomotor(LocomotorInfo li) => enabled;
			public short EntryMovementCost(LocomotorInfo li, CPos cell) => 1;
			public short ExitMovementCost(LocomotorInfo li, CPos cell) => 1;
			public byte GetTerrainIndex(CPos cell) => 0;
			public WPos CenterOfCell(CPos cell) => WPos.Zero;
		}

		sealed class Blocker(CPos cell) : IOccupySpace
		{
			public CPos TopLeft => cell;
			public WPos CenterPosition => WPos.Zero;
			public (CPos, SubCell)[] OccupiedCells() => [(cell, SubCell.FullCell)];
		}

		static void Set(object target, string name, object value) => target.GetType().GetField(name, Fields).SetValue(target, value);

		internal static (Actor, ActorMap, Locomotor) CreateWorld(bool enabled = false, int width = 1, int height = 1)
		{
			var (mobile, actor) = MovementSpeedTest.Ground(125, 100);
			var map = actor.World.Map;
			var size = new Size(width, height);
			map.Bounds = new Rectangle(0, 0, width, height);
			typeof(Map).GetProperty(nameof(Map.MapSize)).SetValue(map, size);
			typeof(Map).GetProperty(nameof(Map.AllCells)).SetValue(map, new CellRegion(map.Grid.Type, CPos.Zero, new CPos(width - 1, height - 1)));
			typeof(Map).GetProperty(nameof(Map.Tiles)).SetValue(map, new CellLayer<TerrainTile>(map));
			typeof(Map).GetProperty(nameof(Map.CustomTerrain)).SetValue(map, new CellLayer<byte>(map));
			Set(map, "cachedTerrainIndexes", new CellLayer<short>(map));

			var actors = ActorMapTriggerLifecycleTest.EmptyMap();
			Set(actors, "map", map);
			var type = typeof(ActorMap).GetField("influence", Fields).FieldType.GetElementType();
			var influence = Array.CreateInstance(type, Layer + 1);
			influence.SetValue(Activator.CreateInstance(type, map), 0);
			influence.SetValue(Activator.CreateInstance(type, map), Layer);
			Set(actors, "influence", influence);
			actors.CustomMovementLayers = [null, null, new CustomLayer(enabled)];
			typeof(World).GetProperty(nameof(World.ActorMap)).SetValue(actor.World, actors);
			Set(actor, "crushables", Array.Empty<ICrushable>());

			var locomotor = mobile.Locomotor;
			var speeds = new Dictionary<string, LocomotorInfo.TerrainInfo> { ["Ground"] = new(100, 1) };
			Set(mobile.Info.LocomotorInfo, nameof(LocomotorInfo.TerrainSpeeds), speeds.ToFrozenDictionary());
			Set(locomotor, nameof(Locomotor.Info), mobile.Info.LocomotorInfo);
			Set(locomotor, "dirtyCells", new HashSet<CPos>());
			locomotor.WorldLoaded(actor.World, null);
			return (actor, actors, locomotor);
		}

		[TestCase(false)]
		[TestCase(true)]
		public void FirstCustomLayerReadIncludesEarlierChanges(bool readFromEvent)
		{
			var (actor, actors, locomotor) = CreateWorld();
			var cell = new CPos(0, 0, Layer);
			var space = new Blocker(cell);
			Set(actor, "<OccupiesSpace>k__BackingField", space);
			short Check(CPos c) => locomotor.MovementCostToEnterCell(null, c, BlockedByActor.All, null);
			var cost = locomotor.MovementCostForCell(cell);
			Assert.That(cost, Is.Not.EqualTo(PathGraph.MovementCostForUnreachableCell));
			short observed = 0;
			if (readFromEvent)
				actors.CellUpdated += c => observed = Check(c);

			actors.AddInfluence(actor, space);
			Assert.That(locomotor.MovementCostToEnterCell(null, cell, BlockedByActor.None, null), Is.EqualTo(cost));
			Assert.That(readFromEvent ? observed : Check(cell), Is.EqualTo(PathGraph.MovementCostForUnreachableCell));
			Assert.That(Check(CPos.Zero), Is.EqualTo(cost));
			actors.RemoveInfluence(actor, space);
			Assert.That(readFromEvent ? observed : Check(cell), Is.EqualTo(cost));
			Assert.That(Check(cell), Is.EqualTo(cost));
		}

		[TestCase(false)]
		[TestCase(true)]
		public void GraphPreparesOnlyEnabledLayers(bool enabled)
		{
			var (actor, actors, locomotor) = CreateWorld(enabled);
			var cache = (Array)typeof(Locomotor).GetField("blockingCache", Fields).GetValue(locomotor);
			Assert.That(cache.GetValue(Layer), Is.Null);
			_ = new HierarchicalPathFinder(actor.World, locomotor, actors, BlockedByActor.Immovable);
			Assert.That(cache.GetValue(Layer) != null, Is.EqualTo(enabled));

			var cell = new CPos(0, 0, Layer);
			Assert.That(locomotor.CanStayInCell(cell), Is.True);
			Assert.That(cache.GetValue(Layer), Is.Not.Null);
		}

		sealed class CustomMap() : ActorMap(null, null), IActorMap
		{
			public Actor Blocker;
			public int Disposals;

			IEnumerable<Actor> IActorMap.GetActorsAt(CPos cell)
			{
				try
				{
					yield return Blocker;
					Assert.Fail("Expected the pathfinder to stop at the first blocker.");
				}
				finally
				{
					Disposals++;
				}
			}
		}

		[Test]
		public void PathfinderUsesAndDisposesTheCustomMapIterator()
		{
			var (actor, actors, locomotor) = CreateWorld();
			var pathfinder = new HierarchicalPathFinder(actor.World, locomotor, actors, BlockedByActor.Immovable);
			var custom = (CustomMap)RuntimeHelpers.GetUninitializedObject(typeof(CustomMap));
			custom.Blocker = actor;
			Set(pathfinder, "actorMap", custom);
			var space = new Blocker(CPos.Zero);
			Set(actor, "<OccupiesSpace>k__BackingField", space);
			actors.UpdateOccupiedCells(space);
			Assert.That(custom.Disposals, Is.EqualTo(1));
		}

		sealed class OnRead(Action read) : ICrushable
		{
			bool ICrushable.CrushableBy(Actor self, Actor crusher, BitSet<CrushClass> classes) => false;

			LongBitSet<PlayerBitMask> ICrushable.CrushableBy(Actor self, BitSet<CrushClass> classes)
			{
				read();
				return default;
			}
		}

		[Test]
		public void BlockerChangesAreIndependentAcrossWordsRowsAndLayers()
		{
			var (actor, actors, locomotor) = CreateWorld(width: 65, height: 3);
			var cells = new[]
			{
				new CPos(31, 0), new CPos(32, 0), new CPos(63, 0), new CPos(64, 0),
				new CPos(0, 1), new CPos(64, 2), new CPos(0, 1, Layer), new CPos(64, 2, Layer)
			};

			var blockers = new List<(Actor Actor, Blocker Space)>();
			foreach (var cell in cells)
			{
				var unit = new Actor(actor.World, null, new TypeDictionary());
				var space = new Blocker(cell);
				Set(unit, "<OccupiesSpace>k__BackingField", space);
				Set(unit, "crushables", Array.Empty<ICrushable>());
				actors.AddInfluence(unit, space);
				blockers.Add((unit, space));
			}

			short Cost(CPos c) => locomotor.MovementCostToEnterCell(null, c, BlockedByActor.All, null);
			foreach (var cell in cells)
				Assert.That(Cost(cell), Is.EqualTo(PathGraph.MovementCostForUnreachableCell));

			for (var i = 0; i < blockers.Count; i += 2)
				actors.RemoveInfluence(blockers[i].Actor, blockers[i].Space);

			for (var i = 0; i < cells.Length; i++)
			{
				var expected = i % 2 == 0 ? locomotor.MovementCostForCell(cells[i]) : PathGraph.MovementCostForUnreachableCell;
				Assert.That(Cost(cells[i]), Is.EqualTo(expected));
			}
		}

		[Test]
		public void OutOfGridNotificationsDoNotInvalidateTheNextRow()
		{
			var (actor, actors, locomotor) = CreateWorld(width: 65, height: 2);
			var pos = new CPos(0, 1);
			var space = new Blocker(pos);
			var reads = 0;
			Set(actor, "<OccupiesSpace>k__BackingField", space);
			Set(actor, "crushables", new ICrushable[] { new OnRead(() => reads++) });
			actors.AddInfluence(actor, space);
			locomotor.CanStayInCell(pos);
			actors.UpdateOccupiedCells(new Blocker(new CPos(65, 0)));
			actors.UpdateOccupiedCells(new Blocker(new CPos(-1, 1)));
			actors.UpdateOccupiedCells(new Blocker(new CPos(0, 2)));
			actors.UpdateOccupiedCells(new Blocker(new CPos(0, 1, byte.MaxValue)));
			locomotor.CanStayInCell(pos);
			Assert.That(reads, Is.EqualTo(1));
		}

		[Test]
		public void OutOfGridReadDoesNotConsumeANeighboringCellsUpdate()
		{
			var (actor, actors, locomotor) = CreateWorld(width: 65, height: 2);
			var actual = new CPos(0, 1);
			var space = new Blocker(actual);
			var reads = 0;
			Set(actor, "<OccupiesSpace>k__BackingField", space);
			Set(actor, "crushables", new ICrushable[] { new OnRead(() => reads++) });
			actors.AddInfluence(actor, space);

			// Flat map bounds can change independently of the backing grid. These
			// addresses alias in CellLayer but must have separate invalidations.
			actor.World.Map.Bounds = new Rectangle(0, 0, 66, 2);
			var alias = new CPos(65, 0);
			Assert.That(actor.World.Map.Contains(alias), Is.True);
			locomotor.CanStayInCell(alias);
			Assert.That(reads, Is.Zero);
			locomotor.CanStayInCell(actual);
			Assert.That(reads, Is.EqualTo(1));
		}

		[Test]
		public void ChangesRaisedDuringAFailedRefreshRemainPending()
		{
			var (actor, actors, locomotor) = CreateWorld();
			var space = new Blocker(CPos.Zero);
			var reads = 0;
			Set(actor, "<OccupiesSpace>k__BackingField", space);
			Set(actor, "crushables", new ICrushable[]
			{
				new OnRead(() =>
				{
					if (++reads == 1)
					{
						actors.UpdateOccupiedCells(space);
						throw new InvalidOperationException();
					}
				})
			});

			actors.AddInfluence(actor, space);
			actors.UpdateOccupiedCells(space);
			Assert.Throws<InvalidOperationException>(() => locomotor.CanStayInCell(CPos.Zero));
			locomotor.CanStayInCell(CPos.Zero);
			locomotor.CanStayInCell(CPos.Zero);
			Assert.That(reads, Is.EqualTo(2));
		}

		[Test]
		public void ScanKeepsTheNextOccupantIfACallbackRemovesIt()
		{
			var (first, actors, locomotor) = CreateWorld();
			var last = new Actor(first.World, null, new TypeDictionary());
			var space = new Blocker(CPos.Zero);
			var visits = new List<Actor>();
			Set(first, "crushables", new ICrushable[] { new OnRead(() => visits.Add(first)) });
			Set(last, "crushables", new ICrushable[]
			{
				new OnRead(() =>
				{
					visits.Add(last);
					if (visits.Count == 1)
						actors.RemoveInfluence(first, space);
				})
			});

			foreach (var actor in new[] { first, last })
			{
				Set(actor, "<OccupiesSpace>k__BackingField", space);
				actors.AddInfluence(actor, space);
			}

			locomotor.CanStayInCell(CPos.Zero);
			locomotor.CanStayInCell(CPos.Zero);
			Assert.That(visits, Is.EqualTo(new[] { last, first, last }));
		}
	}
}
