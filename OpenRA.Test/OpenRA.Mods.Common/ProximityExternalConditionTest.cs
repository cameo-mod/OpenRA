using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using OpenRA.Mods.Common.Traits;

namespace OpenRA.Test
{
	[TestFixture]
	public sealed class ProximityExternalConditionTest
	{
		const BindingFlags Flags = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

		// Actors are equal by ActorID; Disposed has a private setter.
		static Actor ActorStub(uint id, bool disposed)
		{
			var actor = (Actor)RuntimeHelpers.GetUninitializedObject(typeof(Actor));
			typeof(Actor).GetField("ActorID", Flags).SetValue(actor, id);
			typeof(Actor).GetProperty("Disposed", Flags).SetValue(actor, disposed);
			return actor;
		}

		static ProximityExternalCondition Trait() => new(null, new ProximityExternalConditionInfo());

		static Dictionary<Actor, int> Tokens(ProximityExternalCondition trait) =>
			(Dictionary<Actor, int>)typeof(ProximityExternalCondition).GetField("tokens", Flags).GetValue(trait);

		static void Exit(ProximityExternalCondition trait, Actor actor) =>
			typeof(ProximityExternalCondition).GetMethod("ActorExited", Flags).Invoke(trait, [actor]);

		[Test]
		public void ADisposedActorLeavingTheRangeIsForgottenNotKeptForever()
		{
			var trait = Trait();
			var tokens = Tokens(trait);
			var gone = ActorStub(7, true);
			tokens[gone] = 3;
			tokens[ActorStub(9, true)] = 4;

			Exit(trait, gone);
			Assert.That(tokens.ContainsKey(gone), Is.False, "The dictionary kept a disposed actor's token (the leak).");
			Assert.That(tokens, Has.Count.EqualTo(1));
		}

		[Test]
		public void ExitingTwiceOrForAnActorThatNeverEnteredChangesNothing()
		{
			var trait = Trait();
			var tokens = Tokens(trait);
			var gone = ActorStub(7, true);
			tokens[gone] = 3;

			Exit(trait, gone);
			Assert.DoesNotThrow(() => Exit(trait, gone));
			Assert.DoesNotThrow(() => Exit(trait, ActorStub(8, true)));
			Assert.That(tokens, Is.Empty);
		}
	}
}
