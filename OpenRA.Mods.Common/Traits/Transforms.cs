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
using System.Collections.Immutable;
using System.Linq;
using OpenRA.Activities;
using OpenRA.Mods.Common.Activities;
using OpenRA.Mods.Common.Orders;
using OpenRA.Traits;

namespace OpenRA.Mods.Common.Traits
{
	[Desc("Actor becomes a specified actor type when this trait is triggered.")]
	public class TransformsInfo : PausableConditionalTraitInfo
	{
		[ActorReference]
		[FieldLoader.Require]
		[Desc("Actor to transform into.")]
		public readonly string IntoActor = null;

		[Desc("Offset to spawn the transformed actor relative to the current cell.")]
		public readonly CVec Offset = CVec.Zero;

		[Desc("Facing that the actor must face before transforming. Leave undefined to deploy regardless of facing.")]
		public readonly WAngle? Facing = null;

		[Desc("Sounds to play when transforming.")]
		public readonly ImmutableArray<string> TransformSounds = [];

		[Desc("Sounds to play when the transformation is blocked.")]
		public readonly ImmutableArray<string> NoTransformSounds = [];

		[Desc("Do the sounds play under shroud or fog.")]
		public readonly bool AudibleThroughFog = false;

		[Desc("Volume the TransformSounds and NoTransformSounds played at.")]
		public readonly float SoundVolume = 1f;

		[NotificationReference("Speech")]
		[Desc("Speech notification to play when transforming.")]
		public readonly string TransformNotification = null;

		[FluentReference(optional: true)]
		[Desc("Text notification to display when transforming.")]
		public readonly string TransformTextNotification = null;

		[Desc("Flash the transform text notification to draw attention to it.")]
		public readonly bool FlashTransformTextNotification = false;

		[NotificationReference("Speech")]
		[Desc("Speech notification to play when the transformation is blocked.")]
		public readonly string NoTransformNotification = null;

		[FluentReference(optional: true)]
		[Desc("Text notification to display when the transformation is blocked.")]
		public readonly string NoTransformTextNotification = null;

		[CursorReference]
		[Desc("Cursor to display when able to (un)deploy the actor.")]
		public readonly string DeployCursor = "deploy";

		[CursorReference]
		[Desc("Cursor to display when unable to (un)deploy the actor.")]
		public readonly string DeployBlockedCursor = "deploy-blocked";

		[VoiceReference]
		public readonly string Voice = "Action";

		public override object Create(ActorInitializer init) { return new Transforms(init, this); }
	}

	public class Transforms : PausableConditionalTrait<TransformsInfo>, IIssueOrder, IResolveOrder, IOrderVoice, IIssueDeployOrder
	{
		readonly Actor self;
		readonly ActorInfo actorInfo;
		readonly BuildingInfo buildingInfo;
		readonly string faction;

		public Transforms(ActorInitializer init, TransformsInfo info)
			: base(info)
		{
			self = init.Self;
			actorInfo = self.World.Map.Rules.Actors[info.IntoActor];
			buildingInfo = actorInfo.TraitInfoOrDefault<BuildingInfo>();
			faction = init.GetValue<FactionInit, string>(self.Owner.Faction.InternalName);
		}

		public string VoicePhraseForOrder(Actor self, Order order)
		{
			return order.OrderString == "DeployTransform" ? Info.Voice : null;
		}

		public bool CanDeploy()
		{
			if (IsTraitPaused || IsTraitDisabled)
				return false;

			return buildingInfo == null || self.World.CanPlaceBuilding(self.Location + Info.Offset, actorInfo, buildingInfo, self);
		}

		IEnumerable<Order> ClearBlockersOrders(CPos topLeft)
		{
			return AIUtils.ClearBlockersOrders(buildingInfo.Tiles(topLeft).ToList(), self.Owner, self);
		}

		public Activity GetTransformActivity() => GetTransformActivity(null);

		Activity GetTransformActivity(CPos? requiredDeployCell, bool nativeRedeploy = false)
		{
			return new Transform(Info.IntoActor)
			{
				Offset = Info.Offset,
				RequiredDeployCell = requiredDeployCell,
				NativeYardRedeploy = nativeRedeploy,
				Facing = Info.Facing,
				Sounds = Info.TransformSounds,
				Notification = Info.TransformNotification,
				TextNotification = Info.TransformTextNotification,
				FlashTextNotification = Info.FlashTransformTextNotification,
				AudibleThroughFog = Info.AudibleThroughFog,
				SoundVolume = Info.SoundVolume,
				Faction = faction
			};
		}

		public IEnumerable<IOrderTargeter> Orders
		{
			get
			{
				if (!IsTraitDisabled)
					yield return new DeployOrderTargeter("DeployTransform", 5,
						() => CanDeploy() ? Info.DeployCursor : Info.DeployBlockedCursor);
			}
		}

		public Order IssueOrder(Actor self, IOrderTargeter order, in Target target, bool queued)
		{
			if (order.OrderID == "DeployTransform")
				return new Order(order.OrderID, self, queued);

			return null;
		}

		Order IIssueDeployOrder.IssueDeployOrder(Actor self, bool queued)
		{
			return new Order("DeployTransform", self, queued);
		}

		bool IIssueDeployOrder.CanIssueDeployOrder(Actor self, bool queued) { return !IsTraitPaused && !IsTraitDisabled; }

		public void DeployTransform(bool queued)
		{
			if (!queued && !CanDeploy())
			{
				foreach (var order in ClearBlockersOrders(self.Location + Info.Offset))
					self.World.IssueOrder(order);

				// Only play the "Cannot deploy here" audio
				// for non-queued orders
				var pos = self.CenterPosition;
				if (Info.AudibleThroughFog || (!self.World.ShroudObscures(pos) && !self.World.FogObscures(pos)))
					foreach (var s in Info.NoTransformSounds)
						Game.Sound.Play(SoundType.World, s, pos, Info.SoundVolume);

				Game.Sound.PlayNotification(self.World.Map.Rules, self.Owner, "Speech", Info.NoTransformNotification, self.Owner.Faction.InternalName);
				TextNotificationsManager.AddTransientLine(self.Owner, Info.NoTransformTextNotification);

				return;
			}

			self.QueueActivity(queued, GetTransformActivity());
		}

		public void ResolveOrder(Actor self, Order order)
		{
			if (order.OrderString != "DeployTransform" || IsTraitPaused || IsTraitDisabled)
				return;

			// Bot expansions send an exact, serialized cell after the host validates arrival.
			if (self.Owner.IsBot && order.Queued && order.ExtraData != 0 && order.TargetString == "yard_site_safe" && order.Target.Type == TargetType.Terrain)
				self.QueueActivity(true, GetTransformActivity(self.World.Map.CellContaining(order.Target.CenterPosition)));
			else if (order.Queued && order.TargetString == "native_yard_redeploy")
				self.QueueActivity(true, GetTransformActivity(null, nativeRedeploy: true));
			else
				DeployTransform(order.Queued);
		}
	}
}
