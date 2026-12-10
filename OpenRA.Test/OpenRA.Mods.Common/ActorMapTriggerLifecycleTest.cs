using System;
using System.Collections;
using System.Collections.Generic;
using System.Reflection;
using System.Runtime.CompilerServices;
using NUnit.Framework;
using OpenRA.Mods.Common.Traits;
using OpenRA.Traits;

namespace OpenRA.Test
{
	[TestFixture]
	public sealed class ActorMapTriggerLifecycleTest
	{
		const BindingFlags Fields = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;

		static FieldInfo Field(object target, string name) => target.GetType().GetField(name, Fields);
		static void Set(object target, string name, object value) => Field(target, name).SetValue(target, value);
		static object Get(object target, string name) => Field(target, name).GetValue(target);

		// The trigger tests need one empty spatial bin, not a live World or game.
		internal static ActorMap EmptyMap()
		{
			var map = (ActorMap)RuntimeHelpers.GetUninitializedObject(typeof(ActorMap));
			foreach (var name in new[] { "cellTriggers", "cellTriggerInfluence", "proximityTriggers",
				"cellTriggerOrder", "proximityTriggerOrder", "addActorPosition", "removeActorPosition" })
				Set(map, name, Activator.CreateInstance(Field(map, name).FieldType));

			Set(map, "info", new ActorMapInfo());
			Set(map, "rows", 1);
			Set(map, "cols", 1);
			Set(map, "actorShouldBeRemoved", (Predicate<Actor>)(_ => false));
			var influenceType = Field(map, "influence").FieldType.GetElementType();
			Set(map, "influence", Array.CreateInstance(influenceType, 1));
			var binType = Field(map, "bins").FieldType.GetElementType();
			var bins = Array.CreateInstance(binType, 1);
			bins.SetValue(Activator.CreateInstance(binType, true), 0);
			Set(map, "bins", bins);
			return map;
		}

		static object Trigger(ActorMap map, string field, int id) => ((IDictionary)Get(map, field))[id];
		static void AddCurrentActor(object trigger, Actor actor) => ((HashSet<Actor>)Get(trigger, "currentActors")).Add(actor);

		// Actors are equal by ActorID, so a test that needs two distinct actors in one set gives them ids.
		static Actor ActorStub(uint id = 0)
		{
			var actor = (Actor)RuntimeHelpers.GetUninitializedObject(typeof(Actor));
			Set(actor, "ActorID", id);
			return actor;
		}

		static void Tick(ActorMap map) => ((ITick)map).Tick(null);

		[Test]
		public void RemovedCellBeforeTickNeverFiresAndKeepsNoId()
		{
			var map = EmptyMap();
			var exits = 0;
			var id = map.AddCellTrigger([], null, _ => exits++);
			AddCurrentActor(Trigger(map, "cellTriggers", id), ActorStub());
			map.RemoveCellTrigger(id);
			map.RemoveCellTrigger(id);
			Tick(map);
			Assert.That(exits, Is.Zero, "Cell removal intentionally does not emit exits.");
			Assert.That(((IDictionary)Get(map, "cellTriggers")).Contains(id), Is.False);
		}

		[Test]
		public void ProximityRemovalDisposesOnceAndStaleUpdateCannotReindex()
		{
			var map = EmptyMap();
			var exits = 0;
			var id = map.AddProximityTrigger(WPos.Zero, WDist.Zero, WDist.Zero, null, _ => exits++);
			AddCurrentActor(Trigger(map, "proximityTriggers", id), ActorStub());
			map.UpdateProximityTrigger(id, WPos.Zero, WDist.Zero, WDist.Zero);
			map.RemoveProximityTrigger(id);
			map.RemoveProximityTrigger(id);
			map.UpdateProximityTrigger(id, WPos.Zero, WDist.Zero, WDist.Zero);
			Tick(map);
			Assert.That(exits, Is.EqualTo(1));
			Assert.That(((IDictionary)Get(map, "proximityTriggers")).Contains(id), Is.False);
			var bin = ((Array)Get(map, "bins")).GetValue(0);
			Assert.That(((IList)Get(bin, "ProximityTriggers")).Count, Is.Zero);
		}

		[Test]
		public void CellCallbacksCanAddAndRemoveWithoutTickingRemovedOrNewEntries()
		{
			var map = EmptyMap();
			var removed = -1;
			var added = -1;
			var first = map.AddCellTrigger([], null, _ =>
			{
				map.RemoveCellTrigger(removed);
				added = map.AddCellTrigger([], null, null);
			});
			removed = map.AddCellTrigger([], null, _ => Assert.Fail("Removed trigger fired."));
			AddCurrentActor(Trigger(map, "cellTriggers", first), ActorStub());

			// The removed trigger has a stale actor too, so a tick of it would run its failing exit callback.
			AddCurrentActor(Trigger(map, "cellTriggers", removed), ActorStub());
			Tick(map);
			Assert.That(((IDictionary)Get(map, "cellTriggers")).Contains(removed), Is.False);
			Assert.That((bool)Get(Trigger(map, "cellTriggers", added), "Dirty"), Is.True);
			Tick(map);
			Assert.That((bool)Get(Trigger(map, "cellTriggers", added), "Dirty"), Is.False);
		}

		[Test]
		public void ProximityCallbacksPreserveSurvivorOrderAndDeferNewTriggers()
		{
			var map = EmptyMap();
			var calls = new List<string>();
			var removed = -1;
			var added = -1;
			var first = map.AddProximityTrigger(WPos.Zero, WDist.Zero, WDist.Zero, null, _ =>
			{
				calls.Add("first");
				map.RemoveProximityTrigger(removed);
				added = map.AddProximityTrigger(WPos.Zero, WDist.Zero, WDist.Zero, null, null);
			});
			var removedExits = 0;
			removed = map.AddProximityTrigger(WPos.Zero, WDist.Zero, WDist.Zero, null, _ => removedExits++);
			var survivor = map.AddProximityTrigger(WPos.Zero, WDist.Zero, WDist.Zero, null, _ => calls.Add("survivor"));
			AddCurrentActor(Trigger(map, "proximityTriggers", first), ActorStub());
			AddCurrentActor(Trigger(map, "proximityTriggers", removed), ActorStub());
			AddCurrentActor(Trigger(map, "proximityTriggers", survivor), ActorStub());
			Tick(map);
			Assert.That(calls, Is.EqualTo(new[] { "first", "survivor" }));

			// Removal disposes the trigger once (its stale actor exits then); the tick must not exit it again.
			Assert.That(removedExits, Is.EqualTo(1));
			Assert.That(((IDictionary)Get(map, "proximityTriggers")).Contains(removed), Is.False);
			Assert.That((bool)Get(Trigger(map, "proximityTriggers", added), "Dirty"), Is.True);
			Tick(map);
			Assert.That((bool)Get(Trigger(map, "proximityTriggers", added), "Dirty"), Is.False);
		}

		// A cell trigger with a real footprint: the stub map has no influence layer, so the footprint is
		// set directly and the influence table is seeded the way AddCellTrigger would have seeded it.
		static int AddCellTriggerOnCell(ActorMap map, CPos cell, Action<Actor> onExit = null)
		{
			var id = map.AddCellTrigger([], null, onExit);
			var trigger = Trigger(map, "cellTriggers", id);
			Set(trigger, "Footprint", new[] { cell });

			// The stub map has no influence layer, so the tick must never rescan this footprint.
			Set(trigger, "Dirty", false);
			var influence = (IDictionary)Get(map, "cellTriggerInfluence");
			if (!influence.Contains(cell))
				influence[cell] = Activator.CreateInstance(influence.GetType().GetGenericArguments()[1]);
			((IList)influence[cell]).Add(trigger);
			return id;
		}

		static int BinTriggerCount(ActorMap map) => ((IList)Get(((Array)Get(map, "bins")).GetValue(0), "ProximityTriggers")).Count;
		static int InfluenceKeys(ActorMap map) => ((IDictionary)Get(map, "cellTriggerInfluence")).Count;

		[Test]
		public void TenThousandAddRemoveCyclesReturnEveryTableToItsBaseline()
		{
			var map = EmptyMap();
			var liveActor = ActorStub(1);
			for (var i = 0; i < 3; i++)
			{
				var live = map.AddProximityTrigger(WPos.Zero, new WDist(512), WDist.Zero, null, null);
				AddCurrentActor(Trigger(map, "proximityTriggers", live), liveActor);

				// Not dirty: the live triggers are not rescanned, so their actor stays to be checked at the end.
				Set(Trigger(map, "proximityTriggers", live), "Dirty", false);
			}

			var liveCell = AddCellTriggerOnCell(map, new CPos(1, 1));
			AddCurrentActor(Trigger(map, "cellTriggers", liveCell), liveActor);

			var baselineProximity = map.ActiveProximityTriggers;
			var baselineCell = map.ActiveCellTriggers;
			var baselineBin = BinTriggerCount(map);
			var baselineInfluence = InfluenceKeys(map);
			var baselineCreated = map.CreatedTriggers;
			Assert.That(baselineProximity, Is.EqualTo(3));
			Assert.That(baselineCell, Is.EqualTo(1));
			Assert.That(baselineBin, Is.EqualTo(3));

			var staleActor = ActorStub(2);
			var proximityExits = 0;
			var cellExits = 0;
			for (var i = 0; i < 10000; i++)
			{
				var p = map.AddProximityTrigger(WPos.Zero, new WDist(512), WDist.Zero, null, _ => proximityExits++);
				AddCurrentActor(Trigger(map, "proximityTriggers", p), staleActor);
				var c = AddCellTriggerOnCell(map, new CPos(2, 2), _ => cellExits++);
				AddCurrentActor(Trigger(map, "cellTriggers", c), staleActor);

				// The tables must stay bounded while the churn goes on, not only at the end.
				if (i % 500 == 0)
				{
					Tick(map);
					Assert.That(map.ActiveProximityTriggers, Is.EqualTo(baselineProximity + 1));
					Assert.That(map.ActiveCellTriggers, Is.EqualTo(baselineCell + 1));
				}

				var proximity = Trigger(map, "proximityTriggers", p);
				var cell = Trigger(map, "cellTriggers", c);
				map.RemoveProximityTrigger(p);
				map.RemoveCellTrigger(c);

				// A retired trigger keeps no actor and a stale update cannot bring it back.
				Assert.That(((HashSet<Actor>)Get(proximity, "currentActors")).Count, Is.Zero);
				Assert.That(((HashSet<Actor>)Get(cell, "currentActors")).Count, Is.Zero);
				map.UpdateProximityTrigger(p, WPos.Zero, new WDist(1024), WDist.Zero);
				map.RemoveProximityTrigger(p);
				map.RemoveCellTrigger(c);
			}

			Tick(map);
			Assert.That(map.ActiveProximityTriggers, Is.EqualTo(baselineProximity));
			Assert.That(map.ActiveCellTriggers, Is.EqualTo(baselineCell));
			Assert.That(BinTriggerCount(map), Is.EqualTo(baselineBin), "No retired trigger may stay in a bin.");
			Assert.That(InfluenceKeys(map), Is.EqualTo(baselineInfluence), "No empty influence list may stay behind.");
			Assert.That(map.CreatedTriggers, Is.EqualTo(baselineCreated + 20000));
			Assert.That(map.RemovedProximityTriggers, Is.EqualTo(10000));
			Assert.That(map.RemovedCellTriggers, Is.EqualTo(10000));

			// Proximity removal ends the trigger's actors once; cell removal never emits exits.
			Assert.That(proximityExits, Is.EqualTo(10000));
			Assert.That(cellExits, Is.Zero);

			// The live triggers were never disturbed.
			foreach (var live in ((IDictionary)Get(map, "proximityTriggers")).Values)
				Assert.That((HashSet<Actor>)Get(live, "currentActors"), Does.Contain(liveActor));
			Assert.That((HashSet<Actor>)Get(Trigger(map, "cellTriggers", liveCell), "currentActors"), Does.Contain(liveActor));
		}

		[Test]
		public void ATriggerThatRetiresItselfFromItsOwnExitCallbackNeitherThrowsNorFiresAgain()
		{
			var map = EmptyMap();
			var proximityExits = 0;
			var proximityId = -1;
			proximityId = map.AddProximityTrigger(WPos.Zero, WDist.Zero, WDist.Zero, null, _ =>
			{
				proximityExits++;
				map.RemoveProximityTrigger(proximityId);
			});
			AddCurrentActor(Trigger(map, "proximityTriggers", proximityId), ActorStub(3));
			AddCurrentActor(Trigger(map, "proximityTriggers", proximityId), ActorStub(4));

			var cellExits = 0;
			var cellId = -1;
			cellId = map.AddCellTrigger([], null, _ =>
			{
				cellExits++;
				map.RemoveCellTrigger(cellId);
			});
			AddCurrentActor(Trigger(map, "cellTriggers", cellId), ActorStub(3));
			AddCurrentActor(Trigger(map, "cellTriggers", cellId), ActorStub(4));

			Assert.DoesNotThrow(() => Tick(map));
			Assert.DoesNotThrow(() => Tick(map));
			Assert.That(proximityExits, Is.EqualTo(1), "The retired trigger stops at once; its second actor is not announced by the tick.");
			Assert.That(cellExits, Is.EqualTo(1));
			Assert.That(map.ActiveProximityTriggers, Is.Zero);
			Assert.That(map.ActiveCellTriggers, Is.Zero);
		}

		sealed class FixedOccupancy : IOccupySpace
		{
			WPos IOccupySpace.CenterPosition => WPos.Zero;
			CPos IOccupySpace.TopLeft => CPos.Zero;
			(CPos Cell, SubCell SubCell)[] IOccupySpace.OccupiedCells() => [];
		}

		static void AddActorToOnlyBin(ActorMap map, uint id)
		{
			var actor = ActorStub(id);
			Set(actor, "<OccupiesSpace>k__BackingField", new FixedOccupancy());
			typeof(Actor).GetProperty("IsInWorld", Fields).SetValue(actor, true);
			var bin = ((Array)Get(map, "bins")).GetValue(0);
			((IList)Get(bin, "Actors")).Add(actor);
		}

		[Test]
		public void ProximityTriggerRescansAfterMovingItselfFromEntry()
		{
			var map = EmptyMap();
			AddActorToOnlyBin(map, 1);
			var id = -1;
			var exits = 0;
			id = map.AddProximityTrigger(WPos.Zero, new WDist(128), WDist.Zero,
				_ => map.UpdateProximityTrigger(id, new WPos(4096, 0, 0), new WDist(128), WDist.Zero), _ => exits++);

			Tick(map);
			Assert.That(exits, Is.Zero);
			Tick(map);
			Assert.That(exits, Is.EqualTo(1));
		}

		[Test]
		public void CellTriggerKeepsAnExitCallbackInvalidation()
		{
			var map = EmptyMap();
			var id = -1;
			id = map.AddCellTrigger([], null, _ => Set(Trigger(map, "cellTriggers", id), "Dirty", true));
			AddCurrentActor(Trigger(map, "cellTriggers", id), ActorStub(1));

			Tick(map);
			Assert.That(Get(Trigger(map, "cellTriggers", id), "Dirty"), Is.True);
			Tick(map);
			Assert.That(Get(Trigger(map, "cellTriggers", id), "Dirty"), Is.False);
		}

		[Test]
		public void ProximityTriggerCanRemoveItselfFromEntry()
		{
			var map = EmptyMap();
			AddActorToOnlyBin(map, 1);
			AddActorToOnlyBin(map, 2);
			var id = -1;
			var entries = 0;
			id = map.AddProximityTrigger(WPos.Zero, new WDist(128), WDist.Zero, _ =>
			{
				entries++;
				map.RemoveProximityTrigger(id);
			}, null);

			Tick(map);
			Tick(map);
			Assert.That(entries, Is.EqualTo(1));
			Assert.That(map.ActiveProximityTriggers, Is.Zero);
		}

		[TestCase(false)]
		[TestCase(true)]
		public void RegistrationOrderSurvivesRemovalAndNewRegistration(bool proximity)
		{
			var map = EmptyMap();
			var calls = new List<int>();
			var name = proximity ? "proximityTriggers" : "cellTriggers";
			int Add()
			{
				var id = -1;
				Action<Actor> onExit = _ => calls.Add(id);
				id = proximity ? map.AddProximityTrigger(WPos.Zero, WDist.Zero, WDist.Zero, null, onExit)
					: map.AddCellTrigger([], null, onExit);
				return id;
			}

			var first = Add();
			var removed = Add();
			var third = Add();
			if (proximity)
				map.RemoveProximityTrigger(removed);
			else
				map.RemoveCellTrigger(removed);
			var fourth = Add();

			// The old engine retained B's dictionary slot, so living callbacks were A, C, D.
			var expected = new[] { first, third, fourth };
			foreach (var id in expected)
				AddCurrentActor(Trigger(map, name, id), ActorStub(1));
			Tick(map);
			Assert.That(calls, Is.EqualTo(expected));
			var order = (IList)Get(map, proximity ? "proximityTriggerOrder" : "cellTriggerOrder");
			Assert.That(order.Count, Is.EqualTo(expected.Length));
		}

		[Test]
		public void TheLifecycleCountersTrackCreatedActiveAndRemoved()
		{
			var map = EmptyMap();
			var a = map.AddProximityTrigger(WPos.Zero, WDist.Zero, WDist.Zero, null, null);
			var b = map.AddProximityTrigger(WPos.Zero, WDist.Zero, WDist.Zero, null, null);
			var c = map.AddCellTrigger([], null, null);
			Assert.That(map.CreatedTriggers, Is.EqualTo(3));
			Assert.That(map.ActiveProximityTriggers, Is.EqualTo(2));
			Assert.That(map.ActiveCellTriggers, Is.EqualTo(1));

			map.RemoveProximityTrigger(a);
			map.RemoveProximityTrigger(a);
			map.RemoveCellTrigger(c);
			map.RemoveCellTrigger(c);
			Assert.That(map.ActiveProximityTriggers, Is.EqualTo(1));
			Assert.That(map.ActiveCellTriggers, Is.Zero);
			Assert.That(map.RemovedProximityTriggers, Is.EqualTo(1), "A repeated removal is not counted twice.");
			Assert.That(map.RemovedCellTriggers, Is.EqualTo(1));
			Assert.That(map.CreatedTriggers, Is.EqualTo(3));
			Assert.That(b, Is.Not.EqualTo(a));
		}
	}
}
