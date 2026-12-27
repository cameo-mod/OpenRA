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
using System.IO;
using System.Linq;
using System.Text;
using NUnit.Framework;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class MiniYamlCacheTest
	{
		[Test]
		public void StartupRulesRecheckMountedSourcesAndInheritedMapDependencies()
		{
			var directory = CreateCacheDirectory();
			try
			{
				using var cache = new StartupCache(directory, 16);
				var sources = new Dictionary<string, string>
				{
					{ "base", "^Root:\n    Range: 5\n^Child:\n    Inherits: ^Root\n" },
					{ "units", "Artillery:\n    Inherits: ^Child\nScout:\n    Range: 2\n" },
					{ "overlay", "^Root:\n    Range: 7\n" }
				};
				Stream Open(string name) => new MemoryStream(Encoding.UTF8.GetBytes(sources[name]));
				var loader = new StartupRules(cache, ["base", "units"]);
				var catalog = loader.ReadRules(Open);
				var defaults = loader.Load(Open, null);
				Assert.That(cache.Misses, Is.EqualTo(2));
				Assert.That(cache.Hits, Is.Zero, "Use the already parsed nodes from the catalog.");
				Assert.That(loader.ReadRules(Open)[1], Is.SameAs(catalog[1]));

				var overlay = new MiniYaml("overlay");
				var changed = loader.Load(Open, overlay);
				Assert.That(changed.Last().Value, Is.SameAs(defaults.Last().Value), "Unrelated actor is reusable.");
				Assert.That(changed.Single(n => n.Key == "Artillery").Value.Nodes.Single().Value.Value, Is.EqualTo("7"));
				Assert.That(defaults.Single(n => n.Key == "Artillery").Value.Nodes.Single().Value.Value, Is.EqualTo("5"));

				// A map can also supply a replacement for one of the original files.
				sources["base"] = sources["base"].Replace("Range: 5", "Range: 8", StringComparison.Ordinal);
				var replacement = loader.Load(Open, new MiniYaml(null));
				Assert.That(replacement.Single(n => n.Key == "Artillery").Value.Nodes.Single().Value.Value, Is.EqualTo("8"));
				Assert.That(loader.ReadRules(Open)[1], Is.SameAs(catalog[1]));

				sources["base"] = "^Root:\n    Inherits: ^Missing\n";
				Assert.Throws<YamlException>(() => loader.Load(Open, overlay));
			}
			finally
			{
				DeleteCacheDirectory(directory);
			}
		}

		[Test]
		public void CachedParseMatchesMiniYamlAndReusesTheStringPool()
		{
			const string yaml = "Root:\n    Same: Shared\n    Nested:\n        Same: Shared\nSecond: Shared # trailing comment\n";
			const string name = "rules/test.yaml";
			var source = Encoding.UTF8.GetBytes(yaml);
			var directory = CreateCacheDirectory();
			try
			{
				using var cache = new StartupCache(directory, 64);
				var expectedPool = new HashSet<string>();
				var expectedStream = new TrackingStream(source);
				var expected = MiniYaml.FromStream(expectedStream, name, stringPool: expectedPool).ToArray();
				Assert.That(expectedStream.WasDisposed, Is.True);

				var actualPool = new HashSet<string>();
				var actualStream = new TrackingStream(source);
				var actual = MiniYamlCache.Load(cache, actualStream, name, actualPool);
				AssertTreeEqual(expected, actual);
				Assert.That(actualStream.WasDisposed, Is.True);

				var shared = new string("Shared".ToCharArray());
				var hitPool = new HashSet<string> { shared };
				var hitStream = new TrackingStream(source);
				var cached = MiniYamlCache.Load(cache, hitStream, name, hitPool);
				AssertTreeEqual(expected, cached);
				Assert.That(hitStream.WasDisposed, Is.True);
				Assert.That(cached[0].Value.Nodes[0].Value.Value, Is.SameAs(shared));
				Assert.That(cached[0].Value.Nodes[0].Key, Is.SameAs(cached[0].Value.Nodes[1].Value.Nodes[0].Key));
				Assert.That(cache.Hits, Is.EqualTo(1));
			}
			finally
			{
				DeleteCacheDirectory(directory);
			}
		}

		[Test]
		public void ChangedSourceBytesInvalidateTheCachedParse()
		{
			const string name = "rules/test.yaml";
			var firstSource = Encoding.UTF8.GetBytes("Value: first\n");
			var changedSource = Encoding.UTF8.GetBytes("Value: other\n");
			var directory = CreateCacheDirectory();
			try
			{
				using var cache = new StartupCache(directory, 64);
				var first = MiniYamlCache.Load(cache, new MemoryStream(firstSource), name, null);
				var changed = MiniYamlCache.Load(cache, new MemoryStream(changedSource), name, null);

				Assert.That(first.Single().Value.Value, Is.EqualTo("first"));
				Assert.That(changed.Single().Value.Value, Is.EqualTo("other"));
				Assert.That(cache.Misses, Is.EqualTo(2));
			}
			finally
			{
				DeleteCacheDirectory(directory);
			}
		}

		[Test]
		public void CodecPreservesNullAndEmptyYamlFields()
		{
			const string name = "synthetic";
			var source = new[]
			{
				new MiniYamlNode(null, new MiniYaml(null, [
					new MiniYamlNode("", new MiniYaml("", []), "", new MiniYamlNode.SourceLocation(name, 2))
				]), null, new MiniYamlNode.SourceLocation(name, 1))
			};

			Assert.That(MiniYamlCache.TrySerialize(source, out var payload), Is.True);
			Assert.That(MiniYamlCache.TryDeserialize(payload, name, new HashSet<string>(), out var decoded), Is.True);
			Assert.That(decoded[0].Key, Is.Null);
			Assert.That(decoded[0].Value.Value, Is.Null);
			Assert.That(decoded[0].Comment, Is.Null);
			Assert.That(decoded[0].Value.Nodes[0].Key, Is.EqualTo(string.Empty));
			Assert.That(decoded[0].Value.Nodes[0].Value.Value, Is.EqualTo(string.Empty));
			Assert.That(decoded[0].Value.Nodes[0].Comment, Is.EqualTo(string.Empty));
			Assert.That(decoded[0].Location.Line, Is.EqualTo(1));
			Assert.That(decoded[0].Value.Nodes[0].Location.Line, Is.EqualTo(2));
		}

		[Test]
		public void InvalidPayloadFallsBackToParsingTheSource()
		{
			const string name = "rules/test.yaml";
			var source = Encoding.UTF8.GetBytes("Value: from source\n");
			var directory = CreateCacheDirectory();
			try
			{
				using var cache = new StartupCache(directory, 64);
				cache.Write(MiniYamlCache.CacheKey(name, source), [0x4D, 0x59, 0x43]);

				var parsed = MiniYamlCache.Load(cache, new MemoryStream(source), name, null);
				Assert.That(parsed.Single().Value.Value, Is.EqualTo("from source"));

				var cached = MiniYamlCache.Load(cache, new MemoryStream(source), name, null);
				Assert.That(cached.Single().Value.Value, Is.EqualTo("from source"));
				Assert.That(MiniYamlCache.TryDeserialize([0x4D, 0x59, 0x43], name, null, out _), Is.False);
			}
			finally
			{
				DeleteCacheDirectory(directory);
			}
		}

		static void AssertTreeEqual(IReadOnlyList<MiniYamlNode> expected, IReadOnlyList<MiniYamlNode> actual)
		{
			Assert.That(actual.Count, Is.EqualTo(expected.Count));
			for (var i = 0; i < expected.Count; i++)
			{
				Assert.That(actual[i].Key, Is.EqualTo(expected[i].Key));
				Assert.That(actual[i].Value.Value, Is.EqualTo(expected[i].Value.Value));
				Assert.That(actual[i].Comment, Is.EqualTo(expected[i].Comment));
				Assert.That(actual[i].Location.Name, Is.EqualTo(expected[i].Location.Name));
				Assert.That(actual[i].Location.Line, Is.EqualTo(expected[i].Location.Line));
				AssertTreeEqual(expected[i].Value.Nodes, actual[i].Value.Nodes);
			}
		}

		static string CreateCacheDirectory()
		{
			var directory = Path.Combine(Path.GetTempPath(), "OpenRA-MiniYamlCacheTest-" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(directory);
			return directory;
		}

		static void DeleteCacheDirectory(string directory)
		{
			if (Directory.Exists(directory))
				Directory.Delete(directory, true);
		}

		[TestCase(true)]
		[TestCase(false)]
		public void OversizedAndNonSeekableSourcesUseTheParser(bool seekable)
		{
			var directory = CreateCacheDirectory();
			try
			{
				using var cache = new StartupCache(directory, 64);
				using var source = new StreamingSource(seekable);
				var nodes = MiniYamlCache.Load(cache, source, "rules.yaml", null);
				Assert.That(nodes.Single().Value.Value, Is.EqualTo("valid"));
				Assert.That(cache.Hits + cache.Misses, Is.Zero);
				Assert.That(cache.Size, Is.Zero);
			}
			finally
			{
				DeleteCacheDirectory(directory);
			}
		}

		sealed class StreamingSource(bool seekable) : MemoryStream(Encoding.UTF8.GetBytes("Key: valid\n"))
		{
			public override bool CanSeek => seekable;
			public override long Length => seekable ? 1L << 32 : throw new NotSupportedException();
		}

		sealed class TrackingStream(byte[] source) : MemoryStream(source)
		{
			public bool WasDisposed { get; private set; }

			protected override void Dispose(bool disposing)
			{
				WasDisposed = true;
				base.Dispose(disposing);
			}
		}
	}
}
