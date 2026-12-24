using System;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using OpenRA.Mods.Common.Traits;
using OpenRA.Traits;

namespace OpenRA.Test
{
	[TestFixture]
	public sealed class ProximityExternalConditionTest
	{
		const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

		// Actors are equal by ActorID; Disposed has a private setter.
		static Actor ActorStub(uint id, bool disposed)
		{
			var actor = (Actor)RuntimeHelpers.GetUninitializedObject(typeof(Actor));
			typeof(Actor).GetField("ActorID", Flags).SetValue(actor, id);
			typeof(Actor).GetProperty("Disposed", Flags).SetValue(actor, disposed);
			return actor;
		}

		static ProximityExternalCondition Trait() => new(null, new ProximityExternalConditionInfo());

		static Dictionary<Actor, int> Tokens(ProximityExternalCondition trait) =>
			(Dictionary<Actor, int>)typeof(ProximityExternalCondition).GetField("tokens", Flags).GetValue(trait);

		static void Exit(ProximityExternalCondition trait, Actor actor) =>
			typeof(ProximityExternalCondition).GetMethod("ActorExited", Flags).Invoke(trait, [actor]);

		sealed class Occupancy(WPos position) : IOccupySpace
		{
			WPos IOccupySpace.CenterPosition => position;
			CPos IOccupySpace.TopLeft => CPos.Zero;
			(CPos Cell, SubCell SubCell)[] IOccupySpace.OccupiedCells() => [];
		}

		static void SetField(object target, string name, object value)
		{
			// World's settable members are auto-properties (LEAK_CUT_01), so fall back to the backing field.
			var field = target.GetType().GetField(name, Flags) ?? target.GetType().GetField($"<{name}>k__BackingField", Flags);
			Assert.That(field, Is.Not.Null, $"{target.GetType().Name}.{name}");
			field.SetValue(target, value);
		}

		static (Actor Source, Actor Target) CallbackActors(WPos position)
		{
			var map = (Map)RuntimeHelpers.GetUninitializedObject(typeof(Map));
			SetField(map, "Grid", new MapGrid(new MiniYaml(null)));
			var world = (World)RuntimeHelpers.GetUninitializedObject(typeof(World));
			SetField(world, "Map", map);
			var source = ActorStub(1, false);
			SetField(source, "World", world);
			SetField(source, "<OccupiesSpace>k__BackingField", new Occupancy(WPos.Zero));
			var target = ActorStub(2, false);
			SetField(target, "<OccupiesSpace>k__BackingField", new Occupancy(position));
			typeof(Actor).GetProperty("IsInWorld", Flags).SetValue(target, true);
			return (source, target);
		}

		static void RegisterFixtureTrigger(object trait, WDist range, WDist verticalRange)
		{
			SetField(trait, "triggerRegistered", true);
			SetField(trait, "cachedRange", range);
			SetField(trait, "cachedVRange", verticalRange);
		}

		static (ProximityExternalCondition Trait, Actor Source, Actor Target) CallbackFixture(WPos position)
		{
			var (source, target) = CallbackActors(position);
			var info = new ProximityExternalConditionInfo();
			SetField(info, nameof(info.MaximumVerticalOffset), new WDist(128));
			var trait = new ProximityExternalCondition(source, info);
			RegisterFixtureTrigger(trait, info.Range, info.MaximumVerticalOffset);
			return (trait, source, target);
		}

		// Owner is deliberately unset. Reaching relationship/grant evaluation for any of these
		// rejected candidates fails the test, even when a missing ExternalCondition would hide the bug.
		[TestCase(3072, 0)]
		[TestCase(1, 129)]
		public void ProductionRejectsTheHorizontalEdgeAndTargetsAboveTheVerticalLimit(int x, int z)
		{
			var (trait, source, target) = CallbackFixture(new WPos(x, 0, z));
			trait.UnitProducedByOther(source, source, target, null, null);
			Assert.That(Tokens(trait), Is.Empty);
		}

		[TestCase(3072, 0)]
		[TestCase(1, 129)]
		public void PhysicalStateAuraRejectsProductionOutsideTheTrigger(int x, int z)
		{
			var (source, target) = CallbackActors(new WPos(x, 0, z));
			var info = new PhysicalStateAuraInfo();
			SetField(info, nameof(info.MaximumVerticalOffset), new WDist(128));
			var aura = new PhysicalStateAura(source, info);
			RegisterFixtureTrigger(aura, info.Range, info.MaximumVerticalOffset);
			((INotifyOtherProduction)aura).UnitProducedByOther(source, source, target, null, null);
			var affected = (HashSet<Actor>)typeof(PhysicalStateAura).GetField("affectedActors", Flags).GetValue(aura);
			Assert.That(affected, Is.Empty);
		}

		[Test]
		public void OwnerChangeDoesNotGrantAtTheHorizontalEdge()
		{
			var (trait, _, target) = CallbackFixture(new WPos(WDist.FromCells(3).Length, 0, 0));
			typeof(Actor).GetProperty("IsInWorld", Flags).SetValue(target, false);
			((INotifyProximityOwnerChanged)trait).OnProximityOwnerChanged(target, null, null);
			Assert.That(Tokens(trait), Is.Empty);
		}

		[Test]
		public void ASecondProductionNotificationKeepsTheExistingToken()
		{
			var (trait, source, target) = CallbackFixture(new WPos(1, 0, 0));
			var tokens = Tokens(trait);
			tokens.Add(target, 42);
			trait.UnitProducedByOther(source, source, target, null, null);
			Assert.That(tokens[target], Is.EqualTo(42));
			Assert.That(tokens, Has.Count.EqualTo(1));
		}

		static (ProximityExternalCondition Trait, Actor Source, Actor Target, ActorMap Map) GrantFixture()
		{
			var (source, target) = CallbackActors(new WPos(1, 0, 0));
			var world = source.World;
			var actorMap = ActorMapTriggerLifecycleTest.EmptyMap();
			SetField(world, "ActorMap", actorMap);
			var traitDictField = typeof(World).GetField("TraitDict", Flags);
			var traitDict = Activator.CreateInstance(traitDictField.FieldType, true);
			traitDictField.SetValue(world, traitDict);
			SetField(target, "World", world);
			foreach (var name in new[] { "conditionStates", "conditionTokens", "conditionCache" })
			{
				var field = typeof(Actor).GetField(name, Flags);
				field.SetValue(target, Activator.CreateInstance(field.FieldType));
			}

			SetField(target, "nextConditionToken", 1);
			var owner = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
			var ownerProperty = typeof(Actor).GetProperty("Owner", Flags);
			ownerProperty.SetValue(source, owner);
			ownerProperty.SetValue(target, owner);

			const string Condition = "aura";
			var info = new ProximityExternalConditionInfo();
			SetField(info, nameof(info.Condition), Condition);
			var externalInfo = new ExternalConditionInfo();
			SetField(externalInfo, nameof(externalInfo.Condition), Condition);
			traitDict.GetType().GetMethod("AddTrait", Flags).Invoke(traitDict, [target, new ExternalCondition(externalInfo)]);

			var trait = new ProximityExternalCondition(source, info);
			SetField(trait, "cachedRange", info.Range);
			((INotifyAddedToWorld)trait).AddedToWorld(source);
			return (trait, source, target, actorMap);
		}

		[Test]
		public void EligibleProductionGrantsExactlyOneLiveToken()
		{
			var (trait, source, target, _) = GrantFixture();
			trait.UnitProducedByOther(source, source, target, null, null);
			var token = Tokens(trait)[target];
			trait.UnitProducedByOther(source, source, target, null, null);
			Assert.That(Tokens(trait)[target], Is.EqualTo(token));
			Assert.That(target.TokenValid(token), Is.True);
			Assert.That(target.TokenValid(token + 1), Is.False);
		}

		[Test]
		public void LosingTheAllowedRelationshipRevokesTheLiveToken()
		{
			var (trait, source, target, _) = GrantFixture();
			trait.UnitProducedByOther(source, source, target, null, null);
			var token = Tokens(trait)[target];
			var neutral = (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));
			typeof(Actor).GetProperty("Owner", Flags).SetValue(target, neutral);
			((INotifyProximityOwnerChanged)trait).OnProximityOwnerChanged(target, source.Owner, neutral);
			Assert.That(target.TokenValid(token), Is.False);
			Assert.That(Tokens(trait), Is.Empty);
		}

		[TestCase(false)]
		[TestCase(true)]
		public void PreScanGrantIsRevokedWhenTargetLeavesOrTheTriggerIsRemoved(bool removeTrigger)
		{
			var (trait, source, target, map) = GrantFixture();
			trait.UnitProducedByOther(source, source, target, null, null);
			var token = Tokens(trait)[target];
			Assert.That(target.TokenValid(token), Is.True);

			// The production notification ran before the first scan indexed the target.
			SetField(target, "<OccupiesSpace>k__BackingField", new Occupancy(new WPos(4096, 0, 0)));
			if (removeTrigger)
				((INotifyRemovedFromWorld)trait).RemovedFromWorld(source);
			else
				((ITick)map).Tick(null);

			Assert.That(target.TokenValid(token), Is.False);
			Assert.That(Tokens(trait), Is.Empty);
		}

		[Test]
		public void ADisposedActorLeavingTheRangeIsForgottenNotKeptForever()
		{
			var trait = Trait();
			var tokens = Tokens(trait);
			var gone = ActorStub(7, true);
			tokens[gone] = 3;
			tokens[ActorStub(9, true)] = 4;

			Exit(trait, gone);
			Assert.That(tokens.ContainsKey(gone), Is.False, "The dictionary kept a disposed actor's token (the leak).");
			Assert.That(tokens, Has.Count.EqualTo(1));
		}

		[Test]
		public void ExitingTwiceOrForAnActorThatNeverEnteredChangesNothing()
		{
			var trait = Trait();
			var tokens = Tokens(trait);
			var gone = ActorStub(7, true);
			tokens[gone] = 3;

			Exit(trait, gone);
			Assert.DoesNotThrow(() => Exit(trait, gone));
			Assert.DoesNotThrow(() => Exit(trait, ActorStub(8, true)));
			Assert.That(tokens, Is.Empty);
		}
	}
}
