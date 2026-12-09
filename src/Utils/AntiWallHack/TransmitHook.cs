using System;
using System.Runtime.InteropServices;
using SwiftlyS2.Shared;
using SwiftlyS2.Shared.Memory;
using SwiftlyS2.Shared.Services;

namespace AegisAC.Utilities.AntiWallHack;

/// <summary>
/// Hooks Source 2's CheckTransmit on CSource2GameEntities to withhold network packets
/// for occluded enemies, preventing client-side ESP and wallhacks from receiving their data.
/// </summary>
internal sealed unsafe class TransmitHook : IDisposable
{
	[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
	private delegate void CheckTransmitDelegate(
		nint self,
		nint infos,
		int count,
		nint unionBits,
		nint unknownBits,
		nint networkables,
		nint indices,
		int entityCount);

	private static int _playerSlotOffset = 0x240;
	private static int _fullUpdateOffset = 0x244;
	public const int MaxEntityCount = 16384;

	/// <summary>
	/// GameData keys for the CheckTransmit vtable index, newest first.
	/// SwiftlyS2 renamed the key from "ISource2GameEntities::CheckTransmit" to
	/// "CSource2GameEntities::CheckTransmit" in v1.5.3 (same index: windows 12, linux 13).
	/// The old key is kept so older SwiftlyS2 builds keep working.
	/// </summary>
	internal static readonly string[] CheckTransmitOffsetKeys =
	[
		"CSource2GameEntities::CheckTransmit",
		"ISource2GameEntities::CheckTransmit"
	];

	private readonly IUnmanagedFunction<CheckTransmitDelegate>? _function;
	private readonly Guid _hookGuid;
	private bool _disposed;

	public bool IsHooked => _function != null;

	/// <summary>
	/// Why the hook could not be installed, or null when it was installed.
	/// </summary>
	public Exception? InitializationError { get; }

	/// <summary>
	/// Returns the first CheckTransmit vtable index found in GameData, trying every known key.
	/// </summary>
	internal static bool TryResolveCheckTransmitIndex(IGameDataService gameData, out int index, out string? key)
	{
		foreach (string candidate in CheckTransmitOffsetKeys)
		{
			if (gameData.TryGetOffset(candidate, out nint value) && value > 0 && value < 4096)
			{
				index = (int)value;
				key = candidate;
				return true;
			}
		}

		index = 0;
		key = null;
		return false;
	}

	/// <param name="onFailure">Called when the hook throws while running. Errors while installing go to <see cref="InitializationError"/>.</param>
	public TransmitHook(ISwiftlyCore core, Action<nint, int> onPostTransmit, Action<Exception> onFailure)
	{
		try
		{
			try
			{
				int slotOff = core.GameData.GetOffset("CTransmitInfo::PlayerSlot");
				if (slotOff > 0)
				{
					_playerSlotOffset = slotOff;
				}
			}
			catch
			{
				// Keep default 0x240 (576) from verified CS2 binary layout
			}

			try
			{
				int fullOff = core.GameData.GetOffset("CTransmitInfo::FullUpdate");
				if (fullOff > 0)
				{
					_fullUpdateOffset = fullOff;
				}
			}
			catch
			{
				// Keep default 0x244 (580) from verified CS2 binary layout
			}

			nint table = core.Memory.GetVTableAddress("server", "CSource2GameEntities") ?? 0;
			if (table == 0)
			{
				throw new InvalidOperationException("CSource2GameEntities vtable address unavailable.");
			}

			if (!TryResolveCheckTransmitIndex(core.GameData, out int offset, out _))
			{
				throw new InvalidOperationException($"CheckTransmit offset unavailable in GameData (tried: {string.Join(", ", CheckTransmitOffsetKeys)}).");
			}

			_function = core.Memory.GetUnmanagedFunctionByVTable<CheckTransmitDelegate>(table, offset);
			_hookGuid = _function.AddHook(next => (self, infos, count, unionBits, unknownBits, networkables, indices, entityCount) =>
			{
				next()(self, infos, count, unionBits, unknownBits, networkables, indices, entityCount);
				try
				{
					onPostTransmit(infos, count);
				}
				catch (Exception ex)
				{
					onFailure(ex);
				}
			});
		}
		catch (Exception ex)
		{
			_function = null;
			InitializationError = ex;
		}
	}

	public static bool TryReadInfo(nint infoPtr, out int slot, out nint primary, out nint suppressed)
	{
		slot = -1;
		primary = 0;
		suppressed = 0;

		if (infoPtr == 0 || *((byte*)infoPtr + _fullUpdateOffset) != 0)
		{
			return false;
		}

		slot = *(int*)((byte*)infoPtr + _playerSlotOffset);
		if (slot is < 0 or >= 64)
		{
			return false;
		}

		primary = *(nint*)infoPtr;
		suppressed = *(nint*)((byte*)infoPtr + 8);
		return primary != 0 && suppressed != 0 && primary != suppressed;
	}

	public static bool WithholdEntity(uint* primaryMask, uint* dontTransmitMask, int entityIndex)
	{
		if (primaryMask == null || dontTransmitMask == null || primaryMask == dontTransmitMask || entityIndex <= 0 || entityIndex >= MaxEntityCount)
		{
			return false;
		}

		int wordIndex = entityIndex >> 5;
		uint bit = 1u << (entityIndex & 31);

		// Register in explicit suppression/cull mask first (ordering matches cs2fow & ACD)
		dontTransmitMask[wordIndex] |= bit;

		// Clear transmission bit so the entity packet delta is withheld from the client
		bool hadBit = (primaryMask[wordIndex] & bit) != 0;
		if (hadBit)
		{
			primaryMask[wordIndex] &= ~bit;
		}

		return true;
	}

	public void Dispose()
	{
		if (!_disposed && _function != null)
		{
			_disposed = true;
			try
			{
				_function.RemoveHook(_hookGuid);
			}
			catch { }
		}
	}
}
