using NUnit.Framework;
using OpenRA.Mods.AS.Traits;

namespace OpenRA.Test
{
	[TestFixture]
	public class GrantTimedConditionOnDeployReadyTest
	{
		[Test]
		public void ReadyConditionIsOffByDefault()
		{
			Assert.That(new GrantTimedConditionOnDeployInfo().ReadyCondition, Is.Null);
		}

		[Test]
		public void ReadyConditionLoadsFromYaml()
		{
			var info = FieldLoader.Load<GrantTimedConditionOnDeployInfo>(new MiniYaml("",
				MiniYaml.FromString("DeployedCondition: mic-deployed\nReadyCondition: mic-ready\nDeployedTicks: 250\nCooldownTicks: 750\n", "test")));
			Assert.That(info.ReadyCondition, Is.EqualTo("mic-ready"));
		}
	}
}
