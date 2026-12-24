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

#if CAMEO_DEV_LOGGING
using System.Linq;
using OpenRA.Mods.Common.Activities;
using OpenRA.Traits;

namespace OpenRA.Mods.Common.Traits
{
	public enum HarvesterDeliveryPhase { None, OutboundWalk, Harvest, ReturnWalk, DockQueue }

	public interface IHarvesterDeliveryObserver
	{
		bool DeliveryLogging { get; }
		void Collected(Actor actor, CPos cell, string resourceType);
		void Phase(Actor actor, HarvesterDeliveryPhase phase, CPos? source);
		void Unloaded(Actor actor, Actor dock, string resourceType, int amount, int credits);
		void Lost(Actor actor, int cargo);
		void Forget(Actor actor);
	}

	public partial class Harvester : ITick, INotifyKilled
	{
		Player deliveryLogOwner;
		IHarvesterDeliveryObserver[] deliveryLogObservers;

		IHarvesterDeliveryObserver DeliveryLogObserver()
		{
			if (deliveryLogOwner != self.Owner)
			{
				if (deliveryLogObservers != null)
					foreach (var observer in deliveryLogObservers)
						observer.Forget(self);

				deliveryLogOwner = self.Owner;
				deliveryLogObservers = deliveryLogOwner.PlayerActor.TraitsImplementing<IHarvesterDeliveryObserver>().ToArray();
			}

			foreach (var observer in deliveryLogObservers)
				if (observer.DeliveryLogging)
					return observer;

			return null;
		}

		internal void DeliveryLogHarvested(CPos cell, string resourceType) =>
			DeliveryLogObserver()?.Collected(self, cell, resourceType);

		void INotifyKilled.Killed(Actor actor, AttackInfo attack)
		{
			var observer = DeliveryLogObserver();
			if (observer != null)
				observer.Lost(actor, storesResources.Sum(store => store.ContentsSum));
		}

		void ITick.Tick(Actor actor)
		{
			var observer = DeliveryLogObserver();
			if (observer == null)
				return;

			for (var activity = actor.CurrentActivity; activity != null; activity = activity.ChildActivity)
			{
				if (activity is HarvestResource harvest)
				{
					var target = harvest.DeliveryLogTargetCell;
					observer.Phase(actor, actor.Location == target ? HarvesterDeliveryPhase.Harvest : HarvesterDeliveryPhase.OutboundWalk, target);
					return;
				}

				if (activity is MoveToDock delivery)
				{
					if (delivery.DeliveryLogPhase != HarvesterDeliveryPhase.None)
						observer.Phase(actor, delivery.DeliveryLogPhase, null);

					return;
				}
			}
		}
	}
}
#endif
