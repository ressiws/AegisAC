using System;
using System.Collections.Generic;
using System.Linq;
using Vector3 = System.Numerics.Vector3;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Natives;
using SwiftlyS2.Shared.SchemaDefinitions;
using SwiftlyS2.Shared.Trace;
using AegisAC.Configuration;

namespace AegisAC.Utilities.AntiWallHack;

internal enum OcclusionResult : byte
{
	Unchecked = 0,
	Hidden = 1,
	Visible = 2,
	Unknown = 3,
	GraceHeld = 4
}

/// <summary>
/// Performs multi-sample bounding box and corner-peek ray tracing against solid map geometry.
/// Optimized with sample reordering (testing previous hit rays first) and tick budgets.
/// </summary>
internal sealed class OcclusionTracer
{
	private const float DefaultPadding = 24.0f;
	private readonly ISwiftlyCore _core;
	private AntiWallHackConfig _config;
	private readonly SmokeOcclusionTracker? _smokeTracker;

	private readonly Vector[][] _samplePoints = Enumerable.Range(0, 64).Select(_ => new Vector[12]).ToArray();
	private readonly bool[] _samplesReady = new bool[64];
	private readonly int[,] _preferredSample = new int[64, 64];

	// Last full "hidden" verdict per pair and tick parity (the standing shoulder alternates sides by parity).
	private struct HiddenEntry
	{
		public int Tick;
		public Vector ViewerEye, TargetEye, TargetOrigin;
		public float ViewerYaw, TargetYaw;
	}
	private readonly HiddenEntry[] _hiddenCache = new HiddenEntry[64 * 64 * 2];
	private const int HiddenCacheTicks = 8;
	public int CachedThisTick { get; private set; }

	private readonly TraceParams _traceParams = new()
	{
		InteractWith = MaskTrace.Solid,
		InteractExclude = MaskTrace.Player | MaskTrace.Hitbox | MaskTrace.Trigger | MaskTrace.PlayerClip | MaskTrace.NpcClip | MaskTrace.Window | MaskTrace.CarriedObject | MaskTrace.CarriedWeapon,
		ShouldHitEntity = IsSolidOccluder
	};

	public int TracesThisTick { get; private set; }
	public int BudgetSkipsThisTick { get; private set; }

	public OcclusionTracer(ISwiftlyCore core, AntiWallHackConfig config, SmokeOcclusionTracker? smokeTracker = null)
	{
		_core = core;
		_config = config;
		_smokeTracker = smokeTracker;
	}

	// Doors move and breakables (windows, vents) open, so the client often sees through them while the server's copy
	// blocks: they never hide anyone.
	private static bool IsSolidOccluder(CEntityInstance entity)
	{
		if (!entity.IsValid || entity is CCSPlayerPawn || entity is CCSPlayerController || entity is CEconEntity)
		{
			return false;
		}

		string name = entity.DesignerName;
		return name != "player" && !name.Contains("door", StringComparison.Ordinal) && !name.Contains("breakable", StringComparison.Ordinal);
	}

	// Surfaces players see through although they stop movement: glass, fences, grates, foliage, cloth...
	private static readonly string[] SeeThroughSurfaces =
		["glass", "chainlink", "grate", "fence", "foliage", "tree", "water", "puddle", "window", "cloth", "basket", "mesh", "netting", "wire", "screen", "vent"];
	private readonly Dictionary<uint, bool> _seeThroughByHash = new();
	private static readonly int[] ShoulderPoints = [0, 1, 10, 11];

	private bool IsSeeThrough(in TraceResult hit)
	{
		if (hit.SurfaceProperties is not { } surface)
		{
			return false;
		}

		if (!_seeThroughByHash.TryGetValue(surface.NameHash, out bool seeThrough))
		{
			string name = (surface.Name ?? "").ToLowerInvariant();
			seeThrough = Array.Exists(SeeThroughSurfaces, name.Contains);
			_seeThroughByHash[surface.NameHash] = seeThrough;
		}
		return seeThrough;
	}

	public void UpdateConfig(AntiWallHackConfig config) => _config = config;

	// A loop, not LINQ Any: the lambda captured the hit entity and allocated on every blocked trace.
	private bool IsIgnored(nint address)
	{
		var ignored = _traceParams.EntitiesToIgnore;
		for (int i = 0; i < ignored.Count; i++)
		{
			if (ignored[i].Address == address)
				return true;
		}
		return false;
	}

	public void Reset()
	{
		Array.Clear(_preferredSample);
		Array.Clear(_hiddenCache);
		BeginTick();
	}

	public void BeginTick()
	{
		Array.Clear(_samplesReady);
		TracesThisTick = 0;
		BudgetSkipsThisTick = 0;
		CachedThisTick = 0;
	}

	public OcclusionResult CheckVisibility(
		PlayerSnapshot viewer,
		PlayerSnapshot target,
		int maxTracesPerTick)
	{
		int viewerSlot = viewer.Player.PlayerID;
		int targetSlot = target.Player.PlayerID;

		if (!_samplesReady[targetSlot])
		{
			float viewerPing = viewer.Player?.Controller?.Ping ?? 0f;
			BuildTargetSamples(targetSlot, target, viewerPing);
		}

		var points = _samplePoints[targetSlot];

		// Static geometry, nobody moved or turned: a pair that was hidden stays hidden. Every pair is still traced in
		// full every HiddenCacheTicks per shoulder side. Hidden pairs were most of the cost (~80 us each per tick).
		int tick = _core.Engine.GlobalVars.TickCount;
		ref var cached = ref _hiddenCache[(((viewerSlot << 6) | targetSlot) << 1) | (tick & 1)];
		if (tick - cached.Tick is > 0 and <= HiddenCacheTicks
			&& Near(cached.ViewerEye, viewer.Eye) && Near(cached.TargetEye, target.Eye) && Near(cached.TargetOrigin, target.Origin)
			&& MathF.Abs(cached.ViewerYaw - viewer.Angles.Yaw) < 2f && MathF.Abs(cached.TargetYaw - target.Angles.Yaw) < 2f)
		{
			CachedThisTick++;
			return OcclusionResult.Hidden;
		}

		// Distance & FOV Back-Angle Culling optimization
		if (_config.EnableCulling)
		{
			Vector toTarget = target.Origin - viewer.Origin;
			float distSq = toTarget.X * toTarget.X + toTarget.Y * toTarget.Y + toTarget.Z * toTarget.Z;

			// Beyond extreme distance, target cannot be seen without occlusion
			if (distSq > 4500f * 4500f)
			{
				return OcclusionResult.Hidden;
			}

			// If enemy is behind viewer's back (> 135 degrees) and outside knife range (> 400 units)
			if (distSq > 400f * 400f)
			{
				float yawRad = viewer.Angles.Yaw * (MathF.PI / 180.0f);
				float fwdX = MathF.Cos(yawRad);
				float fwdY = MathF.Sin(yawRad);

				float dist2D = MathF.Sqrt(toTarget.X * toTarget.X + toTarget.Y * toTarget.Y);
				if (dist2D > 0.01f)
				{
					float dot = (toTarget.X * fwdX + toTarget.Y * fwdY) / dist2D;
					if (dot < -0.7f) // > 135 degrees behind viewer
					{
						TracesThisTick++;
						var quickHit = _core.Trace.TraceShapeLine(viewer.Eye, points[1], _traceParams);
						if (!quickHit.StartInSolid && float.IsFinite(quickHit.Fraction) && quickHit.Fraction < 0.99f)
						{
							return OcclusionResult.Hidden;
						}
					}
				}
			}
		}

		// Compute viewer corner-peek lead if enabled
		Vector eyeLead = new();
		bool shoulder = false;
		if (_config.CornerPrediction && TracesThisTick < maxTracesPerTick)
		{
			Vector3 vel3 = new(viewer.Velocity.X, viewer.Velocity.Y, viewer.Velocity.Z);
			float seconds = _config.CornerPredictionSeconds;
			if (_config.PingAdaptivePrediction && viewer.Player?.Controller is { } ctrl)
			{
				float pingSec = Math.Clamp(ctrl.Ping / 1000.0f, 0f, 0.20f);
				seconds += pingSec;
			}
			// How far a running player (250 u/s) gets in the horizon. The old caps (32-56 u, 0.20 s) cut the lead short
			// from ~50 ms of ping, so the peeker reached the corner before the enemy was sent.
			float maxLeadDist = Math.Clamp(250.0f * seconds, 32.0f, 96.0f);
			Vector3 lead3 = CornerPredictor.CalculateLead(vel3, viewer.Angles.Yaw, viewer.Buttons, seconds, maxLeadDist);
			if (lead3.LengthSquared() < 1f)
			{
				// Standing still: a strafe-peek reaches the server only after the viewer's ping, when his screen is
				// already past the corner. Test from one shoulder per tick (left, right, left...), wider with ping.
				float pingMs = Math.Clamp(viewer.Player?.Controller?.Ping ?? 0f, 0f, 100f);
				float side = (tick & 1) == 0 ? 1f : -1f;
				float yawRad = viewer.Angles.Yaw * (MathF.PI / 180.0f);
				lead3 = new Vector3(MathF.Sin(yawRad), -MathF.Cos(yawRad), 0f) * (side * (24f + 0.32f * pingMs));
				shoulder = true;
			}
			if (lead3.Length() > 0.05f)
			{
				_traceParams.EntitiesToIgnore.Clear();
				_traceParams.EntitiesToIgnore.AddRange(viewer.Entities);
				_traceParams.OwnersToIgnore.Clear();
				_traceParams.OwnersToIgnore.Add(viewer.Pawn);

				Vector leadWanted = new(lead3.X, lead3.Y, lead3.Z);
				Vector leadTarget = viewer.Eye + leadWanted;

				TracesThisTick++;
				var leadHit = _core.Trace.TraceShapeLine(viewer.Eye, leadTarget, _traceParams);
				float scale = CornerPredictor.ClipFraction(lead3.Length(), leadHit.Fraction, leadHit.StartInSolid);
				eyeLead = leadWanted * scale;
			}
		}

		_traceParams.EntitiesToIgnore.Clear();
		_traceParams.EntitiesToIgnore.AddRange(viewer.Entities);
		_traceParams.EntitiesToIgnore.AddRange(target.Entities);

		_traceParams.OwnersToIgnore.Clear();
		_traceParams.OwnersToIgnore.Add(viewer.Pawn);
		_traceParams.OwnersToIgnore.Add(target.Pawn);

		// The shoulder only aims at the 4 middle points (eye, torso, barrel, hip): against all 12 it doubled the cost
		// of every hidden pair with a standing viewer (bot test: 1.5 -> 2.8 ms per tick with 10 players).
		bool hasLead = (eyeLead.X * eyeLead.X + eyeLead.Y * eyeLead.Y + eyeLead.Z * eyeLead.Z) > 1.0f;
		int sampleCount = !hasLead ? 12 : shoulder ? 12 + ShoulderPoints.Length : 24;
		int preferred = _preferredSample[viewerSlot, targetSlot];
		if (preferred >= sampleCount)
		{
			preferred %= 12;
		}

		// Iterate through points, checking preferred (previously clear) ray first
		for (int order = 0; order < sampleCount; order++)
		{
			int sampleIndex = order == 0 ? preferred : (order <= preferred ? order - 1 : order);
			bool useLead = sampleIndex >= 12;

			if (TracesThisTick >= maxTracesPerTick)
			{
				BudgetSkipsThisTick++;
				return OcclusionResult.Unknown;
			}

			Vector rayStart = viewer.Eye + (useLead ? eyeLead : new Vector());
			Vector rayEnd = points[useLead && shoulder ? ShoulderPoints[sampleIndex - 12] : sampleIndex % 12];

			if (!float.IsFinite(rayStart.X) || !float.IsFinite(rayEnd.X))
			{
				return OcclusionResult.Unknown;
			}

			// Volumetric smoke grenade occlusion: test if ray passes through dense smoke
			if (_config.SmokeOcclusion && _smokeTracker != null)
			{
				float now = (float)_core.Engine.GlobalVars.CurrentTime;
				if (_smokeTracker.IsRayBlockedBySmoke(
					new Vector3(rayStart.X, rayStart.Y, rayStart.Z),
					new Vector3(rayEnd.X, rayEnd.Y, rayEnd.Z),
					now,
					_config.SmokeRadius))
				{
					// Ray blocked by smoke cloud; advance to next ray without wasting an engine physics trace
					continue;
				}
			}

			TracesThisTick++;
			var hit = _core.Trace.TraceShapeLine(rayStart, rayEnd, _traceParams);

			// Ray started in solid geometry; indeterminate state
			if (hit.StartInSolid)
			{
				return OcclusionResult.Unknown;
			}

			// Through glass, fences and the like: carry on just past the surface (twice at most).
			for (int pass = 0; pass < 2 && hit.Fraction < 0.99f && IsSeeThrough(hit) && TracesThisTick < maxTracesPerTick; pass++)
			{
				Vector dir = rayEnd - rayStart;
				float len = MathF.Sqrt(dir.X * dir.X + dir.Y * dir.Y + dir.Z * dir.Z);
				Vector from = hit.EndPos + dir * (2f / MathF.Max(len, 1f));
				TracesThisTick++;
				hit = _core.Trace.TraceShapeLine(from, rayEnd, _traceParams);
				if (hit.StartInSolid)
				{
					break;
				}
			}
			if (hit.StartInSolid)
			{
				continue;
			}

			// If clear ray reached target without obstruction (fraction close to 1.0)
			if (float.IsFinite(hit.Fraction) && hit.Fraction >= 0.99f && hit.Fraction <= 1.0f)
			{
				_preferredSample[viewerSlot, targetSlot] = sampleIndex;
				return OcclusionResult.Visible;
			}

			// If ray hit an entity that should be ignored, mark as uncertain
			if (hit.Entity is { } hitEntity && (!IsSolidOccluder(hitEntity) || IsIgnored(hitEntity.Address)))
			{
				return OcclusionResult.Unknown;
			}
		}

		cached = new HiddenEntry
		{
			Tick = tick,
			ViewerEye = viewer.Eye,
			TargetEye = target.Eye,
			TargetOrigin = target.Origin,
			ViewerYaw = viewer.Angles.Yaw,
			TargetYaw = target.Angles.Yaw
		};
		return OcclusionResult.Hidden;
	}

	private static bool Near(Vector a, Vector b) =>
		MathF.Abs(a.X - b.X) < 0.5f && MathF.Abs(a.Y - b.Y) < 0.5f && MathF.Abs(a.Z - b.Z) < 0.5f;

	private void BuildTargetSamples(int slot, PlayerSnapshot target, float observerPing = 0f)
	{
		var pts = _samplePoints[slot];
		float pad = DefaultPadding;
		if (_config.PingAdaptivePrediction && target.Player?.Controller is { } targetCtrl)
		{
			pad = CornerPredictor.CalculatePingShoulder(targetCtrl.Ping, DefaultPadding);
		}
		Vector lo = target.Mins - new Vector(pad, pad, 0f);
		Vector hi = target.Maxs + new Vector(pad, pad, pad);

		Vector targetLead = new();
		if (_config.TargetPrediction)
		{
			Vector3 vel3 = new(target.Velocity.X, target.Velocity.Y, target.Velocity.Z);
			if (vel3.LengthSquared() > 3600f) // > 60 units/s
			{
				float seconds = _config.CornerPredictionSeconds;
				if (_config.PingAdaptivePrediction && target.Player?.Controller is { } ctrl)
				{
					seconds += Math.Clamp(ctrl.Ping / 1000.0f, 0f, 0.20f);
				}
				Vector3 lead3 = Vector3.Normalize(vel3) * MathF.Min(vel3.Length() * seconds, 32.0f);
				targetLead = new Vector(lead3.X, lead3.Y, lead3.Z);
			}
		}

		target.Angles.ToDirectionVectors(out var forward, out _, out _);

		// 0: Eye (extended with target lead)
		pts[0] = target.Eye + targetLead;
		// 1: Torso / Center of mass
		pts[1] = target.Origin + (lo + hi) * 0.5f + targetLead * 0.5f;

		// 2..9: 8 bounding box corners (extended in direction of movement)
		for (int i = 0; i < 8; i++)
		{
			Vector corner = target.Origin + new Vector(
				(i & 1) == 0 ? lo.X : hi.X,
				(i & 2) == 0 ? lo.Y : hi.Y,
				(i & 4) == 0 ? lo.Z + 4f : hi.Z);

			if (targetLead.X != 0 || targetLead.Y != 0)
			{
				bool leadX = (targetLead.X > 0 && (i & 1) != 0) || (targetLead.X < 0 && (i & 1) == 0);
				bool leadY = (targetLead.Y > 0 && (i & 2) != 0) || (targetLead.Y < 0 && (i & 2) == 0);
				if (leadX || leadY)
				{
					corner += targetLead;
				}
			}

			pts[i + 2] = corner;
		}

		// 10: Weapon barrel forward (64 units forward from eye + target lead)
		pts[10] = target.Eye + forward * 64.0f + targetLead;
		// 11: Hip forward (40 units forward from waist + target lead)
		pts[11] = target.Origin + new Vector(0f, 0f, 32f) + forward * 40.0f + targetLead;

		_samplesReady[slot] = true;
	}
}
