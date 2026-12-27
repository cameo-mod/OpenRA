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
using System.Runtime.CompilerServices;
using NUnit.Framework;
using OpenRA.Mods.Common.Activities;
using OpenRA.Mods.Common.Traits;
using OpenRA.Mods.Common.Traits.Radar;
using OpenRA.Primitives;
using OpenRA.Support;
using OpenRA.Traits;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class CellMovementTest
	{
		const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

		static void Set(object self, string name, object value) => self.GetType().GetField(name, Fields).SetValue(self, value);

		sealed class CustomMobile(ActorInitializer init, MobileInfo info) : Mobile(init, info), IOccupySpace
		{
			public int Reads;

			(CPos Cell, SubCell SubCell)[] IOccupySpace.OccupiedCells()
			{
				Reads++;
				return [(new CPos(5, 4), SubCell.FullCell), (CPos.Zero, SubCell.FullCell), (new CPos(5, 4), SubCell.FullCell)];
			}
		}

		static CPos[] RadarCells(Actor actor, IOccupySpace space, bool useLocation = false)
		{
			typeof(Actor).GetProperty(nameof(Actor.Owner)).SetValue(actor, RuntimeHelpers.GetUninitializedObject(typeof(Player)));
			Set(actor, "<OccupiesSpace>k__BackingField", space);
			var info = new AppearsOnRadarInfo();
			Set(info, nameof(AppearsOnRadarInfo.UseLocation), useLocation);
			var radar = new AppearsOnRadar(info);
			var output = new List<(CPos Cell, Color Color)>();
			radar.PopulateRadarSignatureCells(actor, output);
			return output.Select(c => c.Cell).ToArray();
		}

		[TestCase(false, 1, 2, 0)]
		[TestCase(true, 1, 2, 0)]
		[TestCase(false, 2, 3, 0)]
		[TestCase(true, 2, 3, 0)]
		[TestCase(false, 1, 2, 1)]
		[TestCase(true, 1, 2, 1)]
		public void RadarFollowsTheMobileFootprintInOrder(bool shares, int x, int y, int layer)
		{
			var (mobile, actor) = MovementSpeedTest.Ground(125, 100);
			Set(mobile.Info.LocomotorInfo, nameof(LocomotorInfo.SharesCell), shares);
			Set(mobile, "notifyCustomLayerChanged", Array.Empty<INotifyCustomLayerChanged>());
			mobile.SetLocation(new CPos(1, 2), SubCell.First, new CPos(x, y, (byte)layer), (SubCell)2);
			Assert.That(RadarCells(actor, mobile), Is.EqualTo(mobile.OccupiedCells().Select(c => c.Item1)));
		}

		[Test]
		public void LocationOnlyRadarSkipsTheMovingFootprint()
		{
			var (mobile, actor) = MovementSpeedTest.Ground(125, 100);
			var to = new CPos(2, 3);
			mobile.SetLocation(new CPos(1, 2), SubCell.FullCell, to, SubCell.FullCell);
			Assert.That(RadarCells(actor, mobile, true), Is.EqualTo(new[] { to }));
		}

		[Test]
		public void RadarUsesTheCustomOccupancyOfAMobileSubclass()
		{
			var (mobile, actor) = MovementSpeedTest.Ground(125, 100);
			var custom = new CustomMobile(new ActorInitializer(actor, new TypeDictionary()), mobile.Info);
			Assert.That(RadarCells(actor, custom), Is.EqualTo(new[] { new CPos(5, 4), CPos.Zero, new CPos(5, 4) }));
			Assert.That(custom.Reads, Is.EqualTo(1));
		}

		sealed class Occupant(SubCell sub, int height) : IOccupySpace
		{
			public WPos CenterPosition => new WPos(512, 512, height);
			public CPos TopLeft => CPos.Zero;
			public (CPos, SubCell)[] OccupiedCells() => [(CPos.Zero, sub)];
		}

		sealed class Crushable(Func<bool> canCrush) : ICrushable
		{
			bool ICrushable.CrushableBy(Actor self, Actor crusher, BitSet<CrushClass> classes) => canCrush();

			LongBitSet<PlayerBitMask> ICrushable.CrushableBy(Actor self, BitSet<CrushClass> classes) =>
				throw new InvalidOperationException();
		}

		sealed class Listener(Action<bool> notify) : INotifyCrushed
		{
			void INotifyCrushed.WarnCrush(Actor self, Actor crusher, BitSet<CrushClass> classes) => notify(true);
			void INotifyCrushed.OnCrush(Actor self, Actor crusher, BitSet<CrushClass> classes) => notify(false);
		}

		static (Mobile Mobile, Actor Actor) Ground()
		{
			var (mobile, actor) = MovementSpeedTest.Ground(125, 100);
			var map = actor.World.Map;
			map.Bounds = new Rectangle(0, 0, 1, 1);
			var actors = ActorMapTriggerLifecycleTest.EmptyMap();
			Set(actors, "map", map);
			var influence = (Array)typeof(ActorMap).GetField("influence", Fields).GetValue(actors);
			influence.SetValue(Activator.CreateInstance(influence.GetType().GetElementType(), MapGridType.Rectangular, new Size(1, 1)), 0);
			typeof(World).GetProperty("ActorMap").SetValue(actor.World, actors);
			Set(actor, "<OccupiesSpace>k__BackingField", mobile);
			Set(mobile, "notifyFinishedMoving", Array.Empty<INotifyFinishedMoving>());
			actor.IsInWorld = true;
			actors.AddInfluence(actor, mobile);
			return (mobile, actor);
		}

		static Actor Add(Actor mover, ICrushable[] targets, SubCell sub = SubCell.FullCell, int height = 0)
		{
			var actor = new Actor(mover.World, null, new TypeDictionary());
			Set(actor, "<OccupiesSpace>k__BackingField", new Occupant(sub, height));
			Set(actor, "crushables", targets);
			actor.IsInWorld = true;
			mover.World.ActorMap.AddInfluence(actor, actor.OccupiesSpace);
			return actor;
		}

		[Test]
		public void WarningsAndCrushesCheckEachTraitAndOnlyNotifyGroundOccupantsInTheSameSubCell()
		{
			var (mobile, actor) = Ground();
			mobile.ToSubCell = SubCell.First;
			var trace = new List<string>();
			Crushable Check(string name, bool result = true) => new(() =>
			{
				trace.Add(name);
				return result;
			});

			Add(actor, [Check("other")], (SubCell)2);
			var air = Add(actor, [Check("air")], height: 1);
			air.AddTrait(new Listener(_ => Assert.Fail("airborne")));
			var target = Add(actor, [Check("yes"), Check("no", false), Check("again")], SubCell.First);
			target.AddTrait(new Listener(warn => trace.Add(warn ? "w1" : "c1")));
			target.AddTrait(new Listener(warn => trace.Add(warn ? "w2" : "c2")));
			mobile.EnteringCell(actor);
			mobile.FinishedMoving(actor);
			Assert.That(trace, Is.EqualTo(new[]
			{
				"yes", "w1", "w2", "no", "again", "w1", "w2", "air",
				"yes", "c1", "c2", "no", "again", "c1", "c2", "air"
			}));
		}

		[Test]
		public void WarningCanRemoveTheNextOccupantDuringIteration()
		{
			var (mobile, actor) = Ground();
			var removed = Add(actor, [new Crushable(() => throw new InvalidOperationException())]);
			var first = Add(actor, [new Crushable(() => true)]);
			var calls = 0;
			first.AddTrait(new Listener(_ =>
			{
				calls++;
				actor.World.ActorMap.RemoveInfluence(removed, removed.OccupiesSpace);
			}));

			mobile.EnteringCell(actor);
			Assert.That(calls, Is.EqualTo(1));
		}

		[Test]
		public void EmptySharedCellsRespectPreferredSubCellAndMapDefault()
		{
			var (mobile, actor) = Ground();
			actor.World.ActorMap.RemoveInfluence(actor, mobile);
			Set(mobile.Locomotor, "cellsCost", new[] { new CellLayer<short>(MapGridType.Rectangular, new Size(1, 1)) });
			Set(mobile.Locomotor, "sharesCell", true);
			Set(actor.World.Map.Grid, "DefaultSubCell", (SubCell)2);
			Assert.That(mobile.GetAvailableSubCell(CPos.Zero), Is.EqualTo((SubCell)2));
			Assert.That(mobile.GetAvailableSubCell(CPos.Zero, SubCell.First), Is.EqualTo(SubCell.First));
			Assert.That(mobile.GetAvailableSubCell(new CPos(-1, 0)), Is.EqualTo(SubCell.Invalid));
		}

		[Test]
		public void EvaluatedPathUsesPrivatePrefixEndingBeforeFirstExactCell()
		{
			var (mobile, actor) = Ground();
			var overpass = new CPos(0, 0, 1);
			var source = new List<CPos> { overpass, new(1, 0), mobile.ToCell, new(2, 0), mobile.ToCell };
			var move = new Move(actor, _ => (true, source));
			var evaluate = typeof(Move).GetMethod("EvalPath", Fields).CreateDelegate<Func<BlockedByActor, (bool, List<CPos>)>>(move);
			var (atGoal, path) = evaluate(BlockedByActor.All);
			Assert.That(atGoal, Is.True);
			Assert.That(path, Is.EqualTo(new[] { overpass, new CPos(1, 0) }));
			path.Clear();
			Assert.That(source, Has.Count.EqualTo(5));
			source.Clear();
			Assert.That(evaluate(BlockedByActor.None).Item2, Is.Not.SameAs(source));
		}

		public class QueryMap : DispatchProxy
		{
			public Func<CPos, Actor[]> Query;

			protected override object Invoke(MethodInfo method, object[] args) =>
				method.Name == nameof(IActorMap.GetActorsAt) ? Query((CPos)args[0]) : throw new InvalidOperationException();
		}

		[Test]
		public void NudgeFallbackKeepsOriginAndOneChancePerMovableOccupant()
		{
			var (mobile, actor) = Ground();
			Set(mobile.Info, "locomotor", mobile.Locomotor);
			Actor Movable()
			{
				var other = Add(actor, []);
				other.AddTrait(new Mobile(new ActorInitializer(other, new TypeDictionary()), mobile.Info));
				return other;
			}

			var first = new[] { Movable(), Movable() };
			var second = new[] { Movable() };
			var index = DispatchProxy.Create<IActorMap, QueryMap>();
			typeof(World).GetProperty("ActorMap").SetValue(actor.World, index);
			var rng = new MersenneTwister(191);
			var expected = new MersenneTwister(191);
			Set(actor.World, "SharedRandom", rng);

			var next = new CPos(1, 0);
			var cells = CVec.Directions.Select(d => CPos.Zero + d).Where(p => p != next).ToArray();
			var queried = new List<CPos>();
			((QueryMap)(object)index).Query = cell =>
			{
				queried.Add(cell);
				typeof(Mobile).GetProperty("ToCell").SetValue(mobile, new CPos(5, 5));
				return cell == cells[0] ? first : cell == cells[1] ? second : [];
			};

			var candidates = new[] { cells[0], cells[0], cells[1] };
			for (var i = 0; i < 32; i++)
			{
				typeof(Mobile).GetProperty("ToCell").SetValue(mobile, CPos.Zero);
				queried.Clear();
				var result = mobile.GetAdjacentCell(next);
				Assert.That(queried, Is.EqualTo(cells));
				Assert.That(result, Is.EqualTo(candidates[expected.Next(candidates.Length)]));
			}

			Assert.That(rng.TotalCount, Is.EqualTo(expected.TotalCount));
			Assert.That(rng.Last, Is.EqualTo(expected.Last));
		}
	}
}
