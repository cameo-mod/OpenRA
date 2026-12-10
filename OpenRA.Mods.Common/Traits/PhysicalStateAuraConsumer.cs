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
using OpenRA.Traits;

namespace OpenRA.Mods.Common.Traits
{
	/// <summary>
	/// AURA-03. A PhysicalStateAura with ConsumerDriven set takes its targets from the consumers that found it, instead of
	/// owning a proximity trigger. A consumer registers itself with a source here, and leaves again when it exits.
	/// </summary>
	[RequireExplicitImplementation]
	public interface IConsumerDrivenAuraSource
	{
		/// <summary>The PhysicalState this source changes. A consumer only joins sources of its own state.</summary>
		string AuraPhysicalStateName { get; }

		/// <summary>Whether the source takes its targets from consumers (otherwise it has its own trigger and ignores them).</summary>
		bool ConsumerDriven { get; }

		/// <summary>Registers the consumer after the same entry checks the source's own trigger would have made. True when it is registered.</summary>
		bool TryAddConsumer(Actor consumer, PhysicalState state);

		/// <summary>Removes the consumer. Safe to call for a consumer that is not registered.</summary>
		void RemoveConsumer(Actor consumer);
	}

	[Desc("AURA-03. Marks this actor as a reader of a PhysicalState that is fed by consumer-driven PhysicalStateAura sources.",
		"While this trait is enabled (RequiresCondition = the upgrades that make the state matter) and the actor is in the world,",
		"it holds the ONE proximity trigger that finds sources, and only then do sources charge this actor's state.",
		"Without an active consumer nothing is computed for the actor.")]
	public class PhysicalStateAuraConsumerInfo : ConditionalTraitInfo
	{
		[FieldLoader.Require]
		[Desc("Name of the PhysicalState on this actor that the sources change. Sources of another state are ignored.")]
		public readonly string PhysicalStateName = null;

		[Desc("Reach of the sources, in world distance. Must be at least the largest range of any source.")]
		public readonly WDist Range = WDist.FromCells(10);

		[Desc("Extra reach for the finding trigger: the source's cached position and this actor's cached position may each lag",
			"the real position by their MoveRecalculationThreshold (256), so a source whose own range covers this actor can",
			"be up to that much further away than Range.")]
		public readonly WDist Padding = new(512);

		[Desc("If > 0, only move the finding trigger when this actor has moved further than this since the last move.")]
		public readonly WDist MoveRecalculationThreshold = new(256);

		/// <summary>
		/// AURA-03 rules between a driven source's reach and a consumer, as one pure check (null = fine, otherwise the problem).
		/// (1) The consumer must reach every source: Range >= the source's reach, or its trigger never reports that source.
		/// (2) After an owner change a source re-finds its consumers in a box of its reach + <see cref="PhysicalStateAuraInfo.RefindMargin"/>
		/// around its cached position, and a consumer that registered with it can be up to Range + Padding away from the source's real
		/// position plus the cached-position lag of each side: that must fit, or a consumer is left registered with a stale membership
		/// and is never charged again until it leaves and re-enters.
		/// </summary>
		public static string CheckReach(WDist sourceReach, WDist sourceMoveThreshold, WDist consumerRange, WDist consumerPadding, WDist consumerMoveThreshold)
		{
			if (consumerRange < sourceReach)
				return $"consumer Range {consumerRange.Length} is smaller than the source reach {sourceReach.Length}: that source would never be found.";

			var farthest = (long)consumerRange.Length + consumerPadding.Length + consumerMoveThreshold.Length + sourceMoveThreshold.Length;
			if (farthest > (long)sourceReach.Length + PhysicalStateAuraInfo.RefindMargin)
				return $"consumer Range + Padding + both move thresholds ({farthest}) exceed the source reach {sourceReach.Length} + RefindMargin {PhysicalStateAuraInfo.RefindMargin}: " +
					"after a capture the source would not re-find every consumer that can hold it.";

			return null;
		}

		public override object Create(ActorInitializer init) { return new PhysicalStateAuraConsumer(init.Self, this); }
	}

	public class PhysicalStateAuraConsumer : ConditionalTrait<PhysicalStateAuraConsumerInfo>,
		INotifyAddedToWorld, INotifyRemovedFromWorld, INotifyCenterPositionChanged, INotifyMoving
	{
		readonly Actor self;

		// The sources that registered this actor, per source actor. Kept so leaving and retiring undo exactly what entering did.
		readonly Dictionary<Actor, IConsumerDrivenAuraSource[]> joined = new();

		PhysicalState state;
		int trigger;
		bool registered;
		WPos cachedPosition;

		public PhysicalStateAuraConsumer(Actor self, PhysicalStateAuraConsumerInfo info)
			: base(info)
		{
			this.self = self;
		}

		/// <summary>True while this actor holds its finding trigger, i.e. while it is an active consumer.</summary>
		public bool IsActive => registered;

		/// <summary>Number of source actors that currently charge this actor.</summary>
		public int SourceCount => joined.Count;

		WDist SearchRange => Info.Range + Info.Padding;

		protected override void Created(Actor self)
		{
			state = self.TraitsImplementing<PhysicalState>().FirstOrDefault(ps => ps.Name == Info.PhysicalStateName);
			base.Created(self);
		}

		void INotifyAddedToWorld.AddedToWorld(Actor self)
		{
			Activate();
		}

		void INotifyRemovedFromWorld.RemovedFromWorld(Actor self)
		{
			Deactivate();
		}

		protected override void TraitEnabled(Actor self)
		{
			Activate();
		}

		protected override void TraitDisabled(Actor self)
		{
			Deactivate();
		}

		void Activate()
		{
			if (registered || state == null || IsTraitDisabled || !self.IsInWorld)
				return;

			cachedPosition = self.CenterPosition;
			trigger = self.World.ActorMap.AddProximityTrigger(cachedPosition, SearchRange, WDist.Zero, ActorEntered, ActorExited);
			registered = true;
		}

		void Deactivate()
		{
			if (!registered)
				return;

			registered = false;

			// Retiring runs the exit callbacks for everything inside, which unregisters this actor from each source.
			self.World.ActorMap.RemoveProximityTrigger(trigger);

			// Whatever an exit callback did not undo (a source that was disposed first) is undone here, so nothing is left behind.
			foreach (var sources in joined.Values)
				foreach (var source in sources)
					source.RemoveConsumer(self);

			joined.Clear();
		}

		void ActorEntered(Actor a)
		{
			if (a.Disposed || self.Disposed || joined.ContainsKey(a))
				return;

			List<IConsumerDrivenAuraSource> added = null;
			foreach (var source in a.TraitsImplementing<IConsumerDrivenAuraSource>())
			{
				if (!source.ConsumerDriven || source.AuraPhysicalStateName != Info.PhysicalStateName)
					continue;

				if (source.TryAddConsumer(self, state))
					(added ??= []).Add(source);
			}

			if (added != null)
				joined[a] = [.. added];
		}

		// AURA-03: a source whose owner changed asks the consumers in reach to read their relationship to it again. Only a source this
		// actor's finding trigger would hold is rejoined (the same strict test the trigger makes), and the old registration is undone first.
		internal void Rejoin(Actor sourceActor)
		{
			if (!registered || sourceActor.Disposed || self.Disposed)
				return;

			if (!ActorMap.IsWithinProximity(self.World.Map, cachedPosition, sourceActor.CenterPosition, SearchRange.LengthSquared, 0))
				return;

			ActorExited(sourceActor);
			ActorEntered(sourceActor);
		}

		void ActorExited(Actor a)
		{
			if (!joined.Remove(a, out var sources))
				return;

			foreach (var source in sources)
				source.RemoveConsumer(self);
		}

		void INotifyCenterPositionChanged.CenterPositionChanged(Actor self, byte oldLayer, byte newLayer)
		{
			if (!registered)
				return;

			var pos = self.CenterPosition;
			if (pos == cachedPosition)
				return;

			if (Info.MoveRecalculationThreshold.Length > 0
				&& (pos - cachedPosition).LengthSquared <= Info.MoveRecalculationThreshold.LengthSquared)
				return;

			cachedPosition = pos;
			self.World.ActorMap.UpdateProximityTrigger(trigger, cachedPosition, SearchRange, WDist.Zero);
		}

		void INotifyMoving.MovementTypeChanged(Actor self, MovementType type)
		{
			// Snap the finding trigger to the exact stop position, as the aura does for its own trigger.
			if (type == MovementType.None && registered && self.IsInWorld && self.CenterPosition != cachedPosition)
			{
				cachedPosition = self.CenterPosition;
				self.World.ActorMap.UpdateProximityTrigger(trigger, cachedPosition, SearchRange, WDist.Zero);
			}
		}
	}
}
