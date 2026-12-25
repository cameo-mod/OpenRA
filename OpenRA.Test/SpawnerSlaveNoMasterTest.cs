using NUnit.Framework;
using OpenRA.Mods.AS.Traits;
using OpenRA.Traits;

namespace OpenRA.Test
{
	[TestFixture]
	sealed class SpawnerSlaveNoMasterTest
	{
		// A slave spawned alone never gets LinkMaster, so its spawnerMaster stays null.
		// Null is passed for self and for the ActorInitializer: the guards return before self is used,
		// and the CarrierSlave constructor does not read init.
		[Test]
		public void CarrierSlaveEnterSpawnerWithoutMasterDoesNothing()
		{
			var slave = new CarrierSlave(null, new CarrierSlaveInfo());
			Assert.DoesNotThrow(() => slave.EnterSpawner(null));
		}

		[Test]
		public void MobSpawnerSlaveSelectedWithoutMasterDoesNothing()
		{
			var slave = new MobSpawnerSlave(new MobSpawnerSlaveInfo());
			Assert.DoesNotThrow(() => ((INotifySelected)slave).Selected(null));
		}
	}
}
