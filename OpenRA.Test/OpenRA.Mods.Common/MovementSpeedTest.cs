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
using System.Reflection;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using OpenRA.Mods.Common.Traits;
using OpenRA.Primitives;
using OpenRA.Traits;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class MovementSpeedTest
	{
		const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

		internal sealed class Modifier(int value) : ISpeedModifier
		{
			public int Value = value;
			public int Reads;
			public Action OnRead;

			public int GetSpeedModifier()
			{
				Reads++;
				OnRead?.Invoke();
				return Value;
			}
		}

		static ActorInitializer CreateActor(params Modifier[] modifiers)
		{
			var world = (World)RuntimeHelpers.GetUninitializedObject(typeof(World));
			typeof(World).GetField("TraitDict", Fields).SetValue(world, new TraitDictionary());
			var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
			typeof(Map).GetField("Grid", Fields).SetValue(map, RuntimeHelpers.GetUninitializedObject(typeof(MapGrid)));
			var indexes = new CellLayer<short>(MapGridType.Rectangular, new Size(1, 1));
			typeof(Map).GetField("cachedTerrainIndexes", Fields).SetValue(map, indexes);
			var mapField = typeof(World).GetField("Map", Fields) ?? typeof(World).GetField("<Map>k__BackingField", Fields);
			mapField.SetValue(world, map);

			var inits = new TypeDictionary();
			var actor = new Actor(world, null, inits);
			foreach (var modifier in modifiers)
				actor.AddTrait(modifier);

			return new ActorInitializer(actor, inits);
		}

		internal static (Mobile Mobile, Actor Actor) Ground(int speed, int terrainSpeed, params Modifier[] modifiers)
		{
			var init = CreateActor(modifiers);
			var info = new MobileInfo();
			typeof(MobileInfo).GetField("Speed").SetValue(info, speed);
			typeof(MobileInfo).GetProperty("LocomotorInfo").SetValue(info, new LocomotorInfo());
			var mobile = new Mobile(init, info);
			var locomotor = (Locomotor)RuntimeHelpers.GetUninitializedObject(typeof(Locomotor));
			typeof(Locomotor).GetField("world", Fields).SetValue(locomotor, init.World);
			typeof(Locomotor).GetField("terrainInfos", Fields).SetValue(locomotor, new[] { new LocomotorInfo.TerrainInfo(terrainSpeed, 1) });
			typeof(Mobile).GetProperty("Locomotor").SetValue(mobile, locomotor);
			return (mobile, init.Self);
		}

		internal static Aircraft Air(int speed, int idleSpeed, params Modifier[] modifiers)
		{
			var init = CreateActor(modifiers);
			var info = new AircraftInfo();
			typeof(AircraftInfo).GetField("Speed").SetValue(info, speed);
			typeof(AircraftInfo).GetField("IdleSpeed").SetValue(info, idleSpeed);
			typeof(AircraftInfo).GetField("TurnSpeed").SetValue(info, new WAngle(40));
			var aircraft = new Aircraft(init, info);
			typeof(Actor).GetField("<OccupiesSpace>k__BackingField", Fields).SetValue(init.Self, aircraft);
			((INotifyCreated)aircraft).Created(init.Self);
			return aircraft;
		}

		[Test]
		public void GroundReadsMembershipLazilyButRefreshesValuesOnEveryQuery()
		{
			var modifier = new Modifier(50);
			var (mobile, actor) = Ground(5, 150);
			actor.AddTrait(modifier);
			Assert.That(mobile.MovementSpeedForCell(CPos.Zero), Is.EqualTo(3));
			actor.AddTrait(new Modifier(0));
			modifier.Value = 200;
			Assert.That(mobile.MovementSpeedForCell(CPos.Zero), Is.EqualTo(15));
			Assert.That(modifier.Reads, Is.EqualTo(2));
		}

		[Test]
		public void ReadsAllModifiersInOrderEvenWhenSpeedBecomesZero()
		{
			var order = new List<int>();
			var first = new Modifier(100) { OnRead = () => order.Add(1) };
			var second = new Modifier(0) { OnRead = () => order.Add(2) };
			var third = new Modifier(125) { OnRead = () => order.Add(3) };
			var (mobile, _) = Ground(21, 90, first, second, third);
			Assert.That(mobile.MovementSpeedForCell(CPos.Zero), Is.Zero);
			Assert.That(order, Is.EqualTo([1, 2, 3]));
		}

		[Test]
		public void AircraftReevaluatesSpeedIdleSpeedAndTurnChecks()
		{
			var modifier = new Modifier(50);
			var aircraft = Air(75, 31, modifier);
			Assert.That(aircraft.MovementSpeed, Is.EqualTo(37));
			Assert.That(aircraft.IdleMovementSpeed, Is.EqualTo(15));
			Assert.That(aircraft.GetTurnSpeed(true).Angle, Is.EqualTo(20));
			Assert.That(modifier.Reads, Is.EqualTo(5));

			modifier.Value = 0;
			Assert.That(aircraft.GetTurnSpeed(false), Is.EqualTo(WAngle.Zero));
			Assert.That(modifier.Reads, Is.EqualTo(6));
			modifier.Value = 150;
			Assert.That(aircraft.GetTurnSpeed(false).Angle, Is.EqualTo(60));
			Assert.That(modifier.Reads, Is.EqualTo(8));
		}

		[Test]
		public void UnmodifiedSpeedsRespectTerrainAndIdleFallback()
		{
			Assert.That(Ground(101, 75).Mobile.MovementSpeedForCell(CPos.Zero), Is.EqualTo(75));
			Assert.That(Ground(101, 0).Mobile.MovementSpeedForCell(CPos.Zero), Is.Zero);
			Assert.That(Air(101, -1).IdleMovementSpeed, Is.EqualTo(101));
		}
	}
}
