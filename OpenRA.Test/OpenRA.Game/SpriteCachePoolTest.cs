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
using System.Numerics;
using System.Threading;
using NUnit.Framework;
using OpenRA.FileSystem;
using OpenRA.Graphics;
using OpenRA.Primitives;

namespace OpenRA.Test
{
	// SPRITE-POOL-KEY-01 part A: the cross-map pool is keyed on where a file really comes from, never on its bare name.
	// Part B: a map load may drop the sessions (groups of sheets) that the last two loads did not use, to meet a byte budget.
	[TestFixture]
	sealed class SpriteCachePoolTest
	{
		// Every load that packs something opens one new 64x64 indexed sheet.
		const long SheetBytes = 64 * 64 * 4;

		static readonly MiniYamlNode.SourceLocation Location = new("test", 1);

		[OneTimeSetUp]
		public static void AddPerfChannel()
		{
			// LoadReservations writes to the "perf" channel, which the test host never adds (the CheckYaml.cs:71 pattern).
			Log.AddChannel("perf", null);
		}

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
			public FakeFrame(byte value, int height = 1) { Data = Enumerable.Repeat(value, height).ToArray(); }

			public SpriteFrameType Type => SpriteFrameType.Indexed8;
			public Size Size => new(1, Data.Length);
			public Size FrameSize => Size;
			public Vector2 Offset => Vector2.Zero;
			public byte[] Data { get; }
			public bool DisableExportPadding => false;
		}

		// One frame per byte. The taller final wave exposes stale entries in a reused sort buffer.
		sealed class FakeLoader : ISpriteLoader
		{
			public bool TryParseSprite(Stream s, string filename, out ISpriteFrame[] frames, out TypeDictionary metadata)
			{
				metadata = null;
				var height = filename == "tall.shp" ? 2 : 1;
				frames = s.ReadAllBytes().Select(b => (ISpriteFrame)new FakeFrame(b, height)).ToArray();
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

		// One load of several files (all frames of each). Returns the sprites of each file, in the order given.
		static Sprite[][] LoadFiles(SpriteCachePool pool, FakeFileSystem fs, bool mapLoad, params string[] filenames)
		{
			using (var cache = Cache(pool, fs, null))
			{
				var tokens = filenames.Select(f => cache.ReserveSprites(f, default, Location)).ToArray();
				cache.LoadReservations(null, mapLoad);
				return tokens.Select(cache.ResolveSprites).ToArray();
			}
		}

		[Test]
		public void ShellmapOnlyOpensRequestedFilesAndSharesTheirFrames()
		{
			var fs = new FakeFileSystem();
			fs.Indexed.With("shared.shp", 10, 20, 30).With("unused.shp", 8);
			fs.Unindexed.With("loose.shp", 5);
			using var cache = Cache(null, fs, null);
			var first = cache.ReserveSprites("shared.shp", [0, 2], Location);
			var second = cache.ReserveSprites("shared.shp", [1, 2], Location);
			var loose = cache.ReserveSprites("loose.shp", default, Location);
			cache.ReserveSprites("unused.shp", default, Location);
			cache.DeferShellmapSprites(null);

			Assert.That(fs.Indexed.Reads, Is.Zero);
			Assert.That(cache.SheetBuilders.Values.SelectMany(builder => builder.AllSheets), Is.Empty);
			var b = cache.ResolveSprites(second);
			var a = cache.ResolveSprites(first);
			Assert.That(fs.Indexed.Reads, Is.EqualTo(1));
			Assert.That(fs.Unindexed.Reads, Is.Zero);
			Assert.That(a[1], Is.Null);
			Assert.That(b[0], Is.Null);
			Assert.That(a[2], Is.SameAs(b[2]));
			Assert.That(cache.ResolveSprites(loose)[0].Sheet, Is.SameAs(a[0].Sheet));
			Assert.That(fs.Unindexed.Reads, Is.EqualTo(1));
			Assert.That(fs.Indexed.Reads, Is.EqualTo(1));
			Assert.Throws<InvalidOperationException>(() => cache.ResolveSprites(first));
			Assert.Throws<InvalidOperationException>(() => cache.LoadReservations(null));
		}

		[Test]
		public void DeferredShellmapPreservesOverridesAndAdjustedFrames()
		{
			var fs = new FakeFileSystem();
			fs.Indexed.With("shared.shp", 1);
			var map = new FakePackage("map").With("shared.shp", 2, 3);
			using var cache = Cache(null, fs, map);
			var normal = cache.ReserveSprites("shared.shp", default, Location);
			var remapped = cache.ReserveSprites("shared.shp", [1, 0], Location, (frame, index, count) =>
				new FakeFrame(42, frame.Data[0] + index + count));
			cache.DeferShellmapSprites(null);
			var adjusted = cache.ResolveSprites(remapped);
			Assert.That(adjusted[1].Bounds.Height, Is.EqualTo(5));
			Assert.That(adjusted[0].Bounds.Height, Is.EqualTo(5));
			Assert.That(cache.ResolveSprites(normal)[0].Bounds.Height, Is.EqualTo(1));
			Assert.That(fs.Indexed.Reads, Is.Zero);
			Assert.That(map.Reads, Is.EqualTo(1));
		}

		[TestCase(true, false)]
		[TestCase(false, false)]
		[TestCase(false, true)]
		public void AdjustmentsRespectSelectionOrderAndMaskSource(bool deferred, bool unindexed)
		{
			static ISpriteFrame ApplyMask(ISpriteFrame frame, int index, int total)
				=> new FakeFrame(1, index + 1);

			var fs = new FakeFileSystem();
			fs.Indexed.With("art.shp", 1, 2);
			(unindexed ? fs.Unindexed : fs.Indexed).With("mask.shp", 1, 2);
			using var pool = deferred ? null : new SpriteCachePool(64, 64);

			(Sprite Forward, Sprite Reverse) LoadPair()
			{
				using var cache = Cache(pool, fs, null);
				var key = cache.SourceIdOf("mask.shp");
				var forward = cache.ReserveSprites("art.shp", [0, 1], Location, ApplyMask, cacheKey: key);
				var reverse = cache.ReserveSprites("art.shp", [1, 0], Location, ApplyMask, cacheKey: key);
				var same = cache.ReserveSprites("art.shp", [1, 0], Location, ApplyMask, cacheKey: key);
				if (deferred)
					cache.DeferShellmapSprites(null);
				else
					cache.LoadReservations(null);

				var b = cache.ResolveSprites(reverse)[0];
				var a = cache.ResolveSprites(forward)[0];
				Assert.That(a.Bounds.Height, Is.EqualTo(1));
				Assert.That(b.Bounds.Height, Is.EqualTo(2));
				Assert.That(cache.ResolveSprites(same)[0], Is.SameAs(b));
				return (a, b);
			}

			var first = LoadPair();
			if (deferred)
				return;

			var second = LoadPair();
			Assert.That(ReferenceEquals(first.Forward, second.Forward), Is.EqualTo(!unindexed));
			Assert.That(ReferenceEquals(first.Reverse, second.Reverse), Is.EqualTo(!unindexed));
		}

		[Test]
		public void DeferredShellmapDoesNotMutateTheGamePool()
		{
			var fs = new FakeFileSystem();
			fs.Indexed.With("a.shp", 1);
			using var pool = new SpriteCachePool(64, 64);
			using var shared = Cache(pool, fs, null);
			Assert.Throws<InvalidOperationException>(() => shared.DeferShellmapSprites(null));
			using var menu = Cache(null, fs, null);
			var token = menu.ReserveSprites("a.shp", default, Location);
			var missing = menu.ReserveSprites("missing.shp", default, Location);
			menu.DeferShellmapSprites(null);
			var sprite = menu.ResolveSprites(token)[0];
			Assert.That(pool.LoadCounter, Is.Zero);
			Assert.That(pool.ResidentBytes, Is.Zero);
			Assert.Throws<FileNotFoundException>(() => menu.ResolveSprites(missing));
			menu.Dispose();
			Assert.That(menu.SheetBuilders[SheetType.Indexed].Current, Is.Null);
			Assert.That(Load(pool, fs, null, "a.shp").Sheet, Is.Not.SameAs(sprite.Sheet));
			Assert.That(fs.Indexed.Reads, Is.EqualTo(2));
		}

		[TestCase(true)]
		[TestCase(false)]
		public void PacksByHeightThenReservationOrder(bool pooled)
		{
			static ISpriteFrame VaryHeight(ISpriteFrame frame, int index, int total)
			{
				return new FakeFrame(frame.Data[0], frame.Data[0]);
			}

			var fs = new FakeFileSystem();
			fs.Indexed.With("sizes.shp", 3, 1, 1, 2);
			using var pool = pooled ? new SpriteCachePool(64, 64) : null;
			using var cache = Cache(pool, fs, null);
			var first = cache.ReserveSprites("sizes.shp", default, Location, VaryHeight);
			var duplicate = cache.ReserveSprites("sizes.shp", default, Location, VaryHeight);
			var other = cache.ReserveSprites("sizes.shp", default, Location, VaryHeight, premultiplied: true);
			cache.LoadReservations(null);
			var sprites = cache.ResolveSprites(first);
			var again = cache.ResolveSprites(duplicate);
			var separate = cache.ResolveSprites(other);
			Assert.That(sprites[1].Bounds.Left, Is.LessThan(sprites[2].Bounds.Left));
			Assert.That(sprites[2].Bounds.Left, Is.LessThan(sprites[3].Bounds.Left));
			Assert.That(sprites[3].Bounds.Left, Is.LessThan(sprites[0].Bounds.Left));
			for (var i = 0; i < sprites.Length; i++)
			{
				Assert.That(again[i], Is.SameAs(sprites[i]));
				Assert.That(separate[i], Is.Not.SameAs(sprites[i]));
			}

			Assert.Throws<InvalidOperationException>(() => cache.ResolveSprites(first));
		}

		[TestCase(true)]
		[TestCase(false)]
		public void ShortFinalWaveOnlyPacksItsOwnFrames(bool pooled)
		{
			var fs = new FakeFileSystem();
			var names = Enumerable.Range(0, 256).Select(i => $"{i}.shp").Append("tall.shp").ToArray();
			foreach (var name in names)
				fs.Indexed.With(name, 1);

			using var pool = pooled ? new SpriteCachePool(64, 64) : null;
			var sprites = LoadFiles(pool, fs, false, names).Select(frames => frames.Single()).ToArray();
			Assert.That(sprites, Has.None.Null);
			Assert.That(sprites[^1].Bounds.Height, Is.EqualTo(2));
			Assert.That(sprites.Distinct().Count(), Is.EqualTo(names.Length));
			Assert.That(fs.Indexed.Reads, Is.EqualTo(names.Length));
		}

		// One load of some frames of one file. Entries of frames that were not reserved are null.
		static Sprite[] LoadFrames(SpriteCachePool pool, FakeFileSystem fs, bool mapLoad, string filename, params int[] frames)
		{
			using (var cache = Cache(pool, fs, null))
			{
				var token = cache.ReserveSprites(filename, ImmutableArray.Create(frames), Location);
				cache.LoadReservations(null, mapLoad);
				return cache.ResolveSprites(token);
			}
		}

		static HashSet<Sheet> LiveSheets(SpriteCachePool pool)
		{
			return pool.SheetBuilders.Values.SelectMany(sb => sb.AllSheets).ToHashSet();
		}

		static FakeFileSystem FourFiles()
		{
			var fs = new FakeFileSystem();
			fs.Indexed.With("a.shp", 1).With("b.shp", 2).With("c.shp", 3).With("d.shp", 4);
			return fs;
		}

		[Test]
		public void AtlasCapacityCountsAllFourIndexedChannelsOncePerSheet()
		{
			using var pool = new SpriteCachePool(8, 4, bgraSheetMargin: 0, indexedSheetMargin: 0);
			pool.BeginLoad();
			var indexed = pool.GetOrCreateSheetBuilder(SheetType.Indexed);
			var color = pool.GetOrCreateSheetBuilder(SheetType.BGRA);
			var size = new Size(4, 4);
			var first = indexed.Allocate(size);
			pool.NoteUsed(first);
			var bytes = first.Sheet.GetData().LongLength;
			Assert.That(pool.ResidentBytes, Is.EqualTo(bytes));

			for (var i = 1; i < 4; i++)
			{
				var channel = indexed.Allocate(size);
				Assert.That(channel.Sheet, Is.SameAs(first.Sheet));
				Assert.That((int)channel.Channel, Is.EqualTo(i));
				pool.NoteUsed(channel);
				Assert.That(pool.ResidentBytes, Is.EqualTo(bytes));
			}

			var next = indexed.Allocate(size);
			Assert.That(next.Sheet, Is.Not.SameAs(first.Sheet));
			pool.NoteUsed(next);
			Assert.That(pool.ResidentBytes, Is.EqualTo(2 * bytes));

			var bgra = color.Allocate(size);
			pool.NoteUsed(bgra);
			pool.NoteUsed(first);
			Assert.That(pool.ResidentBytes, Is.EqualTo(2 * bytes + bgra.Sheet.GetData().LongLength));
		}

		[Test]
		public void IndexedBudgetOnlyDropsAnEligibleSheetAboveTheLimit()
		{
			using var pool = new SpriteCachePool(64, 64) { BudgetBytes = 2 * SheetBytes };
			var fs = FourFiles();
			var a = LoadFiles(pool, fs, true, "a.shp")[0][0];
			var b = LoadFiles(pool, fs, true, "b.shp")[0][0];
			LoadFiles(pool, fs, true, "b.shp");
			Assert.That(LiveSheets(pool), Is.EquivalentTo([a.Sheet, b.Sheet]));

			pool.BudgetBytes--;
			Assert.That(LoadFiles(pool, fs, true, "b.shp")[0][0], Is.SameAs(b));
			Assert.That(LiveSheets(pool), Is.EquivalentTo([b.Sheet]));
			Assert.That(pool.ResidentBytes, Is.EqualTo(SheetBytes));
		}

		[TestCase(TestName = "Budget 0 never drops a session")]
		public void NoBudgetNeverDrops()
		{
			using (var pool = new SpriteCachePool(64, 64))
			{
				var fs = FourFiles();
				var a = LoadFiles(pool, fs, true, "a.shp")[0][0];
				LoadFiles(pool, fs, true, "b.shp");
				LoadFiles(pool, fs, true, "c.shp");
				LoadFiles(pool, fs, true, "d.shp");

				Assert.That(pool.SessionCount, Is.EqualTo(4));
				Assert.That(pool.ResidentBytes, Is.EqualTo(4 * SheetBytes));
				Assert.That(LoadFiles(pool, fs, true, "a.shp")[0][0], Is.SameAs(a));
				Assert.That(fs.Indexed.Reads, Is.EqualTo(4));
			}
		}

		[TestCase(TestName = "Over budget, a map load drops the least recently used sessions first and no sprite stays on a dropped sheet")]
		public void OverBudgetDropsOldestFirst()
		{
			using (var pool = new SpriteCachePool(64, 64) { BudgetBytes = 2 * SheetBytes })
			{
				var fs = FourFiles();
				var a = LoadFiles(pool, fs, true, "a.shp")[0][0];
				var b = LoadFiles(pool, fs, true, "b.shp")[0][0];
				var c = LoadFiles(pool, fs, true, "c.shp")[0][0];
				Assert.That(pool.SessionCount, Is.EqualTo(3), "two resident sessions fit the budget when load 3 starts");

				// Load 4: three resident sessions, one too many. a (last used by load 1) goes; b and c stay.
				LoadFiles(pool, fs, true, "d.shp");
				Assert.That(pool.SessionCount, Is.EqualTo(3));
				var live = LiveSheets(pool);
				Assert.That(live, Has.No.Member(a.Sheet), "the dropped session's sheet left its builder");
				Assert.That(live, Has.Member(b.Sheet).And.Member(c.Sheet));
				Assert.That(pool.ResolvedSprites.Values.All(s => live.Contains(s.Sheet)), "no pooled sprite on a dropped sheet");
				Assert.That(pool.ResolvedSprites, Has.Count.EqualTo(3));
				Assert.That(pool.FrameCounts, Has.Count.EqualTo(3), "a source with no pooled sprite left is forgotten");

				// Load 5: a is decoded and packed again; b (the oldest now) goes, c stays.
				var a2 = LoadFiles(pool, fs, true, "a.shp")[0][0];
				Assert.That(a2, Is.Not.SameAs(a));
				Assert.That(fs.Indexed.Reads, Is.EqualTo(5));
				live = LiveSheets(pool);
				Assert.That(live, Has.No.Member(b.Sheet));
				Assert.That(live, Has.Member(c.Sheet).And.Member(a2.Sheet));
			}
		}

		[TestCase(TestName = "A session used by this load or the one before is never dropped, even above the budget")]
		public void ProtectedSessionsAreKept()
		{
			using (var pool = new SpriteCachePool(64, 64) { BudgetBytes = SheetBytes })
			{
				var fs = FourFiles();
				var a = LoadFiles(pool, fs, true, "a.shp")[0][0];
				var ab = LoadFiles(pool, fs, true, "a.shp", "b.shp");
				Assert.That(ab[0][0], Is.SameAs(a));
				var b = ab[1][0];

				// Load 3 uses both sessions: above the budget, but nothing may go.
				ab = LoadFiles(pool, fs, true, "a.shp", "b.shp");
				Assert.That(ab[0][0], Is.SameAs(a));
				Assert.That(ab[1][0], Is.SameAs(b));
				Assert.That(pool.SessionCount, Is.EqualTo(2));

				// Load 4 uses neither, but load 3 (the previous load) did: both stay.
				var c = LoadFiles(pool, fs, true, "c.shp")[0][0];
				Assert.That(pool.SessionCount, Is.EqualTo(3));
				Assert.That(LiveSheets(pool), Has.Member(a.Sheet).And.Member(b.Sheet));

				// Load 5: a and b were last used two loads ago. Both go; c is in use and stays.
				Assert.That(LoadFiles(pool, fs, true, "c.shp")[0][0], Is.SameAs(c));
				Assert.That(pool.SessionCount, Is.EqualTo(1));
				Assert.That(pool.ResidentBytes, Is.EqualTo(SheetBytes));
				Assert.That(LiveSheets(pool), Is.EquivalentTo([c.Sheet]));
			}
		}

		[TestCase(TestName = "A load that is not a map load never drops a session, even above the budget")]
		public void OnlyAMapLoadDrops()
		{
			using (var pool = new SpriteCachePool(64, 64) { BudgetBytes = SheetBytes })
			{
				var fs = FourFiles();
				var a = LoadFiles(pool, fs, false, "a.shp")[0][0];
				LoadFiles(pool, fs, false, "b.shp");
				LoadFiles(pool, fs, false, "c.shp");
				LoadFiles(pool, fs, false, "d.shp");

				Assert.That(pool.SessionCount, Is.EqualTo(4));
				Assert.That(LiveSheets(pool), Has.Member(a.Sheet));
				Assert.That(LoadFiles(pool, fs, false, "a.shp")[0][0], Is.SameAs(a));
			}
		}

		[TestCase(TestName = "A file that lost some frames to a drop is decoded again and only the missing frames are packed")]
		public void PartialDropRepacksOnlyTheMissingFrames()
		{
			using (var pool = new SpriteCachePool(64, 64) { BudgetBytes = 2 * SheetBytes })
			{
				var fs = new FakeFileSystem();
				fs.Indexed.With("f.shp", 1, 2).With("y.shp", "\t"u8.ToArray());

				var frame0 = LoadFrames(pool, fs, true, "f.shp", 0)[0];
				var frame1 = LoadFrames(pool, fs, true, "f.shp", 1)[1];
				Assert.That(frame1.Sheet, Is.Not.SameAs(frame0.Sheet), "each load packs into its own session");

				// Loads 3 and 4 use frame 1 and y, never frame 0. Load 4 is one session above the budget: frame 0's goes.
				using (var cache = Cache(pool, fs, null))
				{
					cache.ReserveSprites("f.shp", [1], Location);
					cache.ReserveSprites("y.shp", default, Location);
					cache.LoadReservations(null, true);
				}

				using (var cache = Cache(pool, fs, null))
				{
					cache.ReserveSprites("f.shp", [1], Location);
					cache.ReserveSprites("y.shp", default, Location);
					cache.LoadReservations(null, true);
				}

				Assert.That(LiveSheets(pool), Has.No.Member(frame0.Sheet));
				Assert.That(LiveSheets(pool), Has.Member(frame1.Sheet));

				// Load 5 only reads y, so frame 1's session was last used by load 4.
				LoadFiles(pool, fs, true, "y.shp");
				Assert.That(pool.LastUsedLoadOf(frame1.Sheet), Is.EqualTo(4));

				// Load 6 wants both frames: the file is decoded once more, frame 0 is packed again, frame 1 is the pooled sprite.
				var reads = fs.Indexed.Reads;
				var both = LoadFrames(pool, fs, true, "f.shp", 0, 1);
				Assert.That(fs.Indexed.Reads, Is.EqualTo(reads + 1));
				Assert.That(both[1], Is.SameAs(frame1), "the surviving frame is not packed twice");
				Assert.That(both[0], Is.Not.SameAs(frame0));
				Assert.That(LiveSheets(pool), Has.Member(both[0].Sheet));

				// The pooled frame was found while packing (after the drop step): its session still counts as used by load 6.
				Assert.That(pool.LastUsedLoadOf(frame1.Sheet), Is.EqualTo(6));
			}
		}

		[TestCase(TestName = "ReleaseSheets removes exactly the given sheets, and a released current sheet is replaced")]
		public void ReleaseSheetsByReference()
		{
			using (var builder = new SheetBuilder(SheetType.Indexed, 64))
			{
				var first = builder.Add([1], SpriteFrameType.Indexed8, new Size(1, 1)).Sheet;
				builder.BeginNewSession();
				var second = builder.Add([2], SpriteFrameType.Indexed8, new Size(1, 1)).Sheet;
				builder.BeginNewSession();
				var third = builder.Add([3], SpriteFrameType.Indexed8, new Size(1, 1)).Sheet;
				var foreign = new Sheet(SheetType.Indexed, new Size(64, 64));

				Assert.That(builder.ReleaseSheets([first, foreign]), Is.EqualTo(1), "only sheets this builder owns are released");
				Assert.That(builder.AllSheets, Is.EquivalentTo([second, third]));
				Assert.That(builder.Current, Is.SameAs(third));

				Assert.That(builder.ReleaseSheets([third]), Is.EqualTo(1));
				Assert.That(builder.Current, Is.Null, "the current sheet was released");
				var fourth = builder.Add([4], SpriteFrameType.Indexed8, new Size(1, 1)).Sheet;
				Assert.That(fourth, Is.Not.SameAs(third));
				Assert.That(builder.AllSheets, Is.EquivalentTo([second, fourth]));
			}
		}

		static string EngineRoot()
		{
			var dir = new DirectoryInfo(TestContext.CurrentContext.TestDirectory);
			while (dir != null && !File.Exists(Path.Combine(dir.FullName, "OpenRA.Game", "Graphics", "SpriteCache.cs")))
				dir = dir.Parent;

			Assert.That(dir, Is.Not.Null, "the engine sources must be reachable from the test directory");
			return dir.FullName;
		}

		[TestCase(TestName = "Source pin: sessions are dropped in one place, and only ModData.PrepareMap loads as a map load")]
		public void EvictionHasOneCallSiteAndOneMapLoadCaller()
		{
			var root = EngineRoot();
			var hits = new List<string>();
			var mapLoads = new List<string>();
			var loadCallers = new SortedSet<string>(StringComparer.Ordinal);
			foreach (var project in Directory.GetDirectories(root, "OpenRA.*"))
			{
				if (Path.GetFileName(project) == "OpenRA.Test")
					continue;

				foreach (var file in Directory.GetFiles(project, "*.cs", SearchOption.AllDirectories))
				{
					var relative = Path.GetRelativePath(root, file).Replace('\\', '/');
					if (relative.Contains("/obj/") || relative.Contains("/bin/"))
						continue;

					var text = File.ReadAllText(file);
					if (text.Contains(".EvictToBudget("))
						hits.Add(relative);
					if (text.Contains("mapLoad: true") || text.Contains("LoadSprites(true") || text.Contains("LoadReservations(modData, true"))
						mapLoads.Add(relative);
					if (text.Contains(".LoadReservations(") || text.Contains(".LoadSprites("))
						loadCallers.Add(relative);
				}
			}

			Assert.That(hits, Is.EqualTo(new[] { "OpenRA.Game/Graphics/SpriteCache.cs" }));
			Assert.That(mapLoads, Is.EqualTo(new[] { "OpenRA.Game/ModData.cs" }));

			// Every caller of a sprite load. A new caller must be added here, after deciding that it is not a map load.
			Assert.That(loadCallers, Is.EqualTo(new[]
			{
				"OpenRA.Game/Graphics/SequenceSet.cs",
				"OpenRA.Game/ModData.cs",
				"OpenRA.Mods.Common/UtilityCommands/BakeSequenceCommand.cs",
				"OpenRA.Mods.Common/UtilityCommands/CheckMissingSprites.cs",
				"OpenRA.Mods.Common/UtilityCommands/DumpSequenceSheetsCommand.cs",
				"OpenRA.Mods.Common/UtilityCommands/RenderFootprintCommand.cs",
			}));

			// The drop step sits after the pool pre-pass and before the first wave.
			var cache = File.ReadAllText(Path.Combine(root, "OpenRA.Game", "Graphics", "SpriteCache.cs"));
			var evict = cache.IndexOf("pool.EvictToBudget()", StringComparison.Ordinal);
			Assert.That(cache.IndexOf("reservationsByFilename.Remove(filename);", StringComparison.Ordinal), Is.LessThan(evict));
			Assert.That(cache.IndexOf("for (var waveStart = 0;", StringComparison.Ordinal), Is.GreaterThan(evict));
			Assert.That(cache.Split("pool.EvictToBudget()").Length, Is.EqualTo(2), "one call");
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
					Assert.That(one.SourceIdOf(null), Is.Null);
					Assert.That(one.SourceIdOf(""), Is.Null);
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
