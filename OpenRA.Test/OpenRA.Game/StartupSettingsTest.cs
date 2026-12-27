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

using System.IO;
using NUnit.Framework;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class StartupSettingsTest
	{
		[Test]
		public void ShellmapRequiresOptInAndRespectsSavedChoices()
		{
			var file = Path.GetTempFileName();
			try
			{
				var settings = new Settings(file, Arguments.Empty);
				Assert.That(settings.Game.ShowShellmap, Is.False);
				settings.Game.ShowShellmap = true;
				settings.Save();
				Assert.That(new Settings(file, Arguments.Empty).Game.ShowShellmap, Is.True);
				Assert.That(new Settings(file, new Arguments("Game.ShowShellmap=False")).Game.ShowShellmap, Is.False);

				settings.Game.ShowShellmap = new GameSettings().ShowShellmap;
				settings.Save();
				Assert.That(new Settings(file, Arguments.Empty).Game.ShowShellmap, Is.False);
				Assert.That(new Settings(file, new Arguments("Game.ShowShellmap=True")).Game.ShowShellmap, Is.True);
			}
			finally
			{
				File.Delete(file);
			}
		}
	}
}
