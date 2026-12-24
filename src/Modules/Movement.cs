using SwiftlyS2.Shared.GameHooks;
using System;
using System.Collections.Generic;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Players;
using SwiftlyS2.Shared.ProtobufDefinitions;
using AegisAC.Configuration;

using SwiftlyS2.Shared.Misc;
using SwiftlyS2.Shared.Natives;

namespace AegisAC.Modules;

/// <summary>
/// Dedicated Movement Automation Detector (Bhop, Nulls / Snap-Tap, and Auto-Strafe / Strafe Optimizer).
/// Reimplemented for SwiftlyS2 designed with specialized bhop.cpp, nulls.cpp, and strafe_optimizer.cpp.
/// </summary>
internal sealed class MovementDetector
{
    public const int MaxPlayers = 64;
    private const int MotionHistorySize = 16;
    private const float TickIntervalSeconds = 1.0f / 64.0f;

    // Air gain thresholds from OSAntiCheat (Pintuzoft, MIT): honest chains peak at a +21 u/s windowed median over
    // 124 sessions and +39 live, hands top out at 280 u/s; a strafe-synced script gains +67..+150 per hop at 300-400.
    // What a jump arc is (not tunable): upward launch, 0.3-1.2 s airborne, <= 120u of height.
    private const int NoChain = int.MaxValue / 2;
    private const int ArcMinTicks = 19;           // 0.30 s at 64 tick
    private const int ArcMaxTicks = 77;           // 1.20 s
    private const float ArcMaxRise = 120f;
    private const float ArcMinLaunchVz = 50f;
    private const int ChainMaxGroundTicks = 14;   // re-jump within ~0.22 s of landing
    private const float ChainMinLaunchSpeed = 120f;
    private const float TeleportSpeed = 450f;
    private const int AirGainWindowTicks = 90 * 64;
    private const int AirGainMinArcs = 5;
    private const float AirGainMedianGain = 40f;
    private const float AirGainMedianPeak = 300f;

    internal struct AngleSample
    {
        public int CommandNumber;
        public QAngle Angles;
    }

    internal sealed class PlayerMovementState
    {
        public readonly AngleSample[] Samples = new AngleSample[MotionHistorySize];
        public int SampleHead;
        public int SampleCount;

        // Bhop / Hyperscroll tracking (ported from bhop analysis)
        public bool WasAirborne;
        public int AirTicks;
        public int ConsecutivePerfBhops;

        // Airborne Nulls / Snap-Tap (SOCD) tracking (ported from nulls analysis)
        public int ConsecutivePerfectNulls;
        public int LastLeftRightReleaseCmd = -1;
        public float LastLeftRightReleaseWhen = -1f;
        public ulong LastLeftRightReleasedButton;

        // Airborne Strafe Optimizer tracking (ported from strafe optimization analysis)
        public float YawAccelPercent;

        public DateTime LastMovementAlertTime = DateTime.MinValue;

        // Air gain (bhop script): the jump arc in flight and the chained arcs of the last 90 s
        public int AirGainLastTick = int.MinValue;
        public bool ArcInAir, ArcChained, ArcValid, HasPendingStarter;
        public float ArcLaunchSpeed, ArcPeakSpeed, ArcZMin, ArcZMax;
        public int ArcAirTicks;
        public int GroundTicksSinceLand = NoChain;
        public (int Tick, float Gain, float Peak) PendingStarter;
        public readonly List<(int Tick, float Gain, float Peak)> Arcs = new(32);

        public void PushSample(int cmdNum, QAngle angles)
        {
            Samples[SampleHead] = new AngleSample { CommandNumber = cmdNum, Angles = angles };
            SampleHead = (SampleHead + 1) % MotionHistorySize;
            if (SampleCount < MotionHistorySize)
            {
                SampleCount++;
            }
        }
    }

    private MovementConfig _config;
    private readonly NetworkSafetyMonitor? _networkSafety;
    private readonly Action<IPlayer?, string, string, PunishmentType>? _onViolation;
    private readonly Func<bool>? _isAutoBunnyhoppingActive;
    private readonly Func<bool>? _isBunnyhopUncapped;
    private readonly PlayerMovementState[] _players = new PlayerMovementState[MaxPlayers + 1];

    public long StatBhopDetections { get; private set; }
    public long StatNullsDetections { get; private set; }
    public long StatStrafeDetections { get; private set; }
    public long StatAirGainDetections { get; private set; }

    public MovementDetector(
        MovementConfig config,
        NetworkSafetyMonitor? networkSafety = null,
        Action<IPlayer?, string, string, PunishmentType>? onViolation = null,
        Func<bool>? isAutoBunnyhoppingActive = null,
        Func<bool>? isBunnyhopUncapped = null)
    {
        _config = config;
        _networkSafety = networkSafety;
        _onViolation = onViolation;
        _isAutoBunnyhoppingActive = isAutoBunnyhoppingActive;
        _isBunnyhopUncapped = isBunnyhopUncapped;

        for (int i = 0; i <= MaxPlayers; i++)
        {
            _players[i] = new PlayerMovementState();
        }
    }

    public void UpdateConfig(MovementConfig config) => _config = config;

    public string Stats() =>
        $"enabled={_config.Enabled} bhop={StatBhopDetections} nulls={StatNullsDetections} strafe={StatStrafeDetections} airGain={StatAirGainDetections}";

    public void ResetAll()
    {
        StatBhopDetections = 0;
        StatNullsDetections = 0;
        StatStrafeDetections = 0;
        StatAirGainDetections = 0;
        for (int i = 0; i <= MaxPlayers; i++)
        {
            _players[i] = new PlayerMovementState();
        }
    }

    public void ResetPlayer(int slot)
    {
        if (slot >= 0 && slot <= MaxPlayers)
        {
            _players[slot] = new PlayerMovementState();
        }
    }

    internal void PushAngleSample(int slot, int cmdNum, QAngle angles)
    {
        if (slot >= 0 && slot <= MaxPlayers)
        {
            _players[slot].PushSample(cmdNum, angles);
        }
    }

    public void OnProcessUsercmds(IPlayer player, List<IUserCmd> cmds, int serverTick)
    {
        // The host only calls this with a non-empty batch for a valid player whose pawn is alive;
        // bots still have to be filtered here.
        if (!_config.Enabled || !AimbotDetector.IsEligibleHuman(player))
        {
            return;
        }

        int slot = player.PlayerID;
        if (slot < 0 || slot > MaxPlayers)
        {
            return;
        }

        var pawn = player.PlayerPawn!;

        // Skip movement automation checks if player has high ping, packet loss, choke, or command bursts
        if (_networkSafety != null && _networkSafety.ShouldSkipMovementOrSubtick(slot, 95.0f))
        {
            return;
        }

        bool isAirborne = (pawn.Flags & 1u) == 0;

        if (_config.EnableAirGainCheck && pawn.AbsOrigin is { } origin)
        {
            RecordAirGainSample(slot, player, serverTick, !isAirborne, pawn.AbsVelocity, origin.Z);
        }

        bool jumpedThisTick = false;
        Span<(ulong Button, bool Pressed, float When)> nullsBuffer = stackalloc (ulong, bool, float)[32];

        for (int cmdIdx = 0; cmdIdx < cmds.Count; cmdIdx++)
        {
            var cmd = cmds[cmdIdx];
            var pb = cmd.CSGOUserCmd;
            int cmdNum = (int)cmd.CommandNumber;
            bool isNewestCmd = (cmdIdx == cmds.Count - 1);

            if (!pb.Accessor.HasField("base"))
            {
                continue;
            }

            var b = pb.Base;

            if (!jumpedThisTick)
            {
                if (b.Accessor.HasField("buttons_pb"))
                {
                    // IN_JUMP is bit 1 (2UL): check Buttonstate2 (newly pressed button this tick)
                    if ((b.ButtonsPb.Buttonstate2 & 2UL) != 0)
                    {
                        jumpedThisTick = true;
                    }
                }

                if (!jumpedThisTick && b.SubtickMoves != null)
                {
                    for (int i = 0; i < b.SubtickMoves.Count; i++)
                    {
                        var step = b.SubtickMoves.Get(i);
                        if (step.Button == 2UL && step.Pressed)
                        {
                            jumpedThisTick = true;
                            break;
                        }
                    }
                }
            }

            if (_config.EnableAutoStrafeCheck && b.Accessor.HasField("viewangles") && isNewestCmd)
            {
                _players[slot].PushSample(cmdNum, b.Viewangles);
                if (isAirborne)
                {
                    EvaluateStrafeOptimization(slot, player);
                }
            }

            if (_config.EnableNullsCheck && isAirborne && b.SubtickMoves != null && b.SubtickMoves.Count > 0 && isNewestCmd)
            {
                int count = Math.Min(b.SubtickMoves.Count, 32);
                for (int i = 0; i < count; i++)
                {
                    var step = b.SubtickMoves.Get(i);
                    nullsBuffer[i] = (step.Button, step.Pressed, step.When);
                }
                VerifyAirborneNullsSpan(slot, nullsBuffer.Slice(0, count), player, cmdNum);
            }
        }

        if (_config.EnableBhopCheck)
        {
            RecordBhopStep(slot, player, isAirborne, jumpedThisTick);
        }
    }

    /// <summary>
    /// Tracks airborne ticks and frame-perfect bunnyhop landing chains (&gt;= 10 consecutive frame-perfect jumps).
    /// Ported from bhop analysis.
    /// </summary>
    internal bool IsAutoBunnyhoppingEnabled()
    {
        if (!_config.AutoDisableOnAutoBunnyhoppingConvar)
            return false;

        return _isAutoBunnyhoppingActive?.Invoke() == true;
    }

    internal bool RecordBhopStep(int slot, IPlayer? player, bool isAirborne, bool jumpedOnLandingTick = false)
    {
        if (slot < 0 || slot > MaxPlayers || !_config.Enabled || !_config.EnableBhopCheck)
            return false;

        var state = _players[slot];
        if (IsAutoBunnyhoppingEnabled())
        {
            state.ConsecutivePerfBhops = 0;
            return false;
        }

        int bhopThreshold = Math.Max(3, _config.BhopStreakThreshold);
        if (isAirborne)
        {
            state.AirTicks++;
            state.WasAirborne = true;
        }
        else
        {
            if (state.WasAirborne)
            {
                if (state.AirTicks >= 4)
                {
                    if (jumpedOnLandingTick)
                    {
                        state.ConsecutivePerfBhops++;
                        if (state.ConsecutivePerfBhops >= bhopThreshold)
                        {
                            state.ConsecutivePerfBhops = 0;
                            StatBhopDetections++;
                            string details = $"{bhopThreshold} consecutive frame-perfect bunnyhops without ground friction loss.";
                            _onViolation?.Invoke(player, "Bhop", details, _config.Punishment);
                            return true;
                        }
                    }
                    else
                    {
                        state.ConsecutivePerfBhops = 0;
                    }
                }
                else
                {
                    state.ConsecutivePerfBhops = 0;
                }
            }
            else
            {
                // Player is grounded and walking/running on the ground: reset consecutive bhop counter
                state.ConsecutivePerfBhops = 0;
            }
            state.AirTicks = 0;
            state.WasAirborne = false;
        }

        return false;
    }



    /// <summary>
    /// Air gain: horizontal speed gained while airborne, sustained over chained jump arcs. sv_enablebunnyhopping 0
    /// clamps speed at takeoff, but air-strafe acceleration after the clamp is shared physics, and a script syncing
    /// yaw and strafe keys every tick pumps back 50-100 u/s per hop. Flags a median gain of +40 u/s at a median peak
    /// of 300 u/s over 5 chained arcs. Fed once per server tick; a gap or a repeated tick voids the arc in flight.
    /// </summary>
    internal bool RecordAirGainSample(int slot, IPlayer? player, int tick, bool onGround, Vector velocity, float z)
    {
        if (slot < 0 || slot > MaxPlayers || !_config.Enabled || !_config.EnableAirGainCheck)
            return false;

        var st = _players[slot];
        if (tick == st.AirGainLastTick)
            return false;
        bool consecutive = tick == st.AirGainLastTick + 1;
        st.AirGainLastTick = tick;
        if (!consecutive)
        {
            st.ArcInAir = false;
            st.GroundTicksSinceLand = NoChain;
            return false;
        }

        float speed = MathF.Sqrt(velocity.X * velocity.X + velocity.Y * velocity.Y);
        if (!st.ArcInAir)
        {
            if (!onGround && velocity.Z > ArcMinLaunchVz)
            {
                st.ArcInAir = true;
                st.ArcChained = st.GroundTicksSinceLand <= ChainMaxGroundTicks && speed >= ChainMinLaunchSpeed;
                st.ArcValid = speed < TeleportSpeed;
                st.ArcLaunchSpeed = st.ArcPeakSpeed = speed;
                st.ArcZMin = st.ArcZMax = z;
                st.ArcAirTicks = 1;
            }
            else
            {
                // Walking keeps counting ground time; falling without an upward launch breaks the chain.
                st.GroundTicksSinceLand = onGround ? Math.Min(st.GroundTicksSinceLand + 1, NoChain) : NoChain;
            }
            return false;
        }

        if (!onGround)
        {
            st.ArcAirTicks++;
            st.ArcPeakSpeed = MathF.Max(st.ArcPeakSpeed, speed);
            st.ArcZMin = MathF.Min(st.ArcZMin, z);
            st.ArcZMax = MathF.Max(st.ArcZMax, z);
            if (speed >= TeleportSpeed)
                st.ArcValid = false;
            return false;
        }

        // Landed: close the arc. A lone jump waits as the burst starter and joins once the next hop chains onto it.
        bool shapeOk = st.ArcValid && st.ArcAirTicks is >= ArcMinTicks and <= ArcMaxTicks && st.ArcZMax - st.ArcZMin <= ArcMaxRise;
        var arc = (tick, st.ArcPeakSpeed - st.ArcLaunchSpeed, st.ArcPeakSpeed);
        if (shapeOk && st.ArcChained)
        {
            if (st.HasPendingStarter)
                st.Arcs.Add(st.PendingStarter);
            st.HasPendingStarter = false;
            st.Arcs.Add(arc);
        }
        else
        {
            st.HasPendingStarter = shapeOk && st.ArcLaunchSpeed >= ChainMinLaunchSpeed;
            st.PendingStarter = arc;
        }
        st.ArcInAir = false;
        st.GroundTicksSinceLand = 0;

        while (st.Arcs.Count > 0 && tick - st.Arcs[0].Tick > AirGainWindowTicks)
            st.Arcs.RemoveAt(0);
        int n = st.Arcs.Count;
        if (n < AirGainMinArcs || n > 256)
            return false;

        Span<float> gains = stackalloc float[n];
        Span<float> peaks = stackalloc float[n];
        for (int i = 0; i < n; i++)
        {
            gains[i] = st.Arcs[i].Gain;
            peaks[i] = st.Arcs[i].Peak;
        }
        gains.Sort();
        peaks.Sort();
        float medianGain = gains[n / 2], medianPeak = peaks[n / 2];
        if (medianGain < AirGainMedianGain || medianPeak < AirGainMedianPeak || _isBunnyhopUncapped?.Invoke() == true)
            return false;

        st.Arcs.Clear();
        StatAirGainDetections++;
        string details = $"Gained speed mid-air across {n} chained hops: median +{medianGain:F0} u/s per hop at a median peak of {medianPeak:F0} u/s. " +
            "Honest chains stay under +40 at 280; this is air-strafe sync at tick rate.";
        _onViolation?.Invoke(player, "BhopAirGain", details, _config.AirGainPunishment);
        return true;
    }

    internal bool VerifyAirborneNullsSpan(
        int slot,
        ReadOnlySpan<(ulong Button, bool Pressed, float When)> steps,
        IPlayer? player = null,
        int commandNumber = -1)
    {
        if (slot < 0 || slot > MaxPlayers || !_config.Enabled || !_config.EnableNullsCheck)
            return false;

        var state = _players[slot];
        int nullsThreshold = Math.Max(16, _config.NullsStreakThreshold);

        for (int i = 0; i < steps.Length; i++)
        {
            var step = steps[i];
            // IN_MOVELEFT(512) <-> IN_MOVERIGHT(1024)
            if (step.Button == 512UL || step.Button == 1024UL)
            {
                if (!step.Pressed)
                {
                    state.LastLeftRightReleaseCmd = commandNumber;
                    state.LastLeftRightReleaseWhen = step.When;
                    state.LastLeftRightReleasedButton = step.Button;
                }
                else if (state.LastLeftRightReleaseCmd >= 0 && state.LastLeftRightReleasedButton != 0 && state.LastLeftRightReleasedButton != step.Button)
                {
                    float tickDiff = (commandNumber - state.LastLeftRightReleaseCmd) + (step.When - state.LastLeftRightReleaseWhen);
                    if (MathF.Abs(tickDiff) <= 0.0005f)
                    {
                        state.ConsecutivePerfectNulls++;
                        if (state.ConsecutivePerfectNulls >= nullsThreshold && (DateTime.UtcNow - state.LastMovementAlertTime).TotalSeconds >= 15.0)
                        {
                            state.LastMovementAlertTime = DateTime.UtcNow;
                            int streak = state.ConsecutivePerfectNulls;
                            state.ConsecutivePerfectNulls = 0;
                            StatNullsDetections++;
                            string details = $"Nulls / Snap-Tap: {streak} consecutive airborne opposite-direction switches with 0.00ms underlap.";
                            _onViolation?.Invoke(player, "Nulls", details, _config.Punishment);
                            return true;
                        }
                    }
                    else if (tickDiff > 0.001f && tickDiff <= 12.0f)
                    {
                        state.ConsecutivePerfectNulls = 0;
                    }
                }
            }
        }

        return false;
    }

    /// <summary>
    /// Detects airborne auto-strafe / strafe optimizer yaw-acceleration symmetry.
    /// Ported from strafe optimization analysis.
    /// </summary>
    internal bool EvaluateStrafeOptimization(int slot, IPlayer? player)
    {
        if (slot < 0 || slot > MaxPlayers || !_config.Enabled || !_config.EnableAutoStrafeCheck)
            return false;

        var state = _players[slot];
        if (state.SampleCount < 5)
            return false;

        Span<AngleSample> hist = stackalloc AngleSample[5];
        for (int i = 0; i < 5; i++)
        {
            int idx = (state.SampleHead - 5 + i + MotionHistorySize) % MotionHistorySize;
            hist[i] = state.Samples[idx];
        }

        for (int i = 1; i < 5; i++)
        {
            if (hist[i].CommandNumber != hist[i - 1].CommandNumber + 1)
                return false;
        }

        static float YawSpeed(in AngleSample prev, in AngleSample curr) =>
            AimMath.YawDelta(prev.Angles.Y, curr.Angles.Y) / TickIntervalSeconds;

        float speed1 = YawSpeed(hist[0], hist[1]);
        float speed2 = YawSpeed(hist[1], hist[2]);
        float speed3 = YawSpeed(hist[2], hist[3]);
        float speed4 = YawSpeed(hist[3], hist[4]);

        // Turnaround occurs between speed2 and speed3 (lastAccel)
        bool switchedDirection = (speed2 < 0f) != (speed3 < 0f) && MathF.Abs(speed2) > 10f && MathF.Abs(speed3) > 10f;
        if (!switchedDirection)
            return false;

        // Change in speed (deg/s) per tick
        float accel2Ago = MathF.Abs(speed2 - speed1);
        float lastAccel = MathF.Abs(speed3 - speed2);
        float currAccel = MathF.Abs(speed4 - speed3);

        float diff = MathF.Abs(currAccel - accel2Ago);
        bool matched = false;
        if (diff < 64.0f)
        {
            float avg = (currAccel + accel2Ago) * 0.5f;
            if (avg < 128.0f && (lastAccel - avg) > 128.0f)
            {
                matched = true;
            }
        }

        // Source 2 AirAccelerate Ideal Yaw Kinematics:
        // Perfect strafe optimizers hold camera yaw delta within <0.35 deg of mathematical theoretical air acceleration optimum
        float speed2D = player?.PlayerPawn?.AbsVelocity is { } vel ? MathF.Sqrt(vel.X * vel.X + vel.Y * vel.Y) : 250.0f;
        if (speed2D > 150.0f)
        {
            float idealYawStep = AimMath.CalculateIdealStrafeYaw(speed2D);
            float actualYawStep = MathF.Abs(AimMath.YawDelta(hist[2].Angles.Y, hist[1].Angles.Y));
            if (MathF.Abs(actualYawStep - idealYawStep) < 0.35f)
            {
                matched = true;
            }
        }

        state.YawAccelPercent = state.YawAccelPercent * 0.95f + (matched ? 0.05f : 0.0f);
        if (state.YawAccelPercent > 0.90f && (DateTime.UtcNow - state.LastMovementAlertTime).TotalSeconds >= 15.0)
        {
            state.LastMovementAlertTime = DateTime.UtcNow;
            float scorePct = state.YawAccelPercent * 100.0f;
            state.YawAccelPercent = 0f;
            StatStrafeDetections++;
            string details = $"AutoStrafe (Strafe Optimizer): airborne yaw acceleration matched mechanical symmetry ({scorePct:F1}% > 90.0%).";
            _onViolation?.Invoke(player, "AutoStrafe", details, _config.Punishment);
            return true;
        }

        return false;
    }
}
