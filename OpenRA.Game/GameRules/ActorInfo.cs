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
using OpenRA.Primitives;
using OpenRA.Traits;

namespace OpenRA
{
	/// <summary>
	/// A unit/building inside the game. Every rules starts with one and adds trait to it.
	/// </summary>
	public class ActorInfo
	{
		public const char AbstractActorPrefix = '^';
		public const char TraitInstanceSeparator = '@';

		/// <summary>
		/// The actor name can be anything, but the sprites used in the Render*: traits default to this one.
		/// If you add an ^ in front of the name, the engine will recognize this as a collection of traits
		/// that can be inherited by others (using Inherits:) and not a real unit.
		/// You can remove inherited traits by adding a - in front of them as in -TraitName: to inherit everything, but this trait.
		/// </summary>
		public readonly string Name;
		readonly TypeDictionary traits = [];
		TraitInfo[] constructOrderCache = null;

		public ActorInfo(ObjectCreator creator, string name, MiniYaml node)
			: this(creator, name, node, null) { }

		internal ActorInfo(ObjectCreator creator, string name, MiniYaml node, Func<ObjectCreator, MiniYamlNode, TraitInfo> loadTrait)
		{
			try
			{
				Name = name;

				foreach (var t in node.Nodes)
				{
					try
					{
						// HACK: The linter does not want to crash when a trait doesn't exist but only print an error instead
						// LoadTraitInfo will only return null to signal us to abort here if the linter is running
						var trait = loadTrait == null ? LoadTraitInfo(creator, t.Key, t.Value) : loadTrait(creator, t);
						if (trait != null)
							traits.Add(trait);
					}
					catch (FieldLoader.MissingFieldsException e)
					{
						throw new YamlException(e.Message);
					}
				}

				traits.TrimExcess();
			}
			catch (YamlException e)
			{
				throw new YamlException($"Actor type {name}: {e.Message}");
			}
		}

		public ActorInfo(string name, params TraitInfo[] traitInfos)
		{
			Name = name;
			foreach (var t in traitInfos)
				traits.Add(t);
			traits.TrimExcess();
		}

		internal static TraitInfo LoadTraitInfo(ObjectCreator creator, string traitName, MiniYaml my)
		{
			if (!string.IsNullOrEmpty(my.Value))
				throw new YamlException($"Junk value `{my.Value}` on trait node {traitName}");

			// HACK: The linter does not want to crash when a trait doesn't exist but only print an error instead
			// ObjectCreator will only return null to signal us to abort here if the linter is running
			var traitInstance = traitName.Split(TraitInstanceSeparator);
			var info = creator.CreateObject<TraitInfo>(traitInstance[0] + "Info");
			if (info == null)
				return null;

			try
			{
				if (traitInstance.Length > 1)
					info.GetType().GetField(nameof(info.InstanceName)).SetValue(info, traitInstance[1]);

				FieldLoader.Load(info, my);
			}
			catch (FieldLoader.MissingFieldsException e)
			{
				var header = "Trait name " + traitName + ": " + (e.Missing.Length > 1 ? "Required properties missing" : "Required property missing");
				throw new FieldLoader.MissingFieldsException(e.Missing, header);
			}

			return info;
		}

		// The declared prerequisites depend only on the trait type. Whether a dependency
		// is satisfied depends on the actor and must be checked for each definition.
		sealed class ConstructionDependencies(Type type)
		{
			public readonly Type[] Required = DependenciesOf(type, typeof(Requires<>)).ToArray();
			public readonly Type[] Optional = DependenciesOf(type, typeof(NotBefore<>)).ToArray();
		}

		static readonly ConditionalWeakTable<Type, ConstructionDependencies> DependencyCache = new();

		readonly record struct PendingTrait(TraitInfo Trait, ConstructionDependencies Dependencies);

		enum DependencyState { Missing, Pending, Resolved }

		DependencyState StateOf(Type type, Dictionary<Type, DependencyState> states,
			ReadOnlySpan<TraitInfo> resolved, List<PendingTrait> pending)
		{
			if (states.TryGetValue(type, out var state))
				return state;

			// All providers must be ready, including subclasses and multiple implementations.
			foreach (var entry in pending)
				if (type.IsAssignableFrom(entry.Trait.GetType()))
					return states[type] = DependencyState.Pending;

			// No provider is pending, so an exact interface or base-type index hit is ready.
			// Keep the assignability fallback for variant generic interfaces.
			if (traits.Contains(type))
				return states[type] = DependencyState.Resolved;

			foreach (var trait in resolved)
				if (type.IsAssignableFrom(trait.GetType()))
					return states[type] = DependencyState.Resolved;

			return states[type] = DependencyState.Missing;
		}

		bool CanConstruct(ConstructionDependencies dependencies, Dictionary<Type, DependencyState> states,
			ReadOnlySpan<TraitInfo> resolved, List<PendingTrait> pending)
		{
			foreach (var type in dependencies.Required)
				if (StateOf(type, states, resolved, pending) != DependencyState.Resolved)
					return false;

			foreach (var type in dependencies.Optional)
				if (StateOf(type, states, resolved, pending) == DependencyState.Pending)
					return false;

			return true;
		}

		public IEnumerable<TraitInfo> TraitsInConstructOrder()
		{
			if (constructOrderCache != null)
				return constructOrderCache;

			var source = traits.WithInterface<TraitInfo>();
			var result = new TraitInfo[source.Count];
			var count = 0;
			var pending = new List<PendingTrait>();
			foreach (var trait in source)
			{
				var dependencies = DependencyCache.GetValue(trait.GetType(), static type => new ConstructionDependencies(type));
				if (dependencies.Required.Length == 0 && dependencies.Optional.Length == 0)
					result[count++] = trait;
				else
					pending.Add(new PendingTrait(trait, dependencies));
			}

			var next = new List<PendingTrait>(pending.Count);
			var states = new Dictionary<Type, DependencyState>();
			while (pending.Count != 0)
			{
				// Resolve a complete round in declaration order. A trait that becomes ready
				// during this round can satisfy dependencies only in the next round.
				var before = count;
				states.Clear();
				foreach (var entry in pending)
					if (CanConstruct(entry.Dependencies, states, result.AsSpan(0, before), pending))
						result[count++] = entry.Trait;
					else
						next.Add(entry);

				if (count == before)
					break;

				pending.Clear();
				(pending, next) = (next, pending);
			}

			if (pending.Count != 0)
			{
				var exceptionString = "ActorInfo(\"" + Name + "\") failed to initialize because of the following:\n";
				var missing = pending.SelectMany(u => u.Dependencies.Required)
					.Where(d => !source.Any(s => d.IsAssignableFrom(s.GetType()))).Distinct();
				var resolved = result.Take(count).Select(r => r.GetType()).ToHashSet();

				exceptionString += "Missing:\n";
				foreach (var m in missing)
					exceptionString += m + " \n";

				exceptionString += "Unresolved:\n";
				foreach (var u in pending)
				{
					var deps = u.Dependencies.Required.Where(d => !resolved.Contains(d));
					var optDeps = u.Dependencies.Optional.Where(d => !resolved.Contains(d));
					var allDeps = string.Join(", ", deps.Select(o => o.ToString()).Concat(optDeps.Select(o => $"[{o}]")));
					exceptionString += $"{u.Trait.GetType()}: {{ {allDeps} }}\n";
				}

				throw new YamlException(exceptionString);
			}

			constructOrderCache = result;
			return result;
		}

		static IEnumerable<Type> DependenciesOf(Type type, Type declaration)
		{
			return type.GetInterfaces()
				.Where(t => t.IsGenericType && t.GetGenericTypeDefinition() == declaration)
				.Select(t => t.GetGenericArguments()[0]);
		}

		public static IEnumerable<Type> PrerequisitesOf(TraitInfo info) => DependenciesOf(info.GetType(), typeof(Requires<>));

		public static IEnumerable<Type> OptionalPrerequisitesOf(TraitInfo info) => DependenciesOf(info.GetType(), typeof(NotBefore<>));

		public bool HasTraitInfo<T>() where T : ITraitInfoInterface { return traits.Contains<T>(); }
		public T TraitInfo<T>() where T : ITraitInfoInterface { return traits.Get<T>(); }
		public T TraitInfoOrDefault<T>() where T : ITraitInfoInterface { return traits.GetOrDefault<T>(); }
		public IReadOnlyCollection<T> TraitInfos<T>() where T : ITraitInfoInterface { return traits.WithInterface<T>(); }

		public BitSet<TargetableType> GetAllTargetTypes()
		{
			// PERF: Avoid LINQ.
			var targetTypes = default(BitSet<TargetableType>);
			foreach (var targetable in TraitInfos<ITargetableInfo>())
				targetTypes = targetTypes.Union(targetable.GetTargetTypes());
			return targetTypes;
		}
	}
}
