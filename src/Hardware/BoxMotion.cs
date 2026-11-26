using System.Linq;
using AIStartupSimulator.DataCenter.Interaction;
using UnityEngine;

namespace AissMultiplayer.Hardware;

/// <summary>
/// Whether any loose shipping box is still falling or sliding. A box captured mid-air is restored
/// mid-air on the other machine, lands somewhere else and bounces the difference back.
/// </summary>
internal static class BoxMotion
{
    private const float LinearSpeedSqr = 0.05f * 0.05f;
    private const float AngularSpeedSqr = 0.1f * 0.1f;
    private const float CheckSeconds = 0.25f;

    /// <summary>Long enough for a box let go at carry height to reach the floor and report its speed.</summary>
    private const float ReleaseGraceSeconds = 0.75f;

    private static float _checkedAt = -1f;
    private static float _releasedAt = -1f;
    private static bool _moving;

    /// <summary>
    /// A box just dropped or placed: at the release frame its body has no speed yet, so the velocity test
    /// alone would call it at rest and a capture would record it in the player's hands.
    /// </summary>
    public static void NoteRelease()
    {
        _releasedAt = Time.realtimeSinceStartup;
        _checkedAt = -1f;
    }

    /// <summary>Rate-limited: the typed scene search costs a few milliseconds.</summary>
    public static bool AnyMoving()
    {
        var now = Time.realtimeSinceStartup;
        if (_releasedAt >= 0f && now - _releasedAt < ReleaseGraceSeconds)
        {
            return true;
        }

        if (_checkedAt >= 0f && now - _checkedAt < CheckSeconds)
        {
            return _moving;
        }

        _checkedAt = now;
        _moving = Object.FindObjectsByType<ShippingBoxController>(FindObjectsInactive.Exclude).Any(IsMoving);
        return _moving;
    }

    private static bool IsMoving(ShippingBoxController box)
    {
        if (box == null || !box.TryGetComponent<Rigidbody>(out var body) || body.isKinematic || body.IsSleeping())
        {
            return false;
        }

        return body.linearVelocity.sqrMagnitude > LinearSpeedSqr || body.angularVelocity.sqrMagnitude > AngularSpeedSqr;
    }
}
