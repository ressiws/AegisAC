using System;
using System.Collections.Generic;
using BitOperations = System.Numerics.BitOperations;
using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Convars;
using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.ProtobufDefinitions;
using SwiftlyS2.Shared.Natives;
using AegisAC.Configuration;
using AegisAC.Utilities.AntiWallHack;

namespace AegisAC.Modules;

/// <summary>
/// Server-side Anti-WallHack (Fog of War / Entity Occlusion) detector module.
/// Intercepts network entity transmission via ISource2GameEntities::CheckTransmit,
/// suppressing enemy player pawns, scene children, and weapons when occluded behind
/// solid world geometry.
/// </summary>
internal sealed class AntiWallHackDetector : IDisposable
{
	private readonly ISwiftlyCore _core;
	private AntiWallHackConfig _config;
	private readonly SmokeOcclusionTracker _smokeTracker = new();
	private readonly OcclusionTracer _tracer;
	private readonly VisibilityTracker _tracker;
	private TransmitHook? _hook;
	private readonly List<Guid> _messageHooks = new();

	private IConVar? _dontTransmitCVar;
	private string? _previousDontTransmitVal;
	private bool _faulted;
	private bool _disposed;

	public bool IsActive => _config.Enabled && _hook?.IsHooked == true && !_faulted;
	// Withholding for real (not Shadow Mode): only then are radar and sounds cut too.
	private bool IsHiding => IsActive && !_config.ShadowMode;
	public int HiddenPairs => _tracker.HiddenPairsCount;
	public int TracesThisTick => _tracer.TracesThisTick;
	public int BudgetSkipsThisTick => _tracer.BudgetSkipsThisTick;
	public int WithheldEntitiesThisTick { get; private set; }
	public bool TeammatesAreEnemies
	{
		get => _tracker.TeammatesAreEnemies;
		set => _tracker.TeammatesAreEnemies = value;
	}

	public AntiWallHackDetector(ISwiftlyCore core, AntiWallHackConfig config)
	{
		_core = core;
		_config = config;
		_tracer = new OcclusionTracer(core, config, _smokeTracker);
		_tracker = new VisibilityTracker(core, config, _tracer);

		if (_config.Enabled)
		{
			InstallHook("installed successfully");
		}
	}

	private void InstallHook(string successContext)
	{
		try
		{
			ConfigureTransmitCVar();
			_hook = new TransmitHook(_core, OnPostTransmit, OnHookFailure);
			InstallMessageHooks();
			if (_hook.IsHooked)
			{
				// A fresh hook starts healthy; a fault from an earlier hook must not keep it paused.
				_faulted = false;
				_core.Logger.LogInformation("[AegisAC-AWH] AntiWallHack network occlusion hook {Context} (ShadowMode={ShadowMode}).", successContext, _config.ShadowMode);
			}
			else
			{
				_core.Logger.LogWarning("[AegisAC-AWH] AntiWallHack hook could not be initialized; network occlusion disabled. Reason: {Reason}", _hook.InitializationError?.Message ?? "unknown");
			}
		}
		catch (Exception ex)
		{
			_core.Logger.LogWarning(ex, "[AegisAC-AWH] AntiWallHack initialization failed; network occlusion disabled.");
			_hook = null;
		}
	}

	public void UpdateConfig(AntiWallHackConfig config)
	{
		bool wasEnabled = _config.Enabled;
		_config = config;
		_tracer.UpdateConfig(config);
		_tracker.UpdateConfig(config);

		if (!_config.Enabled && wasEnabled)
		{
			RemoveMessageHooks();
			_hook?.Dispose();
			_hook = null;
			RestoreTransmitCVar();
			_tracker.Reset();
		}
		else if (_config.Enabled && !wasEnabled && _hook == null)
		{
			InstallHook("installed upon reload");
		}
		else if (_config.Enabled)
		{
			InstallMessageHooks();
		}
	}

	// Positions also leave through messages, not only entities: the radar update and the sounds of a hidden enemy.
	private void InstallMessageHooks()
	{
		RemoveMessageHooks();
		if (_config.BlockRadarOfHidden)
		{
			_messageHooks.Add(_core.NetMessage.HookServerMessage<CCSUsrMsg_ProcessSpottedEntityUpdate>(OnRadar));
		}
		if (_config.HiddenSoundMaxDistance > 0f)
		{
			_messageHooks.Add(_core.NetMessage.HookServerMessage<CMsgSosStartSoundEvent>(OnSound));
		}
	}

	private void RemoveMessageHooks()
	{
		foreach (var guid in _messageHooks)
		{
			_core.NetMessage.Unhook(guid);
		}
		_messageHooks.Clear();
	}

	/// <summary>The radar update goes to one player at a time: drop it for whoever has a hidden enemy in it.</summary>
	private HookResult OnRadar(CCSUsrMsg_ProcessSpottedEntityUpdate msg)
	{
		if (!IsHiding)
		{
			return HookResult.Continue;
		}

		for (ulong left = msg.Recipients.RecipientsMask; left != 0; left &= left - 1)
		{
			int viewer = BitOperations.TrailingZeroCount(left);
			foreach (var update in msg.EntityUpdates)
			{
				if (_tracker.IsWithheld(viewer, _tracker.SlotOfEntity(update.EntityIdx)))
				{
					msg.Recipients.RemoveRecipient(viewer);
					break;
				}
			}
		}
		return msg.Recipients.GetRecipientCount() == 0 ? HookResult.Stop : HookResult.Continue;
	}

	/// <summary>Sounds of a hidden enemy only reach those close enough to hear them (sound ESP reads them all).</summary>
	private HookResult OnSound(CMsgSosStartSoundEvent msg)
	{
		if (!IsHiding)
		{
			return HookResult.Continue;
		}

		int source = _tracker.SlotOfEntity(msg.SourceEntityIndex);
		if (_tracker.Snapshot(source) is not { } target)
		{
			return HookResult.Continue;
		}

		float maxSq = _config.HiddenSoundMaxDistance * _config.HiddenSoundMaxDistance;
		for (ulong left = msg.Recipients.RecipientsMask; left != 0; left &= left - 1)
		{
			int viewer = BitOperations.TrailingZeroCount(left);
			if (!_tracker.IsWithheld(viewer, source) || _tracker.Snapshot(viewer) is not { } listener)
			{
				continue;
			}

			Vector d = listener.Eye - target.Origin;
			if (d.X * d.X + d.Y * d.Y + d.Z * d.Z > maxSq)
			{
				msg.Recipients.RemoveRecipient(viewer);
			}
		}
		return msg.Recipients.GetRecipientCount() == 0 ? HookResult.Stop : HookResult.Continue;
	}

	public void OnRoundStart()
	{
		_smokeTracker.OnRoundReset();
		_tracker.Reset();
	}

	public void ResetPlayer(int slot)
	{
		_tracker.ResetPlayer(slot);
	}

	public void ResetAll()
	{
		_smokeTracker.OnRoundReset();
		_tracker.Reset();
	}

	public void OnMapLoad()
	{
		ConfigureTransmitCVar();
		_smokeTracker.OnRoundReset();
		_tracker.Reset();
	}

	public void OnSmokeDetonate(Vector center, float gameTime) =>
		_smokeTracker.OnSmokeDetonate(new System.Numerics.Vector3(center.X, center.Y, center.Z), gameTime);

	public void OnHeDetonate(Vector center, float gameTime) =>
		_smokeTracker.OnHeDetonate(new System.Numerics.Vector3(center.X, center.Y, center.Z), gameTime);

	public void OnWeaponFired(int slot, int currentTick) =>
		_tracker.OnWeaponFired(slot, currentTick);

	// Area damage ticks for seconds and reaches through walls: holding those pairs would hand every victim's
	// position to an ESP user who threw the grenade. Only direct hits get the hold.
	private static readonly HashSet<string> AreaDamageWeapons = new(StringComparer.OrdinalIgnoreCase)
	{
		"inferno", "molotov", "incgrenade", "hegrenade", "decoy", "flashbang", "smokegrenade", "planted_c4"
	};

	public void OnDamage(int attacker, int victim, string weapon, int currentTick)
	{
		if (!AreaDamageWeapons.Contains(weapon))
		{
			_tracker.OnDamage(attacker, victim, currentTick);
		}
	}

	public void OnDeath(int attacker, int victim, int currentTick) =>
		_tracker.OnDeath(attacker, victim, currentTick);

	public void OnGameFrame(int tick)
	{
		// Main tick progression if needed outside CheckTransmit
	}

	private void ConfigureTransmitCVar()
	{
		try
		{
			if (string.Equals(_config.TransmitCVarMode, "preserve", StringComparison.OrdinalIgnoreCase))
			{
				return;
			}

			_dontTransmitCVar = _core.ConVar.FindAsString("sv_enable_donttransmit");
			if (_dontTransmitCVar != null)
			{
				_previousDontTransmitVal ??= _dontTransmitCVar.ValueAsString;
				string desired = string.IsNullOrWhiteSpace(_config.TransmitCVarMode) ? "1" : _config.TransmitCVarMode.Trim();
				_dontTransmitCVar.ValueAsString = desired;
			}
		}
		catch (Exception ex)
		{
			_core.Logger.LogDebug(ex, "[AegisAC-AWH] sv_enable_donttransmit not configurable.");
		}
	}

	private void RestoreTransmitCVar()
	{
		if (_dontTransmitCVar != null && _previousDontTransmitVal != null)
		{
			try
			{
				_dontTransmitCVar.ValueAsString = _previousDontTransmitVal;
			}
			catch { }
		}
	}

	private unsafe void OnPostTransmit(nint infos, int count)
	{
		if (_faulted || !_config.Enabled || infos == 0 || count is < 1 or > 64)
		{
			return;
		}

		int tick = _core.Engine.GlobalVars.TickCount;
		_tracker.BeginFrame(tick);

		// Spectator cameras sit on whoever they follow: nobody gets anyone else's, alive or dead, in any round phase.
		if (_config.HideCameras && !_config.ShadowMode)
		{
			WithholdCameras(infos, count);
		}

		if (_tracker.ActivePlayerCount < 2)
		{
			return;
		}

		// First pass: evaluate viewer visibility for all transmitting players
		ulong seenSlots = 0;
		for (int offset = 0; offset < count; offset++)
		{
			int index = (offset + (tick & int.MaxValue) % count) % count;
			nint infoPtr = ((nint*)infos)[index];

			if (TransmitHook.TryReadInfo(infoPtr, out int recipient, out _, out _))
			{
				// Each client has one transmit info per call. The same slot twice means the CTransmitInfo layout
				// moved (e.g. a CS2 update with the 0x240 fallback offset), and the hide lists would land on the
				// wrong players' masks: pause instead.
				ulong bit = 1UL << recipient;
				if ((seenSlots & bit) != 0)
				{
					OnHookFailure(new InvalidOperationException($"CheckTransmit slot {recipient} decoded twice in one call; CTransmitInfo layout changed?"));
					return;
				}
				seenSlots |= bit;

				_tracker.EvaluateViewer(recipient, tick);
			}
		}

		// Second pass: apply suppression masks to entities hidden from each viewer.
		// Shadow Mode builds the same lists (so HiddenPairs and the death counters are real) but withholds nothing.
		int withheldCount = 0;
		for (int i = 0; i < count; i++)
		{
			nint infoPtr = ((nint*)infos)[i];
			if (!TransmitHook.TryReadInfo(infoPtr, out int slot, out nint primary, out nint suppressed))
			{
				continue;
			}

			var hiddenList = _tracker.GetHiddenEntities(slot, tick);
			if (_config.ShadowMode || hiddenList == null || hiddenList.Count == 0)
			{
				continue;
			}

			uint* primaryPtr = (uint*)primary;
			uint* suppressedPtr = (uint*)suppressed;

			for (int e = 0; e < hiddenList.Count; e++)
			{
				var entity = hiddenList[e];
				if (entity.IsValid)
				{
					if (TransmitHook.WithholdEntity(primaryPtr, suppressedPtr, (int)entity.Index))
					{
						withheldCount++;
					}
				}
			}
		}
		WithheldEntitiesThisTick = withheldCount;
	}

	private unsafe void WithholdCameras(nint infos, int count)
	{
		var cameras = _tracker.Cameras;
		for (int i = 0; i < count; i++)
		{
			if (!TransmitHook.TryReadInfo(((nint*)infos)[i], out int viewer, out nint primary, out nint suppressed))
			{
				continue;
			}

			for (int slot = 0; slot < cameras.Length; slot++)
			{
				if (slot != viewer && cameras[slot] > 0 && cameras[slot] < TransmitHook.MaxEntityCount)
				{
					TransmitHook.WithholdEntity((uint*)primary, (uint*)suppressed, cameras[slot]);
				}
			}
		}
	}

	private void OnHookFailure(Exception error)
	{
		if (!_faulted)
		{
			_core.Logger.LogError(error, "[AegisAC-AWH] AntiWallHack CheckTransmit failure. Pausing occlusion to protect server stability.");
		}
		_faulted = true;
		_tracker.Reset();
	}

	public string Stats()
	{
		string hookState = _hook?.IsHooked == true ? (_faulted ? "FAULTED" : (_config.ShadowMode ? "SHADOW" : "ACTIVE")) : "DISABLED";
		return $"AntiWallHack: Enabled={_config.Enabled}, ShadowMode={_config.ShadowMode}, State={hookState}, HiddenPairs={HiddenPairs}, DeathsByHiddenAttacker={_tracker.DeathsByHiddenAttacker}/{_tracker.Deaths}, SpottedReveals={_tracker.SpottedReveals}, Withheld={WithheldEntitiesThisTick}, DontTx={_dontTransmitCVar?.ValueAsString ?? "N/A"}, Traces={TracesThisTick}, Skips={BudgetSkipsThisTick}, Smokes={_smokeTracker.ActiveSmokeCount}, GraceTicks={_config.VisibleGraceTicks}, CornerPred={_config.CornerPrediction}, TargetPred={_config.TargetPrediction}, SmokeOcc={_config.SmokeOcclusion}, CombatRev={_config.CombatReveal}";
	}

	public void Dispose()
	{
		if (_disposed) return;
		_disposed = true;

		RemoveMessageHooks();
		_hook?.Dispose();
		_tracker.Reset();
		RestoreTransmitCVar();
	}
}
