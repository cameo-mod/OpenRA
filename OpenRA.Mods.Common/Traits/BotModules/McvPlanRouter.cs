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
using System.Collections.Immutable;

namespace OpenRA.Mods.Common.Traits
{
	/// <summary>What the manager does for one plan kind: one row of the side-effect table. Pure data.</summary>
	/// <param name="RunsLegacyPath">The manager's own search, its bookkeeping, the order and the base notice all run (today's path).</param>
	/// <param name="UsesPlanSite">The plan's cell replaces the manager's own expansion centre (FieldSite).</param>
	/// <param name="RecordsPlan">The orders that follow are recorded as an open plan and answered with receipts (mobile MCVs only).</param>
	/// <param name="Rejection">Not None: nothing happens and the provider gets a Rejected receipt with this reason.</param>
	/// <param name="Action">Not None: the manager acts on the plan's own cell instead of its search (DeployHere, Retreat).</param>
	public readonly record struct McvPlanEffects(bool RunsLegacyPath, bool UsesPlanSite, bool RecordsPlan, BotMcvPlanRejection Rejection,
		McvPlanAction Action = McvPlanAction.None);

	/// <summary>What the manager does with the plan's own cell when it does not run its search.</summary>
	public enum McvPlanAction
	{
		/// <summary>Nothing of its own: the legacy path, a silent no-op or a rejection, as the other fields say.</summary>
		None,

		/// <summary>Checked (on the map, legal placement), then the waypoints, a Move to the cell and the deploy (DeployHere).</summary>
		DeployAtCell,

		/// <summary>One non-queued Move to the cell; no open plan, no receipt, no bookkeeping (Retreat).</summary>
		RetreatMove,
	}

	/// <summary>How an open plan stands this scan.</summary>
	public enum McvPlanSettlement
	{
		/// <summary>Still in progress; nothing to report.</summary>
		Open,

		/// <summary>The MCV transformed into a living building.</summary>
		Deployed,

		/// <summary>The MCV is gone with no living replacement, or changed owner.</summary>
		Lost,

		/// <summary>The MCV was replaced by another MCV: the plan follows the replacement.</summary>
		Rekeyed,
	}

	/// <summary>The facts about a plan's MCV that decide its settlement. Plain values so the rule runs without a World.</summary>
	public readonly record struct McvPlanSubject(bool IsDead, bool IsInWorld, bool OwnedByBot, bool ReplacementAliveInWorld, bool ReplacementIsMcv);

	/// <summary>
	/// The plan contract's decisions as pure functions (no World, no actors): which provider answer wins, what each kind means
	/// for the manager, and when an open plan is settled. The manager calls these and does the I/O; the tests assert the table.
	/// </summary>
	public static class McvPlanRouter
	{
		/// <summary>
		/// Ask providers in trait order, lazily; the first answer whose kind is not NoOpinion wins and later providers are not asked.
		/// <paramref name="winner"/> is the index of that provider, or -1 when every provider (or none) said NoOpinion.
		/// </summary>
		public static BotMcvPlan Resolve(int providerCount, Func<int, BotMcvPlan> ask, out int winner)
		{
			for (var i = 0; i < providerCount; i++)
			{
				var plan = ask(i);
				if (plan.Kind != BotMcvPlanKind.NoOpinion)
				{
					winner = i;
					return plan;
				}
			}

			winner = -1;
			return default;
		}

		/// <summary>What the manager does for <paramref name="kind"/>; a construction yard (<paramref name="isYard"/>) cannot take the mobile-only kinds.</summary>
		public static McvPlanEffects Route(BotMcvPlanKind kind, bool isYard)
		{
			switch (kind)
			{
				case BotMcvPlanKind.NoOpinion:
					return new McvPlanEffects(true, false, false, BotMcvPlanRejection.None);

				case BotMcvPlanKind.FieldSite:
					return new McvPlanEffects(true, true, !isYard, BotMcvPlanRejection.None);

				// The provider owns the way out: no order, no bookkeeping, no receipt (nothing for the provider to learn).
				case BotMcvPlanKind.Deferred:
				case BotMcvPlanKind.NoLegalSite:
					return new McvPlanEffects(false, false, false, BotMcvPlanRejection.None);

				// Found the base on exactly the plan's cell: no search, an open plan with receipts (mobile MCVs only).
				case BotMcvPlanKind.DeployHere:
					return isYard
						? new McvPlanEffects(false, false, false, BotMcvPlanRejection.WrongKindForActor)
						: new McvPlanEffects(false, false, true, BotMcvPlanRejection.None, McvPlanAction.DeployAtCell);

				// Out of reach: one Move, nothing recorded and no receipt (the provider owns the way back).
				case BotMcvPlanKind.Retreat:
					return isYard
						? new McvPlanEffects(false, false, false, BotMcvPlanRejection.WrongKindForActor)
						: new McvPlanEffects(false, false, false, BotMcvPlanRejection.None, McvPlanAction.RetreatMove);

				// A kind added to the contract later and not acted on by this build: refuse explicitly instead of guessing.
				default:
					return new McvPlanEffects(false, false, false, isYard ? BotMcvPlanRejection.WrongKindForActor : BotMcvPlanRejection.Unsupported);
			}
		}

		/// <summary>
		/// The Move orders for a plan's waypoints, in order: the first replaces the current activity (not queued), the rest are
		/// queued behind it. An empty or default array gives none.
		/// </summary>
		public static IEnumerable<(CPos Cell, bool Queued)> ViaOrders(ImmutableArray<CPos> via)
		{
			if (via.IsDefaultOrEmpty)
				yield break;

			for (var i = 0; i < via.Length; i++)
				yield return (via[i], i > 0);
		}

		/// <summary>
		/// The state of an open plan. Lost means gone with no living replacement or changed owner; an MCV that is alive but out
		/// of the world (inside a transport or a tunnel) stays open.
		/// </summary>
		public static McvPlanSettlement Settle(in McvPlanSubject subject)
		{
			if (!subject.OwnedByBot)
				return McvPlanSettlement.Lost;

			if (!subject.IsDead)
				return McvPlanSettlement.Open;

			if (!subject.ReplacementAliveInWorld)
				return McvPlanSettlement.Lost;

			return subject.ReplacementIsMcv ? McvPlanSettlement.Rekeyed : McvPlanSettlement.Deployed;
		}
	}
}
