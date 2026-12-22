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

#if CAMEO_DEV_LOGGING
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;

namespace OpenRA.Support
{
	/// <summary>LOAD-BASELINE-01 plan 06 (DEV only): the map-scan terms that have a mark (plan section 3.4).</summary>
	public enum LoadMapTerm
	{
		Uid,
		Update,
		Rules,
		Png,
	}

	/// <summary>
	/// One begin or end row of an allowed load stage. Times are raw Stopwatch ticks. -1 in BeginSelfTicks or
	/// ProbeChildrenTicks means not applicable (the file writes null).
	/// </summary>
	public struct LoadStageRow
	{
		public long Seq;
		public long PairSeq;
		public int LoadIndex;
		public int BeginLoadIndex;
		public WorldType? LoadWorldType;
		public string Stage;
		public bool Begin;
		public int Thread;
		public long TicksSinceOrigin;
		public long ProbeCumTicks;
		public long BeginSelfTicks;
		public long ProbeChildrenTicks;
		public long WorkingSetBytes;
		public long PrivateBytes;
		public long GcTotalMemoryBytes;
		public long GcHeapBytes;
		public long GcCommittedBytes;
		public long GcFragmentedBytes;
		public long GcIndex;
		public int Gc0;
		public int Gc1;
		public int Gc2;
	}

	/// <summary>One map-folder scan entry (plan section 3.4). The derived terms are computed, not stored.</summary>
	public struct LoadMapRecord
	{
		public long Seq;
		public int LoadIndex;
		public WorldType? LoadWorldType;
		public string Name;
		public string Uid;
		public bool Open;
		public bool Failed;
		public bool PngDecoded;
		public long StartTicks;
		public long TotalTicks;
		public long UidTicks;
		public long UpdateTicks;
		public long RulesTicks;
		public long PngTicks;

		/// <summary>open_package: the total minus (a) minus the update total, clamped to 0.</summary>
		public long OpenPackageTicks => Math.Max(0, TotalTicks - UidTicks - UpdateTicks);

		/// <summary>yaml_parse (b): the update total minus (c) minus (d), clamped to 0.</summary>
		public long YamlParseTicks => Math.Max(0, UpdateTicks - RulesTicks - PngTicks);

		/// <summary>True when the marks disagree: the update total is smaller than (c) plus (d).</summary>
		public bool TermInconsistent => UpdateTicks < RulesTicks + PngTicks;
	}

	/// <summary>
	/// The load-time sampler behind PerfTimer.StageHook and the map-scan marks. Rows go to fixed rings and are drained
	/// once per world. Nothing here calls GC.Collect, touches a file, or constructs a PerfTimer. Each sampling step is
	/// inside try/catch with a sticky disabled flag. The depth accounting and the probe interval run on every path.
	/// </summary>
	public static class LoadStageSampler
	{
		public const int StageCapacity = 2048;
		public const int MapCapacity = 4096;
		public const int StackCapacity = 16;

		// Plan section 2: 15 exact names and 3 prefixes, plus "first_tick" (plan 3.3): the Dev trait emits it as a begin and end pair
		// at its first tick, so the load-to-first-tick gap is a row pair with memory. Nothing else is sampled.
		static readonly HashSet<string> ExactStages = new(StringComparer.Ordinal)
		{
			"NewWorld", "NewWorld.PrepareMap", "NewWorld.WorldCtor", "NewWorldRenderer",
			"GC.Collect (pre-LoadComplete)", "LoadComplete", "GC.Collect (post-LoadComplete)",
			"SpriteFonts", "LoadMaps", "StartGame",
			"PrepareMap.InitializeLoaders", "PrepareMap.LoadSprites", "Map.Music",
			"LoadSequences", "Map", "first_tick",
		};

		static readonly string[] PrefixStages = { "LoadReservations.LoadFrames", "LoadReservations.BuildSheets", "Precache " };

		static readonly object Sync = new();
		static readonly LoadStageRow[] Stages = new LoadStageRow[StageCapacity];
		static readonly LoadMapRecord[] Maps = new LoadMapRecord[MapCapacity];
		static readonly bool[] stageTaken = new bool[StageCapacity];
		static readonly bool[] mapTaken = new bool[MapCapacity];
		static long stageSeq;
		static long stageDrainedTo;
		static long stageDropped;
		static long mapSeq;
		static long mapDrainedTo;
		static long mapsDropped;
		static int loadIndex;
		static WorldType? pendingWorld, currentWorld;
		static int startupThread, loaderThread, firstRealIndex, realWorlds;
		static bool baselineDrained;
		static long originTicks = -1;
		static volatile bool capturing;
		static volatile bool disabled;
		static long probeCumTicks;
		static long probeCalls;
		static long probeMaxTicks;
		static volatile bool probeStackOverflow;
		static Process process;

		/// <summary>The time source. The default is the Stopwatch; the DEV tests replace it.</summary>
		public static Func<long> Clock = Stopwatch.GetTimestamp;

		/// <summary>DEV tests only: called inside the sampling step, so a test can check the sticky disabled flag.</summary>
		public static Action FaultForTests;

		[ThreadStatic] static int depth;
		[ThreadStatic] static long[] beginSelfStack;
		[ThreadStatic] static long[] beginCumStack;
		[ThreadStatic] static int[] beginOwnerStack;
		[ThreadStatic] static long[] beginSeqStack;
		[ThreadStatic] static bool inHook;
		[ThreadStatic] static bool inMapLoad;
		[ThreadStatic] static bool hasOpenMap;
		[ThreadStatic] static long openMapSeq;

		public static bool Disabled => disabled;
		public static bool Capturing => capturing;
		public static long ProbeTotalTicks => Interlocked.Read(ref probeCumTicks);
		public static long ProbeCalls => Interlocked.Read(ref probeCalls);
		public static long ProbeMaxTicks => probeMaxTicks;
		public static bool ProbeStackOverflow => probeStackOverflow;

		public static double TicksToMs(long ticks) => ticks * 1000.0 / Stopwatch.Frequency;

		public static bool IsAllowed(string name)
		{
			if (name == null)
				return false;

			if (ExactStages.Contains(name))
				return true;

			foreach (var prefix in PrefixStages)
				if (name.StartsWith(prefix, StringComparison.Ordinal))
					return true;

			return false;
		}

		/// <summary>
		/// The stage hook. PerfTimer calls it on a begin edge (before its start stamp) and on an end edge (after its end stamp).
		/// </summary>
		public static void OnStage(string name, bool begin)
		{
			// Step 1, depth accounting: unconditional, before any early return. Integer work only.
			var t0 = Clock();
			var cumAtStart = probeCumTicks;
			var slot = depth;
			var beginSelf = -1L;
			var beginCum = 0L;
			if (begin)
			{
				depth++;
				if (slot < StackCapacity)
				{
					beginOwnerStack ??= new int[StackCapacity];
					beginOwnerStack[slot] = -1;
					beginSeqStack ??= new long[StackCapacity];
					beginSeqStack[slot] = -1;
					beginSelfStack ??= new long[StackCapacity];
					beginCumStack ??= new long[StackCapacity];
				}
			}
			else if (depth > 0)
			{
				depth--;
				slot = depth;
				if (slot < StackCapacity && beginSelfStack != null)
				{
					beginSelf = beginSelfStack[slot];
					beginCum = beginCumStack[slot];
				}
				else
					probeStackOverflow = true;
			}
			else
			{
				// Unmatched end edge (no open begin on this thread): flag it, so a -1 is never read as a plain value.
				probeStackOverflow = true;
			}

			// Steps 2 and 3: early returns, then sampling. Only sampling is skipped; step 4 still runs.
			try
			{
				if (!disabled && !inHook && !inMapLoad && IsAllowed(name))
				{
					inHook = true;
					try
					{
						Sample(name, begin, cumAtStart, t0, beginSelf, beginCum, slot);
					}
					finally
					{
						inHook = false;
					}
				}
			}
			catch (Exception)
			{
				disabled = true;
			}

			// Step 4, probe interval: the whole call (steps 1 to 3). Outside any try, on every path.
			var t1 = Clock();
			var probe = t1 - t0;
			Interlocked.Add(ref probeCumTicks, probe);
			Interlocked.Increment(ref probeCalls);
			if (probe > probeMaxTicks)
				probeMaxTicks = probe;

			if (begin && slot < StackCapacity)
			{
				beginSelfStack[slot] = probe;
				beginCumStack[slot] = cumAtStart;
			}
		}

		static void Sample(string name, bool begin, long cumAtStart, long t0, long beginSelf, long beginCum, int slot)
		{
			FaultForTests?.Invoke();

			var row = new LoadStageRow
			{
				PairSeq = -1,
				Stage = name,
				Begin = begin,
				Thread = Environment.CurrentManagedThreadId,
				ProbeCumTicks = cumAtStart,
				BeginSelfTicks = begin ? -1 : beginSelf,
				ProbeChildrenTicks = !begin && beginSelf >= 0 ? cumAtStart - beginCum - beginSelf : -1,
			};

			ReadMemory(ref row);

			if (name == "LoadMaps")
				capturing = begin;

			lock (Sync)
			{
				if (begin && name == "NewWorld")
				{
					loadIndex++;
					currentWorld = pendingWorld;
					pendingWorld = null;
					if (currentWorld == WorldType.Regular && ++realWorlds == 1)
						firstRealIndex = loadIndex;
					// Game.StartGame builds the Map just before NewWorld: that pair belongs to the world now starting.
					for (var s = Math.Max(stageDrainedTo, stageSeq - 2); s < stageSeq; s++)
					{
						ref var map = ref Stages[s % StageCapacity];
						if (map.Stage == "Map" && map.Thread == row.Thread)
							map.LoadIndex = map.BeginLoadIndex = loadIndex;
					}
				}

				row.LoadIndex = AttributionIndex();
				if (begin && slot < StackCapacity)
					beginOwnerStack[slot] = row.LoadIndex;
				row.BeginLoadIndex = begin ? row.LoadIndex : slot < StackCapacity && beginOwnerStack != null ? beginOwnerStack[slot] : -1;
				row.LoadWorldType = row.LoadIndex > 0 ? currentWorld : null;
				if (originTicks < 0)
					originTicks = t0;

				row.TicksSinceOrigin = t0 - originTicks;

				if (stageSeq - stageDrainedTo >= StageCapacity)
				{
					stageDropped++;
					return;
				}

				row.Seq = stageSeq;
				if (slot < StackCapacity && beginSeqStack != null)
				{
					if (begin)
						beginSeqStack[slot] = stageSeq;
					else
					{
						var pair = beginSeqStack[slot];
						if (pair >= stageDrainedTo && pair < stageSeq)
						{
							ref var first = ref Stages[pair % StageCapacity];
							if (!stageTaken[pair % StageCapacity] && first.Seq == pair && first.Begin && first.Stage == name && first.Thread == row.Thread)
							{
								first.PairSeq = stageSeq;
								row.PairSeq = pair;
							}
						}
					}
				}
				stageTaken[stageSeq % StageCapacity] = false;
				Stages[stageSeq % StageCapacity] = row;
				stageSeq++;
			}
		}

		static void ReadMemory(ref LoadStageRow row)
		{
			process ??= Process.GetCurrentProcess();
			process.Refresh();
			row.WorkingSetBytes = process.WorkingSet64;
			row.PrivateBytes = process.PrivateMemorySize64;
			row.GcTotalMemoryBytes = GC.GetTotalMemory(false);
			var info = GC.GetGCMemoryInfo();
			row.GcHeapBytes = info.HeapSizeBytes;
			row.GcCommittedBytes = info.TotalCommittedBytes;
			row.GcFragmentedBytes = info.FragmentedBytes;
			row.GcIndex = info.Index;
			row.Gc0 = GC.CollectionCount(0);
			row.Gc1 = GC.CollectionCount(1);
			row.Gc2 = GC.CollectionCount(2);
		}

		/// <summary>Starts a map-scan entry. Every LoadMapInternal run sets InMapLoad, inside the LoadMaps window or not.</summary>
		public static void MapBegin(string name)
		{
			var start = Clock();
			try
			{
				inMapLoad = true;
				lock (Sync)
				{
					// A second MapBegin on this thread closes the first entry as failed.
					CloseOpenMapLocked(true, start);

					if (!capturing || disabled)
						return;

					if (mapSeq - mapDrainedTo >= MapCapacity)
					{
						mapsDropped++;
						return;
					}

					openMapSeq = mapSeq;
					mapTaken[mapSeq % MapCapacity] = false;
					var index = AttributionIndex();
					Maps[mapSeq % MapCapacity] = new LoadMapRecord { Seq = mapSeq, Name = name, Open = true, StartTicks = start, LoadIndex = index, LoadWorldType = index > 0 ? currentWorld : null };
					hasOpenMap = true;
					mapSeq++;
				}
			}
			catch (Exception)
			{
				disabled = true;
			}
			finally
			{
				MarkEnd(start);
			}
		}

		/// <summary>Closes the entry normally. Called after the per-map PerfTimer has closed.</summary>
		public static void MapEnd()
		{
			var start = Clock();
			try
			{
				lock (Sync)
					CloseOpenMapLocked(false, start);
			}
			catch (Exception)
			{
				disabled = true;
			}
			finally
			{
				inMapLoad = false;
				MarkEnd(start);
			}
		}

		/// <summary>Closes the entry as failed. Called from the catch of LoadMapInternal.</summary>
		public static void MapFailed()
		{
			var start = Clock();
			try
			{
				lock (Sync)
					CloseOpenMapLocked(true, start);
			}
			catch (Exception)
			{
				disabled = true;
			}
			finally
			{
				inMapLoad = false;
				MarkEnd(start);
			}
		}

		/// <summary>The start stamp of a term, or 0 outside the LoadMaps window, where every mark is then a no-op.</summary>
		public static long Stamp()
		{
			var start = Clock();
			try
			{
				return capturing && inMapLoad && !disabled ? start : 0;
			}
			catch (Exception)
			{
				disabled = true;
				return 0;
			}
			finally
			{
				MarkEnd(start);
			}
		}

		/// <summary>Records the duration of one term of the open entry: from its stamp to now.</summary>
		public static void MapTerm(LoadMapTerm term, long stamp)
		{
			var start = Clock();
			try
			{
				if (stamp != 0)
				{
					lock (Sync)
					{
						if (hasOpenMap)
						{
							ref var rec = ref OpenMapRef();
							var ticks = start - stamp;
							switch (term)
							{
								case LoadMapTerm.Uid: rec.UidTicks = ticks; break;
								case LoadMapTerm.Update: rec.UpdateTicks = ticks; break;
								case LoadMapTerm.Rules: rec.RulesTicks = ticks; break;
								default: rec.PngTicks = ticks; break;
							}
						}
					}
				}
			}
			catch (Exception)
			{
				disabled = true;
			}
			finally
			{
				MarkEnd(start);
			}
		}

		/// <summary>Sets the map.png result of the open entry: true only when the decode branch ran.</summary>
		public static void MapPngDecoded(bool decoded)
		{
			var start = Clock();
			try
			{
				lock (Sync)
				{
					if (hasOpenMap)
					{
						OpenMapRef().PngDecoded = decoded;

						// No decode ran: the cost of the condition is not a png term (plan 06 section 3.4).
						if (!decoded)
							OpenMapRef().PngTicks = 0;
					}
				}
			}
			catch (Exception)
			{
				disabled = true;
			}
			finally
			{
				MarkEnd(start);
			}
		}

		/// <summary>Records the map UID of the open entry.</summary>
		public static void MapUid(string uid)
		{
			var start = Clock();
			try
			{
				lock (Sync)
				{
					if (hasOpenMap)
						OpenMapRef().Uid = uid;
				}
			}
			catch (Exception)
			{
				disabled = true;
			}
			finally
			{
				MarkEnd(start);
			}
		}

		public static void MarkStartupOwner()
		{
			lock (Sync)
				if (startupThread == 0)
					startupThread = Environment.CurrentManagedThreadId;
		}
		// World construction runs on the loader thread. A producer on another thread is shared.
		public static void MarkNextWorld(WorldType type)
		{
			lock (Sync)
			{
				pendingWorld = type;
				loaderThread = Environment.CurrentManagedThreadId;
			}
		}

		// Caller holds Sync. -1 is shared, 0 is before the first NewWorld.
		static int AttributionIndex() => loadIndex == 0 ?
			(startupThread != 0 && Environment.CurrentManagedThreadId == startupThread ? 0 : -1) :
			Environment.CurrentManagedThreadId == loaderThread ? loadIndex : -1;

		public static int FirstRealWorldToken(WorldType type)
		{
			lock (Sync)
				return type == WorldType.Regular && currentWorld == type && realWorlds == 1 &&
					loadIndex == firstRealIndex && Environment.CurrentManagedThreadId == loaderThread ? loadIndex : -1;
		}

		// Called under Sync. Never export only one edge. The StartGame timer wraps NewWorld,
		// so a startup begin and index-1 end belong to the world created by that pair.
		static int PairIndex(LoadStageRow row)
		{
			if (row.PairSeq < stageDrainedTo || row.PairSeq >= stageSeq)
				return -2;

			var other = Stages[row.PairSeq % StageCapacity];
			if (other.Seq != row.PairSeq || other.PairSeq != row.Seq || other.Begin == row.Begin || other.Thread != row.Thread || other.Stage != row.Stage)
				return -2;

			if (row.LoadIndex == other.LoadIndex)
				return row.LoadIndex;

			var first = row.Begin ? row : other;
			var last = row.Begin ? other : row;
			return first.Stage == "StartGame" && first.LoadIndex == 0 && last.LoadIndex == 1 ? 1 : -2;
		}

		// The simulation tick must never wait for the sampler lock. False means UNKNOWN; no row is consumed.
		public static bool TryDrainBaseline(int token, out List<LoadStageRow> stages, out List<LoadMapRecord> maps, out long selectedBeginTicks, out int selectedCompleted)
		{
			stages = null;
			maps = null;
			selectedBeginTicks = 0;
			selectedCompleted = 0;
			if (!Monitor.TryEnter(Sync))
				return false;

			try
			{
				if (baselineDrained || token <= 0 || token != firstRealIndex || loadIndex != token || realWorlds != 1 ||
					currentWorld != WorldType.Regular || disabled || capturing || stageDrainedTo != 0 || mapDrainedTo != 0 ||
					stageDropped != 0 || mapsDropped != 0 || probeStackOverflow)
					return false;

				for (var i = stageDrainedTo; i < stageSeq; i++)
					if (!stageTaken[i % StageCapacity] && Stages[i % StageCapacity].LoadIndex < 0)
						return false;

				for (var i = mapDrainedTo; i < mapSeq; i++)
				{
					if (mapTaken[i % MapCapacity])
						continue;

					var row = Maps[i % MapCapacity];
					if (row.LoadIndex < 0 || ((row.LoadIndex == 0 || row.LoadIndex == token) && row.Open))
						return false;
				}

				// Sum only begin hooks whose begin and end are both in the selected scopes.
				for (var i = stageDrainedTo; i < stageSeq; i++)
				{
					var slot = i % StageCapacity;
					var row = Stages[slot];
					var index = PairIndex(row);
					if (stageTaken[slot] || row.Begin || (index != 0 && index != token) || row.BeginSelfTicks < 0)
						continue;

					if (row.BeginSelfTicks > long.MaxValue - selectedBeginTicks)
						return false;

					selectedBeginTicks += row.BeginSelfTicks;
					selectedCompleted++;
				}

				stages = new List<LoadStageRow>();
				maps = new List<LoadMapRecord>();
				for (var i = stageDrainedTo; i < stageSeq; i++)
				{
					var slot = i % StageCapacity;
					var row = Stages[slot];
					var index = PairIndex(row);
					if (!stageTaken[slot] && (index == 0 || index == token))
					{
						row.LoadIndex = index;
						row.BeginLoadIndex = index;
						row.LoadWorldType = index == token ? currentWorld : null;
						stages.Add(row);
						stageTaken[slot] = true;
					}
				}

				for (var i = mapDrainedTo; i < mapSeq; i++)
				{
					var slot = i % MapCapacity;
					var row = Maps[slot];
					if (!mapTaken[slot] && (row.LoadIndex == 0 || row.LoadIndex == token))
					{
						maps.Add(row);
						mapTaken[slot] = true;
					}
				}

				while (stageDrainedTo < stageSeq && stageTaken[stageDrainedTo % StageCapacity])
					stageTaken[stageDrainedTo++ % StageCapacity] = false;
				while (mapDrainedTo < mapSeq && mapTaken[mapDrainedTo % MapCapacity])
					mapTaken[mapDrainedTo++ % MapCapacity] = false;
				baselineDrained = true;
				return true;
			}
			finally { Monitor.Exit(Sync); }
		}
		/// <summary>Takes the stage rows stored since the last drain, and the count of rows dropped since then.</summary>
		public static List<LoadStageRow> DrainStages(out long dropped)
		{
			var rows = new List<LoadStageRow>();
			lock (Sync)
			{
				for (var s = stageDrainedTo; s < stageSeq; s++)
					if (!stageTaken[s % StageCapacity])
						rows.Add(Stages[s % StageCapacity]);
				Array.Clear(stageTaken);

				stageDrainedTo = stageSeq;
				dropped = stageDropped;
				stageDropped = 0;
			}

			return rows;
		}

		/// <summary>Takes the closed map records since the last drain. A record still open is taken once it closes.</summary>
		public static List<LoadMapRecord> DrainMaps(out long dropped)
		{
			var rows = new List<LoadMapRecord>();
			lock (Sync)
			{
				while (mapDrainedTo < mapSeq && !Maps[mapDrainedTo % MapCapacity].Open)
				{
					if (!mapTaken[mapDrainedTo % MapCapacity])
						rows.Add(Maps[mapDrainedTo % MapCapacity]);
					mapTaken[mapDrainedTo % MapCapacity] = false;
					mapDrainedTo++;
				}

				dropped = mapsDropped;
				mapsDropped = 0;
			}

			return rows;
		}

		/// <summary>DEV tests only: clears every ring, counter and flag, and restores the default clock.</summary>
		public static void ResetForTests()
		{
			lock (Sync)
			{
				Array.Clear(Stages);
				Array.Clear(Maps);
				Array.Clear(stageTaken);
				Array.Clear(mapTaken);
				stageSeq = 0;
				stageDrainedTo = 0;
				stageDropped = 0;
				mapSeq = 0;
				mapDrainedTo = 0;
				mapsDropped = 0;
				loadIndex = 0;
				pendingWorld = currentWorld = null;
				startupThread = loaderThread = firstRealIndex = realWorlds = 0;
				baselineDrained = false;
				originTicks = -1;
				capturing = false;
				disabled = false;
				probeCumTicks = 0;
				probeCalls = 0;
				probeMaxTicks = 0;
				probeStackOverflow = false;
				Clock = Stopwatch.GetTimestamp;
				FaultForTests = null;
			}

			depth = 0;
			inHook = false;
			inMapLoad = false;
			hasOpenMap = false;
		}

		static ref LoadMapRecord OpenMapRef()
		{
			ref var row = ref Maps[openMapSeq % MapCapacity];
			// A record that crosses worlds or is touched on another thread is shared.
			if (row.LoadIndex != AttributionIndex())
			{
				row.LoadIndex = -1;
				row.LoadWorldType = null;
			}

			return ref row;
		}

		// Caller holds Sync.
		static void CloseOpenMapLocked(bool failed, long now)
		{
			if (!hasOpenMap)
				return;

			ref var rec = ref OpenMapRef();
			rec.Open = false;
			rec.Failed = failed;
			rec.TotalTicks = now - rec.StartTicks;
			hasOpenMap = false;
		}

		// A mark is a probe too (plan F2): its own interval goes into probe_cum like a hook's.
		static void MarkEnd(long start)
		{
			var probe = Clock() - start;
			Interlocked.Add(ref probeCumTicks, probe);
			Interlocked.Increment(ref probeCalls);
			if (probe > probeMaxTicks)
				probeMaxTicks = probe;
		}
	}
}
#endif
