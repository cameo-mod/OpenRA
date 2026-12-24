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
using System.Diagnostics;

namespace OpenRA.Mods.Common.Traits
{
	/// <summary>
	/// M6_TIME_SPANS_01 (DEV only, record only): the named time spans of one bot module call. The module calls Begin at the top of its BotTick and End
	/// after each part; the bot adds them to that call's "slow" decision row when the call took 5 ms or more. No decision reads a value here.
	/// </summary>
	public sealed class BotDevSpans
	{
		const int Capacity = 16;
		readonly string[] keys = new string[Capacity];
		readonly long[] ticks = new long[Capacity];
		long last;

		public int Count { get; private set; }

		public void Begin()
		{
			Count = 0;
			last = Stopwatch.GetTimestamp();
		}

		// Adds the time since Begin or the previous End to this row key. A key used again adds up, so a row never names a key twice.
		public void End(string key)
		{
			var now = Stopwatch.GetTimestamp();
			var i = 0;
			while (i < Count && keys[i] != key)
				i++;

			if (i < Capacity)
			{
				if (i == Count)
				{
					keys[i] = key;
					ticks[i] = 0;
					Count++;
				}

				ticks[i] += now - last;
			}

			last = now;
		}

		public string Key(int index) => keys[index];
		public long Us(int index) => ticks[index] * 1000000L / Stopwatch.Frequency;
	}

	// DEV only: a bot module that keeps such spans for its last BotTick.
	public interface IBotDevSpans
	{
		BotDevSpans DevSpans { get; }
	}
}
#endif
