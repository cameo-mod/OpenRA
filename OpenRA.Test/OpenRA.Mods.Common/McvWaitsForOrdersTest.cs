using System.Runtime.CompilerServices;
using NUnit.Framework;
using OpenRA.Activities;
using OpenRA.Mods.Common.Activities;
using OpenRA.Mods.Common.Traits;

namespace OpenRA.Test
{
	// SCRIN-BOT-BASICS-01: the MCV manager gives orders to an MCV that waits for them, on the ground or hovering.
	[TestFixture]
	public class McvWaitsForOrdersTest
	{
		// FlyIdle's constructor needs a live aircraft; the test reads only its type and its queue.
		static Activity Hover() => (FlyIdle)RuntimeHelpers.GetUninitializedObject(typeof(FlyIdle));

		[Test]
		public void NoActivityWaits()
		{
			Assert.That(McvExpansionManagerBotModule.WaitsForOrders(null), Is.True);
		}

		[Test]
		public void HoveringAircraftWaits()
		{
			Assert.That(McvExpansionManagerBotModule.WaitsForOrders(Hover()), Is.True);
		}

		[Test]
		public void HoveringAircraftWithAQueuedOrderDoesNotWait()
		{
			var hover = Hover();
			hover.Queue(new Wait(1));
			Assert.That(McvExpansionManagerBotModule.WaitsForOrders(hover), Is.False);
		}

		[Test]
		public void AnyOtherActivityDoesNotWait()
		{
			Assert.That(McvExpansionManagerBotModule.WaitsForOrders(new Wait(1)), Is.False);
		}
	}
}
