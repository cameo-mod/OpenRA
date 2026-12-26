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
using System.Collections.Immutable;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using OpenRA.GameRules;
using OpenRA.Mods.Common.Traits;
using OpenRA.Primitives;
using OpenRA.Traits;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class TargetRangeTest
	{
		internal sealed class Body(WPos center) : IOccupySpace, ITargetableCells
		{
			public WPos CenterPosition { get; set; } = center;
			public (CPos Cell, SubCell SubCell)[] Cells = [];
			public (CPos Cell, SubCell SubCell)[] TargetableCells() => Cells;
			public CPos TopLeft => default;
			public (CPos Cell, SubCell SubCell)[] OccupiedCells() => [];
		}

		sealed class Trait(object instance) : TraitInfo
		{
			public override object Create(ActorInitializer init) => instance;
		}

		internal sealed class Provider(IEnumerable<WPos> positions) : ITargetablePositions, IDisabledTrait
		{
			public bool IsTraitDisabled { get; set; }
			public int Calls { get; private set; }

			public IEnumerable<WPos> TargetablePositions(Actor self)
			{
				Calls++;
				return positions;
			}
		}

		internal static Actor CreateActor(WPos center, params Provider[] providers)
		{
			return Create(new Body(center), providers.Select(p => new Trait(p)).ToArray());
		}

		internal static Actor CreateWithShape(Body body, bool useCells, params WVec[] offsets)
		{
			var orientation = new BodyOrientationInfo();
			typeof(BodyOrientationInfo).GetField("QuantizedFacings").SetValue(orientation, 0);
			var shape = new HitShapeInfo();
			typeof(HitShapeInfo).GetField("UseTargetableCellsOffsets").SetValue(shape, useCells);
			typeof(HitShapeInfo).GetField("TargetableOffsets").SetValue(shape, offsets.ToImmutableArray());
			return Create(body, orientation, shape);
		}

		static Actor Create(Body body, params TraitInfo[] other)
		{
			const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;
			var info = new ActorInfo("target", [new Trait(body), .. other]);
			var rules = new Ruleset(new Dictionary<string, ActorInfo> { [info.Name] = info },
				new Dictionary<string, WeaponInfo>(), null, null, null, null, null, null);
			var world = (World)RuntimeHelpers.GetUninitializedObject(typeof(World));
			var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
			typeof(Map).GetProperty("Rules").SetValue(map, rules);
			typeof(Map).GetField("Grid", Fields).SetValue(map, RuntimeHelpers.GetUninitializedObject(typeof(MapGrid)));
			typeof(World).GetField("TraitDict", Fields).SetValue(world, new TraitDictionary());
			var mapField = typeof(World).GetField("Map", Fields) ?? typeof(World).GetField("<Map>k__BackingField", Fields);
			mapField.SetValue(world, map);
			var owner = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
			typeof(Player).GetField("Faction", Fields).SetValue(owner, new FactionInfo());
			var actor = new Actor(world, info.Name, new TypeDictionary { new OwnerInit(owner) });
			actor.Initialize(false);
			actor.IsInWorld = true;
			return actor;
		}

		[Test]
		public void HitShapeRefreshesSnapshotsWithoutChangingEarlierResults()
		{
			var body = new Body(new WPos(75, 80, 0)) { Cells = [(new CPos(1, 2), SubCell.FullCell)] };
			var actor = CreateWithShape(body, true, WVec.Zero, new WVec(0, 5, 0));
			var shape = actor.Trait<ITargetablePositions>();
			var before = shape.TargetablePositions(actor);
			var expected = new[] { new WPos(1536, 2560, 0), new WPos(75, 80, 0), new WPos(80, 80, 0) };

			Assert.That(before, Is.EqualTo(expected));
			Assert.That(shape.TargetablePositions(actor), Is.SameAs(before));
			body.CenterPosition = WPos.Zero;
			body.Cells = [(CPos.Zero, SubCell.FullCell)];
			Assert.That(shape.TargetablePositions(actor), Is.EqualTo(new[] { new WPos(512, 512, 0), WPos.Zero, new WPos(5, 0, 0) }));
			Assert.That(before, Is.EqualTo(expected));
		}

		[Test]
		public void MovingAndEmptyHitShapesRespectConfiguredOffsets()
		{
			var body = new Body(new WPos(20, 0, 0));
			var target = Target.FromActor(CreateWithShape(body, false, WVec.Zero));
			Assert.That(target.IsInRange(WPos.Zero, new WDist(19)), Is.False);
			body.CenterPosition = WPos.Zero;
			Assert.That(target.IsInRange(WPos.Zero, WDist.Zero), Is.True);
			var empty = Target.FromActor(CreateWithShape(body, false));
			Assert.That(empty.IsInRange(WPos.Zero, WDist.Zero), Is.False);
		}

		[Test]
		public void UsesCenterOnlyWhenAllProvidersAreDisabled()
		{
			var empty = new Provider(Array.Empty<WPos>());
			var far = new Provider(new WPos[] { new(50, 0, 0) }) { IsTraitDisabled = true };
			var target = Target.FromActor(CreateActor(WPos.Zero, empty, far));

			Assert.That(target.IsInRange(WPos.Zero, WDist.Zero), Is.False);
			empty.IsTraitDisabled = true;
			Assert.That(target.IsInRange(WPos.Zero, WDist.Zero), Is.True);
			far.IsTraitDisabled = false;
			Assert.That(target.IsInRange(WPos.Zero, WDist.Zero), Is.False);
			Assert.That(far.Calls, Is.EqualTo(1));
			Assert.That(empty.Calls, Is.EqualTo(1));
		}

		[Test]
		public void StopsAtFirstInRangePositionAndDisposesTheEnumerator()
		{
			var disposed = false;
			IEnumerable<WPos> Positions()
			{
				try
				{
					yield return new WPos(5, 5, 0);
					yield return new WPos(3, 4, 500);
					throw new InvalidOperationException("Read past first matching position");
				}
				finally
				{
					disposed = true;
				}
			}

			var first = new Provider(Positions());
			var second = new Provider(Array.Empty<WPos>());
			var target = Target.FromActor(CreateActor(WPos.Zero, first, second));

			Assert.That(target.IsInRange(WPos.Zero, new WDist(5)), Is.True);
			Assert.That(disposed, Is.True);
			Assert.That(second.Calls, Is.Zero);
		}

		[Test]
		public void HonorsLivePositionsGenerationAndTerrainSnapshots()
		{
			var positions = new[] { new WPos(40, 0, 0), new WPos(30, 40, -350) };
			var provider = new Provider(positions);
			var actor = CreateActor(WPos.Zero, provider);
			var target = Target.FromActor(actor);
			var snapshot = Target.FromTargetPositions(target);

			Assert.That(target.IsInRange(WPos.Zero, new WDist(39)), Is.False);
			Assert.That(target.IsInRange(WPos.Zero, new WDist(40)), Is.True);
			positions[0] = WPos.Zero;
			Assert.That(target.IsInRange(WPos.Zero, WDist.Zero), Is.True);
			Assert.That(snapshot.IsInRange(WPos.Zero, WDist.Zero), Is.False);
			Assert.That(snapshot.IsInRange(WPos.Zero, new WDist(40)), Is.True);
			actor.Generation++;
			Assert.That(target.IsInRange(WPos.Zero, new WDist(100)), Is.False);
			Assert.That(Target.Invalid.IsInRange(WPos.Zero, new WDist(100)), Is.False);
		}

		[Test]
		public void FrozenAndTerrainRangesUseHorizontalDistanceAndIncludeTheBoundary()
		{
			var frozen = (FrozenActor)RuntimeHelpers.GetUninitializedObject(typeof(FrozenActor));
			var target = Target.FromFrozenActor(frozen);
			Assert.That(target.IsInRange(WPos.Zero, new WDist(50)), Is.False);
			var positions = new List<WPos> { new(9, 0, 0), new(3, 4, 9000) };
			typeof(FrozenActor).GetField("targetablePositions", BindingFlags.Instance | BindingFlags.NonPublic).SetValue(frozen, positions);
			Assert.That(target.IsInRange(WPos.Zero, new WDist(5)), Is.True);
			Assert.That(target.IsInRange(WPos.Zero, new WDist(4)), Is.False);
			Assert.That(Target.FromPos(new WPos(0, 0, 9000)).IsInRange(WPos.Zero, WDist.Zero), Is.True);
		}
	}
}
