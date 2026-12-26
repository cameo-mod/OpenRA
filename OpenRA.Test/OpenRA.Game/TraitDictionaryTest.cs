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
using System.Runtime.CompilerServices;
using NUnit.Framework;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class TraitDictionaryTest
	{
		interface IMarker { }
		interface ILeft : IMarker { }
		interface IRight : IMarker { }
		abstract class Base : ILeft { }
		sealed class Item : Base, IRight { }
		sealed class Other : IMarker { }

		static Actor CreateActor(uint id)
		{
			var actor = (Actor)RuntimeHelpers.GetUninitializedObject(typeof(Actor));
			typeof(Actor).GetField(nameof(Actor.ActorID)).SetValue(actor, id);
			typeof(Actor).GetField(nameof(Actor.Info)).SetValue(actor, new ActorInfo("unit"));
			return actor;
		}

		[Test]
		public void AppendsMaintainActorAndRegistrationOrderAcrossAllKeys()
		{
			var dict = new TraitDictionary();
			var first = CreateActor(1);
			var second = CreateActor(7);
			var third = CreateActor(10);
			var a = new Item();
			var b = new Item();
			var c = new Item();
			var d = new Other();
			var e = new Item();
			dict.AddTrait(first, a);
			dict.AddTrait(third, b);
			dict.AddTrait(third, c);
			dict.AddTrait(second, d);
			dict.AddTrait(first, e);

			Assert.That(dict.WithInterface<IMarker>(first), Is.EqualTo(new[] { a, e }));
			Assert.That(dict.WithInterface<Base>(third), Is.EqualTo(new[] { b, c }));
			Assert.That(dict.Get<Other>(second), Is.SameAs(d));
			Assert.That(dict.GetOrDefault<IRight>(second), Is.Null);
			Assert.Throws<InvalidOperationException>(() => dict.GetOrDefault<ILeft>(third));
			Assert.That(dict.ActorsWithTrait<IMarker>().Select(p => p.Trait), Is.EqualTo(new IMarker[] { a, e, d, b, c }));
			Assert.That(dict.ActorsHavingTrait<IRight>(), Is.EqualTo(new[] { first, third }));

			var result = new List<object>();
			dict.ApplyToActorsWithTrait<object>((_, trait) => result.Add(trait));
			Assert.That(result, Is.EqualTo(new object[] { a, e, d, b, c }));
		}

		[Test]
		public void RemovalAndClearDoNotShareContainerStateBetweenWorlds()
		{
			var left = new TraitDictionary();
			var right = new TraitDictionary();
			var a = CreateActor(1);
			var b = CreateActor(2);
			var other = CreateActor(1);
			var foreign = new Item();
			var retained = new Item();
			left.AddTrait(a, new Item());
			left.AddTrait(a, new Other());
			left.AddTrait(b, retained);
			right.AddTrait(other, foreign);

			left.RemoveActor(a);
			Assert.That(left.WithInterface<IMarker>(a), Is.Empty);
			Assert.That(left.Get<IMarker>(b), Is.SameAs(retained));
			left.Clear();
			Assert.That(left.ActorsWithTrait<object>(), Is.Empty);
			var added = new Item();
			left.AddTrait(a, added);
			Assert.That(left.Get<Base>(a), Is.SameAs(added));
			Assert.That(right.Get<IRight>(other), Is.SameAs(foreign));
		}

		[Test]
		public void OutOfOrderRegistrationsMatchAStableSortAfterRemovals()
		{
			var random = new Random(2793);
			var actors = Enumerable.Range(1, 53).Select(i => CreateActor((uint)i)).ToArray();
			var dict = new TraitDictionary();
			var expected = new List<TraitPair<IMarker>>();
			for (var step = 0; step < 512; step++)
			{
				var actor = actors[random.Next(actors.Length)];
				if (random.Next(4) == 0)
				{
					dict.RemoveActor(actor);
					expected.RemoveAll(pair => pair.Actor == actor);
				}
				else
				{
					IMarker trait = random.Next(2) == 0 ? new Item() : new Other();
					dict.AddTrait(actor, trait);
					expected.Add(new TraitPair<IMarker>(actor, trait));
				}
			}

			Assert.That(dict.ActorsWithTrait<IMarker>(), Is.EqualTo(expected.OrderBy(p => p.Actor.ActorID)));
			foreach (var actor in actors)
				Assert.That(dict.WithInterface<IMarker>(actor), Is.EqualTo(expected.Where(p => p.Actor == actor).Select(p => p.Trait)));
		}
	}
}
