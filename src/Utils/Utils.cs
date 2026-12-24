
using Microsoft.Extensions.Logging;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Players;

namespace AegisAC;

public static class Utils
{
	private static ISwiftlyCore? _core;
	private static ILogger? _logger;

	public static string Prefix { get; set; } = "AegisAC";
	public static bool DebugMode { get; set; } = false;

	public static void Initialize(ISwiftlyCore? core)
	{
		_core = core;
		_logger = core?.LoggerFactory.CreateLogger("AegisAC");
	}

	public static void Log(string message)
	{
		ConsoleLog(message);

		if (DebugMode)
			_core?.PlayerManager.SendChat($"[red] @{Prefix} [grey]~ [default] {message}");
	}

	/// <summary>Server console diagnostic log (never broadcast to player chat).</summary>
	public static void ConsoleLog(string message)
	{
		_logger?.LogInformation("@{Prefix} ~ {Message}", Prefix, message);
	}

	/// <summary>
	/// Staggered background-scan scheduler: arms newly seen players with the initial delay and returns
	/// at most one eligible player whose scan is due (re-armed with the interval), so a frame never scans two.
	/// </summary>
	internal static IPlayer? NextDueForScan(ISwiftlyCore core, DateTime[] nextScanTimes, double initialDelaySeconds, double intervalSeconds)
	{
		DateTime now = DateTime.UtcNow;
		for (int slot = 0; slot < AimbotDetector.MaxPlayers; slot++)
		{
			var player = core.PlayerManager.GetPlayer(slot);
			if (player == null || !AimbotDetector.IsEligibleHuman(player))
				continue;

			if (nextScanTimes[slot] == DateTime.MinValue)
			{
				nextScanTimes[slot] = now.AddSeconds(initialDelaySeconds);
				continue;
			}

			if (now < nextScanTimes[slot])
				continue;

			nextScanTimes[slot] = now.AddSeconds(intervalSeconds);
			return player;
		}

		return null;
	}
}
