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
using System.IO;
using System.Linq;
using System.Reflection;
using System.Text.RegularExpressions;
using NUnit.Framework;
using OpenRA.Mods.Common.Traits;

namespace OpenRA.Test
{
	// E-MCV-A: the plan contract's decisions (which answer wins, what each kind means for the manager, when an open plan
	// settles) as pure functions, plus source pins that keep the manager's existing behaviour byte-identical for the answers
	// that exist today (no provider, NoOpinion, FieldSite). No World, no actors, no game.
	[TestFixture]
	public sealed class McvPlanRouterTest
	{
		const string ManagerSource = "OpenRA.Mods.Common/Traits/BotModules/McvExpansionManagerBotModule.cs";

		static readonly BotMcvPlanKind[] AllKinds = Enum.GetValues<BotMcvPlanKind>();

		sealed class OldShapeProvider : IBotMcvExpansionSiteProvider
		{
			readonly CPos? site;

			public OldShapeProvider(CPos? site)
			{
				this.site = site;
			}

			public CPos? McvExpansionSite(Actor mcv) => site;
		}

		sealed class NewShapeProvider : IBotMcvExpansionSiteProvider
		{
			readonly BotMcvPlan answer;

			public NewShapeProvider(BotMcvPlan answer)
			{
				this.answer = answer;
			}

			public CPos? McvExpansionSite(Actor mcv) => null;

			public BotMcvPlan McvExpansionPlan(Actor mcv) => answer;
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

		static McvPlanEffects Effects(bool legacy, bool usesSite, bool records, BotMcvPlanRejection rejection) => new(legacy, usesSite, records, rejection);

		// ---- the side-effect table, row by row -------------------------------------------------------------

		[Test]
		public void NoOpinionRunsTheLegacyPathForAMobileMcvAndForAYard()
		{
			Assert.That(McvPlanRouter.Route(BotMcvPlanKind.NoOpinion, false), Is.EqualTo(Effects(true, false, false, BotMcvPlanRejection.None)));
			Assert.That(McvPlanRouter.Route(BotMcvPlanKind.NoOpinion, true), Is.EqualTo(Effects(true, false, false, BotMcvPlanRejection.None)));
		}

		[Test]
		public void FieldSiteRunsTheLegacyPathAroundTheSiteAndRecordsAPlanOnlyForAMobileMcv()
		{
			Assert.That(McvPlanRouter.Route(BotMcvPlanKind.FieldSite, false), Is.EqualTo(Effects(true, true, true, BotMcvPlanRejection.None)));
			Assert.That(McvPlanRouter.Route(BotMcvPlanKind.FieldSite, true), Is.EqualTo(Effects(true, true, false, BotMcvPlanRejection.None)));
		}

		[TestCase(BotMcvPlanKind.Deferred, false)]
		[TestCase(BotMcvPlanKind.Deferred, true)]
		[TestCase(BotMcvPlanKind.NoLegalSite, false)]
		[TestCase(BotMcvPlanKind.NoLegalSite, true)]
		public void DeferredAndNoLegalSiteDoNothingSayNothingAndNeverAskTheNativeSearch(BotMcvPlanKind kind, bool isYard)
		{
			Assert.That(McvPlanRouter.Route(kind, isYard), Is.EqualTo(Effects(false, false, false, BotMcvPlanRejection.None)));
		}

		[Test]
		public void KindsTheManagerDoesNotActOnAreRefusedExplicitly()
		{
			// M2-d: DeployHere and Retreat are acted on for a mobile MCV now (McvPlanViaTest); a yard still refuses both.
			foreach (var kind in new[] { BotMcvPlanKind.DeployHere, BotMcvPlanKind.Retreat })
				Assert.That(McvPlanRouter.Route(kind, true), Is.EqualTo(Effects(false, false, false, BotMcvPlanRejection.WrongKindForActor)), kind.ToString());

			// An out-of-range value (a provider built against a newer contract) is refused, never routed to the legacy path.
			Assert.That(McvPlanRouter.Route((BotMcvPlanKind)99, false).RunsLegacyPath, Is.False);
			Assert.That(McvPlanRouter.Route((BotMcvPlanKind)99, false).Rejection, Is.EqualTo(BotMcvPlanRejection.Unsupported));
		}

		[Test]
		public void OnlyNoOpinionAndFieldSiteEverReachTheLegacyPathAndARefusalNeverRunsAnything()
		{
			foreach (var kind in AllKinds)
			{
				foreach (var isYard in new[] { false, true })
				{
					var effects = McvPlanRouter.Route(kind, isYard);
					Assert.That(effects.RunsLegacyPath, Is.EqualTo(kind is BotMcvPlanKind.NoOpinion or BotMcvPlanKind.FieldSite), $"{kind} yard={isYard}");
					Assert.That(effects.UsesPlanSite, Is.EqualTo(kind == BotMcvPlanKind.FieldSite), $"{kind} yard={isYard}");
					if (effects.Rejection != BotMcvPlanRejection.None)
						Assert.That(effects, Is.EqualTo(Effects(false, false, false, effects.Rejection)), $"{kind} yard={isYard}");
				}
			}
		}

		[Test]
		public void TheRouterIsPureAndHoldsNoState()
		{
			var fields = typeof(McvPlanRouter).GetFields(BindingFlags.Static | BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic);
			Assert.That(fields, Is.Empty);
		}

		// ---- first non-NoOpinion wins ---------------------------------------------------------------------

		[Test]
		public void NoProviderMeansNoOpinionAndNoWinner()
		{
			var plan = McvPlanRouter.Resolve(0, _ => throw new InvalidOperationException("no provider may be asked"), out var winner);
			Assert.That(plan.Kind, Is.EqualTo(BotMcvPlanKind.NoOpinion));
			Assert.That(winner, Is.EqualTo(-1));
		}

		[Test]
		public void AllNoOpinionAsksEveryProviderOnceAndMeansLegacy()
		{
			var asked = new List<int>();
			var plan = McvPlanRouter.Resolve(3, i => { asked.Add(i); return BotMcvPlan.NoOpinion; }, out var winner);
			Assert.That(plan.Kind, Is.EqualTo(BotMcvPlanKind.NoOpinion));
			Assert.That(winner, Is.EqualTo(-1));
			Assert.That(asked, Is.EqualTo(new[] { 0, 1, 2 }));
		}

		[Test]
		public void TheFirstAnswerThatIsNotNoOpinionWinsAndLaterProvidersAreNotAsked()
		{
			var asked = new List<int>();
			var answers = new[] { BotMcvPlan.NoOpinion, BotMcvPlan.FieldSite(new CPos(7, 8), 42), BotMcvPlan.FieldSite(new CPos(1, 1)) };
			var plan = McvPlanRouter.Resolve(3, i => { asked.Add(i); return answers[i]; }, out var winner);
			Assert.That(winner, Is.EqualTo(1));
			Assert.That(plan.Kind, Is.EqualTo(BotMcvPlanKind.FieldSite));
			Assert.That(plan.Cell, Is.EqualTo(new CPos(7, 8)));
			Assert.That(plan.Token, Is.EqualTo(42));
			Assert.That(asked, Is.EqualTo(new[] { 0, 1 }));
		}

		[Test]
		public void ADeferredAnswerWinsOverALaterFieldSite()
		{
			// The old rule skipped nulls and took the first site; Deferred is an answer, so it ends the asking.
			var answers = new[] { BotMcvPlan.Deferred(), BotMcvPlan.FieldSite(new CPos(1, 1)) };
			var plan = McvPlanRouter.Resolve(2, i => answers[i], out var winner);
			Assert.That(plan.Kind, Is.EqualTo(BotMcvPlanKind.Deferred));
			Assert.That(winner, Is.EqualTo(0));
		}

		[Test]
		public void ResolveIsDeterministicForTheSameAnswers()
		{
			var answers = new[] { BotMcvPlan.NoOpinion, BotMcvPlan.NoLegalSite(5) };
			var first = McvPlanRouter.Resolve(2, i => answers[i], out var winnerA);
			var second = McvPlanRouter.Resolve(2, i => answers[i], out var winnerB);
			Assert.That(first.Kind, Is.EqualTo(second.Kind));
			Assert.That(first.Token, Is.EqualTo(second.Token));
			Assert.That(winnerA, Is.EqualTo(winnerB));
		}

		// ---- the types and the old-shape adapter -------------------------------------------------------------

		[Test]
		public void TheDefaultPlanIsNoOpinionWithoutACell()
		{
			var plan = default(BotMcvPlan);
			Assert.That(plan.Kind, Is.EqualTo(BotMcvPlanKind.NoOpinion));
			Assert.That(plan.Cell, Is.Null);
			Assert.That(BotMcvPlan.NoOpinion.Kind, Is.EqualTo(BotMcvPlanKind.NoOpinion));
		}

		[Test]
		public void EveryFactoryBuildsItsKindAndCarriesTheCellOnlyWhereTheKindHasOne()
		{
			var cell = new CPos(3, 4);
			Assert.That(BotMcvPlan.Deferred(9).Kind, Is.EqualTo(BotMcvPlanKind.Deferred));
			Assert.That(BotMcvPlan.Deferred(9).Cell, Is.Null);
			Assert.That(BotMcvPlan.Deferred(9).Token, Is.EqualTo(9));
			Assert.That(BotMcvPlan.NoLegalSite().Kind, Is.EqualTo(BotMcvPlanKind.NoLegalSite));
			Assert.That(BotMcvPlan.NoLegalSite().Cell, Is.Null);
			Assert.That(BotMcvPlan.FieldSite(cell).Cell, Is.EqualTo(cell));
			Assert.That(BotMcvPlan.DeployHere(cell).Kind, Is.EqualTo(BotMcvPlanKind.DeployHere));
			Assert.That(BotMcvPlan.DeployHere(cell).Cell, Is.EqualTo(cell));
			Assert.That(BotMcvPlan.Retreat(cell, 2).Kind, Is.EqualTo(BotMcvPlanKind.Retreat));
			Assert.That(BotMcvPlan.Retreat(cell, 2).Token, Is.EqualTo(2));
		}

		[Test]
		public void AnOldShapeProviderAdaptsToFieldSiteForASiteAndToNoOpinionForNull()
		{
			IBotMcvExpansionSiteProvider withSite = new OldShapeProvider(new CPos(10, 20));
			var plan = withSite.McvExpansionPlan(null);
			Assert.That(plan.Kind, Is.EqualTo(BotMcvPlanKind.FieldSite));
			Assert.That(plan.Cell, Is.EqualTo(new CPos(10, 20)));
			Assert.That(plan.Token, Is.EqualTo(0));

			IBotMcvExpansionSiteProvider without = new OldShapeProvider(null);
			Assert.That(without.McvExpansionPlan(null).Kind, Is.EqualTo(BotMcvPlanKind.NoOpinion));
		}

		[Test]
		public void TheDefaultReceiptDoesNothingAndAnOldShapeProviderNeverSeesAFailure()
		{
			IBotMcvExpansionSiteProvider provider = new OldShapeProvider(null);
			foreach (var outcome in Enum.GetValues<BotMcvPlanOutcome>())
				Assert.DoesNotThrow(() => provider.McvPlanReceipt(null, BotMcvPlan.FieldSite(new CPos(1, 1)), outcome, BotMcvPlanRejection.None, null));
		}

		[Test]
		public void AnOldShapeProviderResolvesLikeTheOldFirstNonNullSiteLoop()
		{
			var providers = new IBotMcvExpansionSiteProvider[]
			{
				new OldShapeProvider(null),
				new OldShapeProvider(new CPos(5, 6)),
				new OldShapeProvider(new CPos(9, 9)),
			};

			var plan = McvPlanRouter.Resolve(providers.Length, i => providers[i].McvExpansionPlan(null), out var winner);
			Assert.That(winner, Is.EqualTo(1));
			Assert.That(plan.Kind, Is.EqualTo(BotMcvPlanKind.FieldSite));
			Assert.That(plan.Cell, Is.EqualTo(new CPos(5, 6)));
		}

		[Test]
		public void ANewShapeProviderAnswersThroughTheInterface()
		{
			IBotMcvExpansionSiteProvider provider = new NewShapeProvider(BotMcvPlan.NoLegalSite(3));
			var plan = provider.McvExpansionPlan(null);
			Assert.That(plan.Kind, Is.EqualTo(BotMcvPlanKind.NoLegalSite));
			Assert.That(plan.Token, Is.EqualTo(3));
		}

		// ---- when an open plan settles ---------------------------------------------------------------------

		static McvPlanSettlement Settle(bool dead, bool inWorld, bool owned, bool replacementAlive, bool replacementIsMcv) =>
			McvPlanRouter.Settle(new McvPlanSubject(dead, inWorld, owned, replacementAlive, replacementIsMcv));

		[Test]
		public void ALivingMcvInTheWorldKeepsItsPlanOpen()
		{
			Assert.That(Settle(false, true, true, false, false), Is.EqualTo(McvPlanSettlement.Open));
		}

		[Test]
		public void AnMcvThatIsAliveButOutOfTheWorldInATransportOrATunnelKeepsItsPlanOpen()
		{
			Assert.That(Settle(false, false, true, false, false), Is.EqualTo(McvPlanSettlement.Open));
		}

		[Test]
		public void AnMcvThatChangedOwnerIsLostEvenWhileItIsAliveAndInTheWorld()
		{
			Assert.That(Settle(false, true, false, false, false), Is.EqualTo(McvPlanSettlement.Lost));
			Assert.That(Settle(true, false, false, true, false), Is.EqualTo(McvPlanSettlement.Lost));
		}

		[Test]
		public void ADeadMcvWithALivingNonMcvReplacementIsDeployed()
		{
			Assert.That(Settle(true, false, true, true, false), Is.EqualTo(McvPlanSettlement.Deployed));
		}

		[Test]
		public void ADeadMcvReplacedByAnotherMcvFollowsTheReplacementAndIsNoReceipt()
		{
			Assert.That(Settle(true, false, true, true, true), Is.EqualTo(McvPlanSettlement.Rekeyed));
		}

		[Test]
		public void ADeadMcvWithNoLivingReplacementIsLost()
		{
			Assert.That(Settle(true, false, true, false, false), Is.EqualTo(McvPlanSettlement.Lost));
			Assert.That(Settle(true, false, true, false, true), Is.EqualTo(McvPlanSettlement.Lost));
		}

		// ---- source pins: the manager is byte-identical for the answers that exist today --------------------------

		[Test]
		public void TheProvidersAreAskedByTheCallerBeforeTheLegacySearchAndThePerProviderLoopIsGone()
		{
			var source = Source(ManagerSource);
			Assert.That(source, Does.Not.Contain("McvExpansionSite("));
			Assert.That(Regex.Matches(source, @"\.McvExpansionPlan\(").Count, Is.EqualTo(1));

			var deploy = Block(source, "void DeployMcv(IBot bot, Actor mcv, bool move)");
			Assert.That(IndexIn(deploy, "AskSiteProviders(mcv, out var provider)"), Is.LessThan(IndexIn(deploy, "ChooseMcvDeployLocation(mcv, actorInfo")));

			var choose = Block(source, "(CPos? DeployLoc, CPos? ResourceLoc, CPos? CheckLoc, int Attraction) ChooseMcvDeployLocation(");
			Assert.That(choose, Does.Contain("var (expandCenter, attraction, checkspot) = GetExpansionCenter(mcv, mobile, allowfallback);"));
			Assert.That(choose, Does.Not.Contain("siteProviders"));
			Assert.That(Regex.IsMatch(choose, @"if \(plan\.Kind == BotMcvPlanKind\.FieldSite\)\s*\{\s*expandCenter = plan\.Cell;\s*attraction = Math\.Max\(attraction, 1\);\s*\}"), Is.True);
		}

		[Test]
		public void TheLegacyBookkeepingAfterTheSearchIsUntouched()
		{
			// FindGoodDeploySpot / FindBadDeploySpot and the (bc, expandCenter, checkspot, attraction) tail, as at the pin.
			var choose = Block(Source(ManagerSource), "(CPos? DeployLoc, CPos? ResourceLoc, CPos? CheckLoc, int Attraction) ChooseMcvDeployLocation(");
			Assert.That(Regex.IsMatch(choose, @"if \(bc\.HasValue && attraction > 0\)\s*FindGoodDeploySpot\(\);\s*else\s*FindBadDeploySpot\(bc\.HasValue \? null : checkspot\);"), Is.True);
			Assert.That(choose, Does.Contain("if (mcvExpansionMode == BotMcvExpansionMode.CheckResource && expandCenter.HasValue && bc.HasValue)"));
			Assert.That(choose, Does.Contain("return (bc, expandCenter, checkspot, attraction);"));
			Assert.That(choose, Does.Contain("return (bc, null, checkspot, attraction);"));
		}

		[Test]
		public void AllowFallbackIsOnlyTouchedAfterTheLegacySearchSoDeferredAndNoLegalSiteLeaveItAlone()
		{
			var source = Source(ManagerSource);
			Assert.That(Regex.Matches(source, @"(?<!bool )allowfallback = true;").Count, Is.EqualTo(1));

			var deploy = Block(source, "void DeployMcv(IBot bot, Actor mcv, bool move)");
			var guard = Block(deploy, "if (!effects.RunsLegacyPath)");
			Assert.That(IndexIn(deploy, "if (!effects.RunsLegacyPath)"), Is.LessThan(IndexIn(deploy, "allowfallback = true;")));
			Assert.That(IndexIn(deploy, "ChooseMcvDeployLocation(mcv, actorInfo"), Is.LessThan(IndexIn(deploy, "allowfallback = true;")));
			foreach (var forbidden in new[] { "allowfallback", "activeMCVs", "RequestLocation", "QueueOrder", "FindBadDeploySpot", "FindGoodDeploySpot", "issuedPlans", "notifyPositionsUpdated" })
				Assert.That(guard, Does.Not.Contain(forbidden), $"the Deferred/NoLegalSite branch of DeployMcv must not touch {forbidden}");

			Assert.That(guard, Does.Contain("return;"));
		}

		[Test]
		public void AYardWithNoOpinionIsTodayAndADeferredYardAnswersFalseBeforeAnySearchRecordOrOrder()
		{
			var source = Source(ManagerSource);
			var yard = Block(source, "bool TryQueueConyardRelocation(IBot bot, Actor conyard, bool fallback)");

			var guard = Block(yard, "if (!yardEffects.RunsLegacyPath)");
			Assert.That(IndexIn(yard, "if (!yardEffects.RunsLegacyPath)"), Is.LessThan(IndexIn(yard, "ChooseMcvDeployLocation(conyard")));
			Assert.That(guard, Does.Contain("return false;"));
			foreach (var forbidden in new[] { "activeMCVs", "conyardRelocationTimeouts", "RequestLocation", "QueueOrder", "FindBadDeploySpot", "FindGoodDeploySpot", "issuedPlans" })
				Assert.That(guard, Does.Not.Contain(forbidden), $"the Deferred/NoLegalSite branch of the yard path must not touch {forbidden}");

			// The caller's own bookkeeping after the search is today's: two FindBadDeploySpot calls, the activeMCVs entry, the timeout entry,
			// the request and the Move; a yard records no plan and gets no receipt.
			Assert.That(Regex.Matches(yard, @"FindBadDeploySpot\(checkLocation\);").Count, Is.EqualTo(2));
			Assert.That(yard, Does.Contain("activeMCVs[conyard] = checkLocation;"));
			Assert.That(yard, Does.Contain("conyardRelocationTimeouts[conyard] = Info.ConyardRelocationTimeout;"));
			Assert.That(yard, Does.Contain("srp.RequestLocation(resourceLocation.Value, deployLocation.Value, conyard);"));
			Assert.That(yard, Does.Contain("bot.QueueOrder(new Order(\"Move\", conyard, Target.FromCell(world, deployLocation.Value), false));"));
			Assert.That(yard, Does.Not.Contain("issuedPlans"));
			Assert.That(yard, Does.Not.Contain("SendReceipt("));
		}

		[Test]
		public void TheYardCallersKeepTheirOwnFalseHandling()
		{
			// UnDeployConyard ignores the result (the next MoveConyardTick interval retries); RelocateRequiredConyard counts a false as
			// an attempt and gives up after MaximumConyardRelocationAttempts. A Deferred yard therefore never stalls the module.
			var source = Source(ManagerSource);
			var undeploy = Block(source, "void UnDeployConyard(IBot bot)");
			Assert.That(Regex.IsMatch(undeploy, @"if \(movableMCV != null\)\s*TryQueueConyardRelocation\(bot, movableMCV, allowfallback\);"), Is.True);

			var required = Block(source, "void RelocateRequiredConyard(IBot bot)");
			Assert.That(required, Does.Contain("else if (++exactConyardRelocationAttempts >= Info.MaximumConyardRelocationAttempts)"));
			Assert.That(required, Does.Contain("exactConyardRelocationInterval = 100;"));
		}

		[Test]
		public void TheScanFilterThatOnlyAsksIdleMcvsIsPinned()
		{
			// A plan is only ever asked of an MCV of the bot that waits for orders, so a non-queued order issued for one cannot cancel a trip.
			var source = Source(ManagerSource);
			var scan = Block(source, "void DeployMcvs(IBot bot, bool chooseLocation)");
			Assert.That(scan, Does.Contain("a.Owner == player && WaitsForOrders(a.CurrentActivity) && Info.McvTypes.Contains(a.Info.Name)"));
			Assert.That(Regex.Matches(source, @"DeployMcv\(bot, ").Count, Is.EqualTo(2));
			Assert.That(scan, Does.Contain("DeployMcv(bot, mcv, chooseLocation);"));
		}

		[Test]
		public void TheEmergencyDeployAndTheInPlaceDeployNeverAskAProvider()
		{
			var source = Source(ManagerSource);
			var respond = Block(source, "void IBotRespondToAttack.RespondToAttack(IBot bot, Actor self, AttackInfo e)");
			Assert.That(respond, Does.Contain("DeployMcv(bot, self, false);"));
			Assert.That(respond, Does.Not.Contain("AskSiteProviders"));
			Assert.That(respond, Does.Not.Contain("issuedPlans"));

			var deploy = Block(source, "void DeployMcv(IBot bot, Actor mcv, bool move)");
			var inPlace = Regex.Match(deploy, @"\belse\s*\{(?<body>[^{}]*)\}");
			Assert.That(inPlace.Success, Is.True);
			Assert.That(inPlace.Groups["body"].Value, Does.Not.Contain("AskSiteProviders"));
			Assert.That(inPlace.Groups["body"].Value, Does.Not.Contain("CloseOpenPlan"));
		}

		[Test]
		public void AnOpenPlanIsClosedBeforeTheProviderIsAskedAgainAndRecordedOnlyWithItsOrder()
		{
			var deploy = Block(Source(ManagerSource), "void DeployMcv(IBot bot, Actor mcv, bool move)");
			Assert.That(IndexIn(deploy, "CloseOpenPlan(mcv, BotMcvPlanOutcome.Abandoned);"), Is.LessThan(IndexIn(deploy, "AskSiteProviders(mcv, out var provider)")));

			// A plan is recorded, and Ordered sent, only after the Move was queued and only when the router says so.
			var recorded = Block(deploy, "if (effects.RecordsPlan)");
			Assert.That(IndexIn(deploy, "bot.QueueOrder(new Order(\"Move\", mcv"), Is.LessThan(IndexIn(deploy, "if (effects.RecordsPlan)")));
			Assert.That(recorded, Does.Contain("issuedPlans[mcv] = (provider, plan);"));
			Assert.That(recorded, Does.Contain("BotMcvPlanOutcome.Ordered"));

			// M2-d: the only other record is DeployHere's, made the same way after its own Move (McvPlanViaTest pins its order).
			var source = Source(ManagerSource);
			Assert.That(Regex.Matches(source, @"issuedPlans\[mcv\] = ").Count, Is.EqualTo(2));
			var deployAtCell = Block(source, "bool QueueDeployAtCell(");
			Assert.That(Block(deployAtCell, "if (effects.RecordsPlan)"), Does.Contain("issuedPlans[mcv] = (provider, plan);"));
		}

		[Test]
		public void TheSettlementPassRunsFirstInCleanActiveMcvsAndTheExistingCleanupIsUnchanged()
		{
			var clean = Block(Source(ManagerSource), "void CleanActiveMcvs()");
			Assert.That(Regex.IsMatch(clean, @"^\{\s*SettleIssuedPlans\(\);\s*foreach \(var amcv in activeMCVs\.Keys\.ToList\(\)\)"), Is.True);
			Assert.That(clean, Does.Contain("if (!amcv.IsDead && amcv.IsInWorld)"));
			Assert.That(clean, Does.Contain("if (replacement != null && !replacement.IsDead && replacement.IsInWorld && Info.McvTypes.Contains(replacement.Info.Name))"));
			Assert.That(clean, Does.Contain("activeMCVs[replacement] = destination;"));
		}

		[Test]
		public void TheDeadAlliedRefineryFlagIsGoneAndTheOwnRefineryPenaltyIsTheFullOne()
		{
			// S18-R4: the refinery list is filtered to the bot's own refineries, so the old "is not mine" flag was always false and its
			// half-penalty branch never ran. The cleanup keeps the penalty exactly as it was for every refinery that survives the filter.
			var source = Source(ManagerSource);
			var expansion = Block(source, "GetExpansionCenter(Actor mcv, Mobile mobile, bool allowfallback)");
			Assert.That(Regex.IsMatch(expansion, @"var cr_refinarylocs = world\.ActorsHavingTrait<Refinery>\(\)\s*\.Where\(a => a\.Owner == player && .*\)\s*\.Select\(a => a\.Location\)\s*\.ToArray\(\);"), Is.True);
			Assert.That(Regex.IsMatch(expansion, @"foreach \(var location in cr_refinarylocs\)\s*\{[^{}]*attraction -= indiceSideLengthSquare << 1;[^{}]*\}"), Is.True);
			Assert.That(Regex.IsMatch(expansion, @"in cr_refinarylocs[^}]*isAlly"), Is.False);

			// The conyard list keeps its real ally flag: allied yards are in that list.
			Assert.That(expansion, Does.Contain("foreach (var (location, isAlly) in cr_conyardlocs)"));
		}

		[Test]
		public void TheSettlementPassFeedsTheRouterTheRealFactsAndReportsEachOutcomeOnce()
		{
			var settle = Block(Source(ManagerSource), "void SettleIssuedPlans()");
			Assert.That(settle, Does.Contain("if (issuedPlans.Count == 0)"));
			Assert.That(settle, Does.Contain("mcv.IsDead,"));
			Assert.That(settle, Does.Contain("mcv.IsInWorld,"));
			Assert.That(settle, Does.Contain("mcv.Owner == player,"));
			Assert.That(settle, Does.Contain("replacementAlive && Info.McvTypes.Contains(replacement.Info.Name)"));
			Assert.That(IndexIn(settle, "issuedPlans.Remove(mcv);"), Is.LessThan(IndexIn(settle, "SendReceipt(")));
			Assert.That(settle, Does.Contain("BotMcvPlanOutcome.Deployed"));
			Assert.That(settle, Does.Contain("BotMcvPlanOutcome.Lost"));
		}
	}
}
