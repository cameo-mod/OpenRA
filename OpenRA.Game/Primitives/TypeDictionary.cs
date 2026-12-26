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
using System.Collections;
using System.Collections.Generic;
using System.Runtime.CompilerServices;

namespace OpenRA.Primitives
{
	public class TypeDictionary : IEnumerable<object>
	{
		// Reuse only type metadata. The lists and their contents belong to one dictionary.
		static readonly ConditionalWeakTable<Type, Type[]> Keys = new();
		static readonly ConditionalWeakTable<Type, IListFactory> Factories = new();

		readonly Dictionary<Type, IList> data;

		internal static ReadOnlySpan<Type> KeysFor(Type type)
		{
			return Keys.GetValue(type, static t => [.. t.GetInterfaces(), .. t.BaseTypes()]);
		}

		static IListFactory FactoryFor(Type type)
		{
			return Factories.GetValue(type, static t =>
				(IListFactory)Activator.CreateInstance(typeof(ListFactory<>).MakeGenericType(t)));
		}

		public TypeDictionary()
		{
			data = [];
		}

		public TypeDictionary(TypeDictionary cloneFrom)
		{
			data = new Dictionary<Type, IList>(cloneFrom.data.Count);
			foreach (var kvp in cloneFrom.data)
				data.Add(kvp.Key, FactoryFor(kvp.Key).Clone(kvp.Value));
		}

		public void Add(object val)
		{
			var keys = KeysFor(val.GetType());
			if (data.Count == 0)
				data.EnsureCapacity(keys.Length);

			foreach (var type in keys)
				data.GetOrAdd(type, static t => FactoryFor(t).Create()).Add(val);
		}

		public bool Contains<T>()
		{
			return data.ContainsKey(typeof(T));
		}

		public bool Contains(Type t)
		{
			return data.ContainsKey(t);
		}

		public T Get<T>()
		{
			return Get<T>(true);
		}

		public T GetOrDefault<T>()
		{
			return Get<T>(false);
		}

		T Get<T>(bool throwsIfMissing)
		{
			if (!data.TryGetValue(typeof(T), out var container))
			{
				if (throwsIfMissing)
					throw new InvalidOperationException($"TypeDictionary does not contain instance of type `{typeof(T)}`");
				return default;
			}

			var list = (List<T>)container;
			if (list.Count > 1)
				throw new InvalidOperationException($"TypeDictionary contains multiple instances of type `{typeof(T)}`");
			return list[0];
		}

		public IReadOnlyCollection<T> WithInterface<T>()
		{
			if (data.TryGetValue(typeof(T), out var container))
				return (List<T>)container;
			return [];
		}

		public void Remove<T>(T val)
		{
			foreach (var type in KeysFor(val.GetType()))
				InnerRemove(type, val);
		}

		void InnerRemove(Type t, object val)
		{
			if (!data.TryGetValue(t, out var container))
				return;

			container.Remove(val);
			if (container.Count == 0)
				data.Remove(t);
		}

		public void TrimExcess()
		{
			data.TrimExcess();
			foreach (var kvp in data)
				FactoryFor(kvp.Key).TrimExcess(kvp.Value);
		}

		public IEnumerator<object> GetEnumerator()
		{
			return WithInterface<object>().GetEnumerator();
		}

		IEnumerator IEnumerable.GetEnumerator()
		{
			return GetEnumerator();
		}

		// The runtime type is only known when indexing the object. Use one factory per
		// type so that typed reads can still return the original live List<T> directly.
		interface IListFactory
		{
			IList Create();
			IList Clone(IList list);
			void TrimExcess(IList list);
		}

		sealed class ListFactory<T> : IListFactory
		{
			// Most concrete types have a single entry, especially in actor initializers.
			public IList Create() => new List<T>(1);

			public IList Clone(IList list) => new List<T>((List<T>)list);

			public void TrimExcess(IList list) => ((List<T>)list).TrimExcess();
		}
	}

	public static class TypeExts
	{
		public static IEnumerable<Type> BaseTypes(this Type t)
		{
			while (t != null)
			{
				yield return t;
				t = t.BaseType;
			}
		}
	}
}
