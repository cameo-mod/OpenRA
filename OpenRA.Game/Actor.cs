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
using System.Collections.ObjectModel;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using Eluant;
using Eluant.ObjectBinding;
using OpenRA.Activities;
using OpenRA.Graphics;
using OpenRA.Primitives;
using OpenRA.Scripting;
using OpenRA.Traits;

namespace OpenRA
{
	[Flags]
	public enum SystemActors
	{
		Player = 0,
		EditorPlayer = 1,
		World = 2,
		EditorWorld = 4
	}

	public sealed class Actor : IScriptBindable, IScriptNotifyBind, ILuaTableBinding, ILuaEqualityBinding, ILuaToStringBinding, IEquatable<Actor>, IDisposable
	{

		/// <summary>Value used to represent an invalid token.</summary>
		public const int InvalidConditionToken = -1;
		internal readonly struct SyncHash
		{
			public readonly ISync Trait;
			readonly Func<object, int> hashFunction;
			public SyncHash(ISync trait) { Trait = trait; hashFunction = Sync.GetHashFunction(trait); }
			public int Hash() { return hashFunction(Trait); }
		}

		public readonly ActorInfo Info;

		public readonly World World;

		public readonly uint ActorID;

		public Player Owner { get; internal set; }

		public bool IsInWorld { get; internal set; }
		public bool WillDispose { get; private set; }
		public bool Disposed { get; private set; }

		Activity currentActivity;
		public Activity CurrentActivity
		{
			get => Activity.SkipDoneActivities(currentActivity);
			private set => currentActivity = value;
		}

		public int Generation;
		public Actor ReplacedByActor;

		public IEffectiveOwner EffectiveOwner { get; }
		public IOccupySpace OccupiesSpace { get; }
		public ITargetable[] Targetables { get; }
		public IEnumerable<ITargetablePositions> EnabledTargetablePositions { get; }
		readonly ICrushable[] crushables;
		public ICrushable[] Crushables
		{
			get => crushables ?? throw new InvalidOperationException($"Crushables for {Info.Name} are not initialized.");
		}

		public bool IsIdle => CurrentActivity == null;
		public bool IsDead => Disposed || (health != null && health.IsDead);

		public CPos Location => OccupiesSpace.TopLeft;
		public WPos CenterPosition => OccupiesSpace.CenterPosition;

		public WRot Orientation => facing?.Orientation ?? WRot.None;

		// Registration needs mutable groups and a separate, deduplicated list for
		// initial notifications. The world can reuse both once this actor is ready.
		internal sealed class ObserverBuilder
		{
			public readonly HashSet<VariableObserverNotifier> Initial = [];
			public readonly Dictionary<string, List<VariableObserverNotifier>> Groups = [];
			readonly Stack<List<VariableObserverNotifier>> free = [];
			public int Count { get; private set; }

			public void Add(string variable, VariableObserverNotifier notify)
			{
				ref var group = ref CollectionsMarshal.GetValueRefOrAddDefault(Groups, variable, out _);
				group ??= free.TryPop(out var list) ? list : [];
				group.Add(notify);
				Count++;
			}

			public void Notify(Actor actor, string condition)
			{
				if (Groups.TryGetValue(condition, out var group))
					foreach (var notify in group)
						notify(actor, actor.readOnlyConditionCache);
			}

			public void Clear()
			{
				Initial.Clear();
				foreach (var group in Groups.Values)
				{
					group.Clear();
					free.Push(group);
				}

				Groups.Clear();
				Count = 0;
			}
		}

		/// <summary>Observers in registration order, only for conditions that have listeners.</summary>
		readonly Dictionary<string, (int Start, int End)> conditionStates = [];
		VariableObserverNotifier[] conditionObservers;
		ObserverBuilder collectingObservers;

		/// <summary>Each granted condition receives a unique token that is used when revoking.</summary>
		readonly Dictionary<int, string> conditionTokens = [];

		int nextConditionToken = 1;

		/// <summary>Number of active tokens for each observed or previously granted condition.</summary>
		readonly Dictionary<string, int> conditionCache = [];

		/// <summary>Read-only version of conditionCache that is passed to IConditionConsumers.</summary>
		readonly IReadOnlyDictionary<string, int> readOnlyConditionCache;

		internal SyncHash[] SyncHashes { get; }

		readonly IFacing facing;
		readonly IHealth health;
		readonly IResolveOrder[] resolveOrders;
		readonly IRenderModifier[] renderModifiers;
		readonly IRender[] renders;
		readonly IMouseBounds[] mouseBounds;
		readonly IVisibilityModifier[] visibilityModifiers;
		readonly IDefaultVisibility defaultVisibility;
		readonly INotifyBecomingIdle[] becomingIdles;
		readonly INotifyIdle[] tickIdles;
		readonly ITargetablePositions[] targetablePositions;
		readonly IEnumerable<WPos> enabledTargetableWorldPositions;
		bool created;

		IEnumerable<IRenderable> renderables;
		WorldRenderer lastWorldRenderer;

		internal Actor(World world, string name, TypeDictionary initDict)
		{
			var duplicateInit = initDict.WithInterface<ISingleInstanceInit>()
				.CountBy(i => i.GetType())
				.FirstOrDefault(i => i.Value > 1);

			if (duplicateInit.Key != null)
				throw new InvalidDataException($"Duplicate initializer '{duplicateInit.Key.Name}'");

			var init = new ActorInitializer(this, initDict);

			readOnlyConditionCache = new ReadOnlyDictionary<string, int>(conditionCache);

			World = world;
			ActorID = world.NextAID();
			var ownerInit = init.GetOrDefault<OwnerInit>();
			if (ownerInit != null)
				Owner = ownerInit.Value(world);

			if (name != null)
			{
				name = name.ToLowerInvariant();

				if (!world.Map.Rules.Actors.ContainsKey(name))
					throw new NotImplementedException("No rules definition for unit " + name);

				Info = world.Map.Rules.Actors[name];

				var resolveOrdersList = new List<IResolveOrder>();
				var renderModifiersList = new List<IRenderModifier>();
				var rendersList = new List<IRender>();
				var mouseBoundsList = new List<IMouseBounds>();
				var visibilityModifiersList = new List<IVisibilityModifier>();
				var becomingIdlesList = new List<INotifyBecomingIdle>();
				var tickIdlesList = new List<INotifyIdle>();
				var targetablesList = new List<ITargetable>();
				var targetablePositionsList = new List<ITargetablePositions>();
				var syncHashesList = new List<SyncHash>();
				var crushablesList = new List<ICrushable>();

				foreach (var traitInfo in Game.WithStartupUpdates(Info.TraitsInConstructOrder()))
				{
					var trait = traitInfo.Create(init);
					AddTrait(trait);

					// PERF: Cache all these traits as soon as the actor is created. This is a fairly cheap one-off cost per
					// actor that allows us to provide some fast implementations of commonly used methods that are relied on by
					// performance-sensitive parts of the core game engine, such as pathfinding, visibility and rendering.
					// Note: The blocks are required to limit the scope of the t's, so we make an exception to our normal style
					// rules for spacing in order to keep these assignments compact and readable.
					{ if (trait is IOccupySpace t) OccupiesSpace = t; }
					{ if (trait is IEffectiveOwner t) EffectiveOwner = t; }
					{ if (trait is IFacing t) facing = t; }
					{ if (trait is IHealth t) health = t; }
					{ if (trait is IResolveOrder t) resolveOrdersList.Add(t); }
					{ if (trait is IRenderModifier t) renderModifiersList.Add(t); }
					{ if (trait is IRender t) rendersList.Add(t); }
					{ if (trait is IMouseBounds t) mouseBoundsList.Add(t); }
					{ if (trait is IVisibilityModifier t) visibilityModifiersList.Add(t); }
					{ if (trait is IDefaultVisibility t) defaultVisibility = t; }
					{ if (trait is INotifyBecomingIdle t) becomingIdlesList.Add(t); }
					{ if (trait is INotifyIdle t) tickIdlesList.Add(t); }
					{ if (trait is ITargetable t) targetablesList.Add(t); }
					{ if (trait is ITargetablePositions t) targetablePositionsList.Add(t); }
					{ if (trait is ISync t) syncHashesList.Add(new SyncHash(t)); }
					{ if (trait is ICrushable t) crushablesList.Add(t); }
				}

				resolveOrders = resolveOrdersList.ToArray();
				renderModifiers = renderModifiersList.ToArray();
				renders = rendersList.ToArray();
				mouseBounds = mouseBoundsList.ToArray();
				visibilityModifiers = visibilityModifiersList.ToArray();
				becomingIdles = becomingIdlesList.ToArray();
				tickIdles = tickIdlesList.ToArray();
				Targetables = targetablesList.ToArray();
				targetablePositions = targetablePositionsList.ToArray();
				EnabledTargetablePositions = targetablePositions.Where(Exts.IsTraitEnabled);
				enabledTargetableWorldPositions = EnabledTargetablePositions.SelectMany(tp => tp.TargetablePositions(this));
				SyncHashes = syncHashesList.ToArray();
				crushables = crushablesList.ToArray();
			}
		}

		// JIT-WARM-02: compiled fully at its first call (world load), so its loops are not compiled again during play.
		[System.Runtime.CompilerServices.MethodImpl(System.Runtime.CompilerServices.MethodImplOptions.AggressiveOptimization)]
		internal void Initialize(bool addToWorld = true)
		{
			created = true;

			// Make sure traits are usable for condition notifiers
			foreach (var t in Game.WithStartupUpdates(TraitsImplementing<INotifyCreated>()))
				t.Created(this);

			InitializeObservers();

			// TODO: Other traits may need initialization after being notified of initial condition state.

			// TODO: A post condition initialization notification phase may allow queueing activities instead.
			// The initial activity should run before any activities queued by INotifyCreated.Created
			// However, we need to know which traits are enabled (via conditions), so wait for after the calls and insert the activity as the first
			ICreationActivity creationActivity = null;
			foreach (var ica in TraitsImplementing<ICreationActivity>())
			{
				if (!ica.IsTraitEnabled())
					continue;

				if (creationActivity != null)
					throw new InvalidOperationException($"More than one enabled ICreationActivity trait: {creationActivity.GetType().Name} and {ica.GetType().Name}");

				var activity = ica.GetCreationActivity();
				if (activity == null)
					continue;

				creationActivity = ica;

				activity.Queue(CurrentActivity);
				CurrentActivity = activity;
			}

			if (addToWorld)
				World.Add(this);
		}

		public void Tick()
		{
			var wasIdle = IsIdle;
			CurrentActivity = ActivityUtils.RunActivity(this, CurrentActivity);

			if (!wasIdle && IsIdle)
			{
				foreach (var n in becomingIdles)
					n.OnBecomingIdle(this);

				// If IsIdle is true, it means the last CurrentActivity.Tick returned null.
				// If a next activity has been queued via OnBecomingIdle, we need to start running it now,
				// to avoid an 'empty' null tick where the actor will (visibly, if moving) do nothing.
				CurrentActivity = ActivityUtils.RunActivity(this, CurrentActivity);
			}
			else if (wasIdle)
				foreach (var tickIdle in tickIdles)
					tickIdle.TickIdle(this);
		}

		public IEnumerable<IRenderable> Render(WorldRenderer wr)
		{
			if (lastWorldRenderer != wr)
			{
				// PERF: Cache the enumerable to reduce allocations.
				lastWorldRenderer = wr;
				renderables = Renderables(wr);
			}

			// PERF: Avoid LINQ.
			var modifiedRenderables = renderables;
			foreach (var modifier in renderModifiers)
				modifiedRenderables = modifier.ModifyRender(this, wr, modifiedRenderables);
			return modifiedRenderables;
		}

		internal void AppendRenderables(WorldRenderer wr, List<IRenderable> destination)
		{
			// Run every modifier. Only flatten the exact original stream, never a wrapper.
			var result = Render(wr);
			if (!ReferenceEquals(result, renderables))
			{
				destination.AddRange(result);
				return;
			}

			foreach (var render in renders)
				foreach (var item in render.Render(this, wr))
					destination.Add(item);
		}

		IEnumerable<IRenderable> Renderables(WorldRenderer wr)
		{
			// PERF: Avoid LINQ.
			// Implementations of Render are permitted to return both an eagerly materialized collection or a lazily
			// generated sequence.
			// For large amounts of renderables, a lazily generated sequence (e.g. as returned by LINQ, or by using
			// `yield`) will avoid the need to allocate a large collection.
			// For small amounts of renderables, allocating a small collection can often be faster and require less
			// memory than creating the objects needed to represent a sequence.
			foreach (var render in renders)
				foreach (var renderable in render.Render(this, wr))
					yield return renderable;
		}

		public IEnumerable<Rectangle> ScreenBounds(WorldRenderer wr)
		{
			var bounds = Bounds(wr);
			foreach (var modifier in renderModifiers)
				bounds = modifier.ModifyScreenBounds(this, wr, bounds);
			return bounds;
		}

		IEnumerable<Rectangle> Bounds(WorldRenderer wr)
		{
			// PERF: Avoid LINQ. See comments for Renderables
			foreach (var render in renders)
				foreach (var r in render.ScreenBounds(this, wr))
					if (!r.IsEmpty)
						yield return r;
		}

		public Polygon MouseBounds(WorldRenderer wr)
		{
			foreach (var mb in mouseBounds)
			{
				var bounds = mb.MouseoverBounds(this, wr);
				if (!bounds.IsEmpty)
					return bounds;
			}

			return Polygon.Empty;
		}

		public void QueueActivity(bool queued, Activity nextActivity)
		{
			if (!queued)
				CancelActivity();

			QueueActivity(nextActivity);
		}

		public void QueueActivity(Activity nextActivity)
		{
			if (!created)
				throw new InvalidOperationException("An activity was queued before the actor was created. Queue it inside the INotifyCreated.Created callback instead.");

			if (CurrentActivity == null)
				CurrentActivity = nextActivity;
			else
				CurrentActivity.Queue(nextActivity);
		}

		public void CancelActivity()
		{
			CurrentActivity?.Cancel(this);
		}

		public override int GetHashCode()
		{
			return (int)ActorID;
		}

		public override bool Equals(object obj)
		{
			return obj is Actor o && Equals(o);
		}

		public bool Equals(Actor other)
		{
			return ActorID == other.ActorID;
		}

		public override string ToString()
		{
			// PERF: Avoid format strings.
			var name = Info.Name + " " + ActorID;
			if (!IsInWorld)
				name += " (not in world)";
			return name;
		}

		public T Trait<T>()
		{
			return World.TraitDict.Get<T>(this);
		}

		public T TraitOrDefault<T>()
		{
			return World.TraitDict.GetOrDefault<T>(this);
		}

		public IEnumerable<T> TraitsImplementing<T>()
		{
			return World.TraitDict.WithInterface<T>(this);
		}

		public void AddTrait(object trait)
		{
			World.TraitDict.AddTrait(this, trait);
		}

		public void Dispose()
		{
			// If CurrentActivity isn't null, run OnActorDisposeOuter in case some cleanups are needed.
			// This should be done before the FrameEndTask to avoid dependency issues.
			CurrentActivity?.OnActorDisposeOuter(this);

			// Allow traits/activities to prevent a race condition when they depend on disposing the actor (e.g. Transforms)
			WillDispose = true;

			World.AddFrameEndTask(w =>
			{
				if (Disposed)
					return;

				if (IsInWorld)
					World.Remove(this);

				foreach (var t in TraitsImplementing<INotifyActorDisposing>())
					t.Disposing(this);

				World.TraitDict.RemoveActor(this);
				Disposed = true;

				luaInterface?.Value.OnActorDestroyed();
			});
		}

		public void ResolveOrder(Order order)
		{
			foreach (var r in resolveOrders)
				r.ResolveOrder(this, order);
		}

		// TODO: move elsewhere.
		public void ChangeOwner(Player newOwner)
		{
			World.AddFrameEndTask(_ => ChangeOwnerSync(newOwner));
		}

		/// <summary>
		/// Change the actors owner without queuing a FrameEndTask.
		/// This must only be called from inside an existing FrameEndTask.
		/// </summary>
		public void ChangeOwnerSync(Player newOwner)
		{
			if (Disposed || Owner.PlayerActor.Disposed || newOwner.PlayerActor.Disposed)
				return;

			var oldOwner = Owner;
			var wasInWorld = IsInWorld;

			// momentarily remove from world so the ownership queries don't get confused
			if (wasInWorld)
				World.Remove(this);

			Owner = newOwner;
			Generation++;

			foreach (var t in TraitsImplementing<INotifyOwnerChanged>())
				t.OnOwnerChanged(this, oldOwner, newOwner);

			foreach (var t in World.WorldActor.TraitsImplementing<INotifyOwnerChanged>())
				t.OnOwnerChanged(this, oldOwner, newOwner);

			if (wasInWorld)
				World.Add(this);
		}

		public DamageState GetDamageState()
		{
			if (Disposed)
				return DamageState.Dead;

			return (health == null) ? DamageState.Undamaged : health.DamageState;
		}

		public void InflictDamage(Actor attacker, Damage damage)
		{
			if (Disposed || health == null)
				return;

			health.InflictDamage(this, attacker, damage, false);
		}

		public void Kill(Actor attacker, BitSet<DamageType> damageTypes = default)
		{
			if (Disposed || health == null)
				return;

			health.Kill(this, attacker, damageTypes);
		}

		public bool CanBeViewedByPlayer(Player player)
		{
			if (player == null)
				return false;

			if (defaultVisibility == null)
				return false;

			// PERF: Avoid LINQ.
			var modifiers = visibilityModifiers ?? Array.Empty<IVisibilityModifier>();
			foreach (var visibilityModifier in modifiers)
				if (!visibilityModifier.IsVisible(this, player))
					return false;

			return defaultVisibility?.IsVisible(this, player) ?? true;
		}

		public BitSet<TargetableType> GetAllTargetTypes()
		{
			// PERF: Avoid LINQ.
			var targetTypes = default(BitSet<TargetableType>);
			foreach (var targetable in Targetables)
				targetTypes = targetTypes.Union(targetable.TargetTypes);
			return targetTypes;
		}

		public BitSet<TargetableType> GetEnabledTargetTypes()
		{
			// PERF: Avoid LINQ.
			var targetTypes = default(BitSet<TargetableType>);
			foreach (var targetable in Targetables)
				if (targetable.IsTraitEnabled())
					targetTypes = targetTypes.Union(targetable.TargetTypes);
			return targetTypes;
		}

		public bool IsTargetableBy(Actor byActor)
		{
			// PERF: Avoid LINQ.
			foreach (var targetable in Targetables)
				if (targetable.TargetableBy(this, byActor))
					return true;

			return false;
		}

		internal bool HasTargetablePositionInRange(WPos origin, long rangeSquared)
		{
			// As in GetTargetablePositions, only fall back to the center if no provider is enabled.
			// An enabled provider may legitimately return no positions.
			if (!EnabledTargetablePositions.Any())
				return (CenterPosition - origin).HorizontalLengthSquared <= rangeSquared;

			foreach (var provider in targetablePositions)
				if (provider.IsTraitEnabled() && Target.AnyPositionInRange(provider.TargetablePositions(this), origin, rangeSquared))
					return true;

			return false;
		}

		public IEnumerable<WPos> GetTargetablePositions()
		{
			if (EnabledTargetablePositions.Any())
				return enabledTargetableWorldPositions;

			return [CenterPosition];
		}

		#region Conditions

		void InitializeObservers()
		{
			// A callback may construct another actor. Take the builder out of
			// circulation until the last initial notification has returned.
			var builder = World.AvailableObserverBuilder ?? new ObserverBuilder();
			World.AvailableObserverBuilder = null;
			collectingObservers = builder;

			try
			{
				// Preserve any registrations from an earlier initialization.
				foreach (var (variable, range) in conditionStates)
					for (var i = range.Start; i < range.End; i++)
						builder.Add(variable, conditionObservers[i]);

				void Register(string variable, VariableObserverNotifier notify)
				{
					builder.Add(variable, notify);

					// Keep earlier grants, including any already revoked to zero.
					conditionCache.TryAdd(variable, 0);
				}

				foreach (var provider in TraitsImplementing<IObservesVariables>())
					foreach (var observer in provider.GetVariableObservers())
					{
						builder.Initial.Add(observer.Notifier);

						// VariableExpression stores symbols in a HashSet. Walk that set
						// without boxing its enumerator. Custom providers keep their iterator.
						if (observer.Variables is HashSet<string> variables && variables.GetType() == typeof(HashSet<string>))
						{
							foreach (var variable in variables)
								Register(variable, observer.Notifier);
						}
						else
							foreach (var variable in observer.Variables)
								Register(variable, observer.Notifier);
					}

				// The finished actor needs only a contiguous range per variable.
				conditionStates.Clear();
				conditionStates.EnsureCapacity(builder.Groups.Count);
				conditionObservers = builder.Count == 0 ? [] : new VariableObserverNotifier[builder.Count];
				var offset = 0;
				foreach (var (variable, group) in builder.Groups)
				{
					group.CopyTo(conditionObservers, offset);
					conditionStates.Add(variable, (offset, offset + group.Count));
					offset += group.Count;
				}

				collectingObservers = null;
				foreach (var notify in builder.Initial)
					notify(this, readOnlyConditionCache);
			}
			finally
			{
				collectingObservers = null;
				builder.Clear();
				World.AvailableObserverBuilder = builder;
			}
		}

		void UpdateConditionState(string condition, int delta)
		{
			// conditionTokens has already accepted the new token or removed a valid one.
			// Update the count before any callback, which may itself grant or revoke conditions.
			CollectionsMarshal.GetValueRefOrAddDefault(conditionCache, condition, out _) += delta;

			if (!created)
				return;

			// A provider can change conditions before the remaining providers register.
			if (collectingObservers != null)
				collectingObservers.Notify(this, condition);
			else if (conditionStates.TryGetValue(condition, out var range))
			{
				var observers = conditionObservers;
				for (var i = range.Start; i < range.End; i++)
					observers[i](this, readOnlyConditionCache);
			}
		}

		/// <summary>
		/// Grants a specified condition if it is valid.
		/// Otherwise, just returns InvalidConditionToken.
		/// </summary>
		/// <returns>The token that is used to revoke this condition.</returns>
		public int GrantCondition(string condition)
		{
			if (string.IsNullOrEmpty(condition))
				return InvalidConditionToken;

			var token = nextConditionToken++;
			conditionTokens.Add(token, condition);
			UpdateConditionState(condition, 1);
			return token;
		}

		/// <summary>
		/// Revokes a previously granted condition.
		/// </summary>
		/// <param name="token">The token ID returned by GrantCondition.</param>
		/// <returns>The invalid token ID.</returns>
		public int RevokeCondition(int token)
		{
			if (conditionTokens.Remove(token, out var condition))
				UpdateConditionState(condition, -1);

			return InvalidConditionToken;
		}

		/// <summary>Returns whether the specified token is valid for RevokeCondition.</summary>
		public bool TokenValid(int token)
		{
			return conditionTokens.ContainsKey(token);
		}

		#endregion

		#region Scripting interface

		Lazy<ScriptActorInterface> luaInterface;
		public void OnScriptBind(ScriptContext context)
		{
			luaInterface ??= Exts.Lazy(() => new ScriptActorInterface(context, this));
		}

		public LuaValue this[LuaRuntime runtime, LuaValue keyValue]
		{
			get => luaInterface.Value[runtime, keyValue];
			set => luaInterface.Value[runtime, keyValue] = value;
		}

		public LuaValue Equals(LuaRuntime runtime, LuaValue left, LuaValue right)
		{
			if (!left.TryGetClrValue(out Actor a) || !right.TryGetClrValue(out Actor b))
				return false;

			return a == b;
		}

		public LuaValue ToString(LuaRuntime runtime)
		{
			return $"Actor ({this})";
		}

		public bool HasScriptProperty(string name)
		{
			return luaInterface.Value.ContainsKey(name);
		}

		#endregion
	}
}
