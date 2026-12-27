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

namespace OpenRA
{
	/// <summary>
	/// Shares immutable input nodes between the catalog, default rules and the first shellmap.
	/// The loader owns this object until the map is built. No trait or actor instance is reused.
	/// </summary>
	sealed class StartupRules(StartupCache cache, ImmutableArray<string> files)
	{
		readonly Dictionary<string, MiniYamlNode[]> byContent = [];
		readonly HashSet<string> strings = [];
		MiniYamlNode[][] baseline;
		MiniYaml.MergePrefix prefix;

		MiniYamlNode[] Read(Func<string, Stream> open, string path) =>
			MiniYamlCache.Load(cache, open(path), path, strings, reuse: byContent);

		public MiniYamlNode[][] ReadRules(Func<string, Stream> open) => files.Select(path => Read(open, path)).ToArray();

		public List<MiniYamlNode> Load(Func<string, Stream> open, MiniYaml additional)
		{
			// Reopen via the chosen filesystem every time. A map override, or even a same-size
			// development edit during startup, must not reuse the old resolved tree.
			var rules = ReadRules(open);
			if (additional == null && baseline == null)
			{
				baseline = rules;
				prefix = MiniYaml.CreateMergePrefix(rules);
			}

			var extra = new List<IEnumerable<MiniYamlNode>>();
			if (additional?.Value != null)
				foreach (var path in FieldLoader.GetValue<ImmutableArray<string>>("value", additional.Value))
					extra.Add(Read(open, path));

			if (additional?.Nodes.Length > 0)
				extra.Add(additional.Nodes);

			// Reference identity here means that the source name and entire file content matched.
			// MergeOnto also checks every transitive parent read by each resolved top-level key.
			if (prefix != null && rules.SequenceEqual(baseline) && MiniYaml.MergeOnto(prefix, extra) is { } result)
				return result;

			return MiniYaml.Merge(rules.Concat(extra));
		}
	}
}
