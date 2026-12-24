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
using OpenRA.Traits;

namespace OpenRA.Mods.Common.Activities
{
	public class HarvestResource : Activity
	{
		readonly Harvester harv;
		readonly HarvesterInfo harvInfo;
		readonly IFacing facing;
		readonly ResourceClaimLayer claimLayer;
		readonly IResourceLayer resourceLayer;
		readonly BodyOrientation body;
		readonly IMove move;
		readonly CPos targetCell;
		readonly INotifyHarvestAction[] notifyHarvestActions;
		readonly MoveCooldownHelper moveCooldownHelper;
		bool claimAcquired;

		public HarvestResource(Actor self, CPos targetCell)
		{
			ActivityType = ActivityType.Move;
			// Check current ownership and region policy before an in-flight child moves again.
			ChildHasPriority = false;
			harv = self.Trait<Harvester>();
			harvInfo = self.Info.TraitInfo<HarvesterInfo>();
			facing = self.Trait<IFacing>();
			body = self.Trait<BodyOrientation>();
			move = self.Trait<IMove>();
			claimLayer = self.World.WorldActor.Trait<ResourceClaimLayer>();
			resourceLayer = self.World.WorldActor.Trait<IResourceLayer>();
			this.targetCell = targetCell;
			notifyHarvestActions = self.TraitsImplementing<INotifyHarvestAction>().ToArray();
			moveCooldownHelper = new MoveCooldownHelper(self.World, move as Mobile);
		}

		protected override void OnFirstRun(Actor self)
		{
			// The cell was selected in this same actor-tick, so a refusal is not expected.
			// If it does happen, end without harvesting and leave the claims of other harvesters alone.
			claimAcquired = claimLayer.TryClaimCell(self, targetCell);
		}

		public override bool Tick(Actor self)
		{
			if (!claimAcquired)
				return true;

			if (!IsCanceling && !harv.HarvestRegionAllows(self, targetCell))
				Cancel(self, true);

			if (!TickChild(self))
				return false;

			if (harv.IsTraitDisabled)
				Cancel(self, true);

			if (IsCanceling || harv.IsFull)
				return true;

			var result = moveCooldownHelper.Tick(false);
			if (result != null)
				return result.Value;

			// Move towards the target cell
			if (self.Location != targetCell)
			{
				foreach (var n in notifyHarvestActions)
					n.MovingToResources(self, targetCell);

				moveCooldownHelper.NotifyMoveQueued();
				QueueChild(move.MoveTo(targetCell, 0));
				return false;
			}

			if (!harv.CanHarvestCell(self.Location))
				return true;

			// Turn to one of the harvestable facings
			if (harvInfo.HarvestFacings != 0)
			{
				var current = facing.Facing;
				var desired = body.QuantizeFacing(current, harvInfo.HarvestFacings);
				if (desired != current)
				{
					QueueChild(new Turn(self, desired));
					return false;
				}
			}

			var resource = resourceLayer.GetResource(self.Location);
			if (resource.Type == null || resourceLayer.RemoveResource(resource.Type, self.Location) != 1)
				return true;

			harv.AddResource(self, resource.Type);
#if CAMEO_DEV_LOGGING
			harv.DeliveryLogHarvested(self.Location, resource.Type);
#endif

			foreach (var t in notifyHarvestActions)
				t.Harvested(self, resource.Type);

			QueueChild(new Wait(harvInfo.BaleLoadDelay));
			return false;
		}

		protected override void OnLastRun(Actor self)
		{
			ReleaseClaim(self);
		}

		// OnLastRun is skipped when the actor is disposed.
		protected override void OnActorDispose(Actor self)
		{
			ReleaseClaim(self);
		}

		void ReleaseClaim(Actor self)
		{
			if (!claimAcquired)
				return;

			claimAcquired = false;
			claimLayer.RemoveClaim(self);
		}

		public override void Cancel(Actor self, bool keepQueue = false)
		{
			foreach (var n in notifyHarvestActions)
				n.MovementCancelled(self);

			base.Cancel(self, keepQueue);
		}

#if CAMEO_DEV_LOGGING
		internal CPos DeliveryLogTargetCell => targetCell;
#endif

		public override IEnumerable<TargetLineNode> TargetLineNodes(Actor self)
		{
			yield return new TargetLineNode(Target.FromCell(self.World, targetCell), harvInfo.HarvestLineColor);
		}
	}
}
