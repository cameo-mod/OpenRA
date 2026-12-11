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

		public void Dispose()
		{
			foreach (var sb in sheetBuilders.Values)
				sb.Dispose();

			sheetBuilders.Clear();
			ResolvedSprites.Clear();
			FrameCounts.Clear();
		}
	}
}
