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
using System.Linq;
using NUnit.Framework;
using OpenRA.Primitives;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class TypeDictionaryTest
	{
		interface IMarker { }
		interface ILeft : IMarker { }
		interface IRight : IMarker { }
		abstract class Base : ILeft { }
		sealed class First : Base, IRight { }
		sealed class Second : Base { }

		[Test]
		public void IndexesConcreteTypesBaseClassesAndSharedInterfacesInInsertionOrder()
		{
			var first = new First();
			var second = new Second();
			var dict = new TypeDictionary { first, second };

			Assert.That(dict.Get<First>(), Is.SameAs(first));
			Assert.That(dict.Get<IRight>(), Is.SameAs(first));
			Assert.That(dict.WithInterface<Base>(), Is.EqualTo(new Base[] { first, second }));
			Assert.That(dict.WithInterface<IMarker>(), Is.EqualTo(new IMarker[] { first, second }));
			Assert.That(dict.ToArray(), Is.EqualTo(new object[] { first, second }));
			Assert.That(dict.Contains(typeof(ILeft)), Is.True);
			Assert.That(dict.Contains<Second>(), Is.True);
			Assert.That(dict.GetOrDefault<string>(), Is.Null);
			Assert.That(dict.WithInterface<string>(), Is.Empty);
			Assert.Throws<InvalidOperationException>(() => dict.Get<string>());
			Assert.Throws<InvalidOperationException>(() => dict.Get<IMarker>());
			Assert.Throws<InvalidOperationException>(() => dict.GetOrDefault<Base>());
		}

		[Test]
		public void StoredViewsStayLiveUntilTheLastEntryIsRemoved()
		{
			var item = new First();
			var dict = new TypeDictionary { item };
			var view = dict.WithInterface<IMarker>();

			dict.Add(item);
			dict.TrimExcess();
			Assert.That(dict.WithInterface<IMarker>(), Is.SameAs(view));
			Assert.That(view.Count, Is.EqualTo(2));
			dict.Remove(item);
			Assert.That(view.Single(), Is.SameAs(item));
			dict.Remove(item);
			dict.Remove(item);
			Assert.That(view, Is.Empty);
			Assert.That(dict.Contains<IMarker>(), Is.False);
			Assert.That(dict.Contains(typeof(object)), Is.False);

			dict.Add(new Second());
			Assert.That(view, Is.Empty);
			Assert.That(dict.Get<IMarker>(), Is.TypeOf<Second>());
		}

		[Test]
		public void CloneSharesObjectsAndOwnsIndependentLists()
		{
			var first = new First();
			var second = new Second();
			var original = new TypeDictionary { first, second };
			original.TrimExcess();
			var clone = new TypeDictionary(original);

			Assert.That(clone.Get<First>(), Is.SameAs(first));
			Assert.That(clone.WithInterface<Base>(), Is.Not.SameAs(original.WithInterface<Base>()));
			clone.Remove(first);
			original.Remove(second);
			clone.TrimExcess();
			Assert.That(original.Get<Base>(), Is.SameAs(first));
			Assert.That(clone.Get<Base>(), Is.SameAs(second));
			Assert.That(original.Contains<IRight>(), Is.True);
			Assert.That(clone.Contains<IRight>(), Is.False);
		}

		[Test]
		public void IndexesValueTypesAndRemovesOnlyOneMatchingValue()
		{
			var dict = new TypeDictionary { 3, 4, 3 };
			var clone = new TypeDictionary(dict);

			dict.Remove(3);
			Assert.That(dict.WithInterface<int>(), Is.EqualTo(new[] { 4, 3 }));
			Assert.That(dict.WithInterface<IComparable<int>>().Cast<int>(), Is.EqualTo(new[] { 4, 3 }));
			Assert.That(clone.WithInterface<ValueType>().Cast<int>(), Is.EqualTo(new[] { 3, 4, 3 }));
			dict.Remove(3);
			dict.Remove(4);
			Assert.That(dict.GetOrDefault<int>(), Is.Zero);
			Assert.That(dict, Is.Empty);
		}
	}
}
