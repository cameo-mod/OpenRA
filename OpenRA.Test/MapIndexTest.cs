#region Copyright & License Information
/*
 * Copyright (c) OpenRA Developers and Contributors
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
using System.Security.Cryptography;
using NUnit.Framework;
using OpenRA.FileSystem;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class MapIndexTest
	{
		// The UID of the fixture below: SHA-1 of map.bin's bytes followed by map.yaml's bytes (Map.ComputeUID, format 11, no map.png).
		// Changing the UID rule must change this value together with MapIndex.SchemaVersion (plan section 4.2).
		const string GoldenUid = "dc6f99921c6d90d2e9df593d3803354eb99b15c7";

		// N2 (Sonnet review of 60132ab8f5): ComputeUID hashes the package's files in the order Contents lists them, and a folder lists its files in whatever
		// order the OS returns. This package fixes the order (map.bin, then map.yaml: the order the golden value was computed in).
		sealed class FixedOrderPackage : IReadOnlyPackage
		{
			readonly List<string> order = [];
			readonly Dictionary<string, byte[]> files = [];

			public FixedOrderPackage(params (string Name, byte[] Bytes)[] items)
			{
				foreach (var item in items)
				{
					order.Add(item.Name);
					files[item.Name] = item.Bytes;
				}
			}

			public string Name => "fixed-order";
			public IEnumerable<string> Contents => order;
			public Stream GetStream(string filename) => new MemoryStream(files[filename], writable: false);
			public bool Contains(string filename) => files.ContainsKey(filename);
			public IReadOnlyPackage OpenPackage(string filename, OpenRA.FileSystem.FileSystem context) => throw new NotSupportedException();
			public void Dispose() { }
		}

		// N1 (Sonnet, plan 4.7): the index file keeps the entries seen in the run that wrote it. A map removed from the mods drops out at the flush;
		// a map added is written; a kept map is a hit in the next run without hashing.
		[Test]
		public void L_AMapNotSeenThisRunIsPrunedAtTheFlushAndANewOneIsAdded()
		{
			var path = Path.Combine(dir, "index.bin");

			var first = MapIndex.Load(path);
			first.ResolveUid("a", "sig-a", 0, () => "uid-a");
			first.ResolveUid("b", "sig-b", 0, () => "uid-b");
			Assert.That(first.Save(path), Is.True);

			// Map b was removed from the mods; map c is new; map a is kept.
			var second = MapIndex.Load(path);
			Assert.That(second.ResolveUid("a", "sig-a", 0, () => throw new InvalidOperationException("a must be a hit")), Is.EqualTo("uid-a"));
			Assert.That(second.ResolveUid("c", "sig-c", 0, () => "uid-c"), Is.EqualTo("uid-c"));
			Assert.That(second.Save(path), Is.True);

			var third = MapIndex.Load(path);
			Assert.That(third.ResolveUid("a", "sig-a", 0, () => throw new InvalidOperationException("a must be a hit")), Is.EqualTo("uid-a"));
			Assert.That(third.ResolveUid("c", "sig-c", 0, () => throw new InvalidOperationException("c must be a hit")), Is.EqualTo("uid-c"));
			Assert.That(third.ResolveUid("b", "sig-b", 0, () => "uid-b-again"), Is.EqualTo("uid-b-again"), "b was pruned at the flush, so it is hashed again");
		}

		string dir;

		[SetUp]
		public void SetUp()
		{
			dir = Path.Combine(Path.GetTempPath(), "cameo-mapindex-test-" + Guid.NewGuid().ToString("N"));
			Directory.CreateDirectory(dir);
		}

		[TearDown]
		public void TearDown()
		{
			MapIndex.VerifyAll = false;
			if (Directory.Exists(dir))
				Directory.Delete(dir, true);
		}

		// An old, non-racy hash time: the entry's inputs were modified long before the UID was computed.
		static readonly long OldMtime = DateTime.UtcNow.AddDays(-30).Ticks;

		[Test]
		public void A_SavedEntryIsAHitInANewRunAndTheHashIsNotCalled()
		{
			var path = Path.Combine(dir, "maps.index");
			var first = MapIndex.Load(path);
			Assert.That(first.ResolveUid("mapA", "sig-1", OldMtime, () => "uid-1"), Is.EqualTo("uid-1"));
			Assert.That(first.Save(path), Is.True);

			var second = MapIndex.Load(path);
			var calls = 0;
			Assert.That(second.ResolveUid("mapA", "sig-1", OldMtime, () => { calls++; return "uid-x"; }), Is.EqualTo("uid-1"));
			Assert.That(calls, Is.EqualTo(0), "a warm index does not hash");
			Assert.That(second.Hits, Is.EqualTo(1));
		}

		[Test]
		public void B_AChangedSignatureRehashesOnlyThatEntry()
		{
			var path = Path.Combine(dir, "maps.index");
			var first = MapIndex.Load(path);
			first.ResolveUid("mapA", "sig-1", OldMtime, () => "uid-1");
			first.ResolveUid("mapB", "sig-b", OldMtime, () => "uid-b");
			first.Save(path);

			var second = MapIndex.Load(path);
			var calls = 0;
			Assert.That(second.ResolveUid("mapA", "sig-2", OldMtime, () => { calls++; return "uid-2"; }), Is.EqualTo("uid-2"));
			Assert.That(second.ResolveUid("mapB", "sig-b", OldMtime, () => { calls++; return "uid-z"; }), Is.EqualTo("uid-b"));
			Assert.That(calls, Is.EqualTo(1), "only the changed map is hashed");
		}

		[Test]
		public void C_ARacyEntryIsNeverTrusted()
		{
			var path = Path.Combine(dir, "maps.index");
			var first = MapIndex.Load(path);

			// Modified "now": within the racy window of the moment it is hashed.
			first.ResolveUid("mapA", "sig-1", DateTime.UtcNow.Ticks, () => "uid-1");
			first.Save(path);

			var second = MapIndex.Load(path);
			var calls = 0;
			second.ResolveUid("mapA", "sig-1", DateTime.UtcNow.Ticks, () => { calls++; return "uid-1"; });
			Assert.That(calls, Is.EqualTo(1), "a racy entry is rehashed");
		}

		[Test]
		public void D_ACorruptFileIsDiscardedAndNothingThrows()
		{
			var path = Path.Combine(dir, "maps.index");
			var first = MapIndex.Load(path);
			first.ResolveUid("mapA", "sig-1", OldMtime, () => "uid-1");
			first.Save(path);

			var bytes = File.ReadAllBytes(path);
			bytes[bytes.Length / 2] ^= 0xFF; // flip a byte: the checksum no longer matches
			File.WriteAllBytes(path, bytes);

			var index = MapIndex.Load(path);
			Assert.That(index.Discarded, Is.True);
			Assert.That(index.ResolveUid("mapA", "sig-1", OldMtime, () => "uid-1"), Is.EqualTo("uid-1"));
		}

		[Test]
		public void E_ASchemaMismatchDiscardsTheWholeIndex()
		{
			var path = Path.Combine(dir, "maps.index");
			var first = MapIndex.Load(path);
			first.ResolveUid("mapA", "sig-1", OldMtime, () => "uid-1");
			first.Save(path);

			// Rewrite the schema field and recompute the trailing checksum, so only the schema check can reject it.
			var bytes = File.ReadAllBytes(path);
			var body = new byte[bytes.Length - 32];
			Array.Copy(bytes, body, body.Length);
			BitConverter.GetBytes(MapIndex.SchemaVersion + 1).CopyTo(body, 4);
			var rewritten = new byte[body.Length + 32];
			Array.Copy(body, rewritten, body.Length);
			Array.Copy(SHA256.HashData(body), 0, rewritten, body.Length, 32);
			File.WriteAllBytes(path, rewritten);

			var index = MapIndex.Load(path);
			Assert.That(index.Discarded, Is.True, "schema mismatch = full rebuild");
		}

		[Test]
		public void F_AnEntryThatCannotBeCheckedIsAlwaysHashed()
		{
			var index = MapIndex.Load(Path.Combine(dir, "missing.index"));
			var calls = 0;
			index.ResolveUid("zipish", null, OldMtime, () => { calls++; return "u"; });
			index.ResolveUid("zipish", null, OldMtime, () => { calls++; return "u"; });
			Assert.That(calls, Is.EqualTo(2));
		}

		[Test]
		public void ContentSignatureDetectsReplacedArchiveWithIdenticalFileStats()
		{
			using var folder = new Folder(dir);
			const string name = "duel.oramap";
			var path = Path.Combine(dir, name);
			File.WriteAllBytes(path, [1, 2, 3]);
			var stamp = File.GetLastWriteTimeUtc(path);
			var signature = MapIndex.ContentSignatureOf(folder, name, out var before);
			Assert.That(signature, Is.Not.Null);
			Assert.That(MapIndex.ContentSignatureOf(folder, name, out _), Is.EqualTo(signature));

			File.WriteAllBytes(path, [3, 2, 1]);
			File.SetLastWriteTimeUtc(path, stamp);
			Assert.That(MapIndex.ContentSignatureOf(folder, name, out var after), Is.Not.EqualTo(signature));
			Assert.That(after, Is.EqualTo(before));
			Directory.CreateDirectory(Path.Combine(dir, "loose"));
			Assert.That(MapIndex.ContentSignatureOf(folder, "loose", out _), Is.Null);
		}

		[Test]
		public void G_FolderSignatureChangesWhenAFileInsideChangesEvenIfTheFolderDoesNot()
		{
			var folder = new Folder(dir);
			var mapDir = Path.Combine(dir, "mapA");
			Directory.CreateDirectory(mapDir);
			File.WriteAllText(Path.Combine(mapDir, "map.yaml"), "a");
			File.WriteAllText(Path.Combine(mapDir, "map.bin"), "b");

			var before = MapIndex.SignatureOf(folder, "mapA", out _);
			Assert.That(before, Is.Not.Null);

			File.WriteAllText(Path.Combine(mapDir, "map.yaml"), "changed length");
			var after = MapIndex.SignatureOf(folder, "mapA", out _);
			Assert.That(after, Is.Not.EqualTo(before));
		}

		// Plan 4.2: the UID rule itself is pinned, so a change to Map.ComputeUID's inputs or hash fails here until the schema and this value move together.
		[Test]
		public void H_GoldenUidRuleIsPinned()
		{
			var fixture = new FixedOrderPackage(
				("map.bin", System.Text.Encoding.UTF8.GetBytes("fixture-bin-v1")),
				("map.yaml", System.Text.Encoding.UTF8.GetBytes("MapFormat: 11\n")));

			Assert.That(Map.ComputeUID(fixture), Is.EqualTo(GoldenUid));
		}

		// Plan 4.1 at the UID level: the index gives the same UID as a fresh hash, cold, warm, and after an edit.
		// The full metadata comparison (plan 4.1 in full) needs a mod environment and is not in this test.
		[Test]
		public void I_IndexedUidAgreesWithAFreshHashColdWarmAndAfterAnEdit()
		{
			var folder = new Folder(dir);
			var mapDir = Path.Combine(dir, "mapA");
			Directory.CreateDirectory(mapDir);
			File.WriteAllText(Path.Combine(mapDir, "map.bin"), "fixture-bin-v1");
			File.WriteAllText(Path.Combine(mapDir, "map.yaml"), "MapFormat: 11\n");
			File.SetLastWriteTimeUtc(Path.Combine(mapDir, "map.bin"), DateTime.UtcNow.AddDays(-30));
			File.SetLastWriteTimeUtc(Path.Combine(mapDir, "map.yaml"), DateTime.UtcNow.AddDays(-30));

			var path = Path.Combine(dir, "maps.index");
			var fresh = Map.ComputeUID(new Folder(mapDir));
			Assert.That(fresh, Is.EqualTo(GoldenUid));

			string Resolve(MapIndex index, out int calls)
			{
				var n = 0;
				var sig = MapIndex.SignatureOf(folder, "mapA", out var newest);
				var uid = index.ResolveUid(Path.Combine(dir, "mapA"), sig, newest, () => { n++; return Map.ComputeUID(new Folder(mapDir)); });
				calls = n;
				return uid;
			}

			var cold = MapIndex.Load(path);
			Assert.That(Resolve(cold, out var coldCalls), Is.EqualTo(fresh));
			Assert.That(coldCalls, Is.EqualTo(1));
			Assert.That(cold.Save(path), Is.True);

			var warm = MapIndex.Load(path);
			Assert.That(Resolve(warm, out var warmCalls), Is.EqualTo(fresh));
			Assert.That(warmCalls, Is.EqualTo(0), "warm: no hash");

			File.WriteAllText(Path.Combine(mapDir, "map.bin"), "fixture-bin-v2");
			var edited = MapIndex.Load(path);
			var editedFresh = Map.ComputeUID(new Folder(mapDir));
			Assert.That(editedFresh, Is.Not.EqualTo(fresh));
			Assert.That(Resolve(edited, out var editedCalls), Is.EqualTo(editedFresh));
			Assert.That(editedCalls, Is.EqualTo(1), "after an edit: rehashed, and equal to a fresh hash");
		}

		// Plan 6 (DEV verify mode): a stale stored UID is caught, counted, and corrected; the fresh UID is returned.
		[Test]
		public void J_VerifyModeCountsAndCorrectsAStaleEntry()
		{
			var path = Path.Combine(dir, "maps.index");
			var first = MapIndex.Load(path);
			first.ResolveUid("mapA", "sig-1", OldMtime, () => "stale");
			first.Save(path);

			MapIndex.VerifyAll = true;
			var second = MapIndex.Load(path);
			Assert.That(second.ResolveUid("mapA", "sig-1", OldMtime, () => "fresh"), Is.EqualTo("fresh"));
			Assert.That(second.VerifyMismatches, Is.EqualTo(1));
		}

		// Plan 4.8: an index that cannot be written is reported once and never thrown out of Save.
		[Test]
		public void K_AnUnwritableIndexIsReportedAndNothingThrows()
		{
			var path = Path.Combine(dir, "maps.index");

			// A directory where the tmp file must go makes the write fail (the same failure as a read-only support directory).
			Directory.CreateDirectory(path + ".tmp");

			var index = MapIndex.Load(path);
			index.ResolveUid("mapA", "sig-1", OldMtime, () => "uid-1");

			var logged = new List<string>();
			Assert.That(index.Save(path, logged.Add), Is.False);
			Assert.That(logged.Count, Is.EqualTo(1));
		}
	}
}
