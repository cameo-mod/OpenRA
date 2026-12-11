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
using System.Numerics;
using System.Threading;
using NUnit.Framework;
using OpenRA.FileSystem;
using OpenRA.Graphics;
using OpenRA.Primitives;

namespace OpenRA.Test
{
	// SPRITE-POOL-KEY-01 part A: the cross-map pool is keyed on where a file really comes from, never on its bare name.
	[TestFixture]
	sealed class SpriteCachePoolTest
	{
		static readonly MiniYamlNode.SourceLocation Location = new("test", 1);

		sealed class FakePackage : IReadOnlyPackage
		{
			readonly Dictionary<string, byte[]> files = new(StringComparer.Ordinal);
			int reads;

			public FakePackage(string name) { Name = name; }

			public string Name { get; }
			public IEnumerable<string> Contents => files.Keys;
			public int Reads => reads;

			public FakePackage With(string filename, params byte[] bytes)
			{
				files[filename] = bytes;
				return this;
			}

			public Stream GetStream(string filename)
			{
				if (!files.TryGetValue(filename, out var bytes))
					return null;

				Interlocked.Increment(ref reads);
				return new MemoryStream(bytes);
			}

			public bool Contains(string filename) { return files.ContainsKey(filename); }
			public IReadOnlyPackage OpenPackage(string filename, OpenRA.FileSystem.FileSystem context) { return null; }
			public void Dispose() { }
		}

		// Indexed answers TryGetPackageContaining (the file index); Unindexed is reachable only through TryOpen.
		sealed class FakeFileSystem : IReadOnlyFileSystem
		{
			public readonly FakePackage Indexed = new("mod");
			public readonly FakePackage Unindexed = new("loose");

			public Stream Open(string filename)
			{
				return TryOpen(filename, out var s) ? s : throw new FileNotFoundException(filename);
			}

			public bool TryGetPackageContaining(string path, out IReadOnlyPackage package, out string filename)
			{
				package = Indexed.Contains(path) ? Indexed : null;
				filename = package != null ? path : null;
				return package != null;
			}

			public bool TryOpen(string filename, out Stream s)
			{
				s = Indexed.GetStream(filename) ?? Unindexed.GetStream(filename);
				return s != null;
			}

			public bool Exists(string filename) { return Indexed.Contains(filename) || Unindexed.Contains(filename); }
			public bool IsExternalFile(string filename) { return false; }
		}

		sealed class FakeFrame : ISpriteFrame
		{
			public FakeFrame(byte value) { Data = [value]; }

			public SpriteFrameType Type => SpriteFrameType.Indexed8;
			public Size Size => new(1, 1);
			public Size FrameSize => new(1, 1);
			public Vector2 Offset => Vector2.Zero;
			public byte[] Data { get; }
			public bool DisableExportPadding => false;
		}

		// One 1x1 frame whose pixel is the file's first byte.
		sealed class FakeLoader : ISpriteLoader
		{
			public bool TryParseSprite(Stream s, string filename, out ISpriteFrame[] frames, out TypeDictionary metadata)
			{
				metadata = null;
				frames = [new FakeFrame((byte)s.ReadByte())];
				return true;
			}
		}

		static SpriteCache Cache(SpriteCachePool pool, FakeFileSystem fs, FakePackage overlay)
		{
			return new SpriteCache(fs, [new FakeLoader()], 64, 64, pool, overlay: overlay);
		}

		static Sprite Load(SpriteCachePool pool, FakeFileSystem fs, FakePackage overlay, string filename, object cacheKey = null)
		{
			using (var cache = Cache(pool, fs, overlay))
			{
				var token = cache.ReserveSprites(filename, default, Location, cacheKey: cacheKey);
				cache.LoadReservations(null);
				return cache.ResolveSprites(token)[0];
			}
		}

		[TestCase(TestName = "A map file that shadows a mod file is decoded from the map and gets its own pool entry")]
		public void OverlayShadowsModFile()
		{
			using (var pool = new SpriteCachePool(64, 64))
			{
				var fs = new FakeFileSystem();
				fs.Indexed.With("a.shp", 1);
				var map = new FakePackage("map").With("a.shp", 2);

				var fromMap = Load(pool, fs, map, "a.shp");
				Assert.That(map.Reads, Is.EqualTo(2), "one read for the content hash, one for the decode");
				Assert.That(fs.Indexed.Reads, Is.Zero, "the mod file must not be read while the map shadows it");

				var fromMod = Load(pool, fs, null, "a.shp");
				Assert.That(fs.Indexed.Reads, Is.EqualTo(1));
				Assert.That(fromMod, Is.Not.SameAs(fromMap), "a later load without the map must not get the map's sprite");

				var fromModAgain = Load(pool, fs, null, "a.shp");
				Assert.That(fromModAgain, Is.SameAs(fromMod), "pool hit");
				Assert.That(fs.Indexed.Reads, Is.EqualTo(1), "a pool hit does not open the file");

				// The same map loaded again is a new package instance with the same bytes.
				var mapAgain = new FakePackage("map").With("a.shp", 2);
				Assert.That(Load(pool, fs, mapAgain, "a.shp"), Is.SameAs(fromMap), "same content is a pool hit");
				Assert.That(mapAgain.Reads, Is.EqualTo(1), "read once for the hash, not decoded again");
			}
		}

		[TestCase(TestName = "Two maps with a map-only file of the same name and different bytes never share a sprite")]
		public void MapOnlyFilesWithTheSameName()
		{
			using (var pool = new SpriteCachePool(64, 64))
			{
				var fs = new FakeFileSystem();
				var first = Load(pool, fs, new FakePackage("map1").With("m.shp", 1), "m.shp");
				var second = Load(pool, fs, new FakePackage("map2").With("m.shp", 2), "m.shp");

				Assert.That(second, Is.Not.SameAs(first));
				Assert.That(pool.FrameCounts, Has.Count.EqualTo(2));
				Assert.That(pool.ResolvedSprites, Has.Count.EqualTo(2));
			}
		}

		[TestCase(TestName = "A file with no source identity never enters the pool")]
		public void FileWithoutIdentityBypassesThePool()
		{
			using (var pool = new SpriteCachePool(64, 64))
			{
				var fs = new FakeFileSystem();
				fs.Unindexed.With("u.shp", 1);

				Assert.That(Load(pool, fs, null, "u.shp"), Is.Not.Null, "the token is still resolved");
				Assert.That(pool.ResolvedSprites, Is.Empty);
				Assert.That(pool.FrameCounts, Is.Empty);

				Load(pool, fs, null, "u.shp");
				Assert.That(fs.Unindexed.Reads, Is.EqualTo(2), "read again on the next load: never a pool hit");
			}
		}

		[TestCase(TestName = "A reservation with an UnpooledSpriteKey never reads or writes the pool")]
		public void UnpooledKeyBypassesThePool()
		{
			using (var pool = new SpriteCachePool(64, 64))
			{
				var fs = new FakeFileSystem();
				fs.Indexed.With("a.shp", 1);

				var first = Load(pool, fs, null, "a.shp", new UnpooledSpriteKey("mask.shp"));
				var second = Load(pool, fs, null, "a.shp", new UnpooledSpriteKey("mask.shp"));

				Assert.That(pool.ResolvedSprites, Is.Empty);
				Assert.That(second, Is.Not.SameAs(first));
				Assert.That(fs.Indexed.Reads, Is.EqualTo(2));
			}
		}

		[TestCase(TestName = "SourceIdOf gives a stable identity, or an unpooled key when there is none")]
		public void SourceIdOfValues()
		{
			using (var pool = new SpriteCachePool(64, 64))
			{
				var fs = new FakeFileSystem();
				fs.Indexed.With("a.shp", 1);
				fs.Unindexed.With("u.shp", 1);

				using (var one = Cache(pool, fs, null))
				using (var two = Cache(pool, fs, null))
				using (var mapA = Cache(pool, fs, new FakePackage("map").With("a.shp", 2)))
				using (var mapB = Cache(pool, fs, new FakePackage("map").With("a.shp", 3)))
				using (var mapA2 = Cache(pool, fs, new FakePackage("map").With("a.shp", 2)))
				using (var noPool = Cache(null, fs, null))
				{
					Assert.That(one.SourceIdOf("a.shp"), Is.InstanceOf<SpriteSourceId>());
					Assert.That(two.SourceIdOf("a.shp"), Is.EqualTo(one.SourceIdOf("a.shp")), "same mod package and name");
					Assert.That(mapA.SourceIdOf("a.shp"), Is.Not.EqualTo(one.SourceIdOf("a.shp")), "the map's file is another source");
					Assert.That(mapB.SourceIdOf("a.shp"), Is.Not.EqualTo(mapA.SourceIdOf("a.shp")), "different bytes");
					Assert.That(mapA2.SourceIdOf("a.shp"), Is.EqualTo(mapA.SourceIdOf("a.shp")), "same bytes in a new package instance");
					Assert.That(one.SourceIdOf("u.shp"), Is.InstanceOf<UnpooledSpriteKey>());
					Assert.That(one.SourceIdOf("u.shp"), Is.EqualTo(two.SourceIdOf("u.shp")), "still deduplicates inside one load");
					Assert.That(noPool.SourceIdOf("a.shp"), Is.EqualTo("a.shp"), "without a pool the name is enough");
				}
			}
		}

		[TestCase(TestName = "Without a pool the map file still wins over the mod file")]
		public void OverlayWinsWithoutAPool()
		{
			var fs = new FakeFileSystem();
			fs.Indexed.With("a.shp", 1);
			var map = new FakePackage("map").With("a.shp", 2);

			Assert.That(Load(null, fs, map, "a.shp"), Is.Not.Null);
			Assert.That(map.Reads, Is.EqualTo(1), "decoded from the map, no hash without a pool");
			Assert.That(fs.Indexed.Reads, Is.Zero);
		}
	}
}
