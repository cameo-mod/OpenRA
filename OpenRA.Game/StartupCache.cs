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
using System.Buffers;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace OpenRA
{
	/// <summary>
	/// Disposable, content-addressed startup data. Only the launcher that opts in creates this store.
	/// No entry is required to boot a mod. A failed lookup always goes back to the original asset.
	/// </summary>
	public sealed class StartupCache : IDisposable
	{
		const int HashSize = 32;
		const int MaxPayload = 64 * 1024 * 1024;
		const int MaxLimitMiB = 16384;
		const string Suffix = ".ora-cache";

		static readonly SearchValues<char> HexDigits = SearchValues.Create("0123456789ABCDEF");
		static readonly string Revision = $"startup-v1:{typeof(StartupCache).Assembly.ManifestModule.ModuleVersionId:N}";
		readonly string directory;
		readonly object gate = new();
		readonly object maintenanceGate = new();
		volatile Task maintenance = Task.CompletedTask;
		readonly Queue<string> oldest = [];
		readonly Dictionary<string, long> sizes = new(StringComparer.Ordinal);
		long hits;
		long misses;
		int yamlHits;
		int yamlAttempts;
		int mapHits;
		int mapAttempts;
		int spriteHits;
		int spriteAttempts;
		long stored;
		long reportedSize;
		long limit;
		FileStream owner;
		volatile bool indexed;
		bool disposed;

		/// <summary>Use a private directory. A zero limit disables both reads and writes.</summary>
		public StartupCache(string directory, int limitMiB)
		{
			this.directory = directory;
			SetLimit(limitMiB);
		}

		static long Bytes(int limitMiB) => Math.Clamp(limitMiB, 0, MaxLimitMiB) * 1048576L;

		public bool Available { get; private set; } = true;
		public bool Updating => !maintenance.IsCompleted;
		public bool CanClear => !Updating && owner != null;
		public bool Enabled => !Updating && Interlocked.Read(ref limit) > 0;
		public long Hits => Interlocked.Read(ref hits);
		public long Misses => Interlocked.Read(ref misses);

		// A checksum hit alone does not prove the decoder accepted the cached data.
		internal void RecordYaml(bool isMap, bool hit)
		{
			if (isMap)
			{
				Interlocked.Increment(ref mapAttempts);
				if (hit)
					Interlocked.Increment(ref mapHits);
			}
			else
			{
				Interlocked.Increment(ref yamlAttempts);
				if (hit)
					Interlocked.Increment(ref yamlHits);
			}
		}

		internal void RecordSprites(bool hit)
		{
			Interlocked.Increment(ref spriteAttempts);
			if (hit)
				Interlocked.Increment(ref spriteHits);
		}

		internal string Summary => $"yaml={yamlHits}/{yamlAttempts} maps={mapHits}/{mapAttempts} sprites={spriteHits}/{spriteAttempts} bytes={Size}";

		/// <summary>Last completed size of recognized entries. Reading this never opens files or waits for cleanup.</summary>
		public long Size => Interlocked.Read(ref reportedSize);

		/// <summary>Key a format-specific entry by the actual bytes selected by the mod's filesystem.</summary>
		public static string Key(string category, string identity, ReadOnlySpan<byte> source)
		{
			using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
			hasher.AppendData(Encoding.UTF8.GetBytes($"{Revision}:{category.Length}:{category}:{identity.Length}:{identity}:"));
			hasher.AppendData(source);
			return Convert.ToHexString(hasher.GetHashAndReset());
		}

		static bool ValidKey(string key) => key is { Length: 64 } && key.AsSpan().IndexOfAnyExcept(HexDigits) < 0;

		static bool IsStorageError(Exception ex) => ex is IOException or UnauthorizedAccessException or System.Security.SecurityException;

		static byte[] Checksum(string key, ReadOnlySpan<byte> payload)
		{
			using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
			hash.AppendData(Convert.FromHexString(key));
			hash.AppendData(payload);
			return hash.GetHashAndReset();
		}

		/// <summary>Read one bounded entry. A missing, truncated, swapped or damaged file is a cache miss.</summary>
		public byte[] Read(string key)
		{
			if (!Enabled || !indexed || !ValidKey(key))
				return null;

			try
			{
				var path = Path.Combine(directory, key + Suffix);
				if (File.Exists(path))
				{
					using var file = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
					if (file.Length is > HashSize and <= MaxPayload + HashSize)
					{
						var payload = new byte[(int)file.Length - HashSize];
						Span<byte> checksum = stackalloc byte[HashSize];
						file.ReadExactly(checksum);
						file.ReadExactly(payload);
						if (checksum.SequenceEqual(Checksum(key, payload)))
						{
							Interlocked.Increment(ref hits);
							return payload;
						}
					}
				}
			}
			catch (Exception ex) when (IsStorageError(ex)) { }

			Interlocked.Increment(ref misses);
			return null;
		}

		/// <summary>Publish a complete entry with an atomic rename in the cache directory.</summary>
		public void Write(string key, ReadOnlySpan<byte> payload)
		{
			if (!Enabled || !ValidKey(key) || payload.Length is 0 or > MaxPayload)
				return;

			var length = payload.Length + HashSize;
			if (length > Interlocked.Read(ref limit))
				return;

			var checksum = Checksum(key, payload);
			lock (gate)
			{
				if (!Enabled || length > limit || !indexed)
					return;

				var path = Path.Combine(directory, key + Suffix);
				var temp = Path.Combine(directory, $"{Guid.NewGuid():N}.ora-part");
				try
				{
					Directory.CreateDirectory(directory);
					using (var file = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
					{
						file.Write(checksum);
						file.Write(payload);
					}

					File.Move(temp, path, true);
					if (sizes.TryGetValue(key, out var previous))
						stored -= previous;
					else
						oldest.Enqueue(key);

					sizes[key] = length;
					stored += length;
					Trim(limit);
				}
				catch (Exception ex) when (IsStorageError(ex))
				{
					TryDelete(temp);
				}
			}
		}

		/// <summary>Schedule disk work without blocking input. No cache access is required while it drains.</summary>
		public Task SetLimitAsync(int limitMiB) => ScheduleMaintenance(() => SetLimit(limitMiB));
		public Task ClearAsync() => ScheduleMaintenance(Clear);

		Task ScheduleMaintenance(Action action)
		{
			lock (maintenanceGate)
			{
				if (disposed)
					return Task.CompletedTask;

				// Preserve order even if Settings is closed, reset or reopened mid-update.
				var previous = maintenance;
				maintenance = Task.Run(async () =>
				{
					await previous.ConfigureAwait(false);
					action();
				});

				return maintenance;
			}
		}

		/// <summary>Apply the configured budget and evict the oldest entries first.</summary>
		internal void SetLimit(int limitMiB)
		{
			lock (gate)
			{
				if (disposed)
					return;

				// One owner maintains the budget, including when two clients share a profile.
				// A second client continues uncached and cannot trim or clear another client's data.
				if (owner == null)
				{
					if (limitMiB <= 0 && !Directory.Exists(directory))
						return;

					try
					{
						var folder = Directory.CreateDirectory(directory);
						if (folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
						{
							Available = false;
							return;
						}

						owner = new FileStream(Path.Combine(directory, "startup.lock"), FileMode.OpenOrCreate,
							FileAccess.ReadWrite, FileShare.None, 1);
					}
					catch (Exception ex) when (IsStorageError(ex))
					{
						Available = false;
						return;
					}
				}

				ApplyLimit(Bytes(limitMiB));
			}
		}

		/// <summary>Clear this session's files and suspend caching until the next launch or limit change.</summary>
		internal void Clear()
		{
			lock (gate)
			{
				if (owner == null)
					return;

				// Sprite workers can still be finishing while the settings dialog is open.
				indexed = false;
				ApplyLimit(0);
			}
		}

		void ApplyLimit(long target)
		{
			// A partial directory listing must never be treated as the complete budget.
			// Only a new maintenance request may retry the scan, together with its trim.
			Available = EnsureIndex();
			Interlocked.Exchange(ref limit, Available ? target : 0);
			if (Available)
				Trim(target);
			else
			{
				oldest.Clear();
				sizes.Clear();
				stored = 0;
				Interlocked.Exchange(ref reportedSize, 0);
			}
		}

		bool EnsureIndex()
		{
			if (indexed)
				return true;

			oldest.Clear();
			sizes.Clear();
			stored = 0;
			try
			{
				var folder = new DirectoryInfo(directory);
				if (!folder.Exists || folder.Attributes.HasFlag(FileAttributes.ReparsePoint))
					return false;

				foreach (var file in folder.EnumerateFiles("*" + Suffix).OrderBy(f => f.LastWriteTimeUtc))
				{
					var key = Path.GetFileNameWithoutExtension(file.Name);
					if (!ValidKey(key) || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
						continue;

					sizes[key] = file.Length;
					stored += file.Length;
					oldest.Enqueue(key);
				}

				// An interrupted writer can leave a private temporary file behind.
				var cutoff = DateTime.UtcNow.AddDays(-1);
				foreach (var file in folder.EnumerateFiles("*.ora-part"))
					if (file.LastWriteTimeUtc < cutoff && Guid.TryParseExact(Path.GetFileNameWithoutExtension(file.Name), "N", out _))
						TryDelete(file.FullName);

				indexed = true;
				return true;
			}
			catch (Exception ex) when (IsStorageError(ex))
			{
				return false;
			}
		}

		void Trim(long target)
		{
			var attempts = oldest.Count;
			while ((stored > target || target == 0) && attempts-- > 0)
			{
				var key = oldest.Dequeue();
				if (TryDelete(Path.Combine(directory, key + Suffix)))
				{
					stored -= sizes[key];
					sizes.Remove(key);
				}
				else
					oldest.Enqueue(key);
			}

			Interlocked.Exchange(ref reportedSize, stored);
		}

		static bool TryDelete(string path)
		{
			try
			{
				File.Delete(path);
				return true;
			}
			catch (Exception ex) when (IsStorageError(ex))
			{
				return false;
			}
		}

		public void Dispose()
		{
			lock (maintenanceGate)
			{
				// Release the lease only after all accepted requests have run.
				try
				{
					maintenance.GetAwaiter().GetResult();
				}
				finally
				{
					Close();
				}
			}
		}

		void Close()
		{
			lock (gate)
			{
				disposed = true;
				Available = false;
				owner?.Dispose();
				owner = null;
				Interlocked.Exchange(ref limit, 0);
				sizes.Clear();
				oldest.Clear();
				stored = 0;
				Interlocked.Exchange(ref reportedSize, 0);
			}
		}
	}
}
