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

using System.Collections.Generic;
using NUnit.Framework;
using OpenRA.GameRules;
using OpenRA.Mods.Common.Traits;
using OpenRA.Mods.Common.Warheads;
using OpenRA.Traits;

namespace OpenRA.Test
{
	[TestFixture]
	public sealed class ImpactQueryTest
	{
		sealed class EffectProbe : CreateEffectWarhead
		{
			public readonly List<Actor> Visited = [];
			public Actor Valid;

			public ImpactActorType Query(Actor source, WPos pos) => ActorTypeAtImpact(source.World, pos, source);

			public override bool IsValidAgainst(Actor victim, Actor firedBy)
			{
				Visited.Add(victim);
				return victim == Valid;
			}
		}

		sealed class SpreadProbe : SpreadDamageWarhead
		{
			public readonly List<WarheadArgs> Hits = [];

			public void Hit(Actor source, WarheadArgs args) => DoImpact(args.ImpactPosition, source, args);
			public override bool IsValidAgainst(Actor victim, Actor firedBy) => true;

			protected override void InflictDamage(Actor victim, Actor firedBy, HitShape shape, WarheadArgs args)
			{
				Hits.Add(args);
			}
		}

		static AttackGarrisonedTest.SpatialIndex Index(World world) => (AttackGarrisonedTest.SpatialIndex)(object)world.ActorMap;

		[Test]
		public void CircleEnumeratesLiveCandidatesInOrderIncludingTheHorizontalBoundary()
		{
			var f = new AttackGarrisonedTest.Fixture(dynamicPriority: true);
			var index = Index(f.World);
			var center = f.Tank.CenterPosition;
			var query = f.World.FindActorsInCircle(center, new WDist(5));
			Assert.That(index.Searches, Is.EqualTo(1));

			var boundary = f.Create("tank", f.Enemy, center + new WVec(3, 4, 500));
			index.Targets.Insert(0, boundary);
			index.Targets.Add(f.Create("tank", f.Enemy, center + new WVec(4, 4, 0)));
			Assert.That(query, Is.EqualTo(new[] { boundary, f.Tank }));

			index.Targets.Remove(boundary);
			Assert.That(query, Is.EqualTo(new[] { f.Tank }));
			Assert.That(index.Searches, Is.EqualTo(1));
		}

		[Test]
		public void EffectSkipsParentAndDisabledShapesAndStopsAtFirstValidOverlap()
		{
			var f = new AttackGarrisonedTest.Fixture(dynamicPriority: true);
			var pos = f.Tank.CenterPosition;
			var index = Index(f.World);
			var effect = new EffectProbe();
			Assert.That(effect.Query(f.Tank, pos), Is.EqualTo(ImpactActorType.None));

			var victim = f.Create("tank", f.Enemy, pos + new WVec(100, 0, 0));
			index.Targets.Add(victim);
			var shape = victim.Trait<HitShape>();
			typeof(ConditionalTrait<HitShapeInfo>).GetProperty(nameof(shape.IsTraitDisabled)).SetValue(shape, true);
			Assert.That(effect.Query(f.Tank, pos), Is.EqualTo(ImpactActorType.None));
			Assert.That(effect.Visited, Is.Empty);

			victim.AddTrait(new HitShape(victim, shape.Info));
			Assert.That(effect.Query(f.Tank, pos), Is.EqualTo(ImpactActorType.Invalid));
			effect.Visited.Clear();
			effect.Valid = f.Create("infantry", f.Enemy, pos);
			index.Targets.Add(effect.Valid);
			index.Targets.Add(f.Create("tank", f.Enemy, pos));
			Assert.That(effect.Query(f.Tank, pos), Is.EqualTo(ImpactActorType.Valid));
			Assert.That(effect.Visited, Is.EqualTo(new[] { victim, effect.Valid }));
		}

		[Test]
		public void SpreadAppendsFalloffAfterSourceModifiersInIndependentArrays()
		{
			var f = new AttackGarrisonedTest.Fixture(dynamicPriority: true);
			typeof(World).GetProperty(nameof(World.WorldActor)).SetValue(f.World, f.Host);
			var pos = f.Tank.CenterPosition;
			Index(f.World).Targets.Add(f.Create("tank", f.Enemy, pos + new WVec(143, 0, 0)));
			var spread = new SpreadProbe();
			((IRulesetLoaded<WeaponInfo>)spread).RulesetLoaded(null, null);
			var args = new WarheadArgs { ImpactPosition = pos, DamageModifiers = [73, -21] };
			spread.Hit(f.Host, args);

			Assert.That(spread.Hits, Has.Count.EqualTo(2));
			Assert.That(spread.Hits[0].DamageModifiers, Is.EqualTo(new[] { 73, -21, 100 }));
			spread.Hits[0].DamageModifiers[0] = 999;
			Assert.That(spread.Hits[1].DamageModifiers, Is.EqualTo(new[] { 73, -21, 37 }));
			Assert.That(args.DamageModifiers, Is.EqualTo(new[] { 73, -21 }));
		}
	}
}
