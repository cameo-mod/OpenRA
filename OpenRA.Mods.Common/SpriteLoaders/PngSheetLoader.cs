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
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Numerics;
using System.Threading;
using OpenRA.FileFormats;
using OpenRA.Graphics;
using OpenRA.Primitives;

namespace OpenRA.Mods.Common.SpriteLoaders
{
	public class PngSheetMetadata
	{
		public readonly ReadOnlyDictionary<string, string> Metadata;

		public PngSheetMetadata(Dictionary<string, string> metadata)
		{
			Metadata = new ReadOnlyDictionary<string, string>(metadata);
		}
	}

	public class PngSheetLoader : ISpriteLoader
	{
		sealed class PngSheetFrame : IStridedSpriteFrame
		{
			readonly int start;
			readonly int stride;
			readonly int rowBytes;
			volatile byte[] sheet;
			byte[] data;

			public SpriteFrameType Type { get; }
			public Size Size { get; }
			public Size FrameSize => Size;
			public Vector2 Offset { get; }
			public bool DisableExportPadding => false;

			public PngSheetFrame(Png png, Rectangle region, Vector2 offset, bool shareSheet, bool onlyFrame)
			{
				Size = region.Size;
				Offset = offset;
				Type = png.Type;
				stride = png.Width * png.PixelStride;
				start = region.Y * stride + region.X * png.PixelStride;
				rowBytes = Size.Width * png.PixelStride;

				if (onlyFrame && region == new Rectangle(0, 0, png.Width, png.Height))
					data = png.Data;
				else if (shareSheet)
					sheet = png.Data;
				else
					data = CopyRegion(png.Data);
			}

			byte[] CopyRegion(byte[] source)
			{
				var result = new byte[rowBytes * Size.Height];
				for (var y = 0; y < Size.Height; y++)
					Array.Copy(source, start + y * stride, result, y * rowBytes, rowBytes);

				return result;
			}

			// Consumers that request a mutable, tightly packed buffer must get their own
			// copy. Subsequent atlas uploads must see that copy, including any changes.
			public byte[] Data
			{
				get
				{
					var source = sheet;
					if (source != null)
					{
						Interlocked.CompareExchange(ref data, CopyRegion(source), null);
						sheet = null;
					}

					return data;
				}
			}

			public ReadOnlySpan<byte> GetPixelData(out int rowPadding)
			{
				var source = sheet;
				if (source == null)
				{
					rowPadding = 0;
					return data;
				}

				rowPadding = stride - rowBytes;
				return source.AsSpan(start, (Size.Height - 1) * stride + rowBytes);
			}
		}

		public bool TryParseSprite(Stream s, string filename, out ISpriteFrame[] frames, out TypeDictionary metadata) =>
			TryParseSprite(s, filename, null, out frames, out metadata);

		public bool TryParseSprite(Stream s, string filename, StartupCache cache, out ISpriteFrame[] frames, out TypeDictionary metadata)
		{
			metadata = null;
			frames = null;
			if (!Png.Verify(s))
				return false;

			var png = Png.LoadSprite(s, cache);

			List<Rectangle> frameRegions;
			List<Vector2> frameOffsets;

			// Only share regular grids that declare at least half the source pixels.
			// A sequence can still use fewer frames than the sheet declares.
			var shareSheet = false;
			if (png.EmbeddedData.Any(meta => meta.Key.StartsWith("Frame[", StringComparison.Ordinal)))
				RegionsFromFrames(png, out frameRegions, out frameOffsets);
			else
			{
				RegionsFromSlices(png, out frameRegions, out frameOffsets);
				if (frameRegions.Count > 1)
				{
					var first = frameRegions[0];
					shareSheet = 2L * first.Width * first.Height * frameRegions.Count >= (long)png.Width * png.Height;
				}
			}

			frames = new ISpriteFrame[frameRegions.Count];
			for (var i = 0; i < frames.Length; i++)
				frames[i] = new PngSheetFrame(png, frameRegions[i], frameOffsets[i], shareSheet, frames.Length == 1);

			metadata =
			[
				new PngSheetMetadata(png.EmbeddedData),
			];

			if (png.Palette != null)
				metadata.Add(new EmbeddedSpritePalette(png.Palette.Select(x => x.ToArgb()).ToArray()));

			return true;
		}

		static void RegionsFromFrames(Png png, out List<Rectangle> regions, out List<Vector2> offsets)
		{
			regions = [];
			offsets = [];
			var pngRectangle = new Rectangle(0, 0, png.Width, png.Height);

			for (var i = 0; png.EmbeddedData.TryGetValue("Frame[" + i + "]", out var frame); i++)
			{
				// Format: x,y,width,height;offsetX,offsetY
				var coords = frame.Split(';');
				var region = FieldLoader.GetValue<Rectangle>("Region", coords[0]);
				if (!pngRectangle.Contains(region))
					throw new InvalidDataException($"Invalid frame regions {region} defined.");

				regions.Add(region);
				offsets.Add(FieldLoader.GetValue<Vector2>("Offset", coords[1]));
			}
		}

		static void RegionsFromSlices(Png png, out List<Rectangle> regions, out List<Vector2> offsets)
		{
			// Default: whole image is 1 frame.
			var frameSize = new Size(png.Width, png.Height);
			var frameAmount = 1;

			if (png.EmbeddedData.TryGetValue("FrameSize", out var value))
			{
				// If FrameSize exist, use it and...
				frameSize = FieldLoader.GetValue<Size>("FrameSize", value);

				// ... either use FrameAmount or calculate how many times FrameSize fits into the image.
				if (png.EmbeddedData.TryGetValue("FrameAmount", out value))
					frameAmount = FieldLoader.GetValue<int>("FrameAmount", value);
				else
					frameAmount = png.Width / frameSize.Width * (png.Height / frameSize.Height);
			}
			else if (png.EmbeddedData.TryGetValue("FrameAmount", out value))
			{
				// Otherwise, calculate the number of frames by splitting the image horizontally by FrameAmount.
				frameAmount = FieldLoader.GetValue<int>("FrameAmount", value);
				frameSize = new Size(png.Width / frameAmount, png.Height);
			}

			Vector2 offset;

			// If Offset property exists, use its value. Otherwise assume the frame is centered.
			if (png.EmbeddedData.TryGetValue("Offset", out value))
				offset = FieldLoader.GetValue<Vector2>("Offset", value);
			else
				offset = Vector2.Zero;

			var framesPerRow = png.Width / frameSize.Width;

			var rows = (frameAmount + framesPerRow - 1) / framesPerRow;
			if (png.Width < frameSize.Width * frameAmount / rows || png.Height < frameSize.Height * rows)
				throw new InvalidDataException($"Invalid frame size {frameSize} and frame amount {frameAmount} defined.");

			regions = [];
			offsets = [];

			for (var i = 0; i < frameAmount; i++)
			{
				var x = i % framesPerRow * frameSize.Width;
				var y = i / framesPerRow * frameSize.Height;

				regions.Add(new Rectangle(x, y, frameSize.Width, frameSize.Height));
				offsets.Add(offset);
			}
		}
	}
}
