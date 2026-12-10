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
using System.Reflection;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using OpenRA.Mods.Common.Traits;

namespace OpenRA.Test
{
	[TestFixture]
	public sealed class ExternalConditionRevokeTest
	{
		const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

		static (Actor Actor, ExternalCondition Condition) Fixture()
		{
			var actor = (Actor)RuntimeHelpers.GetUninitializedObject(typeof(Actor));
			foreach (var name in new[] { "conditionStates", "conditionTokens", "conditionCache" })
			{
				var field = typeof(Actor).GetField(name, Fields);
				field.SetValue(actor, Activator.CreateInstance(field.FieldType));
			}

			typeof(Actor).GetField("nextConditionToken", Fields).SetValue(actor, 1);
			var world = (World)RuntimeHelpers.GetUninitializedObject(typeof(World));
			typeof(World).GetField("frameEndActions", Fields).SetValue(world, new Queue<Action<World>>());
			typeof(Actor).GetField("World", Fields).SetValue(actor, world);

			var info = new ExternalConditionInfo();
			typeof(ExternalConditionInfo).GetField(nameof(info.Condition), Fields).SetValue(info, "test-condition");
			return (actor, new ExternalCondition(info));
		}

		static Dictionary<object, HashSet<int>> PermanentSources(ExternalCondition condition) =>
			(Dictionary<object, HashSet<int>>)typeof(ExternalCondition).GetField("permanentTokens", Fields).GetValue(condition);

		[Test]
		public void TenThousandRevokedGrantsRetainNoSources()
		{
			var (actor, condition) = Fixture();
			for (var i = 0; i < 10_000; i++)
			{
				var source = new object();
				var token = condition.GrantCondition(actor, source);
				Assert.That(condition.TryRevokeCondition(actor, source, token), Is.True);
			}

			Assert.That(PermanentSources(condition), Is.Empty);
		}

		[Test]
		public void PermanentSourceRemainsUntilItsLastTokenIsRevoked()
		{
			var (actor, condition) = Fixture();
			var source = new object();
			var first = condition.GrantCondition(actor, source);
			var second = condition.GrantCondition(actor, source);

			Assert.That(condition.TryRevokeCondition(actor, source, first), Is.True);
			Assert.That(PermanentSources(condition)[source], Is.EquivalentTo(new[] { second }));
			Assert.That(condition.TryRevokeCondition(actor, source, first), Is.False);
			Assert.That(actor.TokenValid(second), Is.True);
			Assert.That(condition.TryRevokeCondition(actor, source, second), Is.True);
			Assert.That(PermanentSources(condition), Is.Empty);
		}

		[Test]
		public void TimedRevokeMatchesTheExactSourceEvenWithPermanentTokens()
		{
			var (actor, condition) = Fixture();
			var source = new object();
			var wrongSource = new object();
			var permanent = condition.GrantCondition(actor, source);
			var timed = condition.GrantCondition(actor, source, 10);
			var unrelatedPermanent = condition.GrantCondition(actor, wrongSource);

			Assert.That(condition.TryRevokeCondition(actor, wrongSource, timed), Is.False);
			Assert.That(actor.TokenValid(timed), Is.True);
			Assert.That(condition.TryRevokeCondition(actor, source, timed), Is.True);
			Assert.That(condition.TryRevokeCondition(actor, source, timed), Is.False);
			Assert.That(actor.TokenValid(timed), Is.False);
			Assert.That(actor.TokenValid(permanent), Is.True);
			Assert.That(actor.TokenValid(unrelatedPermanent), Is.True);
		}
	}
}
