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
using System.IO;
using System.Linq;
using NUnit.Framework;
using OpenRA.FileSystem;
using OpenRA.Traits;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class MapRulesPassTest
	{
		sealed class TestMod : IReadOnlyPackage
		{
			public string Name => "test";
			public IEnumerable<string> Contents => ["mod.yaml"];
			public bool Contains(string filename) => filename == "mod.yaml";
			public Stream GetStream(string filename) => new MemoryStream("Metadata:\nFileSystem:\nLoadScreen:\n"u8.ToArray());
			public IReadOnlyPackage OpenPackage(string filename, OpenRA.FileSystem.FileSystem context) => null;
			public void Dispose() { }
		}

		static ObjectCreator Creator() => new(new Manifest("test", new TestMod()), null);

		static MiniYaml Faction(string name) => new(null, [new MiniYamlNode("InternalName", name)]);

		[Test]
		public void PartialOverrideKeepsOnlyUnchangedSiblings()
		{
			using var creator = Creator();
			var pass = new MapRulesPass();
			var source = MiniYaml.FromString("World:\n\tFaction@one:\n\t\tInternalName: first\n\tFaction@two:\n\t\tInternalName: second\n", "");
			var prefix = MiniYaml.CreateMergePrefix([source]);
			var original = MiniYaml.MergeOnto(prefix, []).Single().Value;
			var changed = MiniYaml.MergeOnto(prefix, [MiniYaml.FromString("World:\n\tFaction@two:\n\t\tInternalName: other\n", "")]).Single().Value;

			var a = pass.Actor(creator, "world", original);
			var b = pass.Actor(creator, "world", changed);
			var first = a.TraitInfos<FactionInfo>().ToArray();
			var second = b.TraitInfos<FactionInfo>().ToArray();
			Assert.That(b, Is.Not.SameAs(a));
			Assert.That(second[0], Is.SameAs(first[0]));
			Assert.That(second[1], Is.Not.SameAs(first[1]));
			Assert.That(first[1].InternalName, Is.EqualTo("second"));
			Assert.That(second[1].InternalName, Is.EqualTo("other"));
			Assert.That(second.Select(t => t.InstanceName), Is.EqualTo(new[] { "one", "two" }));
			Assert.That(pass.Actor(creator, "world", original), Is.SameAs(a));
		}

		[Test]
		public void KeysAndNodeIdentityMatterEvenForTheSameValue()
		{
			using var creator = Creator();
			var pass = new MapRulesPass();
			var value = Faction("same");
			FactionInfo Load(string key) =>
				pass.Actor(creator, "world", new MiniYaml(null, [new MiniYamlNode(key, value)])).TraitInfo<FactionInfo>();

			var first = Load("Faction@one");
			var second = Load("Faction@two");
			Assert.That(first.InstanceName, Is.EqualTo("one"));
			Assert.That(second.InstanceName, Is.EqualTo("two"));
			Assert.That(Load("Faction@one"), Is.Not.SameAs(first));
		}

		[Test]
		public void PreviewScopeDoesNotReachAnotherRoleScanOrNormalRules()
		{
			using var creator = Creator();
			var pass = new MapRulesPass();
			var node = new MiniYaml(null, [new MiniYamlNode("Faction", Faction("common"))]);
			var preview = pass.Actor(creator, "world", node).TraitInfo<FactionInfo>();
			var player = pass.Actor(creator, "player", node);
			Assert.That(player.Name, Is.EqualTo("player"));
			Assert.That(player.TraitInfo<FactionInfo>(), Is.Not.SameAs(preview));
			Assert.That(new MapRulesPass().Actor(creator, "world", node).TraitInfo<FactionInfo>(), Is.Not.SameAs(preview));
			Assert.That(new ActorInfo(creator, "world", node).TraitInfo<FactionInfo>(), Is.Not.SameAs(preview));
		}

		[Test]
		public void LobbyCallbacksBelongToTheirActor()
		{
			using var creator = Creator();
			var pass = new MapRulesPass();
			var shroud = new MiniYamlNode("Shroud", new MiniYaml(null, []));
			var a = pass.Actor(creator, "player", new MiniYaml(null, [shroud]));
			var b = pass.Actor(creator, "player", new MiniYaml(null, [shroud, new MiniYamlNode("DebugPauseState", new MiniYaml(null, []))]));
			Assert.That(b.TraitInfo<ShroudInfo>(), Is.Not.SameAs(a.TraitInfo<ShroudInfo>()));
		}

		[Test]
		public void InvalidMapStillFailsAndDoesNotPoisonNextPreview()
		{
			using var creator = Creator();
			var pass = new MapRulesPass();
			var common = new MiniYamlNode("Faction@one", Faction("one"));
			var bad = new MiniYaml(null, [common, new MiniYamlNode("Faction@two", "invalid")]);
			Assert.Throws<YamlException>(() => pass.Actor(creator, "world", bad));
			Assert.Throws<YamlException>(() => pass.Actor(creator, "world", bad));

			var valid = pass.Actor(creator, "world", new MiniYaml(null, [common]));
			Assert.That(valid.TraitInfo<FactionInfo>().InternalName, Is.EqualTo("one"));
		}
	}
}
