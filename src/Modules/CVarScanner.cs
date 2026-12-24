using System;
using System.Globalization;
using System.Collections.Generic;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Players;
using AegisAC.Configuration;

namespace AegisAC.Modules;

/// <summary>
/// Dedicated Server-Side Client ConVar Scanner and Integrity Detector.
/// - Asks the client for its console variables (ConVar.QueryClient)
/// - Verifies that clients do not tamper with protected visual, rendering, or timescale settings
///   (e.g., r_drawothermodels 2 for wireframe wallhack, mat_wireframe, host_timescale speedhacks, sv_cheats)
/// - Automatically bypasses cheat-flagged convars when server has sv_cheats 1 active
/// - Runs on a staggered background schedule (15s initial delay, 90s interval, at most 1 player per tick)
///   to ensure zero frame-time overhead and zero tickrate impact.
/// </summary>
internal sealed class CVarScannerDetector
{
	public const int MaxPlayers = 64;

	private readonly ISwiftlyCore? _core;
	private CVarScannerConfig _config;
	private readonly Action<IPlayer?, string, string, PunishmentType>? _onViolation;
	private readonly Func<bool>? _isSvCheatsActive;
	private readonly DateTime[] _nextScanTimes = new DateTime[MaxPlayers + 1];
	private readonly bool[] _flaggedThisSession = new bool[MaxPlayers + 1];

	public long StatScansCompleted { get; private set; }
	public long StatDetections { get; private set; }

	public CVarScannerDetector(
		ISwiftlyCore? core,
		CVarScannerConfig config,
		Action<IPlayer?, string, string, PunishmentType>? onViolation = null,
		Func<bool>? isSvCheatsActive = null)
	{
		_core = core;
		_config = config;
		_onViolation = onViolation;
		_isSvCheatsActive = isSvCheatsActive;
	}

	public void UpdateConfig(CVarScannerConfig config) => _config = config;

	public void ResetAll()
	{
		Array.Clear(_nextScanTimes);
		Array.Clear(_flaggedThisSession);
		StatScansCompleted = 0;
		StatDetections = 0;
	}

	public void ResetPlayer(int slot)
	{
		if (slot >= 0 && slot <= MaxPlayers)
		{
			_nextScanTimes[slot] = DateTime.MinValue;
			_flaggedThisSession[slot] = false;
		}
	}

	public string Stats() =>
		$"enabled={_config.Enabled} scans={StatScansCompleted} detections={StatDetections} interval={_config.ScanIntervalSeconds:F0}s";

	internal bool IsSvCheatsActive() => _isSvCheatsActive?.Invoke() == true;

	// Every cvar the checks read. IPlayer.GetClientConvarValue only returns userinfo values (m_yaw, sensitivity),
	// so these came back empty and the scanner never fired: they have to be asked from the client.
	private static readonly string[] QueriedCvars =
		["r_drawothermodels", "mat_wireframe", "sv_cheats", "host_timescale", "fog_enable", "cl_lagcompensation", "cl_predict"];

	/// <summary>
	/// Staggered background scan (at most 1 player per server frame).
	/// </summary>
	public void OnGameFrame()
	{
		if (!_config.Enabled || _core == null)
		{
			return;
		}

		var player = Utils.NextDueForScan(_core, _nextScanTimes, Math.Max(1.0, _config.InitialScanDelaySeconds), Math.Max(10.0, _config.ScanIntervalSeconds));
		if (player != null)
		{
			QueryAndScan(player);
		}
	}

	private void QueryAndScan(IPlayer player)
	{
		int slot = player.PlayerID;
		var session = player.SessionId;
		var answers = new Dictionary<string, string?>(QueriedCvars.Length);
		foreach (string name in QueriedCvars)
		{
			// The callback lives until the client answers, so keep it small and re-check the player inside.
			_core!.ConVar.QueryClient(slot, name, value =>
			{
				answers[name] = value;
				if (answers.Count < QueriedCvars.Length)
					return;

				var current = _core.PlayerManager.GetPlayer(slot);
				if (current is { IsValid: true } && current.SessionId == session)
					ScanPlayerCVars(slot, current, cvar => answers.GetValueOrDefault(cvar));
			});
		}
	}

	internal bool ScanPlayerCVars(
		int slot,
		IPlayer? player,
		Func<string, string?> getClientCvar)
	{
		if (!_config.Enabled || slot < 0 || slot > MaxPlayers)
		{
			return false;
		}

		StatScansCompleted++;
		bool serverCheats = IsSvCheatsActive();
		(bool Enabled, string Cvar, Func<string, bool> IsViolation, string Reason)[] checks =
		[
			// Classic wireframe wallhack (value 2). Normal is 1 (or 0).
			(_config.CheckDrawOtherModels && !serverCheats, "r_drawothermodels", v => v == "2", "expected != 2 (wireframe wallhack)"),
			(_config.CheckMatWireframe && !serverCheats, "mat_wireframe", v => v != "0" && v != "0.0", "expected 0 (geometry wireframe)"),
			// Client reporting sv_cheats 1 while server is 0.
			(_config.CheckSvCheats && !serverCheats, "sv_cheats", v => !IsOff(v), "expected 0 on secure server"),
			(_config.CheckHostTimescale && !serverCheats, "host_timescale",
				v => float.TryParse(v, NumberStyles.Float, CultureInfo.InvariantCulture, out float t) && MathF.Abs(t - 1.0f) > 0.05f,
				"expected 1.0 (timescale speedhack)"),
			(_config.CheckFogEnable && !serverCheats, "fog_enable", IsOff, "expected 1 (no-fog exploit)"),
			(_config.CheckPredictionAndLagComp, "cl_lagcompensation", IsOff, "expected 1 (disabled lag compensation)"),
			(_config.CheckPredictionAndLagComp, "cl_predict", IsOff, "expected 1 (disabled client prediction)"),
		];

		var violations = new List<string>();
		foreach (var check in checks)
		{
			if (!check.Enabled)
				continue;

			string? val = getClientCvar(check.Cvar);
			if (string.IsNullOrWhiteSpace(val))
				continue;

			string trimmed = val.Trim();
			if (check.IsViolation(trimmed))
				violations.Add($"{check.Cvar}=\"{trimmed}\" ({check.Reason})");
		}

		if (violations.Count == 0)
		{
			return false;
		}

		if (_flaggedThisSession[slot])
		{
			return false;
		}

		_flaggedThisSession[slot] = true;
		StatDetections++;
		string details = $"Forbidden Client CVar: {string.Join("; ", violations)}";
		_onViolation?.Invoke(player, "Forbidden CVar", details, _config.Punishment);
		return true;
	}

	private static bool IsOff(string v) => v == "0" || v == "0.0" || v.ToLowerInvariant() == "false";
}
