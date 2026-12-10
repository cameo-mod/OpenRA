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

namespace OpenRA.Mods.Common.Traits
{
	/// <summary>
	/// Keeps the "MCV plan rejected" debug line from repeating on every scan (Fable M4, E-RMAP-B). The manager asks again for every
	/// idle MCV every 20 ticks, so an unchanged rejection would write the same line forever. The gate answers "write it" only when the
	/// (kind, cell, reason) for that key differs from the last line written for the key. Only the DEBUG LINE is gated: the receipt to
	/// the provider is still sent on every rejection.
	/// </summary>
	public sealed class McvRejectionLogGate<TKey>
	{
		readonly Dictionary<TKey, (BotMcvPlanKind Kind, CPos? Cell, BotMcvPlanRejection Reason)> last = [];

		/// <summary>How many keys currently have a remembered line.</summary>
		public int Count => last.Count;

		/// <summary>True when this rejection differs from the last line written for <paramref name="key"/> (and remembers it).</summary>
		public bool ShouldLog(TKey key, BotMcvPlanKind kind, CPos? cell, BotMcvPlanRejection reason)
		{
			var entry = (kind, cell, reason);
			if (last.TryGetValue(key, out var previous) && previous.Equals(entry))
				return false;

			last[key] = entry;
			return true;
		}

		/// <summary>Re-arms the key, so its next rejection is written again (the plan was accepted in between).</summary>
		public void Forget(TKey key)
		{
			last.Remove(key);
		}

		/// <summary>Drops every key the caller says is gone (for example dead actors), which keeps the table bounded.</summary>
		public void ForgetWhere(Func<TKey, bool> isGone)
		{
			if (last.Count == 0)
				return;

			foreach (var key in last.Keys.Where(isGone).ToList())
				last.Remove(key);
		}
	}
}
