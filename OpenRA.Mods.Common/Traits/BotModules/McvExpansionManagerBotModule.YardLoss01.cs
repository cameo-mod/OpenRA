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
	public static class McvYardLossCA
	{
		public static bool Triggered(bool ownYardLost, int standing) => ownYardLost && standing <= 1;

		public static bool StartsEpisode(bool active, bool free) => !active && free;

		public static bool KeepTarget(int oldSteps, McvYardLossSite site, int newSteps) =>
			oldSteps >= 0 && (site == McvYardLossSite.None || site == McvYardLossSite.Found && oldSteps <= newSteps);

		public static bool Release(McvYardLossSite site, int failures) => site == McvYardLossSite.None || failures >= 3;

		public static bool OwnCellAllowed(bool hit, bool searchComplete) => !hit || searchComplete;

		public static bool SafeEscape(CPos start, IReadOnlyList<CPos> reversePath, Func<CPos, bool> threatened, bool requireClearEnd = true)
		{
			var escaping = threatened(start);
			for (var i = reversePath.Count - 1; i >= 0; i--)
			{
				if (threatened(reversePath[i]))
				{
					if (!escaping)
						return false;
				}
				else
					escaping = false;
			}

			return !requireClearEnd || !escaping;
		}
	}

	public partial class McvExpansionManagerBotModule
	{
		const string YardLossIssuer = "yard_loss";
		IBotMcvYardLossProvider yardLossProvider;
		bool yardLossProviderResolved;
		HashSet<Actor> lastYardLossYards = [];
		HashSet<Actor> yardLossYards = [];
		Actor yardLossSubject;
		CPos yardLossOrigin;
		int yardLossRetryAt;
		int yardLossCursor;
		int yardLossFailures;
		bool yardLossHit;
		bool yardLossStopping;
		int yardLossStopDeadline;

		bool YardLossBound(Actor mcv) => yardOrders.TryGetValue(mcv, out var order) && order.Issuer == YardLossIssuer;

		void TickYardLossRecovery(IBot bot)
		{
			if (!yardLossProviderResolved)
			{
				yardLossProviderResolved = true;
				yardLossProvider = player.PlayerActor.TraitsImplementing<IBotMcvYardLossProvider>().FirstOrDefault();
			}

			var scout = yardLossProvider;
			if (scout?.YardLossRecoveryEnabled != true)
				return;

			yardLossYards.Clear();
			foreach (var yard in constructionYards.Actors)
				if (yard.IsInWorld && !yard.IsDead && yard.Owner == player)
					yardLossYards.Add(yard);

			var yardLost = false;
			foreach (var previous in lastYardLossYards)
				if (!yardLossYards.Contains(previous) && !conyardRelocationTimeouts.ContainsKey(previous)
					&& previous.ReplacedByActor is not { IsInWorld: true, IsDead: false })
				{
					yardLost = true;
					break;
				}

			(lastYardLossYards, yardLossYards) = (yardLossYards, lastYardLossYards);
			var now = world.WorldTick;
			if (yardLossSubject != null && (!yardLossSubject.IsInWorld || yardLossSubject.IsDead || yardLossSubject.Owner != player))
				CloseYardLossDecision();

			if (McvYardLossCA.Triggered(yardLost, lastYardLossYards.Count) && yardLossSubject == null)
			{
				var available = constructionMcvs.Actors.Where(AvailableYardLossMcv)
					.OrderBy(a => a.ActorID).FirstOrDefault(scout.TakeYardLossMcv);
				if (McvYardLossCA.StartsEpisode(yardLossSubject != null, available != null))
				{
					yardLossSubject = available;
					yardLossOrigin = available.Location;
					yardLossRetryAt = now;
				}
			}

			var mcv = yardLossSubject;
			if (mcv == null || YardLossBound(mcv) || now < yardLossRetryAt)
				return;

			if (lastYardLossYards.Count > 1 || !scout.TakeYardLossMcv(mcv))
			{
				CloseYardLossDecision();
				return;
			}

			yardLossRetryAt = now + Math.Max(1, Info.RevokeRescanTicks);
			if (yardLossStopping)
			{
				if (!WaitsForOrders(mcv.CurrentActivity))
				{
					if (now >= yardLossStopDeadline)
						CloseYardLossDecision();
					return;
				}

				yardLossOrigin = mcv.Location;
				yardLossStopping = false;
			}

			var site = scout.FindYardLossSite(mcv, yardLossOrigin, yardLossHit, ref yardLossCursor, out var cell, out var via, out var steps);
			if (site == McvYardLossSite.Searching)
				return; // Preserve the existing trip until a complete comparison is possible.

			var retained = -1;
			if (yardOrders.TryGetValue(mcv, out var old) && old.HomeSince < 0 && !old.Retreat && !old.BindAfterStop
				&& mcv.CurrentActivity is Move leg && leg.RemainingPathTo(old.Planned) is { } path
				&& scout.YardLossPathSafe(mcv, old.Planned, path))
				retained = path.Count;

			if (McvYardLossCA.KeepTarget(retained, site, steps))
			{
				var target = old.Planned;
				EndYardOrder(mcv, "yard_loss_keep");
				var keep = BeginYardOrder(mcv, scout, target, null, YardLossIssuer, "kept", "safe");
				keep.Moving = true;
				return;
			}

			if (McvYardLossCA.Release(site, yardLossFailures))
			{
				CloseYardLossDecision();
				return;
			}

			if (!WaitsForOrders(mcv.CurrentActivity) || old != null || issuedPlans.ContainsKey(mcv))
				bot.QueueOrder(new Order("Stop", mcv, false));

			EndYardOrder(mcv, "yard_loss_redirect");
			CloseOpenPlan(mcv, BotMcvPlanOutcome.Abandoned);
			activeMCVs.Remove(mcv);
			if (!scout.TakeYardLossMcv(mcv))
			{
				CloseYardLossDecision();
				return;
			}

			QueueViaOrders(bot, mcv, via);
			if (cell != mcv.Location || !WaitsForOrders(mcv.CurrentActivity))
				bot.QueueOrder(new Order("Move", mcv, Target.FromCell(world, cell), true));

			activeMCVs[mcv] = cell;
			BeginYardOrder(mcv, scout, cell, null, YardLossIssuer, "local", "safe");
		}

		void CloseYardLossDecision()
		{
			yardLossSubject = null;
			yardLossCursor = 0;
			yardLossFailures = 0;
			yardLossHit = false;
			yardLossStopping = false;
		}

		bool AnswerYardLossDamage(IBot bot, Actor mcv)
		{
			if (!ReferenceEquals(mcv, yardLossSubject))
				return false;

			if (!yardLossHit)
			{
				yardLossHit = true;
				yardLossCursor = 0;
			}

			if (!YardLossBound(mcv) || WaitsForOrders(mcv.CurrentActivity))
				return false;

			var order = yardOrders[mcv];
			if (order.DeployTick >= 0)
				return false;

			if (!YardLossDriveSafe(mcv, order))
				FailYardLoss(bot, mcv, "yard_loss_danger", true);

			return ReferenceEquals(mcv, yardLossSubject);
		}

		bool YardLossDriveSafe(Actor mcv, BoundYardOrder order)
		{
			var scout = (IBotMcvYardLossProvider)order.Safety;
			return mcv.CurrentActivity is Move leg && leg.RemainingPathTo() is { } remaining
				? scout.YardLossPathSafe(mcv, order.Planned, remaining)
				: scout.YardLossDestinationSafe(order.Planned);
		}

		bool LiveYardLossMcv(Actor mcv) =>
			mcv.Owner == player && mcv.IsInWorld && !mcv.IsDead && !RelocatingYard(mcv) && !YardLossBound(mcv);

		bool AvailableYardLossMcv(Actor mcv) => LiveYardLossMcv(mcv)
			&& (yardOrders.TryGetValue(mcv, out var order) ? order.DeployTick < 0 : WaitsForOrders(mcv.CurrentActivity) || issuedPlans.ContainsKey(mcv));

		void TickBoundYardLoss(IBot bot, Actor mcv, BoundYardOrder order, int now, int grace)
		{
			if (!WaitsForOrders(mcv.CurrentActivity))
			{
				order.Moving = true;
				if (order.DeployTick < 0 && now >= yardLossRetryAt)
				{
					yardLossRetryAt = now + Math.Max(1, Info.RevokeRescanTicks);
					if (!YardLossDriveSafe(mcv, order))
						FailYardLoss(bot, mcv, "yard_loss_danger", true);
				}

				return;
			}

			if (order.DeployTick < 0)
			{
				if (mcv.Location == order.Planned && CanDeployBoundYard(mcv)
					&& ((IBotMcvYardLossProvider)order.Safety).YardLossCellSafe(mcv, mcv.Location))
				{
					QueueBoundYardDeploy(bot, mcv, order);
					return;
				}

				if (!order.Moving && now - order.StartTick < grace)
					return;
			}
			else if (now - order.DeployTick < grace)
				return;

			FailYardLoss(bot, mcv, "yard_loss_refused", false);
		}

		void FailYardLoss(IBot bot, Actor mcv, string reason, bool stop)
		{
			if (stop)
				bot.QueueOrder(new Order("Stop", mcv, false));

			EndYardOrder(mcv, reason);
			CloseOpenPlan(mcv, BotMcvPlanOutcome.Abandoned);
			activeMCVs.Remove(mcv);
			yardLossFailures++;
			if (McvYardLossCA.Release(McvYardLossSite.Searching, yardLossFailures))
			{
				CloseYardLossDecision();
				return;
			}

			yardLossCursor = 0;
			yardLossOrigin = mcv.Location;
			yardLossStopping = stop;
			yardLossStopDeadline = world.WorldTick + Math.Max(25, Info.ScanForNewMcvInterval);
			yardLossRetryAt = world.WorldTick + Math.Max(1, Info.RevokeRescanTicks);
		}
	}
}
