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
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using NUnit.Framework;

namespace OpenRA.Test
{
	[TestFixture]
	public class StartupCacheTest
	{
		string directory;
		readonly string one = StartupCache.Key("map", "one", [1]);
		readonly string two = StartupCache.Key("map", "two", [2]);

		string PathFor(string key) => Path.Combine(directory, key + ".ora-cache");

		[SetUp]
		public void Setup()
		{
			directory = Path.Combine(Path.GetTempPath(), $"OpenRA-cache-{Guid.NewGuid():N}");
			Directory.CreateDirectory(directory);
		}

		[TearDown]
		public void Cleanup() => Directory.Delete(directory, true);

		[Test]
		public void ContentNameAndCategoryAllContributeToKeys()
		{
			Assert.That(StartupCache.Key("map", "one", [1]), Is.EqualTo(one));
			Assert.That(StartupCache.Key("map", "one", [2]), Is.Not.EqualTo(one));
			Assert.That(StartupCache.Key("map", "One", [1]), Is.Not.EqualTo(one));
			Assert.That(StartupCache.Key("sprite", "one", [1]), Is.Not.EqualTo(one));
			Assert.That(StartupCache.Key("map", "one1", []), Is.Not.EqualTo(one));
		}

		[Test]
		public void DoesNotTrustTruncatedSwappedOrCorruptPayloads()
		{
			using var cache = new StartupCache(directory, 2);
			cache.Write(one, [1, 2, 3]);
			File.Copy(PathFor(one), PathFor(two));
			Assert.That(cache.Read(two), Is.Null);
			var broken = File.ReadAllBytes(PathFor(one));
			broken[^1] ^= 1;
			File.WriteAllBytes(PathFor(one), broken);
			Assert.That(cache.Read(one), Is.Null);
			File.WriteAllBytes(PathFor(one), [0]);
			Assert.That(cache.Read(one), Is.Null);
			cache.Write(one, [4]);
			Assert.That(cache.Read(one), Is.EqualTo(new byte[] { 4 }));
		}

		[Test]
		public void NewSessionEnforcesReducedLimitWithoutWaitingForWrites()
		{
			using (var cache = new StartupCache(directory, 4))
			{
				cache.Write(one, new byte[710000]);
				cache.Write(two, new byte[720000]);
				File.SetLastWriteTimeUtc(PathFor(one), DateTime.UtcNow.AddDays(-1));
			}

			using var next = new StartupCache(directory, 1);
			Assert.That(next.Size, Is.LessThanOrEqualTo(1048576));
			Assert.That(next.Read(one), Is.Null);
			Assert.That(next.Read(two), Has.Length.EqualTo(720000));
			next.SetLimit(0);
			Assert.That(next.Size, Is.Zero);
			Assert.That(next.Enabled, Is.False);
			next.Write(two, [1]);
			Assert.That(next.Read(two), Is.Null);
		}

		[Test]
		public void ClearRemovesTruncatedEntriesButPreservesUnownedFiles()
		{
			using var cache = new StartupCache(directory, 2);
			File.WriteAllBytes(PathFor(one), []);
			File.WriteAllText(Path.Combine(directory, "settings.yaml"), "keep");
			File.WriteAllText(PathFor("other"), "keep");
			cache.Clear();
			Assert.That(File.Exists(PathFor(one)), Is.False);
			Assert.That(File.ReadAllText(Path.Combine(directory, "settings.yaml")), Is.EqualTo("keep"));
			Assert.That(File.ReadAllText(PathFor("other")), Is.EqualTo("keep"));
			cache.Write(two, [3]);
			Assert.That(File.Exists(PathFor(two)), Is.False, "A finishing worker must not repopulate a cleared cache.");
			cache.Write("../outside", [2]);
			Assert.That(cache.Read("../outside"), Is.Null);
		}

		[Test]
		public async Task ClearingAndResettingInQuickSuccessionKeepsTheLastRequestedLimit()
		{
			using var cache = new StartupCache(directory, 2);
			cache.Write(one, [1, 2, 3]);
			var clear = cache.ClearAsync();
			var reset = cache.SetLimitAsync(1);
			await Task.WhenAll(clear, reset);

			Assert.That(cache.Updating, Is.False);
			Assert.That(cache.Enabled, Is.True);
			Assert.That(cache.Read(one), Is.Null);
			cache.Write(one, new byte[1100000]);
			Assert.That(cache.Size, Is.Zero);
			cache.Write(two, [4]);
			Assert.That(cache.Read(two), Is.EqualTo(new byte[] { 4 }));

			await cache.SetLimitAsync(0);
			Assert.That(cache.Enabled, Is.False);
			Assert.That(cache.Size, Is.Zero);
		}

		[Test]
		public void ImmediateExitCompletesRequestedCleanupBeforeReleasingTheLease()
		{
			var sentinel = Path.Combine(directory, "keep.txt");
			File.WriteAllText(sentinel, "unrelated");
			Task clear;
			using (var cache = new StartupCache(directory, 2))
			{
				cache.Write(one, [1, 2, 3]);
				clear = cache.ClearAsync();
			}

			Assert.That(clear.IsCompletedSuccessfully, Is.True);
			using var next = new StartupCache(directory, 2);
			Assert.That(next.Available, Is.True);
			Assert.That(next.Size, Is.Zero);
			Assert.That(File.Exists(sentinel), Is.True);
		}

		[Test]
		public async Task SecondClientCannotClearOrResizeWhileAProfileIsInUse()
		{
			using var cache = new StartupCache(directory, 2);
			cache.Write(one, [1]);
			using var second = new StartupCache(directory, 1);
			await second.ClearAsync();
			await second.SetLimitAsync(0);
			Assert.That(second.Available, Is.False);
			Assert.That(cache.Read(one), Is.EqualTo(new byte[] { 1 }));
		}

		[Test]
		public async Task FailedStorageRemainsInactiveUntilAnExplicitRetryEnforcesTheBudget()
		{
			var path = Path.Combine(directory, "startup");
			File.WriteAllText(path, "occupied");
			using var cache = new StartupCache(path, 1);
			Assert.That(cache.Available, Is.False);
			Assert.That(cache.Enabled, Is.False);
			Assert.That(cache.CanClear, Is.False);

			File.Delete(path);
			Directory.CreateDirectory(path);
			var entry = Path.Combine(path, one + ".ora-cache");
			File.WriteAllBytes(entry, new byte[1100000]);
			Assert.That(cache.Size, Is.Zero);
			Assert.That(File.Exists(entry), Is.True);

			await cache.SetLimitAsync(1);
			Assert.That(cache.Available, Is.True);
			Assert.That(cache.CanClear, Is.True);
			Assert.That(cache.Enabled, Is.True);
			Assert.That(cache.Size, Is.Zero);
			Assert.That(File.Exists(entry), Is.False);
		}

		[Test]
		public void ExistingLockContentsSurviveClosingTheStore()
		{
			var path = Path.Combine(directory, "startup.lock");
			File.WriteAllText(path, "reserved");
			using (var cache = new StartupCache(directory, 1))
				Assert.That(cache.Available, Is.True);

			Assert.That(File.ReadAllText(path), Is.EqualTo("reserved"));
		}

		[Test]
		public void OnlyOneWriterManagesASharedBudget()
		{
			using var first = new StartupCache(directory, 1);
			first.Write(one, new byte[710000]);
			using var second = new StartupCache(directory, 1);
			Assert.That(second.Available, Is.False);
			Assert.That(second.Enabled, Is.False);
			second.Write(two, new byte[720000]);
			second.Clear();
			Assert.That(first.Read(one), Has.Length.EqualTo(710000));
			Assert.That(first.Read(two), Is.Null);

			first.Dispose();
			second.SetLimit(1);
			Assert.That(second.Available, Is.True);
			second.Write(two, new byte[720000]);
			Assert.That(second.Size, Is.EqualTo(720032));
			Assert.That(second.Read(one), Is.Null);
		}

		[Test]
		public void ConcurrentPublicationReadsOnlyWholeEntries()
		{
			using var first = new StartupCache(directory, 2);
			Parallel.For(0, 24, n =>
			{
				var bytes = Enumerable.Repeat((byte)n, 4096).ToArray();
				first.Write(one, bytes);
				var read = first.Read(one);
				Assert.That(read == null || (read.Length == bytes.Length && read.All(b => b == read[0])), Is.True);
			});
			Assert.That(first.Read(one), Has.Length.EqualTo(4096));
			first.Clear();
			Assert.That(first.Read(one), Is.Null);
		}

		[Test]
		public void LockedEntryIsAMissAndCanBeClearedAfterItCloses()
		{
			using var cache = new StartupCache(directory, 2);
			cache.Write(one, [1, 2, 3]);
			using (File.Open(PathFor(one), FileMode.Open, FileAccess.ReadWrite, FileShare.None))
			{
				Assert.That(cache.Read(one), Is.Null);
				Assert.DoesNotThrow(() => cache.Write(one, [3, 4]));
				Assert.DoesNotThrow(cache.Clear);
			}

			cache.Clear();
			Assert.That(cache.Size, Is.Zero);
		}
	}
}
