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

using System.Reflection;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using OpenRA.Mods.Common.Activities;
using OpenRA.Mods.Common.Traits;

namespace OpenRA.Test
{
	[TestFixture]
	public sealed class ResourceClaimLayerTest
	{
		const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
		static readonly CPos Cell = new(3, 4);
		static readonly CPos Other = new(7, 8);

		static Player NewPlayer() => (Player)RuntimeHelpers.GetUninitializedObject(typeof(Player));

		// The claim layer reads the ID (equality), the owner and the dead state only.
		static Actor NewActor(uint id, Player owner)
		{
			var actor = (Actor)RuntimeHelpers.GetUninitializedObject(typeof(Actor));
			typeof(Actor).GetField("ActorID", Members).SetValue(actor, id);
			SetOwner(actor, owner);
			return actor;
		}

		static void SetOwner(Actor actor, Player owner) => typeof(Actor).GetProperty("Owner", Members).SetValue(actor, owner);

		static void Kill(Actor actor) => typeof(Actor).GetProperty("Disposed", Members).SetValue(actor, true);

		static HarvestResource NewHarvest(ResourceClaimLayer layer, CPos cell)
		{
			var harvest = (HarvestResource)RuntimeHelpers.GetUninitializedObject(typeof(HarvestResource));
			typeof(HarvestResource).GetField("claimLayer", Members).SetValue(harvest, layer);
			typeof(HarvestResource).GetField("targetCell", Members).SetValue(harvest, cell);
			return harvest;
		}

		static void Run(HarvestResource harvest, string method, Actor self) =>
			typeof(HarvestResource).GetMethod(method, Members).Invoke(harvest, [self]);

		[Test]
		public void AClaimedCellIsRefusedToAlliesOnly()
		{
			var layer = new ResourceClaimLayer();
			var owner = NewPlayer();
			var first = NewActor(1, owner);
			var ally = NewActor(2, owner);
			var stranger = NewActor(3, NewPlayer());

			Assert.That(layer.TryClaimCell(first, Cell), Is.True);
			Assert.That(layer.CanClaimCell(first, Cell), Is.True, "the holder may keep its own cell");
			Assert.That(layer.CanClaimCell(ally, Cell), Is.False);
			Assert.That(layer.TryClaimCell(ally, Cell), Is.False);
			Assert.That(layer.CanClaimCell(ally, Other), Is.True);
			Assert.That(layer.TryClaimCell(stranger, Cell), Is.True, "players that are not allied may fight over a cell");
		}

		[Test]
		public void ANewClaimReplacesTheOldOneAndARefusalKeepsIt()
		{
			var layer = new ResourceClaimLayer();
			var owner = NewPlayer();
			var first = NewActor(1, owner);
			var ally = NewActor(2, owner);

			layer.TryClaimCell(first, Cell);
			layer.TryClaimCell(ally, Other);
			Assert.That(layer.TryClaimCell(first, Other), Is.False);
			Assert.That(layer.CanClaimCell(ally, Cell), Is.False, "a refused harvester keeps the claim it has");

			layer.RemoveClaim(ally);
			Assert.That(layer.TryClaimCell(first, Other), Is.True);
			Assert.That(layer.CanClaimCell(ally, Cell), Is.True, "the old cell is free again");
			Assert.That(layer.CanClaimCell(ally, Other), Is.False);
		}

		[Test]
		public void ReleasedDeadAndCapturedHoldersDoNotBlock()
		{
			var layer = new ResourceClaimLayer();
			var owner = NewPlayer();
			var first = NewActor(1, owner);
			var ally = NewActor(2, owner);

			layer.TryClaimCell(first, Cell);
			layer.TryClaimCell(first, Cell);
			layer.RemoveClaim(first);
			Assert.That(layer.CanClaimCell(ally, Cell), Is.True, "claiming the same cell twice leaves one claim");

			layer.TryClaimCell(first, Cell);
			SetOwner(first, NewPlayer());
			Assert.That(layer.CanClaimCell(ally, Cell), Is.True, "a captured harvester claims for its new owner");

			SetOwner(first, owner);
			Kill(first);
			Assert.That(layer.CanClaimCell(ally, Cell), Is.True);
			Assert.That(layer.TryClaimCell(ally, Cell), Is.True);
		}

		[Test]
		public void ARefusedHarvestEndsAtOnceAndLeavesTheOtherClaim()
		{
			var layer = new ResourceClaimLayer();
			var owner = NewPlayer();
			var holder = NewActor(1, owner);
			var late = NewActor(2, owner);
			layer.TryClaimCell(holder, Cell);

			// No other member is set: anything after the refusal would throw.
			var harvest = NewHarvest(layer, Cell);
			Assert.That(harvest.TickOuter(late), Is.Null);
			Assert.That(layer.CanClaimCell(late, Cell), Is.False);
		}

		[TestCase("OnLastRun")]
		[TestCase("OnActorDispose")]
		public void AHarvestReleasesItsClaimOnce(string end)
		{
			var layer = new ResourceClaimLayer();
			var owner = NewPlayer();
			var self = NewActor(1, owner);
			var ally = NewActor(2, owner);

			var harvest = NewHarvest(layer, Cell);
			Run(harvest, "OnFirstRun", self);
			Assert.That(layer.CanClaimCell(ally, Cell), Is.False);

			Run(harvest, end, self);
			Assert.That(layer.CanClaimCell(ally, Cell), Is.True);

			// A newer claim of the same harvester is never cleared by the old activity.
			layer.TryClaimCell(self, Other);
			Run(harvest, end, self);
			Assert.That(layer.CanClaimCell(ally, Other), Is.False);
		}
	}
}
