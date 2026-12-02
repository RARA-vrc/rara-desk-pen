using UdonSharp;
using UnityEngine;
using VRC.SDKBase;
using VRC.SDK3.UdonNetworkCalling;
using VRC.Udon.Common;
using VRC.Udon.Common.Interfaces;

namespace RARA.DeskPen
{
    /// <summary>
    /// The network side of one desk pen set (2026-12-02: lines are kept by every player, see DeskPenLedger).
    ///
    /// Live: a new line and an erase are network events to the others (ReceiveLines / ReceiveErase). Each carries the
    /// set's clear generation, so a message from before a "clear all" does nothing.
    ///
    /// Catch-up (players who join later): the joiner asks the owner of this object (CatchUpRequest, repeated until it
    /// is served). The owner walks every line it keeps, newest first, and sends them in small packets (manual sync,
    /// one packet at a time, paced, waiting while the network is busy). A packet names the players it is for; only they
    /// read it, so the last packet that stays on this object never reaches anyone who joins later. When the owner
    /// leaves, the next owner (VRChat picks one) serves the requests that are repeated.
    ///
    /// Packet: records of DeskPenLedger, each with one byte in front saying which pen (ledger) it belongs to.
    /// </summary>
    [UdonBehaviourSyncMode(BehaviourSyncMode.Manual)]
    public class DeskPenNet : UdonSharpBehaviour
    {
        public DeskPenSet set;

        [Tooltip("Bytes of lines in one catch-up packet. 3100 fits two full lines (a 250-point line is 1513 bytes).")]
        public int packetBytes = 3100;
        [Tooltip("Seconds between two catch-up packets (slower while the network is busy).")]
        public float packetInterval = 0.4f;
        [Tooltip("A joiner asks again when nothing for it arrived for this long (s).")]
        public float askAgain = 8f;
        [Tooltip("A joiner keeps received catch-up lines a little at a time: about this many points per frame (at least one line).")]
        public int applyPointsPerFrame = 100;

        [UdonSynced] private byte[] packet = new byte[0];
        [UdonSynced] private int packetGen;
        [UdonSynced] private int packetRound;
        [UdonSynced] private int[] packetFor = new int[0];
        [UdonSynced] private bool packetLast;

        /// <summary>This player has every line (it was here first, or a catch-up for it ended).</summary>
        [System.NonSerialized] public bool caughtUp;
        private float lastProgress;

        // joiner: received catch-up packets waiting to be kept, a little per frame
        private byte[][] queue;
        private int[] queueGen;
        private int qHead;
        private int qCount;
        private int qOff;
        private bool applyScheduled;

        // owner: sending catch-up rounds
        private int[] waiting;
        private int waitingCount;
        private bool roundActive;
        private bool roundStartScheduled;
        private bool sendScheduled;
        private bool awaitingPost;
        private int round;
        private int curLedger;
        private int curRec;
        private byte[] work;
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
            waiting = new int[16];
            queue = new byte[8][];
            queueGen = new int[8];
            work = new byte[packetBytes + DeskPenLedger.HeaderBytes + DeskPenLedger.MaxPoints * DeskPenLedger.PointBytes + 1];
            if (Networking.IsOwner(gameObject)) caughtUp = true;
            else
            {
                lastProgress = Time.time - askAgain;
                SendCustomEventDelayedSeconds(nameof(_Ask), 2f);
            }
        }

        /// <summary>True while a catch-up round walks the stores (they must not be compacted meanwhile).</summary>
        public bool IsSending()
        {
            return roundActive;
        }

        // ------------------------------------------------------------------ live

        public void SendLines(int ledger, int gen, byte[] data)
        {
            if (data == null || data.Length == 0 || ledger < 0) return;
            SendCustomNetworkEvent(NetworkEventTarget.Others, nameof(ReceiveLines), ledger, gen, data);
        }

        public void SendErase(int ledger, int gen, int[] keys)
        {
            if (keys == null || keys.Length == 0 || ledger < 0) return;
            SendCustomNetworkEvent(NetworkEventTarget.Others, nameof(ReceiveErase), ledger, gen, keys);
        }

        [NetworkCallable(40)]
        public void ReceiveLines(int ledger, int gen, byte[] data)
        {
            Init();
            if (ledger < 0 || ledger >= set.ledgers.Length || set.ledgers[ledger] == null) return;
            if (!set.AcceptGeneration(gen)) return;
            set.ledgers[ledger].ReceiveRecords(data, 0, data != null ? data.Length : 0);
        }

        [NetworkCallable(40)]
        public void ReceiveErase(int ledger, int gen, int[] keys)
        {
            Init();
            if (ledger < 0 || ledger >= set.ledgers.Length || set.ledgers[ledger] == null) return;
            if (!set.AcceptGeneration(gen)) return;
            set.ledgers[ledger].ReceiveErase(keys);
        }

        // ------------------------------------------------------------------ catch-up: the joiner

        public void _Ask()
        {
            if (caughtUp) return;
            if (Networking.IsOwner(gameObject))
            {
                // nobody else is left to ask (or VRChat made this player the owner): what it has is all there is
                caughtUp = true;
                return;
            }
            VRCPlayerApi lp = Networking.LocalPlayer;
            if (Utilities.IsValid(lp) && Time.time - lastProgress >= askAgain - 0.5f)
            {
                lastProgress = Time.time;
                SendCustomNetworkEvent(NetworkEventTarget.Owner, nameof(CatchUpRequest), lp.playerId);
            }
            SendCustomEventDelayedSeconds(nameof(_Ask), askAgain);
        }

        public override void OnDeserialization()
        {
            Init();
            if (caughtUp) return;
            VRCPlayerApi lp = Networking.LocalPlayer;
            if (!Utilities.IsValid(lp) || !IsFor(lp.playerId)) return;
            lastProgress = Time.time;
            Enqueue(packet, packetGen);
            if (packetLast) caughtUp = true;
            ScheduleApply();
        }

        /// <summary>Keeps a copy of a received packet; its lines are kept a little per frame (_ApplyTick).</summary>
        private void Enqueue(byte[] p, int gen)
        {
            if (p == null || p.Length == 0) return;
            byte[] c = new byte[p.Length];
            System.Array.Copy(p, c, p.Length);
            if (qCount >= queue.Length)
            {
                byte[][] nq = new byte[queue.Length * 2][];
                int[] ng = new int[queue.Length * 2];
                for (int i = 0; i < qCount; i++)
                {
                    int j = (qHead + i) % queue.Length;
                    nq[i] = queue[j];
                    ng[i] = queueGen[j];
                }
                queue = nq;
                queueGen = ng;
                qHead = 0;
            }
            int t = (qHead + qCount) % queue.Length;
            queue[t] = c;
            queueGen[t] = gen;
            qCount++;
        }

        private void ScheduleApply()
        {
            if (applyScheduled || qCount == 0) return;
            applyScheduled = true;
            SendCustomEventDelayedFrames(nameof(_ApplyTick), 1);
        }

        public void _ApplyTick()
        {
            applyScheduled = false;
            _ApplyQueued();
            ScheduleApply();
        }

        /// <summary>Keeps queued catch-up lines until about applyPointsPerFrame points are kept (at least one line).</summary>
        public void _ApplyQueued()
        {
            Init();
            int points = 0;
            while (qCount > 0 && points < applyPointsPerFrame)
            {
                byte[] p = queue[qHead];
                int n = ApplyRecordAt(p, qOff, queueGen[qHead]);
                if (n < 0)
                {
                    queue[qHead] = null;
                    qHead = (qHead + 1) % queue.Length;
                    qCount--;
                    qOff = 0;
                    continue;
                }
                qOff += 1 + DeskPenLedger.HeaderBytes + n * DeskPenLedger.PointBytes;
                points += n;
            }
        }

        /// <summary>Catch-up lines received but not kept yet.</summary>
        public int QueuedPackets()
        {
            return qCount;
        }

        /// <summary>Keeps the line record at o of a catch-up packet. Returns its points, or -1 at the end.</summary>
        private int ApplyRecordAt(byte[] p, int o, int gen)
        {
            int len = p.Length;
            if (o + 1 + DeskPenLedger.HeaderBytes > len) return -1;
            int li = p[o];
            int n = p[o + 5] | (p[o + 6] << 8);
            int size = DeskPenLedger.HeaderBytes + n * DeskPenLedger.PointBytes;
            if (n < 2 || o + 1 + size > len) return -1;
            if (set.AcceptGeneration(gen) && li < set.ledgers.Length && set.ledgers[li] != null)
            {
                set.ledgers[li].ReceiveRecords(p, o + 1, o + 1 + size);
            }
            return n;
        }

        private bool IsFor(int id)
        {
            if (packetFor == null) return false;
            for (int i = 0; i < packetFor.Length; i++) if (packetFor[i] == id) return true;
            return false;
        }

        /// <summary>Keeps the lines of one catch-up packet. Returns the lines added.</summary>
        public int ApplyPacket(byte[] p, int gen)
        {
            Init();
            if (p == null || !set.AcceptGeneration(gen)) return 0;
            int added = 0;
            int len = p.Length;
            int o = 0;
            while (o + 1 + DeskPenLedger.HeaderBytes <= len)
            {
                int li = p[o];
                o++;
                int n = p[o + 4] | (p[o + 5] << 8);
                int size = DeskPenLedger.HeaderBytes + n * DeskPenLedger.PointBytes;
                if (n < 2 || o + size > len) break;
                if (li < set.ledgers.Length && set.ledgers[li] != null)
                {
                    added += set.ledgers[li].ReceiveRecords(p, o, o + size);
                }
                o += size;
            }
            return added;
        }

        // ------------------------------------------------------------------ catch-up: the owner

        [NetworkCallable(10)]
        public void CatchUpRequest(int playerId)
        {
            Init();
            if (!Networking.IsOwner(gameObject)) return;
            for (int i = 0; i < waitingCount; i++) if (waiting[i] == playerId) return;
            if (roundActive && IsFor(playerId)) return; // being served now
            if (waitingCount >= waiting.Length)
            {
                int[] nw = new int[waiting.Length * 2];
                System.Array.Copy(waiting, nw, waitingCount);
                waiting = nw;
            }
            waiting[waitingCount] = playerId;
            waitingCount++;
            if (!roundActive && !roundStartScheduled)
            {
                // a short wait gathers players who join together into one round
                roundStartScheduled = true;
                SendCustomEventDelayedSeconds(nameof(_StartRound), 1f);
            }
        }

        public void _StartRound()
        {
            roundStartScheduled = false;
            if (roundActive || !Networking.IsOwner(gameObject)) return;
            int n = 0;
            int[] ids = new int[waitingCount];
            for (int i = 0; i < waitingCount; i++)
            {
                if (Utilities.IsValid(VRCPlayerApi.GetPlayerById(waiting[i]))) ids[n++] = waiting[i];
            }
            waitingCount = 0;
            if (n == 0) return;
            packetFor = new int[n];
            System.Array.Copy(ids, packetFor, n);
            round++;
            curLedger = 0;
            curRec = set.ledgers.Length > 0 && set.ledgers[0] != null ? set.ledgers[0].RecordCount() - 1 : -1;
            roundActive = true;
            _SendNext();
        }

        public void _SendNext()
        {
            sendScheduled = false;
            if (!roundActive) return;
            if (!Networking.IsOwner(gameObject) || !AnyTargetHere())
            {
                EndRound();
                return;
            }
            if (Networking.IsClogged)
            {
                ScheduleSend(0.5f);
                return;
            }
            int o = FillPacket();
            byte[] p = new byte[o];
            System.Array.Copy(work, p, o);
            packet = p;
            packetGen = set.Generation();
            packetRound = round;
            packetLast = curLedger >= set.ledgers.Length;
            awaitingPost = true;
            RequestSerialization();
        }

        /// <summary>Copies the next lines (newest first, pen by pen) into work. Returns the bytes used.</summary>
        private int FillPacket()
        {
            int o = 0;
            while (curLedger < set.ledgers.Length)
            {
                DeskPenLedger l = set.ledgers[curLedger];
                if (l == null || curRec < 0)
                {
                    curLedger++;
                    curRec = curLedger < set.ledgers.Length && set.ledgers[curLedger] != null ? set.ledgers[curLedger].RecordCount() - 1 : -1;
                    continue;
                }
                byte[] r = l.RecordAt(curRec);
                if (r != null)
                {
                    if (o > 0 && o + 1 + r.Length > packetBytes) break;
                    work[o] = (byte)curLedger;
                    System.Array.Copy(r, 0, work, o + 1, r.Length);
                    o += 1 + r.Length;
                }
                curRec--;
            }
            return o;
        }

        public override void OnPostSerialization(SerializationResult result)
        {
            if (!awaitingPost) return;
            awaitingPost = false;
            if (!result.success)
            {
                SendCustomEventDelayedSeconds(nameof(_Resend), 1f);
                return;
            }
            if (packetLast)
            {
                EndRound();
                return;
            }
            ScheduleSend(packetInterval);
        }

        /// <summary>The same packet again (the last send failed).</summary>
        public void _Resend()
        {
            if (!roundActive || !Networking.IsOwner(gameObject))
            {
                EndRound();
                return;
            }
            if (Networking.IsClogged)
            {
                SendCustomEventDelayedSeconds(nameof(_Resend), 0.5f);
                return;
            }
            awaitingPost = true;
            RequestSerialization();
        }

        private void ScheduleSend(float delay)
        {
            if (sendScheduled) return;
            sendScheduled = true;
            SendCustomEventDelayedSeconds(nameof(_SendNext), delay);
        }

        private void EndRound()
        {
            roundActive = false;
            if (waitingCount > 0 && !roundStartScheduled && Networking.IsOwner(gameObject))
            {
                roundStartScheduled = true;
                SendCustomEventDelayedSeconds(nameof(_StartRound), 0.5f);
            }
        }

        private bool AnyTargetHere()
        {
            if (packetFor == null) return false;
            for (int i = 0; i < packetFor.Length; i++)
            {
                if (Utilities.IsValid(VRCPlayerApi.GetPlayerById(packetFor[i]))) return true;
            }
            return false;
        }

        public override void OnOwnershipTransferred(VRCPlayerApi player)
        {
            // a round of the old owner ends here; the joiners it served ask again
            roundActive = false;
            awaitingPost = false;
            waitingCount = 0;
        }

        // ------------------------------------------------------------------ tests (editor play mode only)

        [System.NonSerialized] public byte[][] testPackets;
        [System.NonSerialized] public int testPacketCount;

        /// <summary>Test: a whole catch-up round into testPackets, without the network.</summary>
        public void _TestBuildPackets()
        {
            Init();
            testPackets = new byte[2048][];
            testPacketCount = 0;
            curLedger = 0;
            curRec = set.ledgers.Length > 0 && set.ledgers[0] != null ? set.ledgers[0].RecordCount() - 1 : -1;
            roundActive = true;
            while (curLedger < set.ledgers.Length && testPacketCount < testPackets.Length)
            {
                int o = FillPacket();
                byte[] p = new byte[o];
                System.Array.Copy(work, p, o);
                testPackets[testPacketCount++] = p;
            }
            roundActive = false;
        }

        /// <summary>Test: forget every line here, like a player who just joined.</summary>
        public void _TestForget()
        {
            Init();
            for (int i = 0; i < set.ledgers.Length; i++) if (set.ledgers[i] != null) set.ledgers[i].OnGenerationChanged();
            caughtUp = false;
            for (int i = 0; i < queue.Length; i++) queue[i] = null;
            qHead = 0;
            qCount = 0;
            qOff = 0;
        }

        /// <summary>Test: the packets of _TestBuildPackets arrive.</summary>
        public void _TestFeed()
        {
            Init();
            for (int i = 0; i < testPacketCount; i++) ApplyPacket(testPackets[i], set.Generation());
            caughtUp = true;
        }

        /// <summary>Test: the packets of _TestBuildPackets arrive as over the network (kept a little per frame).</summary>
        public void _TestQueue()
        {
            Init();
            for (int i = 0; i < testPacketCount; i++) Enqueue(testPackets[i], set.Generation());
            caughtUp = true;
            ScheduleApply();
        }

        /// <summary>Test: like _TestQueue, but nothing is kept until _ApplyQueued is called (timing).</summary>
        public void _TestQueueManual()
        {
            Init();
            for (int i = 0; i < testPacketCount; i++) Enqueue(testPackets[i], set.Generation());
        }

        [System.NonSerialized] public int testLedger;
        [System.NonSerialized] public byte[] testBytes;
        [System.NonSerialized] public int[] testKeys;

        /// <summary>Test: a ReceiveLines event from another player.</summary>
        public void _TestReceiveLines()
        {
            ReceiveLines(testLedger, set.Generation(), testBytes);
        }

        /// <summary>Test: a ReceiveErase event from another player.</summary>
        public void _TestReceiveErase()
        {
            ReceiveErase(testLedger, set.Generation(), testKeys);
        }
    }
}
