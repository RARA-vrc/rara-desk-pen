using UdonSharp;
using UnityEngine;

namespace RARA.DeskPen
{
    /// <summary>
    /// The colour circle a phone or tablet player sees on the left of the screen while holding a pen
    /// (2026-12-03, the user: Quest やスマホでも). Tapping it opens or closes that set's palette.
    /// DeskPenPalette shows, places and hides it; it is only ever active for the local touch player.
    /// </summary>
    [UdonBehaviourSyncMode(BehaviourSyncMode.None)]
    public class DeskPenTouchButton : UdonSharpBehaviour
    {
        public DeskPenPalette palette;

        public override void Interact()
        {
            if (palette != null) palette._TouchToggle();
        }
    }
}
