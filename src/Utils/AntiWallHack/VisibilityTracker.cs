using System;
using System.Collections.Generic;
using System.Linq;
using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Natives;
using SwiftlyS2.Shared.Players;
using SwiftlyS2.Shared.SchemaDefinitions;
using AegisAC.Configuration;

namespace AegisAC.Utilities.AntiWallHack;

/// <summary>
/// Snapshot of a player state in the current tick.
/// </summary>
internal sealed class PlayerSnapshot
{
	public IPlayer Player { get; set; } = null!;
	public CCSPlayerPawn Pawn { get; set; } = null!;
	public Vector Origin { get; set; }
	public Vector Eye { get; set; }
	public Vector Mins { get; set; }
	public Vector Maxs { get; set; }
	public byte Team { get; set; }
	public Vector Velocity { get; set; }
	public QAngle Angles { get; set; }
	public ulong Buttons { get; set; }
	// Bit v: the game's own spotting (radar) saw this player from slot v.
	public ulong SpottedBy { get; set; }
	public List<CEntityInstance> Entities { get; } = new();
	public bool Complete { get; set; }
}

/// <summary>
/// Tracks pairwise player visibility states, applying grace period smoothing
/// to eliminate pop-in / flickering around corners.
/// </summary>
internal sealed class PairVisibilityTracker
{
	private readonly OcclusionResult[,] _values = new OcclusionResult[64, 64];
	private readonly long[,] _deadlines = new long[64, 64];

	public void BeginTick() => Array.Clear(_values);

	/// <summary>Keeps the pair transmitted until <paramref name="until"/>, whatever the traces say.</summary>
	public void Hold(int viewer, int target, long until) =>
		_deadlines[viewer, target] = Math.Max(_deadlines[viewer, target], until);

	public void Reset()
	{
		Array.Clear(_values);
		Array.Clear(_deadlines);
	}

	/// <summary>
	/// Forgets every pair of a slot whose pawn changed (spawn, death, team change, disconnect). No grace: a grace here sent
	/// every spawned player to every enemy for the whole grace period, which at round start handed ESP all positions.
	/// </summary>
	public void Invalidate(int slot)
	{
		for (int other = 0; other < 64; other++)
		{
			_values[slot, other] = _values[other, slot] = OcclusionResult.Unchecked;
			_deadlines[slot, other] = _deadlines[other, slot] = 0;
		}
	}

	public bool NeedsQuery(int viewer, int target, int tick)
	{
		if (_values[viewer, target] != OcclusionResult.Unchecked)
		{
			return false;
		}

		if (tick <= _deadlines[viewer, target])
		{
			_values[viewer, target] = OcclusionResult.GraceHeld;
			return false;
		}

		return true;
	}

	public void CompleteQuery(int viewer, int target, int tick, int graceTicks, OcclusionResult result)
	{
		_values[viewer, target] = result;

		if (result is OcclusionResult.Visible or OcclusionResult.Unknown)
		{
			_deadlines[viewer, target] = Math.Max(_deadlines[viewer, target], (long)tick + graceTicks);
		}

		if (result is OcclusionResult.Visible)
		{
			_deadlines[target, viewer] = Math.Max(_deadlines[target, viewer], (long)tick + graceTicks);
		}
	}

	public bool IsHidden(int viewer, int target, int tick) =>
		_values[viewer, target] == OcclusionResult.Hidden && tick > _deadlines[viewer, target];
}

/// <summary>
/// Manages player snapshot generation, equipment bundle aggregation, and visibility queries.
/// </summary>
internal sealed class VisibilityTracker
{
	private readonly ISwiftlyCore _core;
	private AntiWallHackConfig _config;
	private readonly OcclusionTracer _tracer;
	private readonly PairVisibilityTracker _pairs = new();

	private readonly PlayerSnapshot?[] _players = new PlayerSnapshot?[64];
	// Reused every frame: a fresh snapshot, list and set per player per tick was garbage on the game thread.
	private readonly PlayerSnapshot[] _snapshotPool = Enumerable.Range(0, 64).Select(_ => new PlayerSnapshot()).ToArray();
	private readonly HashSet<nint> _seenNodes = new();
	private readonly List<CEntityInstance>[] _hiddenBundles = Enumerable.Range(0, 64).Select(_ => new List<CEntityInstance>()).ToArray();
	private readonly bool[] _evaluated = new bool[64];
	private readonly (uint Pawn, byte Team)[] _identities = new (uint, byte)[64];
	public bool TeammatesAreEnemies { get; set; }
	private readonly long[] _combatRevealUntilTick = new long[64];

	// Enemies closer than this are always transmitted: around tight corners and doors a late reveal is the most visible.
	private const float AlwaysVisibleDistance = 200f;
	// A death counts as "killed by a hidden attacker" when the attacker was withheld from the victim this recently.
	private const int HiddenAttackerWindowTicks = 8;

	// Bit v of _hiddenFrom[t]: target t was withheld from viewer v on the latest evaluated tick.
	private readonly ulong[] _hiddenFrom = new ulong[64];
	// Viewers that had the target withheld when it died. They never saw the death animation, so if the
	// body were sent now their client would create it standing in its default pose (a "player" popping up).
	private readonly ulong[] _corpseHiddenFrom = new ulong[64];
	private readonly List<CEntityInstance>[] _corpses = Enumerable.Range(0, 64).Select(_ => new List<CEntityInstance>()).ToArray();
	private readonly long[,] _lastHiddenTick = new long[64, 64];

	// Spectator camera (observer pawn) entity index of each slot, 0 = none. Re-read every frame.
	private readonly int[] _cameras = new int[64];

	private int _frameTick = -1;
	private bool _warnedButtons;

	public int HiddenPairsCount { get; private set; }
	public int ActivePlayerCount { get; private set; }
	public int Deaths { get; private set; }
	public int DeathsByHiddenAttacker { get; private set; }
	public int SpottedReveals { get; private set; }
	public ReadOnlySpan<int> Cameras => _cameras;

	public VisibilityTracker(ISwiftlyCore core, AntiWallHackConfig config, OcclusionTracer tracer)
	{
		_core = core;
		_config = config;
		_tracer = tracer;
	}

	public void UpdateConfig(AntiWallHackConfig config)
	{
		_config = config;
		_tracer.UpdateConfig(config);
	}

	public void ResetPlayer(int slot)
	{
		if (slot >= 0 && slot < 64)
		{
			_players[slot] = null;
			_identities[slot] = default;
			_evaluated[slot] = false;
			_combatRevealUntilTick[slot] = 0;
			_hiddenBundles[slot].Clear();
			_hiddenFrom[slot] = 0;
			_corpseHiddenFrom[slot] = 0;
			_corpses[slot].Clear();
			// The next player in this slot must not inherit what was withheld from this one.
			ulong keep = ~(1UL << slot);
			for (int other = 0; other < 64; other++)
			{
				_hiddenFrom[other] &= keep;
				_corpseHiddenFrom[other] &= keep;
				_lastHiddenTick[slot, other] = _lastHiddenTick[other, slot] = 0;
			}
			_pairs.Invalidate(slot);
		}
	}

	public void OnWeaponFired(int slot, int currentTick)
	{
		if (slot >= 0 && slot < 64)
		{
			_combatRevealUntilTick[slot] = currentTick + 15;
		}
	}

	/// <summary>Whoever deals damage and whoever takes it are sent to each other for the grace period, at any distance.</summary>
	public void OnDamage(int attacker, int victim, int currentTick)
	{
		if (attacker is >= 0 and < 64 && victim is >= 0 and < 64 && attacker != victim)
		{
			long until = (long)currentTick + _config.VisibleGraceTicks;
			_pairs.Hold(victim, attacker, until);
			_pairs.Hold(attacker, victim, until);
		}
	}

	/// <summary>Counts deaths where the attacker had just been withheld from the victim: the pop-in that matters most.</summary>
	public void OnDeath(int attacker, int victim, int currentTick)
	{
		if (attacker is >= 0 and < 64 && victim is >= 0 and < 64 && attacker != victim)
		{
			Deaths++;
			long last = _lastHiddenTick[victim, attacker];
			if (last > 0 && currentTick - last <= HiddenAttackerWindowTicks)
			{
				DeathsByHiddenAttacker++;
			}
		}
	}

	public void Reset()
	{
		_frameTick = -1;
		Array.Clear(_players);
		Array.Clear(_identities);
		Array.Clear(_evaluated);
		Array.Clear(_combatRevealUntilTick);
		Array.Clear(_hiddenFrom);
		Array.Clear(_corpseHiddenFrom);
		Array.Clear(_lastHiddenTick);
		_pairs.Reset();
		foreach (var list in _hiddenBundles)
		{
			list.Clear();
		}
		foreach (var list in _corpses)
		{
			list.Clear();
		}
		_tracer.Reset();
		HiddenPairsCount = 0;
		ActivePlayerCount = 0;
	}

	public void BeginFrame(int tick)
	{
		if (_frameTick == tick)
		{
			return;
		}

		if (tick < _frameTick)
		{
			Reset();
		}

		_frameTick = tick;
		Array.Clear(_players);
		Array.Clear(_evaluated);
		foreach (var list in _hiddenBundles)
		{
			list.Clear();
		}

		// Slots that had a live snapshot on the previous frame (a set identity), to spot who just died.
		ulong aliveBefore = 0;
		for (int i = 0; i < 64; i++)
		{
			if (_identities[i] != default)
			{
				aliveBefore |= 1UL << i;
			}
		}

		_pairs.BeginTick();
		_tracer.BeginTick();
		HiddenPairsCount = 0;
		ActivePlayerCount = 0;
		SpottedReveals = 0;
		Array.Clear(_cameras);

		foreach (var player in _core.PlayerManager.GetAllValidPlayers())
		{
			int slot = player.PlayerID;
			var pawn = player.PlayerPawn;

			if (slot is >= 0 and < 64 && player.Controller?.ObserverPawn.Value is { IsValid: true } camera)
			{
				_cameras[slot] = (int)camera.Index;
			}

			if (slot is < 0 or >= 64 || !IsAlive(player, pawn) || pawn == null || pawn.TeamNum is not (2 or 3))
			{
				continue;
			}

			if (pawn.AbsOrigin is not Vector origin || pawn.EyePosition is not Vector eye || pawn.Collision is not { } bounds || pawn.Identity is not { } identity)
			{
				continue;
			}

			if (!IsFinite(origin) || !IsFinite(eye) || !IsFinite(bounds.Mins) || !IsFinite(bounds.Maxs) || !IsFinite(pawn.AbsVelocity)
				|| !float.IsFinite(pawn.EyeAngles.Pitch) || !float.IsFinite(pawn.EyeAngles.Yaw) || !float.IsFinite(pawn.EyeAngles.Roll)
				|| bounds.Mins.X >= bounds.Maxs.X || bounds.Mins.Y >= bounds.Maxs.Y || bounds.Mins.Z >= bounds.Maxs.Z)
			{
				continue;
			}

			var currentIdentity = (pawn.Index, pawn.TeamNum);
			if (_identities[slot] != currentIdentity)
			{
				_identities[slot] = currentIdentity;
				_pairs.Invalidate(slot);
			}

			var snapshot = _snapshotPool[slot];
			snapshot.Player = player;
			snapshot.Pawn = pawn;
			snapshot.Origin = origin;
			snapshot.Eye = eye;
			snapshot.Mins = bounds.Mins;
			snapshot.Maxs = bounds.Maxs;
			snapshot.Team = pawn.TeamNum;
			snapshot.Velocity = pawn.AbsVelocity;
			snapshot.Angles = pawn.EyeAngles;
			snapshot.Buttons = ReadButtons(pawn);
			var spotted = pawn.EntitySpottedState.SpottedByMask;
			snapshot.SpottedBy = spotted[0] | ((ulong)spotted[1] << 32);
			snapshot.Entities.Clear();
			snapshot.Entities.Add(pawn);

			_seenNodes.Clear();
			var scene = pawn.CBodyComponent?.SceneNode;
			if (scene != null)
			{
				CollectChildren(scene.Child, snapshot.Entities, _seenNodes, 0);
			}

			if (pawn.WeaponServices is { } weaponServices)
			{
				if (weaponServices.ActiveWeapon.Value is { IsValid: true } activeWep && !snapshot.Entities.Contains(activeWep))
				{
					snapshot.Entities.Add(activeWep);
				}

				foreach (var handle in weaponServices.MyWeapons)
				{
					if (handle.Value is { IsValid: true } weapon && !snapshot.Entities.Contains(weapon))
					{
						snapshot.Entities.Add(weapon);
					}
				}
			}

			snapshot.Complete = true;

			_players[slot] = snapshot;
			ActivePlayerCount++;
		}

		for (int i = 0; i < 64; i++)
		{
			if (_players[i] == null && _identities[i] != default)
			{
				_pairs.Invalidate(i);
				_identities[i] = default;
			}
		}

		UpdateCorpses(aliveBefore);
		Array.Clear(_hiddenFrom);
	}

	private void UpdateCorpses(ulong aliveBefore)
	{
		for (int i = 0; i < 64; i++)
		{
			if (_players[i] != null)
			{
				// Alive again (respawn reuses the pawn): the body is gone.
				_corpseHiddenFrom[i] = 0;
			}
			else if ((aliveBefore & (1UL << i)) != 0)
			{
				// Died since the last frame: keep the body withheld from whoever had it withheld.
				_corpseHiddenFrom[i] = _hiddenFrom[i];
			}

			var corpse = _corpses[i];
			corpse.Clear();
			if (_corpseHiddenFrom[i] == 0)
			{
				continue;
			}

			var pawn = _core.PlayerManager.GetPlayer(i)?.PlayerPawn;
			if (pawn is not { IsValid: true } || (pawn.LifeState == 0 && pawn.Health > 0))
			{
				_corpseHiddenFrom[i] = 0;
				continue;
			}

			// Read again every frame so a weapon that leaves the body is not withheld with it.
			corpse.Add(pawn);
			if (pawn.CBodyComponent?.SceneNode is { } scene)
			{
				_seenNodes.Clear();
				CollectChildren(scene.Child, corpse, _seenNodes, 0);
			}
		}
	}

	public void EvaluateViewer(int slot, int tick)
	{
		var viewer = _players[slot];
		if (!IsEligibleViewer(viewer) || _evaluated[slot])
		{
			return;
		}

		_evaluated[slot] = true;

		for (int offset = 0; offset < 64; offset++)
		{
			int other = (offset + (tick & 63) + slot) & 63;
			var target = _players[other];

			if (target == null || other == slot || (target.Team == viewer!.Team && !TeammatesAreEnemies))
			{
				continue;
			}

			Vector toTarget = target.Origin - viewer!.Origin;
			float distSq = toTarget.X * toTarget.X + toTarget.Y * toTarget.Y + toTarget.Z * toTarget.Z;
			// 2D plus a height limit, so floors stacked within 200 units (Nuke, Vertigo) still get traced.
			if (toTarget.X * toTarget.X + toTarget.Y * toTarget.Y < AlwaysVisibleDistance * AlwaysVisibleDistance && MathF.Abs(toTarget.Z) < 72f)
			{
				_pairs.CompleteQuery(slot, other, tick, _config.VisibleGraceTicks, OcclusionResult.Visible);
				continue;
			}

			// The game's own spotting already decided this enemy is seen: no trace can be more right than that.
			if ((target.SpottedBy & (1UL << slot)) != 0)
			{
				SpottedReveals++;
				_pairs.CompleteQuery(slot, other, tick, _config.VisibleGraceTicks, OcclusionResult.Visible);
				continue;
			}

			// Combat reveal: if target recently fired weapon within audible distance, reveal immediately
			if (_config.CombatReveal && tick <= _combatRevealUntilTick[other])
			{
				float maxDist = _config.CombatRevealDistance;
				if (distSq <= maxDist * maxDist)
				{
					_pairs.CompleteQuery(slot, other, tick, _config.VisibleGraceTicks, OcclusionResult.Visible);
					continue;
				}
			}

			if (_pairs.NeedsQuery(slot, other, tick))
			{
				var result = target.Complete && IsAlive(target.Player, target.Pawn)
					? _tracer.CheckVisibility(viewer!, target, _config.MaxTracesPerTick)
					: OcclusionResult.Unknown;

				_pairs.CompleteQuery(slot, other, tick, _config.VisibleGraceTicks, result);
			}
		}
	}

	public List<CEntityInstance>? GetHiddenEntities(int slot, int tick)
	{
		var viewer = _players[slot];
		if (!IsEligibleViewer(viewer) || !_evaluated[slot])
		{
			return null;
		}

		var result = _hiddenBundles[slot];
		result.Clear();

		for (int other = 0; other < 64; other++)
		{
			var target = _players[other];
			if (target == null || (target.Team == viewer!.Team && !TeammatesAreEnemies) || !_pairs.IsHidden(slot, other, tick)
				|| !IsAlive(target.Player, target.Pawn))
			{
				continue;
			}

			bool addedAny = false;
			for (int e = 0; e < target.Entities.Count; e++)
			{
				var entity = target.Entities[e];
				if (entity.IsValid && entity.Index > 0 && entity.Index < TransmitHook.MaxEntityCount)
				{
					result.Add(entity);
					addedAny = true;
				}
			}

			if (addedAny)
			{
				HiddenPairsCount++;
				_hiddenFrom[other] |= 1UL << slot;
				_lastHiddenTick[slot, other] = tick;
			}
		}

		ulong viewerBit = 1UL << slot;
		for (int other = 0; other < 64; other++)
		{
			if ((_corpseHiddenFrom[other] & viewerBit) == 0)
			{
				continue;
			}

			var corpse = _corpses[other];
			for (int e = 0; e < corpse.Count; e++)
			{
				var entity = corpse[e];
				if (entity.IsValid && entity.Index > 0 && entity.Index < TransmitHook.MaxEntityCount)
				{
					result.Add(entity);
				}
			}
		}

		return result;
	}


	/// <summary>Whether the target was withheld from the viewer on the latest transmit.</summary>
	public bool IsWithheld(int viewer, int target) =>
		viewer is >= 0 and < 64 && target is >= 0 and < 64 && (_hiddenFrom[target] & (1UL << viewer)) != 0;

	/// <summary>Live player whose pawn, weapon or attachment has this entity index, or -1.</summary>
	public int SlotOfEntity(int index)
	{
		if (index <= 0)
		{
			return -1;
		}

		for (int slot = 0; slot < 64; slot++)
		{
			var entities = _players[slot]?.Entities;
			if (entities == null)
			{
				continue;
			}

			for (int e = 0; e < entities.Count; e++)
			{
				if (entities[e].Index == index)
				{
					return slot;
				}
			}
		}
		return -1;
	}

	public PlayerSnapshot? Snapshot(int slot) => slot is >= 0 and < 64 ? _players[slot] : null;

	private static void CollectChildren(CGameSceneNode? node, List<CEntityInstance> entities, HashSet<nint> seen, int depth)
	{
		while (node != null)
		{
			if (depth > 16 || seen.Count >= 128 || !seen.Add(node.Address))
			{
				return;
			}

			if (node.Owner is { IsValid: true } entity
				&& entity is not CCSPlayerPawn
				&& entity is not CCSPlayerController)
			{
				if (!entities.Contains(entity))
				{
					entities.Add(entity);
				}
			}

			if (node.Child != null)
			{
				CollectChildren(node.Child, entities, seen, depth + 1);
			}

			node = node.NextSibling;
		}
	}

	private static bool IsAlive(IPlayer player, CCSPlayerPawn? pawn) =>
		player.IsValid && pawn is { IsValid: true } && pawn.Health > 0 && pawn.LifeState == 0 && !pawn.IsSpawning && player.Controller is { IsValid: true } controller && pawn.Controller.Value?.Address == controller.Address && controller.PlayerPawn.Value?.Address == pawn.Address;

	private static bool IsEligibleViewer(PlayerSnapshot? viewer) =>
		viewer != null && IsAlive(viewer.Player, viewer.Pawn) && !viewer.Player.IsFakeClient;

	private static bool IsFinite(Vector v) =>
		float.IsFinite(v.X) && float.IsFinite(v.Y) && float.IsFinite(v.Z);

	private ulong ReadButtons(CCSPlayerPawn pawn)
	{
		if (!_config.CornerPrediction)
		{
			return 0;
		}

		try
		{
			if (pawn.MovementServices?.Buttons is { } buttons)
			{
				return buttons.ButtonStates[0];
			}
		}
		catch
		{
			// Fall back to velocity only
		}

		if (!_warnedButtons)
		{
			_warnedButtons = true;
			_core.Logger.LogWarning("[AegisAC-AWH] Movement buttons unavailable; corner prediction using velocity only.");
		}

		return 0;
	}
}
