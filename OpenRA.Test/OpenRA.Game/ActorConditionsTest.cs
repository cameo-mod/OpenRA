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
using OpenRA.Primitives;
using OpenRA.Traits;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class ActorConditionsTest
	{
		sealed class Observers(params VariableObserver[] observers) : IObservesVariables
		{
			public IEnumerable<VariableObserver> GetVariableObservers() => observers;
		}

		sealed class OnCreated : INotifyCreated
		{
			public int Token { get; private set; }

			void INotifyCreated.Created(Actor self)
			{
				Token = self.GrantCondition("ready");
			}
		}

		static Actor CreateActor()
		{
			var world = (World)RuntimeHelpers.GetUninitializedObject(typeof(World));
			typeof(World).GetField("TraitDict", BindingFlags.NonPublic | BindingFlags.Instance).SetValue(world, new TraitDictionary());
			return new Actor(world, null, new TypeDictionary());
		}

		[Test]
		public void InitialObserversSeeEarlierGrantsAndZeros()
		{
			var actor = CreateActor();
			var first = actor.GrantCondition("ready");
			actor.RevokeCondition(actor.GrantCondition("removed"));
			var onCreated = new OnCreated();
			actor.AddTrait(onCreated);

			var events = new List<(int Ready, int Removed, int Absent)>();
			actor.AddTrait(new Observers(new VariableObserver(
				(_, values) => events.Add((values["ready"], values["removed"], values["absent"])),
				["ready", "removed", "absent"])));
			actor.Initialize(false);
			actor.RevokeCondition(first);
			actor.RevokeCondition(onCreated.Token);
			actor.RevokeCondition(first);

			Assert.That(events, Is.EqualTo(new[] { (2, 0, 0), (1, 0, 0), (0, 0, 0) }));
			Assert.That(actor.TokenValid(first), Is.False);
			Assert.That(actor.TokenValid(onCreated.Token), Is.False);
		}

		[Test]
		public void StackedTokensChangeOnlyTheirOwnCondition()
		{
			var actor = CreateActor();
			IReadOnlyDictionary<string, int> latest = null;
			var count = 0;
			actor.AddTrait(new Observers(new VariableObserver((_, values) =>
			{
				latest = values;
				count++;
			}, ["a", "b"])));
			actor.Initialize(false);
			Assert.That(actor.GrantCondition(null), Is.EqualTo(Actor.InvalidConditionToken));
			Assert.That(actor.GrantCondition(""), Is.EqualTo(Actor.InvalidConditionToken));
			var a = actor.GrantCondition("a");
			var b = actor.GrantCondition("b");
			var other = actor.GrantCondition("unobserved");
			var second = actor.GrantCondition("a");
			Assert.That(latest["a"], Is.EqualTo(2));
			Assert.That(latest["unobserved"], Is.EqualTo(1));
			Assert.That(actor.RevokeCondition(second), Is.EqualTo(Actor.InvalidConditionToken));
			actor.RevokeCondition(second);
			actor.RevokeCondition(Actor.InvalidConditionToken);
			actor.RevokeCondition(other);
			Assert.That(actor.TokenValid(a), Is.True);
			Assert.That(actor.TokenValid(b), Is.True);
			Assert.That(latest["a"], Is.EqualTo(1));
			Assert.That(latest["b"], Is.EqualTo(1));
			Assert.That(latest["unobserved"], Is.Zero);
			Assert.That(count, Is.EqualTo(5));
		}

		[Test]
		public void ReentrantNotificationsObserveUpdatedCountsAndRegistrationOrder()
		{
			var actor = CreateActor();
			var events = new List<string>();
			var nested = Actor.InvalidConditionToken;
			void First(Actor self, IReadOnlyDictionary<string, int> values)
			{
				events.Add($"first {values["a"]} {values["b"]}");
				if (values["a"] == 1)
					nested = self.GrantCondition("b");
				else if (self.TokenValid(nested))
					nested = self.RevokeCondition(nested);
			}

			void Second(Actor self, IReadOnlyDictionary<string, int> values)
			{
				events.Add($"second {values["a"]} {values["b"]}");
			}

			actor.AddTrait(new Observers(
				new VariableObserver(First, ["a"]),
				new VariableObserver(Second, ["a", "b"]),
				new VariableObserver(Second, ["a"])));
			actor.Initialize(false);
			Assert.That(events, Is.EqualTo(["first 0 0", "second 0 0"]));
			events.Clear();
			actor.RevokeCondition(actor.GrantCondition("a"));
			Assert.That(events, Is.EqualTo(new[]
			{
				"first 1 0", "second 1 1", "second 1 1", "second 1 1",
				"first 0 1", "second 0 0", "second 0 0", "second 0 0"
			}));
			Assert.That(actor.TokenValid(nested), Is.False);
		}

		sealed class VariableSource(Func<IEnumerable<VariableObserver>> factory) : IObservesVariables
		{
			public IEnumerable<VariableObserver> GetVariableObservers() => factory();
		}

		[Test]
		public void GrantDuringRegistrationUsesOnlyEarlierObservers()
		{
			var actor = CreateActor();
			var events = new List<string>();
			IEnumerable<VariableObserver> Register()
			{
				yield return new VariableObserver((_, v) => events.Add($"first {v["ready"]}"), new HashSet<string> { "ready" });
				actor.GrantCondition("ready");
				yield return new VariableObserver((_, v) => events.Add($"second {v["ready"]}"), ["ready"]);
			}

			actor.AddTrait(new VariableSource(Register));
			actor.Initialize(false);
			actor.GrantCondition("ready");
			Assert.That(events, Is.EqualTo(new[]
			{
				"first 1", "first 1", "second 1", "first 2", "second 2"
			}));
		}

		[Test]
		public void NestedActorCreationKeepsSubscriptionsSeparate()
		{
			var parent = CreateActor();
			var child = new Actor(parent.World, null, new TypeDictionary());
			var events = new List<string>();
			child.AddTrait(new Observers(new VariableObserver((_, v) => events.Add($"child {v["active"]}"), ["active"])));

			void StartChild(Actor self, IReadOnlyDictionary<string, int> variables)
			{
				events.Add($"parent {variables["active"]}");
				if (variables["active"] == 0)
					child.Initialize(false);
			}

			parent.AddTrait(new Observers(
				new VariableObserver(StartChild, ["active"]),
				new VariableObserver((_, v) => events.Add($"next {v["active"]}"), ["active"])));
			parent.Initialize(false);
			parent.GrantCondition("active");
			child.GrantCondition("active");
			Assert.That(events, Is.EqualTo(new[]
			{
				"parent 0", "child 0", "next 0", "parent 1", "next 1", "child 1"
			}));
		}

		[Test]
		public void FailedRegistrationDoesNotContaminateTheNextActor()
		{
			var first = CreateActor();
			var second = new Actor(first.World, null, new TypeDictionary());
			var calls = 0;
			IEnumerable<VariableObserver> Fail()
			{
				yield return new VariableObserver((_, _) => calls++, ["ready"]);
				throw new InvalidOperationException();
			}

			first.AddTrait(new VariableSource(Fail));
			Assert.Throws<InvalidOperationException>(() => first.Initialize(false));

			second.AddTrait(new Observers(new VariableObserver((_, _) => calls += 10, ["ready"])));
			second.Initialize(false);
			second.GrantCondition("ready");
			Assert.That(calls, Is.EqualTo(20));
		}
	}
}
