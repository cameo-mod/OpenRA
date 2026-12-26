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
using System.Numerics;
using OpenRA.FileFormats;
using OpenRA.Primitives;

namespace OpenRA.Graphics
{
	public class SheetOverflowException : Exception
	{
		public SheetOverflowException(string message)
			: base(message) { }
	}

	// The enum values indicate the number of channels used by the type
	// They are not arbitrary IDs!
	public enum SheetType
	{
		Indexed = 1,
		BGRA = 4,
	}

	public sealed class SheetBuilder : IDisposable
	{
		public readonly SheetType Type;
		readonly List<Sheet> sheets = [];
		readonly Func<Sheet> allocateSheet;
		readonly int margin;
		int rowHeight = 0;
		int2 p;

		public Sheet Current { get; private set; }
		public TextureChannel CurrentChannel { get; private set; }
		public IEnumerable<Sheet> AllSheets => sheets;

		public static Sheet AllocateSheet(SheetType type, int sheetSize)
		{
			return new Sheet(type, new Size(sheetSize, sheetSize));
		}

		public static SheetType FrameTypeToSheetType(SpriteFrameType t)
		{
			switch (t)
			{
				case SpriteFrameType.Indexed8:
					return SheetType.Indexed;

				// Util.FastCopyIntoChannel will automatically convert these to BGRA
				case SpriteFrameType.Bgra32:
				case SpriteFrameType.Bgr24:
				case SpriteFrameType.Rgba32:
				case SpriteFrameType.Rgb24:
					return SheetType.BGRA;
				default: throw new NotImplementedException($"Unknown SpriteFrameType {t}");
			}
		}

		public SheetBuilder(SheetType t, int sheetSize, int margin = 1)
			: this(t, () => AllocateSheet(t, sheetSize), margin) { }

		public SheetBuilder(SheetType t, Func<Sheet> allocateSheet, int margin = 1)
		{
			CurrentChannel = t == SheetType.Indexed ? TextureChannel.Red : TextureChannel.RGBA;
			Type = t;
			this.allocateSheet = allocateSheet;
			this.margin = margin;
		}

		public Sprite Add(ISpriteFrame frame, bool premultiplied = false)
		{
			var padding = 0;
			ReadOnlySpan<byte> pixels = frame is IStridedSpriteFrame strided ? strided.GetPixelData(out padding) : frame.Data;
			return Add(pixels, frame.Type, frame.Size, 0, frame.Offset.AsVector3(), premultiplied, padding);
		}

		public Sprite Add(byte[] src, SpriteFrameType type, Size size, bool premultiplied = false) { return Add(src, type, size, 0, Vector3.Zero, premultiplied); }
		public Sprite Add(byte[] src, SpriteFrameType type, Size size, float zRamp, in Vector3 spriteOffset, bool premultiplied = false)
		{
			return Add(src, type, size, zRamp, spriteOffset, premultiplied, 0);
		}

		Sprite Add(ReadOnlySpan<byte> src, SpriteFrameType type, Size size, float zRamp, in Vector3 spriteOffset, bool premultiplied, int rowPadding)
		{
			if (Current == null)
			{
				Current = allocateSheet();
				sheets.Add(Current);
			}

			// Don't bother allocating empty sprites
			if (size.Width == 0 || size.Height == 0)
				return new Sprite(Current, Rectangle.Empty, 0, spriteOffset, CurrentChannel, BlendMode.Alpha);

			var rect = Allocate(size, zRamp, spriteOffset);
			Util.FastCopyIntoChannel(rect, src, type, premultiplied, rowPadding);
			Current.CommitBufferedData(rect.Bounds);
			return rect;
		}

		public Sprite Add(Png src, float scale = 1f)
		{
			var rect = Allocate(new Size(src.Width, src.Height), scale);
			Util.FastCopyIntoSprite(rect, src);
			Current.CommitBufferedData(rect.Bounds);
			return rect;
		}

		TextureChannel? NextChannel(TextureChannel t)
		{
			var nextChannel = (int)t + (int)Type;
			if (nextChannel > (int)TextureChannel.Alpha)
				return null;

			return (TextureChannel)nextChannel;
		}

		public Sprite Allocate(Size imageSize, float scale = 1f) { return Allocate(imageSize, 0, Vector3.Zero, scale); }
		public Sprite Allocate(Size imageSize, float zRamp, in Vector3 spriteOffset, float scale = 1f)
		{
			if (Current == null)
			{
				Current = allocateSheet();
				sheets.Add(Current);
			}

			if (imageSize.Width + p.X + margin > Current.Size.Width)
			{
				p = new int2(0, p.Y + rowHeight + margin);
				rowHeight = imageSize.Height;
			}

			if (imageSize.Height > rowHeight)
				rowHeight = imageSize.Height;

			if (p.Y + imageSize.Height + margin > Current.Size.Height)
			{
				var next = NextChannel(CurrentChannel);
				if (next == null)
				{
					var previous = Current;
					Current = allocateSheet();

					// Reuse the backing buffer between sheets where possible.
					// This avoids allocating additional buffers which the GC must clean up.
					previous.ReleaseBufferAndTryTransferTo(Current);

					sheets.Add(Current);
					CurrentChannel = Type == SheetType.Indexed ? TextureChannel.Red : TextureChannel.RGBA;
				}
				else
					CurrentChannel = next.Value;

				rowHeight = imageSize.Height;
				p = int2.Zero;
			}

			var rect = new Sprite(
				Current, new Rectangle(p.X + margin, p.Y + margin, imageSize.Width, imageSize.Height),
				zRamp, spriteOffset, CurrentChannel, BlendMode.Alpha, scale);
			p += new int2(imageSize.Width + margin, 0);

			return rect;
		}

		// Call when reusing this builder across map loads (cross-map sprite cache).
		// Existing sheets remain valid for previously cached sprites; new sprites get a fresh
		// sheet so we don't try to mutate a sheet whose CPU buffer has been released.
		public void BeginNewSession()
		{
			Current = null;
			CurrentChannel = Type == SheetType.Indexed ? TextureChannel.Red : TextureChannel.RGBA;
			p = int2.Zero;
			rowHeight = 0;
		}

		/// <summary>
		/// SPRITE-POOL-KEY-01 part B: disposes and removes exactly the given sheet objects (compared by reference) that
		/// this builder owns, and returns how many. If the current sheet is one of them the builder starts a new session,
		/// so the next sprite gets a fresh sheet. Every sprite on a released sheet is dead: the caller must drop them first.
		/// </summary>
		public int ReleaseSheets(IReadOnlyCollection<Sheet> release)
		{
			var released = 0;
			for (var i = sheets.Count - 1; i >= 0; i--)
			{
				var sheet = sheets[i];
				var found = false;
				foreach (var r in release)
				{
					if (ReferenceEquals(r, sheet))
					{
						found = true;
						break;
					}
				}

				if (!found)
					continue;

				if (ReferenceEquals(sheet, Current))
					BeginNewSession();

				sheet.Dispose();
				sheets.RemoveAt(i);
				released++;
			}

			return released;
		}

		public void Dispose()
		{
			foreach (var sheet in sheets)
				sheet.Dispose();
			sheets.Clear();
		}
	}
}
