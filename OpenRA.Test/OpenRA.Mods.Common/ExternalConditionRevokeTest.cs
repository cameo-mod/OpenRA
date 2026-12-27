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
using OpenRA.Primitives;
using OpenRA.Traits;

namespace OpenRA.Test
{
	[TestFixture]
	public sealed class ExternalConditionRevokeTest
	{
		const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

		sealed class Watcher(string condition, int id, List<(int, int, int)> events) : IConditionTimerWatcher
		{
			string IConditionTimerWatcher.Condition => condition;
			void IConditionTimerWatcher.Update(int duration, int remaining) => events.Add((id, duration, remaining));
		}

		static (Actor Actor, ExternalCondition Condition) Fixture(int sourceCap = 0, int totalCap = 0, params IConditionTimerWatcher[] watchers)
		{
			var world = (World)RuntimeHelpers.GetUninitializedObject(typeof(World));
			typeof(World).GetField("TraitDict", Fields).SetValue(world, new TraitDictionary());
			typeof(World).GetField("frameEndActions", Fields).SetValue(world, new Queue<Action<World>>());
			var actor = new Actor(world, null, new TypeDictionary());
			foreach (var watcher in watchers)
				actor.AddTrait(watcher);

			var info = new ExternalConditionInfo();
			typeof(ExternalConditionInfo).GetField(nameof(info.Condition), Fields).SetValue(info, "test-condition");
			typeof(ExternalConditionInfo).GetField(nameof(info.SourceCap), Fields).SetValue(info, sourceCap);
			typeof(ExternalConditionInfo).GetField(nameof(info.TotalCap), Fields).SetValue(info, totalCap);
			var condition = new ExternalCondition(info);
			actor.AddTrait(condition);
			actor.Initialize(false);
			return (actor, condition);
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

		[Test]
		public void IdleChecksAndReentryDoNotRequireAnyGrant()
		{
			var (actor, condition) = Fixture(1, 1);
			Assert.That(condition.CanGrantCondition(null), Is.False);
			Assert.That(condition.GrantCondition(actor, null), Is.EqualTo(Actor.InvalidConditionToken));
			Assert.That(condition.TryRevokeCondition(actor, new object(), 1), Is.False);
			((INotifyRemovedFromWorld)condition).RemovedFromWorld(actor);
			((INotifyAddedToWorld)condition).AddedToWorld(actor);
			Assert.That(condition.TickTimed(), Is.False);

			var source = new object();
			var permanent = condition.GrantCondition(actor, source);
			Assert.That(condition.CanGrantCondition(source), Is.False);
			Assert.That(condition.CanGrantCondition(new object()), Is.False);
			Assert.That(condition.TryRevokeCondition(actor, source, permanent), Is.True);
			Assert.That(condition.CanGrantCondition(source), Is.True);
		}

		[Test]
		public void SourceCapReplacesItsOwnTimerBeforeCheckingTheTotalCap()
		{
			var (actor, condition) = Fixture(2, 3);
			var a = new object();
			var b = new object();
			var permanent = condition.GrantCondition(actor, a);
			var first = condition.GrantCondition(actor, a, 20);
			var earliest = condition.GrantCondition(actor, b, 2);
			var replacement = condition.GrantCondition(actor, a, 10);
			Assert.That(actor.TokenValid(first), Is.False);
			Assert.That(actor.TokenValid(earliest), Is.True);

			var third = condition.GrantCondition(actor, new object(), 7);
			Assert.That(actor.TokenValid(earliest), Is.False);
			Assert.That(actor.TokenValid(permanent), Is.True);
			Assert.That(actor.TokenValid(replacement), Is.True);
			Assert.That(actor.TokenValid(third), Is.True);
		}

		[Test]
		public void TotalCapEvictsTheNewestOfTwoEqualExpirations()
		{
			var (actor, condition) = Fixture(0, 2);
			var source = new object();
			var first = condition.GrantCondition(actor, source, 10, 4);
			var second = condition.GrantCondition(actor, source, 4);
			var third = condition.GrantCondition(actor, source, 8);
			Assert.That(actor.TokenValid(first), Is.True);
			Assert.That(actor.TokenValid(second), Is.False);
			Assert.That(actor.TokenValid(third), Is.True);
		}

		[Test]
		public void MatchingWatchersSeeTheLastTickAndExpiryAfterReentry()
		{
			var events = new List<(int, int, int)>();
			var (actor, condition) = Fixture(0, 0,
				new Watcher("test-condition", 1, events),
				new Watcher("other", 2, events),
				new Watcher("test-condition", 3, events));

			var token = condition.GrantCondition(actor, new object(), 15, 5);
			((INotifyRemovedFromWorld)condition).RemovedFromWorld(actor);
			Assert.That(condition.TickTimed(), Is.False);
			((INotifyAddedToWorld)condition).AddedToWorld(actor);
			var tick = typeof(World).GetProperty(nameof(World.WorldTick), Fields);
			tick.SetValue(actor.World, 5);
			Assert.That(condition.TickTimed(), Is.True);
			Assert.That(actor.TokenValid(token), Is.True);
			tick.SetValue(actor.World, 6);
			Assert.That(condition.TickTimed(), Is.False);
			Assert.That(actor.TokenValid(token), Is.False);
			Assert.That(events, Is.EqualTo(new[] { (1, 15, 0), (3, 15, 0), (1, 0, 0), (3, 0, 0) }));
		}

		[Test]
		public void EqualSourcesSharePermanentTokensButHaveSeparateTimers()
		{
			var (actor, condition) = Fixture(1);
			var source = new string('a', 2);
			var equalSource = new string('a', 2);
			var permanent = condition.GrantCondition(actor, source);
			Assert.That(condition.CanGrantCondition(equalSource), Is.False);
			Assert.That(condition.TryRevokeCondition(actor, equalSource, permanent), Is.True);

			var first = condition.GrantCondition(actor, source, 10);
			var second = condition.GrantCondition(actor, equalSource, 10);
			Assert.That(actor.TokenValid(first), Is.True);
			Assert.That(actor.TokenValid(second), Is.True);
			Assert.That(condition.TryRevokeCondition(actor, equalSource, first), Is.False);
			Assert.That(condition.TryRevokeCondition(actor, source, first), Is.True);
			Assert.That(actor.TokenValid(second), Is.True);
		}
	}
}
