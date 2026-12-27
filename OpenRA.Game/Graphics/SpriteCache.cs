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
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using OpenRA.FileSystem;

namespace OpenRA.Graphics
{
	public delegate ISpriteFrame AdjustFrame(ISpriteFrame input, int index, int total);

	public sealed class SpriteCache : IDisposable
	{
		// Maximum number of sprite files decoded and packed per load wave.
		// Bounding the wave keeps the decoded frame corpus (the dominant transient
		// allocation during loading) at a fraction of its all-at-once size.
		const int MaxFilesPerWave = 256;

		public readonly Dictionary<SheetType, SheetBuilder> SheetBuilders;
		readonly ISpriteLoader[] loaders;
		readonly IReadOnlyFileSystem fileSystem;
		readonly SpriteCachePool pool;

		// SPRITE-POOL-KEY-01: the package that shadows the file system (a map's own package), or null.
		readonly IReadOnlyPackage overlay;

		// Where each reserved file really comes from. Filled on the main thread only; the pool pre-pass,
		// the decode and every pool key use this one result, so they can never disagree.
		readonly Dictionary<string, (IReadOnlyPackage Package, string ResolvedName, SpriteSourceId? Id)> sources = new(StringComparer.Ordinal);

		readonly Dictionary<
			int,
			(ImmutableArray<int> Frames, MiniYamlNode.SourceLocation Location, AdjustFrame AdjustFrame, bool Premultiplied, object CacheKey)> spriteReservations = [];
		readonly Dictionary<string, List<int>> reservationsByFilename = [];

		readonly Dictionary<int, Sprite[]> resolvedSprites = [];

		readonly Dictionary<int, (string Filename, MiniYamlNode.SourceLocation Location)> missingFiles = [];

		// An adjustment can depend on a frame's position in the selection, e.g. a
		// positional mask. Keep the external file's identity and pooling restrictions.
		readonly record struct SelectedFrames(object Key, string Order);

		static bool IsUnpooled(object key) => key is UnpooledSpriteKey or SelectedFrames { Key: UnpooledSpriteKey };

		readonly record struct PendingSprite(string Filename, SpriteSourceId? PoolSource, int FrameIndex,
			bool Premultiplied, object CacheKey, ISpriteFrame Frame, Sprite[] SpritesForToken);

		string[] shellmapFiles;
		StartupCache shellmapCache;
		int shellmapFileCount;
		int shellmapSprites;

		int nextReservationToken = 1;

		public SpriteCache(
			IReadOnlyFileSystem fileSystem, ISpriteLoader[] loaders, int bgraSheetSize, int indexedSheetSize,
			SpriteCachePool pool = null, int bgraSheetMargin = 1, int indexedSheetMargin = 1, IReadOnlyPackage overlay = null)
		{
			if (pool != null)
			{
				// Borrow shared builders so atlases persist across map loads.
				SheetBuilders = new Dictionary<SheetType, SheetBuilder>
				{
					{ SheetType.Indexed, pool.GetOrCreateSheetBuilder(SheetType.Indexed) },
					{ SheetType.BGRA, pool.GetOrCreateSheetBuilder(SheetType.BGRA) }
				};
			}
			else
			{
				SheetBuilders = new Dictionary<SheetType, SheetBuilder>
				{
					{ SheetType.Indexed, new SheetBuilder(SheetType.Indexed, indexedSheetSize, indexedSheetMargin) },
					{ SheetType.BGRA, new SheetBuilder(SheetType.BGRA, bgraSheetSize, bgraSheetMargin) }
				};
			}

			this.fileSystem = fileSystem;
			this.loaders = loaders;
			this.pool = pool;
			this.overlay = overlay;
		}

		public int ReserveSprites(string filename, ImmutableArray<int> frames, MiniYamlNode.SourceLocation location,
			AdjustFrame adjustFrame = null, bool premultiplied = false, object cacheKey = null)
		{
			if (shellmapFiles != null)
				throw new InvalidOperationException("Cannot reserve additional sprites after shellmap loading has started.");

			var token = nextReservationToken++;

			// Default the cache key to the delegate itself for backwards compatibility. Callers using delegates
			// that capture state should pass a stable value (e.g. a ValueTuple of the captured fields) so
			// SpriteCachePool can recognise equivalent reservations across map loads as cache hits.
			// A key that names another file must not be the bare file name: use SourceIdOf.
			cacheKey ??= adjustFrame;
			if (adjustFrame != null && !frames.IsDefault)
				cacheKey = new SelectedFrames(cacheKey, string.Join(',', frames));

			spriteReservations[token] = (frames, location, adjustFrame, premultiplied, cacheKey);
			reservationsByFilename.GetOrAdd(filename, _ => []).Add(token);
			return token;
		}

		/// <summary>
		/// SPRITE-POOL-KEY-01: resolves a file the way Map.Open does. The overlay (a map's own package) wins for a
		/// plain name it contains; otherwise the file system's index answers. This uses Contains, as Map.Open and
		/// Map.Exists do, not the GetStream form of Map.TryOpen. A file found by neither has no package and no identity:
		/// it is read through the TryOpen fallback and never enters the cross-map pool.
		/// The identity is only computed when a pool is in use (an overlay file is read once to hash it).
		/// Main thread only.
		/// </summary>
		(IReadOnlyPackage Package, string ResolvedName, SpriteSourceId? Id) Resolve(string filename)
		{
			if (sources.TryGetValue(filename, out var source))
				return source;

			source = (null, null, null);
			if (overlay != null && !filename.Contains('|') && overlay.Contains(filename))
			{
				SpriteSourceId? id = null;
				if (pool != null)
				{
					using (var stream = overlay.GetStream(filename))
					{
						if (stream != null)
						{
							var bytes = stream.ReadAllBytes();
							id = new SpriteSourceId(filename, bytes.Length, CryptoUtil.SHA1Hash(bytes));
						}
					}
				}

				source = (overlay, filename, id);
			}
			else if (fileSystem.TryGetPackageContaining(filename, out var package, out var resolvedName))
				source = (package, resolvedName, pool != null ? new SpriteSourceId(package, resolvedName) : null);

			sources[filename] = source;
			return source;
		}

		/// <summary>
		/// SPRITE-POOL-KEY-01: a stable cache key for "this other file" (for example a mask applied by an AdjustFrame
		/// delegate). Never pass the bare file name as a cache key: two maps can ship different files under one name.
		/// With a pool: the file's source identity, or an <see cref="UnpooledSpriteKey"/> when it has none (the
		/// reservation then bypasses the pool). Without a pool: the file name (one load, one file system).
		/// </summary>
		public object SourceIdOf(string filename)
		{
			if (string.IsNullOrEmpty(filename))
				return null;

			if (pool == null)
				return filename;

			var id = Resolve(filename).Id;
			return id ?? (object)new UnpooledSpriteKey(filename);
		}

		static ISpriteFrame[] GetFrames(IReadOnlyFileSystem fileSystem, string filename, ISpriteLoader[] loaders)
		{
			if (!fileSystem.TryOpen(filename, out var stream))
				return null;

			using (stream)
				return Decode(stream, filename, loaders, null);
		}

		static ISpriteFrame[] Decode(Stream stream, string filename, ISpriteLoader[] loaders, StartupCache cache)
		{
			foreach (var loader in loaders)
				if (loader.TryParseSprite(stream, filename, cache, out var frames, out _))
					return frames;

			return null;
		}

		public ISpriteFrame[] LoadFramesUncached(string filename)
		{
			return GetFrames(fileSystem, filename, loaders);
		}

		/// <summary>
		/// mapLoad is true only for the load of a map that is about to be played (ModData.PrepareMap). Only such a load may
		/// drop old pool sessions to meet the pool's byte budget; every other caller leaves the pool's sheets alone.
		/// </summary>
		public void LoadReservations(ModData modData, bool mapLoad = false)
		{
			if (shellmapFiles != null)
				throw new InvalidOperationException("The shellmap is already loading sprite files on demand.");

			var cacheHits = 0;
			var cacheMisses = 0;
			var droppedSessions = 0;
			long droppedBytes = 0;
			pool?.BeginLoad();

			// Resolve each filename to its source on the main thread before anything else.
			// Keep source selection, overlay handling and packing order independent of worker timing.
			foreach (var filename in reservationsByFilename.Keys)
				Resolve(filename);

			// Pre-pass: if a shared pool is in use, identify files whose every needed sprite is already
			// resolved in the pool, serve them directly, and remove them from the work list so Phase A
			// skips re-opening them.
			if (pool != null)
			{
				var fullyCachedFilenames = new List<string>();
				foreach (var (filename, tokens) in reservationsByFilename)
				{
					var id = sources[filename].Id;
					if (!id.HasValue || !pool.FrameCounts.TryGetValue(id.Value, out var frameCount))
						continue;

					var allCached = true;
					foreach (var token in tokens)
					{
						if (!spriteReservations.TryGetValue(token, out var rs))
							continue;

						if (IsUnpooled(rs.CacheKey))
						{
							allCached = false;
							break;
						}

						var frames = rs.Frames.IsDefault ? Enumerable.Range(0, frameCount) : (IEnumerable<int>)rs.Frames;
						foreach (var i in frames)
						{
							if (!pool.ResolvedSprites.ContainsKey((id.Value, i, rs.Premultiplied, rs.CacheKey)))
							{
								allCached = false;
								break;
							}
						}

						if (!allCached)
							break;
					}

					if (allCached)
						fullyCachedFilenames.Add(filename);
				}

				foreach (var filename in fullyCachedFilenames)
				{
					var tokens = reservationsByFilename[filename];
					var id = sources[filename].Id.Value;
					var frameCount = pool.FrameCounts[id];
					foreach (var token in tokens)
					{
						if (!spriteReservations.TryGetValue(token, out var rs))
							continue;

						var resolved = new Sprite[frameCount];
						resolvedSprites[token] = resolved;

						var frames = rs.Frames.IsDefault ? Enumerable.Range(0, frameCount) : (IEnumerable<int>)rs.Frames;
						foreach (var i in frames)
						{
							var sprite = pool.ResolvedSprites[(id, i, rs.Premultiplied, rs.CacheKey)];
							pool.NoteUsed(sprite);
							resolved[i] = sprite;
						}

						cacheHits++;
					}

					reservationsByFilename.Remove(filename);
				}

				// SPRITE-POOL-KEY-01 part B: the one place where pool sessions are dropped. It runs on the loading screen
				// of a map load, after the pre-pass marked every session this map is served from and before anything is
				// packed. A file that loses some of its frames here is the partial case above: it is decoded again and
				// only its missing frames are packed.
				if (mapLoad)
				{
					(droppedSessions, droppedBytes) = pool.EvictToBudget();
					if (pool.BudgetBytes > 0 && pool.ResidentBytes > pool.BudgetBytes)
						Log.Write("perf", $"LoadReservations: sprite pool holds {pool.ResidentBytes / (1024 * 1024)} MiB in sessions the last " +
							$"{SpriteCachePool.ProtectedLoads} loads use, above the budget of {pool.BudgetBytes / (1024 * 1024)} MiB; nothing more can be dropped");
				}
			}

			var fileCount = reservationsByFilename.Count;

			// Deterministic wave order: insertion order of reservationsByFilename.
			var orderedFilenames = reservationsByFilename.Keys.ToList();

			var packageLocks = new ConcurrentDictionary<IReadOnlyPackage, object>();

			// Sprites with a source identity deduplicate through the pool's resolved-sprite cache, so new sprites
			// we pack become available for future loads. Everything else (no pool, a file with no identity, a
			// reservation with an UnpooledSpriteKey) deduplicates through a map that lives for this load only.
			// Both span all waves so sprites shared between files in different waves still deduplicate.
			var localSprites = new Dictionary<(string, int, bool, object), Sprite>(pool != null ? 0 : fileCount);

			var sessionStarted = false;
			var spritesPacked = 0;
			var overlayFiles = 0;
			var filesWithoutIdentity = 0;
			foreach (var filename in orderedFilenames)
			{
				var package = sources[filename].Package;
				if (package == null)
					filesWithoutIdentity++;
				else if (ReferenceEquals(package, overlay))
					overlayFiles++;
			}

			// Reuse the largest wave buffers. Clear frame references before decoding the next wave.
			var pendingResolve = new List<PendingSprite>();
			long[] packingOrder = [];

			// Interactive startup skips the usual blocking collections. Limit how much short-lived
			// frame data can accumulate before requesting a background collection between waves.
			const long CollectionInterval = 256L * 1024 * 1024;
			var lastCollection = Game.MenuLoading ? GC.GetTotalAllocatedBytes() : 0;

			// Load in bounded waves: decode, resolve and pack MaxFilesPerWave files at a time so the
			// decoded frame corpus (the dominant transient allocation during loading) stays a small
			// fraction of the whole sprite set instead of being held until every file is decoded.
			for (var waveStart = 0; waveStart < orderedFilenames.Count; waveStart += MaxFilesPerWave)
			{
				if (Game.StartupCancelled)
					return;

				var waveEnd = Math.Min(waveStart + MaxFilesPerWave, orderedFilenames.Count);

				// Phase A1: parallel I/O + decode for this wave only.
				// Per-package locks serialise access to non-thread-safe packages (ZipFile, MixFile) while
				// allowing files from different packages to be read and decoded in parallel.
				// The overlay package is locked like any other package (it is keyed by its instance).
				var fileFrames = new ConcurrentDictionary<string, ISpriteFrame[]>(StringComparer.Ordinal);

				using (new Support.PerfTimer($"LoadReservations.LoadFrames (wave files {waveStart + 1}-{waveEnd} of {orderedFilenames.Count}, parallel)"))
				{
					// Run Phase A1 on background threads so the main thread can keep the loading screen animated.
					// sources is only read here (every file of the wave was resolved above).
					var phase1 = Task.Run(() =>
						Parallel.For(waveStart, waveEnd, i =>
						{
							var filename = orderedFilenames[i];
							var (package, resolvedName, _) = sources[filename];
							if (package == null)
								return;

							var lockObj = packageLocks.GetOrAdd(package, _ => new object());
							Stream stream;
							lock (lockObj)
								stream = package.GetStream(resolvedName);

							if (stream == null)
								return;

							using (stream)
								if (Decode(stream, filename, loaders, modData?.StartupCache) is { } frames)
									fileFrames[filename] = frames;
						}));

					// Redraw periodically so the window doesn't go black while Phase A1 runs on background threads.
					try
					{
						while (!phase1.Wait(Game.MenuLoading ? 16 : 2000))
							modData?.LoadScreen?.Display();
					}
					finally
					{
						// Keep the source packages alive even if rendering the menu throws.
						if (!phase1.IsCompleted)
							phase1.GetAwaiter().GetResult();
					}
				}

				// Phase A2: serial post-processing — builds pendingResolve from the parallel-decoded frames.
				for (var i = waveStart; i < waveEnd; i++)
				{
					var filename = orderedFilenames[i];

					// Fall back to the full TryOpen search for any file the parallel pass didn't decode.
					// TryGetPackageContaining only searches the fileIndex; TryOpen has an additional
					// fallback that scans all mounted packages, which can find files that weren't indexed.
					// Frames read this way did not come from the resolved source, so they never enter the pool.
					var sourceId = sources[filename].Id;
					if (!fileFrames.TryGetValue(filename, out var loadedFrames))
					{
						loadedFrames = GetFrames(fileSystem, filename, loaders);
						sourceId = null;
					}

					if (pool != null && sourceId.HasValue && loadedFrames != null)
						pool.FrameCounts[sourceId.Value] = loadedFrames.Length;

					cacheMisses += QueueFile(filename, loadedFrames, sourceId, pendingResolve);
				}

				// Release this wave's decoded frames for collection before the next wave decodes.
				fileFrames.Clear();

				using (new Support.PerfTimer($"LoadReservations.BuildSheets (wave {pendingResolve.Count} sprites)"))
				{
					// When borrowing builders, start a fresh sheet for this session so we don't try to
					// mutate a sheet whose CPU buffer was released at the end of a previous LoadReservations.
					if (pool != null && !sessionStarted && pendingResolve.Count > 0)
					{
						foreach (var sb in SheetBuilders.Values)
							sb.BeginNewSession();

						sessionStarted = true;
					}

					Pack(pendingResolve, localSprites, ref packingOrder, modData?.LoadScreen);
				}

				spritesPacked += pendingResolve.Count;
				pendingResolve.Clear();
				if (Game.MenuLoading && GC.GetTotalAllocatedBytes() - lastCollection >= CollectionInterval)
				{
					GC.Collect(GC.MaxGeneration, GCCollectionMode.Forced, blocking: false, compacting: false);
					lastCollection = GC.GetTotalAllocatedBytes();
				}
			}

			foreach (var sb in SheetBuilders.Values)
				sb.Current?.ReleaseBuffer();

			spriteReservations.Clear();
			spriteReservations.TrimExcess();
			reservationsByFilename.Clear();
			reservationsByFilename.TrimExcess();
			sources.Clear();
			sources.TrimExcess();

			long totalBytes = 0;
			var sheetCount = 0;
			foreach (var sb in SheetBuilders.Values)
			{
				foreach (var s in sb.AllSheets)
				{
					sheetCount++;
					totalBytes += s.TextureBytes;
				}
			}

			Log.Write("perf", $"LoadReservations: hits={cacheHits} misses={cacheMisses} packed={spritesPacked}, {sheetCount} resident sheets, " +
				$"{totalBytes / (1024 * 1024)} MiB total, overlay files={overlayFiles}, files without identity={filesWithoutIdentity}" +
				(pool != null ? $", pool sessions={pool.SessionCount} ({pool.ResidentBytes / (1024 * 1024)} MiB), " +
					$"dropped sessions={droppedSessions} ({droppedBytes / (1024 * 1024)} MiB)" : ""));
		}

		int QueueFile(string filename, ISpriteFrame[] loadedFrames, SpriteSourceId? sourceId, List<PendingSprite> pendingResolve)
		{
			var count = 0;
			foreach (var token in reservationsByFilename[filename])
			{
				if (!spriteReservations.TryGetValue(token, out var rs))
					continue;

				count++;
				if (loadedFrames == null)
				{
					resolvedSprites[token] = null;
					missingFiles[token] = (filename, rs.Location);
					continue;
				}

				var resolved = new Sprite[loadedFrames.Length];
				resolvedSprites[token] = resolved;
				if (!rs.Frames.IsDefault && rs.Frames.Any(i => i >= loadedFrames.Length))
					throw new InvalidOperationException($"{rs.Location}: {filename} does not contain frames: " +
						string.Join(',', rs.Frames.Where(f => f >= loadedFrames.Length)));

				var frames = !rs.Frames.IsDefault ? rs.Frames : Enumerable.Range(0, loadedFrames.Length);
				var total = !rs.Frames.IsDefault ? rs.Frames.Length : loadedFrames.Length;

				// Only a file with a source identity, reserved with a poolable key, goes through the pool.
				var poolSource = pool != null && !IsUnpooled(rs.CacheKey) ? sourceId : null;

				var j = 0;
				foreach (var index in frames)
				{
					var frame = loadedFrames[index];
					if (rs.AdjustFrame != null)
						frame = rs.AdjustFrame(frame, j++, total);
					pendingResolve.Add(new PendingSprite(filename, poolSource, index, rs.Premultiplied, rs.CacheKey, frame, resolved));
				}
			}

			return count;
		}

		void Pack(List<PendingSprite> pendingResolve, Dictionary<(string Filename, int Frame, bool Premultiplied, object CacheKey), Sprite> localSprites,
			ref long[] packingOrder, ILoadScreen screen)
		{
			// Sort compact keys instead of copying every pending record into an OrderBy buffer.
			// The original index breaks height ties, preserving atlas positions and first-wins cache keys.
			if (packingOrder.Length < pendingResolve.Count)
				packingOrder = new long[pendingResolve.Count];

			for (var i = 0; i < pendingResolve.Count; i++)
				packingOrder[i] = ((long)pendingResolve[i].Frame.Size.Height << 32) | (uint)i;

			Array.Sort(packingOrder, 0, pendingResolve.Count);
			for (var i = 0; i < pendingResolve.Count; i++)
			{
				var (filename, poolSource, frameIndex, premultiplied, cacheKey, frame, spritesForToken) =
					pendingResolve[unchecked((int)packingOrder[i])];
				var packed = poolSource.HasValue
					? GetOrPackSprite(pool.ResolvedSprites, (poolSource.Value, frameIndex, premultiplied, cacheKey), frame, premultiplied)
					: GetOrPackSprite(localSprites, (filename, frameIndex, premultiplied, cacheKey), frame, premultiplied);

				// A new sheet joins this load's session. A sprite from an earlier session keeps it in use.
				// Sprites that bypass the pool sit on the same shared sheets, so they are counted too.
				pool?.NoteUsed(packed);
				spritesForToken[frameIndex] = packed;

				screen?.Display();
			}
		}

		// The initial shellmap has its own builders. Its demand-driven order cannot
		// change the contents, lifetimes or eviction policy of a later game's atlas pool.
		internal void DeferShellmapSprites(StartupCache cache)
		{
			if (pool != null || shellmapFiles != null || resolvedSprites.Count > 0)
				throw new InvalidOperationException("Deferred loading requires a fresh, private shellmap sprite cache.");

			shellmapCache = cache;
			shellmapFileCount = reservationsByFilename.Count;
			shellmapFiles = new string[nextReservationToken];
			foreach (var (filename, tokens) in reservationsByFilename)
				foreach (var token in tokens)
					shellmapFiles[token] = filename;
		}

		void LoadShellmapFile(string filename)
		{
			// One file can supply many animations, offsets, remaps and masks. Decode
			// once and satisfy all its reservations, even those requested later.
			var (package, name, _) = Resolve(filename);
			ISpriteFrame[] frames = null;
			using (var stream = package?.GetStream(name))
				if (stream != null)
					frames = Decode(stream, filename, loaders, shellmapCache);

			frames ??= GetFrames(fileSystem, filename, loaders);
			var pending = new List<PendingSprite>();
			QueueFile(filename, frames, null, pending);
			long[] order = [];

			// Late requests can originate in a live draw. Never run a loading screen
			// or pump input from here. Keep the two current sheet buffers appendable.
			Pack(pending, [], ref order, null);
			shellmapSprites += pending.Count;

			foreach (var token in reservationsByFilename[filename])
			{
				shellmapFiles[token] = null;
				spriteReservations.Remove(token);
			}

			reservationsByFilename.Remove(filename);
			sources.Remove(filename);
		}

		internal void PrepareShellmapTextures()
		{
			if (shellmapFiles == null)
				return;

			foreach (var builder in SheetBuilders.Values)
			{
				builder.Current?.GetTexture();
				Game.PumpStartupMenu();
			}

			LogShellmapUsage("ready");
		}

		void LogShellmapUsage(string stage)
		{
			var sheets = SheetBuilders.Values.SelectMany(b => b.AllSheets).ToArray();
			Log.Write("perf", $"Startup.ShellmapSprites {stage} files={shellmapFileCount - reservationsByFilename.Count}/{shellmapFileCount} " +
				$"packed={shellmapSprites} sheets={sheets.Length} capacity={sheets.Sum(s => s.TextureBytes)}");
		}

		// The packing loop visits every requested frame, including duplicates. Avoid a capturing factory per lookup.
		Sprite GetOrPackSprite<TKey>(Dictionary<TKey, Sprite> cache, TKey key, ISpriteFrame frame, bool premultiplied)
		{
			if (!cache.TryGetValue(key, out var sprite))
			{
				var builder = SheetBuilders[SheetBuilder.FrameTypeToSheetType(frame.Type)];
				sprite = builder.Add(frame, premultiplied);
				cache.Add(key, sprite);
			}

			return sprite;
		}

		public Sprite[] ResolveSprites(int token)
		{
			if (shellmapFiles != null && (uint)token < (uint)shellmapFiles.Length && shellmapFiles[token] is { } file)
				LoadShellmapFile(file);

			if (!resolvedSprites.Remove(token, out var resolved))
				throw new InvalidOperationException($"{nameof(token)} {token} has either already been resolved, or was never reserved via {nameof(ReserveSprites)}");

			// Reclaim the table once, after the last token, instead of repeatedly rehashing live entries.
			if (resolvedSprites.Count == 0 && shellmapFiles == null)
				resolvedSprites.TrimExcess();

			if (missingFiles.TryGetValue(token, out var r))
				throw new FileNotFoundException($"{r.Location}: {r.Filename} not found", r.Filename);

			return resolved;
		}

		public IEnumerable<(string Filename, MiniYamlNode.SourceLocation Location)> MissingFiles => missingFiles.Values.ToHashSet();

		public void Dispose()
		{
			// Shared builders are owned and disposed by the pool, not by us.
			if (pool != null)
				return;

			if (shellmapFiles != null)
			{
				LogShellmapUsage("dispose");
				shellmapFiles = null;
				shellmapCache = null;
				spriteReservations.Clear();
				spriteReservations.TrimExcess();
				reservationsByFilename.Clear();
				reservationsByFilename.TrimExcess();
				resolvedSprites.Clear();
				resolvedSprites.TrimExcess();
				foreach (var builder in SheetBuilders.Values)
					builder.BeginNewSession();
			}

			foreach (var sb in SheetBuilders.Values)
				sb.Dispose();
		}
	}
}
