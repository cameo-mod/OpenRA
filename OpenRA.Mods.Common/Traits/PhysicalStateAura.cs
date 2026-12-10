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
using System.Linq;
using OpenRA.Primitives;
using OpenRA.Traits;

namespace OpenRA.Mods.Common.Traits
{
	[Desc("Applies continuous changes to a named PhysicalState of actors within range.")]
	public class PhysicalStateAuraInfo : ConditionalTraitInfo
	{
		[FieldLoader.Require]
		[Desc("Name of the PhysicalState to modify on nearby actors.")]
		public readonly string PhysicalStateName = null;

		[Desc("Amount to add per tick to the PhysicalState. Can be negative to subtract.")]
		public readonly int AmountPerTick = 1;

		[Desc("The range in which to affect actors.")]
		public readonly WDist Range = WDist.FromCells(3);

		[Desc("The maximum vertical range above terrain to affect actors.",
		"Ignored if 0 (actors are affected regardless of vertical distance).")]
		public readonly WDist MaximumVerticalOffset = WDist.Zero;

		[Desc("What player relationships are affected.")]
		public readonly PlayerRelationship ValidRelationships = PlayerRelationship.Enemy;

		[Desc("Whether to affect the actor that has this aura.")]
		public readonly bool AffectsParent = false;

		[Desc("Tick interval for applying the effect.")]
		public readonly int Interval = 25;

		[Desc("If > 0, only move the proximity trigger when the source moves by more than this distance.",
		"Reduces per-tick ActorMap re-scans for mobile aura sources. Matches RevealsShroud's default.")]
		public readonly WDist MoveRecalculationThreshold = new(256);

		[Desc("Optional distance-falloff table that lets ONE aura reproduce a multi-tier gradient.",
		"When set, the proximity trigger uses the largest FalloffRanges entry, and each affected actor",
		"receives the SUM of FalloffAmounts whose paired FalloffRanges is >= the actor's horizontal",
		"distance from the source. Overrides Range and AmountPerTick when non-empty.")]
		public readonly WDist[] FalloffRanges = null;

		[Desc("Per-band amounts paired one-to-one with FalloffRanges. Must be the same length.")]
		public readonly int[] FalloffAmounts = null;

		[Desc("AURA-03: take the targets from consumers (PhysicalStateAuraConsumer) instead of an own proximity trigger.",
			"The source keeps its band table, Interval, enabled state and apply timing, but holds no ActorMap trigger and",
			"scans nothing; only actors with an ACTIVE consumer trait that came within reach are charged.",
			"False (the default) is the original trigger-per-source behaviour.")]
		public readonly bool ConsumerDriven = false;

		// AURA-03: how far beyond its own reach a consumer-driven source looks for consumers when its owner changed
		// (see PhysicalStateAura.RefindConsumers and PhysicalStateAuraConsumerInfo.CheckReach).
		public const int RefindMargin = 2048;

		public bool UseFalloff { get; private set; }
		public WDist FalloffMaxRange { get; private set; }
		long[] falloffRangesSq;

		public override void RulesetLoaded(Ruleset rules, ActorInfo ai)
		{
			base.RulesetLoaded(rules, ai);

			if (FalloffRanges != null && FalloffRanges.Length > 0)
			{
				if (FalloffAmounts == null || FalloffAmounts.Length != FalloffRanges.Length)
					throw new YamlException($"{nameof(PhysicalStateAura)}: FalloffRanges and FalloffAmounts must have the same number of entries.");

				UseFalloff = true;
				falloffRangesSq = FalloffRanges.Select(r => (long)r.Length * r.Length).ToArray();
				FalloffMaxRange = FalloffRanges.Aggregate(WDist.Zero, (max, r) => r > max ? r : max);
			}

			// AURA-03: a driven source on an actor that also carries a consumer of its state must be reachable by it and re-findable
			// after an owner change. Only the same actor is checked here; the loaded config puts both on ^EnemyInProximity.
			if (ConsumerDriven && ai != null)
			{
				var reach = UseFalloff ? FalloffMaxRange : Range;
				foreach (var consumer in ai.TraitInfos<PhysicalStateAuraConsumerInfo>())
				{
					if (consumer.PhysicalStateName != PhysicalStateName)
						continue;

					var problem = PhysicalStateAuraConsumerInfo.CheckReach(reach, MoveRecalculationThreshold, consumer.Range, consumer.Padding, consumer.MoveRecalculationThreshold);
					if (problem != null)
						throw new YamlException($"{nameof(PhysicalStateAura)} on {ai.Name}: {problem}");
				}
			}
		}

		// Sum of every band whose range covers the given horizontal distance, reproducing the old
		// stacked-tier step gradient (e.g. 4 / 12 / 24 / 40 / 60) from a single aura.
		public int AmountForDistanceSq(long horizontalDistanceSq)
		{
			var total = 0;
			for (var i = 0; i < falloffRangesSq.Length; i++)
				if (falloffRangesSq[i] >= horizontalDistanceSq)
					total += FalloffAmounts[i];

			return total;
		}

		public override object Create(ActorInitializer init) { return new PhysicalStateAura(init.Self, this); }
	}

	public class PhysicalStateAura : ConditionalTrait<PhysicalStateAuraInfo>,
		ITick, INotifyAddedToWorld, INotifyRemovedFromWorld, INotifyOtherProduction, INotifyMoving, INotifyOwnerChanged, IConsumerDrivenAuraSource
	{
		readonly Actor self;
		readonly HashSet<Actor> affectedActors = new();

		// AURA-03: the consumers this source charges (ConsumerDriven only). Registered by their own trigger, never by a
		// trigger of this source. The scratch list lets the apply loop survive a consumer leaving during the loop.
		readonly Dictionary<Actor, PhysicalState> consumers = new();
		readonly List<KeyValuePair<Actor, PhysicalState>> consumerScratch = new();

		// AURA-03: how far beyond its own range a driven source looks for consumers when its owner changed. The loaded rules
		// guarantee (PhysicalStateAuraConsumerInfo.CheckReach) that every consumer that can hold this source is inside it.
		static readonly WDist RefindMargin = new(PhysicalStateAuraInfo.RefindMargin);

		int proximityTrigger;
		bool triggerRegistered;
		bool ownerChanged;
		int tickCount;
		WPos cachedPosition;
		WDist cachedRange;
		WDist desiredRange;
		WDist cachedVRange;
		WDist desiredVRange;

		WDist EffectiveRange => Info.UseFalloff ? Info.FalloffMaxRange : Info.Range;

		public PhysicalStateAura(Actor self, PhysicalStateAuraInfo info)
			: base(info)
		{
			this.self = self;
			cachedRange = WDist.Zero;
			cachedVRange = WDist.Zero;
		}

		void INotifyAddedToWorld.AddedToWorld(Actor self)
		{
			cachedPosition = self.CenterPosition;
			if (cachedRange.Length > 0)
				RegisterTrigger();

			if (ownerChanged)
			{
				ownerChanged = false;
				RefindConsumers();
			}
		}

		void INotifyRemovedFromWorld.RemovedFromWorld(Actor self)
		{
			RetireTrigger();
			affectedActors.Clear();

			// AURA-03: the registered consumers are kept. A consumer-driven source has no trigger to retire; its consumers leave
			// through their own exit events (the source is no longer in any bin, so the next evaluation of their trigger fires
			// the exit), and a source that is removed and added again within one tick produces no event at all. Clearing here
			// would then lose the registration for good. Nothing is charged while the source is out of the world (it is not
			// ticked), and the gate in ApplyToConsumers re-checks the range against the position cached when it returns.
		}

		// The proximity trigger exists only while the aura has range. A disabled one (range zero) has nobody to
		// find, and every registered trigger is rescanned whenever any actor moves in its bin, so it is
		// registered when the range first becomes non-zero and retired once it has settled at zero.
		// Each trigger is added, moved and retired through these three methods (add once, remove once).
		void RegisterTrigger()
		{
			// AURA-03: a consumer-driven source never owns a trigger; its cachedPosition/cachedRange still follow the
			// same rules below, because they are the geometry the apply gate uses.
			if (Info.ConsumerDriven)
				return;

			proximityTrigger = self.World.ActorMap.AddProximityTrigger(cachedPosition, cachedRange, cachedVRange, ActorEntered, ActorExited);
			triggerRegistered = true;
		}

		void RetireTrigger()
		{
			if (!triggerRegistered)
				return;

			triggerRegistered = false;
			self.World.ActorMap.RemoveProximityTrigger(proximityTrigger);
		}

		void MoveTrigger()
		{
			if (Info.ConsumerDriven)
				return;

			if (triggerRegistered)
				self.World.ActorMap.UpdateProximityTrigger(proximityTrigger, cachedPosition, cachedRange, cachedVRange);
			else if (cachedRange.Length > 0)
				RegisterTrigger();
		}

		protected override void TraitEnabled(Actor self)
		{
			desiredRange = EffectiveRange;
			desiredVRange = Info.MaximumVerticalOffset;
		}

		protected override void TraitDisabled(Actor self)
		{
			desiredRange = WDist.Zero;
			desiredVRange = WDist.Zero;
			affectedActors.Clear();
		}

		void ITick.Tick(Actor self)
		{
			// Disabled and settled at zero range: nothing can be in range, so there is no trigger and no per-tick
			// work. The tick right after the range went to zero does not get here yet: its trigger update
			// has to run its own exit pass first, so the exits keep their timing.
			if (desiredRange.Length == 0 && cachedRange.Length == 0)
			{
				RetireTrigger();
				return;
			}

			var pos = self.CenterPosition;
			var rangeChanged = desiredRange != cachedRange || desiredVRange != cachedVRange;

			// Only move the trigger once the source has travelled past the threshold, sparing a
			// per-tick ActorMap re-scan (and the resulting Dirty re-scan) for every mobile aura source.
			var movedEnough = pos != cachedPosition && (Info.MoveRecalculationThreshold.Length <= 0
				|| (pos - cachedPosition).LengthSquared > Info.MoveRecalculationThreshold.LengthSquared);

			if (rangeChanged || movedEnough)
			{
				cachedPosition = pos;
				cachedRange = desiredRange;
				cachedVRange = desiredVRange;
				MoveTrigger();
			}

			if (IsTraitDisabled || (!Info.UseFalloff && Info.AmountPerTick == 0))
				return;

			if (++tickCount >= Info.Interval)
			{
				tickCount = 0;
				if (Info.ConsumerDriven)
					ApplyToConsumers();
				else
					ApplyEffect();
			}
		}

		void INotifyMoving.MovementTypeChanged(Actor self, MovementType type)
		{
			// Snap the trigger to the exact stop position so a resting aura is never left offset
			// by the sub-threshold remainder skipped while the source was moving.
			if (type == MovementType.None && self.IsInWorld && self.CenterPosition != cachedPosition)
			{
				cachedPosition = self.CenterPosition;
				cachedRange = desiredRange;
				cachedVRange = desiredVRange;
				MoveTrigger();
			}
		}

		void ApplyEffect()
		{
			var actorsToRemove = new List<Actor>();

			foreach (var actor in affectedActors)
			{
				if (actor.Disposed || actor.IsDead)
				{
					actorsToRemove.Add(actor);
					continue;
				}

				var physicalState = actor.TraitsImplementing<PhysicalState>()
					.FirstOrDefault(ps => ps.Name == Info.PhysicalStateName);

				if (physicalState == null)
					continue;

				var amount = Info.UseFalloff
					? Info.AmountForDistanceSq((actor.CenterPosition - self.CenterPosition).HorizontalLengthSquared)
					: Info.AmountPerTick;

				if (amount != 0)
					physicalState.ApplyChange(amount, self);
			}

			foreach (var actor in actorsToRemove)
				affectedActors.Remove(actor);
		}

		// AURA-03. The geometry the source's own proximity trigger would have used: the actor is in the world and passes
		// the shared ActorMap.IsWithinProximity predicate (the one FillProximityActors, ProximityExternalCondition and
		// UnitProducedByOther use) against the source's cached position and range. The cached position and range follow
		// the same MoveRecalculationThreshold rules in Tick.
		bool InTriggerRange(Actor actor)
		{
			return actor.IsInWorld
				&& ActorMap.IsWithinProximity(self.World.Map, cachedPosition, actor.CenterPosition,
					cachedRange.LengthSquared, cachedVRange.LengthSquared);
		}

		// AURA-03: the same per-target step as ApplyEffect (the source's own table, ApplyChange(amount, source) in the
		// source's own tick), applied to the registered consumers instead of a trigger-fed set.
		void ApplyToConsumers()
		{
			if (consumers.Count == 0)
				return;

			// A condition change caused by one consumer's new value can make another consumer leave; iterate a copy.
			consumerScratch.Clear();
			foreach (var kv in consumers)
				consumerScratch.Add(kv);

			foreach (var kv in consumerScratch)
			{
				var actor = kv.Key;
				if (actor.Disposed || actor.IsDead)
				{
					consumers.Remove(actor);
					continue;
				}

				if (!consumers.ContainsKey(actor) || !InTriggerRange(actor))
					continue;

				var amount = Info.UseFalloff
					? Info.AmountForDistanceSq((actor.CenterPosition - self.CenterPosition).HorizontalLengthSquared)
					: Info.AmountPerTick;

				if (amount != 0)
					kv.Value.ApplyChange(amount, self);
			}

			consumerScratch.Clear();
		}

		// AURA-03. Actor.ChangeOwnerSync removes the actor from the world, changes the owner and adds it again. The old trigger path
		// re-read every relationship afterwards (retiring the trigger on removal and creating a new one on the re-add reports every
		// actor in reach as a new entry). A consumer's finding trigger sees nothing when the source leaves and returns inside one
		// tick, so a driven source re-finds its consumers itself, once, when it is added back after an owner change. Ownership
		// changes are rare, so a box query here costs nothing per tick.
		void INotifyOwnerChanged.OnOwnerChanged(Actor self, Player oldOwner, Player newOwner)
		{
			if (Info.ConsumerDriven)
				ownerChanged = true;
		}

		void RefindConsumers()
		{
			consumers.Clear();

			var reach = EffectiveRange + RefindMargin;
			var delta = new WVec(reach, reach, WDist.Zero);
			foreach (var a in self.World.ActorMap.ActorsInBox(cachedPosition - delta, cachedPosition + delta))
				a.TraitOrDefault<PhysicalStateAuraConsumer>()?.Rejoin(self);
		}

		string IConsumerDrivenAuraSource.AuraPhysicalStateName => Info.PhysicalStateName;
		bool IConsumerDrivenAuraSource.ConsumerDriven => Info.ConsumerDriven;

		// The same entry checks as ActorEntered (disposed, own aura, relationship at entry), for a consumer found by its own trigger.
		bool IConsumerDrivenAuraSource.TryAddConsumer(Actor consumer, PhysicalState state)
		{
			if (!Info.ConsumerDriven || consumer.Disposed || self.Disposed)
				return false;

			if (consumer == self && !Info.AffectsParent)
				return false;

			if (consumers.ContainsKey(consumer))
				return true;

			if (!Info.ValidRelationships.HasRelationship(self.Owner.RelationshipWith(consumer.Owner)))
				return false;

			consumers.Add(consumer, state);
			return true;
		}

		void IConsumerDrivenAuraSource.RemoveConsumer(Actor consumer)
		{
			consumers.Remove(consumer);
		}

		void ActorEntered(Actor a)
		{
			if (a.Disposed || self.Disposed)
				return;

			if (a == self && !Info.AffectsParent)
				return;

			if (affectedActors.Contains(a))
				return;

			var relationship = self.Owner.RelationshipWith(a.Owner);
			if (!Info.ValidRelationships.HasRelationship(relationship))
				return;

			var physicalState = a.TraitsImplementing<PhysicalState>()
				.FirstOrDefault(ps => ps.Name == Info.PhysicalStateName);

			if (physicalState != null)
				affectedActors.Add(a);
		}

		void ActorExited(Actor a)
		{
			affectedActors.Remove(a);
		}

		void INotifyOtherProduction.UnitProducedByOther(Actor self, Actor producer, Actor produced, string productionType, TypeDictionary init)
		{
			// AURA-03: a consumer-driven source has no set; a produced consumer registers through its own trigger.
			// (It also has no trigger, so the triggerRegistered check below would return anyway; this keeps the intent explicit.)
			if (Info.ConsumerDriven)
				return;

			if (IsTraitDisabled || !triggerRegistered || !produced.IsInWorld || produced.OccupiesSpace == null)
				return;

			if (ActorMap.IsWithinProximity(self.World.Map, cachedPosition, produced.CenterPosition,
				cachedRange.LengthSquared, cachedVRange.LengthSquared))
				ActorEntered(produced);
		}
	}
}
