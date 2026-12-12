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
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using NUnit.Framework;
using OpenRA.Mods.Common.Traits;

namespace OpenRA.Test
{
	// E-MCV-B extended (M2-d commit 1): plan waypoints (Via), DeployHere and Retreat acted on for a mobile MCV, and the provider
	// revoke. The router rows and the waypoint orders as pure functions, plus source pins on the manager. No World, no game.
	[TestFixture]
	public sealed class McvPlanViaTest
	{
		const string ManagerSource = "OpenRA.Mods.Common/Traits/BotModules/McvExpansionManagerBotModule.cs";

		sealed class OldShapeProvider : IBotMcvExpansionSiteProvider
		{
			public CPos? McvExpansionSite(Actor mcv) => null;
		}

		static string Source(string relativePath)
		{
			for (var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory); dir != null; dir = dir.Parent)
			{
				var candidate = Path.Combine(dir.FullName, relativePath);
				if (File.Exists(candidate))
					return File.ReadAllText(candidate);
			}

			Assert.Fail($"source file {relativePath} was not found above {TestContext.CurrentContext.TestDirectory}");
			return null;
		}

		// The text of the first brace block that follows the marker (the marker's own method or statement block).
		static string Block(string source, string marker)
		{
			var start = source.IndexOf(marker, StringComparison.Ordinal);
			Assert.That(start, Is.GreaterThanOrEqualTo(0), $"marker not found: {marker}");
			Assert.That(source.IndexOf(marker, start + 1, StringComparison.Ordinal), Is.EqualTo(-1), $"marker is not unique: {marker}");
			var open = source.IndexOf('{', start);
			var depth = 0;
			for (var i = open; i < source.Length; i++)
			{
				if (source[i] == '{')
					depth++;
				else if (source[i] == '}' && --depth == 0)
					return source.Substring(open, i - open + 1);
			}

			Assert.Fail($"unbalanced braces after marker: {marker}");
			return null;
		}

		static int IndexIn(string text, string value)
		{
			var index = text.IndexOf(value, StringComparison.Ordinal);
			Assert.That(index, Is.GreaterThanOrEqualTo(0), $"not found: {value}");
			return index;
		}

		static ImmutableArray<CPos> Cells(int count) => Enumerable.Range(0, count).Select(i => new CPos(i, i + 1)).ToImmutableArray();

		// ---- the router rows for the two kinds that are acted on now ------------------------------------------

		[Test]
		public void DeployHereRecordsAPlanAndDeploysAtTheCellForAMobileMcvAndAYardRefusesIt()
		{
			Assert.That(McvPlanRouter.Route(BotMcvPlanKind.DeployHere, false),
				Is.EqualTo(new McvPlanEffects(false, false, true, BotMcvPlanRejection.None, McvPlanAction.DeployAtCell)));
			Assert.That(McvPlanRouter.Route(BotMcvPlanKind.DeployHere, true),
				Is.EqualTo(new McvPlanEffects(false, false, false, BotMcvPlanRejection.WrongKindForActor, McvPlanAction.None)));
		}

		[Test]
		public void RetreatIsOneMoveWithNoPlanForAMobileMcvAndAYardRefusesIt()
		{
			Assert.That(McvPlanRouter.Route(BotMcvPlanKind.Retreat, false),
				Is.EqualTo(new McvPlanEffects(false, false, false, BotMcvPlanRejection.None, McvPlanAction.RetreatMove)));
			Assert.That(McvPlanRouter.Route(BotMcvPlanKind.Retreat, true),
				Is.EqualTo(new McvPlanEffects(false, false, false, BotMcvPlanRejection.WrongKindForActor, McvPlanAction.None)));
		}

		[Test]
		public void OnlyDeployHereAndRetreatCarryAnActionAndNeverForAYard()
		{
			foreach (var kind in Enum.GetValues<BotMcvPlanKind>())
			{
				foreach (var isYard in new[] { false, true })
				{
					var action = McvPlanRouter.Route(kind, isYard).Action;
					var expected = isYard ? McvPlanAction.None : kind switch
					{
						BotMcvPlanKind.DeployHere => McvPlanAction.DeployAtCell,
						BotMcvPlanKind.Retreat => McvPlanAction.RetreatMove,
						_ => McvPlanAction.None,
					};

					Assert.That(action, Is.EqualTo(expected), $"{kind} yard={isYard}");
				}
			}

			Assert.That(McvPlanRouter.Route((BotMcvPlanKind)99, false).Action, Is.EqualTo(McvPlanAction.None));
		}

		// ---- the waypoint orders ---------------------------------------------------------------------------

		[Test]
		public void NoWaypointsGiveNoOrders()
		{
			Assert.That(McvPlanRouter.ViaOrders(ImmutableArray<CPos>.Empty), Is.Empty);
			Assert.That(McvPlanRouter.ViaOrders(default), Is.Empty);
		}

		[Test]
		public void OneWaypointReplacesTheCurrentActivity()
		{
			var orders = McvPlanRouter.ViaOrders(ImmutableArray.Create(new CPos(4, 5))).ToArray();
			Assert.That(orders, Is.EqualTo(new[] { (new CPos(4, 5), false) }));
		}

		[Test]
		public void TheFirstWaypointIsNotQueuedAndTheRestAreQueuedInOrder()
		{
			var via = Cells(3);
			var orders = McvPlanRouter.ViaOrders(via).ToArray();
			Assert.That(orders.Select(o => o.Cell).ToArray(), Is.EqualTo(via.ToArray()));
			Assert.That(orders.Select(o => o.Queued).ToArray(), Is.EqualTo(new[] { false, true, true }));
		}

		// ---- the plan factories -----------------------------------------------------------------------------

		[Test]
		public void MoreThanMaxPlanViaWaypointsThrowAndMaxPlanViaIsAccepted()
		{
			Assert.That(BotMcvPlan.MaxPlanVia, Is.EqualTo(8));
			var cell = new CPos(3, 4);
			Assert.Throws<ArgumentException>(() => BotMcvPlan.FieldSite(cell, Cells(9)));
			Assert.Throws<ArgumentException>(() => BotMcvPlan.DeployHere(cell, Cells(9), 1));

			var plan = BotMcvPlan.DeployHere(cell, Cells(8), 7);
			Assert.That(plan.Kind, Is.EqualTo(BotMcvPlanKind.DeployHere));
			Assert.That(plan.Cell, Is.EqualTo(cell));
			Assert.That(plan.Token, Is.EqualTo(7));
			Assert.That(plan.Via.ToArray(), Is.EqualTo(Cells(8).ToArray()));
			Assert.That(BotMcvPlan.FieldSite(cell, Cells(2)).Kind, Is.EqualTo(BotMcvPlanKind.FieldSite));
			Assert.That(BotMcvPlan.FieldSite(cell, default(ImmutableArray<CPos>)).Via.IsDefaultOrEmpty, Is.True);
		}

		[Test]
		public void TheOldFactoriesAndTheDefaultPlanCarryNoWaypoints()
		{
			var cell = new CPos(3, 4);
			var plans = new BotMcvPlan[]
			{
				default,
				BotMcvPlan.NoOpinion,
				BotMcvPlan.Deferred(1),
				BotMcvPlan.NoLegalSite(2),
				BotMcvPlan.FieldSite(cell),
				BotMcvPlan.FieldSite(cell, 3),
				BotMcvPlan.DeployHere(cell),
				BotMcvPlan.DeployHere(cell, 4),
				BotMcvPlan.Retreat(cell, 5),
			};

			foreach (var plan in plans)
				Assert.That(plan.Via.IsDefaultOrEmpty, Is.True, plan.Kind.ToString());

			Assert.That(BotMcvPlan.FieldSite(cell, 3).Token, Is.EqualTo(3));
		}

		[Test]
		public void AProviderOfTheOldShapeNeverRevokes()
		{
			IBotMcvExpansionSiteProvider provider = new OldShapeProvider();
			Assert.That(provider.McvPlanRevoked(null), Is.False);
		}

		[Test]
		public void RevokedIsTheLastOutcome()
		{
			Assert.That(Enum.GetValues<BotMcvPlanOutcome>().Last(), Is.EqualTo(BotMcvPlanOutcome.Revoked));
		}

		// ---- source pins on the manager ----------------------------------------------------------------------

		[Test]
		public void TheRevokePassRunsEveryTickRightAfterTheRelocationTimeoutsAndOnlyOverASnapshotOfTheOpenPlans()
		{
			var source = Source(ManagerSource);
			var tick = Block(source, "void IBotTick.BotTick(IBot bot)");
			Assert.That(Regex.IsMatch(tick, @"^\{\s*TickConyardRelocationTimeouts\(\);\s*RevokeOpenPlans\(bot\);"), Is.True);
			Assert.That(Regex.Matches(source, @"RevokeOpenPlans\(bot\);").Count, Is.EqualTo(1));

			var revoke = Block(source, "void RevokeOpenPlans(IBot bot)");
			Assert.That(Regex.IsMatch(revoke, @"^\{\s*if \(issuedPlans\.Count == 0\)\s*return;"), Is.True);
			Assert.That(IndexIn(revoke, "revokeSnapshot.AddRange(issuedPlans.Keys);"), Is.LessThan(IndexIn(revoke, "foreach (var mcv in revokeSnapshot)")));
			Assert.That(revoke, Does.Not.Contain("foreach (var mcv in issuedPlans"));
			Assert.That(revoke, Does.Contain("siteProviders[open.Provider].McvPlanRevoked(mcv)"));
		}

		[Test]
		public void ARevokeStopsTheMcvClosesThePlanOnceDropsTheDestinationAndRescansSoon()
		{
			var source = Source(ManagerSource);
			Assert.That(Regex.Matches(source, @"CloseOpenPlan\(mcv, BotMcvPlanOutcome\.Revoked\);").Count, Is.EqualTo(1));

			var revoke = Block(source, "void RevokeOpenPlans(IBot bot)");
			var stop = IndexIn(revoke, "bot.QueueOrder(new Order(\"Stop\", mcv, false));");
			var close = IndexIn(revoke, "CloseOpenPlan(mcv, BotMcvPlanOutcome.Revoked);");
			var drop = IndexIn(revoke, "activeMCVs.Remove(mcv);");
			var rescan = IndexIn(revoke, "scanInterval = Math.Min(scanInterval, Info.RevokeRescanTicks);");
			Assert.That(stop, Is.LessThan(close));
			Assert.That(close, Is.LessThan(drop));
			Assert.That(drop, Is.LessThan(rescan));

			// CloseOpenPlan removes the plan, so a revoked plan is closed (and receipted) exactly once.
			var closeOpen = Block(source, "void CloseOpenPlan(Actor mcv, BotMcvPlanOutcome outcome)");
			Assert.That(closeOpen, Does.Contain("if (issuedPlans.Remove(mcv, out var open))"));
		}

		[Test]
		public void TheIdleScanFilterAndTheFirstTickInPlaceDeployStay()
		{
			var source = Source(ManagerSource);
			var scan = Block(source, "void DeployMcvs(IBot bot, bool chooseLocation)");
			Assert.That(scan, Does.Contain("a.Owner == player && a.IsIdle && Info.McvTypes.Contains(a.Info.Name)"));
			Assert.That(Regex.IsMatch(source, @"if \(firstTick\)\s*\{[^{}]*DeployMcvs\(bot, false\);[^{}]*firstTick = false;"), Is.True);

			var respond = Block(source, "void IBotRespondToAttack.RespondToAttack(IBot bot, Actor self, AttackInfo e)");
			Assert.That(respond, Does.Contain("DeployMcv(bot, self, false);"));

			var yard = Block(source, "bool TryQueueConyardRelocation(IBot bot, Actor conyard, bool fallback)");
			Assert.That(yard, Does.Contain("bot.QueueOrder(new Order(\"Move\", conyard, Target.FromCell(world, deployLocation.Value), false));"));
		}

		[Test]
		public void TheActedOnKindsBranchBeforeTheLegacySearchAndRetreatRecordsNothing()
		{
			var source = Source(ManagerSource);
			var deploy = Block(source, "void DeployMcv(IBot bot, Actor mcv, bool move)");
			var route = IndexIn(deploy, "var effects = McvPlanRouter.Route(plan.Kind, false);");
			Assert.That(route, Is.LessThan(IndexIn(deploy, "if (effects.Action == McvPlanAction.RetreatMove)")));
			Assert.That(IndexIn(deploy, "if (effects.Action == McvPlanAction.DeployAtCell)"), Is.LessThan(IndexIn(deploy, "if (!effects.RunsLegacyPath)")));
			Assert.That(IndexIn(deploy, "if (!effects.RunsLegacyPath)"), Is.LessThan(IndexIn(deploy, "ChooseMcvDeployLocation(mcv, actorInfo")));

			var retreat = Block(source, "void QueueRetreat(IBot bot, Actor mcv, in BotMcvPlan plan, int provider)");
			foreach (var forbidden in new[] { "issuedPlans", "activeMCVs", "SendReceipt(", "DeployTransform", "RequestLocation" })
				Assert.That(retreat, Does.Not.Contain(forbidden), $"Retreat must not touch {forbidden}");

			Assert.That(retreat, Does.Contain("RejectPlan(mcv, plan, provider, BotMcvPlanRejection.OffMap);"));
			Assert.That(Regex.Matches(retreat, @"bot\.QueueOrder\(").Count, Is.EqualTo(1));
			Assert.That(retreat, Does.Contain("bot.QueueOrder(new Order(\"Move\", mcv, Target.FromCell(world, plan.Cell.Value), false));"));
		}

		[Test]
		public void DeployHereChecksTheCellThenDrivesTheWaypointsThenRecordsLikeTheSearchPath()
		{
			var source = Source(ManagerSource);
			var cell = Block(source, "bool QueueDeployAtCell(");
			var offMap = IndexIn(cell, "BotMcvPlanRejection.OffMap");
			var illegal = IndexIn(cell, "BotMcvPlanRejection.IllegalCell");
			var via = IndexIn(cell, "QueueViaOrders(bot, mcv, plan.Via);");
			var move = IndexIn(cell, "bot.QueueOrder(new Order(\"Move\", mcv, Target.FromCell(world, cell), true));");
			var active = IndexIn(cell, "activeMCVs[mcv] = cell;");
			var record = IndexIn(cell, "issuedPlans[mcv] = (provider, plan);");
			var ordered = IndexIn(cell, "BotMcvPlanOutcome.Ordered");
			Assert.That(offMap, Is.LessThan(illegal));
			Assert.That(IndexIn(cell, "CanDeployAt(cell + offset, actorInfo, bi, mcv)"), Is.LessThan(illegal));
			Assert.That(illegal, Is.LessThan(via));
			Assert.That(via, Is.LessThan(move));
			Assert.That(move, Is.LessThan(active));
			Assert.That(active, Is.LessThan(record));
			Assert.That(record, Is.LessThan(ordered));

			// The caller queues the shared deploy only after a plan that was not refused.
			var deploy = Block(source, "void DeployMcv(IBot bot, Actor mcv, bool move)");
			Assert.That(Regex.IsMatch(deploy,
				@"if \(QueueDeployAtCell\(bot, mcv, plan, provider, effects, actorInfo, bi, transformsInfo\.Offset\)\)\s*QueueDeployTransform\(bot, mcv, plan\.Cell\.Value\);\s*return;"), Is.True);
		}

		[Test]
		public void TheFieldSiteWaypointsGoRightBeforeItsMoveAndTheDeployBlockIsShared()
		{
			var source = Source(ManagerSource);
			var deploy = Block(source, "void DeployMcv(IBot bot, Actor mcv, bool move)");
			Assert.That(Regex.IsMatch(deploy,
				@"QueueViaOrders\(bot, mcv, plan\.Via\);\s*bot\.QueueOrder\(new Order\(""Move"", mcv, Target\.FromCell\(world, desiredLocation\.Value\), true\)\);"), Is.True);
			Assert.That(deploy, Does.Contain("QueueDeployTransform(bot, mcv, desiredLocation.Value);"));

			var shared = Block(source, "void QueueDeployTransform(IBot bot, Actor mcv, CPos desiredLocation)");
			Assert.That(shared, Does.Contain("bot.QueueOrder(new Order(\"DeployTransform\", mcv, true));"));
			Assert.That(shared, Does.Contain("n.UpdatedBaseCenter(desiredLocation);"));
			Assert.That(shared, Does.Contain("n.UpdatedDefenseCenter(desiredLocation);"));
			Assert.That(Regex.Matches(source, @"new Order\(""DeployTransform""").Count, Is.EqualTo(1));
		}
	}
}
