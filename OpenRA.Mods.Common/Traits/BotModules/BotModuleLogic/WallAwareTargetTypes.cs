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

using OpenRA.Primitives;
using OpenRA.Traits;

namespace OpenRA.Mods.Common.Traits
{
	/// <summary>
	/// Target-type check for bot logic in which a wall is a wall everywhere: an actor that carries
	/// the "wall" target type is checked without Structure and Building. Built once per consumer;
	/// Overlaps builds no BitSet per call.
	/// </summary>
	public readonly struct WallAwareTargetTypes
	{
		static readonly BitSet<TargetableType> WallType = new("wall");
		static readonly BitSet<TargetableType> StructureAndBuilding = new("Structure", "Building");

		readonly BitSet<TargetableType> types;
		readonly BitSet<TargetableType> typesForWalls;

		public WallAwareTargetTypes(BitSet<TargetableType> types)
		{
			this.types = types;
			typesForWalls = types.Except(StructureAndBuilding);
		}

		/// <summary>True when an actor with these target types matches the check.</summary>
		public bool Overlaps(BitSet<TargetableType> actorTypes)
		{
			return actorTypes.Overlaps(actorTypes.Overlaps(WallType) ? typesForWalls : types);
		}
	}
}
