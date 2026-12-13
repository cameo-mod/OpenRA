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
using System.Linq;
using System.Runtime.CompilerServices;
using OpenRA.FileSystem;

namespace OpenRA.Graphics
{
	/// <summary>
	/// SPRITE-POOL-KEY-01: where a sprite file really comes from. Two files with the same name but a different
	/// source never share a pool entry.
	/// A file in a package of the mod file system is identified by the package instance (compared by reference;
	/// those packages live as long as ModData) and its resolved name.
	/// A file in an overlay package (a map's own package, which is recreated on every map load) is identified
	/// by its name, byte length and content hash.
	/// </summary>
	public readonly struct SpriteSourceId : IEquatable<SpriteSourceId>
	{
		readonly IReadOnlyPackage package;
		readonly string name;
		readonly long length;
		readonly string contentHash;

		public SpriteSourceId(IReadOnlyPackage package, string resolvedName)
		{
			this.package = package ?? throw new ArgumentNullException(nameof(package));
			name = resolvedName;
			length = -1;
			contentHash = null;
		}

		public SpriteSourceId(string name, long length, string contentHash)
		{
			package = null;
			this.name = name;
			this.length = length;
			this.contentHash = contentHash ?? throw new ArgumentNullException(nameof(contentHash));
		}

		public bool Equals(SpriteSourceId other)
		{
			return ReferenceEquals(package, other.package)
				&& length == other.length
				&& string.Equals(name, other.name, StringComparison.Ordinal)
				&& string.Equals(contentHash, other.contentHash, StringComparison.Ordinal);
		}

		public override bool Equals(object obj) { return obj is SpriteSourceId other && Equals(other); }

		public override int GetHashCode()
		{
			return HashCode.Combine(
				package != null ? RuntimeHelpers.GetHashCode(package) : 0,
				name != null ? StringComparer.Ordinal.GetHashCode(name) : 0,
				length,
				contentHash != null ? StringComparer.Ordinal.GetHashCode(contentHash) : 0);
		}

		public static bool operator ==(SpriteSourceId left, SpriteSourceId right) { return left.Equals(right); }
		public static bool operator !=(SpriteSourceId left, SpriteSourceId right) { return !left.Equals(right); }

		public override string ToString()
		{
			return package != null ? $"{package.Name}|{name}" : $"overlay|{name}#{length}:{contentHash}";
		}
	}

	/// <summary>
	/// SPRITE-POOL-KEY-01: a cache key for a file that has no source identity. A reservation that carries it
	/// never reads or writes the cross-map pool; it still deduplicates by file name inside one load.
	/// </summary>
	public sealed class UnpooledSpriteKey : IEquatable<UnpooledSpriteKey>
	{
		readonly string filename;

		public UnpooledSpriteKey(string filename)
		{
			this.filename = filename;
		}

		public bool Equals(UnpooledSpriteKey other) { return other != null && string.Equals(filename, other.filename, StringComparison.Ordinal); }
		public override bool Equals(object obj) { return Equals(obj as UnpooledSpriteKey); }
		public override int GetHashCode() { return filename != null ? StringComparer.Ordinal.GetHashCode(filename) : 0; }
	}

	// Persistent cross-map sprite cache. When supplied to a SpriteCache, holds SheetBuilders
	// and resolved sprite atlases alive across map transitions so that subsequent loads can
	// skip file I/O and atlas packing for sprites already cached.
	public sealed class SpriteCachePool : IDisposable
	{
		/// <summary>
		/// A session is never dropped while one of the last ProtectedLoads loads used it: the load that is running, and
		/// the one before it (whose world may still hold its sprites while the next map is prepared).
		/// </summary>
		public const int ProtectedLoads = 2;

		readonly int bgraSheetSize;
		readonly int indexedSheetSize;
		readonly int bgraSheetMargin;
		readonly int indexedSheetMargin;

		readonly Dictionary<SheetType, SheetBuilder> sheetBuilders = [];

		// The Source identifies the file's real origin (never the bare file name: a map may ship a different file
		// under the same name). The CacheKey identifies the logical transformation applied to a sprite. It is either
		// the AdjustFrame delegate itself (for callers without captured state) or a stable value type provided by the
		// caller (e.g. a ValueTuple of the captured fields) so equivalent reservations across map loads compare equal.
		public readonly Dictionary<
			(SpriteSourceId Source, int FrameIndex, bool Premultiplied, object CacheKey),
			Sprite> ResolvedSprites = [];

		// Total number of frames in each file. Lets cross-map checks determine "all needed frames cached?"
		// without opening the file again, even for reservations that wanted all frames (Frames == null).
		public readonly Dictionary<SpriteSourceId, int> FrameCounts = [];

		// SPRITE-POOL-KEY-01 part B: a sprite cannot be removed from an atlas, so the unit of eviction is the group of
		// sheets that one load opened (a session). LastUsedLoad is the last load that packed into it or was served from it.
		sealed class Session
		{
			public readonly int Id;
			public readonly List<Sheet> Sheets = [];
			public long Bytes;
			public int LastUsedLoad;

			public Session(int id) { Id = id; }
		}

		readonly List<Session> sessions = [];
		readonly Dictionary<Sheet, Session> sessionsBySheet = new(ReferenceEqualityComparer.Instance);
		Session currentSession;
		Sheet lastUsedSheet;
		int nextSessionId = 1;

		/// <summary>Resident sheet bytes above which a map load may drop old sessions. 0 or less = no limit (nothing is ever dropped).</summary>
		public long BudgetBytes { get; set; }

		/// <summary>Number of loads that used this pool. One per SpriteCache.LoadReservations.</summary>
		public int LoadCounter { get; private set; }

		public int SessionCount => sessions.Count;

		/// <summary>Bytes of all sheets that belong to a session: width x height x channels.</summary>
		public long ResidentBytes
		{
			get
			{
				long total = 0;
				foreach (var s in sessions)
					total += s.Bytes;

				return total;
			}
		}

		public SpriteCachePool(int bgraSheetSize, int indexedSheetSize, int bgraSheetMargin = 1, int indexedSheetMargin = 1)
		{
			this.bgraSheetSize = bgraSheetSize;
			this.indexedSheetSize = indexedSheetSize;
			this.bgraSheetMargin = bgraSheetMargin;
			this.indexedSheetMargin = indexedSheetMargin;
		}

		public SheetBuilder GetOrCreateSheetBuilder(SheetType type)
		{
			if (sheetBuilders.TryGetValue(type, out var sb))
				return sb;

			sb = type switch
			{
				SheetType.BGRA => new SheetBuilder(SheetType.BGRA, bgraSheetSize, bgraSheetMargin),
				SheetType.Indexed => new SheetBuilder(SheetType.Indexed, indexedSheetSize, indexedSheetMargin),
				_ => throw new ArgumentException($"Unknown sheet type {type}", nameof(type))
			};

			sheetBuilders[type] = sb;
			return sb;
		}

		public IReadOnlyDictionary<SheetType, SheetBuilder> SheetBuilders => sheetBuilders;

		/// <summary>Start of one SpriteCache.LoadReservations. Sheets packed from now on form a new session.</summary>
		public void BeginLoad()
		{
			LoadCounter++;
			currentSession = null;
			lastUsedSheet = null;
		}

		/// <summary>
		/// The running load uses this sprite (served from the pool, or packed just now). A sheet that is not yet in a
		/// session joins the session of the running load.
		/// </summary>
		public void NoteUsed(Sprite sprite)
		{
			var sheet = sprite?.Sheet;
			if (sheet == null || ReferenceEquals(sheet, lastUsedSheet))
				return;

			lastUsedSheet = sheet;
			if (!sessionsBySheet.TryGetValue(sheet, out var session))
			{
				if (currentSession == null)
				{
					currentSession = new Session(nextSessionId++);
					sessions.Add(currentSession);
				}

				session = currentSession;
				session.Sheets.Add(sheet);
				session.Bytes += (long)sheet.Size.Width * sheet.Size.Height * (sheet.Type == SheetType.BGRA ? 4 : 1);
				sessionsBySheet[sheet] = session;
			}

			session.LastUsedLoad = LoadCounter;
		}

		/// <summary>The last load that used the session of this sheet, or -1 when the sheet is in no session.</summary>
		public int LastUsedLoadOf(Sheet sheet)
		{
			return sheet != null && sessionsBySheet.TryGetValue(sheet, out var session) ? session.LastUsedLoad : -1;
		}

		/// <summary>
		/// Drops the least recently used sessions until the resident bytes fit the budget. A session used by one of the
		/// last ProtectedLoads loads is never dropped, so the result can stay above the budget (the caller logs that).
		/// Dropping a session disposes its sheets, removes them from their builder and removes every pooled sprite on them.
		/// A source that has no pooled sprite left also loses its FrameCounts entry, so the pool does not keep keys (and
		/// through them package instances) of files it no longer holds; such a file is simply decoded again.
		/// Only SpriteCache.LoadReservations calls this, on a map load, after its pool pre-pass.
		/// </summary>
		public (int Sessions, long Bytes) EvictToBudget()
		{
			if (BudgetBytes <= 0)
				return (0, 0);

			var resident = ResidentBytes;
			if (resident <= BudgetBytes)
				return (0, 0);

			List<Session> drop = null;
			long dropBytes = 0;
			foreach (var session in sessions.OrderBy(s => s.LastUsedLoad).ThenBy(s => s.Id))
			{
				if (resident - dropBytes <= BudgetBytes || LoadCounter - session.LastUsedLoad < ProtectedLoads)
					break;

				(drop ??= []).Add(session);
				dropBytes += session.Bytes;
			}

			if (drop == null)
				return (0, 0);

			var sheets = new HashSet<Sheet>(ReferenceEqualityComparer.Instance);
			foreach (var session in drop)
			{
				foreach (var sheet in session.Sheets)
				{
					sheets.Add(sheet);
					sessionsBySheet.Remove(sheet);
				}

				sessions.Remove(session);
			}

			var deadKeys = new List<(SpriteSourceId Source, int FrameIndex, bool Premultiplied, object CacheKey)>();
			foreach (var kv in ResolvedSprites)
				if (sheets.Contains(kv.Value.Sheet))
					deadKeys.Add(kv.Key);

			foreach (var key in deadKeys)
				ResolvedSprites.Remove(key);

			var liveSources = new HashSet<SpriteSourceId>();
			foreach (var (keySource, _, _, _) in ResolvedSprites.Keys)
				liveSources.Add(keySource);

			var deadSources = new List<SpriteSourceId>();
			foreach (var source in FrameCounts.Keys)
				if (!liveSources.Contains(source))
					deadSources.Add(source);

			foreach (var source in deadSources)
				FrameCounts.Remove(source);

			foreach (var sb in sheetBuilders.Values)
				sb.ReleaseSheets(sheets);

			lastUsedSheet = null;
			return (drop.Count, dropBytes);
		}

		public void Dispose()
		{
			foreach (var sb in sheetBuilders.Values)
				sb.Dispose();

			sheetBuilders.Clear();
			ResolvedSprites.Clear();
			FrameCounts.Clear();
			sessions.Clear();
			sessionsBySheet.Clear();
			currentSession = null;
			lastUsedSheet = null;
		}
	}
}
