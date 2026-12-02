using UdonSharp;
using UnityEngine;
using UnityEngine.Rendering;
using VRC.SDK3.Data;
using VRC.SDKBase;

namespace RARA.DeskPen
{
    /// <summary>
    /// Lines of one pen, kept on every player's own machine (2026-12-01/02 the user: lines must stay in the world, and as
    /// much as people like can be drawn). Sits on its own GameObject (not the pen, which carries VRCObjectSync), a child
    /// of the set, with the line meshes.
    ///
    /// Sending and keeping are separate:
    ///   - keeping: every line is a record in the local store (recs) and a run of slots in a line mesh chunk. Nothing
    ///     is ever dropped by itself; a line goes only when someone erases it or clears the set.
    ///   - sending: a line drawn here is sent once to everyone as a network event (DeskPenNet.ReceiveLines); an erased
    ///     line too (ReceiveErase). Players who join later get the whole store from one player (DeskPenNet catch-up).
    ///   - an erased key is remembered (gone), so a copy of that line arriving late (catch-up, a slow event) is ignored.
    ///
    /// Mesh: chunks of ChunkSlots slots x 4 vertices, more chunks are made as needed (copies of meshFilter). One slot per
    /// line point; the quad of point k's slot draws the piece from point k to point k+1 (POSITION = k, TEXCOORD0 =
    /// (k+1, half width), COLOR = colour, the corner from the vertex id; DeskPenStroke.shader draws it as a round-ended
    /// capsule). The quad of a line's last point is empty. A line's slots are one run inside one chunk. Positions are
    /// in the set's space (DeskPenSet.ToLocal). The line being drawn lives in a separate "live" mesh only the drawer sees.
    ///
    /// No limit by default. DeskPenSet.maxPoints above 0 caps all pens of a set together (memory guard). A full set stops drawing and
    /// says so; it never erases anything.
    ///
    /// Line record: 12 header bytes + 6 bytes per point.
    ///   0-3 start time (server ms, the line's key)  4-5 point count  6 flags (bit0: continues the previous line)
    ///   7 width (DeskPenLedger.WidthStep)  8-10 colour (sRGB r, g, b)  11 glow (0 none .. 255 full, the colour's alpha)
    /// The glow rides in the vertex colour's alpha; the line shader turns it into emission.
    ///   point: x, y, z as int16 steps of DeskPenSet.QuantStep in the set's space.
    /// </summary>
    [UdonBehaviourSyncMode(BehaviourSyncMode.None)]
    public class DeskPenLedger : UdonSharpBehaviour
    {
        public DeskPenSet set;
        [Tooltip("The first line mesh; more chunks are made as copies of it.")]
        public MeshFilter meshFilter;
        public MeshFilter liveFilter;
        public Renderer liveRenderer;

        /// <summary>Synced line width is stored in steps of this size (byte 1..255 -> 0.1 mm .. 25.5 mm).</summary>
        public const float WidthStep = 0.0001f;
        /// <summary>Slots of the live mesh (the line being drawn).</summary>
        public const int Slots = 256;
        public const int MaxPoints = 250;
        public const int ChunkSlots = 2048;
        public const int FlagContinues = 1;
        public const int HeaderBytes = 12;
        public const int PointBytes = 6;
        private const int BlockSlots = 64;
        private const int BlocksPerChunk = ChunkSlots / BlockSlots;
        private const int NoKey = int.MinValue;

        [Tooltip("Seconds new lines wait to be sent together.")]
        public float sendInterval = 0.25f;

        /// <summary>This ledger's place in DeskPenSet.ledgers (what the network messages carry).</summary>
        [System.NonSerialized] public int index = -1;

        // chunks (chunk c = slots [c * ChunkSlots, (c + 1) * ChunkSlots) of the flat arrays)
        [System.NonSerialized] public MeshFilter[] chunkFilters;
        [System.NonSerialized] public int chunkCount;
        private Mesh[] chunkMeshes;
        private int[] chunkUsed;
        private int[] chunkHoles;
        private bool[] chunkDirty;
        private int chunkCap;
        private Vector3[] mPos;
        private float[] mHw;
        private int[] slotKey;
        private Vector3[] vPos;
        private Vector4[] vUv0;
        private Color32[] vCol;
        private Vector3[] blockMin;
        private Vector3[] blockMax;
        private float[] blockReach;

        // the local store of lines
        [System.NonSerialized] public byte[][] recs;
        private int[] recKey;
        private int[] recChunk;
        private int[] recSlot;
        private int[] recN;
        private int recCount;
        private int recLive;
        private DataDictionary keyToRec;
        private DataDictionary gone;
        /// <summary>Points of all lines of this pen kept now.</summary>
        [System.NonSerialized] public int livePoints;

        // sending
        private byte[] outBuf;
        private int outLen;
        private bool outScheduled;
        private int[] pendKey;
        private int pendCount;
        private bool pendScheduled;

        // live mesh (one line)
        private Vector3[] lPos;
        private Vector4[] lUv0;
        private Color32[] lCol;
        private Mesh liveMesh;
        private Vector3[] livePts;
        private int liveCount;
        private float liveHw;
        private Color32 liveColor;

        private Vector3[] tmpPts;
        private Bounds bounds;
        private MeshUpdateFlags uploadFlags;
        private bool uploadScheduled;
        private bool ready;

        private void Start()
        {
            Init();
        }

        public void Init()
        {
            if (ready) return;
            ready = true;
            set.Init();
            for (int i = 0; i < set.ledgers.Length; i++)
            {
                if (set.ledgers[i] == this) { index = i; break; }
            }
            // the meshes hold set-space positions without scale: undo any scale the set was given
            Transform holder = meshFilter.transform.parent;
            Vector3 ls = holder != null ? holder.lossyScale : Vector3.one;
            float sc = Mathf.Max(Mathf.Abs(ls.x), 1e-4f);
            meshFilter.transform.localPosition = Vector3.zero;
            meshFilter.transform.localRotation = Quaternion.identity;
            meshFilter.transform.localScale = Vector3.one / sc;
            liveFilter.transform.localPosition = Vector3.zero;
            liveFilter.transform.localRotation = Quaternion.identity;
            liveFilter.transform.localScale = Vector3.one / sc;
            float r = DeskPenSet.Range + 0.1f;
            bounds = new Bounds(Vector3.zero, new Vector3(r, r, r) * 2f);
            uploadFlags = (MeshUpdateFlags)(1 | 8); // DontValidateIndices | DontRecalculateBounds

            chunkCap = 0;
            chunkCount = 0;
            GrowChunkArrays(2);
            recs = new byte[64][];
            recKey = new int[64];
            recChunk = new int[64];
            recSlot = new int[64];
            recN = new int[64];
            keyToRec = new DataDictionary();
            gone = new DataDictionary();
            outBuf = new byte[8192];
            pendKey = new int[64];
            tmpPts = new Vector3[MaxPoints + 1];
            AddChunk();

            int lv = Slots * 4;
            lPos = new Vector3[lv];
            lUv0 = new Vector4[lv];
            lCol = new Color32[lv];
            livePts = new Vector3[MaxPoints + 1];
            liveMesh = new Mesh();
            liveMesh.name = name + "_Live";
            liveMesh.MarkDynamic();
            UploadLive();
            liveMesh.SetIndices(set.pageIndices, MeshTopology.Triangles, 0, false, 0);
            liveMesh.bounds = bounds;
            liveFilter.sharedMesh = liveMesh;
            liveRenderer.enabled = false;
        }

        // ------------------------------------------------------------------ queries

        /// <summary>Lines of this pen kept now.</summary>
        public int LineCount()
        {
            return ready ? recLive : 0;
        }

        /// <summary>Points of all lines shown now (tests).</summary>
        public int ShownPoints()
        {
            if (!ready) return 0;
            int n = 0;
            for (int c = 0; c < chunkCount; c++)
            {
                int b = c * ChunkSlots;
                for (int s = 0; s < chunkUsed[c]; s++) if (slotKey[b + s] != NoKey) n++;
            }
            return n;
        }

        /// <summary>
        /// Points the next piece of a line can take: MaxPoints, or less when DeskPenSet.maxPoints (above 0) is near.
        /// Below 2 = the set is full (nothing is ever erased to make room). maxPoints 0 = no limit.
        /// </summary>
        public int RoomForLine()
        {
            Init();
            if (set.maxPoints <= 0) return MaxPoints;
            return Mathf.Clamp(set.maxPoints - set.TotalPoints(), 0, MaxPoints);
        }

        /// <summary>True while the line with this key is kept.</summary>
        public bool HasStroke(int key)
        {
            if (!ready || key == NoKey) return false;
            return keyToRec.ContainsKey(key);
        }

        /// <summary>Records in the store, erased ones included as null (catch-up sender walks them).</summary>
        public int RecordCount()
        {
            return ready ? recCount : 0;
        }

        public byte[] RecordAt(int r)
        {
            if (!ready || r < 0 || r >= recCount) return null;
            return recs[r];
        }

        // ------------------------------------------------------------------ ownership

        /// <summary>The pen was picked up (nothing to own any more: lines are sent as events).</summary>
        public void TakeOwnershipForWriting()
        {
            Init();
        }

        // ------------------------------------------------------------------ committing lines

        /// <summary>
        /// Keeps a finished line (local holder only; pts in set space), shows it at once and queues it for sending.
        /// False when it was not kept (too short, or the set is full).
        /// </summary>
        public bool CommitStroke(Vector3[] pts, int n, int startMs, int flags, int widthByte, Color32 color)
        {
            Init();
            if (n < 2 || startMs == NoKey) return false;
            if (n > MaxPoints) n = MaxPoints;
            if (set.maxPoints > 0 && set.TotalPoints() + n > set.maxPoints) return false; // DeskPen checks RoomForLine first: a guard only
            if (keyToRec.ContainsKey(startMs)) return false;
            byte[] d = new byte[HeaderBytes + n * PointBytes];
            d[0] = (byte)(startMs & 0xFF);
            d[1] = (byte)((startMs >> 8) & 0xFF);
            d[2] = (byte)((startMs >> 16) & 0xFF);
            d[3] = (byte)((startMs >> 24) & 0xFF);
            d[4] = (byte)(n & 0xFF);
            d[5] = (byte)((n >> 8) & 0xFF);
            d[6] = (byte)(flags & 0xFF);
            d[7] = (byte)Mathf.Clamp(widthByte, 1, 255);
            d[8] = color.r;
            d[9] = color.g;
            d[10] = color.b;
            d[11] = color.a;
            int i = HeaderBytes;
            float inv = 1f / DeskPenSet.QuantStep;
            for (int k = 0; k < n; k++)
            {
                Vector3 q = pts[k] * inv;
                WriteInt16(d, i, Mathf.RoundToInt(q.x));
                WriteInt16(d, i + 2, Mathf.RoundToInt(q.y));
                WriteInt16(d, i + 4, Mathf.RoundToInt(q.z));
                i += PointBytes;
            }
            StoreRecord(d, startMs, n);
            FlushUploadNow();
            QueueSend(d);
            return true;
        }

        private void WriteInt16(byte[] d, int i, int v)
        {
            v = Mathf.Clamp(v, -32767, 32767);
            d[i] = (byte)(v & 0xFF);
            d[i + 1] = (byte)((v >> 8) & 0xFF);
        }

        private int ReadInt16(byte[] d, int i)
        {
            int v = d[i] | (d[i + 1] << 8);
            if (v >= 32768) v -= 65536;
            return v;
        }

        // ------------------------------------------------------------------ receiving

        /// <summary>
        /// Keeps the line records found in buf[off..end) (from another player: a new line or catch-up). Lines already
        /// kept or erased here are skipped. Returns the lines added.
        /// </summary>
        public int ReceiveRecords(byte[] buf, int off, int end)
        {
            Init();
            if (buf == null) return 0;
            if (end > buf.Length) end = buf.Length;
            int added = 0;
            int i = off;
            while (i + HeaderBytes <= end)
            {
                int size = ReceiveRecordAt(buf, i, end);
                if (size < 0) break;
                if (size > 0 && lastReceiveAdded) added++;
                i += size;
            }
            return added;
        }

        private bool lastReceiveAdded;

        /// <summary>One record at buf[off]: kept unless known. Returns its size, or -1 when the bytes are not a record.</summary>
        public int ReceiveRecordAt(byte[] buf, int off, int end)
        {
            Init();
            lastReceiveAdded = false;
            if (buf == null || off < 0 || off + HeaderBytes > end || end > buf.Length) return -1;
            int n = buf[off + 4] | (buf[off + 5] << 8);
            int size = HeaderBytes + n * PointBytes;
            if (n < 2 || n > MaxPoints || off + size > end) return -1;
            int key = buf[off] | (buf[off + 1] << 8) | (buf[off + 2] << 16) | (buf[off + 3] << 24);
            if (key == NoKey || gone.ContainsKey(key) || keyToRec.ContainsKey(key)) return size;
            byte[] d = new byte[size];
            System.Array.Copy(buf, off, d, 0, size);
            StoreRecord(d, key, n);
            ScheduleUpload();
            lastReceiveAdded = true;
            return size;
        }

        /// <summary>Another player erased these lines (or will: keys not here yet are remembered as gone).</summary>
        public void ReceiveErase(int[] keys)
        {
            Init();
            if (keys == null) return;
            for (int k = 0; k < keys.Length; k++) RemoveKey(keys[k]);
        }

        /// <summary>The set was cleared (or a new generation was seen): forget every line and everything queued.</summary>
        public void OnGenerationChanged()
        {
            Init();
            for (int c = 0; c < chunkCount; c++)
            {
                int b = c * ChunkSlots;
                for (int s = 0; s < chunkUsed[c]; s++)
                {
                    ClearQuad(b + s);
                    slotKey[b + s] = NoKey;
                }
                ResetBlocks(c);
                chunkUsed[c] = 0;
                chunkHoles[c] = 0;
                chunkDirty[c] = true;
            }
            for (int r = 0; r < recCount; r++) recs[r] = null;
            recCount = 0;
            recLive = 0;
            set.AddPoints(-livePoints);
            livePoints = 0;
            keyToRec.Clear();
            gone.Clear();
            outLen = 0;
            pendCount = 0;
            FlushUploadNow();
        }

        // ------------------------------------------------------------------ the store

        private void StoreRecord(byte[] d, int key, int n)
        {
            if (recCount >= recs.Length) GrowRecs(recs.Length * 2);
            int r = recCount;
            recCount++;
            recs[r] = d;
            recKey[r] = key;
            recN[r] = n;
            keyToRec.SetValue(key, r);
            recLive++;
            livePoints += n;
            set.AddPoints(n);
            int c = PickChunk(n);
            recChunk[r] = c;
            recSlot[r] = chunkUsed[c];
            chunkUsed[c] += n;
            Decode(d, c * ChunkSlots + recSlot[r], n, c);
            chunkDirty[c] = true;
        }

        private void GrowRecs(int cap)
        {
            byte[][] nr = new byte[cap][];
            int[] nk = new int[cap];
            int[] nc = new int[cap];
            int[] ns = new int[cap];
            int[] nn = new int[cap];
            System.Array.Copy(recs, nr, recCount);
            System.Array.Copy(recKey, nk, recCount);
            System.Array.Copy(recChunk, nc, recCount);
            System.Array.Copy(recSlot, ns, recCount);
            System.Array.Copy(recN, nn, recCount);
            recs = nr;
            recKey = nk;
            recChunk = nc;
            recSlot = ns;
            recN = nn;
        }

        /// <summary>Drops the erased (null) entries of the store when most of it is erased (not while a catch-up walks it).</summary>
        private void MaybeCompactRecs()
        {
            if (recCount < 256 || recLive * 2 > recCount) return;
            if (set.net != null && set.net.IsSending()) return;
            int o = 0;
            for (int r = 0; r < recCount; r++)
            {
                if (recs[r] == null) continue;
                recs[o] = recs[r];
                recKey[o] = recKey[r];
                recChunk[o] = recChunk[r];
                recSlot[o] = recSlot[r];
                recN[o] = recN[r];
                o++;
            }
            for (int r = o; r < recCount; r++) recs[r] = null;
            recCount = o;
            keyToRec.Clear();
            for (int r = 0; r < recCount; r++) keyToRec.SetValue(recKey[r], r);
        }

        private void RemoveKey(int key)
        {
            if (key == NoKey) return;
            gone.SetValue(key, true);
            DataToken t;
            if (!keyToRec.TryGetValue(key, out t)) return;
            int r = t.Int;
            keyToRec.Remove(key);
            int c = recChunk[r];
            int s0 = recSlot[r];
            int n = recN[r];
            int b = c * ChunkSlots;
            for (int s = s0; s < s0 + n; s++)
            {
                ClearQuad(b + s);
                slotKey[b + s] = NoKey;
            }
            if (s0 + n == chunkUsed[c]) chunkUsed[c] = s0; // the newest run of the chunk: its room comes back at once
            else chunkHoles[c] += n;
            chunkDirty[c] = true;
            recs[r] = null;
            recN[r] = 0;
            recLive--;
            livePoints -= n;
            set.AddPoints(-n);
            ScheduleUpload();
            MaybeCompactRecs();
        }

        // ------------------------------------------------------------------ chunks

        /// <summary>A chunk with room for a run of n slots: the newest, else the best fit, else a compacted one, else a new one.</summary>
        private int PickChunk(int n)
        {
            int last = chunkCount - 1;
            if (ChunkSlots - chunkUsed[last] >= n) return last;
            int pick = -1;
            int best = int.MaxValue;
            for (int c = 0; c < chunkCount; c++)
            {
                int free = ChunkSlots - chunkUsed[c];
                if (free >= n && free < best) { best = free; pick = c; }
            }
            if (pick >= 0) return pick;
            best = -1;
            for (int c = 0; c < chunkCount; c++)
            {
                int free = ChunkSlots - chunkUsed[c] + chunkHoles[c];
                if (free >= n && chunkHoles[c] > best) { best = chunkHoles[c]; pick = c; }
            }
            if (pick >= 0)
            {
                CompactChunk(pick);
                return pick;
            }
            return AddChunk();
        }

        /// <summary>Moves the lines of chunk c together so the room left by erased lines is at its end.</summary>
        private void CompactChunk(int c)
        {
            int b = c * ChunkSlots;
            for (int s = 0; s < chunkUsed[c]; s++)
            {
                ClearQuad(b + s);
                slotKey[b + s] = NoKey;
            }
            ResetBlocks(c);
            int used = 0;
            for (int r = 0; r < recCount; r++)
            {
                if (recs[r] == null || recChunk[r] != c) continue;
                recSlot[r] = used;
                Decode(recs[r], b + used, recN[r], c);
                used += recN[r];
            }
            chunkUsed[c] = used;
            chunkHoles[c] = 0;
            chunkDirty[c] = true;
        }

        private int AddChunk()
        {
            if (chunkCount >= chunkCap) GrowChunkArrays(chunkCap * 2);
            int c = chunkCount;
            MeshFilter mf;
            if (c == 0) mf = meshFilter;
            else
            {
                GameObject go = Object.Instantiate(meshFilter.gameObject);
                go.name = meshFilter.gameObject.name + "_" + c;
                go.transform.SetParent(meshFilter.transform.parent, false);
                go.transform.localPosition = meshFilter.transform.localPosition;
                go.transform.localRotation = meshFilter.transform.localRotation;
                go.transform.localScale = meshFilter.transform.localScale;
                mf = go.GetComponent<MeshFilter>();
            }
            Mesh m = new Mesh();
            m.name = name + "_Lines_" + c;
            m.MarkDynamic();
            chunkFilters[c] = mf;
            chunkMeshes[c] = m;
            chunkUsed[c] = 0;
            chunkHoles[c] = 0;
            ResetBlocks(c);
            chunkCount++;
            UploadChunk(c);
            m.SetIndices(set.chunkIndices, MeshTopology.Triangles, 0, false, 0);
            m.bounds = bounds;
            mf.sharedMesh = m;
            return c;
        }

        private void GrowChunkArrays(int cap)
        {
            if (cap < 1) cap = 1;
            int slots = cap * ChunkSlots;
            int oldSlots = chunkCap * ChunkSlots;
            MeshFilter[] nf = new MeshFilter[cap];
            Mesh[] nm = new Mesh[cap];
            int[] nu = new int[cap];
            int[] nh = new int[cap];
            bool[] nd = new bool[cap];
            Vector3[] np = new Vector3[slots];
            float[] nw = new float[slots];
            int[] nk = new int[slots];
            Vector3[] vp = new Vector3[slots * 4];
            Vector4[] vu = new Vector4[slots * 4];
            Color32[] vc = new Color32[slots * 4];
            Vector3[] bmin = new Vector3[cap * BlocksPerChunk];
            Vector3[] bmax = new Vector3[cap * BlocksPerChunk];
            float[] brch = new float[cap * BlocksPerChunk];
            for (int s = oldSlots; s < slots; s++) nk[s] = NoKey;
            if (chunkCap > 0)
            {
                System.Array.Copy(chunkFilters, nf, chunkCap);
                System.Array.Copy(chunkMeshes, nm, chunkCap);
                System.Array.Copy(chunkUsed, nu, chunkCap);
                System.Array.Copy(chunkHoles, nh, chunkCap);
                System.Array.Copy(chunkDirty, nd, chunkCap);
                System.Array.Copy(mPos, np, oldSlots);
                System.Array.Copy(mHw, nw, oldSlots);
                System.Array.Copy(slotKey, nk, oldSlots);
                System.Array.Copy(vPos, vp, oldSlots * 4);
                System.Array.Copy(vUv0, vu, oldSlots * 4);
                System.Array.Copy(vCol, vc, oldSlots * 4);
                System.Array.Copy(blockMin, bmin, chunkCap * BlocksPerChunk);
                System.Array.Copy(blockMax, bmax, chunkCap * BlocksPerChunk);
                System.Array.Copy(blockReach, brch, chunkCap * BlocksPerChunk);
            }
            chunkFilters = nf;
            chunkMeshes = nm;
            chunkUsed = nu;
            chunkHoles = nh;
            chunkDirty = nd;
            mPos = np;
            mHw = nw;
            slotKey = nk;
            vPos = vp;
            vUv0 = vu;
            vCol = vc;
            blockMin = bmin;
            blockMax = bmax;
            blockReach = brch;
            chunkCap = cap;
        }

        private void ResetBlocks(int c)
        {
            for (int b = 0; b < BlocksPerChunk; b++)
            {
                int bi = c * BlocksPerChunk + b;
                blockMin[bi] = new Vector3(float.MaxValue, float.MaxValue, float.MaxValue);
                blockMax[bi] = new Vector3(float.MinValue, float.MinValue, float.MinValue);
                blockReach[bi] = 0f;
            }
        }

        /// <summary>Writes record d (n points) into the slots from gs0 (inside chunk c).</summary>
        private void Decode(byte[] d, int gs0, int n, int c)
        {
            int key = d[0] | (d[1] << 8) | (d[2] << 16) | (d[3] << 24);
            float hw = Mathf.Max(1, (int)d[7]) * WidthStep * 0.5f;
            Color32 col = new Color32(d[8], d[9], d[10], d[11]);
            int i = HeaderBytes;
            for (int k = 0; k < n; k++)
            {
                tmpPts[k] = new Vector3(ReadInt16(d, i), ReadInt16(d, i + 2), ReadInt16(d, i + 4)) * DeskPenSet.QuantStep;
                i += PointBytes;
            }
            int cb = c * ChunkSlots;
            for (int k = 0; k < n; k++)
            {
                int gs = gs0 + k;
                Vector3 a = tmpPts[k];
                Vector3 e = k < n - 1 ? tmpPts[k + 1] : a;
                mPos[gs] = a;
                mHw[gs] = hw;
                slotKey[gs] = key;
                if (k < n - 1) WriteQuad(vPos, vUv0, vCol, gs * 4, a, e, hw, col);
                else ClearQuad(gs);
                // the block of a slot holds the whole piece (this point to the next one)
                int bi = c * BlocksPerChunk + (gs - cb) / BlockSlots;
                blockMin[bi] = Vector3.Min(blockMin[bi], Vector3.Min(a, e));
                blockMax[bi] = Vector3.Max(blockMax[bi], Vector3.Max(a, e));
                if (hw > blockReach[bi]) blockReach[bi] = hw;
            }
        }

        // ------------------------------------------------------------------ erasing

        /// <summary>
        /// Eraser (pos in set space): every line passing within radius (+ its half width) of pos is erased here at once
        /// and for everyone. Returns the lines hit.
        /// </summary>
        public int EraseAt(Vector3 pos, float radius)
        {
            if (!ready) return 0;
            int hits = 0;
            for (int c = 0; c < chunkCount; c++)
            {
                int used = chunkUsed[c];
                if (used == 0) continue;
                int cb = c * ChunkSlots;
                int blocks = (used + BlockSlots - 1) / BlockSlots;
                for (int b = 0; b < blocks; b++)
                {
                    int bi = c * BlocksPerChunk + b;
                    float reach = radius + blockReach[bi];
                    Vector3 lo = blockMin[bi];
                    Vector3 hi = blockMax[bi];
                    if (pos.x < lo.x - reach || pos.y < lo.y - reach || pos.z < lo.z - reach ||
                        pos.x > hi.x + reach || pos.y > hi.y + reach || pos.z > hi.z + reach) continue;
                    int s0 = b * BlockSlots;
                    int s1 = Mathf.Min(used, s0 + BlockSlots);
                    for (int s = s0; s < s1; s++)
                    {
                        int gs = cb + s;
                        int key = slotKey[gs];
                        if (key == NoKey) continue;
                        float r = radius + mHw[gs];
                        // the piece from this point to the next one of the same line
                        Vector3 a = mPos[gs];
                        Vector3 e = (s + 1 < ChunkSlots && slotKey[gs + 1] == key) ? mPos[gs + 1] : a;
                        if (SegDistSq(pos, a, e) > r * r) continue;
                        RequestErase(key);
                        hits++;
                    }
                }
            }
            return hits;
        }

        private float SegDistSq(Vector3 p, Vector3 a, Vector3 b)
        {
            Vector3 ab = b - a;
            float l = ab.sqrMagnitude;
            float t = l > 1e-12f ? Mathf.Clamp01(Vector3.Dot(p - a, ab) / l) : 0f;
            return (a + ab * t - p).sqrMagnitude;
        }

        /// <summary>Erases a line here now and tells everyone (eraser / undo by anyone).</summary>
        public void RequestErase(int key)
        {
            Init();
            if (key == NoKey) return;
            RemoveKey(key);
            if (pendCount >= pendKey.Length)
            {
                int[] nk = new int[pendKey.Length * 2];
                System.Array.Copy(pendKey, nk, pendCount);
                pendKey = nk;
            }
            pendKey[pendCount] = key;
            pendCount++;
            if (pendScheduled) return;
            pendScheduled = true;
            SendCustomEventDelayedSeconds(nameof(_FlushErase), 0.1f);
        }

        public void _FlushErase()
        {
            pendScheduled = false;
            if (pendCount == 0) return;
            int[] keys = new int[pendCount];
            System.Array.Copy(pendKey, keys, pendCount);
            pendCount = 0;
            if (set.net != null) set.net.SendErase(index, set.Generation(), keys);
        }

        // ------------------------------------------------------------------ sending new lines

        private void QueueSend(byte[] d)
        {
            if (outLen + d.Length > outBuf.Length)
            {
                _FlushSend();
            }
            System.Array.Copy(d, 0, outBuf, outLen, d.Length);
            outLen += d.Length;
            if (outLen > outBuf.Length / 2)
            {
                _FlushSend();
                return;
            }
            if (outScheduled) return;
            outScheduled = true;
            SendCustomEventDelayedSeconds(nameof(_FlushSend), sendInterval);
        }

        public void _FlushSend()
        {
            outScheduled = false;
            if (outLen == 0) return;
            byte[] data = new byte[outLen];
            System.Array.Copy(outBuf, data, outLen);
            outLen = 0;
            if (set.net != null) set.net.SendLines(index, set.Generation(), data);
        }

        // ------------------------------------------------------------------ mesh upload

        private void ScheduleUpload()
        {
            if (uploadScheduled) return;
            uploadScheduled = true;
            SendCustomEventDelayedFrames(nameof(_FlushUpload), 1);
        }

        public void _FlushUpload()
        {
            uploadScheduled = false;
            FlushUploadNow();
        }

        private void FlushUploadNow()
        {
            for (int c = 0; c < chunkCount; c++)
            {
                if (!chunkDirty[c]) continue;
                chunkDirty[c] = false;
                UploadChunk(c);
            }
        }

        private void UploadChunk(int c)
        {
            Mesh m = chunkMeshes[c];
            int v0 = c * ChunkSlots * 4;
            int vn = ChunkSlots * 4;
            m.SetVertices(vPos, v0, vn, uploadFlags);
            m.SetColors(vCol, v0, vn, uploadFlags);
            m.SetUVs(0, vUv0, v0, vn, uploadFlags);
            m.bounds = bounds;
        }

        private void UploadLive()
        {
            int lv = Slots * 4;
            liveMesh.SetVertices(lPos, 0, lv, uploadFlags);
            liveMesh.SetColors(lCol, 0, lv, uploadFlags);
            liveMesh.SetUVs(0, lUv0, 0, lv, uploadFlags);
            liveMesh.bounds = bounds;
        }

        private void WriteQuad(Vector3[] pos, Vector4[] uv, Color32[] cl, int v, Vector3 a, Vector3 b, float hw, Color32 col)
        {
            Vector4 bw = new Vector4(b.x, b.y, b.z, hw);
            for (int c = 0; c < 4; c++)
            {
                pos[v + c] = a;
                uv[v + c] = bw;
                cl[v + c] = col;
            }
        }

        private void ClearQuad(int s)
        {
            int v = s * 4;
            for (int c = 0; c < 4; c++)
            {
                vPos[v + c] = Vector3.zero;
                vUv0[v + c] = Vector4.zero;
            }
        }

        // ------------------------------------------------------------------ live line (local drawer only)

        /// <summary>Starts the local preview of a line, with the width byte and colour that will be sent.</summary>
        public void LiveBegin(int widthByte, Color32 color)
        {
            Init();
            liveColor = color;
            liveCount = 0;
            liveHw = Mathf.Clamp(widthByte, 1, 255) * WidthStep * 0.5f;
            int lv = Slots * 4;
            for (int v = 0; v < lv; v++)
            {
                lPos[v] = Vector3.zero;
                lUv0[v] = Vector4.zero;
            }
            UploadLive();
            liveRenderer.enabled = true;
        }

        /// <summary>Adds the next point (set space) of the line being drawn; a lone point shows as a dot.</summary>
        public void LiveAppend(Vector3 p)
        {
            if (liveCount >= MaxPoints) return;
            int k = liveCount;
            livePts[k] = p;
            liveCount++;
            // slot j draws point j -> point j+1; the newest point's slot draws the loose tail to the tip (LiveTail)
            if (k >= 1) WriteQuad(lPos, lUv0, lCol, (k - 1) * 4, livePts[k - 1], p, liveHw, liveColor);
            WriteQuad(lPos, lUv0, lCol, k * 4, p, p, liveHw, liveColor);
            UploadLive();
        }

        /// <summary>The loose end from the newest kept point to the tip, so the line follows the tip at once.</summary>
        public void LiveTail(Vector3 tip)
        {
            if (liveCount < 1) return;
            int k = liveCount - 1;
            WriteQuad(lPos, lUv0, lCol, k * 4, livePts[k], tip, liveHw, liveColor);
            UploadLive();
        }

        public void LiveEnd()
        {
            liveCount = 0;
            if (liveRenderer != null) liveRenderer.enabled = false;
        }
    }
}
