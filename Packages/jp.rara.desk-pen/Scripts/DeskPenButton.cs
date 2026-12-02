using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.Udon.Common;

namespace RARA.DeskPen
{
    /// <summary>
    /// A press button on the desk pen stand (port of The Curious Paintbrush's room button, without the rings).
    /// Simple mode: calls a set action at once, e.g. "_ReturnAll" (send unheld pens back to their slots).
    /// Hold mode (the erase button):
    ///   release before holdOwn seconds   undo: your newest line of this set
    ///   release after holdOwn seconds    erase all of your own lines of this set
    ///   keep holding until holdAll       erase every line of this set, for everyone
    /// Each stage is marked by a click and a buzz in the hand. Release is read from InputUse.
    /// The interaction text is set on the UdonBehaviour.
    ///
    /// Feel (2026-11-10, the user: pressing felt dull): the cap is its own object and sinks while the trigger is held
    /// (at least 0.08 s, so a quick tap still shows), a click on press and a softer one on release, and a short
    /// vibration in the hand that pulled the trigger (InputUse tells which; it may come just before or just after
    /// Interact). The erase button's stages also tick in the hand.
    /// </summary>
    [UdonBehaviourSyncMode(BehaviourSyncMode.None)]
    public class DeskPenButton : UdonSharpBehaviour
    {
        public DeskPenSet set;
        public string eventName = "_ReturnAll";
        public float cooldown = 1f;
        [Tooltip("Optional: the cap that sinks while pressed (its own object, a child of the button).")]
        public Transform cap;
        [Tooltip("Local direction the cap sinks in (in the cap parent's space; the button's face normal points the other way).")]
        public Vector3 pressAxis = new Vector3(0f, -1f, 0f);
        [Tooltip("How far the cap sinks, in the cap parent's local units.")]
        public float pressDepth = 0.006f;
        [Tooltip("Optional: a click heard by the presser (the room plays its own sound for everyone).")]
        public AudioSource pressSource;
        [Tooltip("Optional: the softer click when the button comes back up (played on pressSource).")]
        public AudioClip releaseClip;
        public float releaseVolume = 0.45f;

        [Header("Vibration (VR)")]
        public float pressBuzz = 0.6f;
        public float releaseBuzz = 0.25f;
        public float buzzFrequency = 320f;

        [Header("Hold mode (erase button)")]
        public bool holdMode;
        public float holdOwn = 0.31f;
        public float holdAll = 2f;
        [Tooltip("Safety: a press with no release is let go after this many seconds.")]
        public float holdTimeout = 6f;

        private const float MinDown = 0.08f;       // the cap stays down at least this long
        private const float HandWindow = 0.15f;    // Interact and the trigger press are one press within this
        private const float SimpleTimeout = 1.5f;  // simple mode: let go if no release came

        private float lastPress = -100f;
        private Vector3 capRest;
        private bool hasCap;
        private bool holding;
        private bool ownStage;
        private bool allDone;
        private float holdStart;

        private bool pressed;          // cap down, waiting for the trigger to come up
        private float pressTime;
        private int useHand;           // hand of the latest trigger press: 1 left, 2 right, 0 not known
        private float useDownTime = -100f;
        private bool buzzPending;      // pressed before the trigger press arrived

        private void Start()
        {
            hasCap = cap != null;
            if (hasCap) capRest = cap.localPosition;
        }

        public override void Interact()
        {
            if (set == null) return;
            if (Time.time - lastPress < cooldown) return;
            lastPress = Time.time;
            if (pressSource != null) pressSource.Play();
            pressed = true;
            pressTime = Time.time;
            if (hasCap) cap.localPosition = capRest + pressAxis.normalized * pressDepth;
            if (Time.time - useDownTime < HandWindow) Buzz(pressBuzz, 0.035f);
            else buzzPending = true;

            if (!holdMode)
            {
                set.SendCustomEvent(eventName);
                SendCustomEventDelayedSeconds(nameof(_SimpleTimeout), SimpleTimeout);
                return;
            }
            holding = true;
            ownStage = false;
            allDone = false;
            holdStart = Time.time;
        }

        public override void InputUse(bool value, UdonInputEventArgs args)
        {
            if (value)
            {
                useHand = args.handType == HandType.LEFT ? 1 : 2;
                useDownTime = Time.time;
                if (buzzPending)
                {
                    buzzPending = false;
                    if (pressed && Time.time - pressTime < HandWindow) Buzz(pressBuzz, 0.035f);
                }
                return;
            }
            if (holding) Finish();
            else if (pressed) LetGo();
        }

        private void Update()
        {
            if (!holding) return;
            float t = Time.time - holdStart;
            if (t > holdTimeout)
            {
                Finish();
                return;
            }
            if (!ownStage && t >= holdOwn)
            {
                ownStage = true;
                if (pressSource != null) pressSource.Play();
                Buzz(0.4f, 0.04f);
            }
            if (!allDone && t >= holdAll)
            {
                allDone = true;
                set._ClearAll();
                Buzz(0.9f, 0.14f);
            }
        }

        private void Finish()
        {
            holding = false;
            float t = Time.time - holdStart;
            if (!allDone)
            {
                if (t < holdOwn) set._UndoLocal();
                else set._EraseOwn();
            }
            LetGo();
        }

        /// <summary>The trigger came up: the cap comes back (after MinDown at least) with the softer click.</summary>
        private void LetGo()
        {
            buzzPending = false;
            if (!pressed) return;
            pressed = false;
            float held = Time.time - pressTime;
            if (held < MinDown) SendCustomEventDelayedSeconds(nameof(_Release), MinDown - held);
            else _Release();
            if (pressSource != null && releaseClip != null) pressSource.PlayOneShot(releaseClip, releaseVolume);
            Buzz(releaseBuzz, 0.02f);
        }

        public void _SimpleTimeout()
        {
            if (pressed && !holding && Time.time - pressTime >= SimpleTimeout - 0.05f) LetGo();
        }

        /// <summary>For tests: the same as letting go of the button.</summary>
        public void _TestRelease()
        {
            if (holding) Finish();
            else if (pressed) LetGo();
        }

        /// <summary>For tests: whether the cap is down now.</summary>
        public bool _TestCapDown()
        {
            return hasCap && (cap.localPosition - capRest).sqrMagnitude > 1e-12f;
        }

        public void _Release()
        {
            if (pressed) return;   // pressed again before a delayed release came
            if (hasCap) cap.localPosition = capRest;
        }

        private void Buzz(float amplitude, float duration)
        {
            VRCPlayerApi p = Networking.LocalPlayer;
            if (!Utilities.IsValid(p) || !p.IsUserInVR()) return;
            p.PlayHapticEventInHand(useHand == 1 ? VRC_Pickup.PickupHand.Left : VRC_Pickup.PickupHand.Right,
                                    duration, amplitude, buzzFrequency);
        }
    }
}
