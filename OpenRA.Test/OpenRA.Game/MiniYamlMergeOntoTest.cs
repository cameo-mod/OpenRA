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

using System.Collections.Generic;
using System.Linq;
using NUnit.Framework;

namespace OpenRA.Test
{
	/// <summary>
	/// MAP-RULES-LOAD-01: MiniYaml.MergeOnto (the mod-only part taken from a prefix) gives what MiniYaml.Merge gives for the same
	/// sources: for a map without rules of its own, and for maps that change world, a parent, add a parent, or break the rules.
	/// </summary>
	[TestFixture]
	sealed class MiniYamlMergeOntoTest
	{
		const string ModA =
@"^Base:
	Health:
		HP: 100
	Armor:
		Type: none
^WorldBase:
	Inherits: ^Base
	Shroud:
World:
	Inherits: ^WorldBase
	Selection:
Player:
	Inherits: ^Base
	Shroud:
		Fog: true
";

		const string ModB =
@"^Base:
	Health:
		HP: 150
World:
	Crates:
		Max: 5
";

		static List<MiniYamlNode> Yaml(string text) => MiniYaml.FromString(text, "").ToList();

		static List<List<MiniYamlNode>> Mod() => [Yaml(ModA), Yaml(ModB)];

		static string Old(List<List<MiniYamlNode>> mod, params string[] map)
		{
			return MiniYaml.Merge(mod.Concat(map.Select(Yaml))).WriteToString();
		}

		static MiniYaml Value(List<MiniYamlNode> nodes, string key) => nodes.First(n => n.Key == key).Value;

		[TestCase(TestName = "MergeOnto: a map without rules of its own gets the mod result and shares the nodes")]
		public void NoCustomRules()
		{
			var prefix = MiniYaml.CreateMergePrefix(Mod());
			var first = MiniYaml.MergeOnto(prefix, []);
			var second = MiniYaml.MergeOnto(prefix, [[]]);

			Assert.That(first.WriteToString(), Is.EqualTo(Old(Mod())));
			Assert.That(second.WriteToString(), Is.EqualTo(Old(Mod())));
			Assert.That(Value(second, "World"), Is.SameAs(Value(first, "World")), "one resolved world node for both maps");
			Assert.That(Value(second, "Player"), Is.SameAs(Value(first, "Player")));
			Assert.That(prefix.KeysResolved, Is.EqualTo(0));
			Assert.That(prefix.KeysReused, Is.EqualTo(8));
		}

		[TestCase(TestName = "MergeOnto: a map that changes world resolves world again and nothing else")]
		public void CustomWorld()
		{
			const string Map =
@"World:
	-Crates:
	LuaScript:
		Scripts: a.lua
";
			var prefix = MiniYaml.CreateMergePrefix(Mod());
			var plain = MiniYaml.MergeOnto(prefix, []);
			var custom = MiniYaml.MergeOnto(prefix, [Yaml(Map)]);

			Assert.That(custom.WriteToString(), Is.EqualTo(Old(Mod(), Map)));
			Assert.That(custom.WriteToString(), Does.Contain("LuaScript").And.Not.Contain("Crates"));
			Assert.That(Value(custom, "Player"), Is.SameAs(Value(plain, "Player")), "player is untouched by this map");
			Assert.That(Value(custom, "World"), Is.Not.SameAs(Value(plain, "World")));
			Assert.That(prefix.KeysResolved, Is.EqualTo(1));

			// The map before it leaves no trace: the next plain map gets the mod result again.
			Assert.That(MiniYaml.MergeOnto(prefix, []).WriteToString(), Is.EqualTo(Old(Mod())));
		}

		[TestCase(TestName = "MergeOnto: changes to a nested parent reach inherited subtrees only on that map")]
		public void NestedParentOverride()
		{
			const string Source =
@"Fields:
	Size: small
	Unused:
Base:
	Group:
		Inherits: Fields
		-Unused:
Child:
	Inherits: Base
";
			const string Map =
@"Fields:
	Size: large
	Added: yes
";

			var prefix = MiniYaml.CreateMergePrefix([Yaml(Source)]);
			var original = Value(MiniYaml.MergeOnto(prefix, []), "Child");
			var changed = Value(MiniYaml.MergeOnto(prefix, [Yaml(Map)]), "Child");
			var group = changed.NodeWithKey("Group").Value;

			Assert.That(group.Nodes.Select(n => n.Key), Is.EqualTo(["Size", "Added"]));
			Assert.That(group.Nodes[0].Value.Value, Is.EqualTo("large"));
			Assert.That(group.Nodes[1].Value.Value, Is.EqualTo("yes"));
			Assert.That(original.NodeWithKey("Group").Value.Nodes.Single().Value.Value, Is.EqualTo("small"));
			Assert.That(Value(MiniYaml.MergeOnto(prefix, []), "Child"), Is.SameAs(original));
		}

		[TestCase(TestName = "MergeOnto: a map that changes a parent resolves every key that inherits it")]
		public void CustomParent()
		{
			const string Map =
@"^Base:
	Health:
		HP: 300
";
			var prefix = MiniYaml.CreateMergePrefix(Mod());
			var custom = MiniYaml.MergeOnto(prefix, [Yaml(Map)]);

			Assert.That(custom.WriteToString(), Is.EqualTo(Old(Mod(), Map)));
			Assert.That(Value(custom, "Player").Nodes.First(n => n.Key == "Health").Value.Nodes[0].Value.Value, Is.EqualTo("300"));
			Assert.That(prefix.KeysResolved, Is.EqualTo(4), "^Base, ^WorldBase, World and Player all read ^Base");
		}

		[TestCase(TestName = "MergeOnto: a map that adds a parent and inherits it, in two sources")]
		public void CustomNewParent()
		{
			const string MapFile =
@"^Extra:
	ExtraTrait:
		Value: 1
";
			const string MapInline =
@"World:
	Inherits@extra: ^Extra
Player:
	Shroud:
		Fog: false
";
			var prefix = MiniYaml.CreateMergePrefix(Mod());
			var custom = MiniYaml.MergeOnto(prefix, [Yaml(MapFile), Yaml(MapInline)]);

			Assert.That(custom.WriteToString(), Is.EqualTo(Old(Mod(), MapFile, MapInline)));
			Assert.That(custom.Select(n => n.Key), Is.EqualTo(MiniYaml.Merge(Mod().Concat(new[] { Yaml(MapFile), Yaml(MapInline) })).Select(n => n.Key)), "same key order");
		}

		[TestCase(TestName = "MergeOnto: a map that breaks the rules fails as Merge fails")]
		public void BrokenMap()
		{
			const string MissingParent =
@"World:
	Inherits@x: ^Missing
";
			const string BadRemoval =
@"Player:
	-Nothing:
";
			var prefix = MiniYaml.CreateMergePrefix(Mod());
			foreach (var map in new[] { MissingParent, BadRemoval })
			{
				Assert.Throws<YamlException>(() => Old(Mod(), map));
				Assert.Throws<YamlException>(() => MiniYaml.MergeOnto(prefix, [Yaml(map)]));
			}

			Assert.That(MiniYaml.MergeOnto(prefix, []).WriteToString(), Is.EqualTo(Old(Mod())), "a failed map leaves the prefix as it was");
		}

		[TestCase(TestName = "MergeOnto: a key that fails for the mod alone sends the caller to Merge, unless the map repairs it")]
		public void BrokenMod()
		{
			const string Broken =
@"^Broken:
	Inherits: ^Later
";
			const string Repair =
@"^Later:
	Late:
";
			List<List<MiniYamlNode>> WithBroken() => [Yaml(ModA), Yaml(ModB), Yaml(Broken)];

			var prefix = MiniYaml.CreateMergePrefix(WithBroken());
			Assert.Throws<YamlException>(() => Old(WithBroken()));
			Assert.That(MiniYaml.MergeOnto(prefix, []), Is.Null, "null = use Merge, which reports the error");
			Assert.That(MiniYaml.MergeOnto(prefix, [Yaml(Repair)]).WriteToString(), Is.EqualTo(Old(WithBroken(), Repair)));
		}

		[Test]
		public void ReusedParentChecksTheCurrentInheritanceChain()
		{
			const string Rules =
@"^Base:
	Health:
^Vehicle:
	Inherits: ^Base
First:
	Inherits: ^Vehicle
Second:
	Inherits@direct: ^Base
	Inherits@viaVehicle: ^Vehicle
";
			var error = Assert.Throws<YamlException>(() => MiniYaml.Merge([MiniYaml.FromString(Rules, "test")]));
			Assert.That(error.Message, Does.Contain("test:4").And.Contain("^Base").And.Contain("test:8"));
		}

		[Test]
		public void NestedParentErrorsUseTheCurrentChainEvenAfterReuse()
		{
			const string Rules =
@"^Root:
	Field: small
^Link:
	Nested:
		Inherits: ^Root
First:
	Inherits: ^Link
Second:
	Inherits@0: ^Root
	Inherits@1: ^Link
";
			var error = Assert.Throws<YamlException>(() => MiniYaml.Merge([MiniYaml.FromString(Rules, "base")]));
			Assert.That(error.Message, Does.Contain("base:5").And.Contain("^Root").And.Contain("base:9"));
		}

		[Test]
		public void TransitiveLookupsSurviveParentReuse()
		{
			const string Rules =
@"^Base:
	Health: 100
^Vehicle:
	Inherits: ^Base
First:
	Inherits: ^Vehicle
Second:
	Inherits: ^Vehicle
";
			var prefix = MiniYaml.CreateMergePrefix([Yaml(Rules)]);
			var before = MiniYaml.MergeOnto(prefix, []);
			var changed = MiniYaml.MergeOnto(prefix, [Yaml("^Base:\n\tHealth: 999\n")]);
			foreach (var name in new[] { "First", "Second" })
			{
				Assert.That(Value(changed, name).Nodes.Single().Value.Value, Is.EqualTo("999"));
				Assert.That(Value(before, name).Nodes.Single().Value.Value, Is.EqualTo("100"));
			}
		}

		[Test]
		public void RemovalSeparatesTwoRunsOfOverrides()
		{
			var layers = new[]
			{
				"World:\n\tOne: 1\n\tTwo: original\n",
				"World:\n\tOne: 2\n",
				"World:\n\t-One:\n",
				"World:\n\tOne: 3\n",
				"World:\n\tOne: 4\n"
			};
			var result = MiniYaml.Merge(layers.Select(Yaml)).Single().Value.Nodes;
			Assert.That(result.Select(n => n.Key), Is.EqualTo(new[] { "Two", "One" }));
			Assert.That(result.Last().Value.Value, Is.EqualTo("4"));
		}

		[TestCase(TestName = "MergeOnto: top-level removals and an empty prefix are left to Merge")]
		public void LeftToMerge()
		{
			Assert.That(MiniYaml.CreateMergePrefix([]), Is.Null);
			Assert.That(MiniYaml.CreateMergePrefix([null]), Is.Null);
			Assert.That(MiniYaml.CreateMergePrefix([Yaml("-^Gone:\n")]), Is.Null);

			var prefix = MiniYaml.CreateMergePrefix(Mod());
			Assert.That(MiniYaml.MergeOnto(prefix, [Yaml("-^Unused:\n")]), Is.Null);
		}
	}
}
