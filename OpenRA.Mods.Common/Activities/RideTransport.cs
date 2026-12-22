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

using OpenRA.Mods.Common.Traits;
using OpenRA.Primitives;
#if CAMEO_DEV_LOGGING
using OpenRA.Support;
#endif
using OpenRA.Traits;

namespace OpenRA.Mods.Common.Activities
{
	sealed class RideTransport : Enter
	{
		readonly Passenger passenger;

		Actor enterActor;
		Cargo enterCargo;
		Aircraft enterAircraft;

		public RideTransport(Actor self, in Target target, Color? targetLineColor)
			: base(self, target, targetLineColor)
		{
			passenger = self.Trait<Passenger>();
		}

		protected override bool TryStartEnter(Actor self, Actor targetActor)
		{
			enterActor = targetActor;
			enterCargo = targetActor.TraitOrDefault<Cargo>();
			enterAircraft = targetActor.TraitOrDefault<Aircraft>();

			// Make sure we can still enter the transport
			// (but not before, because this may stop the actor in the middle of nowhere)
			if (enterCargo == null || enterCargo.IsTraitDisabled || !passenger.Reserve(self, enterCargo))
			{
				Cancel(self, true);
				return false;
			}

			if (enterAircraft != null && !enterAircraft.AtLandAltitude)
				return false;

			return true;
		}

		protected override void TickInner(Actor self, in Target target, bool targetIsDeadOrHiddenActor)
		{
			if (enterCargo != null && enterCargo.IsTraitDisabled)
				Cancel(self, true);
		}

		protected override void OnEnterComplete(Actor self, Actor targetActor)
		{
			self.World.AddFrameEndTask(w =>
			{
#if CAMEO_DEV_LOGGING
				var timing = new SimAgg.Boarding(w.WorldTick);
#endif
				if (self.IsDead)
#if CAMEO_DEV_LOGGING
				{
					timing.Finish(self, targetActor, "dead");
#endif
					return;
#if CAMEO_DEV_LOGGING
				}
#endif

				// Make sure the target hasn't changed while entering
				// OnEnterComplete is only called if targetActor is alive
				if (targetActor != enterActor)
#if CAMEO_DEV_LOGGING
				{
					timing.Finish(self, targetActor, "changed_host");
#endif
					return;
#if CAMEO_DEV_LOGGING
				}
#endif

				if (!enterCargo.CanLoad(self))
#if CAMEO_DEV_LOGGING
				{
					timing.Finish(self, targetActor, "cannot_load");
#endif
					return;
#if CAMEO_DEV_LOGGING
				}
#endif

#if CAMEO_DEV_LOGGING
				timing.Guarded();
#endif
				foreach (var inl in targetActor.TraitsImplementing<INotifyLoadCargo>())
					inl.Loading(self);

#if CAMEO_DEV_LOGGING
				timing.Notified();
#endif
				enterCargo.Load(enterActor, self);
#if CAMEO_DEV_LOGGING
				timing.Loaded();
#endif
				w.Remove(self);
#if CAMEO_DEV_LOGGING
				timing.Finish(self, targetActor, "boarded");
#endif
			});
		}

		protected override void OnLastRun(Actor self)
		{
			passenger.Unreserve(self);
		}

		public override void Cancel(Actor self, bool keepQueue = false)
		{
			passenger.Unreserve(self);

			base.Cancel(self, keepQueue);
		}
	}
}
