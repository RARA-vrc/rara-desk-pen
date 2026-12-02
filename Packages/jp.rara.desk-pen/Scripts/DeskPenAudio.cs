using UdonSharp;
using UnityEngine;
using VRC.SDKBase;

namespace RARA.DeskPen
{
    /// <summary>
    /// Drawing sound of one pen (a dry pen on paper, Source~/pen_audio.py; 2026-12-01 the user: さらさら, a little quieter), heard by everyone. Sits on a child of the brush (at the bristle tip) with
    /// two AudioSources: a looping "glide" bed and a one-shot source.
    /// - touch one-shot when drawing starts, lift one-shot when it ends (synced through InkBrush's drawing bit);
    /// - the glide loop follows the tip speed: silent when the tip rests, louder and a little higher when it moves
    ///   fast, optionally darker (low-pass) when slow, like a wet brush or a breath of light.
    /// - eraser: the same loop, quieter, lower and darker, while the eraser is pressed; a soft lift sound at a
    ///   low pitch for each stroke erased (local), and a tiny high tick when the brush turns pen <-> eraser.
    /// The loop is paused whenever it is inaudible, and brushes far from the listener are skipped.
    /// Local only, nothing synced here.
    /// </summary>
    [UdonBehaviourSyncMode(BehaviourSyncMode.None)]
    public class DeskPenAudio : UdonSharpBehaviour
    {
        public DeskPen brush;
        public AudioSource loopSource;
        public AudioSource shotSource;
        [Tooltip("Optional: on the loop source's GameObject.")]
        public AudioLowPassFilter lowPass;
        public AudioClip[] touchClips;
        public AudioClip[] liftClips;

        [Header("Glide loop")]
        public float loopVolume = 0.29f;
        [Tooltip("Tip speed (m/s) below which the glide is silent.")]
        public float minSpeed = 0.03f;
        [Tooltip("Tip speed (m/s) at which the glide reaches full volume and top pitch.")]
        public float fullSpeed = 1.2f;
        public float pitchMin = 0.92f;
        public float pitchMax = 1.14f;
        public float cutoffSlow = 4500f;
        public float cutoffFast = 14000f;
        public float attack = 0.06f;
        public float release = 0.18f;

        [Header("One-shots")]
        public float touchVolume = 0.6f;
        public float liftVolume = 0.4f;
        public float pitchJitter = 0.06f;

        [Header("Eraser")]
        [Tooltip("Loop volume while erasing, relative to drawing.")]
        public float eraseLoopScale = 0.45f;
        [Tooltip("Loop pitch while erasing, relative to drawing.")]
        public float erasePitchScale = 0.7f;
        public float eraseCutoff = 3000f;
        public float eraseHitVolume = 0.45f;
        public float eraseHitPitch = 0.72f;
        public float toggleVolume = 0.35f;
        public float togglePitch = 1.6f;
        [Tooltip("Minimum seconds between two erase hit sounds.")]
        public float eraseHitGap = 0.09f;

        [Header("Culling")]
        public float audibleDistance = 14f;

        private bool wasDrawing;
        private bool wasEraser;
        private float lastEraseHit = -10f;
        private Vector3 lastTip;
        private float speed;
        private float level;
        private int lastTouch = -1;
        private int lastLift = -1;
        private float nextDistanceCheck;
        private bool near = true;
        private bool ready;

        private void Start()
        {
            if (loopSource != null)
            {
                loopSource.loop = true;
                loopSource.volume = 0f;
                loopSource.playOnAwake = false;
            }
            lastTip = brush.GetTipPosition();
            ready = true;
        }

        private void Update()
        {
            if (!ready) return;

            if (Time.time >= nextDistanceCheck)
            {
                nextDistanceCheck = Time.time + 0.5f;
                VRCPlayerApi me = Networking.LocalPlayer;
                near = me == null || (me.GetPosition() - transform.position).sqrMagnitude < audibleDistance * audibleDistance;
            }

            int mode = brush.GetMode();
            bool drawingNow = mode == DeskPen.ModeDrawing;
            bool erasingNow = mode == DeskPen.ModeErasing;
            bool eraserNow = mode == DeskPen.ModeEraser || mode == DeskPen.ModeErasing;
            if (drawingNow != wasDrawing)
            {
                wasDrawing = drawingNow;
                if (near)
                {
                    if (drawingNow) lastTouch = PlayShot(touchClips, lastTouch, touchVolume, 1f);
                    else lastLift = PlayShot(liftClips, lastLift, liftVolume, 1f);
                }
            }
            if (eraserNow != wasEraser)
            {
                wasEraser = eraserNow;
                if (near) lastTouch = PlayShot(touchClips, lastTouch, toggleVolume, togglePitch);
            }

            // tip speed, smoothed over about 0.08 s
            Vector3 tip = brush.GetTipPosition();
            float dt = Mathf.Max(Time.deltaTime, 1e-4f);
            float raw = Vector3.Distance(tip, lastTip) / dt;
            lastTip = tip;
            if (raw > 20f) raw = 0f; // teleports / respawns are not strokes
            speed = Mathf.Lerp(speed, raw, 1f - Mathf.Exp(-dt / 0.08f));

            float drive = (drawingNow || erasingNow) && near ? Mathf.Clamp01((speed - minSpeed) / Mathf.Max(fullSpeed - minSpeed, 1e-3f)) : 0f;
            float target = drive > 0f ? Mathf.Sqrt(drive) : 0f;
            float tau = target > level ? attack : release;
            level = Mathf.Lerp(level, target, 1f - Mathf.Exp(-dt / Mathf.Max(tau, 1e-3f)));
            if (level < 0.002f && target == 0f) level = 0f;

            if (loopSource == null) return;
            if (level > 0f)
            {
                if (!loopSource.isPlaying)
                {
                    // start somewhere random so several brushes never phase together
                    if (loopSource.clip != null) loopSource.time = Random.Range(0f, loopSource.clip.length * 0.9f);
                    loopSource.Play();
                }
                float vol = loopVolume * level;
                float pitch = Mathf.Lerp(pitchMin, pitchMax, drive);
                float cutoff = Mathf.Lerp(cutoffSlow, cutoffFast, drive);
                if (erasingNow)
                {
                    vol *= eraseLoopScale;
                    pitch *= erasePitchScale;
                    cutoff = Mathf.Min(cutoff, eraseCutoff);
                }
                loopSource.volume = vol;
                loopSource.pitch = pitch;
                if (lowPass != null) lowPass.cutoffFrequency = cutoff;
            }
            else if (loopSource.isPlaying)
            {
                loopSource.volume = 0f;
                loopSource.Pause();
            }
        }

        /// <summary>Local eraser hit (called by InkBrush when strokes were erased).</summary>
        public void PlayErase()
        {
            if (!ready || !near || Time.time - lastEraseHit < eraseHitGap) return;
            lastEraseHit = Time.time;
            lastLift = PlayShot(liftClips, lastLift, eraseHitVolume, eraseHitPitch);
        }

        private int PlayShot(AudioClip[] clips, int last, float volume, float pitch)
        {
            if (shotSource == null || clips == null || clips.Length == 0) return last;
            int i = Random.Range(0, clips.Length);
            if (clips.Length > 1 && i == last) i = (i + 1) % clips.Length;
            if (clips[i] == null) return last;
            shotSource.pitch = pitch * (1f + Random.Range(-pitchJitter, pitchJitter));
            shotSource.PlayOneShot(clips[i], volume * Random.Range(0.85f, 1f));
            return i;
        }
    }
}
