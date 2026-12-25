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
using NUnit.Framework;
using OpenRA.Mods.Common.FileFormats;
using OpenRA.Mods.Common.SpriteLoaders;
using OpenRA.Primitives;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class ShpTSLoaderTest
	{
		static MemoryStream Sprite(ushort width, ushort height, params byte[][] rows)
		{
			var stream = new MemoryStream();
			using var writer = new BinaryWriter(stream, System.Text.Encoding.UTF8, leaveOpen: true);
			writer.Write((ushort)0);
			writer.Write(width);
			writer.Write(height);
			var count = rows.Length / height;
			writer.Write((ushort)count);

			// An 8-byte file header and one 24-byte header per frame precede the compressed rows.
			var offset = 8 + 24 * count;
			for (var i = 0; i < count; i++)
			{
				writer.Write(0);
				writer.Write(width);
				writer.Write(height);
				writer.Write((byte)3);
				writer.Write(new byte[11]);
				writer.Write(offset);
				for (var y = 0; y < height; y++)
					offset += rows[i * height + y].Length + 2;
			}

			foreach (var row in rows)
			{
				writer.Write((ushort)(row.Length + 2));
				writer.Write(row);
			}

			stream.Position = 0;
			return stream;
		}

		[Test]
		public void ShortRowsIgnoreEarlierDataAndPreserveEvenPadding()
		{
			using var stream = Sprite(3, 3, [1, 2, 3], [0, 3], [4, 0, 1, 5]);
			Assert.That(new ShpTSLoader().TryParseSprite(stream, "test.shp", out var frames, out _), Is.True);
			Assert.That(frames.Single().Size, Is.EqualTo(new Size(4, 4)));
			Assert.That(frames[0].Data, Is.EqualTo(new byte[] { 1, 2, 3, 0, 0, 0, 0, 0, 4, 0, 5, 0, 0, 0, 0, 0 }));
			Assert.That(stream.Position, Is.Zero);
		}

		[Test]
		public void FramesKeepTheirOwnDecodedPixels()
		{
			using var stream = Sprite(4, 1, [1, 2, 3, 4], [0, 4]);
			new ShpTSLoader().TryParseSprite(stream, "test.shp", out var frames, out _);
			Assert.That(frames[0].Data, Is.EqualTo(new byte[] { 1, 2, 3, 4, 0, 0, 0, 0 }));
			Assert.That(frames[1].Data, Is.All.Zero);
		}

		[Test]
		public void WideRowCanFollowShortRow()
		{
			using var stream = Sprite(302, 2, [0, 255, 0, 47], Enumerable.Repeat((byte)7, 302).ToArray());
			new ShpTSLoader().TryParseSprite(stream, "test.shp", out var frames, out _);
			Assert.That(frames[0].Data.Take(302), Is.All.Zero);
			Assert.That(frames[0].Data.Skip(302), Is.All.EqualTo(7));
		}

		[Test]
		public void TruncatedRunCannotReadPastItsRow()
		{
			using var stream = Sprite(2, 2, [1, 1], [0]);
			Assert.Throws<IndexOutOfRangeException>(() => new ShpTSLoader().TryParseSprite(stream, "test.shp", out _, out _));
		}

		[Test]
		public void DecodeIntoClearsRunsAtTheDestinationOffset()
		{
			byte[] data = [1, 2, 3, 4, 5, 6];
			RLEZerosCompression.DecodeInto(new byte[] { 0, 2, 7 }, data, 1);
			Assert.That(data, Is.EqualTo(new byte[] { 1, 0, 0, 7, 5, 6 }));
		}
	}
}
