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
using NUnit.Framework;
using OpenRA.GameRules;
using OpenRA.Mods.Common;
using OpenRA.Mods.Common.Traits;
using OpenRA.Traits;
using Util = OpenRA.Mods.Common.Util;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class ArmamentModifierTest
	{
		sealed class Modifier(int id, List<int> calls) : IRangeModifier, IReloadModifier
		{
			public int Percent = 100;

			public int GetRangeModifier()
			{
				calls.Add(id);
				return Percent;
			}

			public int GetReloadModifier(string armamentName)
			{
				Assert.That(armamentName, Is.EqualTo("secondary"));
				calls.Add(id);
				return Percent;
			}
		}

		sealed class Shots : IProjectileInfo
		{
			public readonly List<int[]> Ranges = [];

			public IProjectile Create(ProjectileArgs args)
			{
				Ranges.Add(args.RangeModifiers);
				return null;
			}
		}

		sealed class TestArmament(Actor self, ArmamentInfo info) : Armament(self, info)
		{
			public void StartReload(int delay)
			{
				FireDelay = delay;
			}

			public void Shoot(Actor shooter)
			{
				FireBarrel(shooter, shooter.Trait<IFacing>(), Target.FromPos(new WPos(2048, 0, 0)), Barrels[0]);
			}
		}

		static TestArmament Make(Actor shooter, IEnumerable<Modifier> modifiers, Shots shots = null)
		{
			foreach (var modifier in modifiers)
				shooter.AddTrait(modifier);

			var info = new ArmamentInfo();
			var weapon = new WeaponInfo();
			typeof(WeaponInfo).GetField(nameof(WeaponInfo.Range)).SetValue(weapon, new WDist(3333));
			typeof(WeaponInfo).GetField(nameof(WeaponInfo.ReloadDelay)).SetValue(weapon, 37);
			typeof(ArmamentInfo).GetField(nameof(ArmamentInfo.Name)).SetValue(info, "secondary");
			typeof(ArmamentInfo).GetProperty(nameof(ArmamentInfo.WeaponInfo)).SetValue(info, weapon);
			if (shots != null)
			{
				typeof(WeaponInfo).GetField(nameof(WeaponInfo.Projectile)).SetValue(weapon, shots);
				typeof(ArmamentInfo).GetField(nameof(ArmamentInfo.FireDelay)).SetValue(info, 2);
				typeof(ArmamentInfo).GetField(nameof(ArmamentInfo.CasingHitGroundLevel)).SetValue(info, false);
				typeof(ArmamentInfo).GetProperty(nameof(ArmamentInfo.CasingWeaponInfo)).SetValue(info, weapon);
			}

			var armament = new TestArmament(shooter, info);
			shooter.AddTrait(armament);
			((INotifyCreated)armament).Created(shooter);
			return armament;
		}

		[TestCase(0)]
		[TestCase(1)]
		[TestCase(2)]
		[TestCase(19)]
		[TestCase(23)]
		[TestCase(29)]
		[TestCase(32)]
		[TestCase(33)]
		[TestCase(64)]
		public void QueriesReadLiveModifiersOnceInOrderAndTruncateAtTheEnd(int count)
		{
			var shooter = new AttackGarrisonedTest.Fixture().Rifle;
			var calls = new List<int>();
			var modifiers = Enumerable.Range(0, count).Select(i => new Modifier(i, calls)).ToArray();
			var armament = Make(shooter, modifiers);
			var ordered = Enumerable.Range(0, count).ToArray();
			foreach (var first in new[] { 100, 33, 50, 125, 0, -25 })
			{
				if (count > 0)
					modifiers[0].Percent = first;
				if (count > 1)
					modifiers[1].Percent = 150;

				var values = modifiers.Select(m => m.Percent).ToArray();
				calls.Clear();
				Assert.That(armament.MaxRange().Length, Is.EqualTo(Util.ApplyPercentageModifiers(3333, values)));
				Assert.That(calls, Is.EqualTo(ordered));
				calls.Clear();
				armament.StartReload(int.MaxValue);
				((ITick)armament).Tick(shooter);
				Assert.That(armament.FireDelay, Is.EqualTo(Math.Max(1, Util.ApplyPercentageModifiers(37, values)) - 1));
				Assert.That(calls, Is.EqualTo(ordered));
			}
		}

		[Test]
		public void ALongerReloadDoesNotExtendAnExistingCountdown()
		{
			var shooter = new AttackGarrisonedTest.Fixture().Rifle;
			var modifier = new Modifier(0, []) { Percent = 150 };
			var armament = Make(shooter, [modifier]);
			armament.StartReload(10);
			((ITick)armament).Tick(shooter);
			Assert.That(armament.FireDelay, Is.EqualTo(9));
			modifier.Percent = 10;
			((ITick)armament).Tick(shooter);
			Assert.That(armament.FireDelay, Is.EqualTo(2));
		}

		[Test]
		public void DelayedShotsAndCasingsKeepIndependentRangeSnapshots()
		{
			var shooter = new AttackGarrisonedTest.Fixture().Rifle;
			var modifier = new Modifier(0, []) { Percent = 110 };
			var shots = new Shots();
			var armament = Make(shooter, [modifier], shots);
			armament.Shoot(shooter);
			modifier.Percent = 80;
			armament.Shoot(shooter);
			modifier.Percent = 45;
			((ITick)armament).Tick(shooter);
			Assert.That(shots.Ranges, Is.Empty);
			((ITick)armament).Tick(shooter);
			Assert.That(shots.Ranges.Select(r => r.Single()), Is.EqualTo(new[] { 110, 110, 80, 80 }));
			Assert.That(shots.Ranges.Distinct().Count(), Is.EqualTo(4));
		}
	}
}
