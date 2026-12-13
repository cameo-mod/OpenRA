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
using System.Numerics;

namespace OpenRA.Support
{
	/// <summary>
	/// M5/M6 DEV: fixed log2 buckets for the per-tick aggregate of SIM-AGG. A sample's bucket is its bit length: bucket 0
	/// holds the value 0, and bucket b (1 to 40) holds the values in [2^(b-1), 2^b - 1]. A value of 2^40 or more is counted
	/// as overflow and is not placed in a bucket. The exact maximum is kept separately. A percentile is the upper bound of
	/// its bucket, so it is within a factor of two of the true value. No sorting and no per-sample allocation.
	/// </summary>
	public sealed class SimAggBuckets
	{
		public const int BucketCount = 41;

		readonly long[] counts = new long[BucketCount];
		long total;
		long overflow;
		long max;

		/// <summary>Every sample added, including the overflow ones.</summary>
		public long Total => total;

		/// <summary>Samples at or above 2^40, which are not in any bucket.</summary>
		public long Overflow => overflow;

		/// <summary>The exact largest sample added (0 when empty).</summary>
		public long Max => max;

		public void Add(long value)
		{
			if (value < 0)
				value = 0;

			total++;
			if (value > max)
				max = value;

			var bits = 64 - BitOperations.LeadingZeroCount((ulong)value);
			if (bits >= BucketCount)
				overflow++;
			else
				counts[bits]++;
		}

		/// <summary>The largest value bucket <paramref name="bucket"/> can hold.</summary>
		public static long UpperBound(int bucket)
		{
			return bucket == 0 ? 0 : (1L << bucket) - 1;
		}

		/// <summary>
		/// Nearest-rank percentile, as the upper bound of the bucket that holds the rank. 0 when empty; -1 when the rank falls
		/// in the overflow region.
		/// </summary>
		public long Percentile(int percent)
		{
			if (total == 0)
				return 0;

			// Nearest rank in integer arithmetic: ceil(p * total / 100), with p clamped to [0, 100]. Floating-point division can
			// round the product just above a whole number and move the rank up by one.
			var p = percent < 0 ? 0 : percent > 100 ? 100 : percent;
			var rank = (p * total + 99) / 100;
			if (rank < 1)
				rank = 1;

			long cumulative = 0;
			for (var b = 0; b < BucketCount; b++)
			{
				cumulative += counts[b];
				if (cumulative >= rank)
					return UpperBound(b);
			}

			return -1;
		}

		public void Clear()
		{
			Array.Clear(counts);
			total = 0;
			overflow = 0;
			max = 0;
		}
	}
}
#endif
