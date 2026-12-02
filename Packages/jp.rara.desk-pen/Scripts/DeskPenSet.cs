using UdonSharp;
using UnityEngine;
using VRC.SDKBase;

namespace RARA.DeskPen
{
    /// <summary>
    /// One desk pen set: the stand, its pens and their strokes. Sits on the root of the set prefab; drop the prefab
    /// anywhere and it works on its own (no other prefab, no room). Several sets in one world do not share anything.
    ///
    /// Stroke points are stored in the space of this transform (its position and turn, not its scale), so the lines
    /// stay with the set wherever it is put. The stroke meshes are children of this object.
    ///
    /// Synced (manual): clearGeneration. "Clear all" raises it; every line of an older generation is forgotten.
    /// Lines themselves are kept by every player (DeskPenLedger) and sent by DeskPenNet.
    /// Local: the history of the strokes this player drew with this set (undo, erase my strokes), and this player's
    /// line width (lineWidth until changed on the palette; every line carries its own width).
    /// </summary>
    [UdonBehaviourSyncMode(BehaviourSyncMode.Manual)]
    public class DeskPenSet : UdonSharpBehaviour
    {
        [Header("Links (set by the editor builder)")]
        public DeskPen[] pens;
        public DeskPenLedger[] ledgers;
        [Tooltip("Plays for everyone when the lines are cleared.")]
        public AudioSource clearAudio;

        [Header("Lines")]
        [Tooltip("Width of a line (m). 0.002 = 2 mm, thin enough for line drawings.")]
        public float lineWidth = 0.002f;
        [Tooltip("How much the lines glow until a player changes it on the palette (0 none, 1 full; full = the line material's Glow at Full).")]
        [Range(0f, 1f)] public float lineGlow = 0.3f;

        [Header("Player settings")]
        [Tooltip("Players can change the colour of the pen they hold and their own line width (DeskPenPalette).")]
        public bool playerSettings = true;
        public DeskPenPalette palette;
        [Tooltip("Sends new and erased lines, and gives late joiners every line (a child of the set).")]
        public DeskPenNet net;

        [Header("Room")]
        [Tooltip("0 = no limit (default). Otherwise the points all pens of this set can hold together (a memory guard: about 0.4 KB each, 100000 = about 800 m of straight line). A full set stops drawing and says so; it never erases anything.")]
        public int maxPoints = 0;

        [Header("Pens")]
        [Tooltip("A let-go pen farther than this from its slot flies home (m).")]
        public float maxDistance = 15f;

        [UdonSynced] public int clearGeneration;

        /// <summary>Size of one position step of a synced point (m). int16 steps reach +-16.38 m around the set.</summary>
        public const float QuantStep = 0.0005f;
        public const float Range = 16.38f;

        /// <summary>Index buffer of the live mesh: 256 slots x 2 triangles (filled at start).</summary>
        [System.NonSerialized] public int[] pageIndices;
        /// <summary>Index buffer shared by every line mesh chunk (DeskPenLedger.ChunkSlots slots).</summary>
        [System.NonSerialized] public int[] chunkIndices;

        private const int HistoryMax = 256;
        private int[] histLedger;
        private int[] histKey;
        private bool[] histJoin;
        private int histCount;
        private int shownGeneration = -1;
        private int totalPoints;
        private float localWidth;
        private float localGlow;
        private bool ready;

        private void Start()
        {
            Init();
        }

        public void Init()
        {
            if (ready) return;
            ready = true;
            pageIndices = QuadIndices(DeskPenLedger.Slots);
            chunkIndices = QuadIndices(DeskPenLedger.ChunkSlots);
            histLedger = new int[HistoryMax];
            histKey = new int[HistoryMax];
            histJoin = new bool[HistoryMax];
            localWidth = lineWidth;
            localGlow = lineGlow;
            if (Networking.IsOwner(gameObject)) shownGeneration = clearGeneration;
        }

        private int[] QuadIndices(int slots)
        {
            int[] idx = new int[slots * 6];
            for (int s = 0; s < slots; s++)
            {
                int v = s * 4;
                int i = s * 6;
                idx[i] = v;
                idx[i + 1] = v + 2;
                idx[i + 2] = v + 1;
                idx[i + 3] = v + 1;
                idx[i + 4] = v + 2;
                idx[i + 5] = v + 3;
            }
            return idx;
        }

        /// <summary>Points kept by all pens of this set.</summary>
        public int TotalPoints()
        {
            return totalPoints;
        }

        public void AddPoints(int n)
        {
            totalPoints += n;
            if (totalPoints < 0) totalPoints = 0;
        }

        // ------------------------------------------------------------------ space of the strokes

        /// <summary>World point -> the set's stroke space (position and turn of this transform, no scale).</summary>
        public Vector3 ToLocal(Vector3 world)
        {
            return Quaternion.Inverse(transform.rotation) * (world - transform.position);
        }

        /// <summary>The generation of lines shown now.</summary>
        public int Generation()
        {
            return shownGeneration >= 0 ? shownGeneration : clearGeneration;
        }

        /// <summary>
        /// A message about lines of generation g arrived: false when it is from before a clear. A newer generation
        /// (the clear's own sync is still on its way) is taken at once.
        /// </summary>
        public bool AcceptGeneration(int g)
        {
            Init();
            if (shownGeneration >= 0 && g < shownGeneration) return false;
            if (g != shownGeneration) ShowGeneration(g);
            return true;
        }

        /// <summary>The local player's line width for this set (lineWidth until they change it on the palette).</summary>
        public float LocalWidth()
        {
            Init();
            return localWidth;
        }

        public void SetLocalWidth(float w)
        {
            Init();
            localWidth = Mathf.Clamp(w, DeskPenLedger.WidthStep, 255 * DeskPenLedger.WidthStep);
        }

        /// <summary>The local player's glow for this set (0..1, lineGlow until changed on the palette).</summary>
        public float LocalGlow()
        {
            Init();
            return localGlow;
        }

        public void SetLocalGlow(float g)
        {
            Init();
            localGlow = Mathf.Clamp01(g);
            if (pens == null) return;
            for (int i = 0; i < pens.Length; i++)
                if (pens[i] != null) pens[i].ApplyBand(); // the bands glow with the lines
        }

        // ------------------------------------------------------------------ buttons

        /// <summary>Erases every line of this set, for everyone.</summary>
        public void _ClearAll()
        {
            Init();
            Networking.SetOwner(Networking.LocalPlayer, gameObject);
            clearGeneration = Mathf.Max(clearGeneration, shownGeneration) + 1;
            RequestSerialization();
            ApplyGeneration();
        }

        /// <summary>Sends every pen nobody holds back to its slot.</summary>
        public void _ReturnAll()
        {
            Init();
            for (int i = 0; i < pens.Length; i++)
            {
                if (pens[i] != null) pens[i].ReturnIfFree();
            }
        }

        // ------------------------------------------------------------------ local history (undo)

        /// <summary>Called by a pen held by the local player after each committed stroke (segment).</summary>
        public void RecordStroke(DeskPenLedger ledger, int key, bool continuesPrevious)
        {
            Init();
            if (ledger == null) return;
            int li = -1;
            for (int i = 0; i < ledgers.Length; i++)
            {
                if (ledgers[i] == ledger) { li = i; break; }
            }
            if (li < 0) return;
            if (histCount >= HistoryMax)
            {
                int drop = HistoryMax / 4;
                System.Array.Copy(histLedger, drop, histLedger, 0, histCount - drop);
                System.Array.Copy(histKey, drop, histKey, 0, histCount - drop);
                System.Array.Copy(histJoin, drop, histJoin, 0, histCount - drop);
                histCount -= drop;
                histJoin[0] = false;
            }
            histLedger[histCount] = li;
            histKey[histCount] = key;
            histJoin[histCount] = continuesPrevious && histCount > 0;
            histCount++;
        }

        /// <summary>Undo: erases the local player's newest line that still exists (a long line as a whole).</summary>
        public bool UndoLocalStroke()
        {
            Init();
            bool erased = false;
            while (histCount > 0)
            {
                histCount--;
                int h = histCount;
                DeskPenLedger l = ledgers[histLedger[h]];
                if (l != null && l.HasStroke(histKey[h]))
                {
                    l.RequestErase(histKey[h]);
                    erased = true;
                }
                if (erased && !histJoin[h]) break;
            }
            return erased;
        }

        public void _UndoLocal()
        {
            UndoLocalStroke();
        }

        /// <summary>Erases every line the local player drew with this set.</summary>
        public void _EraseOwn()
        {
            Init();
            for (int h = 0; h < histCount; h++)
            {
                DeskPenLedger l = ledgers[histLedger[h]];
                if (l != null && l.HasStroke(histKey[h])) l.RequestErase(histKey[h]);
            }
            histCount = 0;
        }

        public int LocalHistoryCount()
        {
            return histCount;
        }

        /// <summary>Eraser: every line of this set within radius of a world point. Returns the lines hit.</summary>
        public int EraseAt(Vector3 world, float radius)
        {
            Init();
            Vector3 p = ToLocal(world);
            int hits = 0;
            for (int i = 0; i < ledgers.Length; i++)
            {
                if (ledgers[i] != null) hits += ledgers[i].EraseAt(p, radius);
            }
            return hits;
        }

        public override void OnDeserialization()
        {
            ApplyGeneration();
        }

        private void ApplyGeneration()
        {
            Init();
            // a value older than one already taken from a line message changes nothing
            if (shownGeneration >= 0 && clearGeneration < shownGeneration) return;
            ShowGeneration(clearGeneration);
        }

        private void ShowGeneration(int g)
        {
            if (g == shownGeneration) return;
            // the first value a late joiner receives is history, not an event (and it has nothing to forget yet)
            bool cleared = shownGeneration >= 0;
            shownGeneration = g;
            if (!cleared) return;
            if (clearAudio != null) clearAudio.Play();
            histCount = 0;
            for (int i = 0; i < ledgers.Length; i++)
            {
                if (ledgers[i] != null) ledgers[i].OnGenerationChanged();
            }
        }
    }
}
