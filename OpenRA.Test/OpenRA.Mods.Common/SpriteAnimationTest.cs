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
using System.Collections;
using System.Collections.Generic;
using System.Numerics;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.ExceptionServices;
using NUnit.Framework;
using OpenRA.Graphics;
using OpenRA.Mods.Common.Terrain;
using OpenRA.Mods.Common.Traits;
using OpenRA.Mods.Common.Traits.Render;
using OpenRA.Primitives;
using OpenRA.Traits;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class SpriteAnimationTest
	{
		sealed class Sequence(string name, int length, int tick, Sprite[] frames = null, Action resolve = null) : ISpriteSequence
		{
			public string Name => name;
			public int Length => length;
			public int Tick => tick;
			public int Facings => 1;
			public int ZOffset => 0;
			public int ShadowZOffset => 0;
			public Rectangle Bounds => default;
			public bool IgnoreWorldTint => false;
			public float Scale => 1;
			public void ResolveSprites(SpriteCache cache) => resolve?.Invoke();
			public Sprite GetSprite(int frame) => throw new NotSupportedException();
			public Sprite GetSprite(int frame, WAngle facing) => frames[frame];
			public (Sprite Sprite, WAngle Rotation) GetSpriteWithRotation(int frame, WAngle facing) => throw new NotSupportedException();
			public Sprite GetShadow(int frame, WAngle facing) => throw new NotSupportedException();
			public float GetAlpha(int frame) => 1f;
		}

		sealed class CountingBody : BodyOrientationInfo
		{
			public int Calls;

			public override WAngle QuantizeFacing(WAngle facing, int facings)
			{
				Calls++;
				return base.QuantizeFacing(facing, facings);
			}
		}

		const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

		[Test]
		public void DeferredSequenceResolvesOnceAndRethrowsTheOriginalError()
		{
			var mod = (ModData)RuntimeHelpers.GetUninitializedObject(typeof(ModData));
			typeof(ModData).GetField("initialThreadId", Fields).SetValue(mod, Environment.CurrentManagedThreadId);
			var sequences = (SequenceSet)RuntimeHelpers.GetUninitializedObject(typeof(SequenceSet));
			var attempts = 0;
			var loaded = 0;
			var ok = new Sequence("idle", 1, 40, resolve: () => loaded++);
			var failure = new InvalidOperationException("missing second sprite");
			var broken = new Sequence("fire", 1, 40, resolve: () =>
			{
				attempts++;
				throw failure;
			});

			typeof(SequenceSet).GetField("modData", Fields).SetValue(sequences, mod);
			typeof(SequenceSet).GetField("shellmapSequences", Fields).SetValue(sequences,
				new Dictionary<ISpriteSequence, ExceptionDispatchInfo>(ReferenceEqualityComparer.Instance));
			typeof(SequenceSet).GetField("images", Fields).SetValue(sequences,
				new Dictionary<string, IReadOnlyDictionary<string, ISpriteSequence>>
				{
					["unit"] = new Dictionary<string, ISpriteSequence> { ["idle"] = ok, ["fire"] = broken }
				});

			for (var i = 0; i < 2; i++)
			{
				Assert.That(sequences.GetSequence("unit", "idle"), Is.SameAs(ok));
				Assert.That(Assert.Throws<InvalidOperationException>(() => sequences.GetSequence("unit", "fire")), Is.SameAs(failure));
			}

			Assert.That(attempts, Is.EqualTo(1));
			Assert.That(loaded, Is.EqualTo(1));
		}

		static Actor MakeActor(out RenderSprites sprites, out HashSet<Actor> updates, Sprite[] frames = null)
		{
			var f = new AttackGarrisonedTest.Fixture();
			var sequences = (SequenceSet)RuntimeHelpers.GetUninitializedObject(typeof(SequenceSet));
			var image = new Dictionary<string, ISpriteSequence>
			{
				["idle"] = new Sequence("idle", 4, 80, frames),
				["once"] = new Sequence("once", 3, 25),
				["still"] = new Sequence("still", 1, 40)
			};

			typeof(SequenceSet).GetField("images", Fields).SetValue(sequences,
				new Dictionary<string, IReadOnlyDictionary<string, ISpriteSequence>> { ["unit"] = image, [f.Rifle.Info.Name] = image });
			typeof(Map).GetProperty(nameof(Map.Sequences)).SetValue(f.World.Map, sequences);

			var screen = (ScreenMap)RuntimeHelpers.GetUninitializedObject(typeof(ScreenMap));
			updates = [];
			typeof(ScreenMap).GetField("addOrUpdateActors", Fields).SetValue(screen, updates);
			typeof(ScreenMap).GetField("removeActors", Fields).SetValue(screen, new HashSet<Actor>());
			typeof(World).GetProperty(nameof(World.ScreenMap)).SetValue(f.World, screen);
			sprites = new RenderSprites(new ActorInitializer(f.Rifle, new TypeDictionary()), new RenderSpritesInfo());
			f.Rifle.AddTrait(sprites);
			return f.Rifle;
		}

		[Test]
		public void CompletionCanStartAnotherSequenceDuringTheSameTick()
		{
			var actor = MakeActor(out _, out _);
			var anim = new Animation(actor.World, "unit");
			var completions = 0;
			anim.PlayBackwardsThen("once", () =>
			{
				completions++;
				Assert.That(anim.CurrentFrame, Is.Zero);
				anim.PlayRepeating("idle");
			});

			Assert.That(anim.CurrentFrame, Is.EqualTo(2));
			anim.Tick(25);
			Assert.That(anim.CurrentFrame, Is.EqualTo(1));
			anim.Tick(50);
			Assert.That(completions, Is.EqualTo(1));
			Assert.That(anim.CurrentSequence.Name, Is.EqualTo("idle"));

			// The existing catch-up loop adds the new sequence's tick to its initial delay.
			anim.Tick(159);
			Assert.That(anim.CurrentFrame, Is.Zero);
			anim.Tick(1);
			Assert.That(anim.CurrentFrame, Is.EqualTo(1));
			anim.Tick(3 * 80);
			Assert.That(anim.CurrentFrame, Is.Zero);
			Assert.That(completions, Is.EqualTo(1));
		}

		[Test]
		public void PausedAndFetchedPlaybackPreserveSamplingAndDirection()
		{
			var actor = MakeActor(out _, out _);
			var paused = true;
			var anim = new Animation(actor.World, "unit", () => paused);
			var reads = 0;
			anim.PlayFetchIndex("idle", () => ++reads);
			Assert.That(anim.CurrentFrame, Is.EqualTo(1));
			anim.Tick();
			Assert.That(reads, Is.EqualTo(1));
			paused = false;
			anim.Tick();
			Assert.That(anim.CurrentFrame, Is.EqualTo(2));
			anim.Tick(500);
			Assert.That(reads, Is.EqualTo(3));

			var direction = -1;
			anim.PlayFetchDirection("idle", () => direction);
			anim.Tick(80);
			Assert.That(anim.CurrentFrame, Is.EqualTo(3));
			direction = 0;
			anim.Tick(160);
			Assert.That(anim.CurrentFrame, Is.EqualTo(3));
			direction = 1;
			anim.Tick(80);
			Assert.That(anim.CurrentFrame, Is.Zero);
			anim.PlayThen("once", () => Assert.Fail("superseded callback"));
			anim.Play("still");
			anim.Tick(400);
			Assert.That(anim.CurrentFrame, Is.Zero);
			Assert.That(reads, Is.EqualTo(3));
		}

		[Test]
		public void BoundsUpdatesTrackVisibilitySequenceAndChangingOffsets()
		{
			var actor = MakeActor(out var sprites, out var updates);
			var first = new Animation(actor.World, "unit");
			var second = new Animation(actor.World, "unit");
			first.PlayRepeating("idle");
			second.PlayRepeating("idle");
			var hidden = true;
			var reads = 0;
			var x = 0;
			sprites.Add(new AnimationWithOffset(first, null, () => hidden));
			sprites.Add(new AnimationWithOffset(second, () =>
			{
				reads++;
				return new WVec(x, 0, 0);
			}, () => hidden));

			void Tick(bool changed)
			{
				updates.Clear();
				((ITick)sprites).Tick(actor);
				Assert.That(updates.Contains(actor), Is.EqualTo(changed));
			}

			Tick(true);
			Tick(false);
			x = 123;
			Tick(true);
			hidden = false;
			Tick(true);
			Tick(false);
			first.ReplaceAnim("still");
			Tick(true);
			Assert.That(reads, Is.EqualTo(6));
		}

		[Test]
		public void FetchCallbackCanSwitchToOneShotPlayback()
		{
			var actor = MakeActor(out _, out _);
			var anim = new Animation(actor.World, "unit");
			var reads = 0;
			var completed = 0;
			anim.PlayFetchIndex("idle", () =>
			{
				if (++reads == 1)
					return 1;

				anim.PlayThen("once", () => completed++);
				return 0;
			});

			anim.Tick();
			Assert.That(anim.CurrentSequence.Name, Is.EqualTo("once"));
			anim.Tick(75);
			Assert.That(reads, Is.EqualTo(2));
			Assert.That(completed, Is.EqualTo(1));
		}

		static Func<WVec> AddOverlay(Actor actor, RenderSprites sprites, int offset, bool follow = false)
		{
			var overlay = new WithIdleOverlayInfo();
			typeof(WithIdleOverlayInfo).GetField(nameof(overlay.Image)).SetValue(overlay, "unit");
			typeof(WithIdleOverlayInfo).GetField(nameof(overlay.Sequence)).SetValue(overlay, "idle");
			typeof(WithIdleOverlayInfo).GetField(nameof(overlay.Offset)).SetValue(overlay, new WVec(offset, -offset, offset));
			typeof(WithIdleOverlayInfo).GetField(nameof(overlay.FollowBodySpriteOffset)).SetValue(overlay, follow);
			actor.AddTrait(new WithIdleOverlay(actor, overlay));
			var wrappers = (IList)typeof(RenderSprites).GetField("anims", Fields).GetValue(sprites);
			var wrapper = wrappers[wrappers.Count - 1];
			return ((AnimationWithOffset)wrapper.GetType().GetField("Animation").GetValue(wrapper)).OffsetFunc;
		}

		[Test]
		public void CenteredOverlayStillValidatesLazyFacings()
		{
			var actor = MakeActor(out var sprites, out _);
			var body = actor.Trait<BodyOrientation>();
			var lazy = new Lazy<int>(() => throw new InvalidOperationException("missing quantization"));
			typeof(BodyOrientation).GetField("quantizedFacings", Fields).SetValue(body, lazy);
			var offset = AddOverlay(actor, sprites, 0);
			Assert.Throws<InvalidOperationException>(() => offset());
		}

		[Test]
		public void CenteredOverlayFollowingSpriteKeepsTheFramesOffset()
		{
			using var sheet = new Sheet(SheetType.Indexed, new Size(4, 4));
			Sprite Frame(int x) => new(sheet, new Rectangle(0, 0, 2, 2), 0, new Vector3(x, 0, 0), TextureChannel.Red);
			var actor = MakeActor(out var sprites, out _, [Frame(1), Frame(5), Frame(0), Frame(0)]);
			var terrain = (DefaultTerrain)RuntimeHelpers.GetUninitializedObject(typeof(DefaultTerrain));
			typeof(DefaultTerrain).GetField(nameof(DefaultTerrain.TileSize)).SetValue(terrain, new Size(32, 32));
			typeof(Ruleset).GetField(nameof(Ruleset.TerrainInfo)).SetValue(actor.World.Map.Rules, terrain);
			typeof(Map).GetField(nameof(Map.Grid)).SetValue(actor.World.Map, new MapGrid(new MiniYaml(null, [])));
			var body = new WithSpriteBody(new ActorInitializer(actor, new TypeDictionary()), new WithSpriteBodyInfo());
			actor.AddTrait(body);
			body.DefaultAnimation.PlayRepeating("idle");
			var offset = AddOverlay(actor, sprites, 0, true);
			Assert.That(offset(), Is.EqualTo(new WVec(32, 0, 0)));
			body.DefaultAnimation.Tick(80);
			Assert.That(offset(), Is.EqualTo(new WVec(160, 0, 0)));
		}

		[TestCase(0, 0)]
		[TestCase(8, 0)]
		[TestCase(32, 0)]
		[TestCase(32, 234)]
		public void IdleOverlayKeepsFacingCallbacksAndWorldOffset(int facings, int x)
		{
			var actor = MakeActor(out var sprites, out _);
			var body = actor.Trait<BodyOrientation>();
			var info = new CountingBody();
			typeof(BodyOrientation).GetField("info", Fields).SetValue(body, info);
			var lazy = new Lazy<int>(() => facings);
			typeof(BodyOrientation).GetField("quantizedFacings", Fields).SetValue(body, lazy);
			var offset = AddOverlay(actor, sprites, x);
			Assert.That(lazy.IsValueCreated, Is.False);
			var facing = actor.Trait<IFacing>();
			var reference = new BodyOrientationInfo();
			for (var i = 0; i < 1024; i += 17)
			{
				facing.Facing = new WAngle(i);
				var expected = reference.LocalToWorld(new WVec(x, -x, x).Rotate(reference.QuantizeOrientation(actor.Orientation, facings)));
				Assert.That(offset(), Is.EqualTo(expected));
			}

			Assert.That(lazy.IsValueCreated, Is.True);
			Assert.That(info.Calls, Is.EqualTo(facings == 0 ? 0 : 61));
		}
	}
}
