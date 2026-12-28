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
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading;
using OpenRA.FileSystem;

namespace OpenRA
{
	public static class MiniYamlExts
	{
		public static void WriteToFile(this IEnumerable<MiniYamlNode> y, string filename)
		{
			File.WriteAllLines(filename, y.ToLines().Select(x => x.TrimEnd()).ToArray());
		}

		public static string WriteToString(this IEnumerable<MiniYamlNode> y)
		{
			// Remove all trailing newlines and restore the final EOF newline
			return y.ToLines().JoinWith("\n").TrimEnd('\n') + "\n";
		}

		public static IEnumerable<string> ToLines(this IEnumerable<MiniYamlNode> y)
		{
			foreach (var kv in y)
				foreach (var line in kv.Value.ToLines(kv.Key, kv.Comment))
					yield return line;
		}

		public static void WriteToFile(this IEnumerable<MiniYamlNodeBuilder> y, string filename)
		{
			File.WriteAllLines(filename, y.ToLines().Select(x => x.TrimEnd()).ToArray());
		}

		public static string WriteToString(this IEnumerable<MiniYamlNodeBuilder> y)
		{
			// Remove all trailing newlines and restore the final EOF newline
			return y.ToLines().JoinWith("\n").TrimEnd('\n') + "\n";
		}

		public static IEnumerable<string> ToLines(this IEnumerable<MiniYamlNodeBuilder> y)
		{
			foreach (var kv in y)
				foreach (var line in kv.Value.ToLines(kv.Key, kv.Comment))
					yield return line;
		}
	}

	public sealed class MiniYamlNode
	{
		public readonly struct SourceLocation(string name, int line)
		{
			public readonly string Name = name;
			public readonly int Line = line;

			public override string ToString() { return $"{Name}:{Line}"; }
		}

		public readonly SourceLocation Location;
		public readonly string Key;
		public readonly MiniYaml Value;
		public readonly string Comment;

		public MiniYamlNode WithValue(MiniYaml value)
		{
			if (Value == value)
				return this;
			return new MiniYamlNode(Key, value, Comment, Location);
		}

		public MiniYamlNode(string k, MiniYaml v, string c = null)
		{
			Key = k;
			Value = v;
			Comment = c;
		}

		public MiniYamlNode(string k, MiniYaml v, string c, SourceLocation loc)
			: this(k, v, c)
		{
			Location = loc;
		}

		public MiniYamlNode(string k, string v, string c = null)
			: this(k, new MiniYaml(v, []), c) { }

		public MiniYamlNode(string k, string v, IEnumerable<MiniYamlNode> n)
			: this(k, new MiniYaml(v, n), null) { }

		public override string ToString()
		{
			return $"{{YamlNode: {Key} @ {Location}}}";
		}
	}

	public sealed class MiniYaml
	{
		const int SpacesPerLevel = 4;
		static readonly Func<string, string> StringIdentity = s => s;
		static readonly Func<MiniYaml, MiniYaml> MiniYamlIdentity = my => my;
		static readonly Lock ConflictScratchLock = new();
		static readonly Dictionary<string, MiniYamlNode> ConflictScratch = [];

		public readonly string Value;
		public readonly ImmutableArray<MiniYamlNode> Nodes;

		public MiniYaml WithValue(string value)
		{
			if (Value == value)
				return this;
			return new MiniYaml(value, Nodes);
		}

		public MiniYaml WithNodes(IEnumerable<MiniYamlNode> nodes)
		{
			if (nodes is ImmutableArray<MiniYamlNode> n && Nodes == n)
				return this;
			return new MiniYaml(Value, nodes);
		}

		public MiniYaml WithNodesAppended(IEnumerable<MiniYamlNode> nodes)
		{
			var newNodes = Nodes.AddRange(nodes);
			if (Nodes == newNodes)
				return this;
			return new MiniYaml(Value, newNodes);
		}

		public MiniYamlNode NodeWithKey(string key)
		{
			var result = NodeWithKeyOrDefault(key);
			if (result == null)
				throw new InvalidDataException($"No node with key '{key}'");
			return result;
		}

		public MiniYamlNode NodeWithKeyOrDefault(string key)
		{
			// PERF: Avoid LINQ.
			var first = true;
			MiniYamlNode result = null;
			foreach (var node in Nodes)
			{
				if (node.Key != key)
					continue;

				if (!first)
					throw new InvalidDataException($"Duplicate key '{node.Key}' in {node.Location}");

				first = false;
				result = node;
			}

			return result;
		}

		public Dictionary<string, MiniYaml> ToDictionary()
		{
			return ToDictionary(MiniYamlIdentity);
		}

		public Dictionary<string, TElement> ToDictionary<TElement>(Func<MiniYaml, TElement> elementSelector)
		{
			return ToDictionary(StringIdentity, elementSelector);
		}

		public Dictionary<TKey, TElement> ToDictionary<TKey, TElement>(
			Func<string, TKey> keySelector, Func<MiniYaml, TElement> elementSelector)
		{
			var ret = new Dictionary<TKey, TElement>(Nodes.Length);
			foreach (var y in Nodes)
			{
				var key = keySelector(y.Key);
				var element = elementSelector(y.Value);
				if (!ret.TryAdd(key, element))
					throw new InvalidDataException($"Duplicate key '{y.Key}' in {y.Location}");
			}

			return ret;
		}

		public MiniYaml(string value)
			: this(value, []) { }

		public MiniYaml(string value, IEnumerable<MiniYamlNode> nodes)
		{
			Value = value;
			Nodes = nodes.ToImmutableArray();
		}

		static IEnumerable<MiniYamlNode> FromLines(
			IEnumerable<ReadOnlyMemory<char>> lines, string name, bool discardCommentsAndWhitespace, HashSet<string> stringPool)
		{
			// YAML config often contains repeated strings for key, values, comments.
			// Pool these strings so we only need one copy of each unique string.
			// This saves on long-term memory usage as parsed values can often live a long time.
			// A caller can also provide a pool as input, allowing de-duplication across multiple parses.
			stringPool ??= [];
			var stringPoolLookup = stringPool.GetAlternateLookup<ReadOnlySpan<char>>();

			var result = new List<List<MiniYamlNode>>
			{
				new()
			};
			var parsedLines = new List<(int Level, string Key, string Value, string Comment, MiniYamlNode.SourceLocation Location)>();

			var lineNo = 0;
			foreach (var ll in lines)
			{
				var line = ll.Span;
				++lineNo;

				var keyStart = 0;
				var level = 0;
				var spaces = 0;
				var textStart = false;

				ReadOnlySpan<char> key = default;
				ReadOnlySpan<char> value = default;
				ReadOnlySpan<char> comment = default;
				var location = new MiniYamlNode.SourceLocation(name, lineNo);

				if (line.Length > 0)
				{
					var currChar = line[keyStart];

					while (!(currChar == '\n' || currChar == '\r') && keyStart < line.Length && !textStart)
					{
						currChar = line[keyStart];
						switch (currChar)
						{
							case ' ':
								spaces++;
								if (spaces >= SpacesPerLevel)
								{
									spaces = 0;
									level++;
								}

								keyStart++;
								break;
							case '\t':
								level++;
								keyStart++;
								break;
							default:
								textStart = true;
								break;
						}
					}

					// Extract key, value, comment from line as `<key>: <value>#<comment>`
					// The # character is allowed in the value if escaped (\#).
					// Leading and trailing whitespace is always trimmed from keys.
					// Leading and trailing whitespace is trimmed from values unless they
					// are marked with leading or trailing backslashes
					var keyLength = line.Length - keyStart;
					var valueStart = -1;
					var valueLength = 0;
					var commentStart = -1;
					for (var i = 0; i < line.Length; i++)
					{
						if (valueStart < 0 && line[i] == ':')
						{
							valueStart = i + 1;
							keyLength = i - keyStart;
							valueLength = line.Length - i - 1;
						}

						if (commentStart < 0 && line[i] == '#' && (i == 0 || line[i - 1] != '\\'))
						{
							commentStart = i + 1;
							if (i <= keyStart + keyLength)
								keyLength = i - keyStart;
							else
								valueLength = i - valueStart;

							break;
						}
					}

					if (keyLength > 0)
						key = line.Slice(keyStart, keyLength).Trim();

					if (valueStart >= 0)
					{
						var trimmed = line.Slice(valueStart, valueLength).Trim();
						if (trimmed.Length > 0)
							value = trimmed;
					}

					if (commentStart >= 0 && !discardCommentsAndWhitespace)
						comment = line[commentStart..];

					if (value.Length > 1)
					{
						// Remove leading/trailing whitespace guards
						var trimLeading = value[0] == '\\' && (value[1] == ' ' || value[1] == '\t') ? 1 : 0;
						var trimTrailing = value[^1] == '\\' && (value[^2] == ' ' || value[^2] == '\t') ? 1 : 0;
						if (trimLeading + trimTrailing > 0)
							value = value.Slice(trimLeading, value.Length - trimLeading - trimTrailing);

						// Remove escape characters from #
						if (value.Contains("\\#", StringComparison.Ordinal))
							value = value.ToString().Replace("\\#", "#");
					}
				}

				if (!key.IsEmpty || !discardCommentsAndWhitespace)
				{
					if (parsedLines.Count > 0 && parsedLines[^1].Level < level - 1)
						throw new YamlException($"Bad indent in miniyaml at {location}");

					while (parsedLines.Count > 0 && parsedLines[^1].Level > level)
						BuildCompletedSubNode(level);

					string GetOrAdd(ReadOnlySpan<char> value)
					{
						if (stringPoolLookup.TryGetValue(value, out var result))
							return result;
						stringPool.Add(result = value.ToString());
						return result;
					}

					var keyString = key.IsEmpty ? null : GetOrAdd(key);
					var valueString = value.IsEmpty ? null : GetOrAdd(value);

					// Note: We need to support empty comments here to ensure that empty comments
					// (i.e. a lone # at the end of a line) can be correctly re-serialized
					var commentString = comment == ReadOnlySpan<char>.Empty ? null : GetOrAdd(comment);

					parsedLines.Add((level, keyString, valueString, commentString, location));
				}

				foreach (var topLevelNode in result[0])
					yield return topLevelNode;
				result[0].Clear();
			}

			if (parsedLines.Count > 0)
			{
				BuildCompletedSubNode(0);
				foreach (var topLevelNode in result[0])
					yield return topLevelNode;
				result[0].Clear();
			}

			void BuildCompletedSubNode(int level)
			{
				var lastLevel = parsedLines[^1].Level;
				while (lastLevel >= result.Count)
					result.Add([]);

				while (parsedLines.Count > 0 && parsedLines[^1].Level >= level)
				{
					var parent = parsedLines[^1];
					var startOfRange = parsedLines.Count - 1;
					while (startOfRange > 0 && parsedLines[startOfRange - 1].Level == parent.Level)
						startOfRange--;

					for (var i = startOfRange; i < parsedLines.Count - 1; i++)
					{
						var sibling = parsedLines[i];
						result[parent.Level].Add(
							new MiniYamlNode(sibling.Key, new MiniYaml(sibling.Value), sibling.Comment, sibling.Location));
					}

					var childNodes = parent.Level + 1 < result.Count ? result[parent.Level + 1] : null;
					result[parent.Level].Add(new MiniYamlNode(
						parent.Key,
						new MiniYaml(parent.Value, childNodes ?? Enumerable.Empty<MiniYamlNode>()),
						parent.Comment,
						parent.Location));
					childNodes?.Clear();

					parsedLines.RemoveRange(startOfRange, parsedLines.Count - startOfRange);
				}
			}
		}

		public static IEnumerable<MiniYamlNode> FromFile(string path, bool discardCommentsAndWhitespace = true, HashSet<string> stringPool = null)
		{
			return FromStream(File.OpenRead(path), path, discardCommentsAndWhitespace, stringPool);
		}

		public static IEnumerable<MiniYamlNode> FromStream(Stream s, string name, bool discardCommentsAndWhitespace = true, HashSet<string> stringPool = null)
		{
			return FromLines(s.ReadAllLinesAsMemory(), name, discardCommentsAndWhitespace, stringPool);
		}

		public static IEnumerable<MiniYamlNode> FromString(string text, string name, bool discardCommentsAndWhitespace = true, HashSet<string> stringPool = null)
		{
			return FromLines(text.Split(["\r\n", "\n"], StringSplitOptions.None).Select(s => s.AsMemory()), name, discardCommentsAndWhitespace, stringPool);
		}

		public static List<MiniYamlNode> Merge(IEnumerable<IEnumerable<MiniYamlNode>> sources)
		{
			var sourcesList = sources.ToList();
			if (sourcesList.Count == 0)
				return [];

			var parts = sourcesList
				.Where(s => s != null)
				.Select(s => s as IReadOnlyCollection<MiniYamlNode> ?? s.ToList())
				.Select(MergeSelfPartial);
			var tree = MergeSources(parts)
				.Where(n => n.Key != null)
				.ToDictionary(n => n.Key, n => n.Value);

			var context = new ResolutionContext(tree);
			var resolved = new List<MiniYamlNode>(tree.Count);
			var allPlain = true;
			foreach (var kv in tree)
			{
				resolved.Add(new MiniYamlNode(kv.Key, ResolveTopLevel(kv.Key, kv.Value, context, null)));
				allPlain &= IsPlainTopLevelKey(kv.Key);
			}

			// The tree already has unique keys and each child is fully resolved.
			if (allPlain)
				return resolved;

			// Resolve any top-level removals or inheritance directives.
			var nodes = new MiniYaml("", resolved);
			var result = ResolveInherits(nodes, context, []);
			return result as List<MiniYamlNode> ?? result.ToList();
		}

		/// <summary>
		/// MAP-RULES-LOAD-01: the part of a merge that depends only on a fixed list of leading sources (the mod rules).
		/// It is computed once and reused for every list of trailing sources (one map each) by <see cref="MergeOnto"/>.
		/// The owner drops it when its pass ends; nothing here is static.
		/// </summary>
		public sealed class MergePrefix
		{
			internal sealed class Entry
			{
				/// <summary>The unresolved value of the key in the prefix tree.</summary>
				public MiniYaml Source;

				/// <summary>Every parent name the resolve asked the tree for, found or not.</summary>
				public string[] Lookups;

				/// <summary>The resolved value, or null when resolving the key failed.</summary>
				public MiniYaml Result;
			}

			internal readonly Lock Sync = new();
			internal readonly IReadOnlyCollection<MiniYamlNode> Nodes;
			internal readonly Dictionary<string, MiniYaml> Tree;
			internal Dictionary<string, Entry> Memo;

			/// <summary>Top-level keys whose resolved value was taken from the prefix (a count for the DEV timer).</summary>
			public long KeysReused;

			/// <summary>Top-level keys that were resolved again for one list of trailing sources (a count for the DEV timer).</summary>
			public long KeysResolved;

			internal MergePrefix(IReadOnlyCollection<MiniYamlNode> nodes, Dictionary<string, MiniYaml> tree)
			{
				Nodes = nodes;
				Tree = tree;
			}
		}

		// Merge treats a top-level removal or Inherits key in its last step; the per-key path below does not, so it steps aside for them.
		static bool IsPlainTopLevelKey(string key)
		{
			return key != "Inherits" && !key.StartsWith("Inherits@", StringComparison.Ordinal) && !key.StartsWith('-');
		}

		/// <summary>
		/// MAP-RULES-LOAD-01: the partial merge of the leading sources, as the first steps of <see cref="Merge"/> do it.
		/// Returns null when there is no source or a top-level key needs the last step of Merge; the caller then uses Merge.
		/// Throws what Merge would throw for these sources.
		/// </summary>
		public static MergePrefix CreateMergePrefix(IEnumerable<IEnumerable<MiniYamlNode>> sources)
		{
			var parts = sources
				.Where(s => s != null)
				.Select(s => s as IReadOnlyCollection<MiniYamlNode> ?? s.ToList())
				.Select(MergeSelfPartial)
				.ToList();
			if (parts.Count == 0)
				return null;

			var nodes = MergeSources(parts);
			var tree = nodes.Where(n => n.Key != null).ToDictionary(n => n.Key, n => n.Value);
			foreach (var key in tree.Keys)
				if (!IsPlainTopLevelKey(key))
					return null;

			return new MergePrefix(nodes, tree);
		}

		/// <summary>
		/// MAP-RULES-LOAD-01: the result of Merge(leading sources + <paramref name="sources"/>), with the leading part taken from
		/// <paramref name="prefix"/>. A top-level key is resolved again only when its own value, or the value of a parent it asked for,
		/// differs from the prefix. Returns null when the caller must use Merge instead (a key Merge would fail on, or a top-level
		/// removal or Inherits key); an exception means the same. The node list has the order of Merge.
		/// </summary>
		public static List<MiniYamlNode> MergeOnto(MergePrefix prefix, IEnumerable<IEnumerable<MiniYamlNode>> sources)
		{
			lock (prefix.Sync)
			{
				// The same left fold as in Merge, continued from the stored partial merge. MergePartial never changes its first argument.
				var parts = sources
					.Where(s => s != null)
					.Select(s => s as IReadOnlyCollection<MiniYamlNode> ?? s.ToList())
					.Select(MergeSelfPartial);
				var nodes = MergeSources(parts.Prepend(prefix.Nodes));

				var same = ReferenceEquals(nodes, prefix.Nodes);
				var tree = prefix.Tree;
				if (!same)
				{
					tree = nodes.Where(n => n.Key != null).ToDictionary(n => n.Key, n => n.Value);
					foreach (var key in tree.Keys)
						if (!IsPlainTopLevelKey(key))
							return null;
				}

				prefix.Memo ??= BuildMemo(prefix.Tree);

				var context = new ResolutionContext(tree);
				var ret = new List<MiniYamlNode>(tree.Count);
				foreach (var kv in tree)
				{
					MiniYaml value;
					if (prefix.Memo.TryGetValue(kv.Key, out var entry) && ReferenceEquals(entry.Source, kv.Value) &&
						(same || SameEntries(entry.Lookups, tree, prefix.Tree)))
					{
						// The key fails for the mod alone and nothing it reads has changed: Merge fails too.
						if (entry.Result == null)
							return null;

						value = entry.Result;
						prefix.KeysReused++;
					}
					else
					{
						value = ResolveTopLevel(kv.Key, kv.Value, context, null);
						prefix.KeysResolved++;
					}

					ret.Add(new MiniYamlNode(kv.Key, value));
				}

				return ret;
			}
		}

		static Dictionary<string, MergePrefix.Entry> BuildMemo(Dictionary<string, MiniYaml> tree)
		{
			var context = new ResolutionContext(tree);
			var memo = new Dictionary<string, MergePrefix.Entry>(tree.Count);
			var lookups = new HashSet<string>();
			foreach (var kv in tree)
			{
				lookups.Clear();
				MiniYaml result;
				try
				{
					result = ResolveTopLevel(kv.Key, kv.Value, context, lookups);
				}
				catch (Exception)
				{
					// Kept as a failed entry: a caller that reaches it unchanged is sent to Merge, which throws the real error.
					result = null;
				}

				memo.Add(kv.Key, new MergePrefix.Entry { Source = kv.Value, Lookups = lookups.ToArray(), Result = result });
			}

			return memo;
		}

		static bool SameEntries(string[] keys, Dictionary<string, MiniYaml> a, Dictionary<string, MiniYaml> b)
		{
			foreach (var key in keys)
			{
				if (key == null)
					continue;

				a.TryGetValue(key, out var inA);
				b.TryGetValue(key, out var inB);
				if (!ReferenceEquals(inA, inB))
					return false;
			}

			return true;
		}

		// Many actors inherit the same large parent. Its resolved children are immutable and
		// independent of the child unless an ancestor is already in this inheritance chain.
		// Keep the cache local to this exact tree, including any map overrides.
		sealed class ResolutionContext(Dictionary<string, MiniYaml> tree)
		{
			public readonly Dictionary<string, MiniYaml> Tree = tree;
			readonly Dictionary<string, (IReadOnlyCollection<MiniYamlNode> Children, HashSet<string> Lookups)> parents = [];

			public IReadOnlyCollection<MiniYamlNode> ResolveParent(string name, MiniYaml parent,
				ImmutableDictionary<string, MiniYamlNode.SourceLocation> inherited, HashSet<string> lookups)
			{
				if (parents.TryGetValue(name, out var previous))
				{
					// Preserve the normal duplicate ancestor check and its source locations.
					if (previous.Lookups.Count != 0 && previous.Lookups.Overlaps(inherited.Keys))
						return ResolveInherits(parent, this, inherited, lookups);

					lookups?.UnionWith(previous.Lookups);
					return previous.Children;
				}

				var dependencies = new HashSet<string>();
				try
				{
					var children = ResolveInherits(parent, this, inherited, dependencies);
					parents.Add(name, (children, dependencies));
					return children;
				}
				finally
				{
					// MergeOnto needs the full dependency set, including missing parents.
					lookups?.UnionWith(dependencies);
				}
			}
		}

		// Track inheritance from parent to child, independently for sibling branches.
		static MiniYaml ResolveTopLevel(string key, MiniYaml value, ResolutionContext context, HashSet<string> lookups)
		{
			var inherited = ImmutableDictionary<string, MiniYamlNode.SourceLocation>.Empty.Add(key, default);
			var children = ResolveInherits(value, context, inherited, lookups);
			return new MiniYaml(value.Value, children);
		}

		static void MergeIntoResolved(MiniYamlNode overrideNode, List<MiniYamlNode> existingNodes, HashSet<string> existingNodeKeys,
			ResolutionContext context, ImmutableDictionary<string, MiniYamlNode.SourceLocation> inherited, HashSet<string> lookups, bool alreadyResolved = false)
		{
			var existingNodeIndex = -1;
			MiniYamlNode existingNode = null;
			if (!existingNodeKeys.Add(overrideNode.Key))
			{
				existingNodeIndex = IndexOfKey(existingNodes, overrideNode.Key);
				existingNode = existingNodes[existingNodeIndex];
			}
			else if (alreadyResolved || overrideNode.Value.Nodes.IsEmpty)
			{
				// An inherited result already has unique keys and no pending directives.
				// A new leaf also has nothing to merge, validate or resolve.
				existingNodes.Add(overrideNode);
				return;
			}

			var value = MergePartial(existingNode?.Value, overrideNode.Value);
			var nodes = ResolveInherits(value, context, inherited, lookups);
			if (!value.Nodes.SequenceEqual(nodes))
				value = value.WithNodes(nodes);

			if (existingNode != null)
				existingNodes[existingNodeIndex] = existingNode.WithValue(value);
			else
				existingNodes.Add(overrideNode.WithValue(value));
		}

		static IReadOnlyCollection<MiniYamlNode> ResolveInherits(
			MiniYaml node, ResolutionContext context, ImmutableDictionary<string, MiniYamlNode.SourceLocation> inherited, HashSet<string> lookups = null)
		{
			if (node.Nodes.Length == 0)
				return node.Nodes;

			var resolved = new List<MiniYamlNode>(node.Nodes.Length);
			var resolvedKeys = new HashSet<string>(node.Nodes.Length);

			foreach (var n in node.Nodes)
			{
				if (n.Key == "Inherits" || n.Key.StartsWith("Inherits@", StringComparison.Ordinal))
				{
					// MAP-RULES-LOAD-01: the names asked for decide whether a stored result may be reused (found or not).
					lookups?.Add(n.Value.Value);
					if (!context.Tree.TryGetValue(n.Value.Value, out var parent))
						throw new YamlException(
							$"{n.Location}: Parent type `{n.Value.Value}` not found");

					try
					{
						inherited = inherited.Add(n.Value.Value, n.Location);
					}
					catch (ArgumentException)
					{
						throw new YamlException(
							$"{n.Location}: Parent type `{n.Value.Value}` was already inherited by this yaml tree at {inherited[n.Value.Value]} (note: may be from a derived tree)");
					}

					foreach (var r in context.ResolveParent(n.Value.Value, parent, inherited, lookups))
						MergeIntoResolved(r, resolved, resolvedKeys, context, inherited, lookups, alreadyResolved: true);
				}
				else if (n.Key.StartsWith('-'))
				{
					var removed = n.Key[1..];
					if (resolved.RemoveAll(r => r.Key == removed) == 0)
						throw new YamlException($"{n.Location}: There are no elements with key `{removed}` to remove");
					resolvedKeys.Remove(removed);
				}
				else
					MergeIntoResolved(n, resolved, resolvedKeys, context, inherited, lookups);
			}

			return resolved;
		}

		/// <summary>
		/// Merges any duplicate keys that are defined within the same set of nodes.
		/// Does not resolve inheritance or node removals.
		/// </summary>
		static IReadOnlyCollection<MiniYamlNode> MergeSelfPartial(IReadOnlyCollection<MiniYamlNode> existingNodes)
		{
			if (existingNodes.Count == 0)
				return existingNodes;

			var keys = new HashSet<string>(existingNodes.Count);
			var ret = new List<MiniYamlNode>(existingNodes.Count);
			foreach (var n in existingNodes)
			{
				if (n.Key == null)
					continue;

				if (keys.Add(n.Key))
					ret.Add(n);
				else
				{
					// Node with the same key has already been added: merge new node over the existing one
					var originalIndex = IndexOfKey(ret, n.Key);
					var original = ret[originalIndex];
					ret[originalIndex] = original.WithValue(MergePartial(original.Value, n.Value));
				}
			}

			return ret;
		}

		static IReadOnlyList<MiniYamlNode> WeakResolveRemovals(IReadOnlyList<MiniYamlNode> nodes)
		{
			if (nodes == null || nodes.Count == 0)
				return nodes;

			List<MiniYamlNode> ret = null;
			for (var i = 0; i < nodes.Count; i++)
			{
				var node = nodes[i];
				if (node.Key == null)
					continue;

				if (node.Key.StartsWith('-'))
				{
					if (ret == null)
					{
						ret ??= new List<MiniYamlNode>(nodes.Count);
						ret.AddRange(nodes.Take(i));
					}

					// Apply the removal node - but "weakly" - don't throw if there is no prior node to remove.
					var removed = node.Key[1..];
					ret.RemoveAll(r => r.Key == removed);
				}
				else
				{
					ret?.Add(node);
				}
			}

			return ret ?? nodes;
		}

		static MiniYaml MergePartial(MiniYaml existingNodes, MiniYaml overrideNodes)
		{
			var resolvedExistingNodes = WeakResolveRemovals(existingNodes?.Nodes);
			var resolvedOverrideNodes = WeakResolveRemovals(overrideNodes?.Nodes);

			lock (ConflictScratchLock)
			{
				try
				{
					// PERF: Reuse ConflictScratch for all conflict checks to avoid allocations.
					resolvedExistingNodes?.IntoDictionaryWithConflictLog(
						n => n.Key, n => n, "MiniYaml.Merge", ConflictScratch, k => k, n => $"{n.Key} (at {n.Location})");
					resolvedOverrideNodes?.IntoDictionaryWithConflictLog(
						n => n.Key, n => n, "MiniYaml.Merge", ConflictScratch, k => k, n => $"{n.Key} (at {n.Location})");
					ConflictScratch.Clear();
				}
				catch (ArgumentException ex)
				{
					throw new YamlException(ex.Message);
				}
			}

			if (existingNodes == null)
				return overrideNodes;

			if (overrideNodes == null)
				return existingNodes;

			return new MiniYaml(overrideNodes.Value ?? existingNodes.Value, MergePartial(existingNodes.Nodes, overrideNodes.Nodes));
		}

		// Fold files in manifest order. Only the first non-empty pair needs to copy and index
		// the left side. Later files can append to that private list without revisiting it.
		static IReadOnlyCollection<MiniYamlNode> MergeSources(IEnumerable<IReadOnlyCollection<MiniYamlNode>> parts)
		{
			List<MiniYamlNode> result = null;
			Dictionary<string, int> positions = null;
			return parts.Aggregate((existing, next) =>
			{
				if (existing.Count == 0)
					return next;
				if (next.Count == 0)
					return existing;

				if (result == null)
				{
					result = new List<MiniYamlNode>(existing.Count + next.Count);
					positions = new Dictionary<string, int>(result.Capacity);
					AppendPartial(existing, result, positions);
				}

				AppendPartial(next, result, positions);
				return result;
			});
		}

		static IReadOnlyCollection<MiniYamlNode> MergePartial(IReadOnlyCollection<MiniYamlNode> existingNodes, IReadOnlyCollection<MiniYamlNode> overrideNodes)
		{
			if (existingNodes.Count == 0)
				return overrideNodes;
			if (overrideNodes.Count == 0)
				return existingNodes;

			var result = new List<MiniYamlNode>(existingNodes.Count + overrideNodes.Count);
			var positions = new Dictionary<string, int>(result.Capacity);
			AppendPartial(existingNodes, result, positions);
			AppendPartial(overrideNodes, result, positions);
			return result;
		}

		static void AppendPartial(IReadOnlyCollection<MiniYamlNode> nodes, List<MiniYamlNode> result, Dictionary<string, int> positions)
		{
			foreach (var node in nodes)
			{
				if (node.Key == null)
					continue;

				// Retain both the old node and the removal. The next occurrence must stay after
				// the removal and become the target for any later overrides.
				if (node.Key.StartsWith('-'))
				{
					positions.Remove(node.Key[1..]);
					result.Add(node);
				}
				else if (positions.TryGetValue(node.Key, out var index))
					result[index] = node.WithValue(MergePartial(result[index].Value, node.Value));
				else
				{
					positions.Add(node.Key, result.Count);
					result.Add(node);
				}
			}
		}

		static int IndexOfKey(List<MiniYamlNode> nodes, string key)
		{
			// PERF: Avoid LINQ.
			for (var i = 0; i < nodes.Count; i++)
				if (nodes[i].Key == key)
					return i;
			return -1;
		}

		public IEnumerable<string> ToLines(string key, string comment = null)
		{
			var hasKey = !string.IsNullOrEmpty(key);
			var hasValue = !string.IsNullOrEmpty(Value);
			var hasComment = comment != null;
			yield return (hasKey ? key + ":" : "")
				+ (hasValue ? " " + Value.Replace("#", "\\#") : "")
				+ (hasComment ? (hasKey || hasValue ? " " : "") + "#" + comment : "");

			if (Nodes != null)
				foreach (var line in Nodes.ToLines())
					yield return "\t" + line;
		}

		public static List<MiniYamlNode> Load(IReadOnlyFileSystem fileSystem, IEnumerable<string> files, MiniYaml mapRules)
		{
			if (mapRules != null && mapRules.Value != null)
			{
				var mapFiles = FieldLoader.GetValue<ImmutableArray<string>>("value", mapRules.Value);
				files = files.Concat(mapFiles);
			}

			var stringPool = new HashSet<string>(); // Reuse common strings in YAML

			// Cache source bytes from the actual mounted filesystem, including map overrides.
			// Re-evaluate manifest order, map additions and inheritance on every load.
			var cache = Game.MenuLoading && (fileSystem is Map || ReferenceEquals(fileSystem, Game.ModData?.DefaultFileSystem))
				? Game.ModData.StartupCache : null;
			var yaml = files.Select(s => cache == null
				? FromStream(fileSystem.Open(s), s, stringPool: stringPool)
				: MiniYamlCache.Load(cache, fileSystem.Open(s), s, stringPool));
			if (mapRules != null && mapRules.Nodes.Length > 0)
				yaml = yaml.Append(mapRules.Nodes);

			return Merge(yaml);
		}
	}

	public sealed class MiniYamlNodeBuilder
	{
		public MiniYamlNode.SourceLocation Location;
		public string Key;
		public MiniYamlBuilder Value;
		public string Comment;

		public MiniYamlNodeBuilder(MiniYamlNode node)
		{
			Location = node.Location;
			Key = node.Key;
			Value = new MiniYamlBuilder(node.Value);
			Comment = node.Comment;
		}

		public MiniYamlNodeBuilder(string k, MiniYamlBuilder v, string c = null)
		{
			Key = k;
			Value = v;
			Comment = c;
		}

		public MiniYamlNodeBuilder(string k, MiniYamlBuilder v, string c, MiniYamlNode.SourceLocation loc)
			: this(k, v, c)
		{
			Location = loc;
		}

		public MiniYamlNodeBuilder(string k, string v, string c = null)
			: this(k, new MiniYamlBuilder(v, null), c) { }

		public MiniYamlNodeBuilder(string k, string v, List<MiniYamlNode> n)
			: this(k, new MiniYamlBuilder(v, n), null) { }

		public MiniYamlNode Build()
		{
			return new MiniYamlNode(Key, Value.Build(), Comment, Location);
		}
	}

	public sealed class MiniYamlBuilder
	{
		public string Value;
		public List<MiniYamlNodeBuilder> Nodes;

		public MiniYamlBuilder(MiniYaml yaml)
		{
			Value = yaml.Value;
			Nodes = yaml.Nodes.Select(n => new MiniYamlNodeBuilder(n)).ToList();
		}

		public MiniYamlBuilder(string value)
			: this(value, null) { }

		public MiniYamlBuilder(string value, List<MiniYamlNode> nodes)
		{
			Value = value;
			Nodes = nodes == null ? [] : nodes.ConvertAll(x => new MiniYamlNodeBuilder(x));
		}

		public MiniYaml Build()
		{
			return new MiniYaml(Value, Nodes.Select(n => n.Build()));
		}

		public IEnumerable<string> ToLines(string key, string comment = null)
		{
			var hasKey = !string.IsNullOrEmpty(key);
			var hasValue = !string.IsNullOrEmpty(Value);
			var hasComment = comment != null;
			yield return (hasKey ? key + ":" : "")
				+ (hasValue ? " " + Value.Replace("#", "\\#") : "")
				+ (hasComment ? (hasKey || hasValue ? " " : "") + "#" + comment : "");

			if (Nodes != null)
				foreach (var line in Nodes.ToLines())
					yield return "\t" + line;
		}

		public MiniYamlNodeBuilder NodeWithKeyOrDefault(string key)
		{
			return Nodes.SingleOrDefault(n => n.Key == key);
		}
	}

	public class YamlException : Exception
	{
		public YamlException(string s)
			: base(s) { }
	}
}
