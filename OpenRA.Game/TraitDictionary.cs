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
using System.Runtime.InteropServices;
using OpenRA.Primitives;
using OpenRA.Support;

namespace OpenRA
{
	static class SpanExts
	{
		public static int BinarySearchMany(this Span<Actor> span, uint searchFor)
		{
			var start = 0;
			var end = span.Length;
			while (start != end)
			{
				var mid = (start + end) / 2;
				if (span[mid].ActorID < searchFor)
					start = mid + 1;
				else
					end = mid;
			}

			return start;
		}
	}

	/// <summary>
	/// Provides efficient ways to query a set of actors by their traits.
	/// </summary>
	sealed class TraitDictionary
	{
		static readonly Func<Type, ITraitContainer> CreateTraitContainer = t =>
			(ITraitContainer)typeof(TraitContainer<>).MakeGenericType(t).GetConstructor(Type.EmptyTypes).Invoke(null);

		readonly Dictionary<Type, ITraitContainer> traits = [];

		ITraitContainer InnerGet(Type t)
		{
			return traits.GetOrAdd(t, CreateTraitContainer);
		}

		TraitContainer<T> InnerGet<T>()
		{
			return (TraitContainer<T>)InnerGet(typeof(T));
		}

		public void PrintReport()
		{
			Log.AddChannel("traitreport", "traitreport.log");
			foreach (var t in traits.OrderByDescending(t => t.Value.Queries).TakeWhile(t => t.Value.Queries > 0))
				Log.Write("traitreport", $"{t.Key.Name}: {t.Value.Queries}");
		}

		public void AddTrait(Actor actor, object val)
		{
			foreach (var type in TypeDictionary.KeysFor(val.GetType()))
				InnerGet(type).Add(actor, val);
		}

		static void CheckDestroyed(Actor actor)
		{
			if (actor.Disposed)
				throw new InvalidOperationException($"Attempted to get trait from destroyed object ({actor})");
		}

		public T Get<T>(Actor actor)
		{
			CheckDestroyed(actor);
			return InnerGet<T>().Get(actor);
		}

		public T GetOrDefault<T>(Actor actor)
		{
			CheckDestroyed(actor);
			return InnerGet<T>().GetOrDefault(actor);
		}

		public IEnumerable<T> WithInterface<T>(Actor actor)
		{
			CheckDestroyed(actor);
			return InnerGet<T>().GetMultiple(actor.ActorID);
		}

		public IEnumerable<TraitPair<T>> ActorsWithTrait<T>()
		{
			return InnerGet<T>().All();
		}

		public IEnumerable<Actor> ActorsHavingTrait<T>()
		{
			return InnerGet<T>().Actors();
		}

		public IEnumerable<Actor> ActorsHavingTrait<T>(Func<T, bool> predicate)
		{
			return InnerGet<T>().Actors(predicate);
		}

		public void RemoveActor(Actor a)
		{
			foreach (var t in traits)
				t.Value.RemoveActor(a.ActorID);
		}

		// LEAK_CUT_01: called once every actor of a disposed world is removed; drops the emptied containers.
		public void Clear()
		{
			traits.Clear();
		}

		public void ApplyToActorsWithTrait<T>(Action<Actor, T> action)
		{
			InnerGet<T>().ApplyToAll(action);
		}

		public void ApplyToActorsWithTraitTimed<T>(Action<Actor, T> action, string text)
		{
			InnerGet<T>().ApplyToAllTimed(action, text);
		}

		interface ITraitContainer
		{
			void Add(Actor actor, object trait);
			void RemoveActor(uint actor);

			int Queries { get; }
		}

		sealed class TraitContainer<T> : ITraitContainer
		{
			// Keep one actor per ID and its traits together in registration order.
			// A key with at most one trait per actor needs no separate offsets.
			readonly List<Actor> actors = [];
			readonly List<T> traits = [];
			List<int> starts;
			List<Actor> actionOwners;
			int version;

			public int Queries { get; private set; }

			// The position after the last group is the end of the trait list.
			int Start(int group)
			{
				if (starts == null)
					return group;

				return group < starts.Count ? starts[group] : traits.Count;
			}

			void CreateOffsets()
			{
				starts = new List<int>(actors.Capacity);
				for (var i = 0; i < actors.Count; i++)
					starts.Add(i);
			}

			public void Add(Actor actor, object trait)
			{
				// IDs are normally increasing. Register any late traits at the end of their owner's range.
				if (actors.Count == 0 || actors[^1].ActorID <= actor.ActorID)
				{
					if (actors.Count == 0 || actors[^1] != actor)
					{
						actors.Add(actor);
						starts?.Add(traits.Count);
					}
					else if (starts == null)
						CreateOffsets();

					traits.Add((T)trait);
					actionOwners?.Add(actor);
				}
				else
					Insert(actor, (T)trait);

				version++;
			}

			void Insert(Actor actor, T trait)
			{
				// Add already handled actors at or beyond the end.
				var group = CollectionsMarshal.AsSpan(actors).BinarySearchMany(actor.ActorID);
				var found = actors[group] == actor;
				if (found && starts == null)
					CreateOffsets();

				var index = Start(found ? group + 1 : group);
				if (!found)
				{
					actors.Insert(group, actor);
					starts?.Insert(group, index);
				}

				traits.Insert(index, trait);
				actionOwners?.Insert(index, actor);
				ShiftOffsets(group + 1, 1);
			}

			public void RemoveActor(uint actor)
			{
				var group = CollectionsMarshal.AsSpan(actors).BinarySearchMany(actor);
				if (group >= actors.Count || actors[group].ActorID != actor)
					return;

				var index = Start(group);
				var length = Start(group + 1) - index;
				traits.RemoveRange(index, length);
				actionOwners?.RemoveRange(index, length);
				actors.RemoveAt(group);
				starts?.RemoveAt(group);
				ShiftOffsets(group, -length);
				version++;
			}

			void ShiftOffsets(int group, int delta)
			{
				var offsets = CollectionsMarshal.AsSpan(starts);
				for (var i = group; i < offsets.Length; i++)
					offsets[i] += delta;
			}

			public T Get(Actor actor)
			{
				var result = GetOrDefault(actor);
				if (result == null)
					throw new InvalidOperationException($"Actor {actor.Info.Name} does not have trait of type `{typeof(T)}`");

				return result;
			}

			public T GetOrDefault(Actor actor)
			{
				++Queries;
				var group = CollectionsMarshal.AsSpan(actors).BinarySearchMany(actor.ActorID);
				if (group >= actors.Count || actors[group] != actor)
					return default;

				if (actors.Count == traits.Count)
					return traits[group];

				var start = starts[group];
				if (Start(group + 1) > start + 1)
					throw new InvalidOperationException($"Actor {actor.Info.Name} has multiple traits of type `{typeof(T)}`");

				return traits[start];
			}

			public IEnumerable<T> GetMultiple(uint actor)
			{
				// PERF: Custom enumerator for efficiency - using `yield` is slower.
				++Queries;
				return new MultipleEnumerable(this, actor);
			}

			sealed class MultipleEnumerable : IEnumerable<T>
			{
				readonly TraitContainer<T> container;
				readonly uint actor;
				public MultipleEnumerable(TraitContainer<T> container, uint actor) { this.container = container; this.actor = actor; }
				public IEnumerator<T> GetEnumerator() { return new MultipleEnumerator(container, actor); }
				System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() { return GetEnumerator(); }
			}

			struct MultipleEnumerator : IEnumerator<T>
			{
				readonly TraitContainer<T> container;
				readonly uint actor;
				int index;
				int end;
				int version;

				public MultipleEnumerator(TraitContainer<T> container, uint actor)
					: this()
				{
					this.container = container;
					this.actor = actor;
					Reset();
				}

				// Creation callbacks may add traits while enumerating. Refresh the
				// range on mutation, leaving the cursor at the same flat index.
				void FindRange(bool reset)
				{
					version = container.version;
					var group = CollectionsMarshal.AsSpan(container.actors).BinarySearchMany(actor);
					var start = container.Start(group);
					if (reset)
						index = start - 1;

					if (group >= container.actors.Count || container.actors[group].ActorID != actor || index + 1 < start)
						end = 0;
					else
						end = container.Start(group + 1);
				}

				public void Reset() => FindRange(true);

				public bool MoveNext()
				{
					if (version != container.version)
						FindRange(false);

					return ++index < end;
				}

				public readonly T Current => container.traits[index];
				readonly object System.Collections.IEnumerator.Current => Current;
				public readonly void Dispose() { }
			}

			public IEnumerable<TraitPair<T>> All()
			{
				// PERF: Custom enumerator for efficiency - using `yield` is slower.
				++Queries;
				return new AllEnumerable(this);
			}

			// Keep a flat cursor so changes during enumeration still affect the
			// same slot as before. Sequential reads advance by at most one group.
			int GroupAt(int index, int group)
			{
				var offsets = CollectionsMarshal.AsSpan(starts);
				if (group >= offsets.Length || offsets[group] > index)
					group = 0;

				while (group + 1 < offsets.Length && offsets[group + 1] <= index)
					group++;

				return group;
			}

			public IEnumerable<Actor> Actors() => MatchingActors(null, false);

			public IEnumerable<Actor> Actors(Func<T, bool> predicate) => MatchingActors(predicate, true);

			// Stop on the first match. A callback that changes the collection
			// must resume at the next flat index, even if that changes owners.
			bool Matches(Func<T, bool> predicate, int end, ref int index)
			{
				var stamp = version;
				while (!predicate(traits[index]))
				{
					if (stamp != version || index + 1 >= end)
						return false;

					index++;
				}

				return true;
			}

			IEnumerable<Actor> MatchingActors(Func<T, bool> predicate, bool filter)
			{
				++Queries;
				Actor last = null;
				var group = 0;
				for (var i = 0; i < traits.Count; i++)
				{
					var single = actors.Count == traits.Count;
					group = single ? i : GroupAt(i, group);
					var current = actors[group];
					var stamp = version;
					if (current != last)
					{
						if (filter && !Matches(predicate, single ? i + 1 : Start(group + 1), ref i))
							continue;

						yield return current;
						last = current;
					}

					if (!single && stamp == version)
						i = Start(group + 1) - 1;
				}
			}

			readonly struct AllEnumerable : IEnumerable<TraitPair<T>>
			{
				readonly TraitContainer<T> container;
				public AllEnumerable(TraitContainer<T> container) { this.container = container; }
				public IEnumerator<TraitPair<T>> GetEnumerator() { return new AllEnumerator(container); }
				System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() { return GetEnumerator(); }
			}

			struct AllEnumerator(TraitContainer<T> container) : IEnumerator<TraitPair<T>>
			{
				int index = -1;
				int group;
				int end;
				int version;

				public void Reset()
				{
					index = -1;
					group = 0;
					end = 0;
				}

				public bool MoveNext() => ++index < container.traits.Count;

				public TraitPair<T> Current
				{
					get
					{
						if (container.actors.Count == container.traits.Count)
							return new(container.actors[index], container.traits[index]);

						if (index >= end || version != container.version)
						{
							group = container.GroupAt(index, group);
							end = container.Start(group + 1);
							version = container.version;
						}

						return new(container.actors[group], container.traits[index]);
					}
				}

				object System.Collections.IEnumerator.Current => Current;
				public readonly void Dispose() { }
			}

			// Tick and render callbacks walk paired spans. Only those queries need
			// a flat owner list. Match the trait capacity so a callback that grows
			// the lists replaces both backing arrays at the same time.
			List<Actor> ActionOwners() => actionOwners ??= BuildActionOwners();

			List<Actor> BuildActionOwners()
			{
				var result = new List<Actor>(traits.Capacity);
				CollectionsMarshal.SetCount(result, traits.Count);
				var owners = CollectionsMarshal.AsSpan(result);
				for (var i = 0; i < actors.Count; i++)
					owners[Start(i)..Start(i + 1)].Fill(actors[i]);

				return result;
			}

			public void ApplyToAll(Action<Actor, T> action)
			{
				Apply(action, CollectionsMarshal.AsSpan(ActionOwners()), CollectionsMarshal.AsSpan(traits));
			}

			static void Apply(Action<Actor, T> action, Span<Actor> actorsSpan, Span<T> traitsSpan)
			{
				for (var i = 0; i < actorsSpan.Length; i++)
					action(actorsSpan[i], traitsSpan[i]);
			}

			public void ApplyToAllTimed(Action<Actor, T> action, string text)
			{
				var actorsSpan = CollectionsMarshal.AsSpan(ActionOwners());
				var traitsSpan = CollectionsMarshal.AsSpan(traits);
				var start = PerfTickLogger.GetTimestamp();
				if (start == PerfTickLogger.TimestampDisabled)
				{
					Apply(action, actorsSpan, traitsSpan);
					return;
				}

				for (var i = 0; i < actorsSpan.Length; i++)
				{
					var actor = actorsSpan[i];
					var trait = traitsSpan[i];
					action(actor, trait);

					start = PerfTickLogger.LogLongTick(start, text, trait);
				}
			}
		}
	}
}
