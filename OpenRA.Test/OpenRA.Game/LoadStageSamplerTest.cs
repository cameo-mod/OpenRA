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
using System.Linq;
using NUnit.Framework;
#if CAMEO_DEV_LOGGING
using OpenRA.Support;
#endif

namespace OpenRA.Test
{
	// LOAD-BASELINE-01 plan 06 (DEV): the load-time sampler. The behaviour tests need CAMEO_DEV_LOGGING; the source pins run in every build.
	[TestFixture]
	sealed class LoadStageSamplerTest
	{
		// Identifiers that exist only for the DEV sampler. Each may appear only inside a CAMEO_DEV_LOGGING branch of the file that uses it.
		static readonly string[] DevOnlyIdentifiers = ["LoadStageSampler", "StageHook", "LoadMapTerm"];

		[Test]
		public void ReleaseSourcesKeepTheSamplerInsideDevBranches()
		{
			AssertDevOnlyIdentifiersAreGated(FindEngineSource(Path.Combine("OpenRA.Game", "Support", "PerfTimer.cs")));
			AssertDevOnlyIdentifiersAreGated(FindEngineSource(Path.Combine("OpenRA.Game", "Map", "MapCache.cs")));
			AssertDevOnlyIdentifiersAreGated(FindEngineSource(Path.Combine("OpenRA.Game", "Map", "MapPreview.cs")));
		}

		[Test]
		public void SamplerCodeMakesNoForbiddenCallsAndDepthAccountingComesFirst()
		{
			var lines = File.ReadAllLines(FindEngineSource(Path.Combine("OpenRA.Game", "Support", "LoadStageSampler.cs")));
			var code = lines.Select(l => l.Trim()).Where(l => !l.StartsWith("//", StringComparison.Ordinal)).ToArray();
			foreach (var forbidden in new[] { "GC.Collect(", "GetTotalMemory(true)", "File.", "Directory.", "new PerfTimer", "System.IO" })
				Assert.That(code.Any(l => l.Contains(forbidden, StringComparison.Ordinal)), Is.False, forbidden);

			var text = string.Join("\n", lines);
			var step1 = text.IndexOf("// Step 1,", StringComparison.Ordinal);
			var step23 = text.IndexOf("// Steps 2 and 3", StringComparison.Ordinal);
			Assert.That(step1, Is.GreaterThan(-1));
			Assert.That(step1, Is.LessThan(step23), "the depth accounting must come before the early returns");
		}

		static string FindEngineSource(string relative)
		{
			// Walk up from the test binary until the engine tree that holds the file is found.
			var dir = new DirectoryInfo(AppContext.BaseDirectory);
			for (var depth = 0; depth < 10 && dir != null; depth++, dir = dir.Parent)
			{
				var candidate = Path.Combine(dir.FullName, relative);
				if (File.Exists(candidate))
					return candidate;
			}

			Assert.Fail("Could not find " + relative + " above " + AppContext.BaseDirectory);
			return null;
		}

		static void AssertDevOnlyIdentifiersAreGated(string path)
		{
			// Each stack frame is one #if; a frame counts as DEV while it is an #if CAMEO_DEV_LOGGING and has not reached #else.
			var frames = new Stack<(bool IsDev, bool InElse)>();
			var lines = File.ReadAllLines(path);
			for (var i = 0; i < lines.Length; i++)
			{
				var line = lines[i].Trim();
				if (line.StartsWith("#if", StringComparison.Ordinal))
					frames.Push((line.StartsWith("#if CAMEO_DEV_LOGGING", StringComparison.Ordinal), false));
				else if (line.StartsWith("#else", StringComparison.Ordinal) && frames.Count > 0)
					frames.Push((frames.Pop().IsDev, true));
				else if (line.StartsWith("#endif", StringComparison.Ordinal) && frames.Count > 0)
					frames.Pop();
				else if (!line.StartsWith("//", StringComparison.Ordinal))
				{
					var inDev = frames.Any(f => f.IsDev && !f.InElse);
					foreach (var id in DevOnlyIdentifiers)
						if (!inDev && lines[i].Contains(id, StringComparison.Ordinal))
							Assert.Fail(path + ":" + (i + 1) + " uses " + id + " outside CAMEO_DEV_LOGGING");
				}
			}
		}

#if CAMEO_DEV_LOGGING
		// A clock that moves forward a fixed step on every read, so every probe interval is positive and deterministic.
		sealed class StepClock
		{
			long now = 1000;

			public long Read()
			{
				now += 10;
				return now;
			}
		}

		[SetUp]
		public void Fresh()
		{
			LoadStageSampler.ResetForTests();
		}

		[TearDown]
		public void Off()
		{
			LoadStageSampler.ResetForTests();
		}

		static List<LoadStageRow> StageRows()
		{
			return LoadStageSampler.DrainStages(out _);
		}

		[Test]
		public void AllowListIsSixteenExactNamesAndThreePrefixes()
		{
			foreach (var name in new[]
			{
				"NewWorld", "NewWorld.PrepareMap", "NewWorld.WorldCtor", "NewWorldRenderer",
				"GC.Collect (pre-LoadComplete)", "LoadComplete", "GC.Collect (post-LoadComplete)",
				"SpriteFonts", "LoadMaps", "StartGame", "PrepareMap.InitializeLoaders", "PrepareMap.LoadSprites",
				"Map.Music", "LoadSequences", "Map", "first_tick",
				"LoadReservations.LoadFrames (wave files 3 of 5)", "LoadReservations.BuildSheets (x)", "Precache 32",
			})
				Assert.That(LoadStageSampler.IsAllowed(name), Is.True, name);

			foreach (var name in new[] { "Load replays", "RemoteMapDetails", "Sequence", "Renderer.SaveScreenshot", "LoadMaps.Extra", "Precache", null })
				Assert.That(LoadStageSampler.IsAllowed(name), Is.False, name);
		}

		[Test]
		public void NestingDeeperThanSixteenReadsMinusOneAndTheDepthReturnsToZero()
		{
			for (var i = 0; i < 20; i++)
				LoadStageSampler.OnStage("SpriteFonts", true);
			for (var i = 0; i < 20; i++)
				LoadStageSampler.OnStage("SpriteFonts", false);

			var ends = StageRows().Where(r => !r.Begin).ToList();
			Assert.That(ends.Count, Is.EqualTo(20));
			Assert.That(ends.Count(r => r.BeginSelfTicks == -1), Is.EqualTo(4), "the 17th to 20th begins have no stack slot");
			Assert.That(ends.Count(r => r.BeginSelfTicks >= 0), Is.EqualTo(16));
			Assert.That(LoadStageSampler.ProbeStackOverflow, Is.True);

			// Back at depth zero: a fresh pair reads its own begin hook again.
			LoadStageSampler.OnStage("SpriteFonts", true);
			LoadStageSampler.OnStage("SpriteFonts", false);
			Assert.That(StageRows().Last().BeginSelfTicks, Is.GreaterThanOrEqualTo(0));
		}

		[Test]
		public void AnUnsampledSpanDoesNotDisturbTheStageInsideIt()
		{
			LoadStageSampler.OnStage("Load replays", true);
			LoadStageSampler.OnStage("SpriteFonts", true);
			LoadStageSampler.OnStage("SpriteFonts", false);
			LoadStageSampler.OnStage("Load replays", false);

			var rows = StageRows();
			Assert.That(rows.Count, Is.EqualTo(2), "only the allowed stage is sampled");
			Assert.That(rows[1].BeginSelfTicks, Is.GreaterThanOrEqualTo(0));
		}

		[Test]
		public void ChildrenProbeIsTheChildrenShareOfTheParentByTheDefinedFormula()
		{
			var clock = new StepClock();
			LoadStageSampler.Clock = clock.Read;

			LoadStageSampler.OnStage("LoadMaps", true);
			LoadStageSampler.OnStage("SpriteFonts", true);
			LoadStageSampler.OnStage("SpriteFonts", false);
			LoadStageSampler.OnStage("LoadMaps", false);

			var rows = StageRows();
			Assert.That(rows.Count, Is.EqualTo(4));
			var parentBegin = rows[0];
			var parentEnd = rows[3];
			Assert.That(parentEnd.BeginSelfTicks, Is.GreaterThan(0));
			Assert.That(rows[2].BeginSelfTicks, Is.GreaterThan(0), "the child end row reads its own begin hook");
			Assert.That(parentEnd.ProbeChildrenTicks,
				Is.EqualTo(parentEnd.ProbeCumTicks - parentBegin.ProbeCumTicks - parentEnd.BeginSelfTicks));
			Assert.That(parentEnd.ProbeChildrenTicks, Is.GreaterThan(0));
		}

		[Test]
		public void StageRingKeepsItsCapacityAndCountsTheRestAndDrainFreesIt()
		{
			for (var i = 0; i < 1100; i++)
			{
				LoadStageSampler.OnStage("SpriteFonts", true);
				LoadStageSampler.OnStage("SpriteFonts", false);
			}

			var rows = LoadStageSampler.DrainStages(out var dropped);
			Assert.That(rows.Count, Is.EqualTo(LoadStageSampler.StageCapacity));
			Assert.That(dropped, Is.EqualTo(2200 - LoadStageSampler.StageCapacity));
			Assert.That(rows.Select(r => r.Seq), Is.Ordered.Ascending);

			LoadStageSampler.OnStage("SpriteFonts", true);
			LoadStageSampler.OnStage("SpriteFonts", false);
			Assert.That(LoadStageSampler.DrainStages(out var droppedAgain).Count, Is.EqualTo(2));
			Assert.That(droppedAgain, Is.Zero);
		}

		[Test]
		public void AFaultInsideTheSamplingStepDisablesItAndNeverReachesTheCaller()
		{
			LoadStageSampler.FaultForTests = () => throw new InvalidOperationException("test fault");
			Assert.DoesNotThrow(() => LoadStageSampler.OnStage("SpriteFonts", true));
			LoadStageSampler.FaultForTests = null;
			Assert.That(LoadStageSampler.Disabled, Is.True);

			Assert.DoesNotThrow(() => LoadStageSampler.OnStage("SpriteFonts", false));
			Assert.That(StageRows(), Is.Empty);
		}

		[Test]
		public void PerfTimerNamedLikeAnAllowedStageIsIgnoredInsideAMap()
		{
			LoadStageSampler.OnStage("LoadMaps", true);
			LoadStageSampler.MapBegin("some map");
			LoadStageSampler.OnStage("Map", true);
			LoadStageSampler.OnStage("Map", false);
			LoadStageSampler.MapEnd();
			LoadStageSampler.OnStage("LoadMaps", false);

			var rows = StageRows();
			Assert.That(rows.Count, Is.EqualTo(2), "only the LoadMaps begin and end rows");
			Assert.That(rows.All(r => r.Stage == "LoadMaps"), Is.True);
		}

		[Test]
		public void MapMarksAreNoOpsOutsideTheLoadMapsWindow()
		{
			LoadStageSampler.MapBegin("outside");
			var stamp = LoadStageSampler.Stamp();
			Assert.That(stamp, Is.Zero);
			LoadStageSampler.MapTerm(LoadMapTerm.Uid, stamp);
			LoadStageSampler.MapUid("uid");
			LoadStageSampler.MapEnd();

			Assert.That(LoadStageSampler.DrainMaps(out _), Is.Empty);
		}

		[Test]
		public void MapRecordKeepsItsUidAndTermsInsideTheWindow()
		{
			LoadStageSampler.OnStage("LoadMaps", true);
			LoadStageSampler.MapBegin("alpha");
			var uidStamp = LoadStageSampler.Stamp();
			LoadStageSampler.MapTerm(LoadMapTerm.Uid, uidStamp);
			LoadStageSampler.MapUid("uid-a");
			var updateStamp = LoadStageSampler.Stamp();
			LoadStageSampler.MapTerm(LoadMapTerm.Update, updateStamp);
			LoadStageSampler.MapPngDecoded(false);
			LoadStageSampler.MapEnd();
			LoadStageSampler.OnStage("LoadMaps", false);

			var records = LoadStageSampler.DrainMaps(out var dropped);
			Assert.That(dropped, Is.Zero);
			Assert.That(records.Count, Is.EqualTo(1));
			var record = records[0];
			Assert.That(record.Name, Is.EqualTo("alpha"));
			Assert.That(record.Uid, Is.EqualTo("uid-a"));
			Assert.That(record.Open, Is.False);
			Assert.That(record.Failed, Is.False);
			Assert.That(record.PngDecoded, Is.False);
		}

		[Test]
		public void MapFailedAndASecondMapBeginCloseTheOpenEntryAsFailed()
		{
			LoadStageSampler.OnStage("LoadMaps", true);
			LoadStageSampler.MapBegin("a");
			LoadStageSampler.MapBegin("b");
			LoadStageSampler.MapFailed();
			LoadStageSampler.MapBegin("c");
			LoadStageSampler.MapEnd();
			LoadStageSampler.OnStage("LoadMaps", false);

			var records = LoadStageSampler.DrainMaps(out _);
			Assert.That(records.Select(r => r.Name), Is.EqualTo(new[] { "a", "b", "c" }));
			Assert.That(records.Select(r => r.Failed), Is.EqualTo(new[] { true, true, false }));
			Assert.That(records.All(r => !r.Open), Is.True);
		}

		[Test]
		public void TermsAreDerivedAndClampedAndFlagInconsistentMarks()
		{
			var record = new LoadMapRecord { TotalTicks = 100, UidTicks = 10, UpdateTicks = 50, RulesTicks = 20, PngTicks = 5 };
			Assert.That(record.OpenPackageTicks, Is.EqualTo(40));
			Assert.That(record.YamlParseTicks, Is.EqualTo(25));
			Assert.That(record.TermInconsistent, Is.False);

			var inconsistent = new LoadMapRecord { TotalTicks = 10, UidTicks = 20, UpdateTicks = 5, RulesTicks = 4, PngTicks = 4 };
			Assert.That(inconsistent.OpenPackageTicks, Is.Zero);
			Assert.That(inconsistent.YamlParseTicks, Is.Zero);
			Assert.That(inconsistent.TermInconsistent, Is.True);
		}
#endif
	}
}
