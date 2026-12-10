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

using System.Linq;
using System.Reflection;
using NUnit.Framework;
using OpenRA.Mods.Common.Traits;

namespace OpenRA.Test
{
	// CLOAK-DETECT-01: DetectCloaked.Range no longer builds a LINQ chain per call. It must still equal
	// Util.ApplyPercentageModifiers(Info.Range.Length, modifiers) for every modifier list, including the ones that
	// leave a fraction (the decimal product is truncated once, at the end).
	[TestFixture]
	public sealed class DetectCloakedRangeTest
	{
		const BindingFlags Fields = BindingFlags.Instance | BindingFlags.NonPublic | BindingFlags.Public;

		sealed class Modifier : IDetectCloakedModifier
		{
			readonly int percent;
			public Modifier(int percent) { this.percent = percent; }
			int IDetectCloakedModifier.GetDetectCloakedModifier() => percent;
		}

		static DetectCloaked Detector(params int[] percents)
		{
			var trait = new DetectCloaked(new DetectCloakedInfo());
			typeof(DetectCloaked).GetField("rangeModifiers", Fields)
				.SetValue(trait, percents.Select(p => (IDetectCloakedModifier)new Modifier(p)).ToArray());
			return trait;
		}

		static int Expected(DetectCloaked trait, params int[] percents)
			=> OpenRA.Mods.Common.Util.ApplyPercentageModifiers(trait.Info.Range.Length, percents);

		[TestCase(new int[0])]
		[TestCase(new[] { 100 })]
		[TestCase(new[] { 50 })]
		[TestCase(new[] { 33 })]
		[TestCase(new[] { 150, 33 })]
		[TestCase(new[] { 33, 150 })]
		[TestCase(new[] { 250, 250, 7 })]
		[TestCase(new[] { 0 })]
		[TestCase(new[] { 99, 101, 99, 101 })]
		public void RangeEqualsTheLinqFormula(int[] percents)
		{
			var trait = Detector(percents);
			Assert.That(trait.Range.Length, Is.EqualTo(Expected(trait, percents)));
		}

		[Test]
		public void ADisabledDetectorHasNoRange()
		{
			var trait = Detector(200);
			typeof(ConditionalTrait<DetectCloakedInfo>).GetField("<IsTraitDisabled>k__BackingField", Fields).SetValue(trait, true);

			Assert.That(trait.IsTraitDisabled, Is.True);
			Assert.That(trait.Range.Length, Is.Zero);
		}

		[Test]
		public void TheModifiersAreReadLiveOnEveryCall()
		{
			var live = new Modifier(100);
			var trait = new DetectCloaked(new DetectCloakedInfo());
			typeof(DetectCloaked).GetField("rangeModifiers", Fields).SetValue(trait, new IDetectCloakedModifier[] { live });
			Assert.That(trait.Range.Length, Is.EqualTo(trait.Info.Range.Length));

			var changing = new ChangingModifier { Percent = 100 };
			typeof(DetectCloaked).GetField("rangeModifiers", Fields).SetValue(trait, new IDetectCloakedModifier[] { changing });
			var before = trait.Range.Length;
			changing.Percent = 50;
			Assert.That(trait.Range.Length, Is.EqualTo(before / 2));
		}

		sealed class ChangingModifier : IDetectCloakedModifier
		{
			public int Percent;
			int IDetectCloakedModifier.GetDetectCloakedModifier() => Percent;
		}
	}
}
