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
	// AURA-03: a consumer-driven PhysicalStateAura holds no proximity trigger and charges only the consumers registered
	// with it, in its own tick, with its own band table. These tests drive the real traits over stub actors (no World, no
	// ActorMap except where the consumer trait needs one), so a source that touched a trigger would throw on the missing world.
	[TestFixture]
	public sealed class PhysicalStateAuraConsumerTest
	{
		const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
		const string StateName = "EnemyProximity";

		static readonly WDist[] Ranges = [new(10000), new(8000), new(6000), new(4000), new(2000)];
		static readonly int[] VehicleAmounts = [4, 8, 12, 16, 20];
		static readonly int[] InfantryAmounts = [1, 2, 3, 4, 5];

		sealed class Body : IOccupySpace
		{
			public WPos Pos;
			public WPos CenterPosition => Pos;
			public CPos TopLeft => default;
			public (CPos Cell, SubCell SubCell)[] OccupiedCells() => [];
		}

		sealed class FakeSource : IConsumerDrivenAuraSource
		{
			public readonly string State;
			public readonly bool Driven;
			public readonly List<Actor> Added = [];
			public readonly List<Actor> Removed = [];

			public FakeSource(string state = StateName, bool driven = true)
			{
				State = state;
				Driven = driven;
			}

			string IConsumerDrivenAuraSource.AuraPhysicalStateName => State;
			bool IConsumerDrivenAuraSource.ConsumerDriven => Driven;

			bool IConsumerDrivenAuraSource.TryAddConsumer(Actor consumer, PhysicalState state)
			{
				Added.Add(consumer);
				return true;
			}

			void IConsumerDrivenAuraSource.RemoveConsumer(Actor consumer)
			{
				Removed.Add(consumer);
			}
		}

		static FieldInfo FindField(Type type, string name)
		{
			for (var t = type; t != null; t = t.BaseType)
			{
				// World's settable members are auto-properties (LEAK_CUT_01), so fall back to the backing field.
				var f = t.GetField(name, Flags | BindingFlags.DeclaredOnly)
					?? t.GetField($"<{name}>k__BackingField", Flags | BindingFlags.DeclaredOnly);
				if (f != null)
					return f;
			}

			throw new MissingFieldException(type.Name, name);
		}

		static void Set(object target, string name, object value) => FindField(target.GetType(), name).SetValue(target, value);
		static object Get(object target, string name) => FindField(target.GetType(), name).GetValue(target);

		static void Invoke(object target, string name, params object[] args) =>
			target.GetType().GetMethod(name, Flags | BindingFlags.DeclaredOnly).Invoke(target, args);

		static ActorMap EmptyMap()
		{
			var map = (ActorMap)RuntimeHelpers.GetUninitializedObject(typeof(ActorMap));
			foreach (var name in new[] { "cellTriggers", "cellTriggerInfluence", "proximityTriggers",
				"cellTriggerOrder", "proximityTriggerOrder", "addActorPosition", "removeActorPosition" })
				Set(map, name, Activator.CreateInstance(FindField(map.GetType(), name).FieldType));

			Set(map, "info", new ActorMapInfo());
			Set(map, "rows", 1);
			Set(map, "cols", 1);
			Set(map, "actorShouldBeRemoved", (Predicate<Actor>)(_ => false));
			var influenceType = FindField(map.GetType(), "influence").FieldType.GetElementType();
			Set(map, "influence", Array.CreateInstance(influenceType, 1));
			var binType = FindField(map.GetType(), "bins").FieldType.GetElementType();
			var bins = Array.CreateInstance(binType, 1);
			bins.SetValue(Activator.CreateInstance(binType, true), 0);
			Set(map, "bins", bins);
			return map;
		}

		static World StubWorld(ActorMap map)
		{
			var world = (World)RuntimeHelpers.GetUninitializedObject(typeof(World));
			Set(world, "ActorMap", map);
			Set(world, "TraitDict", new TraitDictionary());
			return world;
		}

		static Actor StubActor(uint id, WPos pos, World world = null, bool inWorld = true)
		{
			var actor = (Actor)RuntimeHelpers.GetUninitializedObject(typeof(Actor));
			Set(actor, "ActorID", id);
			Set(actor, "<OccupiesSpace>k__BackingField", new Body { Pos = pos });
			typeof(Actor).GetProperty("IsInWorld", Flags).SetValue(actor, inWorld);
			if (world != null)
				Set(actor, "World", world);

			return actor;
		}

		static void Dispose(Actor actor) => typeof(Actor).GetProperty("Disposed", Flags).SetValue(actor, true);

		static void MoveTo(Actor actor, WPos pos) => ((Body)actor.OccupiesSpace).Pos = pos;

		static PhysicalState State(Actor owner)
		{
			var info = new PhysicalStateInfo();
			Set(info, "Name", StateName);
			Set(info, "MinValue", 0);
			Set(info, "MaxValue", 10000);
			Set(info, "RelaxationLinear", 100);
			Set(info, "RelaxationInterval", 1);
			Set(info, "RelaxationDelay", 10);
			Set(info, "RelaxedValue", 0);
			return new PhysicalState(owner, info);
		}

		// The shared predicate reads the map only for a vertical limit, which these auras do not have, so a stub source without a
		// world gets one world that has no map.
		static World mapLessWorld;

		static PhysicalStateAura Source(Actor actor, int[] amounts, bool consumerDriven = true, int interval = 1)
		{
			if (actor.World == null)
				Set(actor, "World", mapLessWorld ??= StubWorld(null));

			var info = new PhysicalStateAuraInfo();
			Set(info, "PhysicalStateName", StateName);
			Set(info, "FalloffRanges", Ranges);
			Set(info, "FalloffAmounts", amounts);
			Set(info, "Interval", interval);
			Set(info, "ConsumerDriven", consumerDriven);
			info.RulesetLoaded(null, null);

			var aura = new PhysicalStateAura(actor, info);
			((INotifyAddedToWorld)aura).AddedToWorld(actor);
			Invoke(aura, "TraitEnabled", actor);
			return aura;
		}

		static void Register(PhysicalStateAura source, Actor consumer, PhysicalState state) =>
			((Dictionary<Actor, PhysicalState>)Get(source, "consumers"))[consumer] = state;

		static int RegisteredCount(PhysicalStateAura source) => ((Dictionary<Actor, PhysicalState>)Get(source, "consumers")).Count;

		static void Tick(PhysicalStateAura source, Actor actor) => ((ITick)source).Tick(actor);

		// What the band table promises, computed independently of AmountForDistanceSq.
		static int Expected(int[] amounts, int distance)
		{
			var total = 0;
			for (var i = 0; i < Ranges.Length; i++)
				if (Ranges[i].Length >= distance)
					total += amounts[i];

			return total;
		}

		static void SetDisabled(PhysicalStateAura source, Actor actor, bool disabled)
		{
			Set(source, "<IsTraitDisabled>k__BackingField", disabled);
			Invoke(source, disabled ? "TraitDisabled" : "TraitEnabled", actor);
		}

		// A player that only knows who it is, for Player.RelationshipWith (it reads the three masks and two flags that stay false).
		static Player StubPlayer(string name)
		{
			var player = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
			player.PlayerMask = new LongBitSet<PlayerBitMask>(name);
			return player;
		}

		static void SetOwner(Actor actor, Player owner) => typeof(Actor).GetProperty("Owner", Flags).SetValue(actor, owner);

		// The band table in squared distance, for lattice positions whose distances are not whole numbers.
		static int ExpectedSq(int[] amounts, long distanceSq)
		{
			var total = 0;
			for (var i = 0; i < Ranges.Length; i++)
				if ((long)Ranges[i].Length * Ranges[i].Length >= distanceSq)
					total += amounts[i];

			return total;
		}

		[Test]
		public void ACodeDefaultAuraKeepsItsOwnTrigger()
		{
			Assert.That(new PhysicalStateAuraInfo().ConsumerDriven, Is.False, "off in code, armed in yaml");
		}

		[Test]
		public void AMixedInfantryAndVehicleFieldChargesEachSourceWithItsOwnTable()
		{
			var consumer = StubActor(1, WPos.Zero);
			var state = State(consumer);

			// (own table, distance from the consumer): vehicles use 4/8/12/16/20, infantry 1/2/3/4/5; the last one is out of reach.
			var field = new (int[] Amounts, int Distance)[]
			{
				(VehicleAmounts, 3000), (InfantryAmounts, 7000), (VehicleAmounts, 9500), (InfantryAmounts, 1000), (VehicleAmounts, 10001),
			};

			var expected = 0;
			var id = 10u;
			foreach (var (amounts, distance) in field)
			{
				var actor = StubActor(id++, new WPos(distance, 0, 0));
				var source = Source(actor, amounts);
				Register(source, consumer, state);
				Tick(source, actor);

				var gained = state.Value - expected;
				Assert.That(gained, Is.EqualTo(distance >= 10000 ? 0 : Expected(amounts, distance)), $"source at {distance}");
				expected = state.Value;
			}

			Assert.That(state.Value, Is.EqualTo(40 + 3 + 4 + 15), "each source charged by its own table, the one out of reach by nothing");
		}

		[Test]
		public void TheTenCellEdgeIsStrictLikeTheTriggerItReplaces()
		{
			var consumer = StubActor(1, new WPos(10000, 0, 0));
			var state = State(consumer);
			var actor = StubActor(10, WPos.Zero);
			var source = Source(actor, VehicleAmounts);
			Register(source, consumer, state);

			Tick(source, actor);
			Assert.That(state.Value, Is.Zero, "exactly at the range is not inside (ActorMap uses a strict test)");

			MoveTo(consumer, new WPos(9999, 0, 0));
			Tick(source, actor);
			Assert.That(state.Value, Is.EqualTo(4));
		}

		[Test]
		public void TheGateUsesTheSourcesCachedPositionLikeTheTriggerDid()
		{
			var consumer = StubActor(1, new WPos(10000, 0, 0));
			var state = State(consumer);
			var actor = StubActor(10, WPos.Zero);
			var source = Source(actor, VehicleAmounts);
			Register(source, consumer, state);

			// The first tick caches the source's position and range (and finds the consumer exactly at the edge: not inside).
			Tick(source, actor);
			Assert.That(state.Value, Is.Zero);

			// The source moved 200 toward the consumer, less than MoveRecalculationThreshold (256): the cached position stays.
			// The real distance is 9800 (inside), the cached one 10000 (not inside). The old trigger kept it out; so does the gate.
			MoveTo(actor, new WPos(200, 0, 0));
			Tick(source, actor);
			Assert.That(state.Value, Is.Zero);

			// Past the threshold the cache follows and the consumer is charged.
			MoveTo(actor, new WPos(300, 0, 0));
			Tick(source, actor);
			Assert.That(state.Value, Is.EqualTo(Expected(VehicleAmounts, 9700)));
		}

		[Test]
		public void TheFirstActiveTickIsOneApplicationAndStartsTheRelaxationDelay()
		{
			var consumer = StubActor(1, WPos.Zero);
			var state = State(consumer);
			var actor = StubActor(10, new WPos(3000, 0, 0));
			var source = Source(actor, VehicleAmounts);

			Tick(source, actor);
			Assert.That(state.Value, Is.Zero, "nothing is registered, nothing is charged, no history");

			Register(source, consumer, state);
			Tick(source, actor);
			Assert.That(state.Value, Is.EqualTo(40), "one application of the source's table");
			Assert.That(state.RelaxationDelayTicks, Is.EqualTo(10));
			Assert.That(state.SourceActor, Is.SameAs(actor));
		}

		[Test]
		public void ChargingClampsAtTheMaximumAndAnUnchangedValueDoesNotRestartTheDelay()
		{
			var consumer = StubActor(1, WPos.Zero);
			var state = State(consumer);
			var actor = StubActor(10, new WPos(3000, 0, 0));
			var source = Source(actor, VehicleAmounts);
			Register(source, consumer, state);

			state.Value = 9990;
			Tick(source, actor);
			Assert.That(state.Value, Is.EqualTo(10000));
			Assert.That(state.RelaxationDelayTicks, Is.EqualTo(10));

			((ITick)state).Tick(consumer);
			Assert.That(state.RelaxationDelayTicks, Is.EqualTo(9));

			Tick(source, actor);
			Assert.That(state.Value, Is.EqualTo(10000));
			Assert.That(state.RelaxationDelayTicks, Is.EqualTo(9), "no change, no delay reset: the same ApplyChange as the old aura");
		}

		[Test]
		public void ARevokedConsumerIsNotChargedAgain()
		{
			var consumer = StubActor(1, WPos.Zero);
			var state = State(consumer);
			var actor = StubActor(10, new WPos(3000, 0, 0));
			var source = Source(actor, VehicleAmounts);
			Register(source, consumer, state);

			Tick(source, actor);
			Assert.That(state.Value, Is.EqualTo(40));

			((IConsumerDrivenAuraSource)source).RemoveConsumer(consumer);
			((IConsumerDrivenAuraSource)source).RemoveConsumer(consumer);
			Tick(source, actor);
			Assert.That(state.Value, Is.EqualTo(40));
			Assert.That(RegisteredCount(source), Is.Zero);
		}

		[Test]
		public void ADisabledSourceChargesNothingAndResumesWithItsRegistrations()
		{
			var consumer = StubActor(1, WPos.Zero);
			var state = State(consumer);
			var actor = StubActor(10, new WPos(3000, 0, 0));
			var source = Source(actor, VehicleAmounts);
			Register(source, consumer, state);

			Tick(source, actor);
			Assert.That(state.Value, Is.EqualTo(40));

			SetDisabled(source, actor, true);
			Tick(source, actor);
			Tick(source, actor);
			Assert.That(state.Value, Is.EqualTo(40), "a disabled source charges nobody");
			Assert.That(RegisteredCount(source), Is.EqualTo(1), "the registration outlives the disabled spell");

			SetDisabled(source, actor, false);
			Tick(source, actor);
			Assert.That(state.Value, Is.EqualTo(80));
		}

		[Test]
		public void ADeadOrDisposedConsumerIsPurgedWithoutCharging()
		{
			var consumer = StubActor(1, WPos.Zero);
			var state = State(consumer);
			var actor = StubActor(10, new WPos(3000, 0, 0));
			var source = Source(actor, VehicleAmounts);
			Register(source, consumer, state);

			Dispose(consumer);
			Assert.DoesNotThrow(() => Tick(source, actor));
			Assert.That(state.Value, Is.Zero);
			Assert.That(RegisteredCount(source), Is.Zero);
		}

		[Test]
		public void AConsumerDrivenSourceIgnoresProductionAndHoldsNoSet()
		{
			var actor = StubActor(10, WPos.Zero);
			var source = Source(actor, VehicleAmounts);
			var produced = StubActor(11, new WPos(500, 0, 0));

			((INotifyOtherProduction)source).UnitProducedByOther(actor, null, produced, "Vehicle", null);
			Assert.That(((HashSet<Actor>)Get(source, "affectedActors")).Count, Is.Zero);
		}

		[Test]
		public void TheEntryChecksRejectTheOwnAuraAndANonDrivenSource()
		{
			var actor = StubActor(10, WPos.Zero);
			var driven = (IConsumerDrivenAuraSource)Source(actor, VehicleAmounts);
			var legacy = (IConsumerDrivenAuraSource)Source(StubActor(11, WPos.Zero), VehicleAmounts, false);
			var other = StubActor(12, WPos.Zero);
			var state = State(other);

			Assert.That(driven.ConsumerDriven, Is.True);
			Assert.That(legacy.ConsumerDriven, Is.False);
			Assert.That(driven.TryAddConsumer(actor, state), Is.False, "AffectsParent is off: an actor is never charged by its own aura");
			Assert.That(legacy.TryAddConsumer(other, state), Is.False, "a source with its own trigger takes no consumers");
		}

		// ---- the consumer trait ---------------------------------------------------------------------------------------------------

		static PhysicalStateAuraConsumer Consumer(Actor actor, PhysicalState state)
		{
			var info = new PhysicalStateAuraConsumerInfo();
			Set(info, "PhysicalStateName", StateName);
			var trait = new PhysicalStateAuraConsumer(actor, info);
			Set(trait, "state", state);
			return trait;
		}

		static void Enter(PhysicalStateAuraConsumer consumer, Actor a) => Invoke(consumer, "ActorEntered", a);
		static void Exit(PhysicalStateAuraConsumer consumer, Actor a) => Invoke(consumer, "ActorExited", a);

		static void AddSource(World world, Actor actor, object source) => ((TraitDictionary)Get(world, "TraitDict")).AddTrait(actor, source);

		[Test]
		public void ActivationHoldsExactlyOneTriggerAndRevocationRetiresItOnce()
		{
			var map = EmptyMap();
			var world = StubWorld(map);
			var actor = StubActor(1, WPos.Zero, world);
			var trait = Consumer(actor, State(actor));

			Invoke(trait, "TraitEnabled", actor);
			Invoke(trait, "TraitEnabled", actor);
			Assert.That(trait.IsActive, Is.True);
			Assert.That(map.ActiveProximityTriggers, Is.EqualTo(1), "one finding trigger, however often it is enabled");

			Set(trait, "<IsTraitDisabled>k__BackingField", true);
			Invoke(trait, "TraitDisabled", actor);
			Invoke(trait, "TraitDisabled", actor);
			Assert.That(trait.IsActive, Is.False);
			Assert.That(map.ActiveProximityTriggers, Is.Zero);
			Assert.That(map.RemovedProximityTriggers, Is.EqualTo(1), "retired exactly once");
		}

		[Test]
		public void AnInactiveConsumerHoldsNoTrigger()
		{
			var map = EmptyMap();
			var world = StubWorld(map);
			var actor = StubActor(1, WPos.Zero, world, inWorld: false);
			var trait = Consumer(actor, State(actor));

			Invoke(trait, "TraitEnabled", actor);
			Assert.That(trait.IsActive, Is.False, "not in the world");
			Assert.That(map.ActiveProximityTriggers, Is.Zero);

			((INotifyAddedToWorld)trait).AddedToWorld(actor);
			Assert.That(trait.IsActive, Is.False, "still not in the world");
		}

		[Test]
		public void EnteringJoinsEveryDrivenSourceOfTheStateAndExitingLeavesThem()
		{
			var world = StubWorld(EmptyMap());
			var self = StubActor(1, WPos.Zero, world);
			var trait = Consumer(self, State(self));

			var neighbour = StubActor(20, new WPos(5000, 0, 0), world);
			var driven = new FakeSource();
			var otherState = new FakeSource("Temperature");
			var legacy = new FakeSource(StateName, false);
			AddSource(world, neighbour, driven);
			AddSource(world, neighbour, otherState);
			AddSource(world, neighbour, legacy);

			Enter(trait, neighbour);
			Enter(trait, neighbour);
			Assert.That(driven.Added, Has.Count.EqualTo(1), "registered once, however often the trigger reports it");
			Assert.That(otherState.Added, Is.Empty, "another state is none of its business");
			Assert.That(legacy.Added, Is.Empty, "a source with its own trigger takes no consumers");
			Assert.That(trait.SourceCount, Is.EqualTo(1));

			Exit(trait, neighbour);
			Exit(trait, neighbour);
			Assert.That(driven.Removed, Has.Count.EqualTo(1));
			Assert.That(trait.SourceCount, Is.Zero);
		}

		[Test]
		public void RetiringTheTriggerUnregistersFromEverySource()
		{
			var map = EmptyMap();
			var world = StubWorld(map);
			var self = StubActor(1, WPos.Zero, world);
			var trait = Consumer(self, State(self));
			Invoke(trait, "TraitEnabled", self);

			var near = StubActor(20, new WPos(5000, 0, 0), world);
			var far = StubActor(21, new WPos(9000, 0, 0), world);
			var a = new FakeSource();
			var b = new FakeSource();
			AddSource(world, near, a);
			AddSource(world, far, b);
			Enter(trait, near);
			Enter(trait, far);
			Assert.That(trait.SourceCount, Is.EqualTo(2));

			Set(trait, "<IsTraitDisabled>k__BackingField", true);
			Invoke(trait, "TraitDisabled", self);
			Assert.That(a.Removed, Does.Contain(self));
			Assert.That(b.Removed, Does.Contain(self));
			Assert.That(trait.SourceCount, Is.Zero);
			Assert.That(map.ActiveProximityTriggers, Is.Zero);
		}

		[Test]
		public void TenThousandGrantAndRevokeCyclesLeaveNothingBehind()
		{
			var map = EmptyMap();
			var world = StubWorld(map);
			var self = StubActor(1, WPos.Zero, world);
			var trait = Consumer(self, State(self));
			var neighbour = StubActor(20, new WPos(5000, 0, 0), world);
			var source = new FakeSource();
			AddSource(world, neighbour, source);

			for (var i = 0; i < 10000; i++)
			{
				Set(trait, "<IsTraitDisabled>k__BackingField", false);
				Invoke(trait, "TraitEnabled", self);
				Enter(trait, neighbour);
				Set(trait, "<IsTraitDisabled>k__BackingField", true);
				Invoke(trait, "TraitDisabled", self);
			}

			Assert.That(map.ActiveProximityTriggers, Is.Zero);
			Assert.That(trait.SourceCount, Is.Zero);
			Assert.That(source.Added.Count, Is.EqualTo(10000));
			Assert.That(source.Removed.Count, Is.EqualTo(10000), "every registration undone exactly once");
			Assert.That(map.CreatedTriggers, Is.EqualTo(10000));
			Assert.That(map.RemovedProximityTriggers, Is.EqualTo(10000));
		}

		// ---- the equivalence list (S23 section 2, "AURA-03 reference oracle") -----------------------------------------------------------

		[Test]
		public void EveryBandEdgeChargesTheTotalOfTheBandsThatCoverIt()
		{
			// Bands are inclusive at their own edge (2000 is still in the 2000 band), the 10-cell gate is strict.
			foreach (var amounts in new[] { VehicleAmounts, InfantryAmounts })
			{
				foreach (var distance in new[] { 0, 1, 1999, 2000, 2001, 3999, 4000, 4001, 5999, 6000, 6001, 7999, 8000, 8001, 9999 })
				{
					var consumer = StubActor(1, new WPos(distance, 0, 0));
					var state = State(consumer);
					var actor = StubActor(10, WPos.Zero);
					var source = Source(actor, amounts);
					Register(source, consumer, state);

					Tick(source, actor);
					Assert.That(state.Value, Is.EqualTo(Expected(amounts, distance)), $"distance {distance}");
					Assert.That(state.Value, Is.GreaterThan(0), $"distance {distance} is inside the 10-cell range");
				}
			}

			Assert.That(Expected(VehicleAmounts, 2000), Is.EqualTo(60), "the table itself: all five bands at 2000");
			Assert.That(Expected(VehicleAmounts, 2001), Is.EqualTo(40), "and four at 2001");
		}

		[Test]
		public void OnlyAnEnemyOfTheSourcesOwnerIsRegisteredAndTheRelationshipIsReadAtEntryOnly()
		{
			var mine = StubPlayer("AuraTestMine");
			var enemy = StubPlayer("AuraTestEnemy");
			var friend = StubPlayer("AuraTestFriend");
			var stranger = StubPlayer("AuraTestStranger");
			mine.EnemyPlayersMask = enemy.PlayerMask;
			mine.AlliedPlayersMask = friend.PlayerMask;

			var actor = StubActor(10, WPos.Zero);
			SetOwner(actor, mine);
			var aura = Source(actor, VehicleAmounts);
			var driven = (IConsumerDrivenAuraSource)aura;

			var a = StubActor(1, new WPos(3000, 0, 0));
			var b = StubActor(2, new WPos(3000, 0, 0));
			var c = StubActor(3, new WPos(3000, 0, 0));
			SetOwner(a, enemy);
			SetOwner(b, friend);
			SetOwner(c, stranger);
			var stateA = State(a);

			Assert.That(driven.TryAddConsumer(a, stateA), Is.True, "an enemy is registered");
			Assert.That(driven.TryAddConsumer(a, stateA), Is.True, "and registering again changes nothing");
			Assert.That(driven.TryAddConsumer(b, State(b)), Is.False, "an ally is not");
			Assert.That(driven.TryAddConsumer(c, State(c)), Is.False, "neither is a neutral player");
			Assert.That(RegisteredCount(aura), Is.EqualTo(1));

			// Captured by a friend while registered: the old set kept it until it left the trigger, so it is still charged;
			// a fresh entry would now see an ally.
			SetOwner(a, friend);
			Tick(aura, actor);
			Assert.That(stateA.Value, Is.EqualTo(40));
			driven.RemoveConsumer(a);
			Assert.That(driven.TryAddConsumer(a, stateA), Is.False);
		}

		[Test]
		public void EachSourceTraitOnAnActorChargesOnItsOwn()
		{
			var consumer = StubActor(1, new WPos(3000, 0, 0));
			var state = State(consumer);
			var actor = StubActor(10, WPos.Zero);
			var vehicle = Source(actor, VehicleAmounts);
			var infantry = Source(actor, InfantryAmounts);
			Register(vehicle, consumer, state);
			Register(infantry, consumer, state);

			Tick(vehicle, actor);
			Tick(infantry, actor);
			Assert.That(state.Value, Is.EqualTo(Expected(VehicleAmounts, 3000) + Expected(InfantryAmounts, 3000)), "40 + 10: two traits, two charges");
		}

		[Test]
		public void APassengerOutOfTheWorldIsNotChargedWhileItStaysRegistered()
		{
			var consumer = StubActor(1, new WPos(3000, 0, 0), inWorld: false);
			var state = State(consumer);
			var actor = StubActor(10, WPos.Zero);
			var source = Source(actor, VehicleAmounts);
			Register(source, consumer, state);

			Tick(source, actor);
			Assert.That(state.Value, Is.Zero, "loaded into a transport: not in the world, not charged");

			typeof(Actor).GetProperty("IsInWorld", Flags).SetValue(consumer, true);
			Tick(source, actor);
			Assert.That(state.Value, Is.EqualTo(40), "unloaded: charged again on the next tick");
		}

		[Test]
		public void ASourceThatLeavesTheWorldKeepsItsRegistrationsAndGatesOnItsNewPosition()
		{
			var consumer = StubActor(1, new WPos(3000, 0, 0));
			var state = State(consumer);
			var actor = StubActor(10, WPos.Zero);
			var source = Source(actor, VehicleAmounts);
			Register(source, consumer, state);

			Tick(source, actor);
			Assert.That(state.Value, Is.EqualTo(40));

			// Loaded into a transport, driven far away and unloaded there. The registration survives (a removal and an
			// addition inside one tick raise no exit or entry event), and the gate follows the position cached on return.
			((INotifyRemovedFromWorld)source).RemovedFromWorld(actor);
			Assert.That(RegisteredCount(source), Is.EqualTo(1));
			MoveTo(actor, new WPos(40000, 0, 0));
			((INotifyAddedToWorld)source).AddedToWorld(actor);
			Tick(source, actor);
			Assert.That(state.Value, Is.EqualTo(40), "out of range at its new place");

			MoveTo(actor, WPos.Zero);
			Tick(source, actor);
			Assert.That(state.Value, Is.EqualTo(80), "back in range: charged");
		}

		[Test]
		public void ADenseFieldChargesTheClosedFormAndAnEmptyFieldDoesNoWork()
		{
			// 1000 sources on a 2000-unit lattice, alternating tables. Every consumer is registered with every source, so the
			// gate alone decides who is charged by whom; the closed form is the sum of each source's band total in range.
			var sources = new List<(Actor Actor, PhysicalStateAura Aura, int[] Amounts)>();
			for (var i = 0; i < 1000; i++)
			{
				var amounts = i % 2 == 0 ? VehicleAmounts : InfantryAmounts;
				var actor = StubActor((uint)(100 + i), new WPos((i % 40) * 2000, (i / 40) * 2000, 0));
				sources.Add((actor, Source(actor, amounts), amounts));
			}

			foreach (var count in new[] { 0, 1, 5, 50 })
			{
				var consumers = new List<(Actor Actor, PhysicalState State)>();
				for (var k = 0; k < count; k++)
				{
					var actor = StubActor((uint)(5000 + k), new WPos(k * 1597 % 78000, k * 2539 % 48000, 0));
					consumers.Add((actor, State(actor)));
				}

				foreach (var source in sources)
					foreach (var consumer in consumers)
						Register(source.Aura, consumer.Actor, consumer.State);

				foreach (var source in sources)
					Tick(source.Aura, source.Actor);

				foreach (var consumer in consumers)
				{
					var expected = 0;
					foreach (var source in sources)
					{
						var d = consumer.Actor.CenterPosition - source.Actor.CenterPosition;
						if (d.HorizontalLengthSquared < 10000L * 10000L)
							expected += ExpectedSq(source.Amounts, d.HorizontalLengthSquared);
					}

					Assert.That(consumer.State.Value, Is.EqualTo(Math.Min(10000, expected)), $"{count} consumers, consumer at {consumer.Actor.CenterPosition}");
				}

				foreach (var source in sources)
				{
					if (count == 0)
						Assert.That(RegisteredCount(source.Aura), Is.Zero, "nobody registered: nothing to query or apply");

					foreach (var consumer in consumers)
						((IConsumerDrivenAuraSource)source.Aura).RemoveConsumer(consumer.Actor);
				}
			}
		}

		// ---- the old trigger path as the oracle -----------------------------------------------------------------------------------

		sealed class Field
		{
			public readonly World World = StubWorld(EmptyMap());
			public readonly List<(Actor Actor, PhysicalStateAura Aura)> Sources = [];
			public readonly List<(Actor Actor, PhysicalState State)> Consumers = [];
		}

		// Three sources owned by one player (vehicle, infantry, vehicle) and three consumers of its enemy: the first is in range of
		// all but the last source, the second of the first two, the third of none. Built once with the old trigger-fed set and
		// once consumer-driven; the entry events the old triggers would have raised are replayed by hand on the old path.
		static Field BuildField(bool consumerDriven)
		{
			var mine = StubPlayer("AuraTestMine");
			var enemy = StubPlayer("AuraTestEnemy");
			mine.EnemyPlayersMask = enemy.PlayerMask;

			var field = new Field();
			var id = 10u;
			foreach (var (position, amounts) in new[]
			{
				(new WPos(0, 0, 0), VehicleAmounts), (new WPos(4000, 0, 0), InfantryAmounts), (new WPos(0, 9000, 0), VehicleAmounts),
			})
			{
				var actor = StubActor(id++, position, field.World);
				SetOwner(actor, mine);
				field.Sources.Add((actor, Source(actor, amounts, consumerDriven)));
			}

			foreach (var position in new[] { new WPos(2500, 1000, 0), new WPos(9000, 0, 0), new WPos(30000, 0, 0) })
			{
				var actor = StubActor(id++, position, field.World);
				SetOwner(actor, enemy);
				var state = State(actor);
				AddSource(field.World, actor, state);
				field.Consumers.Add((actor, state));
			}

			foreach (var (source, aura) in field.Sources)
			{
				foreach (var (consumer, state) in field.Consumers)
				{
					var distance = consumer.CenterPosition - source.CenterPosition;
					if (distance.HorizontalLengthSquared >= 10000L * 10000L)
						continue;

					if (consumerDriven)
						Assert.That(((IConsumerDrivenAuraSource)aura).TryAddConsumer(consumer, state), Is.True);
					else
						Invoke(aura, "ActorEntered", consumer);
				}
			}

			return field;
		}

		[Test]
		public void TheConsumerDrivenPathMatchesTheOldTriggerPathTickForTick()
		{
			var oldPath = BuildField(false);
			var newPath = BuildField(true);
			var fields = new[] { oldPath, newPath };

			for (var tick = 0; tick < 40; tick++)
			{
				// A source drives 500 further away (past the move threshold, still in range of the consumers it serves).
				if (tick == 10)
					foreach (var field in fields)
						MoveTo(field.Sources[1].Actor, new WPos(4500, 0, 0));

				// A source is switched off for good.
				if (tick == 25)
					foreach (var field in fields)
						SetDisabled(field.Sources[0].Aura, field.Sources[0].Actor, true);

				foreach (var field in fields)
					foreach (var (actor, aura) in field.Sources)
						Tick(aura, actor);

				for (var c = 0; c < oldPath.Consumers.Count; c++)
					Assert.That(newPath.Consumers[c].State.Value, Is.EqualTo(oldPath.Consumers[c].State.Value), $"consumer {c} after tick {tick}");
			}

			Assert.That(oldPath.Consumers[0].State.Value, Is.GreaterThan(0), "the field really charged the first consumer");
			Assert.That(oldPath.Consumers[1].State.Value, Is.GreaterThan(0), "and the second");
			Assert.That(oldPath.Consumers[2].State.Value, Is.Zero, "the far consumer is in range of nobody");
		}

		// ---- S24 section 3 additions (S24_RULING_01 item 3) -----------------------------------------------------------------------

		sealed class StateRecorder : INotifyPhysicalStateChanged
		{
			public readonly List<(int Old, int New)> Calls = [];

			void INotifyPhysicalStateChanged.PhysicalStateChanged(Actor self, PhysicalState physicalState, int oldValue, int newValue) =>
				Calls.Add((oldValue, newValue));
		}

		static StateRecorder Record(PhysicalState state)
		{
			var recorder = new StateRecorder();
			Set(state, "notifyPhysicalStateChanged", new INotifyPhysicalStateChanged[] { recorder });
			return recorder;
		}

		// The stub map's single bin, so that ActorMap.ActorsInBox finds the actors put there.
		static void AddToBin(ActorMap map, Actor actor)
		{
			var bin = ((Array)Get(map, "bins")).GetValue(0);
			((List<Actor>)bin.GetType().GetField("Actors").GetValue(bin)).Add(actor);
		}

		[Test]
		public void EachSourceIsItsOwnApplyChangeInItsOwnPhaseNeverPreSummed()
		{
			// 40 from the vehicle at 3000, 3 from the infantry at 7000.
			foreach (var vehicleFirst in new[] { true, false })
			{
				var consumer = StubActor(1, WPos.Zero);
				var state = State(consumer);
				var recorder = Record(state);
				var vehicleActor = StubActor(10, new WPos(3000, 0, 0));
				var infantryActor = StubActor(11, new WPos(7000, 0, 0));
				var vehicle = Source(vehicleActor, VehicleAmounts);
				var infantry = Source(infantryActor, InfantryAmounts);
				Register(vehicle, consumer, state);
				Register(infantry, consumer, state);

				if (vehicleFirst)
				{
					Tick(vehicle, vehicleActor);
					Tick(infantry, infantryActor);
					Assert.That(recorder.Calls, Is.EqualTo(new[] { (0, 40), (40, 43) }), "two callbacks, in the phase order of the sources");
					Assert.That(state.SourceActor, Is.SameAs(vehicleActor), "the first mover keeps the attribution");
				}
				else
				{
					Tick(infantry, infantryActor);
					Tick(vehicle, vehicleActor);
					Assert.That(recorder.Calls, Is.EqualTo(new[] { (0, 3), (3, 43) }));
					Assert.That(state.SourceActor, Is.SameAs(infantryActor));
				}

				Assert.That(state.Value, Is.EqualTo(43));
			}
		}

		[Test]
		public void SeparateAndSummedContributionsAgreeOnlyForThePositiveUnscaledTablesOfTheLoadedConfigs()
		{
			// The loaded EnemyProximity state is not relative to health, applies no damage modifiers and every amount of every table is
			// positive, so one clamp at the maximum is the only nonlinearity and sequential and summed application end on the same value.
			// The code still applies each contribution separately: the callback count, the attribution and any health-scaled or negative
			// table would differ (two +1 scaled by 1/2 separately give 0 + 0, summed they give 1).
			foreach (var start in new[] { 0, 9970, 9980, 9995, 10000 })
			{
				foreach (var set in new[] { new[] { 40, 3, 20 }, new[] { 60, 60, 60 }, new[] { 5, 5, 5 } })
				{
					var separate = State(StubActor(1, WPos.Zero));
					separate.Value = start;
					var total = 0;
					foreach (var amount in set)
					{
						separate.ApplyChange(amount);
						total += amount;
					}

					var summed = State(StubActor(2, WPos.Zero));
					summed.Value = start;
					summed.ApplyChange(total);
					Assert.That(separate.Value, Is.EqualTo(summed.Value), $"start {start}, total {total}");
				}
			}
		}

		[Test]
		public void AFastToggleBetweenTwoSourceTicksCostsNothingAndTheNextEnabledTickIsOneContribution()
		{
			var consumer = StubActor(1, WPos.Zero);
			var state = State(consumer);
			var recorder = Record(state);
			var actor = StubActor(10, new WPos(3000, 0, 0));
			var source = Source(actor, VehicleAmounts);
			Register(source, consumer, state);

			Tick(source, actor);
			Assert.That(state.Value, Is.EqualTo(40), "the registered target is charged once");

			// The governing expression goes false and true again before the source ticks; target and geometry are stationary.
			SetDisabled(source, actor, true);
			SetDisabled(source, actor, false);
			Tick(source, actor);
			Assert.That(state.Value, Is.EqualTo(80), "exactly one more contribution on the first enabled tick");
			Assert.That(recorder.Calls, Is.EqualTo(new[] { (0, 40), (40, 80) }));
			Assert.That(RegisteredCount(source), Is.EqualTo(1));
		}

		[Test]
		public void ASourceDisabledThroughATickAndATransitResumeWithOneContributionEach()
		{
			var consumer = StubActor(1, WPos.Zero);
			var state = State(consumer);
			var actor = StubActor(10, new WPos(3000, 0, 0));
			var mine = StubPlayer("AuraTestMine");
			var enemy = StubPlayer("AuraTestEnemy");
			mine.EnemyPlayersMask = enemy.PlayerMask;
			SetOwner(actor, mine);
			SetOwner(consumer, enemy);
			var source = Source(actor, VehicleAmounts);
			var driven = (IConsumerDrivenAuraSource)source;
			Register(source, consumer, state);

			Tick(source, actor);
			SetDisabled(source, actor, true);
			Tick(source, actor);
			Assert.That(state.Value, Is.EqualTo(40), "nothing while disabled through a source tick");
			SetDisabled(source, actor, false);
			Tick(source, actor);
			Assert.That(state.Value, Is.EqualTo(80));

			// A transit: the target leaves the reach (its trigger reports the exit) and comes back (the entry), one contribution per tick inside.
			driven.RemoveConsumer(consumer);
			MoveTo(consumer, new WPos(30000, 0, 0));
			Tick(source, actor);
			MoveTo(consumer, WPos.Zero);
			Assert.That(driven.TryAddConsumer(consumer, state), Is.True);
			Tick(source, actor);
			Assert.That(state.Value, Is.EqualTo(120));
		}

		[Test]
		public void ADisabledSpellKeepsTheIntervalPhaseOfTheSource()
		{
			var consumer = StubActor(1, WPos.Zero);
			var state = State(consumer);
			var actor = StubActor(10, new WPos(3000, 0, 0));
			var source = Source(actor, VehicleAmounts, interval: 3);
			Register(source, consumer, state);

			Tick(source, actor);
			Tick(source, actor);
			Assert.That(state.Value, Is.Zero, "two enabled ticks of an interval of three");

			SetDisabled(source, actor, true);
			Tick(source, actor);
			Tick(source, actor);
			Tick(source, actor);
			Assert.That(state.Value, Is.Zero, "disabled ticks do not advance the phase");

			SetDisabled(source, actor, false);
			Tick(source, actor);
			Assert.That(state.Value, Is.EqualTo(40), "the third enabled tick fires: the phase survived the disabled spell, like the old aura");
		}

		[Test]
		public void TheLegacyTriggerPathLosesAFastToggledSourceUntilReentryAndTheDrivenPathDoesNot()
		{
			// Characterisation of the reproduced S24 defect, kept only while the trigger path exists: disable and re-enable before the
			// next source tick clears the trigger-fed set, the trigger's membership does not change, so no entry is raised again.
			var legacy = BuildField(false);
			var driven = BuildField(true);
			foreach (var field in new[] { legacy, driven })
			{
				foreach (var (actor, aura) in field.Sources)
					Tick(aura, actor);

				SetDisabled(field.Sources[0].Aura, field.Sources[0].Actor, true);
				SetDisabled(field.Sources[0].Aura, field.Sources[0].Actor, false);
			}

			var before = new[] { legacy.Consumers[0].State.Value, driven.Consumers[0].State.Value };
			Assert.That(before[1], Is.EqualTo(before[0]), "equal until the toggle");

			foreach (var field in new[] { legacy, driven })
				foreach (var (actor, aura) in field.Sources)
					Tick(aura, actor);

			var distance = driven.Consumers[0].Actor.CenterPosition - driven.Sources[0].Actor.CenterPosition;
			var lost = ExpectedSq(VehicleAmounts, distance.HorizontalLengthSquared);
			Assert.That(lost, Is.GreaterThan(0), "the toggled source reaches the first consumer");
			Assert.That(driven.Consumers[0].State.Value - legacy.Consumers[0].State.Value, Is.EqualTo(lost),
				"the old path skips exactly the toggled source's contribution, the driven path charges it");
		}

		[Test]
		public void FirstAndLastActiveTicksWithSeveralSourcesStartFromZeroAndKeepTheFirstMoversAttribution()
		{
			// The first-active-tick rule: no history is built before registration (nothing is charged while no consumer trait is active),
			// the first charge is the first source tick after registration, and the old relaxation delay starts at that charge.
			var consumer = StubActor(1, WPos.Zero);
			var state = State(consumer);
			var recorder = Record(state);
			var nearActor = StubActor(10, new WPos(3000, 0, 0));
			var farActor = StubActor(11, new WPos(7000, 0, 0));
			var near = Source(nearActor, VehicleAmounts);
			var far = Source(farActor, InfantryAmounts);

			Tick(near, nearActor);
			Tick(far, farActor);
			Assert.That(state.Value, Is.Zero, "not registered: no charge, no callback, no attribution");
			Assert.That(recorder.Calls, Is.Empty);
			Assert.That(state.SourceActor, Is.Null);

			Register(far, consumer, state);
			Tick(near, nearActor);
			Tick(far, farActor);
			Assert.That(state.Value, Is.EqualTo(3));
			Assert.That(state.SourceActor, Is.SameAs(farActor));
			Assert.That(state.RelaxationDelayTicks, Is.EqualTo(10));

			Register(near, consumer, state);
			Tick(near, nearActor);
			Tick(far, farActor);
			Assert.That(state.Value, Is.EqualTo(46), "3 + 40 + 3");
			Assert.That(state.SourceActor, Is.SameAs(farActor), "the first mover keeps the attribution while the value stays above the baseline");

			((IConsumerDrivenAuraSource)far).RemoveConsumer(consumer);
			((IConsumerDrivenAuraSource)near).RemoveConsumer(consumer);
			Tick(near, nearActor);
			Tick(far, farActor);
			Assert.That(state.Value, Is.EqualTo(46), "the last active tick was the previous one");
			Assert.That(recorder.Calls, Is.EqualTo(new[] { (0, 3), (3, 43), (43, 46) }));
		}

		[Test]
		public void ACapturedConsumerReadsItsRelationshipAgainOnReentryAllyToEnemyAndBack()
		{
			var mine = StubPlayer("AuraTestMine");
			var enemy = StubPlayer("AuraTestEnemy");
			var friend = StubPlayer("AuraTestFriend");
			mine.EnemyPlayersMask = enemy.PlayerMask;
			mine.AlliedPlayersMask = friend.PlayerMask;

			var world = StubWorld(EmptyMap());
			var sourceActor = StubActor(10, WPos.Zero, world);
			SetOwner(sourceActor, mine);
			var aura = Source(sourceActor, VehicleAmounts);
			AddSource(world, sourceActor, aura);

			var target = StubActor(1, new WPos(3000, 0, 0), world);
			SetOwner(target, friend);
			var state = State(target);
			var trait = Consumer(target, state);
			Invoke(trait, "TraitEnabled", target);

			// The finding trigger reports the source: an ally is not registered.
			Enter(trait, sourceActor);
			Tick(aura, sourceActor);
			Assert.That(state.Value, Is.Zero);
			Assert.That(trait.SourceCount, Is.Zero);

			// Captured by the enemy: Actor.ChangeOwnerSync removes it from the world, changes the owner and adds it again; the consumer's
			// new trigger reports the source on its first scan.
			((INotifyRemovedFromWorld)trait).RemovedFromWorld(target);
			SetOwner(target, enemy);
			((INotifyAddedToWorld)trait).AddedToWorld(target);
			Enter(trait, sourceActor);
			Tick(aura, sourceActor);
			Assert.That(state.Value, Is.EqualTo(40), "enemy now: charged");
			Assert.That(trait.SourceCount, Is.EqualTo(1));

			// And back to a friend: unregistered at the removal, not registered again.
			((INotifyRemovedFromWorld)trait).RemovedFromWorld(target);
			Assert.That(RegisteredCount(aura), Is.Zero);
			SetOwner(target, friend);
			((INotifyAddedToWorld)trait).AddedToWorld(target);
			Enter(trait, sourceActor);
			Tick(aura, sourceActor);
			Assert.That(state.Value, Is.EqualTo(40), "ally again: nothing more");
			Assert.That(trait.SourceCount, Is.Zero);
		}

		[Test]
		public void ACapturedSourceReadsItsRelationshipsAgainWhenItIsAddedBack()
		{
			var mine = StubPlayer("AuraTestMine");
			var enemy = StubPlayer("AuraTestEnemy");
			var friend = StubPlayer("AuraTestFriend");
			mine.EnemyPlayersMask = enemy.PlayerMask;
			mine.AlliedPlayersMask = friend.PlayerMask;
			enemy.EnemyPlayersMask = mine.PlayerMask.Union(friend.PlayerMask);

			var map = EmptyMap();
			var world = StubWorld(map);
			var sourceActor = StubActor(10, WPos.Zero, world);
			SetOwner(sourceActor, mine);
			var aura = Source(sourceActor, VehicleAmounts);
			AddSource(world, sourceActor, aura);

			// Two active consumers in reach: an enemy of the source's owner and an ally of it.
			var foe = StubActor(1, new WPos(3000, 0, 0), world);
			var ally = StubActor(2, new WPos(4000, 0, 0), world);
			SetOwner(foe, enemy);
			SetOwner(ally, friend);
			var foeState = State(foe);
			var allyState = State(ally);
			var foeTrait = Consumer(foe, foeState);
			var allyTrait = Consumer(ally, allyState);
			foreach (var (actor, trait) in new[] { (foe, foeTrait), (ally, allyTrait) })
			{
				AddSource(world, actor, trait);
				AddToBin(map, actor);
				Invoke(trait, "TraitEnabled", actor);
			}

			Enter(foeTrait, sourceActor);
			Enter(allyTrait, sourceActor);
			Tick(aura, sourceActor);
			Assert.That(foeState.Value, Is.EqualTo(Expected(VehicleAmounts, 3000)), "the enemy is charged");
			Assert.That(allyState.Value, Is.Zero, "the ally is not");

			// The source is captured by the enemy's side: it leaves the world, changes owner and returns inside one tick, so no consumer
			// trigger reports anything. The source finds its consumers again by itself.
			((INotifyRemovedFromWorld)aura).RemovedFromWorld(sourceActor);
			SetOwner(sourceActor, enemy);
			((INotifyOwnerChanged)aura).OnOwnerChanged(sourceActor, mine, enemy);
			((INotifyAddedToWorld)aura).AddedToWorld(sourceActor);

			Assert.That(RegisteredCount(aura), Is.EqualTo(1), "the former enemy is now an ally of the source's owner, the former ally an enemy");
			Tick(aura, sourceActor);
			Assert.That(foeState.Value, Is.EqualTo(Expected(VehicleAmounts, 3000)), "no longer charged");
			Assert.That(allyState.Value, Is.EqualTo(Expected(VehicleAmounts, 4000)), "now charged");
			Assert.That(foeTrait.SourceCount, Is.Zero);
			Assert.That(allyTrait.SourceCount, Is.EqualTo(1));

			// An owner change of a source that is not consumer-driven does nothing here.
			var legacyActor = StubActor(11, WPos.Zero, world);
			SetOwner(legacyActor, mine);
			var legacy = Source(legacyActor, VehicleAmounts, false);
			((INotifyOwnerChanged)legacy).OnOwnerChanged(legacyActor, mine, enemy);
			Assert.That((bool)Get(legacy, "ownerChanged"), Is.False);
		}

		[Test]
		public void TheReachRulesAcceptTheLoadedConfigAndRejectWhatCouldLoseConsumers()
		{
			var move = new WDist(256);
			var padding = new WDist(512);
			var ten = new WDist(10000);

			Assert.That(PhysicalStateAuraConsumerInfo.CheckReach(ten, move, ten, padding, move), Is.Null, "the loaded EnemyProximity config: 10000 + 512 + 512 <= 10000 + 2048");
			Assert.That(PhysicalStateAuraConsumerInfo.CheckReach(new WDist(3000), move, new WDist(3000), padding, move), Is.Null, "a smaller aura with an equally small consumer");

			Assert.That(PhysicalStateAuraConsumerInfo.CheckReach(new WDist(10001), move, ten, padding, move), Does.Contain("smaller"), "the consumer does not reach the source");
			Assert.That(PhysicalStateAuraConsumerInfo.CheckReach(ten, move, ten, new WDist(3000), move), Does.Contain("re-find"), "padding too large for the re-find box");
			Assert.That(PhysicalStateAuraConsumerInfo.CheckReach(new WDist(8000), move, ten, padding, move), Does.Contain("re-find"),
				"a source with a much smaller reach than its consumer's Range loses consumers after a capture");
			Assert.That(PhysicalStateAuraConsumerInfo.CheckReach(ten, new WDist(1024), ten, padding, new WDist(1024)), Does.Contain("re-find"), "large move thresholds eat the margin");
		}
	}
}
