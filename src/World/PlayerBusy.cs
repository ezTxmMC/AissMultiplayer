using AIStartupSimulator.DataCenter.Interaction;
using AIStartupSimulator.DataCenter.Runtime.Interaction;
using UnityEngine;

namespace AissMultiplayer.World;

/// <summary>
/// The local player is mid-action when holding, placing or animating hardware. Rebuilding the
/// hardware layout then would destroy the object in their hands, so world syncs wait.
/// </summary>
internal static class PlayerBusy
{
    private static GameObject? _player;
    private static PlayerHardwareCarryState? _carry;
    private static PlayerBoxCarryState? _boxCarry;
    private static PlayerInteractor? _interactor;

    /// <summary>Tests: the player counts as busy (their physical restores and hardware captures wait), as while carrying.</summary>
    public static bool ForcedForTest { get; set; }

    public static bool IsBusy()
    {
        if (ForcedForTest)
        {
            return true;
        }

        Resolve();
        if (_carry != null && !_carry.IsEmpty)
        {
            return true;
        }

        if (_boxCarry != null && _boxCarry.IsCarryingBox)
        {
            return true;
        }

        if (_interactor != null && (_interactor.IsPlacementModeActive || _interactor.IsUsingWorkbenchBox || _interactor.IsChassisCarrierSelectionActive))
        {
            return true;
        }

        var pause = PauseMenuController.Instance;
        return GpuWorkbenchTransferAnimation.AnyActive || (pause != null && pause.menuTransitionInProgress);
    }

    private static void Resolve()
    {
        if (_player != null)
        {
            return;
        }

        _player = GameObject.FindWithTag("Player");
        if (_player == null)
        {
            return;
        }

        _carry = _player.GetComponentInChildren<PlayerHardwareCarryState>(true);
        _boxCarry = _player.GetComponentInChildren<PlayerBoxCarryState>(true);
        _interactor = _player.GetComponentInChildren<PlayerInteractor>(true);
    }
}
