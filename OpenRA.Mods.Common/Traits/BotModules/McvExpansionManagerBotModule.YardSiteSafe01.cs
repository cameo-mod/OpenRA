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

using System;
using System.Collections.Generic;
using System.Linq;
using OpenRA.Mods.Common.Activities;
using OpenRA.Traits;

namespace OpenRA.Mods.Common.Traits
{
	public partial class McvExpansionManagerBotModule
	{
		sealed class BoundYardOrder
		{
			public IBotYardSiteSafetyProvider Safety;
			public int Serial;
			public int StartTick;
			public int DeployTick = -1;
			public CPos Start;
			public CPos Planned;
			public CPos? Field;
			public string Issuer;
			public string Route;
			public string Cover = "unchecked";
			public bool Moving;
			public bool Retreat;
			public bool BindAfterStop;
			public int HomeSince = -1;
			public int NextHomeCheck;
		}

		readonly Dictionary<Actor, BoundYardOrder> yardOrders = [];
		readonly List<Actor> yardOrderScratch = [];
		readonly Dictionary<uint, (Actor Actor, int Since)> yardHomeClocks = [];
		readonly List<uint> expiredYardHomeClocks = [];
		int yardOrderSerial;
		readonly Dictionary<uint, int> yardRescanUntil = [];
		readonly List<uint> expiredYardRescans = [];

		bool HasStandingYard() => constructionYards.Actors.Any(a => a.IsInWorld && !a.IsDead);

		bool YardRescanHeld(Actor mcv) => yardRescanUntil.TryGetValue(mcv.ActorID, out var until) && world.WorldTick < until && HasStandingYard();

		bool RelocatingYard(Actor mcv)
		{
			if (conyardRelocationTimeouts.ContainsKey(mcv))
				return true;

			for (var activity = mcv.CurrentActivity; activity != null; activity = activity.NextActivity)
				if (activity is Transform { NativeYardRedeploy: true, IsCanceling: false })
					return true;

			return false;
		}

		IBotYardSiteSafetyProvider YardSafety(Actor mcv)
		{
			if (!player.IsBot || siteProviders == null || !HasStandingYard() || RelocatingYard(mcv))
				return null;

			foreach (var provider in siteProviders)
				if (provider is IBotYardSiteSafetyProvider safety && safety.BoundsYardDeployment(mcv))
					return safety;

			return null;
		}

		BoundYardOrder BeginYardOrder(Actor mcv, IBotYardSiteSafetyProvider provider, CPos planned, CPos? field,
			string issuer, string route = "planned", string cover = "unchecked", bool retreat = false)
		{
			var order = new BoundYardOrder
			{
				Safety = provider,
				Serial = ++yardOrderSerial,
				StartTick = world.WorldTick,
				Start = mcv.Location,
				Planned = planned,
				Field = field,
				Issuer = issuer,
				Route = route,
				Cover = cover,
				Retreat = retreat
			};
			yardOrders.Add(mcv, order);
			provider.NoteYardDeployment(mcv, order.Serial, "order", issuer, planned, mcv.Location, field, route, cover);
			return order;
		}

		void EndYardOrder(Actor mcv, string outcome, CPos? actual = null)
		{
			if (!yardOrders.Remove(mcv, out var order))
				return;

			order.Safety.NoteYardDeployment(mcv, order.Serial, outcome, order.Issuer, order.Planned, actual ?? mcv.Location, order.Field, order.Route, order.Cover);
		}

		void FailYardOrder(Actor mcv, BoundYardOrder order, string outcome)
		{
			if (order.Field is CPos field)
				order.Safety.NoteYardArrivalFailure(mcv, field);

			EndYardOrder(mcv, outcome);
			CloseOpenPlan(mcv, BotMcvPlanOutcome.Abandoned);
			activeMCVs.Remove(mcv);
			yardRescanUntil[mcv.ActorID] = world.WorldTick + (order.Field.HasValue ? Math.Max(1, Info.RevokeRescanTicks) : 250);
			scanInterval = Math.Min(scanInterval, Info.RevokeRescanTicks);
		}

		bool CanDeployBoundYard(Actor mcv)
		{
			var transformsInfo = mcv.Info.TraitInfo<TransformsInfo>();
			var building = world.Map.Rules.Actors[transformsInfo.IntoActor];
			var info = building.TraitInfoOrDefault<BuildingInfo>();
			return info != null && CanDeployAt(mcv.Location + transformsInfo.Offset, building, info, mcv);
		}

		void QueueBoundYardDeploy(IBot bot, Actor mcv, BoundYardOrder order)
		{
			order.DeployTick = world.WorldTick;
			var cell = mcv.Location;
			bot.QueueOrder(new Order("DeployTransform", mcv, Target.FromCell(world, cell), true)
			{
				ExtraLocation = order.Field ?? cell,
				ExtraData = (uint)order.Serial,
				TargetString = "yard_site_safe"
			});
			NoteYardDeployPosition(cell);
		}

		void TickBoundYardOrders(IBot bot)
		{
			if (yardRescanUntil.Count != 0)
			{
				expiredYardRescans.Clear();
				foreach (var (id, until) in yardRescanUntil)
					if (world.WorldTick >= until)
						expiredYardRescans.Add(id);

				foreach (var id in expiredYardRescans)
					yardRescanUntil.Remove(id);
			}

			if (yardHomeClocks.Count > 0)
			{
				expiredYardHomeClocks.Clear();
				foreach (var (id, clock) in yardHomeClocks)
					if (clock.Actor.IsDead || !clock.Actor.IsInWorld || clock.Actor.Owner != player)
						expiredYardHomeClocks.Add(id);

				foreach (var id in expiredYardHomeClocks)
					yardHomeClocks.Remove(id);
			}

			if (yardOrders.Count == 0)
				return;

			yardOrderScratch.Clear();
			yardOrderScratch.AddRange(yardOrders.Keys);
			var now = world.WorldTick;
			var dispatchGrace = Math.Max(25, Info.ScanForNewMcvInterval);
			foreach (var mcv in yardOrderScratch)
			{
				var order = yardOrders[mcv];
				if (mcv.ReplacedByActor is { IsInWorld: true, IsDead: false } yard)
				{
					EndYardOrder(mcv, "deployed", yard.Location);
					continue;
				}

				if (!mcv.IsInWorld || mcv.IsDead || mcv.Owner != player)
				{
					EndYardOrder(mcv, "lost");
					continue;
				}

				if (order.Issuer == YardLossIssuer)
				{
					TickBoundYardLoss(bot, mcv, order, now, dispatchGrace);
					continue;
				}

				if (order.HomeSince >= 0)
				{
					TickYardAtHome(bot, mcv, order, now);
					continue;
				}

				if (!WaitsForOrders(mcv.CurrentActivity))
				{
					order.Moving = true;
					continue;
				}

				if (order.DeployTick >= 0)
				{
					if (now - order.DeployTick >= dispatchGrace)
						FailYardOrder(mcv, order, "deploy_refused");

					continue;
				}

				if (order.DeployTick < 0 && !HasStandingYard() && CanDeployBoundYard(mcv))
				{
					order.Planned = mcv.Location;
					QueueBoundYardDeploy(bot, mcv, order);
					continue;
				}

				// A bot order crosses the normal order queue before the actor starts moving.
				if (!order.Moving && mcv.Location == order.Start && mcv.Location != order.Planned && now - order.StartTick < dispatchGrace)
					continue;

				if (order.Retreat)
				{
					EndYardOrder(mcv, mcv.Location == order.Planned ? "retreated" : "retreat_short");
					if (order.Safety.YardAtHome(mcv))
						HoldYardAtHome(mcv, order.Safety);
					else
						scanInterval = Math.Min(scanInterval, Info.RevokeRescanTicks);
					continue;
				}

				if (order.BindAfterStop || !HasStandingYard())
				{
					if (order.BindAfterStop && now <= order.StartTick)
						continue;

					if (CanDeployBoundYard(mcv))
					{
						order.Planned = mcv.Location;
						QueueBoundYardDeploy(bot, mcv, order);
					}
					else
						FailYardOrder(mcv, order, "illegal_cell");

					continue;
				}

				var covered = false;
				var safe = order.Issuer == "home_exit" ? mcv.Location == order.Planned
					: order.Safety.YardArrivalAllowed(mcv, order.Planned, order.Field, mcv.Location, out covered);
				order.Cover = covered ? "covered" : "uncovered";
				if (!safe || !CanDeployBoundYard(mcv))
				{
					FailYardOrder(mcv, order, safe ? "illegal_cell" : "arrival_refused");
					continue;
				}

				QueueBoundYardDeploy(bot, mcv, order);
			}

			yardOrderScratch.Clear();
		}

		void HoldYardAtHome(Actor mcv, IBotYardSiteSafetyProvider safety)
		{
			var order = BeginYardOrder(mcv, safety, mcv.Location, null, "home_hold", "not_needed", "uncovered");
			if (!yardHomeClocks.TryGetValue(mcv.ActorID, out var clock))
			{
				clock = (mcv, world.WorldTick);
				yardHomeClocks.Add(mcv.ActorID, clock);
			}

			order.HomeSince = clock.Since;
			order.NextHomeCheck = Math.Min(world.WorldTick + 250, Math.Max(world.WorldTick, clock.Since + 1500));
		}

		void TickYardAtHome(IBot bot, Actor mcv, BoundYardOrder order, int now)
		{
			if (!HasStandingYard())
			{
				EndYardOrder(mcv, "home_yard_lost");
				DeployMcv(bot, mcv, false);
				return;
			}

			if (!WaitsForOrders(mcv.CurrentActivity) || now < order.NextHomeCheck)
				return;

			order.NextHomeCheck = now + 250;

			if (!order.Safety.YardHomeThreatened(mcv))
			{
				EndYardOrder(mcv, "home_clear");
				scanInterval = Math.Min(scanInterval, Info.RevokeRescanTicks);
				return;
			}

			if (now - order.HomeSince < 1500 || !order.Safety.TryYardHomeExit(mcv, out var cell, out var via))
				return;

			EndYardOrder(mcv, "home_timeout");
			var exit = BeginYardOrder(mcv, order.Safety, cell, null, "home_exit", "safe_home");
			if (cell == mcv.Location)
			{
				if (CanDeployBoundYard(mcv))
					QueueBoundYardDeploy(bot, mcv, exit);
				else
					FailYardOrder(mcv, exit, "illegal_cell");
				return;
			}

			QueueViaOrders(bot, mcv, via);
			bot.QueueOrder(new Order("Move", mcv, Target.FromCell(world, cell), !via.IsDefaultOrEmpty));
		}

		bool TryYardDamageOrder(IBot bot, Actor mcv)
		{
			var safety = YardSafety(mcv);
			if (safety == null)
				return false;

			if (yardOrders.TryGetValue(mcv, out var current)
				&& (current.HomeSince >= 0 || current.Retreat || current.BindAfterStop || current.DeployTick >= 0 || current.Issuer == "home_exit"))
				return true;

			var covered = safety.YardDamageCovered(mcv);
			if (!covered && safety.YardAtHome(mcv))
			{
				if (current?.Field is CPos heading)
					safety.NoteYardArrivalFailure(mcv, heading);

				EndYardOrder(mcv, "damage_home_hold");
				CloseOpenPlan(mcv, BotMcvPlanOutcome.Revoked);
				activeMCVs.Remove(mcv);
				bot.QueueOrder(new Order("Stop", mcv, false));
				HoldYardAtHome(mcv, safety);
				return true;
			}

			if (!covered && safety.TryYardRetreat(mcv, out var home, out var via))
			{
				if (current?.Field is CPos exposed)
					safety.NoteYardArrivalFailure(mcv, exposed);

				EndYardOrder(mcv, "damage_replaced");
				CloseOpenPlan(mcv, BotMcvPlanOutcome.Revoked);
				activeMCVs.Remove(mcv);
				QueueViaOrders(bot, mcv, via);
				bot.QueueOrder(new Order("Move", mcv, Target.FromCell(world, home), !via.IsDefaultOrEmpty));
				BeginYardOrder(mcv, safety, home, null, "damage_retreat", "safe", "uncovered", retreat: true);
				return true;
			}

			EndYardOrder(mcv, "damage_replaced");
			CloseOpenPlan(mcv, BotMcvPlanOutcome.Revoked);
			activeMCVs.Remove(mcv);
			bot.QueueOrder(new Order("Stop", mcv, false));
			var order = BeginYardOrder(mcv, safety, mcv.Location, null, "damage_deploy",
				covered ? "not_needed" : "no_safe_route", covered ? "covered" : "uncovered");
			order.BindAfterStop = true;
			return true;
		}
	}
}
