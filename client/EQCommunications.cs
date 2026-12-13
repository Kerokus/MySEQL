// Class Files

using myseq;
using System;
using System.Collections.Generic;
using System.Windows.Forms;

namespace Structures

{
    public class EQCommunications
    {
        private const string ServConErr = "Server Connection Error";

        // Variables to store any incomplete packets till the next chunk arrives.
        private int incompleteCount = 0;

        private bool RequestPending;

        private CSocketClient pSocketClient;

        // Processing stuff-
        public ProcessInfo CurrentProcess { get; private set; } = new ProcessInfo(0, "");

        private int processcount;
        public List<ProcessInfo> ColProcesses { get; } = new List<ProcessInfo>();

        private bool update_hidden;

        private bool mbGetProcessInfo;
        private bool send_process;

        private int numPackets; // Total Packets expected

        private int numProcessed; // No. of Packets already processed

        private int spawnsThisUpdate;     // Spawn packets delivered by the update being assembled

        // A truncated update must not drive the two-strike eviction in EQData.CheckMobs(): every
        // spawn missing from it takes a strike, so two short updates in a row evict live mobs
        // wholesale. They then re-register at whatever position they had roamed to, minting bogus
        // spawn points and wrecking the respawn timers.
        private const int MinMobsForSweepGuard = 20;

        // Sizes of the last few completed updates that actually carried spawns. "Is this update
        // truncated?" is judged against the recent peak rather than a forced-sweep counter: an
        // earlier attempt forced a sweep after 3 consecutive skips, which under chronic truncation
        // guaranteed a mass eviction every 4th update -- the very thing the guard exists to
        // prevent. A rolling window self-heals instead: if the zone genuinely shrinks, the old peak
        // ages out within RecentWindow updates and sweeps resume on their own.
        //
        // Empty updates must never enter this window. Recording them was the whole failure: the
        // server routinely returns a run of updates carrying no spawns at all (it reads nothing
        // while the game rebuilds its spawn manager), RecentWindow of those in a row drove the peak
        // to 0, the "expected < MinMobsForSweepGuard" escape hatch then fired, and the very next
        // sweep evicted the entire zone. The log shows that shape 40 times over -- exactly ten
        // "sweep SKIPPED ... delivered 0" lines followed by "sweep EVICTED 336 spawns".
        private const int RecentWindow = 10;

        private readonly int[] recentDelivered = new int[RecentWindow];

        private int recentIndex;

        private readonly byte[] incompletebuffer = new byte[2048];

        private readonly EQData eq;
        private readonly MainForm f1;

        public int NewProcessID { get; set; }

        public void UpdateHidden(bool state)
        {
            update_hidden = state;
        }

        public EQCommunications(EQData eq, MainForm f1)
        {
            this.eq = eq;
            this.f1 = f1;
        }

        public void StopListening()
        {
            try
            {
                RequestPending = false;
                numPackets = numProcessed = 0;
                pSocketClient?.Disconnect();
                pSocketClient = null;
            }
            catch (Exception pException) { LogLib.WriteLine($"Error: StopListening: {pException.Message}"); }
        }

        public bool ConnectToServer(string ServerAddress, int ServerPort, bool errMsg = true)

        {
            try
            {
                pSocketClient?.Disconnect();

                // Instantiate a CSocketClient object
                pSocketClient = new CSocketClient(100000,
                    MessageHandlerClient,
                    CloseHandler
                    );

                // Establish a connection to the server
                mbGetProcessInfo = true;
                pSocketClient.Connect(ServerAddress, ServerPort);

                return true;
            }
            catch (Exception pException)
            {
                var msg = $"{ServConErr} {pException.Message}";
                LogLib.WriteLine(msg);
                if (errMsg)
                {
                    MessageBox.Show(
                        msg
                        + "\r\nTry selecting a different server!",
                        ServConErr,
                        MessageBoxButtons.OK,
                        MessageBoxIcon.Error);
                }
                return false;
            }
        }

        //********************************************************************
        private void MessageHandlerClient(CSocketClient pSocket, int iNumberOfBytes)
        {
            ProcessPacket(pSocket.GetRawBuffer, iNumberOfBytes);
        }

        private void CloseHandler(CSocketClient pSocket)
        {
            if (f1 == null)
            {
                StopListening();
                return;
            }
            f1.StopListening();
        }

        //********************************************************************
        public void Tick()
        {
            int Request;

            try
            {
                if (!RequestPending)
                {
                    if (NewProcessID > 0 && !mbGetProcessInfo)
                    {
                        if (!send_process)
                        {
                            // We have a request to change the process

                            Request = (int)RequestTypes.SET_PROCESSINFO;
                            SendData(BitConverter.GetBytes(Request));
                            send_process = true;
                        }
                        else
                        {
                            SendData(BitConverter.GetBytes(NewProcessID));
                            send_process = false;
                            NewProcessID = 0;
                            mbGetProcessInfo = true;
                        }
                    }
                    else
                    {
                        RequestPending = true;
                        Request = (int)(RequestTypes.ZONE
                                        | RequestTypes.PLAYER
                                        | RequestTypes.TARGET
                                        | RequestTypes.MOBS
                                        | RequestTypes.GROUND_ITEMS
                                        | RequestTypes.WORLD);

                        if (mbGetProcessInfo && NewProcessID == 0)
                        {
                            mbGetProcessInfo = false;
                            Request |= (int)RequestTypes.GET_PROCESSINFO;
                        }

                        SendData(BitConverter.GetBytes(Request));
                    }
                }
            }
            catch (Exception ex) { LogLib.WriteLine("Error: timPackets_Tick: ", ex); }
        }

        private void SendData(byte[] data) => pSocketClient.Send(data);

        public void CharRefresh()
        {
            if (pSocketClient != null)
            {
                mbGetProcessInfo = true;
            }
        }

        public void SwitchCharacter(int CharacterIndex)
        {
            if (ColProcesses.Count >= CharacterIndex)
            {
                ProcessInfo PI = ColProcesses[CharacterIndex - 1];
                if (PI?.ProcessID > 0)
                {
                    NewProcessID = PI.ProcessID;
                }
            }
        }

        public bool CanSwitchChars() => NewProcessID == 0 && !mbGetProcessInfo;

        private void ProcessPacket(byte[] packet, int bytes)
        {
            var offset = 0;

            const int SIZE_OF_PACKET = 103; // EQL: 100 base + 2 bytes (secondary/tertiary class) + 1 byte (rare flag)

            try
            {
                if (bytes > 0)
                {
                    // we have received some bytes, check if this is the beginning of a new packet or a chunk of an existing one.

                    offset = CheckStart(packet);

                    eq.BeginProcessPacket(); //clears spawn&ground arrays

                    for (; offset + SIZE_OF_PACKET <= bytes; offset += SIZE_OF_PACKET)
                    {
                        Spawninfo si = new Spawninfo();

                        if (offset < 0)
                        {
                            // copy the missing chunk of the incomplete packet to the incomplete packet buffer
                            try
                            {
                                PacketCopy(packet, SIZE_OF_PACKET);
                            }
                            catch (Exception ex) { LogLib.WriteLine("Error: ProcessPacket: Copy Incomplete packet buffer: ", ex); }
                            incompleteCount = 0;
                            if (incompletebuffer.Length == 0)
                            {
                                numPackets = 0;
                                break;
                            }
                            si.Frombytes(incompletebuffer, 0);
                        }
                        else
                        {
                            si.Frombytes(packet, offset);
                        }

                        numProcessed++;
                        ProcessPacket(si);
                    }

                    eq.ProcessSpawnList(f1.SpawnList);
                    eq.ProcessGroundItemList(f1.GroundItemList);
                }
            }
            catch (Exception ex) { LogLib.WriteLine("Error: ProcessPacket: ", ex); }

            ProcessedPackets(packet, bytes, offset);
        }

        private void ProcessPacket(Spawninfo si)
        {
            // SPAWN  // si.flags == 0
            // Target // si.flags == 1
            //  MAP   // si.flags == 4
            // GROUND // si.flags == 5
            //ProcInfo// si.flags == 6
            //World//    si.flags == 8
            // PLAYER // si.flags == 253

            switch (si.flags)
            {
                case PacketType.Zone:

                    f1.ProcessMap(si);

                    break;

                case PacketType.Player:

                    eq.ProcessGamer(si, f1);

                    break;

                case PacketType.GroundItem:

                    eq.ProcessGroundItems(si);

                    break;

                case PacketType.Target:

                    eq.ProcessTarget(si);

                    break;

                case PacketType.World:

                    eq.ProcessWorld(si);

                    break;

                case PacketType.Spawn:

                    spawnsThisUpdate++;

                    eq.ProcessSpawns(si, update_hidden);

                    break;

                case PacketType.GetProcessInfo:

                    ProcessProcessInfo(si);
                    break;

                default:

                    LogLib.WriteLine("Unknown Packet Type: " + si.flags.ToString(), LogLevel.Warning);

                    break;
            }
        }

        private void PacketCopy(byte[] packet, int SIZE_OF_PACKET)
        {
            if (incompleteCount > 0 && packet.Length > 0)
            {
                Array.Copy(packet, 0, incompletebuffer, incompleteCount, SIZE_OF_PACKET - incompleteCount);
            }
        }

        private int CheckStart(byte[] packet)
        {
            int offset;
            if (numPackets == 0)
            {
                // The first word in the data stream is the number of packets

                numPackets = BitConverter.ToInt32(packet, 0);
                offset = 4;
                StartNewPackets();
            }
            else
            {
                // We havent finished processing packets, so check if we have any extra bytes stored in our incomplete buffer.

                offset = -incompleteCount;
            }

            return offset;
        }

        private void ProcessProcessInfo(Spawninfo si)
        {
            ProcessInfo ProcInfo = new ProcessInfo(si.SpawnID, si.Name);

            if (si.SpawnID == 0)
            {
                ProcInfo.SCharName = "";
                CurrentProcess = ProcInfo;
            }
            else
            {
                processcount++;

                while (ColProcesses.Count > 0 && ColProcesses.Count >= processcount)
                {
                    ColProcesses.Remove(ColProcesses[ColProcesses.Count - 1]);
                }

                ColProcesses.Add(ProcInfo);

                f1.ShowCharsInList(si, ProcInfo);
            }
        }

        private void StartNewPackets() => processcount = 0;

        private void ProcessedPackets(byte[] packet, int bytes, int offset)
        {
            if (numProcessed < numPackets)
            {
                if (offset < bytes)
                {
                    // Copy unprocessed bytes into the incomplete buffer
                    IncompleteCopy(packet, bytes, offset);
                }
            }
            else
            {
                // Finished proceessing the request
                var delivered = spawnsThisUpdate;

                FinalizeProcess();

                // Always reconcile: ground items age, rows queued for removal are dropped, and the
                // spawn timers get their end-of-update commit. Only the two-strike eviction of
                // spawns missing from this update is gated -- skipping the whole call meant spawns
                // seen during a truncated update sat uncommitted in the timer's pending list and
                // were then committed as one oversized batch, which the burst filter threw away.
                eq.CheckMobs(f1.SpawnList, f1.GroundItemList, SweepIsSafe(delivered));

                f1.MapConInvalidate();
            }
        }

        // Decide whether this update is complete enough to expire missing spawns from.
        private bool SweepIsSafe(int delivered)
        {
            // Zoning legitimately swaps the whole spawn list, so the new zone's smaller update
            // must still be allowed to retire the old zone's mobs.
            if (eq.Zoning)
            {
                RecordDelivered(delivered);
                return true;
            }

            // An update carrying no spawns says nothing about which mobs are still there, so it
            // neither sweeps nor enters the window -- see the RecentWindow comment. (With nothing
            // tracked there is nothing to protect, so let it through and keep the guard quiet.)
            if (delivered == 0)
            {
                if (eq.MobCount == 0)
                {
                    return true;
                }

                eq.MobsTimers.Note($"sweep SKIPPED: update carried no spawns at all, {eq.MobCount} tracked");
                return false;
            }

            var expected = RecentPeak();

            RecordDelivered(delivered);

            if (expected < MinMobsForSweepGuard || delivered * 2 >= expected)
            {
                return true;
            }

            eq.MobsTimers.Note($"sweep SKIPPED: update delivered {delivered} spawns, recent peak "
                               + $"{expected}, {eq.MobCount} tracked - treating it as truncated");
            return false;
        }

        private void RecordDelivered(int delivered)
        {
            recentDelivered[recentIndex % RecentWindow] = delivered;
            recentIndex++;
        }

        private int RecentPeak()
        {
            var peak = 0;

            foreach (var count in recentDelivered)
            {
                if (count > peak)
                {
                    peak = count;
                }
            }

            return peak;
        }

        private void FinalizeProcess()
        {
            RequestPending = false;
            update_hidden = false;

            numPackets = numProcessed = 0;
            spawnsThisUpdate = 0;

            incompleteCount = 0;
            // Make sure that the incomplete buffer is actually empty
            if (incompletebuffer.Length > 0)
            {
                for (var pp = 0; pp < incompletebuffer.Length; pp++)
                {
                    incompletebuffer[pp] = 0;
                }
            }
        }

        private void IncompleteCopy(byte[] packet, int bytes, int offset)
        {
            incompleteCount = bytes - offset;

            try
            {
                Array.Copy(packet, offset, incompletebuffer, 0, incompleteCount);
            }
            catch (Exception ex)
            {
                LogLib.WriteLine("Error: ProcessPacket(): Copy to Incomplete Buffer: ", ex);
                LogLib.WriteLine($"Packet Size: {packet.Length} Offset: {offset}");
                LogLib.WriteLine($"Buffer Size: {incompletebuffer.Length} Incomplete Size: {incompleteCount}");
            }
        }

        internal void ProcessClear() => ColProcesses.Clear();
    }
}