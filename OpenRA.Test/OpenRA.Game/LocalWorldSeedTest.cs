#if CAMEO_DEV_LOGGING
using NUnit.Framework;
using OpenRA.Server;

namespace OpenRA.Test
{
	[TestFixture]
	public sealed class LocalWorldSeedTest
	{
		[Test]
		public void OnlyOneFreshLocalClientCanPinTheSeed()
		{
			static int? Pin(string raw, ServerType type = ServerType.Local, int clients = 1, bool save = false)
				=> OpenRA.Server.Server.LocalWorldSeed(raw, type, clients, save);

			Assert.That(Pin(null), Is.Null);
			Assert.That(Pin(""), Is.Null);
			Assert.That(Pin("2147483648"), Is.Null);
			Assert.That(Pin("0"), Is.EqualTo(0));
			Assert.That(Pin("-2147483648"), Is.EqualTo(int.MinValue));
			Assert.That(Pin("27"), Is.EqualTo(27));
			Assert.That(Pin("27", ServerType.Skirmish), Is.Null);
			Assert.That(Pin("27", ServerType.Multiplayer), Is.Null);
			Assert.That(Pin("27", ServerType.Dedicated), Is.Null);
			Assert.That(Pin("27", clients: 0), Is.Null);
			Assert.That(Pin("27", clients: 2), Is.Null);
			Assert.That(Pin("27", save: true), Is.Null);
		}
	}
}
#endif
