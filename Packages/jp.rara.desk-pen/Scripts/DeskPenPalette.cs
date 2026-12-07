using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.SDK3.Rendering;

namespace RARA.DeskPen
{
    /// <summary>
    /// Colour and width palette of one set (2026-12-01, the user: 線の太さや色を変えるコンソールを Desk Pen にも).
    /// Local only: every player sees just their own palette, nothing here is synced.
    ///
    /// Opening it works like The Curious Paintbrush:
    ///   VR       while the local player holds a pen of this set, bringing the OTHER hand within showDistance of the
    ///            pen tip opens a small card (about 16 x 12 cm) above that hand, facing the head. It follows the hand and
    ///            closes when the hand goes farther than hideDistance from the tip. Touching it with the pen tip picks.
    ///   desktop  toggleKey (Q) while holding a pen of this set opens the card in front of the eyes, fixed in the
    ///            world; the centre of the screen aims and a click (the pen's Use) picks. While it is open the pen does
    ///            not draw. Q again, letting go of the pen or walking away closes it.
    ///   touch    (phones and tablets, 2026-12-03 the user: Quest やスマホでも) no keyboard: while a touch player holds a pen
    ///            of this set, a small colour circle stays on the left of the screen (touchButton); tapping it opens and
    ///            closes the card like Q. Picking is the desktop way: the centre of the screen aims, the pen's Use picks.
    /// The card:
    ///   disc        hue around, saturation outward (keeps the brightness)
    ///   bar         brightness
    ///   wedge       this player's line width for this set (DeskPenSet.SetLocalWidth; every line carries its width)
    ///   glow bar    how much this player's lines glow (DeskPenSet.SetLocalGlow, 2026-12-01 the user: エミッションの調整も;
    ///               every line carries its glow; the line shader makes it emission that bloom picks up)
    ///   dots        the pen's own colour (first) and eight quick colours
    /// The colour goes to the held pen (DeskPen.SetInkColor: synced, shown on its band); a pen put back with the
    /// return button gets its own colour again.
    /// A hint card says how to open it the first time a pen of this set is taken up (once per visit).
    /// Size: the card scales with the avatar's eye height (1.6 m = 1). Card space: x right, y up as the player sees it;
    /// the player looks along +z. The editor builder places the quads from the layout values below.
    /// </summary>
    [UdonBehaviourSyncMode(BehaviourSyncMode.None)]
    public class DeskPenPalette : UdonSharpBehaviour
    {
        [Header("Links (set by the editor builder)")]
        public DeskPenSet set;
        [Tooltip("The palette card (kept inactive while closed).")]
        public Transform card;
        public Renderer disc;
        public Renderer valueBar;
        [Tooltip("Base of the glow bar (tinted with the current colour).")]
        public Renderer glowBar;
        public Renderer preview;
        [Tooltip("0 = the pen's own colour, then the quick colours (swatchColors).")]
        public Renderer[] swatches;
        public Transform discMarker;
        public Transform valueMarker;
        public Transform widthMarker;
        public Transform glowMarker;
        [Tooltip("Desktop: where the centre of the screen points on the card.")]
        public Transform cursor;
        public AudioSource tickSource;
        [Tooltip("The hint card (kept inactive while hidden).")]
        public Transform hint;
        public GameObject hintVR;
        public GameObject hintDesktop;
        [Tooltip("Card shown when the held pen is full (no room for more lines).")]
        public GameObject hintFull;
        [Tooltip("Touch players: the hint text.")]
        public GameObject hintTouch;
        [Tooltip("Touch players: the colour circle that opens the palette (kept inactive while not shown).")]
        public Transform touchButton;

        [Header("Layout (card space, metres at scale 1)")]
        public Vector2 halfSize = new Vector2(0.092f, 0.06f);
        public Vector2 discCenter = new Vector2(-0.046f, 0.010f);
        public float discRadius = 0.037f;
        public Vector2 valueCenter = new Vector2(0.006f, 0.010f);
        public Vector2 valueSize = new Vector2(0.011f, 0.074f);
        public Vector2 widthCenter = new Vector2(0.029f, 0.010f);
        public Vector2 widthSize = new Vector2(0.017f, 0.074f);
        public Vector2 glowCenter = new Vector2(0.053f, 0.010f);
        public Vector2 glowSize = new Vector2(0.011f, 0.074f);
        public Vector2 previewCenter = new Vector2(0.077f, 0.039f);
        public float previewSize = 0.016f;
        public float swatchY = -0.044f;
        public float swatchX0 = -0.0592f;
        public float swatchStep = 0.0148f;
        public float swatchSize = 0.0112f;

        [Header("Colours")]
        [Tooltip("Quick colours after the pen's own one.")]
        public Color32[] swatchColors;

        [Header("Width")]
        public float minWidth = 0.001f;
        public float maxWidth = 0.012f;
        [Tooltip("Above 1 the thin end of the wedge gets more room.")]
        public float widthCurve = 1.6f;

        [Header("VR")]
        public float showDistance = 0.11f;
        public float hideDistance = 0.32f;
        public float aboveHand = 0.085f;
        [Tooltip("The tip counts as touching within this distance in front of / behind the card (m at scale 1).")]
        public float touchDepth = 0.012f;

        [Header("Desktop")]
        public KeyCode toggleKey = KeyCode.Q;
        public float deskDistance = 0.42f;
        [Tooltip("Desktop and touch: size of the card in front of the eyes (1 = the VR card's size).")]
        public float deskScale = 1.2f; // 2026-12-07 the user: デスクトップのパレットを 1.2 倍くらい
        public float deskMinDistance = 0.1f;
        public float wallGap = 0.04f;
        [Tooltip("Layers that push the card closer (Default | Environment).")]
        public int blockLayers = 1 | (1 << 11);
        public float closeDistance = 1.5f;

        [Header("Touch (phones and tablets)")]
        [Tooltip("Where the colour circle sits as seen from the eye: x right, y up, z ahead (metres at scale 1).")]
        public Vector3 touchButtonOffset = new Vector3(-0.3f, 0.04f, 0.42f);

        [Header("Hint")]
        public float hintSeconds = 9f;
        public float hintDistance = 0.5f;
        public float hintDrop = 0.13f;
        public float fullHintSeconds = 4f;

        // tests only
        [System.NonSerialized] public bool testDesktop;
        [System.NonSerialized] public bool testVR;
        [System.NonSerialized] public bool testHeld; // ClientSim cannot hold a pickup: keep the picked pen as held
        [System.NonSerialized] public bool testTouch;

        private const int PartNone = -1;
        private const int PartDisc = 0;
        private const int PartValue = 1;
        private const int PartWidth = 2;
        private const int PartGlow = 3;
        private const int PartSwatch = 10;

        private DeskPen pen;
        private bool open;
        private bool openVR;
        private int part = PartNone;
        private bool deskDrag;
        private bool deskAimOnCard; // desktop: the aim is on the card (a click there picks, anywhere else draws)
        private float hue, sat, val = 1f;
        private Color32 shownColor;
        private float shownWidth = -1f;
        private float shownGlow = -1f;
        private bool hintDone;
        private bool hintOn;
        private bool hintIsFull;
        private float hintUntil;
        private MaterialPropertyBlock block;
        private bool ready;
        private bool touchToggle;
        private Vector3 eyePos;
        private Quaternion eyeRot = Quaternion.identity;

        private void Start()
        {
            Init();
        }

        private void Init()
        {
            if (ready) return;
            ready = true;
            block = new MaterialPropertyBlock();
            // out of the set, so a scaled set does not scale the card
            if (card != null)
            {
                card.SetParent(null, false);
                card.gameObject.SetActive(false);
            }
            if (hint != null)
            {
                hint.SetParent(null, false);
                hint.gameObject.SetActive(false);
            }
            if (cursor != null) cursor.gameObject.SetActive(false);
            if (touchButton != null)
            {
                touchButton.SetParent(null, false);
                touchButton.gameObject.SetActive(false);
            }
        }

        private bool Enabled()
        {
            return set != null && set.playerSettings;
        }

        // ------------------------------------------------------------------ from the pens

        /// <summary>The local player took up a pen of this set.</summary>
        public void PenPicked(DeskPen p)
        {
            Init();
            if (!Enabled()) return;
            pen = p;
            ReadPenColor();
            if (!hintDone) ShowHint();
        }

        /// <summary>The local player let go of a pen of this set.</summary>
        public void PenDropped(DeskPen p)
        {
            if (p != pen) return;
            pen = null;
            Close();
            HideHint();
        }

        /// <summary>The pen's Use went down. True: the palette took it (the pen does not draw).</summary>
        public bool TakeUseDown(DeskPen p)
        {
            if (!open || p != pen) return false;
            if (openVR) return part != PartNone;
            // 2026-12-01 the user: draw while the palette is open; a click off the card is the pen's
            if (!deskAimOnCard) return false;
            deskDrag = true;
            part = PartNone;
            return true;
        }

        public void TakeUseUp(DeskPen p)
        {
            if (p != pen) return;
            if (!openVR)
            {
                deskDrag = false;
                part = PartNone;
            }
        }

        public bool IsOpen() { return open; }

        /// <summary>The colour circle of a touch player was tapped (DeskPenTouchButton): opens or closes the card.</summary>
        public void _TouchToggle()
        {
            if (pen == null || !Enabled()) return;
            touchToggle = true;
        }

        /// <summary>A phone or tablet player (no keyboard, no VR hands).</summary>
        private bool IsTouch(VRCPlayerApi lp)
        {
            if (testTouch) return true;
            if (testDesktop || testVR || !Utilities.IsValid(lp) || lp.IsUserInVR()) return false;
            return InputManager.GetLastUsedInputMethod() == VRCInputMethod.Touch;
        }

        /// <summary>The screen camera (desktop and touch), else the head.</summary>
        private void ReadEye(VRCPlayerApi lp)
        {
            if (testEyeSet)
            {
                eyePos = testEye;
                eyeRot = testView;
                return;
            }
            VRCCameraSettings cam = VRCCameraSettings.ScreenCamera;
            if (cam != null && cam.Active)
            {
                eyePos = cam.Position;
                eyeRot = cam.Rotation;
                return;
            }
            VRCPlayerApi.TrackingData head = lp.GetTrackingData(VRCPlayerApi.TrackingDataType.Head);
            eyePos = head.position;
            eyeRot = head.rotation;
        }

        /// <summary>Touch players: keeps the colour circle on the screen while a pen of this set is held.</summary>
        public override void PostLateUpdate()
        {
            if (touchButton == null) return;
            VRCPlayerApi lp = Networking.LocalPlayer;
            bool show = pen != null && Enabled() && Utilities.IsValid(lp) && IsTouch(lp);
            if (touchButton.gameObject.activeSelf != show) touchButton.gameObject.SetActive(show);
            if (!show) return;
            ReadEye(lp);
            float s = AvatarScale(lp);
            Vector3 dir = eyeRot * (touchButtonOffset * s);
            float dist = dir.magnitude;
            if (dist < 1e-4f) return;
            dir /= dist;
            // a wall closer than the circle: bring it in front of the wall, same size on the screen
            float k = 1f;
            RaycastHit hit;
            if (Physics.Raycast(eyePos, dir, out hit, dist + wallGap * s, blockLayers, QueryTriggerInteraction.Ignore))
            {
                k = Mathf.Max(deskMinDistance * s, hit.distance - wallGap * s) / dist;
            }
            touchButton.SetPositionAndRotation(eyePos + dir * dist * k, eyeRot);
            touchButton.localScale = Vector3.one * (s * k);
        }

        // ------------------------------------------------------------------ per frame

        private void Update()
        {
            if (hintOn)
            {
                VRCPlayerApi hl = Networking.LocalPlayer;
                if (Utilities.IsValid(hl)) UpdateHint(hl, false);
            }
            if (pen == null) return;
            if (!testHeld && (!pen.IsHeld() || !Networking.IsOwner(pen.gameObject)))
            {
                PenDropped(pen);
                return;
            }
            VRCPlayerApi lp = Networking.LocalPlayer;
            if (!Utilities.IsValid(lp)) return;
            bool vr = testVR || (!testDesktop && lp.IsUserInVR());
            if (vr) UpdateVR(lp);
            else UpdateDesktop(lp);
            if (open) Refresh();
        }

        private float AvatarScale(VRCPlayerApi lp)
        {
            return Mathf.Clamp(lp.GetAvatarEyeHeightAsMeters() / 1.6f, 0.3f, 4f);
        }

        // ------------------------------------------------------------------ VR

        [System.NonSerialized] public Vector3 testHand;
        [System.NonSerialized] public Vector3 testHead;

        private void UpdateVR(VRCPlayerApi lp)
        {
            float s = AvatarScale(lp);
            int hand = pen.HeldHand(); // 1 left, 2 right
            Vector3 handPos;
            Vector3 head;
            if (testVR)
            {
                handPos = testHand;
                head = testHead;
            }
            else
            {
                bool otherLeft = hand != 1;
                if (lp.GetPickupInHand(otherLeft ? VRC_Pickup.PickupHand.Left : VRC_Pickup.PickupHand.Right) != null)
                {
                    if (open) Close();
                    return;
                }
                handPos = lp.GetTrackingData(otherLeft ? VRCPlayerApi.TrackingDataType.LeftHand : VRCPlayerApi.TrackingDataType.RightHand).position;
                head = lp.GetTrackingData(VRCPlayerApi.TrackingDataType.Head).position;
            }
            Vector3 tip = pen.GetTipPosition();
            float d = (handPos - tip).magnitude;
            if (!open)
            {
                if (d > showDistance * s) return;
                Open(true);
                card.localScale = Vector3.one * s;
                card.position = handPos + Vector3.up * aboveHand * s;
                card.rotation = Facing(card.position, head);
            }
            else if (d > hideDistance * s)
            {
                Close();
                return;
            }
            card.localScale = Vector3.one * s;
            card.position = Vector3.Lerp(card.position, handPos + Vector3.up * aboveHand * s, Mathf.Clamp01(Time.deltaTime * 18f));
            if (part == PartNone) card.rotation = Quaternion.Slerp(card.rotation, Facing(card.position, head), Mathf.Clamp01(Time.deltaTime * 6f));

            Vector3 l = card.InverseTransformPoint(tip);
            bool touching = Mathf.Abs(l.z) < touchDepth && Mathf.Abs(l.x) < halfSize.x + 0.004f && Mathf.Abs(l.y) < halfSize.y + 0.004f;
            if (!touching)
            {
                part = PartNone;
                return;
            }
            bool first = part == PartNone;
            if (first)
            {
                part = PartAt(l);
                if (part == PartNone) return;
                Tick(true);
            }
            Pick(l);
        }

        private Quaternion Facing(Vector3 at, Vector3 head)
        {
            Vector3 f = at - head;
            if (f.sqrMagnitude < 1e-6f) f = Vector3.forward;
            return Quaternion.LookRotation(f, Vector3.up);
        }

        // ------------------------------------------------------------------ desktop

        [System.NonSerialized] public bool testKey;
        [System.NonSerialized] public bool testAimTip;
        [System.NonSerialized] public bool testEyeSet;
        [System.NonSerialized] public Vector3 testEye;
        [System.NonSerialized] public Quaternion testView;

        private void UpdateDesktop(VRCPlayerApi lp)
        {
            ReadEye(lp);
            Vector3 eye = eyePos;
            Quaternion view = eyeRot;
            bool key = testKey || touchToggle || Input.GetKeyDown(toggleKey);
            testKey = false;
            touchToggle = false;
            float s = AvatarScale(lp);
            if (key)
            {
                if (open) Close();
                else OpenDesktop(eye, view, s);
            }
            if (!open) return;
            if ((eye - card.position).magnitude > closeDistance * s)
            {
                Close();
                return;
            }
            // where the aim meets the card: the centre of the screen, or the pen tip while Tab screen drawing
            // (the view stands still then and the mouse moves the tip)
            Vector3 f = view * Vector3.forward;
            if (pen.IsScreenDrawing() || testAimTip)
            {
                Vector3 toTip = pen.GetTipPosition() - eye;
                if (toTip.sqrMagnitude > 1e-6f) f = toTip.normalized;
            }
            Vector3 n = card.forward;
            float den = Vector3.Dot(f, n);
            bool onCard = false;
            Vector3 l = Vector3.zero;
            if (den > 1e-4f)
            {
                float t = Vector3.Dot(card.position - eye, n) / den;
                if (t > 0f)
                {
                    l = card.InverseTransformPoint(eye + f * t);
                    onCard = Mathf.Abs(l.x) < halfSize.x && Mathf.Abs(l.y) < halfSize.y;
                }
            }
            deskAimOnCard = onCard;
            if (cursor != null)
            {
                if (cursor.gameObject.activeSelf != onCard) cursor.gameObject.SetActive(onCard);
                if (onCard) cursor.localPosition = new Vector3(l.x, l.y, -0.0024f);
            }
            if (!deskDrag) return;
            if (part == PartNone)
            {
                if (!onCard) return;
                part = PartAt(l);
                if (part == PartNone) return;
                Tick(false);
            }
            Pick(l);
        }

        private void OpenDesktop(Vector3 eye, Quaternion view, float s)
        {
            Vector3 f = view * Vector3.forward;
            float dist = deskDistance * s;
            RaycastHit hit;
            if (Physics.Raycast(eye, f, out hit, dist + wallGap * s, blockLayers, QueryTriggerInteraction.Ignore))
            {
                dist = Mathf.Max(deskMinDistance * s, hit.distance - wallGap * s);
            }
            Open(false);
            card.localScale = Vector3.one * (deskScale * s * dist / (deskDistance * s));
            card.SetPositionAndRotation(eye + f * dist, Quaternion.LookRotation(f, view * Vector3.up));
        }

        // ------------------------------------------------------------------ open / close

        private void Open(bool vr)
        {
            open = true;
            openVR = vr;
            part = PartNone;
            deskDrag = false;
            deskAimOnCard = false;
            ReadPenColor();
            shownWidth = -1f;
            shownGlow = -1f;
            shownColor = new Color32(0, 0, 0, 0);
            card.gameObject.SetActive(true);
            if (cursor != null) cursor.gameObject.SetActive(false);
            SetTint(swatches[0], pen.inkColor);
            for (int i = 1; i < swatches.Length; i++)
            {
                if (swatches[i] != null && i - 1 < swatchColors.Length) SetTint(swatches[i], swatchColors[i - 1]);
            }
            Refresh();
            HideHint();
            hintDone = true;
        }

        private void Close()
        {
            if (!open) return;
            open = false;
            part = PartNone;
            deskDrag = false;
            deskAimOnCard = false;
            if (card != null) card.gameObject.SetActive(false);
        }

        // ------------------------------------------------------------------ picking

        /// <summary>The part of the card under a card-space point (-1 none).</summary>
        public int PartAt(Vector3 l)
        {
            Vector2 p = new Vector2(l.x, l.y);
            if ((p - discCenter).magnitude <= discRadius * 1.08f) return PartDisc;
            const float m = 0.004f;
            if (Mathf.Abs(p.x - valueCenter.x) <= valueSize.x * 0.5f + m && Mathf.Abs(p.y - valueCenter.y) <= valueSize.y * 0.5f + m) return PartValue;
            if (Mathf.Abs(p.x - widthCenter.x) <= widthSize.x * 0.5f + m && Mathf.Abs(p.y - widthCenter.y) <= widthSize.y * 0.5f + m) return PartWidth;
            if (Mathf.Abs(p.x - glowCenter.x) <= glowSize.x * 0.5f + m && Mathf.Abs(p.y - glowCenter.y) <= glowSize.y * 0.5f + m) return PartGlow;
            for (int i = 0; i < swatches.Length; i++)
            {
                Vector2 c = new Vector2(swatchX0 + swatchStep * i, swatchY);
                if ((p - c).magnitude <= swatchSize * 0.65f) return PartSwatch + i;
            }
            return PartNone;
        }

        /// <summary>Applies the locked part at a card-space point (drags stay on the part they started on).</summary>
        private void Pick(Vector3 l)
        {
            if (pen == null) return;
            if (part == PartDisc)
            {
                Vector2 d = (new Vector2(l.x, l.y) - discCenter) / discRadius;
                float r = d.magnitude;
                if (r > 0.02f)
                {
                    float h = Mathf.Atan2(d.y, d.x) / 6.2831853f;
                    hue = h < 0f ? h + 1f : h;
                }
                sat = Mathf.Clamp01(r);
                if (val < 0.06f) val = 1f; // picking a hue on a black pen: show it
                ApplyColor();
            }
            else if (part == PartValue)
            {
                val = Mathf.Clamp01((l.y - (valueCenter.y - valueSize.y * 0.5f)) / valueSize.y);
                ApplyColor();
            }
            else if (part == PartWidth)
            {
                float t = Mathf.Clamp01((l.y - (widthCenter.y - widthSize.y * 0.5f)) / widthSize.y);
                set.SetLocalWidth(minWidth + (maxWidth - minWidth) * Mathf.Pow(t, widthCurve));
            }
            else if (part == PartGlow)
            {
                // the bottom few millimetres snap to "no glow"
                float t = Mathf.Clamp01((l.y - (glowCenter.y - glowSize.y * 0.5f)) / glowSize.y);
                set.SetLocalGlow(t < 0.04f ? 0f : t);
            }
            else if (part >= PartSwatch)
            {
                int i = part - PartSwatch;
                if (i == 0) pen.ResetInkColor();
                else if (i - 1 < swatchColors.Length) pen.SetInkColor(swatchColors[i - 1]);
                ReadPenColor();
            }
        }

        private void ApplyColor()
        {
            Color c = Color.HSVToRGB(hue, sat, val);
            pen.SetInkColor((Color32)c);
        }

        private void ReadPenColor()
        {
            if (pen == null) return;
            Color c = pen.CurrentColor();
            float h, s, v;
            Color.RGBToHSV(c, out h, out s, out v);
            // keep the hue of a grey (black / white pens) so the disc marker does not jump
            if (s > 0.01f) hue = h;
            sat = s;
            val = v;
        }

        private void Tick(bool vr)
        {
            if (tickSource != null)
            {
                tickSource.pitch = Random.Range(1.05f, 1.15f);
                tickSource.PlayOneShot(tickSource.clip, 0.5f);
            }
            if (!vr || testVR) return;
            VRCPlayerApi lp = Networking.LocalPlayer;
            if (Utilities.IsValid(lp))
            {
                lp.PlayHapticEventInHand(pen.HeldHand() == 1 ? VRC_Pickup.PickupHand.Left : VRC_Pickup.PickupHand.Right, 0.03f, 0.35f, 220f);
            }
        }

        // ------------------------------------------------------------------ looks

        private void SetTint(Renderer r, Color c)
        {
            if (r == null) return;
            block.Clear();
            block.SetColor("_Color", c);
            r.SetPropertyBlock(block);
        }

        private void Refresh()
        {
            if (pen == null) return;
            Color32 c = pen.CurrentColor();
            float w = set.LocalWidth();
            bool colorChanged = c.r != shownColor.r || c.g != shownColor.g || c.b != shownColor.b || shownColor.a == 0;
            if (colorChanged)
            {
                shownColor = new Color32(c.r, c.g, c.b, 255);
                SetTint(disc, new Color(val, val, val, 1f));
                SetTint(valueBar, Color.HSVToRGB(hue, sat, 1f));
                SetTint(preview, c);
                SetTint(glowBar, c);
                if (discMarker != null)
                {
                    float a = hue * 6.2831853f;
                    discMarker.localPosition = new Vector3(discCenter.x + Mathf.Cos(a) * sat * discRadius, discCenter.y + Mathf.Sin(a) * sat * discRadius, -0.0018f);
                }
                if (valueMarker != null)
                {
                    valueMarker.localPosition = new Vector3(valueCenter.x, valueCenter.y - valueSize.y * 0.5f + val * valueSize.y, -0.0018f);
                }
            }
            if (w != shownWidth)
            {
                shownWidth = w;
                float t = Mathf.Pow(Mathf.Clamp01((w - minWidth) / (maxWidth - minWidth)), 1f / widthCurve);
                if (widthMarker != null) widthMarker.localPosition = new Vector3(widthCenter.x, widthCenter.y - widthSize.y * 0.5f + t * widthSize.y, -0.0018f);
            }
            float g = set.LocalGlow();
            if (g != shownGlow)
            {
                shownGlow = g;
                if (glowMarker != null) glowMarker.localPosition = new Vector3(glowCenter.x, glowCenter.y - glowSize.y * 0.5f + g * glowSize.y, -0.0018f);
            }
        }

        // ------------------------------------------------------------------ hint

        private void ShowHint()
        {
            if (hint == null) return;
            hintOn = true;
            hintIsFull = false;
            hintUntil = Time.time + hintSeconds;
            hint.gameObject.SetActive(true);
            VRCPlayerApi lp = Networking.LocalPlayer;
            bool vr = testVR || (!testDesktop && Utilities.IsValid(lp) && lp.IsUserInVR());
            bool touch = !vr && IsTouch(lp);
            if (hintVR != null) hintVR.SetActive(vr);
            if (hintDesktop != null) hintDesktop.SetActive(!vr && !touch);
            if (hintTouch != null) hintTouch.SetActive(touch);
            if (hintFull != null) hintFull.SetActive(false);
            if (Utilities.IsValid(lp)) PlaceHint(lp, 1f);
        }

        /// <summary>The local holder's pen is full: a short card says so (shown even when playerSettings is off).</summary>
        public void ShowFull()
        {
            Init();
            if (hint == null || hintFull == null) return;
            hintOn = true;
            hintIsFull = true;
            hintUntil = Time.time + fullHintSeconds;
            hint.gameObject.SetActive(true);
            if (hintVR != null) hintVR.SetActive(false);
            if (hintDesktop != null) hintDesktop.SetActive(false);
            if (hintTouch != null) hintTouch.SetActive(false);
            hintFull.SetActive(true);
            VRCPlayerApi lp = Networking.LocalPlayer;
            if (Utilities.IsValid(lp)) PlaceHint(lp, 1f);
        }

        public bool IsFullShown() { return hintOn && hintIsFull; }

        private void HideHint()
        {
            if (!hintOn) return;
            hintOn = false;
            if (hint != null) hint.gameObject.SetActive(false);
        }

        private void UpdateHint(VRCPlayerApi lp, bool vr)
        {
            if (Time.time > hintUntil)
            {
                HideHint();
                if (!hintIsFull) hintDone = true;
                return;
            }
            PlaceHint(lp, Mathf.Clamp01(Time.deltaTime * 3f));
        }

        /// <summary>Lazily follows the head: in front, a little below the eye line, facing the eyes.</summary>
        private void PlaceHint(VRCPlayerApi lp, float k)
        {
            VRCPlayerApi.TrackingData head = lp.GetTrackingData(VRCPlayerApi.TrackingDataType.Head);
            float s = AvatarScale(lp);
            Vector3 f = head.rotation * Vector3.forward;
            f.y = 0f;
            if (f.sqrMagnitude < 1e-4f) f = Vector3.forward;
            f = f.normalized;
            Vector3 target = head.position + f * hintDistance * s - Vector3.up * hintDrop * s;
            hint.localScale = Vector3.one * s;
            hint.position = Vector3.Lerp(hint.position, target, k);
            Vector3 look = hint.position - head.position;
            if (look.sqrMagnitude > 1e-6f) hint.rotation = Quaternion.LookRotation(look, Vector3.up);
        }
    }
}
