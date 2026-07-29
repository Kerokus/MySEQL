using myseq.Properties;
using Structures;
using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Windows.Forms;

namespace myseq
{
    public class MobsTimers
    {
        private readonly Hashtable mobsTimer = new Hashtable();    // All spawns

        public Hashtable mobsTimer2 = new Hashtable();   // Only those that re-spawned at least once^

        private string mapName;

        internal bool MustSave;

        private DateTime LastSaveTime = DateTime.Now;

        // Spawns seen during the current update, held until we know how many arrived at once.
        private readonly List<Spawninfo> pendingSpawns = new List<Spawninfo>();

        // A real zone does not respawn en masse. When this many spawns arrive in a single
        // update it is a re-registration -- zoning, or the client having evicted live mobs
        // after a truncated update -- and the positions in it are wherever each mob had
        // roamed to, not spawn points. Minting points from those is what poisons the timers:
        // measured in Crushbone, 68% of all spawn points came from these bursts.
        private const int MassReRegisterThreshold = 20;

        public int SuppressedBursts { get; private set; }

        public void SetComponents(EQMap map)
        {
            // Reset the Mob Timers for the New Zone
            map.EnterMap += EnterMap;
            map.ExitMap += ExitMap;
        }

        public Hashtable GetRespawned() => mobsTimer2;

        // Used when the mouse is hovered over a timer (for the detail display)

        public Spawntimer Find(float delta, float x, float y)
        {
            foreach (Spawntimer st in mobsTimer2.Values)
            {
                var stXdelta = (st.Location.X < x + delta) && (st.Location.X > x - delta);
                var stY_delta = (st.Location.Y < y + delta) && (st.Location.Y > y - delta);

                if (!st.Filtered && stXdelta && stY_delta)
                {
                    return st;
                }
            }
            return null;
        }

        // Remove all spawns

        private void ExitMap(EQMap map)
        {
            ResetTimers();
            mapName = "";
        }

        // Remove all spawns

        public void EnterMap(EQMap map)
        {
            ResetTimers();
            mapName = map.eq.Shortname;
            LoadTimers();
        }

        // kill the timers

        public void ResetTimers()
        {
            pendingSpawns.Clear();

            mobsTimer.Clear();

            ArrayList delTimerItems = new ArrayList();

            foreach (Spawntimer st in mobsTimer2.Values)
            {
                if (!st.Sticky)
                {
                    delTimerItems.Add(st);
                }
            }

            foreach (Spawntimer sp in delTimerItems)
            {
                mobsTimer2.Remove(sp.ZoneSpawnLoc);
            }
        }

        public void ResetAllTimers()
        {
            pendingSpawns.Clear();
            mobsTimer.Clear();
            mobsTimer2.Clear();
        }

        public void ClearSavedTimers()
        {
            ResetAllTimers();

            var timerfile = FileOps.CombineTimer(mapName);

            if (!Directory.Exists(Settings.Default.TimerDir))
            {
                return;
            }

            FileOps.DeleteFile(timerfile);
        }

        // Add a new spawn, or do a re-spawn
        public void Spawn(Spawninfo si)
        {
            try
            {
                // Ignore irrelevant entities
                if (si.IsPlayer || IsIgnoredMob(si))
                {
                    return;
                }
                // If made it this far, then it is a mob that can perform alerts for proximity checks.

                si.alertMob = true;

                si.SpawnLoc = $"{si.Y:f3},{si.X:f3}";

                si.ZoneSpawnLoc = $"{mapName.ToLower()}{si.SpawnLoc}";

                // Defer the decision: a spawn only tells us about a spawn point if it arrived
                // on its own. EndUpdateCycle() commits these once the update size is known.
                pendingSpawns.Add(si);
            }
            catch (Exception ex) { LogLib.WriteLine($"Error creating new SPAWNTIMER for {si.Name}: ", ex); }
        }

        // Called once per completed server update, after every spawn in it has been handed to
        // Spawn(). Isolated arrivals are genuine spawns and define/refresh a spawn point; a mass
        // arrival is a re-registration and is dropped, so it can neither mint a bogus point nor
        // be miscounted as a respawn.
        public void EndUpdateCycle()
        {
            try
            {
                if (pendingSpawns.Count >= MassReRegisterThreshold)
                {
                    SuppressedBursts++;
                    if (Settings.Default.MaxLogLevel > 0)
                    {
                        SpawnTimerLog($"Ignored re-registration of {pendingSpawns.Count} spawns "
                                      + "(not respawns - positions are wherever each mob had roamed to)");
                    }
                    return;
                }

                foreach (Spawninfo si in pendingSpawns)
                {
                    if (mobsTimer.ContainsKey(si.ZoneSpawnLoc))
                    {
                        // Process a true re-spawn
                        TrueRespawn(si);
                    }
                    else
                    {
                        // First spawn ever
                        FirstSpawn(si);
                    }
                }
            }
            catch (Exception ex) { LogLib.WriteLine("Error in EndUpdateCycle(): ", ex); }
            finally { pendingSpawns.Clear(); }
        }
        private bool IsIgnoredMob(Spawninfo si)
        {
            return si.Race == 141 || si.Race == 533 || si.Race == 376 || si.Type == 2 || si.Type == 3 ||
                   si.isLDONObject || si.isEventController || si.isPet || si.isMerc || si.isFamiliar ||
                   si.isMount || si.Name.StartsWith("_");
        }

        private void FirstSpawn(Spawninfo si)
        {
            Spawntimer st = new Spawntimer(si, DateTime.Now)
            {
                Zone = mapName
            };

            try
            {
                mobsTimer.Add(si.ZoneSpawnLoc, st);

                if (Settings.Default.MaxLogLevel > 0)
                {
                    SpawnTimerLog($"Added Spawn: {si.SpawnLoc} Name: {si.Name}");
                }
            }
            catch (Exception ex)
            {
                LogLib.WriteLine($"Error adding new SPAWNTIMER for {si.Name}: ", ex);
                throw;
            }
        }

        private void TrueRespawn(Spawninfo si)
        {
            LogSpawns($"[SPAWN] Loc: {si.SpawnLoc} Name: {si.Name}");

            Spawntimer st = (Spawntimer)mobsTimer[si.ZoneSpawnLoc];

            Spawntimer st2 = null;

            if (mobsTimer2.ContainsKey(si.ZoneSpawnLoc))
            {
                st2 = (Spawntimer)mobsTimer2[si.ZoneSpawnLoc];
            }

            string log;

            if (st2 != null)
            {
                log = st2.ReSpawn(si.Name);
                // since we updated from st2, update st values
                st.LastSpawnName = st2.LastSpawnName;
                st.SpawnCount = st2.SpawnCount;
                st.SpawnTimer = st2.SpawnTimer;
                st.NextSpawnDT = st2.NextSpawnDT;
                st.NextSpawnStr = st2.NextSpawnStr;
                st.SpawnTimeDT = st2.SpawnTimeDT;
                st.SpawnTimeStr = st2.SpawnTimeStr;
                st.AllNames = st2.AllNames;
                st.KillTimeDT = st2.KillTimeDT;
                st.KillTimeStr = st2.KillTimeStr;
            }
            else
            {
                log = st.ReSpawn(si.Name);
            }

            if (Settings.Default.MaxLogLevel > 0)
            {
                SpawnTimerLog($"Found Spawn: {si.SpawnLoc} Name: {si.Name} Timer {log} ");
            }

            AddRespawned(si, st);
        }

        private void AddRespawned(Spawninfo si, Spawntimer st)
        {
            if (st.SpawnCount > 1 && st.SpawnTimer > 10)
            {
                // The mob was known to spawn once, and is now re-spawning for the first
                // time... so copy it to the other hash
                if (!mobsTimer2.ContainsKey(si.ZoneSpawnLoc))
                {
                    mobsTimer2.Add(si.ZoneSpawnLoc, st);
                }

                MustSave = true;
            }
        }

        // We're pretty positive that the mob has been processed before, here.
        // This updates KillTime and NextSpawn.
        public void Kill(Spawninfo mob)

        {
            if (Settings.Default.SaveSpawnLogs || (mapName.Length > 0))
            {
                LogSpawns($"[KILL] Loc: {mob.SpawnLoc} Name: {mob.Name}");
            }

            if (mobsTimer.ContainsKey(mob.ZoneSpawnLoc))
            {
                Spawntimer stold = (Spawntimer)mobsTimer[mob.ZoneSpawnLoc];

                var log = stold.Kill(DateTime.Now);

                // update mobsTimer2 also with kill info
                if (mobsTimer2.ContainsKey(stold.ZoneSpawnLoc))
                {
                    Spawntimer st2 = (Spawntimer)mobsTimer2[stold.ZoneSpawnLoc];

                    st2.KillTimeDT = stold.KillTimeDT;
                    st2.KillTimeStr = stold.KillTimeStr;
                    st2.NextSpawnDT = stold.NextSpawnDT;
                    st2.NextSpawnStr = stold.NextSpawnStr;
                }

                if (log != string.Empty && Settings.Default.MaxLogLevel > 0)
                {
                    SpawnTimerLog($"Updating Kill Time for Spawn: {mob.SpawnLoc} Name: {mob.Name} Killed: {log}");
                }
            }

            MustSave = true;
        }

        // Add new spawns to the list, or update changed spawns.
        // Also misused to save the spawn list occasionally
        public void UpdateList(ListViewPanel SpawnTimerList)
        {
            try
            {
                foreach (Spawntimer st in mobsTimer2.Values)
                {
                    // GetListItem() refreshes the row in place and returns non-null only for a
                    // row that is not in the ListView yet.
                    ListViewItem stItem = st.GetListItem();

                    if (stItem == null)
                    {
                        continue;
                    }

                    // Contain the failure to the one row: this used to be inside the loop-wide
                    // try, so a single bad Add skipped every remaining timer's refresh for that
                    // tick and the whole list went stale.
                    try
                    {
                        SpawnTimerList.listView.Items.Add(stItem);
                    }
                    catch (Exception ex) { LogLib.WriteLine($"Error adding spawn timer row for {st.LastSpawnName}: ", ex); }
                }
            }
            catch (Exception ex) { LogLib.WriteLine("Error in ProcessSpawnTimer(): ", ex); }

            if (MustSave && DateTime.Now.Subtract(LastSaveTime).TotalSeconds > 60)
            {
                SaveTimers();
            }
        }

        // Diagnostics from the spawn/eviction path. Routed through the SpawnTimer log because
        // that one is gated on MaxLogLevel > 0 and so is visible with default settings --
        // LogLevel.Debug messages are silently dropped unless the user raises the log level,
        // which made the sweep guard impossible to observe.
        public void Note(string msg) => SpawnTimerLog(msg);

        private void SpawnTimerLog(string msg)
        {
            if (Settings.Default.MaxLogLevel > 0)
            {
                LogToFile("SpawnTimer.txt", msg);
            }
        }

        private void LogSpawns(string msg)
        {
            if (Settings.Default.SaveSpawnLogs && mapName.Length >= 3)
            {
                var logFileName = $"spawns-{DateTime.Now:MM-dd-yyyy}-{mapName}.txt";
                LogToFile(logFileName, $"[{DateTime.Now:MM/dd/yyyy HH:mm:ss.ff}] {msg}");
            }
        }

        private void LogToFile(string fileName, string msg)
        {
            using (var fs = new FileStream(FileOps.CombineLog(fileName), FileMode.Append, FileAccess.Write, FileShare.ReadWrite))
            using (var outLog = new StreamWriter(fs))
            {
                outLog.WriteLine(msg);
            }
        }

        // Loads timers from a file for the current map

        public void LoadTimers()
        {
            if (!string.IsNullOrEmpty(mapName) && Settings.Default.saveSpawnTimers && !Voidmaps)
            {
                var timerfile = FileOps.CombineTimer(mapName);

                if (File.Exists(timerfile))
                {
                    foreach (var line in File.ReadAllLines(timerfile))
                    {
                        TimersFileLines(line);
                    }
                }
            }
        }

        private void TimersFileLines(string line)
        {
            var count = 0;
            try
            {
                Spawntimer st = new Spawntimer(line)
                {
                    Zone = mapName.ToLower()
                };

                st.ZoneSpawnLoc = st.Zone + st.SpawnLoc;

                count++;

                if (mobsTimer.ContainsKey(st.ZoneSpawnLoc))

                {
                    // We already know about this mob. Copy some of the information.

                    GetKnownMobInfo(st);
                }
                else if (st.SpawnCount > 1)
                {
                    SetNewMobTimeInfo(st);

                    mobsTimer.Add(st.ZoneSpawnLoc, st);
                }
            }
            catch (Exception ex) { LogLib.WriteLine($"Error in LoadTimers(), processing line:\r\n{line}", ex); }

            LogLib.WriteLine($"Spawns read: {count}", LogLevel.Debug);
        }

        private void SetNewMobTimeInfo(Spawntimer st)
        {
            if (st.SpawnTimer > 10)
            {
                TimeSpan Diff = new TimeSpan(0, 0, 0, st.SpawnTimer);

                if (DateTime.Now > st.KillTimeDT.Add(Diff))
                {
                    st.KillTimeDT = DateTime.MinValue;
                }

                if (DateTime.Now > st.NextSpawnDT)

                {
                    st.NextSpawnDT = DateTime.MinValue;

                    st.KillTimeDT = DateTime.MinValue;

                    st.NextSpawnStr = "";
                }

                mobsTimer2.Add(st.ZoneSpawnLoc, st);
            }
        }

        private void GetKnownMobInfo(Spawntimer st)
        {
            Spawntimer oldTimer = (Spawntimer)mobsTimer[st.ZoneSpawnLoc];

            // check if we add names in the merge.  If so, make sure we save.
            var startlen = oldTimer.AllNames.Length;
            oldTimer.Merge(st);
            if (oldTimer.AllNames.Length > startlen)
            {
                MustSave = true;
            }

            if (oldTimer.SpawnCount > 1 && oldTimer.SpawnTimer > 10 && !mobsTimer2.ContainsKey(oldTimer.ZoneSpawnLoc))
            {
                mobsTimer2.Add(oldTimer.ZoneSpawnLoc, oldTimer);
            }
        }

        // Saves timers to a file for the current map
        private void SaveTimers()
        {
            var timerFile = FileOps.CombineTimer(mapName);

            // Check if saving timers is enabled and the map name is valid
            if (!Settings.Default.saveSpawnTimers || mapName.Length < 3)
            {
                return;
            }

            // If void maps, delete the timer file and exit
            if (Voidmaps)
            {
                MustSave = false;
                FileOps.DeleteFile(timerFile);
                return;
            }

            try
            {
                MustSave = false;
                LastSaveTime = DateTime.Now;

                // Only proceed if there are timers to save
                if (mobsTimer2.Count > 0)
                {
                    var count = 0;

                    // Count valid spawn timers for the current map
                    foreach (Spawntimer st in mobsTimer2.Values)
                    {
                        if (st.SpawnTimer > 10 && string.Equals(st.Zone, mapName, StringComparison.OrdinalIgnoreCase))
                        {
                            count++;
                        }
                    }

                    // If there are valid timers, save them to the file
                    if (count > 0)
                    {
                        using (StreamWriter sw = new StreamWriter(File.Open(timerFile, FileMode.Create)))
                        {
                            foreach (Spawntimer st in mobsTimer2.Values)
                            {
                                if (st.SpawnTimer > 10 && string.Equals(st.Zone, mapName, StringComparison.OrdinalIgnoreCase))
                                {
                                    sw.WriteLine(st.GetAsString());
                                }
                            }
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                LogLib.WriteLine("Error in SaveTimers():", ex);
            }
        }

        internal bool Voidmaps => mapName == "clz" || mapName == "default" || mapName == "bazaar" || mapName.Contains("guild") || mapName == "poknowledge" || mapName == "nexus";
    }
}