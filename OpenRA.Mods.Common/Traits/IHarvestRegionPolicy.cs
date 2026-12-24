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

namespace OpenRA.Mods.Common.Traits
{
	/// <summary>Optional player policy backed only by synchronized state.</summary>
	public interface IHarvestRegionPolicy
	{
		int Revision { get; }
		bool ActiveFor(Actor harvester);
		bool Allows(Actor harvester, CPos cell);
		bool AllowsDock(Actor harvester, CPos cell) => true;
	}
}
