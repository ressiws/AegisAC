using System.ComponentModel;
using System.Text.Json.Serialization;

namespace AegisAC.Configuration;

/// <summary>
/// Supported punishment actions when a detection module flags a player.
/// </summary>
public enum PunishmentType
{
	None,
	Kick,
	Ban
}

/// <summary>
/// Configuration for the Aimbot, RCS, Doubletap, Inhuman Accuracy, and Irregular Behavior detection module.
/// </summary>
public sealed class AimbotConfig
{
	[Description("Enable or disable the aimbot detection module.")]
	public bool Enabled { get; set; } = true;

	[Description("Punishment applied when aimbot is detected: 'none', 'kick', or 'ban'. Keep 'none' during calibration.")]
	[JsonConverter(typeof(JsonStringEnumConverter))]
	public PunishmentType Punishment { get; set; } = PunishmentType.None;

	[Description("Minimum single-tick snap angle in degrees required to trigger convergence aimbot detection (calibrated P99+ margin).")]
	public float SnapAngleThreshold { get; set; } = 26.0f;

	[Description("Minimum total angular movement in degrees required for standard smooth aimbot trajectory detection.")]
	public float SmoothMinimumMovement { get; set; } = 12.0f;

	[Description("Minimum total angular movement in degrees required for low-FOV closet smooth aimbot trajectory detection.")]
	public float LowFovSmoothMinimumMovement { get; set; } = 3.5f;

	[Description("Minimum path efficiency ratio (0.0 to 1.0) required for smooth aimbot trajectory detection.")]
	public float SmoothMinimumPathEfficiency { get; set; } = 0.96f;

	[Description("Enable No-Recoil / RCS macro spray pattern detection (RECOIL_THRESHOLD >= 0.80 & PATTERN_VARIANCE < 8.157%).")]
	public bool EnableRcsCheck { get; set; } = true;

	[Description("Enable sustained inhuman accuracy detection (PREDICTION_THRESHOLD >= 95% hit rate across >= 35 aimed shots at >= 100u).")]
	public bool EnableInhumanAccuracyCheck { get; set; } = true;

	[Description("Enable irregular combat behavior detection (repeated airborne and sniper no-scope kills at >= 10m).")]
	public bool EnableIrregularBehaviorCheck { get; set; } = true;

	[Description("Enable doubletap / rapid-fire exploit detection comparing weapon fire intervals against minimum weapon cycle times.")]
	public bool EnableDoubletap { get; set; } = true;

	[Description("Enable sub-tick silent-aim evaluation within the Aimbot pipeline (also configurable via the dedicated SilentAim section).")]
	public bool EnableSilentAim { get; set; } = true;

	[Description("Enable BONE_LOCK: 3 first-of-burst shots within 0.05° of an enemy's head centre in 20 minutes, the aim leaving the head (2°) between them.")]
	public bool EnableBoneLock { get; set; } = true;

	[Description("Punishment applied on BONE_LOCK: 'none', 'kick', or 'ban'. Report only until calibrated on your servers.")]
	[JsonConverter(typeof(JsonStringEnumConverter))]
	public PunishmentType BoneLockPunishment { get; set; } = PunishmentType.None;

	[Description("Enable HEAD_SNAP: 2 shots in 20 minutes going from >= 5° off an enemy's head to within 0.05° of its centre in one tick.")]
	public bool EnableHeadSnap { get; set; } = true;

	[Description("Punishment applied on HEAD_SNAP: 'none', 'kick', or 'ban'. Report only until calibrated on your servers.")]
	[JsonConverter(typeof(JsonStringEnumConverter))]
	public PunishmentType HeadSnapPunishment { get; set; } = PunishmentType.None;

	[Description("Enable BLIND_HS_BURST: headshot kills on 4 different enemies within 15 s, none of whom the killer had spotted (radar spotted state) in the previous 30 s.")]
	public bool EnableBlindHeadshotBurst { get; set; } = true;

	[Description("Punishment applied on BLIND_HS_BURST: 'none', 'kick', or 'ban'. Report only until calibrated on your servers.")]
	[JsonConverter(typeof(JsonStringEnumConverter))]
	public PunishmentType BlindHeadshotBurstPunishment { get; set; } = PunishmentType.None;
}

/// <summary>
/// Configuration for the dedicated Silent Aim &amp; Snap-Return detection module.
/// </summary>
public sealed class SilentAimConfig
{
	[Description("Enable or disable the Silent Aim & Snap-Return detection module.")]
	public bool Enabled { get; set; } = true;

	[Description("Punishment applied when Silent Aim is detected: 'none', 'kick', or 'ban'. Keep 'none' during calibration.")]
	[JsonConverter(typeof(JsonStringEnumConverter))]
	public PunishmentType Punishment { get; set; } = PunishmentType.None;

	[Description("Accumulated weighted point threshold required to trigger a sub-tick Silent Aim detection (default: 10.0).")]
	public float ScoreThreshold { get; set; } = 10.0f;

	[Description("Enable sub-tick Silent Aim detection comparing base viewangles against attack1_start_history_index angles, weapon spread, and sub-tick mouse travel.")]
	public bool EnableSubtickSilentAim { get; set; } = true;

	[Description("Enable post-shot Snap-Return detection catching 1-tick silent snaps that return to the prior view angle on the next command.")]
	public bool EnableSnapReturn { get; set; } = true;

	[Description("Minimum 1-tick snap angle in degrees required for Snap-Return detection (default: 6.0).")]
	public float SnapReturnMinimumAngle { get; set; } = 6.0f;

	[Description("Maximum angular difference in degrees between pre-shot and post-shot camera angles for Snap-Return detection (default: 3.5).")]
	public float SnapReturnMaximumSurroundingAngle { get; set; } = 3.5f;

	[Description("Enable silent aim by damage: SILENT_AIM_VIEW_OFF (3 first-of-burst hits in 20 min with the view >= 10° off every lag-compensated victim position) and SILENT_AIM_FAR_HS (precision-weapon head hits at >= 700u with the view >= 4° off, on 2 different enemies in one map).")]
	public bool EnableViewOffHit { get; set; } = true;

	[Description("Punishment applied on SILENT_AIM_VIEW_OFF and SILENT_AIM_FAR_HS: 'none', 'kick', or 'ban'. Report only until calibrated on your servers.")]
	[JsonConverter(typeof(JsonStringEnumConverter))]
	public PunishmentType ViewOffHitPunishment { get; set; } = PunishmentType.None;
}

/// <summary>
/// Configuration for the Triggerbot &amp; Synthetic Input detection module.
/// </summary>
public sealed class TriggerbotConfig
{
	[Description("Enable or disable the triggerbot detection module.")]
	public bool Enabled { get; set; } = true;

	[Description("Punishment applied when triggerbot is detected: 'none', 'kick', or 'ban'. Keep 'none' during calibration.")]
	[JsonConverter(typeof(JsonStringEnumConverter))]
	public PunishmentType Punishment { get; set; } = PunishmentType.None;

	[Description("Number of unnatural triggerbot reaction incidents within 5 minutes required to punish (calibrated default: 4, equivalent to score 10).")]
	public int EvidenceThreshold { get; set; } = 4;

	[Description("Maximum reaction time in milliseconds considered an unnatural triggerbot reaction (calibrated default: 90ms).")]
	public float MaxReactionTimeMs { get; set; } = 90.0f;

	[Description("Verify direct world line-of-sight and hitboxes to crosshair targets using native physics raycasts.")]
	public bool EnableNativeTrace { get; set; } = true;
}

/// <summary>
/// Configuration for the Aimlock detection module.
/// </summary>
public sealed class AimlockConfig
{
	[Description("Enable or disable the aimlock detection module.")]
	public bool Enabled { get; set; } = true;

	[Description("Punishment applied when aimlock is detected: 'none', 'kick', or 'ban'. Keep 'none' during calibration.")]
	[JsonConverter(typeof(JsonStringEnumConverter))]
	public PunishmentType Punishment { get; set; } = PunishmentType.None;

	[Description("Number of sustained aimlock tracking incidents within 5 minutes required to punish (default: 3).")]
	public int EvidenceThreshold { get; set; } = 3;

	[Description("Duration in seconds of uninterrupted mechanical tracking required for an aimlock episode (default: 1.0s for wall tracking).")]
	public float TrackingDurationSeconds { get; set; } = 1.0f;

	[Description("Minimum distance in units between player and target to evaluate tracking (default: 150.0 units).")]
	public float MinimumDistance { get; set; } = 150.0f;

	[Description("Minimum traversal in units the target must move across view to eliminate stationary false positives (default: 128.0 units).")]
	public float MinimumTargetTravel { get; set; } = 128.0f;

	[Description("Require world geometry occlusion for aimlock tracking episodes so normal visible combat tracking is never false-flagged.")]
	public bool RequireWallOcclusion { get; set; } = true;
}

/// <summary>
/// Configuration for the Anti-Aim and Spinbot detection module.
/// </summary>
public sealed class AntiAimConfig
{
	[Description("Enable or disable the Anti-Aim and Spinbot detection module.")]
	public bool Enabled { get; set; } = true;

	[Description("Punishment applied when Anti-Aim or Spinbot is detected: 'none', 'kick', or 'ban'. Keep 'none' during calibration.")]
	[JsonConverter(typeof(JsonStringEnumConverter))]
	public PunishmentType Punishment { get; set; } = PunishmentType.None;

	[Description("Enable deterministic ANTI_UNTRUSTED viewangle bounds checking (Pitch in [-89.5, +89.5], Roll in [-50, +50], finite NaN/Inf).")]
	public bool EnableUntrustedCheck { get; set; } = true;

	[Description("Enable multi-tier continuous Spinbot (720/1440/2880 deg/s) and alternating Yaw Jitter detection.")]
	public bool EnableSpinbotCheck { get; set; } = true;
}

/// <summary>
/// Configuration for the Movement Automation detection module (Bhop, Nulls / Snap-Tap, AutoStrafe).
/// </summary>
public sealed class MovementConfig
{
	[Description("Enable or disable the Movement automation detection module.")]
	public bool Enabled { get; set; } = true;

	[Description("Punishment applied when Movement automation is detected: 'none', 'kick', or 'ban'. Keep 'none' during calibration.")]
	[JsonConverter(typeof(JsonStringEnumConverter))]
	public PunishmentType Punishment { get; set; } = PunishmentType.None;

	[Description("Enable frame-perfect bunnyhop landing chain detection.")]
	public bool EnableBhopCheck { get; set; } = true;

	[Description("Automatically disable Bhop detection when the server has sv_autobunnyhopping 1 active.")]
	public bool AutoDisableOnAutoBunnyhoppingConvar { get; set; } = true;

	[Description("Consecutive frame-perfect bunnyhop landings required to flag Bhop automation (default: 10).")]
	public int BhopStreakThreshold { get; set; } = 10;

	[Description("Enable airborne Nulls / Snap-Tap (SOCD) opposite-direction switch detection.")]
	public bool EnableNullsCheck { get; set; } = true;

	[Description("Consecutive airborne 0.00ms opposite-direction strafe transitions (A <-> D) required to flag Nulls / Snap-Tap (default: 64).")]
	public int NullsStreakThreshold { get; set; } = 64;

	[Description("Enable airborne AutoStrafe / Strafe Optimizer mechanical symmetry detection.")]
	public bool EnableAutoStrafeCheck { get; set; } = true;

	[Description("Enable BhopAirGain: speed gained mid-air over 5 chained jumps, median +40 u/s per hop at a median peak of 300 u/s. Off by itself while sv_autobunnyhopping or sv_enablebunnyhopping is 1.")]
	public bool EnableAirGainCheck { get; set; } = true;

	[Description("Punishment applied on BhopAirGain: 'none', 'kick', or 'ban'. Report only until calibrated on your servers.")]
	[JsonConverter(typeof(JsonStringEnumConverter))]
	public PunishmentType AirGainPunishment { get; set; } = PunishmentType.None;
}

/// <summary>
/// Configuration for the Exploits and Input Integrity detection module (Subtick Tamper, Desubtick, Invalid Input, NameChanger).
/// </summary>
public sealed class ExploitsConfig
{
	[Description("Enable or disable the Exploits and Input Integrity detection module.")]
	public bool Enabled { get; set; } = true;

	[Description("Punishment applied when Exploits / Input tampering is detected: 'none', 'kick', or 'ban'. Keep 'none' during calibration.")]
	[JsonConverter(typeof(JsonStringEnumConverter))]
	public PunishmentType Punishment { get; set; } = PunishmentType.None;

	[Description("Enable CSubtickMoveStep extreme fraction and timestamp tampering verification.")]
	public bool EnableSubtickTamperCheck { get; set; } = true;

	[Description("Enable Desubtick detection when >= 90% of subtick moves have fractional timing flattened to 0.0.")]
	public bool EnableDesubtickCheck { get; set; } = true;

	[Description("Enable Invalid Input verification checking movement buttons against subtick records.")]
	public bool EnableInvalidInputCheck { get; set; } = true;

	[Description("Enable NameChanger spam detection (>= 5 visible name changes within 60 seconds).")]
	public bool EnableNameChangerCheck { get; set; } = true;

	[Description("Enable Mouseless Aim detection (viewangle rotation without physical mouse delta before firing).")]
	public bool EnableMouselessAimCheck { get; set; } = true;

	[Description("Minimum pre-shot rotation in degrees without mouse movement required to count towards Mouseless Aim detection (default: 4.5 deg to eliminate recoil/punch false positives).")]
	public float MouselessAimMinDegrees { get; set; } = 4.5f;

	[Description("Enable Mouse Grid detection (unexplained viewangle rotation deviating from hardware sensor step before firing).")]
	public bool EnableMouseGridCheck { get; set; } = true;

	[Description("Minimum unexplained yaw degrees across pre-shot commands required to evaluate a shot for Mouse Grid.")]
	public float MouseGridMinDegrees { get; set; } = 1.0f;

	[Description("Number of suspicious shots deviating from the mouse sensor grid required to trigger punishment (default: 5).")]
	public int MouseGridThreshold { get; set; } = 5;

	[Description("Window in seconds for accumulating suspicious Mouse Grid shots (default: 300s).")]
	public int MouseGridWindowSeconds { get; set; } = 300;

	[Description("Enable Forged Command detection (sub-tick fractional click timing repeats and zero-tick attack history).")]
	public bool EnableForgedCommandCheck { get; set; } = true;
}

/// <summary>
/// Configuration for the Client ConVar verification / integrity scanner module.
/// </summary>
public sealed class CVarScannerConfig
{
	[Description("Enable or disable the Client ConVar verification scanner module.")]
	public bool Enabled { get; set; } = true;

	[Description("Punishment applied when forbidden client CVars are detected: 'none', 'kick', or 'ban'. Keep 'none' during calibration.")]
	[JsonConverter(typeof(JsonStringEnumConverter))]
	public PunishmentType Punishment { get; set; } = PunishmentType.None;

	[Description("Initial delay in seconds after a player connects before running their first CVar query scan (default: 15.0s).")]
	public float InitialScanDelaySeconds { get; set; } = 15.0f;

	[Description("Interval in seconds between recurring CVar query scans per player (default: 90.0s).")]
	public float ScanIntervalSeconds { get; set; } = 90.0f;

	[Description("Enable verification of r_drawothermodels (flags wireframe wallhack value '2').")]
	public bool CheckDrawOtherModels { get; set; } = true;

	[Description("Enable verification of mat_wireframe (flags values other than '0').")]
	public bool CheckMatWireframe { get; set; } = true;

	[Description("Enable verification of sv_cheats (flags client reporting '1' on secure servers).")]
	public bool CheckSvCheats { get; set; } = true;

	[Description("Enable verification of host_timescale (flags speedhack timescale values != 1.0).")]
	public bool CheckHostTimescale { get; set; } = true;

	[Description("Enable verification of fog_enable (flags disabling fog '0').")]
	public bool CheckFogEnable { get; set; } = true;

	[Description("Enable verification of client prediction and lag compensation settings (cl_lagcompensation, cl_predict).")]
	public bool CheckPredictionAndLagComp { get; set; } = true;
}

/// <summary>
/// Configuration for the Client Event Subscription / DLL Injection detection module.
/// </summary>
/// <summary>
/// Configuration for the Cumulative Conviction Engine (cross-module suspicion aggregation).
/// </summary>
public sealed class ConvictionConfig
{
	[Description("Enable or disable the Cumulative Conviction Engine.")]
	public bool Enabled { get; set; } = true;

	[Description("Punishment applied when cumulative conviction threshold is exceeded: 'none', 'kick', or 'ban'. Keep 'none' during calibration.")]
	[JsonConverter(typeof(JsonStringEnumConverter))]
	public PunishmentType Punishment { get; set; } = PunishmentType.None;

	[Description("Cumulative conviction score threshold to trigger action (default: 10.0 points).")]
	public float ConvictionThreshold { get; set; } = 10.0f;

	[Description("Score decay half-life in minutes (default: 10.0 min). Evidence decays naturally over time.")]
	public float HalfLifeMinutes { get; set; } = 10.0f;

	[Description("Minimum distinct modules required for cross-module synergy multiplier boost (default: 2).")]
	public int MinimumDistinctModules { get; set; } = 2;
}

public sealed class DllInjectionConfig
{
	[Description("Enable or disable the Client Event Subscription (DLL Injection) scanner module.")]
	public bool Enabled { get; set; } = true;

	[Description("Punishment applied when blacklisted cheat event subscriptions are detected: 'none', 'kick', or 'ban'. Keep 'none' during calibration.")]
	[JsonConverter(typeof(JsonStringEnumConverter))]
	public PunishmentType Punishment { get; set; } = PunishmentType.None;

	[Description("Initial delay in seconds after a player connects before running their first event subscription scan (default: 10.0s).")]
	public float InitialScanDelaySeconds { get; set; } = 10.0f;

	[Description("Interval in seconds between recurring event subscription scans per player (default: 120.0s).")]
	public float ScanIntervalSeconds { get; set; } = 120.0f;
}

/// <summary>
/// Configuration for Discord webhook integration.
/// </summary>
/// <summary>
/// Configuration for private in-game chat notifications to online staff members.
/// </summary>
public sealed class StaffAlertsConfig
{
	[Description("Enable or disable private in-game chat notifications to online staff members.")]
	public bool Enabled { get; set; } = true;

	[Description("Permission flag or tag required to receive in-game staff alerts (e.g. '@css/generic', '@css/ban', '@aegis/staff').")]
	public string PermissionFlag { get; set; } = "@css/generic";

	[Description("Minimum cooldown in seconds between in-game staff notifications for the same suspect to avoid chat spam (default: 10.0s).")]
	public float CooldownSeconds { get; set; } = 10.0f;
}

public sealed class DiscordConfig
{
	[Description("Enable or disable Discord webhook alert notifications.")]
	public bool Enabled { get; set; } = false;

	[Description("Discord webhook URL where detection embeds are posted.")]
	public string WebhookUrl { get; set; } = "";
}

/// <summary>
/// Configuration for Incident Telemetry JSON dump logging.
/// </summary>
public sealed class TelemetryConfig
{
	[Description("Enable logging structured incident JSON dumps to disk for staff demo review.")]
	public bool DumpIncidents { get; set; } = true;

	[Description("Directory path where incident JSON dumps are written.")]
	public string IncidentsDirectory { get; set; } = "logs/aegisac/incidents";
}

/// <summary>
/// Configuration for the server-side Anti-WallHack (Fog of War / Entity Transmission Occlusion) module.
/// </summary>
public sealed class AntiWallHackConfig
{
	[Description("Enable or disable server-side Anti-WallHack entity transmission occlusion.")]
	public bool Enabled { get; set; } = false;

	[Description("Shadow mode: when enabled, performs all occlusion checks and telemetry without suppressing network packets. Keep true during calibration.")]
	public bool ShadowMode { get; set; } = true;

	[Description("Enable corner-peeking velocity and input lead prediction to prevent pop-in when peeking around corners.")]
	public bool CornerPrediction { get; set; } = true;

	[Description("Base prediction horizon in seconds for corner peeking (0.05 to 0.25).")]
	public float CornerPredictionSeconds { get; set; } = 0.12f;

	[Description("Dynamically scale corner prediction with player network latency (ping) to prevent pop-in for high-ping clients.")]
	public bool PingAdaptivePrediction { get; set; } = true;

	[Description("Enable target velocity extrapolation to eliminate peeker's advantage pop-in for enemies running around corners.")]
	public bool TargetPrediction { get; set; } = true;

	[Description("Enable volumetric smoke grenade occlusion to block enemy ESP/wallhacks through smoke clouds.")]
	public bool SmokeOcclusion { get; set; } = true;

	[Description("Radius in units of dense smoke grenade occlusion spheres (default: 145.0 units).")]
	public float SmokeRadius { get; set; } = 145.0f;

	[Description("Immediately reveal shooting enemies within audible distance to synchronize muzzle flashes and gunshot combat.")]
	public bool CombatReveal { get; set; } = true;

	[Description("Maximum combat reveal distance in units for weapon gunfire (default: 1000.0 units).")]
	public float CombatRevealDistance { get; set; } = 1000.0f;

	[Description("FOV back-angle and distance ray culling to save traces in full servers. Off by default: it hides enemies behind the viewer from a single torso trace, and the client turns before the server knows, so they pop in after a fast turn.")]
	public bool EnableCulling { get; set; } = false;

	[Description("sv_enable_donttransmit convar mode: '1' sends explicit client entity deletions so wallhacks cannot find hidden players, '0' uses legacy client dormancy, or 'preserve' to leave untouched.")]
	public string TransmitCVarMode { get; set; } = "1";

	[Description("Number of ticks an enemy remains visible to a player after breaking line of sight to prevent flickering/pop-in.")]
	public int VisibleGraceTicks { get; set; } = 48;

	[Description("Maximum number of ray traces permitted per server tick to guarantee zero server frame lag.")]
	public int MaxTracesPerTick { get; set; } = 2048;

	[Description("Never send a player's spectator camera (observer pawn) to other players. It sits on whoever it follows, so it leaked hidden enemies to radars and ESP, and it is what cheat spectator lists read.")]
	public bool HideCameras { get; set; } = true;

	[Description("Drop the radar update (ProcessSpottedEntityUpdate) for a player when it carries an enemy that is hidden from him.")]
	public bool BlockRadarOfHidden { get; set; } = true;

	[Description("Sounds of an enemy hidden from a player only reach that player within this distance in units (0 = off). Gunshots are not affected.")]
	public float HiddenSoundMaxDistance { get; set; } = 1200.0f;
}

/// <summary>
/// Root configuration for Aegis Anti-Cheat.
/// </summary>
public sealed class AegisConfig
{
	[Description("Custom prefix/tag used in chat announcements, kick/ban reasons, server logs, and console notifications (default: 'AegisAC').")]
	public string Prefix { get; set; } = "AegisAC";

	[Description("Unique identifier for this server instance in Discord alerts and logs.")]
	public string ServerId { get; set; } = "cs2-server-1";

	[Description("Global debug mode for Aegis Anti-Cheat. Enables diagnostic console messages and in-game status commands.")]
	public bool Debug { get; set; } = false;

	[Description("Admin ban system preset: 'Default' (sw_ban #{userid}), 'T3Admin' (sw_addban {steamid}), or 'Custom' (uses BanCommand / KickCommand).")]
	public string AdminSystem { get; set; } = "Default";

	[Description("Server console command template executed for kicking. Available placeholders: {prefix}, {userid}, {slot}, {steamid}, {name}, {reason}.")]
	public string KickCommand { get; set; } = "sw_kick #{userid} \"[{prefix}] {reason}\"";

	[Description("Server console command template executed for banning. Available placeholders: {prefix}, {userid}, {slot}, {steamid}, {name}, {reason}.")]
	public string BanCommand { get; set; } = "sw_ban #{userid} 0 \"[{prefix}] {reason}\"; kickid {userid} \"[{prefix}] {reason}\"";

	[Description("Aimbot, RCS, Doubletap, Inhuman Accuracy, and Irregular Behavior detector configuration.")]
	public AimbotConfig Aimbot { get; set; } = new();

	[Description("Silent Aim and Snap-Return detector configuration.")]
	public SilentAimConfig SilentAim { get; set; } = new();

	[Description("Triggerbot and Synthetic Input detector configuration.")]
	public TriggerbotConfig Triggerbot { get; set; } = new();

	[Description("Aimlock wall-tracking detector configuration.")]
	public AimlockConfig Aimlock { get; set; } = new();

	[Description("Anti-Aim and Spinbot detector configuration.")]
	public AntiAimConfig AntiAim { get; set; } = new();

	[Description("Movement Automation (Bhop, Nulls / Snap-Tap, AutoStrafe) detector configuration.")]
	public MovementConfig Movement { get; set; } = new();

	[Description("Exploits and Input Integrity (Subtick Tamper, Desubtick, Invalid Input, NameChanger) detector configuration.")]
	public ExploitsConfig Exploits { get; set; } = new();

	[Description("Client ConVar verification (CVarScanner) detector configuration.")]
	public CVarScannerConfig CVarScanner { get; set; } = new();

	[Description("Client Event Subscription (DLL Injection) detector configuration.")]
	public DllInjectionConfig DllInjection { get; set; } = new();

	[Description("Server-side Anti-WallHack and network entity transmission occlusion configuration.")]
	public AntiWallHackConfig AntiWallHack { get; set; } = new();

	[Description("Incident telemetry and demo proof dump configuration.")]
	public TelemetryConfig Telemetry { get; set; } = new();

	[Description("Discord webhook notifications configuration.")]
	public DiscordConfig Discord { get; set; } = new();

	[Description("Cumulative Conviction Engine (cross-module suspicion aggregation) configuration.")]
	public ConvictionConfig Conviction { get; set; } = new();

	[Description("In-game private staff chat notifications configuration.")]
	public StaffAlertsConfig StaffAlerts { get; set; } = new();
}
