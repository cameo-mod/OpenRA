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

using System.Collections.Generic;
using System.Linq;
using System.Numerics;
using OpenRA.Graphics;
using OpenRA.Primitives;
using OpenRA.Traits;

namespace OpenRA.Mods.Common.Traits.Render
{
	[Desc("Clones the actor sprite with another palette below it.")]
	public class WithShadowInfo : ConditionalTraitInfo
	{
		[Desc("Color to draw shadow.")]
		public readonly Color ShadowColor = Color.FromArgb(140, 0, 0, 0);

		[Desc("Shadow position offset relative to actor position (ground level).")]
		public readonly WVec Offset = WVec.Zero;

		[Desc("Shadow Z offset relative to actor sprite.")]
		public readonly int ZOffset = -5;

		public override object Create(ActorInitializer init) { return new WithShadow(this); }
	}

	public class WithShadow : ConditionalTrait<WithShadowInfo>, IRenderModifier
	{
		readonly WithShadowInfo info;
		readonly Vector3 shadowColor;
		readonly float shadowAlpha;

		public WithShadow(WithShadowInfo info)
			: base(info)
		{
			this.info = info;

			var sColor = info.ShadowColor.ToVector4();
			shadowColor = sColor.AsVector3();
			shadowAlpha = sColor.W;
		}

		IEnumerable<IRenderable> IRenderModifier.ModifyRender(Actor self, WorldRenderer wr, IEnumerable<IRenderable> r)
		{
			if (IsTraitDisabled)
				return r;

			var renderables = r.ToList();
			var height = self.World.Map.DistanceAboveTerrain(self.CenterPosition).Length;
			return WithShadows(renderables, height);
		}

		IEnumerable<IRenderable> WithShadows(List<IRenderable> renderables, int height)
		{
			foreach (var item in renderables)
			{
				if (item.IsDecoration || item is not IModifyableRenderable r)
					continue;

				if (r.GetType() == typeof(SpriteRenderable))
				{
					yield return ((SpriteRenderable)r).AsShadow(info.Offset - new WVec(0, 0, height),
						r.ZOffset + height + info.ZOffset, shadowColor, shadowAlpha);
				}
				else
				{
					yield return r.WithTint(shadowColor, r.TintModifiers | TintModifiers.ReplaceColor)
						.WithAlpha(shadowAlpha)
						.OffsetBy(info.Offset - new WVec(0, 0, height))
						.WithZOffset(r.ZOffset + height + info.ZOffset)
						.AsDecoration();
				}
			}

			foreach (var item in renderables)
				yield return item;
		}

		IEnumerable<Rectangle> IRenderModifier.ModifyScreenBounds(Actor self, WorldRenderer wr, IEnumerable<Rectangle> bounds)
		{
			if (IsTraitDisabled)
				return bounds;

			var boundsList = bounds.ToList();
			var height = self.World.Map.DistanceAboveTerrain(self.CenterPosition).Length;
			var offset = wr.ScreenPxOffset(info.Offset - new WVec(0, 0, height));
			return WithShadowBounds(boundsList, offset);
		}

		static IEnumerable<Rectangle> WithShadowBounds(List<Rectangle> bounds, int2 offset)
		{
			foreach (var r in bounds)
				yield return r;

			foreach (var r in bounds)
				yield return new Rectangle(r.X + offset.X, r.Y + offset.Y, r.Width, r.Height);
		}
	}
}
