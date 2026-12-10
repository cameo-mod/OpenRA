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
	[Desc("Applies a condition to actors within a specified range.")]
	public class ProximityExternalConditionInfo : ConditionalTraitInfo
	{
		[FieldLoader.Require]
		[Desc("The condition to apply. Must be included in the target actor's ExternalConditions list.")]
		public readonly string Condition = null;

		[Desc("The range to search for actors.")]
		public readonly WDist Range = WDist.FromCells(3);

		[Desc("The maximum vertical range above terrain to search for actors.",
		"Ignored if 0 (actors are selected regardless of vertical distance).")]
		public readonly WDist MaximumVerticalOffset = WDist.Zero;

		[Desc("If > 0, only move the proximity trigger when the source moves by more than this distance.",
		"Larger values reduce per-tick re-scan cost for mobile sources at the cost of the affected set",
		"lagging the source by up to this distance. Matches RevealsShroud's default. Set to 0 to update every tick.")]
		public readonly WDist MoveRecalculationThreshold = new(256);

		[Desc("What player relationships are affected.")]
		public readonly PlayerRelationship ValidRelationships = PlayerRelationship.Ally;

		[Desc("Condition is applied permanently to this actor.")]
		public readonly bool AffectsParent = false;

		public readonly string EnableSound = null;
		public readonly string DisableSound = null;

		public override object Create(ActorInitializer init) { return new ProximityExternalCondition(init.Self, this); }
	}

	public class ProximityExternalCondition : ConditionalTrait<ProximityExternalConditionInfo>,
		ITick, INotifyAddedToWorld, INotifyRemovedFromWorld, INotifyOtherProduction, INotifyProximityOwnerChanged, INotifyMoving
	{
		readonly Actor self;

		readonly Dictionary<Actor, int> tokens = [];

		int proximityTrigger;
		bool triggerRegistered;
		WPos cachedPosition;
		WDist cachedRange;
		WDist desiredRange;
		WDist cachedVRange;
		WDist desiredVRange;

		public ProximityExternalCondition(Actor self, ProximityExternalConditionInfo info)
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
		}

		void INotifyRemovedFromWorld.RemovedFromWorld(Actor self)
		{
			RetireTrigger();
		}

		// The proximity trigger exists only while the source has range. A disabled one (range zero) has nobody to
		// find, and every registered trigger is rescanned whenever any actor moves in its bin, so it is
		// registered when the range first becomes non-zero and retired once it has settled at zero.
		// Each trigger is added, moved and retired through these three methods (add once, remove once).
		void RegisterTrigger()
		{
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
			if (triggerRegistered)
				self.World.ActorMap.UpdateProximityTrigger(proximityTrigger, cachedPosition, cachedRange, cachedVRange);
			else if (cachedRange.Length > 0)
				RegisterTrigger();
		}

		protected override void TraitEnabled(Actor self)
		{
			Game.Sound.Play(SoundType.World, Info.EnableSound, self.CenterPosition);
			desiredRange = Info.Range;
			desiredVRange = Info.MaximumVerticalOffset;
		}

		protected override void TraitDisabled(Actor self)
		{
			Game.Sound.Play(SoundType.World, Info.DisableSound, self.CenterPosition);
			desiredRange = WDist.Zero;
			desiredVRange = WDist.Zero;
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

			// Range/vertical changes are rare and gameplay-critical, so always honour them.
			// Position changes only move the trigger once the source has travelled past the
			// recalculation threshold, sparing a per-tick re-scan for every mobile aura source.
			var movedEnough = pos != cachedPosition && (Info.MoveRecalculationThreshold.Length <= 0
				|| (pos - cachedPosition).LengthSquared > Info.MoveRecalculationThreshold.LengthSquared);

			if (rangeChanged || movedEnough)
			{
				cachedPosition = pos;
				cachedRange = desiredRange;
				cachedVRange = desiredVRange;
				MoveTrigger();
			}
		}

		void INotifyMoving.MovementTypeChanged(Actor self, MovementType type)
		{
			// Snap the trigger to the exact stop position so a resting aura is never left
			// offset by the sub-threshold remainder skipped while the source was moving.
			if (type == MovementType.None && self.IsInWorld && self.CenterPosition != cachedPosition)
			{
				cachedPosition = self.CenterPosition;
				cachedRange = desiredRange;
				cachedVRange = desiredVRange;
				MoveTrigger();
			}
		}

		void ActorEntered(Actor a)
		{
			if (a.Disposed || self.Disposed)
				return;

			if (a == self && !Info.AffectsParent)
				return;

			if (tokens.ContainsKey(a))
				return;

			var relationship = self.Owner.RelationshipWith(a.Owner);
			if (!Info.ValidRelationships.HasRelationship(relationship))
				return;

			var external = a.TraitsImplementing<ExternalCondition>()
				.FirstOrDefault(t => t.Info.Condition == Info.Condition && t.CanGrantCondition(self));

			if (external != null)
				tokens[a] = external.GrantCondition(a, self);
		}

		public void UnitProducedByOther(Actor self, Actor producer, Actor produced, string productionType, TypeDictionary init)
		{
			// If the produced Actor doesn't occupy space, it can't be in range.
			if (produced.OccupiesSpace == null)
				return;

			// We don't grant conditions when disabled.
			if (IsTraitDisabled)
				return;

			// Work around for actors produced within the region not triggering until the second tick.
			if ((produced.CenterPosition - self.CenterPosition).HorizontalLengthSquared <= Info.Range.LengthSquared)
			{
				if (!Info.ValidRelationships.HasRelationship(self.Owner.RelationshipWith(produced.Owner)))
					return;

				var external = produced.TraitsImplementing<ExternalCondition>()
					.FirstOrDefault(t => t.Info.Condition == Info.Condition && t.CanGrantCondition(self));

				if (external != null)
					tokens[produced] = external.GrantCondition(produced, self);
			}
		}

		void ActorExited(Actor a)
		{
			// Forget the actor first: a disposed actor has nothing left to revoke, but its entry must
			// not stay in the dictionary for the rest of the game (the leak this order caused).
			if (!tokens.Remove(a, out var token))
				return;

			if (a.Disposed)
				return;

			foreach (var external in a.TraitsImplementing<ExternalCondition>())
				if (external.TryRevokeCondition(a, self, token))
					break;
		}

		void INotifyProximityOwnerChanged.OnProximityOwnerChanged(Actor actor, Player oldOwner, Player newOwner)
		{
			// If the Actor doesn't occupy space, it can't be in range.
			if (actor.OccupiesSpace == null)
				return;

			// We don't grant conditions when disabled.
			if (IsTraitDisabled)
				return;

			// Work around for actors changing owner within the region.
			if ((actor.CenterPosition - self.CenterPosition).HorizontalLengthSquared <= Info.Range.LengthSquared)
			{
				var hasRelationship = Info.ValidRelationships.HasRelationship(self.Owner.RelationshipWith(actor.Owner));
				var contains = tokens.TryGetValue(actor, out var token);
				if (hasRelationship && !contains)
				{
					var external = actor.TraitsImplementing<ExternalCondition>().FirstOrDefault(t => t.Info.Condition == Info.Condition && t.CanGrantCondition(self));
					if (external != null)
						tokens[actor] = external.GrantCondition(actor, self);
				}
				else if (!hasRelationship && contains)
				{
					tokens.Remove(actor);
					foreach (var external in actor.TraitsImplementing<ExternalCondition>())
						if (external.TryRevokeCondition(actor, self, token))
							break;
				}
			}
		}
	}
}
