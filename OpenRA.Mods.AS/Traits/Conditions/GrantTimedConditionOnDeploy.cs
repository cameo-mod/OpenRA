#region Copyright & License Information
/*
 * Copyright 2015- OpenRA.Mods.AS Developers (see AUTHORS)
 * This file is a part of a third-party plugin for OpenRA, which is
 * free software. It is made available to you under the terms of the
 * GNU General Public License as published by the Free Software
 * Foundation. For more information, see COPYING.
 */
#endregion

using System.Collections.Generic;
using System.Linq;
using OpenRA.Activities;
using OpenRA.Mods.Common.Activities;
using OpenRA.Mods.Common.Orders;
using OpenRA.Mods.Common.Traits;
using OpenRA.Mods.Common.Traits.Render;
using OpenRA.Primitives;
using OpenRA.Traits;

namespace OpenRA.Mods.AS.Traits
{
	public class GrantTimedConditionOnDeployInfo : PausableConditionalTraitInfo
	{
		[GrantedConditionReference]
		[Desc("The condition granted during deploying.")]
		public readonly string DeployingCondition = null;

		[FieldLoader.Require]
		[GrantedConditionReference]
		[Desc("The condition granted after deploying.")]
		public readonly string DeployedCondition = null;

		[Desc("Cooldown in ticks until the unit can deploy.")]
		public readonly int CooldownTicks;

		[Desc("The deployed state's length in ticks.")]
		public readonly int DeployedTicks;

		[Desc("Cursor to display when able to (un)deploy the actor.")]
		public readonly string DeployCursor = "deploy";

		[Desc("Cursor to display when unable to (un)deploy the actor.")]
		public readonly string DeployBlockedCursor = "deploy-blocked";

		[SequenceReference]
		[Desc("Animation to play for deploying.")]
		public readonly string DeployAnimation = null;

		[SequenceReference]
		[Desc("Animation to play for undeploying.")]
		public readonly string UndeployAnimation = null;

		[Desc("Apply (un)deploy animations to sprite bodies with these names.")]
		public readonly string[] BodyNames = ["body"];

		[Desc("Facing that the actor must face before deploying. Set to -1 to deploy regardless of facing.")]
		public readonly int Facing = -1;

		[Desc("Sound to play when deploying.")]
		public readonly string DeploySound = null;

		[Desc("Sound to play when undeploying.")]
		public readonly string UndeploySound = null;

		public readonly bool StartsFullyCharged = false;

		[Desc("Does this actor deploy only with those of the same deploy type?")]
		public readonly bool ExclusiveDeploy = false;

		[Desc("The category of deploy to use for exclusive deploys.")]
		public readonly string DeployType = null;

		[GrantedConditionReference]
		[Desc("The condition granted while the actor is fully charged and can deploy: not deploying, deployed or cooling down, and not paused or disabled. Revoked otherwise.")]
		public readonly string ReadyCondition = null;

		[VoiceReference]
		public readonly string Voice = "Action";

		public readonly bool ShowSelectionBar = true;

		[Desc("Name of the AmmoPool this cast spends charges from. Empty = not a charged cast.")]
		public readonly string AmmoPool = "";

		[Desc("Charges needed to cast.")]
		public readonly int MinAmmo = 1;

		[Desc("When above 0, the cast window = charges in the pool at the press x this value (DeployedTicks is then ignored).")]
		public readonly int DeployedTicksPerAmmo = 0;
		public readonly Color ChargingColor = Color.DarkRed;
		public readonly Color DischargingColor = Color.DarkMagenta;

		public override object Create(ActorInitializer init) { return new GrantTimedConditionOnDeploy(init.Self, this); }
	}

	public enum TimedDeployState { Charging, Ready, Active, Deploying, Undeploying }

	public class GrantTimedConditionOnDeploy : PausableConditionalTrait<GrantTimedConditionOnDeployInfo>,
		IResolveOrder, IIssueOrder, ISelectionBar, IOrderVoice, ISync, ITick, IIssueDeployOrder
	{
		readonly Actor self;
		readonly bool canTurn;
		int deployedToken = Actor.InvalidConditionToken;
		int deployingToken = Actor.InvalidConditionToken;
		int readyToken = Actor.InvalidConditionToken;

		AmmoPool ammoPool;

		// The Active window in ticks, fixed in Deploy. Read only by ISelectionBar.
		int activeTicks;

		[VerifySync]
		int ticks;

		WithSpriteBody[] wsbs;
		TimedDeployState deployState;

		public GrantTimedConditionOnDeploy(Actor self, GrantTimedConditionOnDeployInfo info)
			: base(info)
		{
			this.self = self;
			canTurn = self.Info.HasTraitInfo<IFacingInfo>();
		}

		protected override void Created(Actor self)
		{
			wsbs = self.TraitsImplementing<WithSpriteBody>().Where(w => Info.BodyNames.Contains(w.Info.Name)).ToArray();
			ammoPool = string.IsNullOrEmpty(Info.AmmoPool) ? null : self.TraitsImplementing<AmmoPool>().FirstOrDefault(a => a.Info.Name == Info.AmmoPool);

			if (Info.StartsFullyCharged)
			{
				ticks = Info.DeployedTicks;
				deployState = TimedDeployState.Ready;
			}
			else
			{
				ticks = Info.CooldownTicks;
				deployState = TimedDeployState.Charging;
			}

			base.Created(self);
			UpdateReadyCondition();
		}

		Order IIssueDeployOrder.IssueDeployOrder(Actor self, bool queued)
		{
			return new Order("GrantTimedConditionOnDeploy", self, queued);
		}

		bool IIssueDeployOrder.CanIssueDeployOrder(Actor self, bool queued) { return !IsTraitPaused && !IsTraitDisabled && HasEnoughAmmo() && IsGroupDeployNeeded(self); }

		bool HasEnoughAmmo() { return ammoPool == null || ammoPool.CurrentAmmoCount >= Info.MinAmmo; }

		bool IsGroupDeployNeeded(Actor self)
		{
			if (!Info.ExclusiveDeploy)
				return true;

			var actors = self.World.Selection.Actors;

			foreach (var a in actors)
			{
				GrantTimedConditionOnDeploy gtcod = null;
				if (!a.IsDead && a.IsInWorld)
					gtcod = a.TraitOrDefault<GrantTimedConditionOnDeploy>();

				if (gtcod == null || gtcod.Info.DeployType != Info.DeployType) return false;
			}

			return true;
		}

		IEnumerable<IOrderTargeter> IIssueOrder.Orders
		{
			get
			{
				if (!IsTraitDisabled)
					yield return new DeployOrderTargeter("GrantTimedConditionOnDeploy", 5,
						() => IsCursorBlocked() ? Info.DeployBlockedCursor : Info.DeployCursor);
			}
		}

		Order IIssueOrder.IssueOrder(Actor self, IOrderTargeter order, in Target target, bool queued)
		{
			if (order.OrderID == "GrantTimedConditionOnDeploy")
				return new Order(order.OrderID, self, queued);

			return null;
		}

		void IResolveOrder.ResolveOrder(Actor self, Order order)
		{
			if (IsTraitDisabled || IsTraitPaused)
				return;

			if (order.OrderString != "GrantTimedConditionOnDeploy" || deployState != TimedDeployState.Ready || !HasEnoughAmmo())
				return;

			if (!order.Queued)
				self.CancelActivity();

			// Turn to the required facing.
			if (Info.Facing != -1 && canTurn)
				self.QueueActivity(new Turn(self, WAngle.FromFacing(Info.Facing)));

			self.QueueActivity(new CallFunc(Deploy));
		}

		bool IsCursorBlocked()
		{
			return deployState != TimedDeployState.Ready || IsTraitPaused;
		}

		string IOrderVoice.VoicePhraseForOrder(Actor self, Order order)
		{
			return order.OrderString == "GrantTimedConditionOnDeploy" && deployState == TimedDeployState.Ready ? Info.Voice : null;
		}

		void Deploy()
		{
			// Something went wrong, most likely due to deploy order spam and the fact that this is a delayed action.
			if (deployState != TimedDeployState.Ready)
				return;

			deployState = TimedDeployState.Deploying;
			UpdateReadyCondition();

			// The window is fixed now: DeployedTicks, or for a charged cast the charges in the pool at the press x DeployedTicksPerAmmo.
			activeTicks = ammoPool != null && Info.DeployedTicksPerAmmo > 0 ? ammoPool.CurrentAmmoCount * Info.DeployedTicksPerAmmo : Info.DeployedTicks;
			ticks = activeTicks;

			if (!string.IsNullOrEmpty(Info.DeploySound))
				Game.Sound.Play(SoundType.World, Info.DeploySound, self.CenterPosition);

			var wsb = wsbs.FirstEnabledTraitOrDefault();

			// If there is no animation to play just grant the upgrades that are used while deployed.
			// Alternatively, play the deploy animation and then grant the upgrades.
			if (string.IsNullOrEmpty(Info.DeployAnimation) || wsb == null)
				OnDeployCompleted();
			else
			{
				if (!string.IsNullOrEmpty(Info.DeployingCondition) && deployingToken == Actor.InvalidConditionToken)
					deployingToken = self.GrantCondition(Info.DeployingCondition);
				wsb.PlayCustomAnimation(self, Info.DeployAnimation, OnDeployCompleted);
			}
		}

		void OnDeployCompleted()
		{
			if (!string.IsNullOrEmpty(Info.DeployedCondition) && deployedToken == Actor.InvalidConditionToken)
				deployedToken = self.GrantCondition(Info.DeployedCondition);

			if (deployingToken != Actor.InvalidConditionToken)
				deployingToken = self.RevokeCondition(deployingToken);

			deployState = TimedDeployState.Active;
			UpdateReadyCondition();
		}

		void RevokeDeploy()
		{
			deployState = TimedDeployState.Undeploying;

			if (!string.IsNullOrEmpty(Info.UndeploySound))
				Game.Sound.Play(SoundType.World, Info.UndeploySound, self.CenterPosition);

			var wsb = wsbs.FirstEnabledTraitOrDefault();

			if (string.IsNullOrEmpty(Info.UndeployAnimation) || wsb == null)
				OnUndeployCompleted();
			else
			{
				if (!string.IsNullOrEmpty(Info.DeployingCondition) && deployingToken == Actor.InvalidConditionToken)
					deployingToken = self.GrantCondition(Info.DeployingCondition);
				wsb.PlayCustomAnimation(self, Info.UndeployAnimation, OnUndeployCompleted);
			}
		}

		void OnUndeployCompleted()
		{
			if (deployedToken != Actor.InvalidConditionToken)
				deployedToken = self.RevokeCondition(deployedToken);

			if (deployingToken != Actor.InvalidConditionToken)
				deployingToken = self.RevokeCondition(deployingToken);

			deployState = TimedDeployState.Charging;
			ticks = Info.CooldownTicks;
		}

		void ITick.Tick(Actor self)
		{
			TickCharge();
			UpdateReadyCondition();
		}

		void TickCharge()
		{
			if (IsTraitPaused || IsTraitDisabled)
				return;

			if (deployState == TimedDeployState.Ready || deployState == TimedDeployState.Deploying || deployState == TimedDeployState.Undeploying)
				return;

			if (--ticks < 0)
			{
				if (deployState == TimedDeployState.Charging)
				{
					// A charged cast waits for its charges (ReloadAmmoPool) before it is Ready.
					if (!HasEnoughAmmo())
					{
						ticks = 0;
						return;
					}

					ticks = Info.DeployedTicks;
					deployState = TimedDeployState.Ready;
				}
				else
					RevokeDeploy();
			}
		}

		// Ready to take a deploy order now: charged, not paused and not disabled. DeployBotModule (TimedAbility) reads it.
		public bool Ready => deployState == TimedDeployState.Ready && !IsTraitPaused && !IsTraitDisabled && HasEnoughAmmo();

		// Grants ReadyCondition exactly while Ready holds, so the condition marks a charged, deployable actor and nothing else.
		void UpdateReadyCondition()
		{
			if (string.IsNullOrEmpty(Info.ReadyCondition))
				return;

			if (Ready && readyToken == Actor.InvalidConditionToken)
				readyToken = self.GrantCondition(Info.ReadyCondition);
			else if (!Ready && readyToken != Actor.InvalidConditionToken)
				readyToken = self.RevokeCondition(readyToken);
		}

		float ISelectionBar.GetValue()
		{
			if (IsTraitDisabled || !Info.ShowSelectionBar || deployState == TimedDeployState.Undeploying)
				return 0f;

			if (deployState == TimedDeployState.Deploying || deployState == TimedDeployState.Ready)
				return 1f;

			// The window is the cooldown while Charging, and the window fixed at the press while Active.
			// A zero or negative denominator (no cooldown, or a window of 0 charges) shows an empty bar, never NaN or infinity.
			var total = deployState == TimedDeployState.Charging ? Info.CooldownTicks : activeTicks;
			if (total <= 0)
				return 0f;

			return deployState == TimedDeployState.Charging
				? (float)(total - ticks) / total
				: (float)ticks / total;
		}

		bool ISelectionBar.DisplayWhenEmpty { get { return !IsTraitDisabled && Info.ShowSelectionBar; } }

		Color ISelectionBar.GetColor() { return deployState == TimedDeployState.Charging ? Info.ChargingColor : Info.DischargingColor; }
	}
}
