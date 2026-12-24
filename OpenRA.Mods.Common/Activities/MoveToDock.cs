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
using OpenRA.Activities;
using OpenRA.Mods.Common.Traits;
using OpenRA.Primitives;
using OpenRA.Traits;

namespace OpenRA.Mods.Common.Activities
{
	public class MoveToDock : Activity
	{
		readonly DockClientManager dockClient;
		Actor dockHostActor;
		IDockHost dockHost;
		readonly INotifyDockClientMoving[] notifyDockClientMoving;
		readonly Color? dockLineColor;
		readonly MoveCooldownHelper moveCooldownHelper;
		readonly bool forceEnter;
		readonly bool ignoreOccupancy;

		bool dockingCancelled;

#if CAMEO_DEV_LOGGING
		internal HarvesterDeliveryPhase DeliveryLogPhase { get; private set; }
#endif

		public MoveToDock(Actor self, Actor dockHostActor = null, IDockHost dockHost = null,
			bool forceEnter = false, bool ignoreOccupancy = false, Color? dockLineColor = null)
		{
			ActivityType = ActivityType.Move;
			dockClient = self.Trait<DockClientManager>();
			this.dockHostActor = dockHostActor;
			this.dockHost = dockHost;
			this.forceEnter = forceEnter;
			this.ignoreOccupancy = ignoreOccupancy;
			this.dockLineColor = dockLineColor;
			notifyDockClientMoving = self.TraitsImplementing<INotifyDockClientMoving>().ToArray();
			moveCooldownHelper = new MoveCooldownHelper(self.World, self.Trait<IMove>() as Mobile) { RetryIfDestinationBlocked = true };
		}

		protected override void OnFirstRun(Actor self)
		{
			if (dockClient.IsTraitDisabled)
				return;

			// We were ordered to dock to an actor but host was unspecified.
			if (dockHostActor != null && dockHost == null)
			{
				if (dockHostActor.IsDead || !dockHostActor.IsInWorld)
				{
					dockingCancelled = true;
					return;
				}

				var link = dockClient.AvailableDockHosts(dockHostActor, default, forceEnter, ignoreOccupancy)
					.ClosestDock(self, dockClient);

				if (link.HasValue)
					dockHost = link.Value.Trait;
				else
					dockingCancelled = true;
			}
		}

		public override bool Tick(Actor self)
		{
			if (IsCanceling)
				return true;

			if (dockingCancelled || dockClient.IsTraitDisabled)
			{
				Cancel(self, true);
				return true;
			}

#if CAMEO_DEV_LOGGING
			DeliveryLogPhase = HarvesterDeliveryPhase.None;
#endif
			var harvester = self.TraitOrDefault<Harvester>();
			var policy = harvester?.HarvestRegionPolicy(self);
			if (dockHost is { IsEnabledAndInWorld: true } && policy != null)
			{
				var dockCell = self.World.Map.CellContaining(dockHost.DockPosition);
				if (self.Location != dockCell && !policy.AllowsDock(self, dockCell)
					&& dockClient.ClosestDockWithPolicy(dockHost, allowClosedFallback: false, forceEnter: forceEnter, ignoreOccupancy: ignoreOccupancy) is { } alternate)
				{
					dockClient.UnreserveHost();
					dockHost = alternate.Trait;
					dockHostActor = alternate.Actor;
				}
			}

			// Find the nearest DockHost if not explicitly ordered to a specific dock.
			if (dockHost == null || !dockHost.IsEnabledAndInWorld)
			{
				var host = dockClient.ClosestDock(null);
				if (!host.HasValue)
					host = dockClient.ClosestDock(null, forceEnter: dockClient.Info.SearchAllyDocks);

				if (host.HasValue)
				{
					dockHost = host.Value.Trait;
					dockHostActor = host.Value.Actor;
				}
				else
				{
					// No docks exist; check again after delay defined in dockClient.
					QueueChild(new Wait(dockClient.Info.SearchForDockDelay));
					return false;
				}
			}

			var result = moveCooldownHelper.Tick(false);
			if (result != null)
				return result.Value;

			if (dockClient.ReserveHost(dockHostActor, dockHost))
			{
				if (dockHost.QueueMoveActivity(this, dockHostActor, self, dockClient, moveCooldownHelper))
				{
#if CAMEO_DEV_LOGGING
					DeliveryLogPhase = HarvesterDeliveryPhase.ReturnWalk;
#endif
					foreach (var ndcm in notifyDockClientMoving)
						ndcm.MovingToDock(self, dockHostActor, dockHost, forceEnter);

					return false;
				}

				dockHost.QueueDockActivity(this, dockHostActor, self, dockClient);
				return true;
			}
			else
			{
				foreach (var ndcm in notifyDockClientMoving)
					ndcm.MovementCancelled(self);

#if CAMEO_DEV_LOGGING
				DeliveryLogPhase = HarvesterDeliveryPhase.DockQueue;
#endif
				// The dock explicitly chosen by the user is currently occupied. Wait and check again.
				QueueChild(new Wait(dockClient.Info.SearchForDockDelay));
				return false;
			}
		}

		public override void Cancel(Actor self, bool keepQueue = false)
		{
			dockClient.UnreserveHost();
			foreach (var ndcm in notifyDockClientMoving)
				ndcm.MovementCancelled(self);

			base.Cancel(self, keepQueue);
		}

		public override IEnumerable<TargetLineNode> TargetLineNodes(Actor self)
		{
			if (!dockLineColor.HasValue)
				yield break;

			if (dockHostActor != null)
				yield return new TargetLineNode(Target.FromActor(dockHostActor), dockLineColor.Value);
			else
			{
				if (dockClient.ReservedHostActor != null)
					yield return new TargetLineNode(Target.FromActor(dockClient.ReservedHostActor), dockLineColor.Value);
			}
		}
	}
}
