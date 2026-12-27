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
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Numerics;
using System.Threading.Tasks;
using NUnit.Framework;
using OpenRA.FileFormats;
using OpenRA.Graphics;
using OpenRA.Mods.Common.SpriteLoaders;
using OpenRA.Primitives;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class PngSheetLoaderTest
	{
		sealed class PaddedFrame(SpriteFrameType type, byte[] pixels) : IStridedSpriteFrame
		{
			public SpriteFrameType Type => type;
			public Size Size => new(2, 2);
			public Size FrameSize => Size;
			public Vector2 Offset => Vector2.Zero;
			public bool DisableExportPadding => false;
			public byte[] Data => throw new InvalidOperationException("Unnecessary compact copy");

			public ReadOnlySpan<byte> GetPixelData(out int rowPadding)
			{
				rowPadding = 1;
				return pixels;
			}
		}

		[TestCase(SpriteFrameType.Bgra32, true)]
		[TestCase(SpriteFrameType.Bgra32, false)]
		[TestCase(SpriteFrameType.Bgr24, false)]
		public void RowPaddingIsMeasuredInBytes(SpriteFrameType type, bool premultiplied)
		{
			var rowBytes = type == SpriteFrameType.Bgra32 ? 8 : 6;
			var data = Enumerable.Range(1, rowBytes * 2).Select(i => (byte)(i * 11)).ToArray();
			var padded = data.Take(rowBytes).Append((byte)255).Concat(data.Skip(rowBytes)).ToArray();
			using var actual = new SheetBuilder(SheetType.BGRA, 4);
			using var expected = new SheetBuilder(SheetType.BGRA, 4);
			var sprite = actual.Add(new PaddedFrame(type, padded), premultiplied);
			var reference = expected.Add(data, type, new Size(2, 2), premultiplied);
			Assert.That(sprite.Sheet.GetData(), Is.EqualTo(reference.Sheet.GetData()));
		}

		static Png Image(SpriteFrameType type, int width, int height, Dictionary<string, string> metadata)
		{
			// The raw Png constructor requires four bytes per non-indexed pixel.
			// Save writes only the RGB prefix for Rgb24, using its three-byte stride.
			var bytes = type == SpriteFrameType.Indexed8 ? 1 : 4;
			var pixels = Enumerable.Range(0, width * height * bytes).Select(i => (byte)(i * 37)).ToArray();
			var palette = type == SpriteFrameType.Indexed8 ? Enumerable.Range(0, 256).Select(i => Color.FromArgb(i, i, i)).ToArray() : null;
			return new Png(pixels, type, width, height, palette, metadata);
		}

		static ISpriteFrame[] Load(Png png)
		{
			using var stream = new MemoryStream(png.Save());
			Assert.That(new PngSheetLoader().TryParseSprite(stream, "test.png", out var frames, out _), Is.True);
			return frames;
		}

		[TestCase(SpriteFrameType.Indexed8, false)]
		[TestCase(SpriteFrameType.Rgb24, false)]
		[TestCase(SpriteFrameType.Rgba32, false)]
		[TestCase(SpriteFrameType.Rgba32, true)]
		public void PackedSlicesMatchTightlyCopiedRows(SpriteFrameType type, bool premultiplied)
		{
			var image = Image(type, 4, 4, new() { { "FrameSize", "2,2" }, { "Offset", "3,-4" } });
			var frames = Load(image);
			Assert.That(frames[0].Type, Is.EqualTo(type));
			var format = SheetBuilder.FrameTypeToSheetType(type);
			using var actual = new SheetBuilder(format, 2, 0);
			using var expected = new SheetBuilder(format, 2, 0);
			Assert.That(frames, Has.Length.EqualTo(4));
			for (var i = 0; i < frames.Length; i++)
			{
				var rowBytes = 2 * image.PixelStride;
				var start = (i / 2 * 8 + i % 2 * 2) * image.PixelStride;
				var packed = image.Data.Skip(start).Take(rowBytes)
					.Concat(image.Data.Skip(start + 2 * rowBytes).Take(rowBytes)).ToArray();
				var sprite = actual.Add(frames[i], premultiplied);
				var reference = expected.Add(packed, type, new Size(2, 2), premultiplied);
				Assert.That(sprite.Offset, Is.EqualTo(new Vector3(3, -4, 0)));
				Assert.That(sprite.Channel, Is.EqualTo(reference.Channel));
				Assert.That(sprite.Sheet.GetData(), Is.EqualTo(reference.Sheet.GetData()));
				Assert.That(frames[i].Data, Is.EqualTo(packed));
			}
		}

		[TestCase(SpriteFrameType.Indexed8)]
		[TestCase(SpriteFrameType.Rgb24)]
		[TestCase(SpriteFrameType.Rgba32)]
		public void CachedSheetsUseExactSourceAndKeepIndependentFrames(SpriteFrameType type)
		{
			var directory = Directory.CreateTempSubdirectory("OpenRA-png-");
			try
			{
				using var cache = new StartupCache(directory.FullName, 8);
				var image = Image(type, 512, 256, new() { { "FrameSize", "256,256" }, { "Offset", "3,-4" } });
				var source = image.Save(CompressionLevel.NoCompression);
				var expected = Load(image);
				ISpriteFrame[] Decode(byte[] data)
				{
					using var stream = new MemoryStream(data);
					Assert.That(new PngSheetLoader().TryParseSprite(stream, "test.png", cache, out var frames, out _), Is.True);
					return frames;
				}

				var first = Decode(source);
				Assert.That(cache.Size, Is.Positive);
				first[1].Data[0] ^= 0xff;
				var warm = Decode(source);
				Assert.That(cache.Hits, Is.EqualTo(1));
				Assert.That(warm, Has.Length.EqualTo(expected.Length));
				for (var i = 0; i < warm.Length; i++)
				{
					Assert.That(warm[i].Type, Is.EqualTo(expected[i].Type));
					Assert.That(warm[i].Size, Is.EqualTo(expected[i].Size));
					Assert.That(warm[i].Offset, Is.EqualTo(expected[i].Offset));
					Assert.That(warm[i].Data, Is.EqualTo(expected[i].Data));
				}

				File.WriteAllBytes(directory.GetFiles("*.ora-cache").Single().FullName, [1, 2, 3]);
				Assert.That(Decode(source)[0].Data, Is.EqualTo(expected[0].Data));
				Assert.That(cache.Hits, Is.EqualTo(1));

				image.Data[0] ^= 0xff;
				var edited = image.Save(CompressionLevel.NoCompression);
				Assert.That(edited.Length, Is.EqualTo(source.Length));
				Assert.That(Decode(edited)[0].Data[0], Is.EqualTo(image.Data[0]));
				Assert.That(cache.Hits, Is.EqualTo(1));
				image.EmbeddedData["Offset"] = "2,-3";
				Assert.That(Decode(image.Save(CompressionLevel.NoCompression))[1].Offset, Is.EqualTo(new Vector2(2, -3)));
				Assert.That(cache.Hits, Is.EqualTo(1));
				cache.SetLimit(0);
				Assert.That(Decode(source)[1].Data, Is.EqualTo(expected[1].Data));
				Assert.That(cache.Size, Is.Zero);
			}
			finally
			{
				directory.Delete(true);
			}
		}

		[Test]
		public void UploadUsesAnyChangesMadeThroughData()
		{
			var frames = Load(Image(SpriteFrameType.Indexed8, 4, 2, new() { { "FrameAmount", "2" } }));
			var data = frames[1].Data;
			data[0] = 42;
			Assert.That(frames[1].Data, Is.SameAs(data));
			using var builder = new SheetBuilder(SheetType.Indexed, 2, 0);
			var sprite = builder.Add(frames[1]);
			Assert.That(sprite.Sheet.GetData()[2], Is.EqualTo(42));
			Assert.That(frames[0].Data[0], Is.Zero);
		}

		[Test]
		public void OverlappingManualRegionsHaveIndependentData()
		{
			var image = Image(SpriteFrameType.Rgba32, 2, 2, new()
			{
				{ "Frame[0]", "0,0,2,2;0,0" },
				{ "Frame[1]", "0,0,2,2;1,2" }
			});

			var frames = Load(image);
			frames[0].Data[0] = 42;
			Assert.That(frames[1].Data, Is.EqualTo(image.Data));
			Assert.That(frames[1].Offset, Is.EqualTo(new Vector2(1, 2)));
		}

		[Test]
		public void SparseRegularGridKeepsCompactPixels()
		{
			var image = Image(SpriteFrameType.Indexed8, 10, 4, new() { { "FrameSize", "2,2" }, { "FrameAmount", "2" } });
			var frame = (IStridedSpriteFrame)Load(image)[1];
			var pixels = frame.GetPixelData(out var padding);
			Assert.That(padding, Is.Zero);
			Assert.That(pixels.ToArray(), Is.EqualTo(new[] { image.Data[2], image.Data[3], image.Data[12], image.Data[13] }));
		}

		[Test]
		public void ConcurrentReadersReceiveTheSameCompactBuffer()
		{
			var image = Image(SpriteFrameType.Indexed8, 4, 2, new() { { "FrameAmount", "2" } });
			var frame = (IStridedSpriteFrame)Load(image)[1];
			frame.GetPixelData(out var before);
			Assert.That(before, Is.EqualTo(2));

			var copies = new byte[32][];
			Parallel.For(0, copies.Length, i => copies[i] = frame.Data);
			Assert.That(copies.All(c => ReferenceEquals(c, frame.Data)), Is.True);
			Assert.That(frame.Data, Is.EqualTo(new[] { image.Data[2], image.Data[3], image.Data[6], image.Data[7] }));
			frame.GetPixelData(out var after);
			Assert.That(after, Is.Zero);
		}

		[Test]
		public void SingleCropUsesOnlyItsOwnRows()
		{
			var image = Image(SpriteFrameType.Indexed8, 4, 4, new() { { "Frame[0]", "1,1,2,2;0,0" } });
			var frame = Load(image).Single();
			Assert.That(frame.Data, Is.EqualTo(new[] { image.Data[5], image.Data[6], image.Data[9], image.Data[10] }));
		}
	}
}
