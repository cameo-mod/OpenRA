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
using System.Runtime.ExceptionServices;
using OpenRA.FileSystem;
using OpenRA.Primitives;

namespace OpenRA.Graphics
{
	public interface ISpriteSequence
	{
		string Name { get; }
		int Length { get; }
		int Facings { get; }
		int Tick { get; }
		int ZOffset { get; }
		int ShadowZOffset { get; }
		Rectangle Bounds { get; }
		bool IgnoreWorldTint { get; }
		float Scale { get; }
		void ResolveSprites(SpriteCache cache);
		Sprite GetSprite(int frame);
		Sprite GetSprite(int frame, WAngle facing);
		(Sprite Sprite, WAngle Rotation) GetSpriteWithRotation(int frame, WAngle facing);
		Sprite GetShadow(int frame, WAngle facing);
		float GetAlpha(int frame);
	}

	public interface ISpriteSequenceLoader
	{
		IReadOnlyDictionary<string, ISpriteSequence> ParseSequences(ModData modData, string tileSet, SpriteCache cache, MiniYamlNode node);
	}

	public sealed class SequenceSet : IDisposable
	{
		public readonly string TileSet;
		readonly ModData modData;
		readonly Dictionary<string, IReadOnlyDictionary<string, ISpriteSequence>> images;
		readonly Dictionary<ISpriteSequence, ExceptionDispatchInfo> shellmapSequences;
		public SpriteCache SpriteCache { get; }

		public SequenceSet(IReadOnlyFileSystem fileSystem, ModData modData, string tileSet, MiniYaml additionalSequences)
			: this(fileSystem, modData, tileSet, additionalSequences, false) { }

		internal SequenceSet(IReadOnlyFileSystem fileSystem, ModData modData, string tileSet, MiniYaml additionalSequences,
			bool deferShellmapSprites)
		{
			this.modData = modData;
			TileSet = tileSet;
			var rc = modData.Manifest.RendererConstants;
			SpriteCache = new SpriteCache(
				fileSystem, modData.SpriteLoaders,
				rc.SequenceBgraSheetSize, rc.SequenceIndexedSheetSize,
				deferShellmapSprites ? null : modData.SpriteCachePool,
				overlay: (fileSystem as Map)?.Package);
			using (new Support.PerfTimer("LoadSequences"))
				images = Load(fileSystem, additionalSequences);

			// Parse everything as usual, including current map overrides. Only the menu can
			// defer decoding. Ordinary games and replays always resolve before entering play.
			if (deferShellmapSprites)
			{
				shellmapSequences = new Dictionary<ISpriteSequence, ExceptionDispatchInfo>(ReferenceEqualityComparer.Instance);
				SpriteCache.DeferShellmapSprites(modData.StartupCache);
			}
		}

		public ISpriteSequence GetSequence(string image, string sequence)
		{
			if (!images.TryGetValue(image, out var sequences))
				throw new InvalidOperationException($"Image `{image}` does not have any sequences defined.");

			if (!sequences.TryGetValue(sequence, out var seq))
				throw new InvalidOperationException($"Image `{image}` does not have a sequence named `{sequence}`.");

			if (shellmapSequences == null)
				return seq;

			if (!modData.IsOnMainThread)
				throw new InvalidOperationException("Shellmap sprite loading requires the main thread.");

			if (shellmapSequences.TryGetValue(seq, out var failure))
			{
				failure?.Throw();
				return seq;
			}

			try
			{
				seq.ResolveSprites(SpriteCache);
			}
			catch (Exception ex)
			{
				// Resolving a composite sequence consumes each reservation in turn. A later
				// lookup must still identify the broken source if an earlier token was used.
				shellmapSequences.Add(seq, ExceptionDispatchInfo.Capture(ex));
				throw;
			}

			shellmapSequences.Add(seq, null);
			return seq;
		}

		public IEnumerable<string> Images => images.Keys;

		public bool HasSequence(string image, string sequence)
		{
			if (!images.TryGetValue(image, out var sequences))
				throw new InvalidOperationException($"Image `{image}` does not have any sequences defined.");

			return sequences.ContainsKey(sequence);
		}

		public IEnumerable<string> Sequences(string image)
		{
			if (!images.TryGetValue(image, out var sequences))
				throw new InvalidOperationException($"Image `{image}` does not have any sequences defined.");

			return sequences.Keys;
		}

		Dictionary<string, IReadOnlyDictionary<string, ISpriteSequence>> Load(IReadOnlyFileSystem fileSystem, MiniYaml additionalSequences)
		{
			var nodes = MiniYaml.Load(fileSystem, modData.Manifest.Sequences, additionalSequences);
			var images = new Dictionary<string, IReadOnlyDictionary<string, ISpriteSequence>>();
			foreach (var node in nodes)
			{
				// Nodes starting with ^ are inheritable but never loaded directly
				if (node.Key.StartsWith(ActorInfo.AbstractActorPrefix))
					continue;

				images[node.Key] = modData.SpriteSequenceLoader.ParseSequences(modData, TileSet, SpriteCache, node);
			}

			return images;
		}

		/// <summary>mapLoad: see SpriteCache.LoadReservations. Only ModData.PrepareMap passes true.</summary>
		public void LoadSprites(bool mapLoad = false)
		{
			if (shellmapSequences != null)
				return;

			SpriteCache.LoadReservations(modData, mapLoad);
			if (Game.StartupCancelled)
				return;

			// Resolving all images can still take several frames after the last sheet upload.
			foreach (var sequences in Game.WithStartupUpdates(images.Values))
			{
				if (Game.StartupCancelled)
					return;

				foreach (var sequence in sequences)
					sequence.Value.ResolveSprites(SpriteCache);
			}
		}

		public void Dispose()
		{
			SpriteCache.Dispose();
			shellmapSequences?.Clear();

			// A disposed world can still hold its map. Release the per-map sequence graph,
			// leaving shared sheet ownership with the sprite cache pool.
			images.Clear();
			images.TrimExcess();
		}
	}
}
