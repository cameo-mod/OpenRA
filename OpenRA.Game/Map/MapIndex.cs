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
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using OpenRA.FileSystem;

namespace OpenRA
{
	/// <summary>
	/// MAPCACHE-INDEX-01 (plan 02, option A): a persistent index of map UIDs, checked by file stat signature.
	/// It is a cache only. It stores the UID of each map folder entry and the signature of the files the UID reads;
	/// the metadata is still parsed on every start. Any problem with the file means a full scan, never a wrong UID.
	/// </summary>
	public sealed class MapIndex
	{
		/// <summary>Bump by hand whenever Map.ComputeUID's inputs or hash change. A mismatch discards the whole index.</summary>
		public const int SchemaVersion = 1;

		const uint Magic = 0x58494D43; // "CMIX" little-endian

		/// <summary>An entry whose newest input mtime is within this window of the time it was hashed is not trusted (the racy-stat guard).</summary>
		public static readonly TimeSpan RacyWindow = TimeSpan.FromSeconds(2);

		sealed record Entry(string Signature, string Uid, long NewestMtimeTicks, long HashedAtTicks);

		readonly Dictionary<string, Entry> entries = new(StringComparer.Ordinal);
		readonly HashSet<string> seen = new(StringComparer.Ordinal);
		bool dirty;

		public int Hits { get; private set; }
		public int Misses { get; private set; }

		/// <summary>True when an existing file was found but discarded (bad magic, schema, length, checksum or parse error).</summary>
		public bool Discarded { get; private set; }

		/// <summary>Entries whose stored UID disagreed with a fresh hash in verify mode (each one is corrected, never trusted).</summary>
		public int VerifyMismatches { get; private set; }

		/// <summary>
		/// DEV verify mode (MAPCACHE-INDEX-01 section 6): every trusted entry is also hashed and compared. Debug builds only, and only when the
		/// environment variable OPENRA_MAP_INDEX_VERIFY is "1". Release builds have it off, always.
		/// The verify evidence comes from a Debug build of the engine with that variable set; a Release build has no verify mode to report.
		/// </summary>
		public static bool VerifyAll =
#if DEBUG
			Environment.GetEnvironmentVariable("OPENRA_MAP_INDEX_VERIFY") == "1";
#else
			false;
#endif

		public static MapIndex Load(string path)
		{
			var index = new MapIndex();
			if (string.IsNullOrEmpty(path) || !File.Exists(path))
				return index;

			try
			{
				var bytes = File.ReadAllBytes(path);
				if (bytes.Length < 32 + 4 + 4)
					throw new InvalidDataException("index too short");

				var bodyLength = bytes.Length - 32;
				var body = bytes.AsSpan(0, bodyLength);
				var checksum = SHA256.HashData(body);
				if (!checksum.AsSpan().SequenceEqual(bytes.AsSpan(bodyLength)))
					throw new InvalidDataException("checksum");

				using var reader = new BinaryReader(new MemoryStream(bytes, 0, bodyLength, writable: false), Encoding.UTF8, leaveOpen: false);
				if (reader.ReadUInt32() != Magic)
					throw new InvalidDataException("magic");
				if (reader.ReadInt32() != SchemaVersion)
					throw new InvalidDataException("schema");

				var count = reader.ReadInt32();
				for (var i = 0; i < count; i++)
				{
					var key = reader.ReadString();
					var signature = reader.ReadString();
					var uid = reader.ReadString();
					var newest = reader.ReadInt64();
					var hashedAt = reader.ReadInt64();
					index.entries[key] = new Entry(signature, uid, newest, hashedAt);
				}
			}
			catch (Exception)
			{
				// A cache: losing it only costs the hashing. Start empty and let the caller write a fresh file.
				index.entries.Clear();
				index.Discarded = true;
			}

			return index;
		}

		/// <summary>
		/// Returns the UID for one map entry. A valid, non-racy entry with the same signature is a hit; anything else calls
		/// <paramref name="computeUid"/> and stores the result. A null signature means the entry cannot be checked (not a folder package): always computed.
		/// </summary>
		public string ResolveUid(string key, string signature, long newestMtimeTicks, Func<string> computeUid)
		{
			if (signature == null)
				return computeUid();

			seen.Add(key);
			var known = entries.TryGetValue(key, out var entry) && entry.Signature == signature && !Racy(entry.NewestMtimeTicks, entry.HashedAtTicks);
			if (known && !VerifyAll)
			{
				Hits++;
				return entry.Uid;
			}

			var hashedAt = DateTime.UtcNow.Ticks;
			var uid = computeUid();
			Misses++;
			if (known && uid != entry.Uid)
				VerifyMismatches++;
			entries[key] = new Entry(signature, uid, newestMtimeTicks, hashedAt);
			dirty = true;
			return uid;
		}

		/// <summary>Racy: the newest input was modified within the window of the moment its UID was hashed, so the stat cannot prove the hash current.</summary>
		public static bool Racy(long newestMtimeTicks, long hashedAtTicks) =>
			newestMtimeTicks >= hashedAtTicks - RacyWindow.Ticks;

		/// <summary>Writes the entries seen in this run (deleted maps drop out). Tmp file, then rename over. Failure is reported and ignored.</summary>
		public bool Save(string path, Action<string> log = null)
		{
			if (string.IsNullOrEmpty(path))
				return false;

			if (!dirty && !Discarded && seen.Count == entries.Count)
				return true;

			try
			{
				var dir = Path.GetDirectoryName(path);
				if (!string.IsNullOrEmpty(dir))
					Directory.CreateDirectory(dir);

				byte[] body;
				using (var ms = new MemoryStream())
				using (var writer = new BinaryWriter(ms, Encoding.UTF8, leaveOpen: true))
				{
					writer.Write(Magic);
					writer.Write(SchemaVersion);
					var live = entries.Where(kv => seen.Contains(kv.Key)).OrderBy(kv => kv.Key, StringComparer.Ordinal).ToList();
					writer.Write(live.Count);
					foreach (var kv in live)
					{
						writer.Write(kv.Key);
						writer.Write(kv.Value.Signature);
						writer.Write(kv.Value.Uid);
						writer.Write(kv.Value.NewestMtimeTicks);
						writer.Write(kv.Value.HashedAtTicks);
					}

					writer.Flush();
					body = ms.ToArray();
				}

				var file = body.Concat(SHA256.HashData(body)).ToArray();
				var tmp = path + ".tmp";
				File.WriteAllBytes(tmp, file);
				File.Move(tmp, path, overwrite: true);
				dirty = false;
				return true;
			}
			catch (Exception e)
			{
				log?.Invoke("Map index not written (the maps are still loaded): " + e.Message);
				return false;
			}
		}

		/// <summary>
		/// The stat signature of a map folder entry: every top-level file of the entry, its name, length and mtime, plus the entry's name list.
		/// A folder map is checked file by file (editing a file does not change the folder's mtime). A zip map is checked by its file.
		/// Returns null when the package is not a plain folder (the index is not used for it).
		/// </summary>
		public static string SignatureOf(IReadOnlyPackage package, string map, out long newestMtimeTicks)
		{
			newestMtimeTicks = 0;
			if (package is not Folder folder)
				return null;

			var path = Path.Combine(folder.Name, map);
			var sb = new StringBuilder();
			if (Directory.Exists(path))
			{
				var files = Directory.GetFiles(path, "*", SearchOption.TopDirectoryOnly).OrderBy(f => f, StringComparer.Ordinal).ToArray();
				var names = Directory.GetDirectories(path, "*", SearchOption.TopDirectoryOnly).Select(d => Path.GetFileName(d) + "/")
					.Concat(files.Select(Path.GetFileName)).OrderBy(n => n, StringComparer.Ordinal);
				sb.Append("dir;").Append(string.Join("\n", names)).Append(';');
				foreach (var file in files)
				{
					var info = new FileInfo(file);
					sb.Append(info.Name).Append('|').Append(info.Length).Append('|').Append(info.LastWriteTimeUtc.Ticks).Append(';');
					newestMtimeTicks = Math.Max(newestMtimeTicks, info.LastWriteTimeUtc.Ticks);
				}

				return sb.ToString();
			}

			if (File.Exists(path))
			{
				var info = new FileInfo(path);
				newestMtimeTicks = info.LastWriteTimeUtc.Ticks;
				return "zip;" + info.Name + "|" + info.Length + "|" + newestMtimeTicks;
			}

			return null;
		}

		/// <summary>
		/// For editable installations, validate the package bytes even when the size and timestamps
		/// were preserved. Loose maps use the normal UID computation over their actual component files.
		/// </summary>
		internal static string ContentSignatureOf(IReadOnlyPackage package, string map, out long newestMtimeTicks)
		{
			newestMtimeTicks = 0;
			if (package is not Folder folder)
				return null;

			var path = Path.Combine(folder.Name, map);
			if (!File.Exists(path))
				return null;

			try
			{
				newestMtimeTicks = File.GetLastWriteTimeUtc(path).Ticks;
				using var file = File.OpenRead(path);
				return "zip-sha256;" + Convert.ToHexString(SHA256.HashData(file));
			}
			catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
			{
				return null;
			}
		}

		/// <summary>The support-directory location of the index for one mod. Callers pass the mod id, so each mod has its own file.</summary>
		public static string PathFor(string modId) =>
			Path.Combine(Platform.SupportDir, "mapindex", modId ?? "unknown", "maps.index");
	}
}
