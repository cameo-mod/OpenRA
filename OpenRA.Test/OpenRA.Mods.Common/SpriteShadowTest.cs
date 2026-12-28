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
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using OpenRA.GameRules;
using OpenRA.Graphics;
using OpenRA.Mods.Common.Graphics;
using OpenRA.Mods.Common.Projectiles;
using OpenRA.Mods.Common.Traits;
using OpenRA.Mods.Common.Traits.Render;
using OpenRA.Primitives;
using OpenRA.Traits;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class SpriteShadowTest
	{
		const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

		static T Stub<T>() => (T)RuntimeHelpers.GetUninitializedObject(typeof(T));
		static void Set(object self, string name, object value) => self.GetType().GetField(name, Fields).SetValue(self, value);

		static void SameSprite(SpriteRenderable expected, IRenderable actual)
		{
			Assert.That(actual, Is.TypeOf<SpriteRenderable>());
			foreach (var field in typeof(SpriteRenderable).GetFields(Fields))
			{
				var value = field.GetValue(expected);
				if (field.FieldType.IsValueType)
					Assert.That(field.GetValue(actual), Is.EqualTo(value), field.Name);
				else
					Assert.That(field.GetValue(actual), Is.SameAs(value), field.Name);
			}
		}

		[Test]
		public void GeneratedShadowsUseTheOriginalHeightAndPreserveSpriteData()
		{
			var (mobile, actor) = MovementSpeedTest.Ground(100, 100);
			Set(actor, "<OccupiesSpace>k__BackingField", mobile);
			typeof(Mobile).GetProperty("CenterPosition").SetValue(mobile, new WPos(512, 512, 700));
			var info = new WithShadowInfo();
			Set(info, "Offset", new WVec(128, 128, 16));
			Set(info, "ZOffset", -512);
			IRenderModifier trait = new WithShadow(info);
			var palette = new PaletteReference("unit", 1, null, null);
			var sprite = new SpriteRenderable(Stub<Sprite>(), new WPos(17, 18, 755), new WVec(32, 18, 3), -12,
				palette, 0.75f, 0.5f, Vector3.One, TintModifiers.IgnoreWorldTint, false, new WAngle(117)).WithMaterialization(default);
			var decoration = sprite.AsDecoration();
			var input = new List<IRenderable> { sprite, decoration };
			var result = trait.ModifyRender(actor, null, input);
			input.Clear();
			typeof(Mobile).GetProperty("CenterPosition").SetValue(mobile, WPos.Zero);

			var color = info.ShadowColor.ToVector4();
			var expected = sprite.WithTint(color.AsVector3(), sprite.TintModifiers | TintModifiers.ReplaceColor)
				.WithAlpha(color.W).OffsetBy(info.Offset - new WVec(0, 0, 700))
				.WithZOffset(sprite.ZOffset + 700 + info.ZOffset).AsDecoration();

			for (var i = 0; i < 2; i++)
			{
				var output = result.ToArray();
				Assert.That(output, Has.Length.EqualTo(3));
				SameSprite((SpriteRenderable)expected, output[0]);
				Assert.That(output[1], Is.SameAs(sprite));
				Assert.That(output[2], Is.SameAs(decoration));
			}
		}

		sealed class CustomSprite : SpriteRenderable, IModifyableRenderable
		{
			public readonly List<string> Calls = [];

			public CustomSprite()
				: base(Stub<Sprite>(), WPos.Zero, WVec.Zero, 0, null, 1, 1, Vector3.One, TintModifiers.None, false) { }

			IModifyableRenderable IModifyableRenderable.WithTint(in Vector3 tint, TintModifiers modifiers)
			{
				Calls.Add("tint");
				return this;
			}

			IModifyableRenderable IModifyableRenderable.WithAlpha(float alpha)
			{
				Calls.Add("alpha");
				return this;
			}
		}

		[Test]
		public void CustomSpritesKeepTheirOwnDeferredModifiers()
		{
			var (mobile, actor) = MovementSpeedTest.Ground(100, 100);
			Set(actor, "<OccupiesSpace>k__BackingField", mobile);
			var sprite = new CustomSprite();
			IRenderModifier[] modifiers = [new WithShadow(new WithShadowInfo()), new WithColoredOverlay(new WithColoredOverlayInfo())];
			foreach (var modifier in modifiers)
			{
				sprite.Calls.Clear();
				var output = modifier.ModifyRender(actor, null, [sprite]);
				Assert.That(sprite.Calls, Is.Empty);
				Assert.That(output.ToArray(), Has.Length.EqualTo(2));
				Assert.That(sprite.Calls, Is.EqualTo(new[] { "tint", "alpha" }));
			}
		}

		sealed class Sequence : ISpriteSequence
		{
			readonly Sprite image = Stub<Sprite>();
			readonly Sprite shadow = Stub<Sprite>();

			public string Name => "projectile";
			public int Length => 1;
			public int Facings => 1;
			public int Tick => 40;
			public int ZOffset => 7;
			public int ShadowZOffset => -9;
			public Rectangle Bounds => default;
			public bool IgnoreWorldTint => true;
			public float Scale => 1;
			public void ResolveSprites(SpriteCache cache) => throw new NotSupportedException();
			public Sprite GetSprite(int frame) => image;
			public Sprite GetSprite(int frame, WAngle facing) => image;
			public (Sprite Sprite, WAngle Rotation) GetSpriteWithRotation(int frame, WAngle facing) => (image, facing);
			public Sprite GetShadow(int frame, WAngle facing) => shadow;
			public float GetAlpha(int frame) => 0.5f;
		}

		[TestCase(typeof(Bullet), typeof(BulletInfo))]
		[TestCase(typeof(Missile), typeof(MissileInfo))]
		[TestCase(typeof(GravityBomb), typeof(GravityBombInfo))]
		public void ProjectedAndNativeShadowsSamplePositionAndFacingInOrder(Type type, Type infoType)
		{
			var (_, actor) = MovementSpeedTest.Ground(100, 100);
			var calls = 0;
			var animation = new Animation(actor.World, "projectile", () => new WAngle(++calls));
			typeof(Animation).GetProperty("CurrentSequence").SetValue(animation, new Sequence());
			var info = Activator.CreateInstance(infoType);
			Set(info, "Shadow", true);
			Set(info, "Palette", null);
			var projectile = (IProjectile)RuntimeHelpers.GetUninitializedObject(type);
			Set(projectile, "info", info);
			Set(projectile, "shadowAlpha", 0.375f);
			Set(projectile, "shadowColor", Vector3.UnitY);
			Set(projectile, type == typeof(Bullet) ? "Args" : "args", new ProjectileArgs { SourceActor = actor });
			Set(projectile, type == typeof(Bullet) ? "Animation" : "anim", animation);
			if (type == typeof(Bullet))
				Set(projectile, "length", 10);

			using var items = projectile.Render(Stub<WorldRenderer>()).GetEnumerator();
			var first = new WPos(1000, 700, 512);
			var second = new WPos(-1500, 750, 612);
			Set(projectile, "pos", first);
			Assert.That(items.MoveNext(), Is.True);
			Assert.That(items.Current.IsDecoration, Is.True);
			Assert.That(items.Current.Pos, Is.EqualTo(new WPos(first.X, first.Y, 0)));
			Assert.That(calls, Is.EqualTo(2));
			Set(projectile, "pos", second);
			Assert.That(items.MoveNext(), Is.True);
			var cast = (SpriteRenderable)items.Current;
			Assert.That(cast.Pos, Is.EqualTo(new WPos(first.X, first.Y, 0)));
			Assert.That(cast.IsDecoration, Is.False);
			Assert.That(cast.Alpha, Is.EqualTo(0.375f));
			Assert.That(cast.Tint, Is.EqualTo(Vector3.UnitY));
			Assert.That(cast.TintModifiers, Is.EqualTo(TintModifiers.IgnoreWorldTint | TintModifiers.ReplaceColor));
			Assert.That(calls, Is.EqualTo(2));
			Assert.That(items.MoveNext(), Is.True);
			Assert.That(items.Current.Pos, Is.EqualTo(new WPos(second.X, second.Y, 0)));
			Assert.That(items.Current.IsDecoration, Is.True);
			Assert.That(calls, Is.EqualTo(4));
			Set(projectile, "pos", WPos.Zero);
			Assert.That(items.MoveNext(), Is.True);
			Assert.That(items.Current.Pos, Is.EqualTo(second));
			Assert.That(((SpriteRenderable)items.Current).Alpha, Is.EqualTo(0.5f));
			Assert.That(items.MoveNext(), Is.False);
		}

		[Test]
		public void ImagelessBulletKeepsItsContrailAndStreak()
		{
			var (_, actor) = MovementSpeedTest.Ground(100, 100);
			var renderer = Stub<WorldRenderer>();
			Set(renderer, "World", actor.World);
			Set(actor.World, "Timestep", 40);
			actor.World.Paused = true;
			var info = new BulletInfo();
			Set(info, "ContrailLength", 8);
			var bullet = Stub<Bullet>();
			Set(bullet, "info", info);
			Set(bullet, "target", new WPos(13000, 0, 0));
			Set(bullet, "pos", new WPos(4000, 0, 0));
			Set(bullet, "length", 13);
			Set(bullet, "ticks", 5);
			Set(bullet, "projectileStreakLength", 500);
			var trail = Stub<ContrailRenderable>();
			Set(bullet, "contrail", trail);
			var items = bullet.Render(renderer).ToArray();
			Assert.That(items, Has.Length.EqualTo(2));
			Assert.That(items[0], Is.SameAs(trail));
			Assert.That(items[1], Is.TypeOf<BeamRenderable>());
			Assert.That(items[1].Pos, Is.EqualTo(new WPos(3500, 0, 0)));
		}
	}
}
