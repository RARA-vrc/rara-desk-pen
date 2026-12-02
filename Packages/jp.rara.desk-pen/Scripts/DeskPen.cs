using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.SDK3.Components;
using VRC.SDK3.Rendering;

namespace RARA.DeskPen
{
    /// <summary>
    /// One pen of a desk pen set. Sits on the same GameObject as VRCPickup, VRCObjectSync and a kinematic Rigidbody;
    /// its lines live in a DeskPenLedger on a separate GameObject (manual sync cannot share one with VRCObjectSync).
    ///
    /// Controls:
    ///   Use (trigger / left click)          draw. The line follows the tip at once; points are kept every few
    ///                                        millimetres (closer in curves) and the line is sent on release.
    ///   double click (2nd press within      eraser; keep holding the 2nd press to erase at once. Double click again
    ///   0.2 s at the same spot)              for the pen. Letting go of the pen also gives the pen back.
    ///   eraser + Use held                    erases every line of this set the tip touches, anyone's.
    ///   Backspace (desktop, pen held)        undo: your newest line of this set.
    ///   Tab held (desktop, pen held)         draw on a sheet in front of the eyes with the mouse.
    ///   scroll wheel (desktop, pen held)     tilt the pen toward / away from the view (2026-12-01 the user: no Alt
    ///                                        needed). Local to the holder, reset when let go; with Alt held VRChat's
    ///                                        own turning runs instead.
    /// Synced on this behaviour (continuous like VRCObjectSync): the mode, so everyone sees the eraser and hears the
    /// right sounds, and the colour (netColor, alpha 0 = the pen's own inkColor), so everyone sees it on the band.
    /// The holder can change the colour on the set's palette (DeskPenPalette); the return button gives the pen its own
    /// colour back. The width is the holder's own width for the set (DeskPenSet.LocalWidth).
    /// </summary>
    [UdonBehaviourSyncMode(BehaviourSyncMode.Continuous)]
    public class DeskPen : UdonSharpBehaviour
    {
        public const int ModePen = 0;
        public const int ModeDrawing = 1;
        public const int ModeEraser = 2;
        public const int ModeErasing = 3;

        [Header("Links (set by the editor builder)")]
        public DeskPenSet set;
        public DeskPenLedger ledger;
        public Transform homeSlot;
        [Tooltip("Child that bobs while the pen floats. Only this child moves; the synced object stays put.")]
        public Transform visual;
        [Tooltip("The pen tip, in the Visual child's space.")]
        public Vector3 tipLocal = new Vector3(0f, 0.07f, 0f);
        public DeskPenAudio penAudio;
        [Tooltip("Small sphere shown at the tip while the pen is an eraser (seen by everyone).")]
        public Transform eraserMarker;
        [Tooltip("Plays at the slot when the pen flies home by itself.")]
        public AudioSource returnSource;
        [Tooltip("Renderer of the coloured band and the index of its material (shows the pen's current colour).")]
        public Renderer bandRenderer;
        public int bandIndex;

        [Header("Ink")]
        [Tooltip("Colour of this pen's lines (sRGB).")]
        public Color32 inkColor = new Color32(20, 20, 22, 255);

        [Header("Drawing")]
        [Tooltip("Points are kept at least this far apart (m).")]
        public float minSpacing = 0.0015f;
        [Tooltip("On a straight run a point is kept every this many metres.")]
        public float maxSpacing = 0.008f;
        [Tooltip("A point is kept early when the line turns by more than this (degrees).")]
        public float turnAngle = 8f;
        [Range(0f, 0.9f)] public float smoothing = 0.25f;

        [Header("Eraser")]
        public float doubleClickTime = 0.2f;
        public float doubleClickDistanceVR = 0.01f;
        public float doubleClickDistanceDesktop = 0.003f;
        [Tooltip("Radius of the eraser around the tip (m), plus each line's own half width.")]
        public float eraserRadius = 0.02f;
        public float eraseInterval = 0.05f;

        [Header("Desktop screen drawing (Tab held)")]
        public float screenSensitivity = 0.012f;
        public float screenNear = 0.3f;
        public float screenFar = 1.2f;

        [Header("Desktop turning (scroll wheel)")]
        [Tooltip("Degrees the held pen tilts per scroll notch (desktop). 0 = off.")]
        public float scrollTurnDegrees = 10f;

        [Header("Floating")]
        public float bobAmplitude = 0.006f;
        public float bobPeriod = 4f;

        [Header("Respawn")]
        [Tooltip("Layers that count as walls and floors: a let-go pen stuck in them flies home.")]
        public int environmentLayers = (1 << 0) | (1 << 11);
        public float stuckProbeRadius = 0.006f;
        [Tooltip("Length of the pen from its origin to the back end (m), along -up.")]
        public float backLength = 0.07f;

        [UdonSynced] private byte netMode;
        [UdonSynced] private Color32 netColor;

        private VRCPickup pickup;
        private VRCObjectSync objectSync;
        private int mode;
        private Vector3[] pts;
        private int count;
        private int segLimit = DeskPenLedger.MaxPoints; // points the line piece being drawn may take (room left)
        private bool continued;
        private int strokeStartMs;
        private int widthByte;
        private Color32 inkNow;
        private Vector3 smoothTip;
        private float lastDownTime = -10f;
        private Vector3 lastDownPos;
        private float lastCommitTime = -10f;
        private bool lastCommitKept;
        private int lastCommitKey;
        private float nextEraseTime;
        private float nextCheck;
        private Vector3 visualBase;
        private Quaternion visualBaseRot = Quaternion.identity;
        private Quaternion turn = Quaternion.identity;
        private float bobPhase;
        private float bobWeight = 1f;
        private float bobY;
        private bool markerShown;
        private Color32 bandShown;
        private float bandGlowShown;
        private const float BandGlow = 2f; // band emission = linear colour * glow * this
        private bool bandSet;
        private MaterialPropertyBlock bandBlock;
        private bool ready;

        private void Start()
        {
            Init();
        }

        private void Init()
        {
            if (ready) return;
            ready = true;
            pickup = (VRCPickup)GetComponent(typeof(VRCPickup));
            objectSync = (VRCObjectSync)GetComponent(typeof(VRCObjectSync));
            pts = new Vector3[DeskPenLedger.MaxPoints + 1];
            if (visual != null)
            {
                visualBase = visual.localPosition;
                visualBaseRot = visual.localRotation;
            }
            bobPhase = Random.Range(0f, 6.2831853f);
            if (eraserMarker != null) eraserMarker.gameObject.SetActive(false);
            bandBlock = new MaterialPropertyBlock();
            ApplyBand();
        }

        // ------------------------------------------------------------------ colour

        /// <summary>The colour the next line of this pen gets (and its band shows).</summary>
        public Color32 CurrentColor()
        {
            Color32 c = netColor;
            if (c.a == 0) return inkColor;
            c.a = 255;
            return c;
        }

        /// <summary>The holder picks a colour (palette). Synced with the pen.</summary>
        public void SetInkColor(Color32 c)
        {
            if (!Networking.IsOwner(gameObject)) return;
            c.a = 255;
            netColor = c;
            ApplyBand();
        }

        /// <summary>Back to the pen's own colour (inkColor).</summary>
        public void ResetInkColor()
        {
            if (!Networking.IsOwner(gameObject)) return;
            netColor = new Color32(0, 0, 0, 0);
            ApplyBand();
        }

        public override void OnDeserialization()
        {
            ApplyBand();
        }

        /// <summary>Shows the pen's colour on its band, glowing as much as this player's lines of the set
        /// (2026-12-02 the user: does the band follow colour and glow?). Local only, like the glow itself.</summary>
        public void ApplyBand()
        {
            if (bandRenderer == null || bandBlock == null) return;
            Color32 c = CurrentColor();
            float g = set != null ? set.LocalGlow() : 0f;
            if (bandSet && c.r == bandShown.r && c.g == bandShown.g && c.b == bandShown.b && g == bandGlowShown) return;
            bandSet = true;
            bandShown = c;
            bandGlowShown = g;
            bandRenderer.GetPropertyBlock(bandBlock, bandIndex);
            bandBlock.SetColor("_Color", c);
            Color lc = ((Color)c).linear * (g * BandGlow);
            bandBlock.SetVector("_EmissionColor", new Vector4(lc.r, lc.g, lc.b, 1f));
            bandRenderer.SetPropertyBlock(bandBlock, bandIndex);
        }

        /// <summary>The hand holding this pen: 1 left, 2 right, 0 none.</summary>
        public int HeldHand()
        {
            if (!ready) Init();
            if (pickup == null || !pickup.IsHeld) return 0;
            return pickup.currentHand == VRC_Pickup.PickupHand.Left ? 1 : 2;
        }

        // ------------------------------------------------------------------ state

        /// <summary>Current mode: the holder's own state, or the synced state for everyone else.</summary>
        public int GetMode()
        {
            return Networking.IsOwner(gameObject) ? mode : netMode;
        }

        public bool IsDrawingNow() { return GetMode() == ModeDrawing; }

        public bool IsEraserNow()
        {
            int m = GetMode();
            return m == ModeEraser || m == ModeErasing;
        }

        public bool IsErasingNow() { return GetMode() == ModeErasing; }

        public Vector3 GetTipPosition() { return TipPosition(); }

        public bool IsHeld()
        {
            if (!ready) Init();
            return pickup != null && pickup.IsHeld;
        }

        private float HolderScale()
        {
            if (pickup == null) return 1f;
            VRCPlayerApi h = pickup.currentPlayer;
            if (!Utilities.IsValid(h)) return 1f;
            return Mathf.Clamp(h.GetAvatarEyeHeightAsMeters() / 1.6f, 0.5f, 3f);
        }

        private void SetMode(int m)
        {
            mode = m;
            netMode = (byte)m;
        }

        // ------------------------------------------------------------------ pickup events

        public override void OnPickup()
        {
            Init();
            ledger.TakeOwnershipForWriting();
            SetMode(ModePen);
            if (set.palette != null) set.palette.PenPicked(this);
        }

        public override void OnDrop()
        {
            if (mode == ModeDrawing) EndStroke();
            SetMode(ModePen);
            if (set.palette != null) set.palette.PenDropped(this);
        }

        public override void OnPickupUseDown()
        {
            Init();
            // the palette is open and takes the press (desktop click / VR tip on the card): no line
            if (set.palette != null && set.palette.TakeUseDown(this)) return;
            float now = Time.time;
            VRCPlayerApi lp = Networking.LocalPlayer;
            float limit = Utilities.IsValid(lp) && lp.IsUserInVR() ? doubleClickDistanceVR : doubleClickDistanceDesktop;
            bool doubleClick = now - lastDownTime < doubleClickTime && (transform.position - lastDownPos).sqrMagnitude < limit * limit;
            lastDownTime = doubleClick ? -10f : now;
            lastDownPos = transform.position;

            if (doubleClick)
            {
                if (mode == ModePen)
                {
                    // the first press left a dot: take it back, then erase while this press is held
                    if (now - lastCommitTime < doubleClickTime + 0.15f && lastCommitKept)
                    {
                        ledger.RequestErase(lastCommitKey);
                        lastCommitKept = false;
                    }
                    SetMode(ModeErasing);
                    nextEraseTime = 0f;
                    return;
                }
                if (mode == ModeEraser || mode == ModeErasing)
                {
                    SetMode(ModePen);
                    return;
                }
            }
            if (mode == ModeEraser)
            {
                SetMode(ModeErasing);
                nextEraseTime = 0f;
                return;
            }
            if (mode == ModePen) BeginStroke();
        }

        public override void OnPickupUseUp()
        {
            if (set.palette != null) set.palette.TakeUseUp(this);
            if (mode == ModeDrawing) EndStroke();
            else if (mode == ModeErasing) SetMode(ModeEraser);
        }

        public override void OnOwnershipTransferred(VRCPlayerApi player)
        {
            if (player != null && player.isLocal && mode != ModeDrawing) SetMode(ModePen);
        }

        // ------------------------------------------------------------------ per frame

        private void Update()
        {
            if (!ready) Init();
            bool held = pickup != null && pickup.IsHeld;

            UpdateDesktopTurn(held || testHeld);

            if (visual != null)
            {
                bobWeight = Mathf.MoveTowards(bobWeight, held ? 0f : 1f, Time.deltaTime * 1.5f);
                float y = bobAmplitude * bobWeight * Mathf.Sin(Time.time * (6.2831853f / bobPeriod) + bobPhase);
                bobY = y;
                // the scroll turn swings the visual about the pen's own origin (identity unless turned)
                visual.localRotation = turn * visualBaseRot;
                visual.localPosition = turn * visualBase;
                visual.position += Vector3.up * y;
            }

            UpdateScreenDrawing(held);

            if (mode == ModeDrawing) SampleTip();
            else if (mode == ModeErasing && Time.time >= nextEraseTime)
            {
                nextEraseTime = Time.time + eraseInterval;
                EraseHere();
            }

            UpdateMarker();

            if (held && Input.GetKeyDown(KeyCode.Backspace) && Networking.IsOwner(gameObject))
            {
                VRCPlayerApi holder = pickup.currentPlayer;
                if (holder != null && holder.isLocal && !holder.IsUserInVR()) set._UndoLocal();
            }

            if (Time.time >= nextCheck)
            {
                nextCheck = Time.time + 0.25f;
                CheckReturn(held);
            }
        }

        // ------------------------------------------------------------------ desktop turning (scroll wheel)

        [System.NonSerialized] public float testScroll;

        private void UpdateDesktopTurn(bool held)
        {
            if (!held)
            {
                turn = Quaternion.identity;
                testScroll = 0f;
                return;
            }
            float d = testScroll;
            testScroll = 0f;
            VRCPlayerApi lp = Networking.LocalPlayer;
            if (!Utilities.IsValid(lp)) return;
            if (d == 0f)
            {
                if (scrollTurnDegrees == 0f || lp.IsUserInVR()) return;
                VRCPlayerApi holder = pickup.currentPlayer;
                if (!Utilities.IsValid(holder) || !holder.isLocal) return;
                if (Input.GetKey(KeyCode.LeftAlt) || Input.GetKey(KeyCode.RightAlt)) return; // VRChat turns it then
                d = Input.GetAxis("Mouse ScrollWheel"); // 0.1 per notch; trackpads give smaller steps
                if (d == 0f) return;
            }
            Quaternion view;
            VRCCameraSettings cam = VRCCameraSettings.ScreenCamera;
            if (cam != null && cam.Active) view = cam.Rotation;
            else view = lp.GetTrackingData(VRCPlayerApi.TrackingDataType.Head).rotation;
            // about the view's right axis: scrolling up lifts the tip away from the eyes
            Vector3 axis = transform.InverseTransformDirection(view * Vector3.right);
            turn = Quaternion.AngleAxis(-d * 10f * scrollTurnDegrees, axis) * turn;
        }

        // ------------------------------------------------------------------ desktop screen drawing (Tab)

        private bool screenMode;
        [System.NonSerialized] public bool testScreenKey;
        [System.NonSerialized] public bool testHeld;
        [System.NonSerialized] public Vector2 testMouse;
        private Vector2 screenUv;
        private Vector2 screenHalf;
        private float screenDist;

        private void UpdateScreenDrawing(bool held)
        {
            bool want = false;
            VRCPlayerApi lp = Networking.LocalPlayer;
            if (testScreenKey && testHeld) want = Utilities.IsValid(lp);
            else if (held && Utilities.IsValid(lp) && !lp.IsUserInVR() && Input.GetKey(KeyCode.Tab))
            {
                VRCPlayerApi holder = pickup.currentPlayer;
                want = Utilities.IsValid(holder) && holder.isLocal;
            }
            if (!want)
            {
                if (screenMode) ExitScreenDrawing();
                return;
            }
            Vector3 eye;
            Quaternion view;
            VRCCameraSettings cam = VRCCameraSettings.ScreenCamera;
            if (cam != null && cam.Active)
            {
                eye = cam.Position;
                view = cam.Rotation;
            }
            else
            {
                VRCPlayerApi.TrackingData head = lp.GetTrackingData(VRCPlayerApi.TrackingDataType.Head);
                eye = head.position;
                view = head.rotation;
            }
            if (!screenMode) EnterScreenDrawing(eye, view, cam);
            float mx = Input.GetAxis("Mouse X") + testMouse.x;
            float my = Input.GetAxis("Mouse Y") + testMouse.y;
            testMouse = Vector2.zero;
            screenUv.x = Mathf.Clamp(screenUv.x + mx * screenSensitivity, -screenHalf.x, screenHalf.x);
            screenUv.y = Mathf.Clamp(screenUv.y + my * screenSensitivity, -screenHalf.y, screenHalf.y);
            Vector3 target = eye + view * new Vector3(screenUv.x * screenDist, screenUv.y * screenDist, screenDist);
            if (visual != null) visual.position += target - TipPosition();
        }

        private void EnterScreenDrawing(Vector3 eye, Quaternion view, VRCCameraSettings cam)
        {
            screenMode = true;
            float tanY = 0.5774f, aspect = 16f / 9f;
            if (cam != null && cam.Active && cam.FieldOfView > 1f)
            {
                tanY = Mathf.Tan(cam.FieldOfView * 0.5f * Mathf.Deg2Rad);
                if (cam.Aspect > 0.2f) aspect = cam.Aspect;
            }
            screenHalf = new Vector2(tanY * aspect * 0.96f, tanY * 0.96f);
            Vector3 l = Quaternion.Inverse(view) * (TipPosition() - eye);
            float scale = HolderScale();
            screenDist = Mathf.Clamp(l.z, screenNear * scale, screenFar * scale);
            screenUv = l.z > 0.05f ? new Vector2(l.x / l.z, l.y / l.z) : Vector2.zero;
            screenUv.x = Mathf.Clamp(screenUv.x, -screenHalf.x, screenHalf.x);
            screenUv.y = Mathf.Clamp(screenUv.y, -screenHalf.y, screenHalf.y);
        }

        private void ExitScreenDrawing()
        {
            screenMode = false;
            if (mode == ModeDrawing) EndStroke();
        }

        public bool IsScreenDrawing() { return screenMode; }

        private Vector3 TipPosition()
        {
            if (visual != null) return visual.TransformPoint(tipLocal);
            return transform.position;
        }

        // ------------------------------------------------------------------ drawing

        private void BeginStroke()
        {
            // 2026-12-01 the user: drawn lines must stay. A full set does not draw (and never drops old lines).
            int room = ledger.RoomForLine();
            if (room < 2)
            {
                PenFull();
                return;
            }
            segLimit = room;
            SetMode(ModeDrawing);
            continued = false;
            widthByte = Mathf.Clamp(Mathf.RoundToInt(set.LocalWidth() / DeskPenLedger.WidthStep), 1, 255);
            smoothTip = TipPosition();
            StartSegment(set.ToLocal(smoothTip));
        }

        private void StartSegment(Vector3 first)
        {
            count = 0;
            strokeStartMs = Networking.GetServerTimeInMilliseconds();
            inkNow = CurrentColor();
            inkNow.a = (byte)Mathf.RoundToInt(set.LocalGlow() * 255f); // the glow rides in the alpha
            ledger.LiveBegin(widthByte, inkNow);
            AddPoint(first);
        }

        private void SampleTip()
        {
            smoothTip = Vector3.Lerp(TipPosition(), smoothTip, smoothing);
            Vector3 p = set.ToLocal(smoothTip);
            Vector3 last = pts[count - 1];
            float d2 = (p - last).sqrMagnitude;
            bool keep = d2 >= maxSpacing * maxSpacing;
            if (!keep && d2 >= minSpacing * minSpacing && count >= 2)
            {
                // a turn: keep the point early so corners stay sharp
                Vector3 a = last - pts[count - 2];
                Vector3 b = p - last;
                keep = Vector3.Angle(a, b) > turnAngle;
            }
            if (!keep)
            {
                ledger.LiveTail(p);
                return;
            }
            AddPoint(p);
            if (count >= segLimit)
            {
                // a long line goes on as a new segment from the same point, as long as the pen has room
                Commit();
                int room = ledger.RoomForLine();
                if (room < 2)
                {
                    SetMode(ModePen);
                    ledger.LiveEnd();
                    PenFull();
                    return;
                }
                segLimit = room;
                continued = true;
                StartSegment(p);
            }
        }

        private void AddPoint(Vector3 p)
        {
            pts[count] = p;
            count++;
            ledger.LiveAppend(p);
        }

        private void EndStroke()
        {
            SetMode(ModePen);
            Vector3 p = set.ToLocal(smoothTip);
            if (count >= 1 && count < segLimit && (p - pts[count - 1]).sqrMagnitude > minSpacing * minSpacing * 0.25f) AddPoint(p);
            // a single tap leaves a dot
            if (count == 1) AddPoint(pts[0] + Vector3.up * DeskPenSet.QuantStep * 2f);
            Commit();
            ledger.LiveEnd();
        }

        /// <summary>This pen has no room left: tell the holder (card + a buzz in VR). Nothing is erased.</summary>
        private void PenFull()
        {
            if (set.palette != null) set.palette.ShowFull();
            VRCPlayerApi lp = Networking.LocalPlayer;
            int hand = HeldHand();
            if (Utilities.IsValid(lp) && lp.IsUserInVR() && hand != 0)
                lp.PlayHapticEventInHand(hand == 1 ? VRC_Pickup.PickupHand.Left : VRC_Pickup.PickupHand.Right, 0.15f, 0.6f, 150f);
        }

        private void Commit()
        {
            if (count < 2) return;
            if (!ledger.CommitStroke(pts, count, strokeStartMs, continued ? DeskPenLedger.FlagContinues : 0, widthByte, inkNow)) return;
            set.RecordStroke(ledger, strokeStartMs, continued);
            lastCommitTime = Time.time;
            lastCommitKept = true;
            lastCommitKey = strokeStartMs;
        }

        // ------------------------------------------------------------------ erasing

        private void EraseHere()
        {
            int hits = set.EraseAt(TipPosition(), eraserRadius);
            if (hits > 0 && penAudio != null) penAudio.PlayErase();
        }

        private void UpdateMarker()
        {
            if (eraserMarker == null) return;
            bool show = IsEraserNow();
            if (show != markerShown)
            {
                markerShown = show;
                eraserMarker.gameObject.SetActive(show);
            }
            if (show) eraserMarker.position = TipPosition();
        }

        // ------------------------------------------------------------------ returning to the slot

        /// <summary>
        /// A let-go pen stays floating where it was released. The owner sends it home when it is farther than the
        /// set's maxDistance from its slot or stuck in a wall, the floor or a prop.
        /// </summary>
        private void CheckReturn(bool held)
        {
            if (held || homeSlot == null || set == null) return;
            if (!Networking.IsOwner(gameObject)) return;
            if ((transform.position - homeSlot.position).sqrMagnitude < 0.0004f) return;
            if (IsLost())
            {
                ReturnHome();
                SendCustomNetworkEvent(VRC.Udon.Common.Interfaces.NetworkEventTarget.All, nameof(PlayReturnSound));
            }
        }

        public void PlayReturnSound()
        {
            if (returnSource == null || returnSource.clip == null) return;
            returnSource.pitch = Random.Range(0.96f, 1.04f);
            returnSource.PlayOneShot(returnSource.clip);
        }

        /// <summary>True when the let-go pen is too far from its slot or inside walls / props.</summary>
        public bool IsLost()
        {
            if ((transform.position - homeSlot.position).sqrMagnitude > set.maxDistance * set.maxDistance) return true;
            Vector3 tip = TipPosition() - Vector3.up * bobY;
            Vector3 back = transform.position - transform.up * backLength;
            QueryTriggerInteraction q = QueryTriggerInteraction.Ignore;
            if (Physics.CheckSphere(tip, stuckProbeRadius, environmentLayers, q)) return true;
            if (Physics.CheckSphere(back, stuckProbeRadius, environmentLayers, q)) return true;
            return Physics.Linecast(back, tip, environmentLayers, q) || Physics.Linecast(tip, back, environmentLayers, q);
        }

        /// <summary>The set's return button: back to the slot if nobody holds it.</summary>
        public void ReturnIfFree()
        {
            if (IsHeld()) return;
            ReturnHome();
        }

        private void ReturnHome()
        {
            if (mode == ModeDrawing) EndStroke();
            if (!Networking.IsOwner(gameObject)) Networking.SetOwner(Networking.LocalPlayer, gameObject);
            SetMode(ModePen);
            ResetInkColor();
            if (objectSync != null)
            {
                objectSync.FlagDiscontinuity();
                objectSync.TeleportTo(homeSlot);
            }
            else
            {
                transform.SetPositionAndRotation(homeSlot.position, homeSlot.rotation);
            }
        }
    }
}
