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

using System.Collections.Immutable;
using NUnit.Framework;
using OpenRA.Mods.Common.Traits;

namespace OpenRA.Test
{
	[TestFixture]
	public sealed class McvRecoveryPlanTest
	{
		[Test]
		public void OrdinaryFieldSiteMustOptIntoNoCellReceipt()
		{
			var centre = new CPos(12, 4);
			var via = ImmutableArray.Create(new CPos(8, 3));
			var ordinary = BotMcvPlan.FieldSite(centre, via, 17);
			var marked = BotMcvPlan.FieldSiteWithRejection(centre, via, 17);

			Assert.That(ordinary.ReportNoDeployCell, Is.False);
			Assert.That(marked.ReportNoDeployCell, Is.True);
			Assert.That(marked.Kind, Is.EqualTo(ordinary.Kind));
			Assert.That(marked.Cell, Is.EqualTo(ordinary.Cell));
			Assert.That(marked.Token, Is.EqualTo(ordinary.Token));
			Assert.That(marked.Via, Is.EqualTo(ordinary.Via));
			Assert.That(marked.RecoveryFieldCentre, Is.Null);
			Assert.That((int)BotMcvPlanRejection.NoDeployCell, Is.EqualTo((int)BotMcvPlanRejection.Unsupported + 1));
		}

		[Test]
		public void RecoveryKeepsFieldCentreSeparateFromExactOrderCell()
		{
			var cell = new CPos(10, 4);
			var centre = new CPos(12, 4);
			var via = ImmutableArray.Create(new CPos(8, 3), new CPos(9, 4));
			var recovery = BotMcvPlan.RecoverAtField(cell, centre, via, 21);

			Assert.That(recovery.Kind, Is.EqualTo(BotMcvPlanKind.DeployHere));
			Assert.That(McvPlanRouter.Route(recovery.Kind, false).Action, Is.EqualTo(McvPlanAction.DeployAtCell));
			Assert.That(recovery.Cell, Is.EqualTo(cell));
			Assert.That(recovery.RecoveryFieldCentre, Is.EqualTo(centre));
			Assert.That(recovery.Token, Is.EqualTo(21));
			Assert.That(recovery.Via, Is.EqualTo(via));
			Assert.That(recovery.ReportNoDeployCell, Is.False);
			Assert.That(BotMcvPlan.DeployHere(cell, via, 21).RecoveryFieldCentre, Is.Null);
			Assert.That(default(BotMcvPlan).RecoveryFieldCentre, Is.Null);
		}
	}
}
