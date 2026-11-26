using UnityEngine;

namespace AissMultiplayer.Ui;

/// <summary>Draws the overlay; enabled by <see cref="MpOverlay"/> only while there is something to show.</summary>
internal sealed class OverlayView : MonoBehaviour
{
    public MpOverlay? Owner { get; set; }

    private void OnGUI() => Owner?.Draw();
}
