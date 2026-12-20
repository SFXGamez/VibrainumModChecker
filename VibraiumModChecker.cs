using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Text;
using BepInEx;
using Photon.Pun;
using UnityEngine;

namespace VibraiumModChecker
{
    [BepInPlugin("com.il1kepokemon.vibraiummodchecker", "Vibraium Mod Checker", "1.0.0")]
    public class VibraiumPlugin : BaseUnityPlugin
    {
        public const string Author = "IL1kePokemon";
        public const string BuildTag = "r32-lagsafe";

        private bool show = false;
        private Rect window = new Rect(30, 30, 580, 470);
        private int tab = 0;
        private readonly string[] tabNames = { "PLAYER", "MODS", "BUTTONS", "PLATFORM", "FPS" };
        private Vector2 playerScroll, tabScroll;
        private int selectedActor = -1;

        private readonly List<VRRig> rigs = new List<VRRig>();
        private float nextRefresh;

        private static readonly Dictionary<string, string> KnownModKeys = new Dictionary<string, string>
        {
            { "genesis", "Genesis Menu" },
            { "ElDorado", "El Dorado Menu" },
            { "cheese is gouda", "Mod menu (cheese is gouda)" },
            { "obsidianmc", "Obsidian Menu" },
            { "goldentrophy", "Golden Trophy Menu" },
            { "void", "Void Menu" },
            { "violetpaiduser", "Violet Menu" },
            { "colour", "Colour-changing mod" },
            { "MonkeMenu", "Monke Menu" },
        };

        static readonly Color Cyan     = new Color(0.10f, 1.00f, 0.35f, 1f);
        static readonly Color CyanDim  = new Color(0.04f, 0.50f, 0.18f, 1f);
        static readonly Color Ice      = new Color(0.80f, 1.00f, 0.84f, 1f);
        static readonly Color Gold     = new Color(1.00f, 0.72f, 0.10f, 1f);
        static readonly Color Red      = new Color(1.00f, 0.23f, 0.19f, 1f);
        static readonly Color Panel    = new Color(0.00f, 0.02f, 0.01f, 0.94f);
        static readonly Color PanelHi  = new Color(0.02f, 0.22f, 0.08f, 0.95f);

        private GUISkin skin;
        private Texture2D reactorTex;
        private GUIStyle keyStyle, valStyle, headStyle, titleStyle, subStyle, footStyle;
        private GUIStyle tabOff, tabOn, listOff, listOn;

        BepInEx.Configuration.ConfigEntry<bool> setSound, setFx, setMove, setAlarm, setLaser, setNotify, setPlat, setAuto;
        bool gunEnabled;

        void Awake()
        {
            setSound = Config.Bind("Settings", "SoundEffects", true, "Menu sounds");
            setFx    = Config.Bind("Settings", "VisualEffects", true, "Glow halo, orbiting sparks and hologram grid");
            setMove  = Config.Bind("Settings", "MovementChecks", true, "Flag players with impossible speed, flying or long arms");
            setAlarm = Config.Bind("Settings", "AlertSound", true, "Siren when a mod menu or suspect player is spotted");
            setLaser = Config.Bind("Settings", "LaserSight", true, "Show the laser beam on the selector gun");
            setNotify = Config.Bind("Settings", "Notifications", true, "Pop-up notifications (hacker alerts, room info)");
            setAuto = Config.Bind("Settings", "AutoReport", false, "Automatically report a player who stays under MDC 10 with hard evidence (max 3 per session). Off by default.");
            setPlat = Config.Bind("Settings", "PlatformPrediction", true, "Show where a player's platform will be when they look like they use a platforms mod");

            Logger.LogInfo("Vibraium Mod Checker by " + Author + " loaded [build " + BuildTag + "]. Left X toggles the wrist menu; Insert/F1 toggles the PC window; "
                + "F2 = rig dump, F3 = network dump (or hold both grips + press left Y). Room state is also logged automatically.");
            try { InitMenuFile(); }
            catch (Exception e) { Logger.LogWarning("Menu label file: " + e.Message); }
        }

        private bool keysBroken;

        void HandleKeys()
        {
            if (keysBroken) return;
            try
            {
                if (Input.GetKeyDown(KeyCode.Insert) || Input.GetKeyDown(KeyCode.F1)) show = !show;
                if (Input.GetKeyDown(KeyCode.F2)) DumpRig(Selected());
                if (Input.GetKeyDown(KeyCode.F3)) DumpNet();
                if (Input.GetKeyDown(KeyCode.F4)) DumpPlatform();
            }
            catch (Exception e)
            {
                keysBroken = true;
                Logger.LogWarning("Legacy Input unavailable (" + e.GetType().Name + "); using IMGUI key events instead. " + e.Message);
            }
        }

        void Update()
        {
            HandleKeys();
        }

        void ScanTick()
        {
            float inst = 1f / Mathf.Max(Time.unscaledDeltaTime, 0.0001f);
            localFps = Mathf.Lerp(localFps, inst, 0.05f);

            if (Time.unscaledTime >= nextRefresh)
            {
                nextRefresh = Time.unscaledTime + 0.5f;
                RefreshRigs();
            }
            try { CrownTick(); } catch (Exception e) { if (!crownErr) { crownErr = true; Logger.LogWarning("CrownTick: " + e.Message); } }
            try { MoveTick(); } catch (Exception e) { if (!moveErr) { moveErr = true; Logger.LogWarning("MoveTick: " + e.Message); } }

            try
            {
                var cp = ControllerInputPoller.instance;
                if (cp != null)
                {
                    bool y = cp.leftControllerSecondaryButton;
                    if (y && !prevY && cp.leftControllerGripFloat > 0.8f && cp.rightControllerGripFloat > 0.8f)
                    {
                        DumpNet();
                        DumpRig(Selected());
                        DumpPlatform();
                    }
                    prevY = y;
                }
            }
            catch (Exception e) { Logger.LogWarning("Controller shortcut: " + e.Message); }

            try { AutoDiag(); }
            catch (Exception e) { Logger.LogWarning("AutoDiag: " + e.Message); }

            try { UpdatePropCounts(); }
            catch (Exception e) { Logger.LogWarning("Prop scan: " + e.Message); }

            try { NetTick(); }
            catch (Exception e) { Logger.LogWarning("Net tick: " + e.Message); }

            try { LogEventCodes(); }
            catch (Exception e) { Logger.LogWarning("Event code log: " + e.Message); }

            try
            {
                if (menuFilePath != null && Time.unscaledTime >= nextMenuCheck)
                {
                    nextMenuCheck = Time.unscaledTime + 5f;
                    if (System.IO.File.GetLastWriteTimeUtc(menuFilePath) != menuFileStamp) LoadMenuFile();
                }
            }
            catch (Exception e) { Logger.LogWarning("Menu label reload: " + e.Message); }

            try
            {
                if (!platformProbed)
                {
                    int remote = 0;
                    foreach (var r in rigs) if (r != null && !r.isOfflineVRRig) remote++;
                    if (remote >= 2)
                    {
                        if (probeAt < 0f) probeAt = Time.unscaledTime + 8f;
                        else if (Time.unscaledTime >= probeAt) { platformProbed = true; DumpPlatform(); }
                    }
                }
            }
            catch (Exception e) { Logger.LogWarning("Platform probe: " + e.Message); }
        }

        static float localFps = 60f;

        private string rigSources = "not scanned yet";

        int dupesDropped;

        static bool IsLocalCopy(VRRig r, string myId, string myName)
        {
            foreach (var n in new[] { "isLocal", "IsLocal", "isMyPlayer", "isOwnerLocal" })
            {
                var v = Member(r, n);
                if (v is bool b && b) return true;
            }
            var np = NetPlayerOf(r);
            var loc = Member(np, "IsLocal", "isLocal");
            if (loc is bool lb && lb) return true;
            if (myId.Length > 0)
            {
                string id = UserIdOf(r);
                if (id != "n/a" && string.Equals(id, myId, StringComparison.OrdinalIgnoreCase)) return true;
            }
            if (myName.Length > 0 && ActorOf(r) < 0 && string.Equals(NameOf(r), myName, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        void RefreshRigs()
        {
            var found = new List<VRRig>();
            int nLocal = 0, nScene = 0, nInactive = 0, nInactiveWithActor = 0, nParent = 0;
            try
            {
                var off = Member(GorillaTagger.Instance, "offlineVRRig") as VRRig;
                if (off != null) { found.Add(off); nLocal = 1; }

                foreach (var r in UnityEngine.Object.FindObjectsByType<VRRig>(FindObjectsInactive.Include, FindObjectsSortMode.None))
                {
                    if (r == null) continue;
                    nScene++;
                    bool active = r.gameObject.activeInHierarchy;
                    if (!active)
                    {
                        nInactive++;
                        if (!r.isOfflineVRRig && ActorOf(r) >= 0) nInactiveWithActor++;
                    }
                    if ((active || r.isOfflineVRRig) && !found.Contains(r)) found.Add(r);
                }

                var list = Member(GorillaParent.instance, "vrrigs", "vrrigDict", "rigs", "allRigs");
                if (list is System.Collections.IEnumerable en && !(list is string))
                    foreach (var item in en)
                    {
                        var rr = item as VRRig ?? Member(item, "Value") as VRRig;
                        if (rr == null) continue;
                        nParent++;
                        if (!found.Contains(rr)) found.Add(rr);
                    }
            }
            catch (Exception e) { Logger.LogWarning("RefreshRigs: " + e.Message); }

            bool inRm = InRoom(false);
            int myActor = -1;
            try { myActor = PhotonNetwork.LocalPlayer != null ? PhotonNetwork.LocalPlayer.ActorNumber : -1; } catch { }
            string myId = "", myName = "";
            try { if (PhotonNetwork.LocalPlayer != null) { myId = PhotonNetwork.LocalPlayer.UserId ?? ""; myName = PhotonNetwork.LocalPlayer.NickName ?? ""; } } catch { }
            int nDupes = 0;
            var cleaned = new List<VRRig>();
            foreach (var r in found)
            {
                if (!r.isOfflineVRRig)
                {
                    int a = ActorOf(r);
                    if (!inRm && a < 0) continue;
                    if (a >= 0 && a == myActor) continue;
                    if (IsLocalCopy(r, myId, myName)) { nDupes++; continue; }
                }
                cleaned.Add(r);
            }
            found = cleaned;
            dupesDropped = nDupes;

            rigs.Clear();
            rigs.AddRange(found.OrderBy(r => r.isOfflineVRRig ? 0 : 1));
            rigSources = "dupes=" + dupesDropped + " local=" + nLocal + " scene=" + nScene + " (inactive " + nInactive
                + ", inactive-with-player " + nInactiveWithActor + ") gameList=" + nParent;
        }

        static object Member(object o, params string[] names)
        {
            if (o == null) return null;
            const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy;
            for (var t = o.GetType(); t != null; t = t.BaseType)
                foreach (var n in names)
                {
                    try
                    {
                        var f = t.GetField(n, F | BindingFlags.DeclaredOnly);
                        if (f != null) return f.GetValue(o);
                        var p = t.GetProperty(n, F | BindingFlags.DeclaredOnly);
                        if (p != null && p.CanRead && p.GetIndexParameters().Length == 0) return p.GetValue(o, null);
                        var m = t.GetMethod(n, F | BindingFlags.DeclaredOnly, null, Type.EmptyTypes, null);
                        if (m != null && m.ReturnType != typeof(void)) return m.Invoke(o, null);
                    }
                    catch { }
                }
            return null;
        }

        void DumpRig(VRRig r)
        {
            if (r == null) { Logger.LogInfo("Dump: no rig selected."); return; }
            var sb = new StringBuilder("VRRig dump for " + NameOf(r) + ":\n");
            const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            for (var t = r.GetType(); t != null && t != typeof(MonoBehaviour); t = t.BaseType)
            {
                foreach (var f in t.GetFields(F))
                {
                    string val = "?";
                    try { val = Convert.ToString(f.GetValue(r)); } catch { }
                    sb.AppendLine("  field    " + f.FieldType.Name + " " + f.Name + " = " + val);
                }
                foreach (var p in t.GetProperties(F))
                    if (p.CanRead && p.GetIndexParameters().Length == 0)
                    {
                        string val = "?";
                        try { val = Convert.ToString(p.GetValue(r, null)); } catch { }
                        sb.AppendLine("  property " + p.PropertyType.Name + " " + p.Name + " = " + val);
                    }
            }
            Logger.LogInfo(sb.ToString());
        }

        VRRig Selected()
        {
            foreach (var r in rigs)
                if (ActorOf(r) == selectedActor) return r;
            return rigs.FirstOrDefault();
        }

        static object NetPlayerOf(VRRig r)
        {
            return Member(r, "Creator", "creator", "OwningNetPlayer", "owningNetPlayer");
        }

        static Type netSysType;
        static bool netSysSearched;

        static object NetSys()
        {
            try
            {
                if (!netSysSearched)
                {
                    netSysSearched = true;
                    foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                    {
                        if (!asm.GetName().Name.StartsWith("Assembly-CSharp")) continue;
                        Type[] types;
                        try { types = asm.GetTypes(); }
                        catch (ReflectionTypeLoadException e) { types = e.Types; }
                        catch { continue; }
                        foreach (var t in types)
                            if (t != null && t.Name == "NetworkSystem") { netSysType = t; break; }
                        if (netSysType != null) break;
                    }
                }
                if (netSysType == null) return null;
                const BindingFlags S = BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.FlattenHierarchy;
                var p = netSysType.GetProperty("Instance", S);
                if (p != null) return p.GetValue(null, null);
                var f = netSysType.GetField("Instance", S);
                return f != null ? f.GetValue(null) : null;
            }
            catch { return null; }
        }

        bool InRoom(bool useRigs = true)
        {
            var v = Member(NetSys(), "InRoom", "IsInRoom", "inRoom");
            if (v is bool b && b) return true;
            try { if (PhotonNetwork.InRoom || PhotonNetwork.CurrentRoom != null) return true; } catch { }
            if (useRigs)
                foreach (var r in rigs)
                    if (r != null && !r.isOfflineVRRig) return true;
            return false;
        }

        static string RoomName()
        {
            var n = Member(NetSys(), "RoomName", "roomName", "CurrentRoomName") as string;
            if (!string.IsNullOrEmpty(n)) return n;
            try { if (PhotonNetwork.CurrentRoom != null) return PhotonNetwork.CurrentRoom.Name; } catch { }
            return "unknown";
        }

        private string lastDiagSig = "";
        private float nextDiag, lastFullDump = -999f;
        private bool prevY;

        void AutoDiag()
        {
            if (Time.unscaledTime < nextDiag) return;
            nextDiag = Time.unscaledTime + 1f;

            int remote = 0;
            foreach (var r in rigs) if (r != null && !r.isOfflineVRRig) remote++;

            bool inRoom = InRoom();
            string sig = inRoom + "|" + RoomName() + "|" + rigs.Count + "|" + remote + "|" + rigSources;
            if (sig == lastDiagSig) return;
            lastDiagSig = sig;

            string photon = "?";
            try { photon = PhotonNetwork.InRoom + "/" + (PhotonNetwork.CurrentRoom != null ? PhotonNetwork.CurrentRoom.Name : "null"); } catch { }
            var ns = NetSys();
            string nsState = netSysType == null ? "type not found" : (ns == null ? "no instance" : "ok");
            object nsIn = Member(ns, "InRoom");

            Logger.LogInfo("[Room] inRoom=" + inRoom + " name=" + RoomName() + " players=" + PlayerCount()
                + " rigs=" + rigs.Count + " remote=" + remote + " [" + rigSources + "]"
                + " | photon=" + photon
                + " | NetworkSystem=" + nsState + " InRoom=" + (nsIn ?? "n/a"));

            if (remote > 0 && Time.unscaledTime - lastFullDump > 120f)
            {
                lastFullDump = Time.unscaledTime;
                DumpNet();
            }
        }

        void DumpNet()
        {
            var sb = new StringBuilder("=== Network diagnostics ===\n");
            sb.AppendLine("NetworkSystem type: " + (NetSys() == null && netSysType == null ? "NOT FOUND" : netSysType?.FullName));
            var ns = NetSys();
            sb.AppendLine("NetworkSystem.Instance: " + (ns == null ? "null" : ns.GetType().FullName));
            try { sb.AppendLine("PhotonNetwork.InRoom=" + PhotonNetwork.InRoom + "  CurrentRoom=" + (PhotonNetwork.CurrentRoom?.Name ?? "null") + "  IsConnected=" + PhotonNetwork.IsConnected); }
            catch (Exception e) { sb.AppendLine("Photon error: " + e.Message); }
            int remote = 0; foreach (var r in rigs) if (r != null && !r.isOfflineVRRig) remote++;
            sb.AppendLine("Rigs found: " + rigs.Count + " (remote: " + remote + ")");
            sb.AppendLine("Our InRoom()=" + InRoom() + "  RoomName()=" + RoomName() + "  PlayerCount()=" + PlayerCount());
            if (ns != null)
            {
                const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                for (var t = ns.GetType(); t != null && t != typeof(object) && t != typeof(MonoBehaviour); t = t.BaseType)
                {
                    sb.AppendLine("-- " + t.Name);
                    foreach (var f in t.GetFields(F))
                    {
                        string val = "?"; try { val = Convert.ToString(f.GetValue(ns)); } catch { }
                        sb.AppendLine("  field    " + f.FieldType.Name + " " + f.Name + " = " + val);
                    }
                    foreach (var p in t.GetProperties(F))
                        if (p.CanRead && p.GetIndexParameters().Length == 0)
                        {
                            string val = "?"; try { val = Convert.ToString(p.GetValue(ns, null)); } catch { }
                            sb.AppendLine("  property " + p.PropertyType.Name + " " + p.Name + " = " + val);
                        }
                    foreach (var m in t.GetMethods(F))
                        if (m.GetParameters().Length == 0 && m.ReturnType != typeof(void) && !m.IsSpecialName)
                            sb.AppendLine("  method   " + m.ReturnType.Name + " " + m.Name + "()");
                }
            }
            Logger.LogInfo(sb.ToString());
        }

        int PlayerCount()
        {
            var v = Member(NetSys(), "RoomPlayerCount");
            if (v is int n && n > 0) return n;
            try { if (PhotonNetwork.CurrentRoom != null) return PhotonNetwork.CurrentRoom.PlayerCount; } catch { }
            return rigs.Count;
        }

        static int ActorOf(VRRig r)
        {
            try
            {
                var v = Member(NetPlayerOf(r), "ActorNumber");
                if (v is int i) return i;
                if (r.isOfflineVRRig) return PhotonNetwork.LocalPlayer?.ActorNumber ?? -1;
                return -1;
            }
            catch { return -1; }
        }

        static string NameOf(VRRig r)
        {
            try
            {
                var n = Member(NetPlayerOf(r), "NickName", "SanitizedNickName") as string;
                if (string.IsNullOrEmpty(n) && r.isOfflineVRRig) n = PhotonNetwork.NickName;
                n = SanitizeText(n, 24);
                if (string.IsNullOrEmpty(n)) n = "Unknown";
                return r.isOfflineVRRig ? n + " (you)" : n;
            }
            catch { return "Unknown"; }
        }

        static Photon.Realtime.Player PhotonPlayerOf(VRRig r)
        {
            try
            {
                var np = NetPlayerOf(r);
                if (np != null)
                {
                    var m = np.GetType().GetMethod("GetPlayerRef", BindingFlags.Instance | BindingFlags.Public);
                    if (m != null && m.GetParameters().Length == 0)
                    {
                        var pl = m.Invoke(np, null) as Photon.Realtime.Player;
                        if (pl != null) return pl;
                    }
                }
                if (r.isOfflineVRRig) return PhotonNetwork.LocalPlayer;
                int a = ActorOf(r);
                return a < 0 ? null : PhotonNetwork.CurrentRoom?.GetPlayer(a);
            }
            catch { return null; }
        }

        static string UserIdOf(VRRig r)
        {
            var p = PhotonPlayerOf(r);
            if (p != null && !string.IsNullOrEmpty(p.UserId)) return p.UserId;
            var u = Member(NetPlayerOf(r), "UserId") as string;
            return string.IsNullOrEmpty(u) ? "n/a" : u;
        }

        static bool IsMasterOf(VRRig r)
        {
            var p = PhotonPlayerOf(r);
            if (p != null) return p.IsMasterClient;
            var v = Member(NetPlayerOf(r), "IsMasterClient");
            return v is bool b && b;
        }

        private static readonly Dictionary<Type, List<MemberInfo>> stringMemberCache = new Dictionary<Type, List<MemberInfo>>();
        private readonly Dictionary<int, KeyValuePair<float, string>> platformCache = new Dictionary<int, KeyValuePair<float, string>>();
        private bool platformProbed;
        private float probeAt = -1f;

        static bool IsStringy(Type t) { return t == typeof(string) || t == typeof(string[]) || t == typeof(List<string>); }

        static List<MemberInfo> StringMembers(Type start)
        {
            List<MemberInfo> cached;
            if (stringMemberCache.TryGetValue(start, out cached)) return cached;
            var list = new List<MemberInfo>();
            const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
            for (var t = start; t != null && t != typeof(object) && t != typeof(MonoBehaviour) && t != typeof(Behaviour)
                                && t != typeof(Component) && t != typeof(UnityEngine.Object); t = t.BaseType)
            {
                foreach (var f in t.GetFields(F)) if (IsStringy(f.FieldType)) list.Add(f);
                foreach (var p in t.GetProperties(F))
                    if (p.CanRead && p.GetIndexParameters().Length == 0 && IsStringy(p.PropertyType)) list.Add(p);
            }
            stringMemberCache[start] = list;
            return list;
        }

        static void CollectStrings(object o, string label, List<KeyValuePair<string, string>> outList)
        {
            if (o == null) return;
            foreach (var m in StringMembers(o.GetType()))
            {
                object v = null;
                try
                {
                    var fi = m as FieldInfo;
                    v = fi != null ? fi.GetValue(o) : ((PropertyInfo)m).GetValue(o, null);
                }
                catch { continue; }

                string name = label + "." + m.Name;
                var s = v as string;
                if (s != null) { if (s.Length > 0) outList.Add(new KeyValuePair<string, string>(name, s)); }
                else
                {
                    var many = v as IEnumerable<string>;
                    if (many != null)
                        foreach (var x in many)
                            if (!string.IsNullOrEmpty(x)) outList.Add(new KeyValuePair<string, string>(name, x));
                }
            }
        }

        static List<KeyValuePair<string, string>> GatherPlatformStrings(VRRig r)
        {
            var all = new List<KeyValuePair<string, string>>();
            CollectStrings(r, "rig", all);
            CollectStrings(NetPlayerOf(r), "net", all);
            var p = PhotonPlayerOf(r);
            if (p != null && p.CustomProperties != null)
                foreach (var key in p.CustomProperties.Keys)
                {
                    string val = Convert.ToString(p.CustomProperties[key]);
                    if (!string.IsNullOrEmpty(val)) all.Add(new KeyValuePair<string, string>("photon." + key, val));
                }
            return all;
        }

        static string ClassifyPlatform(List<KeyValuePair<string, string>> all)
        {
            bool steam = false, oculus = false, quest = false, cosmetics = false;
            string raw = null;
            foreach (var kv in all)
            {
                string u = kv.Value.ToUpperInvariant();
                string n = kv.Key.ToLowerInvariant();
                if (u.Contains("S. FIRST LOGIN")) steam = true;
                else if (u.Contains("FIRST LOGIN")) oculus = true;
                if (u.Contains("LBAA") || u.Contains("LMAA")) cosmetics = true;
                if (n.Contains("platform"))
                {
                    if (u.Contains("STEAM")) steam = true;
                    else if (u.Contains("QUEST") || u.Contains("ANDROID") || u.Contains("STANDALONE")) quest = true;
                    else if (u.Contains("OCULUS") || u.Contains("WINDOWS") || u == "PC") oculus = true;
                    else if (n == "photon.platform") raw = kv.Value;
                }
            }
            if (steam) return "Steam (PC)";
            if (oculus) return "Oculus PC (PC)";
            if (quest) return "Quest (Standalone)";
            if (raw != null) return raw;
            if (cosmetics) return "Quest (Standalone), likely";
            return "Unknown";
        }

        string PlatformOf(VRRig r)
        {
            try
            {
                int id = r.GetInstanceID();
                KeyValuePair<float, string> hit;
                if (platformCache.TryGetValue(id, out hit) && Time.unscaledTime - hit.Key < 3f) return hit.Value;
                string res = ClassifyPlatform(GatherPlatformStrings(r));
                platformCache[id] = new KeyValuePair<float, string>(Time.unscaledTime, res);
                return res;
            }
            catch { return "Unknown"; }
        }

        void DumpPlatform()
        {
            var sb = new StringBuilder("=== Platform probe ===\n");
            int shown = 0;
            foreach (var r in rigs)
            {
                if (shown++ >= 4) break;
                var all = GatherPlatformStrings(r);
                sb.AppendLine("-- " + NameOf(r) + "  => " + ClassifyPlatform(all));
                foreach (var kv in all)
                {
                    string v = kv.Value.Replace("\n", " ");
                    if (v.Length > 90) v = v.Substring(0, 90) + "...";
                    sb.AppendLine("   " + kv.Key + " = " + v);
                }
            }
            Logger.LogInfo(sb.ToString());
        }

        static int FpsOf(VRRig r)
        {
            try
            {
                if (r.isOfflineVRRig) return Mathf.RoundToInt(localFps);
                var v = Member(r, "fps", "FPS", "fpsValue");
                return v == null ? 0 : Convert.ToInt32(v);
            }
            catch { return 0; }
        }

        static string FpsText(int f) { return f > 0 ? f + " FPS" : "n/a"; }

        List<string> ModsOf(VRRig r)
        {
            var found = new List<string>();
            var seen = new HashSet<string>();
            var p = PhotonPlayerOf(r);
            if (p != null && p.CustomProperties != null)
                foreach (var key in p.CustomProperties.Keys)
                {
                    string k = key as string;
                    string friendly;
                    if (k != null && TryMenuName(k, out friendly) && seen.Add(friendly)) found.Add(friendly + "  [" + k + "]");
                }

            Dictionary<int, int> codes;
            lock (evCount)
            {
                if (eventLabels.Count > 0 && evCodes.TryGetValue(ActorOf(r), out codes))
                    foreach (var kv in eventLabels)
                        if (codes.ContainsKey(kv.Key) && seen.Add(kv.Value)) found.Add(kv.Value + "  [event " + kv.Key + "]");
            }
            return found;
        }

        private const float SpamMin = 80f;
        private object hookedClient;
        private bool hookFailedLogged;
        private readonly Dictionary<int, int> evCount = new Dictionary<int, int>();
        private Dictionary<int, int> evRate = new Dictionary<int, int>();
        private readonly Dictionary<int, int> evPeak = new Dictionary<int, int>();
        private readonly Dictionary<int, int> evHot = new Dictionary<int, int>();
        private readonly Dictionary<int, float> netAlertAt = new Dictionary<int, float>();
        private float lastEvTick, lastNetLog, lastCodeLog;
        private readonly Dictionary<int, Dictionary<int, int>> evCodes = new Dictionary<int, Dictionary<int, int>>();

        void OnPhotonEvent(object ed)
        {
            try { OnPhotonEventInner(ed); } catch { }
        }

        void OnPhotonEventInner(object ed)
        {
            var s = Member(ed, "Sender");
            if (!(s is int)) return;
            int a = (int)s;
            if (a < 0 || a > 100000) return;

            var cv = Member(ed, "Code");
            int code = cv is byte ? (byte)cv : (cv is int ? (int)cv : -1);

            lock (evCount)
            {
                int c;
                if (evCount.Count >= 200 && !evCount.ContainsKey(a)) return;
                evCount.TryGetValue(a, out c);
                evCount[a] = c + 1;

                if (code >= 0)
                {
                    Dictionary<int, int> perCode;
                    if (!evCodes.TryGetValue(a, out perCode)) { perCode = new Dictionary<int, int>(); evCodes[a] = perCode; }
                    if (perCode.Count >= 300 && !perCode.ContainsKey(code)) return;
                    int n;
                    perCode.TryGetValue(code, out n);
                    perCode[code] = n + 1;
                }
            }
        }

        void LogEventCodes()
        {
            float now = Time.unscaledTime;
            if (now - lastCodeLog < 30f) return;
            lastCodeLog = now;

            var sb = new StringBuilder();
            lock (evCount)
            {
                foreach (var pair in evCodes)
                {
                    string nm = "actor " + pair.Key;
                    foreach (var r in rigs)
                        if (r != null && ActorOf(r) == pair.Key) { nm = NameOf(r); break; }

                    var list = new List<KeyValuePair<int, int>>(pair.Value);
                    list.Sort((p, q) => q.Value.CompareTo(p.Value));
                    sb.Append("   " + nm + ":");
                    for (int i = 0; i < list.Count && i < 12; i++) sb.Append("  " + list[i].Key + "x" + list[i].Value);
                    sb.AppendLine();
                }
            }
            if (sb.Length > 0) Logger.LogInfo("[NetCodes] event codes sent per player (code x count):\n" + sb);
        }

        void HookEvents()
        {
            try
            {
                const BindingFlags S = BindingFlags.Static | BindingFlags.Public;
                var pt = typeof(PhotonNetwork);
                object client = null;
                var pi = pt.GetProperty("NetworkingClient", S);
                var fi = pt.GetField("NetworkingClient", S);
                if (pi != null) client = pi.GetValue(null, null);
                else if (fi != null) client = fi.GetValue(null);
                else if (!hookFailedLogged)
                {
                    hookFailedLogged = true;
                    Logger.LogWarning("Net monitor: PhotonNetwork.NetworkingClient not found.");
                }
                if (client == null || ReferenceEquals(client, hookedClient)) return;
                hookedClient = client;

                var ev = client.GetType().GetEvent("EventReceived");
                var m = typeof(VibraiumPlugin).GetMethod("OnPhotonEvent", BindingFlags.Instance | BindingFlags.NonPublic);
                if (ev == null || m == null)
                {
                    Logger.LogWarning("Net monitor: EventReceived not found on " + client.GetType().FullName);
                    return;
                }
                ev.AddEventHandler(client, Delegate.CreateDelegate(ev.EventHandlerType, this, m));
                Logger.LogInfo("Net traffic monitor attached to " + client.GetType().Name);
            }
            catch (Exception e)
            {
                if (!hookFailedLogged) { hookFailedLogged = true; Logger.LogWarning("Net monitor hook failed: " + e.Message); }
            }
        }

        void NetTick()
        {
            HookEvents();
            float now = Time.unscaledTime;
            if (now - lastEvTick < 1f) return;
            float elapsed = Mathf.Max(0.5f, now - lastEvTick);
            lastEvTick = now;

            Dictionary<int, int> snap;
            lock (evCount)
            {
                snap = new Dictionary<int, int>(evCount);
                evCount.Clear();
            }
            var rates = new Dictionary<int, int>();
            foreach (var kv in snap) rates[kv.Key] = Mathf.RoundToInt(kv.Value / elapsed);
            evRate = rates;

            int me = -1;
            var names = new Dictionary<int, string>();
            foreach (var r in rigs)
            {
                if (r == null) continue;
                int a = ActorOf(r);
                names[a] = NameOf(r);
                if (r.isOfflineVRRig) me = a;
            }

            var others = new List<int>();
            foreach (var kv in rates) if (kv.Key != me) others.Add(kv.Value);
            others.Sort();
            float median = others.Count > 0 ? others[others.Count / 2] : 0f;
            float thr = Mathf.Max(SpamMin, median * 4f);

            foreach (var kv in rates)
            {
                int actor = kv.Key, rate = kv.Value;
                int pk;
                evPeak.TryGetValue(actor, out pk);
                if (rate > pk) evPeak[actor] = rate;

                int hot;
                evHot.TryGetValue(actor, out hot);
                hot = rate > thr ? hot + 1 : 0;
                evHot[actor] = hot;

                float lastAlert;
                if (hot >= 2 && actor != me && (!netAlertAt.TryGetValue(actor, out lastAlert) || now - lastAlert > 30f))
                {
                    netAlertAt[actor] = now;
                    string who;
                    if (!names.TryGetValue(actor, out who)) who = "actor " + actor;
                    alertText = C(Red, "LAG ALERT: ") + who + C(CyanDim, "  " + rate + " ev/s");
                    alertUntil = now + 6f;
                    if (setAlarm == null || setAlarm.Value) Sfx(sfxAlarm);
                    Notify("ALERT", "LAG ALERT: " + who + " is flooding the lobby (" + rate + " events/s). Likely a mod menu.");
                    Logger.LogInfo("[Net] LAG ALERT " + who + " (actor " + actor + ") " + rate + " ev/s, lobby median " + median);
                }
            }

            if (now - lastNetLog > 15f && rates.Count > 0)
            {
                lastNetLog = now;
                var list = new List<KeyValuePair<int, int>>(rates);
                list.Sort((p, q) => q.Value.CompareTo(p.Value));
                var sb = new StringBuilder("[Net] events/sec (median " + median + ", flag above " + Mathf.RoundToInt(thr) + "): ");
                for (int i = 0; i < list.Count && i < 5; i++)
                {
                    string nm;
                    if (!names.TryGetValue(list[i].Key, out nm)) nm = "actor " + list[i].Key;
                    sb.Append(nm + "=" + list[i].Value + "  ");
                }
                Logger.LogInfo(sb.ToString());
            }
        }

        int NetRateOf(VRRig r) { int v; return evRate.TryGetValue(ActorOf(r), out v) ? v : 0; }
        int NetPeakOf(VRRig r) { int v; return evPeak.TryGetValue(ActorOf(r), out v) ? v : 0; }

        string NetLine(VRRig r)
        {
            int rate = NetRateOf(r);
            return C(rate >= SpamMin ? Red : Ice, rate + " ev/s") + C(CyanDim, "  (peak " + NetPeakOf(r) + ")");
        }

        string TopSendersText()
        {
            var list = new List<KeyValuePair<int, int>>(evRate);
            list.Sort((p, q) => q.Value.CompareTo(p.Value));
            string text = "";
            for (int i = 0; i < list.Count && i < 3; i++)
            {
                string nm = "actor " + list[i].Key;
                foreach (var r in rigs)
                    if (r != null && ActorOf(r) == list[i].Key) { nm = NameOf(r); break; }
                text += (i > 0 ? ",  " : "") + nm + " " + list[i].Value + "/s";
            }
            return text;
        }

        private Dictionary<string, int> propCounts = new Dictionary<string, int>();
        private Dictionary<string, string> propSamples = new Dictionary<string, string>();
        private int propTotal;
        private float nextProps, lastPropLog = -999f;
        private string lastPropSig = "";

        void UpdatePropCounts()
        {
            if (Time.unscaledTime < nextProps) return;
            nextProps = Time.unscaledTime + 2f;

            var counts = new Dictionary<string, int>();
            var samples = new Dictionary<string, string>();
            var who = new Dictionary<string, List<string>>();
            int total = 0;
            foreach (var r in rigs)
            {
                var p = PhotonPlayerOf(r);
                if (p == null || p.CustomProperties == null) continue;
                total++;
                foreach (var key in p.CustomProperties.Keys)
                {
                    string k = key as string;
                    if (k == null) continue;
                    int c;
                    counts.TryGetValue(k, out c);
                    counts[k] = c + 1;
                    List<string> wl;
                    if (!who.TryGetValue(k, out wl)) { wl = new List<string>(); who[k] = wl; }
                    wl.Add(NameOf(r));
                    if (!samples.ContainsKey(k))
                    {
                        string v = Convert.ToString(p.CustomProperties[key]) ?? "";
                        samples[k] = v.Length > 30 ? v.Substring(0, 30) + ".." : v;
                    }
                }
            }
            propCounts = counts;
            propSamples = samples;
            propTotal = total;

            var keys = new List<string>(counts.Keys);
            keys.Sort(StringComparer.Ordinal);
            string sig = string.Join("|", keys);
            if (sig != lastPropSig && Time.unscaledTime - lastPropLog > 20f && total > 0)
            {
                lastPropSig = sig;
                lastPropLog = Time.unscaledTime;
                var sb = new StringBuilder("[Props] " + total + " players, " + keys.Count + " distinct properties:\n");
                foreach (var k in keys)
                {
                    var names = who[k];
                    string list = "";
                    for (int n = 0; n < names.Count && n < 8; n++) list += (n > 0 ? ", " : "") + names[n];
                    sb.AppendLine("   " + k + "  x" + counts[k] + "/" + total + "   e.g. " + samples[k] + "   players: " + list + (names.Count > 8 ? ", ..." : ""));
                }
                Logger.LogInfo(sb.ToString());
            }
        }

        bool IsCommonKey(string k)
        {
            int c;
            return propTotal >= 4 && propCounts.TryGetValue(k, out c) && c >= propTotal * 0.6f;
        }

        private readonly Dictionary<string, string> menuKeys = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private readonly List<KeyValuePair<string, string>> menuPrefixes = new List<KeyValuePair<string, string>>();
        private readonly List<string> ignorePatterns = new List<string>();
        private readonly Dictionary<int, string> eventLabels = new Dictionary<int, string>();
        private string menuFilePath;
        private DateTime menuFileStamp;
        private float nextMenuCheck;

        void LoadDefaults()
        {
            menuKeys.Clear();
            menuPrefixes.Clear();
            ignorePatterns.Clear();
            eventLabels.Clear();
            foreach (var kv in KnownModKeys) menuKeys[kv.Key] = kv.Value;

            menuPrefixes.Add(new KeyValuePair<string, string>("Juul_", "Juul's Menu"));

            foreach (var pat in new[] { "didTutorial", "mismatch", "mothership*", "platform", "gtfcExpirationTime",
                                        "GorillaShirts*", "MV_*", "exc", "excD", "excN", "excR", "excT", "excW" })
                ignorePatterns.Add(pat);
        }

        static bool PatternMatches(string pattern, string key)
        {
            if (pattern.EndsWith("*"))
                return key.StartsWith(pattern.Substring(0, pattern.Length - 1), StringComparison.OrdinalIgnoreCase);
            return string.Equals(pattern, key, StringComparison.OrdinalIgnoreCase);
        }

        bool IgnoredProp(string k)
        {
            foreach (var pat in ignorePatterns)
                if (PatternMatches(pat, k)) return true;
            return false;
        }

        bool TryMenuName(string k, out string name)
        {
            if (menuKeys.TryGetValue(k, out name)) return true;
            foreach (var kv in menuPrefixes)
                if (k.StartsWith(kv.Key, StringComparison.OrdinalIgnoreCase)) { name = kv.Value; return true; }
            name = null;
            return false;
        }

        bool IsLabelled(string k) { string n; return TryMenuName(k, out n); }

        void LoadMenuFile()
        {
            LoadDefaults();

            foreach (var line in System.IO.File.ReadAllLines(menuFilePath))
            {
                string t = line.Trim();
                if (t.Length == 0 || t.StartsWith("#")) continue;

                if (t.StartsWith("ignore:", StringComparison.OrdinalIgnoreCase))
                {
                    string pat = t.Substring(7).Trim();
                    if (pat.Length > 0) ignorePatterns.Add(pat);
                    continue;
                }

                int eq = t.IndexOf('=');
                if (eq <= 0) continue;
                string k = t.Substring(0, eq).Trim();
                string v = t.Substring(eq + 1).Trim();
                if (k.Length == 0) continue;
                string name = v.Length > 0 ? v : k;

                int code;
                if (k.StartsWith("code:", StringComparison.OrdinalIgnoreCase))
                {
                    if (int.TryParse(k.Substring(5).Trim(), out code)) eventLabels[code] = name;
                }
                else if (k.EndsWith("*"))
                    menuPrefixes.Add(new KeyValuePair<string, string>(k.Substring(0, k.Length - 1), name));
                else
                    menuKeys[k] = name;
            }
            menuFileStamp = System.IO.File.GetLastWriteTimeUtc(menuFilePath);
            Logger.LogInfo("Menu labels loaded: " + menuKeys.Count + " keys, " + menuPrefixes.Count + " prefixes, "
                + eventLabels.Count + " event codes, " + ignorePatterns.Count + " ignored (" + menuFilePath + ")");
        }

        void InitMenuFile()
        {
            LoadDefaults();
            menuFilePath = System.IO.Path.Combine(Paths.ConfigPath, "VibraiumMenus.txt");
            if (!System.IO.File.Exists(menuFilePath))
            {
                System.IO.File.WriteAllText(menuFilePath,
                    "# Vibraium Mod Checker - menu labels\r\n"
                    + "# One label per line:   PropertyKey=Menu Name\r\n"
                    + "# Keys are case-insensitive. Save the file and it reloads in a few seconds, no restart needed.\r\n"
                    + "#\r\n"
                    + "# How to find a key: select a player you KNOW is using a menu, open the MODS tab and look under\r\n"
                    + "# EXTRA PROPERTIES. The number (5/9) is how many players in the lobby have that property.\r\n"
                    + "# A key that all your menu users have, and non-menu players don't, is the menu's key.\r\n"
                    + "# The [Props] block in LogOutput.log also lists every key with the players who have it.\r\n"
                    + "#\r\n"
                    + "# Examples (remove the #):\r\n"
                    + "# SomeKey=ii's Stupid Menu          exact property key\r\n"
                    + "# Juul_*=Juul's Menu                every key starting with Juul_  (this one is built in)\r\n"
                    + "# code:57=Some Menu                 a network event code the menu sends (see [NetCodes] in the log)\r\n"
                    + "# ignore:SomeHarmlessKey            never report this key (ignore:Prefix_* also works)\r\n");
            }
            LoadMenuFile();
        }

        List<string> SuspectPropsOf(VRRig r)
        {
            var res = new List<string>();
            var p = PhotonPlayerOf(r);
            if (p == null || p.CustomProperties == null) return res;
            int seen = 0;
            foreach (var key in p.CustomProperties.Keys)
            {
                if (++seen > 80) break;
                string k = key as string;
                if (k == null || k.Length > 64 || IsLabelled(k) || IgnoredProp(k)) continue;
                string v = "";
                try { v = Convert.ToString(p.CustomProperties[key]) ?? ""; } catch { }
                v = SanitizeText(v.Length > 40 ? v.Substring(0, 40) : v, 14);
                int c;
                if (!propCounts.TryGetValue(k, out c)) c = 1;
                res.Add(SanitizeText(k, 32) + "=" + v + "  (" + c + "/" + Mathf.Max(propTotal, c) + ")");
                if (res.Count >= 30) break;
            }
            return res;
        }

        const int MdcClean = 80, MdcQuestionable = 50;

        class MdcInfo { public float t = -99f; public int score = 100; public List<string> why = new List<string>(); }
        readonly Dictionary<int, MdcInfo> mdcCache = new Dictionary<int, MdcInfo>();

        MdcInfo MdcOf(VRRig r)
        {
            int id = r.GetInstanceID();
            MdcInfo m;
            if (!mdcCache.TryGetValue(id, out m)) { m = new MdcInfo(); mdcCache[id] = m; }
            if (Time.unscaledTime - m.t < 0.5f) return m;
            m.t = Time.unscaledTime;
            m.why.Clear();
            int score = 100;
            if (r.isOfflineVRRig) { m.score = 100; return m; }

            var mods = ModsOf(r);
            if (mods.Count > 0) { score -= 70; m.why.Add("Known menu: " + string.Join(", ", mods.ToArray())); }

            int sus = SuspectPropsOf(r).Count;
            if (sus > 0) { score -= Mathf.Min(20, sus * 8); m.why.Add(sus + " unusual propert" + (sus == 1 ? "y" : "ies")); }
            if (HasRareProp(r)) { score -= 10; m.why.Add("Rare property in this lobby"); }

            MoveInfo mv; moves.TryGetValue(id, out mv);
            string lag = LagReason(r, mv);
            int st = StrikesOf(r);
            if (lag != null) m.why.Add("Lag: " + lag + ", movement ignored");
            else if (st > 0) { score -= Mathf.Min(45, st * 15); m.why.Add("Movement: " + MoveSummary(r)); }

            int actor = ActorOf(r), hot; float at;
            if (actor >= 0)
            {
                if (evHot.TryGetValue(actor, out hot) && hot >= 2) { score -= 30; m.why.Add("Flooding the network now"); }
                else if (netAlertAt.TryGetValue(actor, out at) && Time.unscaledTime - at < 120f) { score -= 25; m.why.Add("Flooded the network recently"); }
            }
            m.score = Mathf.Clamp(score, 0, 100);
            return m;
        }

        static Color MdcColor(int score) { return score >= MdcClean ? Cyan : score >= MdcQuestionable ? Gold : Red; }
        static string MdcLabel(int score) { return score >= MdcClean ? "LEGIT" : score >= MdcQuestionable ? "QUESTIONABLE" : "LIKELY MODDED"; }

        float nextAlertScan;

        void AlertScan()
        {
            if (Time.unscaledTime < nextAlertScan) return;
            nextAlertScan = Time.unscaledTime + 0.5f;

            bool inRoom = InRoom();
            string roomName = inRoom ? RoomName() : "";
            if (roomName != lastRoomName)
            {
                lastRoomName = roomName;
                alerted.Clear();
                lastRigCount = -1;
                evPeak.Clear(); evHot.Clear(); netAlertAt.Clear();
                lock (evCount) { evCodes.Clear(); }
                autoDone.Clear(); autoLowSince.Clear();
                if (inRoom) Notify("INFO", "Joined room " + roomName + ". Scanning " + Mathf.Max(0, PlayerCount() - 1) + " other player(s)...");
            }

            AutoReportScan();

            foreach (var o in rigs)
            {
                if (o.isOfflineVRRig) continue;
                int a = ActorOf(o);
                if (a < 0 || alerted.Contains(a)) continue;
                var mods = ModsOf(o);
                bool known = mods.Count > 0;
                bool moved = MoveFlagged(o);
                var md = MdcOf(o);
                bool low = md.score < 40;
                if (known || moved || low || HasRareProp(o))
                {
                    alerted.Add(a);
                    string who = NameOf(o);
                    alertText = C(known || moved ? Red : Gold, known ? "MOD DETECTED: " : moved ? "SUSPECT MOVEMENT: " : "SUSPECT PLAYER: ") + who;
                    alertUntil = Time.unscaledTime + 5f;
                    if (setAlarm.Value) Sfx(sfxAlarm);
                    if (known) Notify("ALERT", "HACKER: " + who + " is using " + string.Join(", ", mods.ToArray()) + "  (MDC " + md.score + ")");
                    else if (moved) Notify("ALERT", "SUSPECT: " + who + " moves like a cheater. " + MoveSummary(o) + "  (MDC " + md.score + ")");
                    else if (low) Notify("ALERT", "LIKELY MODDED: " + who + "  (MDC " + md.score + ")");
                    else Notify("WARN", "CHECK: " + who + " has unusual player properties.  (MDC " + md.score + ")");
                }
            }
        }

        class Toast { public string level, text; }
        readonly Queue<Toast> toasts = new Queue<Toast>();
        string lastToastText = ""; float lastToastAt;
        GameObject toastGo; Transform toastT; TextMesh toastTag, toastL1, toastL2; Material toastEdge, toastBar;
        Toast toastCur; float toastAge;

        public void Notify(string level, string text)
        {
            if (setNotify != null && !setNotify.Value) return;
            text = SanitizeText(text, 160);
            if (text.Length == 0) return;
            if (text == lastToastText && Time.unscaledTime - lastToastAt < 10f) return;
            lastToastText = text; lastToastAt = Time.unscaledTime;
            if (toasts.Count < 8) toasts.Enqueue(new Toast { level = level, text = text });
            Logger.LogInfo("[Notify " + level + "] " + text);
        }

        static string SanitizeText(string t, int max)
        {
            if (t == null) return "";
            var sb = new StringBuilder();
            foreach (char c in t)
            {
                if (c == '<' || c == '>') continue;
                if (char.IsControl(c)) continue;
                sb.Append(c);
                if (sb.Length >= max) break;
            }
            return sb.ToString().Trim();
        }

        static Color LevelColor(string level)
        {
            return level == "ALERT" ? Red : level == "WARN" ? Gold : Cyan;
        }

        static void Wrap(string t, int width, out string l1, out string l2)
        {
            if (t.Length <= width) { l1 = t; l2 = ""; return; }
            int cut = t.LastIndexOf(' ', Mathf.Min(width, t.Length - 1));
            if (cut < width / 2) cut = width;
            l1 = t.Substring(0, cut).Trim();
            string rest = t.Substring(cut).Trim();
            l2 = rest.Length > width ? rest.Substring(0, width - 3) + "..." : rest;
        }

        void BuildToast()
        {
            toastGo = new GameObject("VibraiumToast");
            UnityEngine.Object.DontDestroyOnLoad(toastGo);
            toastT = toastGo.transform;
            toastEdge = WQuad(toastT, "Edge", 0, 0, 0.368f, 0.068f, Cyan, -2).GetComponent<MeshRenderer>().sharedMaterial;
            WQuad(toastT, "Glass", 0, 0, 0.36f, 0.06f, new Color(0f, 0.02f, 0.01f, 0.96f), -1);
            toastBar = WQuad(toastT, "Bar", -0.176f, 0, 0.006f, 0.06f, Cyan, 0).GetComponent<MeshRenderer>().sharedMaterial;
            toastTag = WText(toastT, "", -0.165f, 0.017f, 0.00085f, Gold, TextAnchor.MiddleLeft, 4, true);
            toastL1 = WText(toastT, "", -0.165f, 0.002f, 0.00092f, Color.white, TextAnchor.MiddleLeft, 4);
            toastL2 = WText(toastT, "", -0.165f, -0.016f, 0.00092f, Ice, TextAnchor.MiddleLeft, 4);
            toastGo.SetActive(false);
        }

        void ToastTick()
        {
            if (wristFailed || wristRoot == null) return;
            var cam = Camera.main != null ? Camera.main.transform : null;
            if (cam == null) return;
            if (toastGo == null) BuildToast();

            if (toastCur == null)
            {
                if (toasts.Count == 0) { toastGo.SetActive(false); return; }
                toastCur = toasts.Dequeue(); toastAge = 0f;
                Color col = LevelColor(toastCur.level);
                toastEdge.color = col; toastBar.color = col;
                toastTag.text = toastCur.level == "ALERT" ? "HACKER ALERT" : toastCur.level == "WARN" ? "WARNING" : toastCur.level == "NEWS" ? "ANNOUNCEMENT" : "INFO";
                toastTag.color = col;
                string l1, l2; Wrap(toastCur.text, 46, out l1, out l2);
                toastL1.text = l1; toastL2.text = l2;
                toastGo.SetActive(true);
                toastT.position = cam.position + cam.forward * 0.8f + cam.up * 0.2f;
                toastT.rotation = Quaternion.LookRotation(toastT.position - cam.position, Vector3.up);
                Sfx(toastCur.level == "ALERT" ? sfxAlarm : toastCur.level == "WARN" ? sfxNav : sfxTab, 0.8f);
            }

            toastAge += Time.unscaledDeltaTime;
            float hold = toastCur.level == "ALERT" || toastCur.level == "NEWS" ? 7f : 4.5f;
            float inT = Mathf.Clamp01(toastAge / 0.25f);
            float outT = Mathf.Clamp01((toastAge - hold) / 0.3f);
            float sc = EaseOutBack(inT) * (1f - outT);

            Vector3 want = cam.position + cam.forward * 0.8f + cam.up * 0.2f;
            toastT.position = Vector3.Lerp(toastT.position, want, Time.unscaledDeltaTime * 4f);
            Vector3 d = toastT.position - cam.position;
            if (d.sqrMagnitude > 0.0001f)
                toastT.rotation = Quaternion.Slerp(toastT.rotation, Quaternion.LookRotation(d, Vector3.up), Time.unscaledDeltaTime * 6f);
            toastT.localScale = Vector3.one * Mathf.Max(0.0001f, 1.35f * sc);
            if (toastCur.level == "ALERT")
                toastEdge.color = Color.Lerp(Red, Gold, 0.5f + 0.5f * Mathf.Sin(Time.unscaledTime * 12f));

            if (toastAge >= hold + 0.3f) toastCur = null;
        }

        static readonly string[] ReportLabels = { "CHEATING", "HATE SPEECH", "TOXICITY" };
        static readonly string[] ReportKeys = { "cheat", "hate", "toxic" };

        GameObject wSideGroup;
        TextMesh wSideName, wSideBody, wSideStatus;
        readonly WBtn[] wRepBtns = new WBtn[3];
        WBtn wSaveBtn;
        int repArmActor = -2, repArmKind = -1; float repArmUntil, repCool, nextSide, sideStatusUntil; string sideStatus = "";
        bool reportDumped;

        void BuildSide(Transform root, float hw, float hh)
        {
            const float sideW = 0.26f;
            float cx = -hw - 0.026f - sideW / 2f;
            wSideGroup = new GameObject("ReportScreen");
            wSideGroup.transform.SetParent(root, false);
            var g = wSideGroup.transform;
            WQuad(g, "SideBorder", cx, 0, sideW + 0.008f, PanelH + 0.008f, CyanDim, -2);
            WQuad(g, "SideGlass", cx, 0, sideW, PanelH, new Color(0f, 0.02f, 0.01f, 0.97f), -1);
            WQuad(g, "SideTickT", cx, hh, 0.05f, 0.003f, Gold, 0);
            WQuad(g, "SideTickB", cx, -hh, 0.05f, 0.003f, Gold, 0);
            WText(g, "REPORT PLAYER", cx, hh - 0.016f, 0.0014f, Gold, TextAnchor.MiddleCenter, 4, true);
            WQuad(g, "SideRule", cx, hh - 0.03f, sideW - 0.02f, 0.002f, Gold, 1);
            wSideName = WText(g, "", cx, hh - 0.045f, 0.0012f, Color.white, TextAnchor.MiddleCenter, 4, true);
            wSideBody = WText(g, "", cx - sideW / 2f + 0.01f, hh - 0.059f, 0.00082f, Ice, TextAnchor.UpperLeft, 4);
            wSideStatus = WText(g, "", cx, -hh + 0.136f, 0.00078f, Gold, TextAnchor.MiddleCenter, 4);
            for (int k = 0; k < 3; k++)
            {
                int kind = k;
                wRepBtns[k] = AddBtn("REPORT: " + ReportLabels[k], cx, -hh + 0.112f - 0.03f * k, sideW - 0.03f, 0.024f, 0.00105f, () => OnReportPressed(kind), -1, g);
            }
            wSaveBtn = AddBtn("SAVE EVIDENCE", cx, -hh + 0.022f, sideW - 0.03f, 0.024f, 0.00105f, () => OnSavePressed(), -1, g);
            wSideGroup.SetActive(false);
        }

        VRRig ReportTarget()
        {
            var r = Selected();
            return (r != null && !r.isOfflineVRRig) ? r : null;
        }

        void SideStatus(string t) { sideStatus = t; sideStatusUntil = Time.unscaledTime + 4f; }

        void OnSavePressed()
        {
            var r = ReportTarget();
            if (r == null) { SideStatus("Select another player first."); return; }
            Sfx(sfxTab);
            SideStatus(SaveEvidence(r, "manual save") ? "Evidence saved to VibraiumReports.txt" : "Couldn't write the evidence file.");
        }

        void OnReportPressed(int kind)
        {
            var r = ReportTarget();
            if (r == null) { SideStatus("Select another player first."); return; }
            int actor = ActorOf(r);
            if (repArmActor != actor || repArmKind != kind || Time.unscaledTime > repArmUntil)
            {
                repArmActor = actor; repArmKind = kind; repArmUntil = Time.unscaledTime + 4f;
                Sfx(sfxNav);
                return;
            }
            repArmActor = -2; repArmKind = -1;
            if (Time.unscaledTime < repCool) { SideStatus("Wait a few seconds between reports."); return; }
            repCool = Time.unscaledTime + 10f;
            SaveEvidence(r, "report: " + ReportLabels[kind]);
            bool ok = TryGameReport(r, kind);
            Sfx(ok ? sfxJoin : sfxLeave);
            SideStatus(ok ? "Reported for " + ReportLabels[kind].ToLowerInvariant() + "." : "Game report not reachable. Evidence saved, use the scoreboard.");
        }

        bool SaveEvidence(VRRig r, string why)
        {
            try
            {
                var md = MdcOf(r);
                var sb = new StringBuilder();
                sb.AppendLine("==== " + DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + "  (" + why + ")");
                sb.AppendLine("Room:     " + (InRoom() ? RoomName() : "n/a"));
                sb.AppendLine("Name:     " + NameOf(r));
                sb.AppendLine("UserId:   " + UserIdOf(r));
                sb.AppendLine("Platform: " + PlatformOf(r));
                sb.AppendLine("MDC:      " + md.score + "/100 " + MdcLabel(md.score));
                foreach (var w in md.why) sb.AppendLine("  - " + w);
                foreach (var m in ModsOf(r)) sb.AppendLine("  known menu: " + m);
                foreach (var x in SuspectPropsOf(r)) sb.AppendLine("  property:   " + x);
                sb.AppendLine("Net:      " + NetLine(r));
                sb.AppendLine("Movement: " + StrikesOf(r) + " strikes  " + MoveSummary(r));
                sb.AppendLine();
                System.IO.File.AppendAllText(System.IO.Path.Combine(Paths.BepInExRootPath, "VibraiumReports.txt"), sb.ToString());
                return true;
            }
            catch (Exception e) { Logger.LogWarning("Evidence save: " + e.Message); return false; }
        }

        bool TryGameReport(VRRig r, int kind)
        {
            try
            {
                Type lineType = null;
                foreach (var asm in AppDomain.CurrentDomain.GetAssemblies())
                {
                    if (!asm.GetName().Name.StartsWith("Assembly-CSharp")) continue;
                    foreach (var t in asm.GetTypes()) if (t.Name == "GorillaPlayerScoreboardLine") { lineType = t; break; }
                    if (lineType != null) break;
                }
                if (lineType == null) { Logger.LogInfo("[Report] GorillaPlayerScoreboardLine type not found."); return false; }

                if (!reportDumped)
                {
                    reportDumped = true;
                    var sb = new StringBuilder("[Report] scoreboard line members:\n");
                    const BindingFlags F = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic | BindingFlags.DeclaredOnly;
                    foreach (var f in lineType.GetFields(F)) sb.AppendLine("  field  " + f.FieldType.Name + " " + f.Name);
                    foreach (var m in lineType.GetMethods(F))
                    {
                        var pl = new StringBuilder();
                        foreach (var pp in m.GetParameters()) pl.Append(pp.ParameterType.Name + " " + pp.Name + ", ");
                        sb.AppendLine("  method " + m.ReturnType.Name + " " + m.Name + "(" + pl + ")");
                    }
                    Logger.LogInfo(sb.ToString());
                }

                int actor = ActorOf(r);
                foreach (var obj in UnityEngine.Object.FindObjectsByType(lineType, FindObjectsSortMode.None))
                {
                    bool match = (Member(obj, "playerVRRig") as VRRig) == r;
                    if (!match)
                    {
                        var np = Member(obj, "linePlayer");
                        var an = Member(np, "ActorNumber");
                        if (an is int && (int)an == actor) match = true;
                    }
                    if (!match) continue;

                    foreach (var m in lineType.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic))
                    {
                        if (m.Name != "PressButton") continue;
                        var ps = m.GetParameters();
                        if (ps.Length != 2 || ps[0].ParameterType != typeof(bool) || !ps[1].ParameterType.IsEnum) continue;
                        object reason = null;
                        foreach (var n in Enum.GetNames(ps[1].ParameterType))
                            if (n.IndexOf(ReportKeys[kind], StringComparison.OrdinalIgnoreCase) >= 0) { reason = Enum.Parse(ps[1].ParameterType, n); break; }
                        if (reason == null) { Logger.LogInfo("[Report] no '" + ReportKeys[kind] + "' reason in " + ps[1].ParameterType.Name + ": " + string.Join(", ", Enum.GetNames(ps[1].ParameterType))); return false; }
                        m.Invoke(obj, new object[] { true, reason });
                        Logger.LogInfo("[Report] pressed game report (" + ReportLabels[kind] + ") for " + NameOf(r));
                        return true;
                    }
                }
                Logger.LogInfo("[Report] no scoreboard line matched " + NameOf(r) + " (open the scoreboard once, then try again).");
                return false;
            }
            catch (Exception e) { Logger.LogWarning("[Report] " + e.Message); return false; }
        }

        void SideTick(bool behind)
        {
            if (wSideGroup == null) return;
            var r = ReportTarget();
            bool show = r != null && !behind && openAnim > 0.5f;
            if (wSideGroup.activeSelf != show) wSideGroup.SetActive(show);
            if (!show) { repArmActor = -2; repArmKind = -1; return; }
            if (Time.unscaledTime < nextSide) { RefreshRepButtons(r); return; }
            nextSide = Time.unscaledTime + 0.2f;

            var md = MdcOf(r);
            wSideName.text = NameOf(r);
            var sb = new StringBuilder();
            sb.AppendLine(C(Gold, "MDC ") + C(MdcColor(md.score), md.score + "/100  " + MdcLabel(md.score)));
            for (int i = 0; i < md.why.Count && i < 3; i++)
            {
                string w = md.why[i]; if (w.Length > 36) w = w.Substring(0, 35) + ".";
                sb.AppendLine(C(CyanDim, "- ") + w);
            }
            if (md.why.Count == 0) sb.AppendLine(C(CyanDim, "no evidence against them"));
            sb.AppendLine(C(Gold, "PLATFORM ") + PlatformOf(r) + C(Gold, "   FPS ") + FpsText(FpsOf(r)));
            string uid = UserIdOf(r); if (uid.Length > 12) uid = uid.Substring(0, 12) + "..";
            sb.AppendLine(C(Gold, "ID ") + uid);
            wSideBody.text = sb.ToString();
            RefreshRepButtons(r);
        }

        void RefreshRepButtons(VRRig r)
        {
            bool anyArmed = false;
            for (int k = 0; k < 3; k++)
            {
                bool armed = repArmKind == k && repArmActor == ActorOf(r) && Time.unscaledTime < repArmUntil;
                anyArmed |= armed;
                wRepBtns[k].idle = armed ? new Color(0.5f, 0.06f, 0.04f, 0.95f) : new Color(0.15f, 0.04f, 0.02f, 0.95f);
                if (wRepBtns[k].label != null) wRepBtns[k].label.text = armed ? "PRESS AGAIN TO CONFIRM" : "REPORT: " + ReportLabels[k];
            }
            if (wSideStatus != null)
                wSideStatus.text = Time.unscaledTime < sideStatusUntil ? sideStatus
                                 : anyArmed ? C(Gold, "Only report real rule-breaking.") : "";
        }

        readonly Dictionary<int, float> autoLowSince = new Dictionary<int, float>();
        readonly HashSet<int> autoDone = new HashSet<int>();
        int autoCount;
        const int AutoReportMax = 3;

        void AutoReportScan()
        {
            if (setAuto == null || !setAuto.Value) return;
            float now = Time.unscaledTime;
            foreach (var o in rigs)
            {
                if (o == null || o.isOfflineVRRig) continue;
                int a = ActorOf(o);
                if (a < 0 || autoDone.Contains(a)) continue;
                var md = MdcOf(o);
                MoveInfo mv; moves.TryGetValue(o.GetInstanceID(), out mv);
                if (md.score >= 10 || LagReason(o, mv) != null) { autoLowSince.Remove(a); continue; }
                float since;
                if (!autoLowSince.TryGetValue(a, out since)) { autoLowSince[a] = now; continue; }
                if (now - since < 10f) continue;

                int hot; float at;
                bool hard = ModsOf(o).Count > 0
                         || (evHot.TryGetValue(a, out hot) && hot >= 2)
                         || (netAlertAt.TryGetValue(a, out at) && now - at < 120f);
                if (!hard || autoCount >= AutoReportMax || now < repCool) continue;

                autoDone.Add(a); autoCount++; repCool = now + 10f;
                SaveEvidence(o, "AUTO-REPORT cheating, MDC " + md.score);
                bool ok = TryGameReport(o, 0);
                Notify("ALERT", (ok ? "AUTO-REPORTED " : "AUTO-REPORT FAILED for ") + NameOf(o) + "  (MDC " + md.score + ")");
            }
        }

        GameObject gunGo; Mesh boxMesh; Material gunMat, laserMat, tracerMat;
        LineRenderer laser, tracer;
        bool prevTrig; float tracerT; string gunMsg = ""; float gunMsgUntil;
        VRRig gunHover;

        static Mesh BuildBoxMesh()
        {
            var v = new List<Vector3>(); var t = new List<int>();
            Vector3[] n = { Vector3.right, Vector3.left, Vector3.up, Vector3.down, Vector3.forward, Vector3.back };
            for (int f = 0; f < 6; f++)
            {
                Vector3 nn = n[f];
                Vector3 u = (f == 2 || f == 3) ? Vector3.forward : Vector3.up;
                Vector3 w = Vector3.Cross(nn, u);
                Vector3 center = nn * 0.5f;
                int i0 = v.Count;
                v.Add(center - u * 0.5f - w * 0.5f); v.Add(center + u * 0.5f - w * 0.5f);
                v.Add(center + u * 0.5f + w * 0.5f); v.Add(center - u * 0.5f + w * 0.5f);
                t.Add(i0); t.Add(i0 + 1); t.Add(i0 + 2); t.Add(i0); t.Add(i0 + 2); t.Add(i0 + 3);
                t.Add(i0); t.Add(i0 + 2); t.Add(i0 + 1); t.Add(i0); t.Add(i0 + 3); t.Add(i0 + 2);
            }
            var m = new Mesh(); m.SetVertices(v); m.SetTriangles(t, 0); m.RecalculateNormals(); m.RecalculateBounds();
            return m;
        }

        LineRenderer NewLine(string name, float width, Material mat)
        {
            var go = new GameObject(name);
            go.transform.SetParent(gunGo.transform, false);
            var lr = go.AddComponent<LineRenderer>();
            lr.positionCount = 2; lr.useWorldSpace = true;
            lr.startWidth = width; lr.endWidth = width;
            lr.sharedMaterial = mat;
            lr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            lr.receiveShadows = false;
            return lr;
        }

        void GunPart(string name, Vector3 pos, Vector3 size, Color col)
        {
            var go = new GameObject(name);
            go.transform.SetParent(gunGo.transform, false);
            go.transform.localPosition = pos; go.transform.localScale = size;
            go.AddComponent<MeshFilter>().sharedMesh = boxMesh;
            var m = new Material(gunMat); m.color = col;
            go.AddComponent<MeshRenderer>().sharedMaterial = m;
        }

        void BuildGun()
        {
            var sh = FindWristShader();
            if (sh == null) throw new Exception("no shader for gun");
            gunMat = new Material(sh);
            laserMat = new Material(sh); tracerMat = new Material(sh);
            boxMesh = BuildBoxMesh();
            gunGo = new GameObject("VibraiumGun");
            UnityEngine.Object.DontDestroyOnLoad(gunGo);
            GunPart("Body", new Vector3(0f, 0f, 0.05f), new Vector3(0.03f, 0.05f, 0.11f), new Color(0.02f, 0.06f, 0.03f));
            GunPart("Barrel", new Vector3(0f, 0.012f, 0.13f), new Vector3(0.016f, 0.016f, 0.08f), new Color(0.03f, 0.18f, 0.07f));
            GunPart("Stripe", new Vector3(0f, 0.027f, 0.05f), new Vector3(0.032f, 0.004f, 0.1f), Gold);
            GunPart("Core", Vector3.zero, new Vector3(0.034f, 0.02f, 0.02f), Cyan);
            laser = NewLine("VibraiumLaser", 0.004f, laserMat);
            tracer = NewLine("VibraiumTracer", 0.02f, tracerMat);
            tracer.enabled = false;
        }

        void GunTick()
        {
            bool active = gunEnabled && wristShow && !wristFailed && Camera.main != null;
            if (gunGo == null)
            {
                if (!active) return;
                BuildGun();
            }
            var rh = RightHandT();
            bool on = active && rh != null;
            gunGo.SetActive(on);
            if (!on) { prevTrig = false; tracerT = 0f; return; }

            gunGo.transform.position = rh.position;
            gunGo.transform.rotation = rh.rotation;
            Vector3 muzzle = rh.TransformPoint(new Vector3(0f, 0.012f, 0.18f));
            Vector3 dir = rh.forward;

            VRRig best = null; float bestT = 40f; Vector3 bestPt = Vector3.zero;
            foreach (var r in rigs)
            {
                if (r == null || r.isOfflineVRRig) continue;
                Transform ht = HandTargetOf(r, "head");
                Vector3 target = ht != null ? ht.position : r.transform.position + Vector3.up * 0.5f;
                Vector3 to = target - muzzle;
                float t = Vector3.Dot(to, dir);
                if (t < 0.2f || t > bestT) continue;
                float off = (to - dir * t).magnitude;
                if (off <= 0.3f + 0.04f * t) { best = r; bestT = t; bestPt = target; }
            }
            gunHover = best;
            Vector3 endPt = best != null ? bestPt : muzzle + dir * 30f;

            Color lc = best != null ? Red : Cyan;
            float pulse = 0.5f + 0.5f * Mathf.Sin(Time.unscaledTime * (best != null ? 18f : 3f));
            laserMat.color = new Color(lc.r, lc.g, lc.b, 0.35f + 0.4f * pulse);
            laser.enabled = setLaser.Value;
            laser.SetPosition(0, muzzle);
            laser.SetPosition(1, endPt);
            float lw = best != null ? 0.006f : 0.003f;
            laser.startWidth = lw; laser.endWidth = lw;

            var i = ControllerInputPoller.instance;
            bool trig = i != null && i.rightControllerIndexFloat > 0.75f;
            if (trig && !prevTrig)
            {
                tracerT = 0.18f;
                tracer.SetPosition(0, muzzle);
                tracer.SetPosition(1, endPt);
                if (best != null)
                {
                    selectedActor = ActorOf(best);
                    gunMsg = C(Cyan, "TARGET LOCKED: ") + NameOf(best);
                    Sfx(sfxJoin);
                }
                else { gunMsg = C(CyanDim, "no target"); Sfx(sfxNav); }
                gunMsgUntil = Time.unscaledTime + 2f;
            }
            prevTrig = trig;

            if (tracerT > 0f)
            {
                tracerT -= Time.unscaledDeltaTime;
                float a = Mathf.Clamp01(tracerT / 0.18f);
                tracer.enabled = true;
                tracerMat.color = new Color(1f, 0.8f, 0.25f, a);
                tracer.startWidth = 0.02f * a; tracer.endWidth = 0.004f * a;
            }
            else tracer.enabled = false;
        }

        static readonly string[] OwnerPlayFabIds = { "PUT_YOUR_PLAYFAB_ID_HERE" };
        readonly Dictionary<int, Transform> crowns = new Dictionary<int, Transform>();
        Mesh crownMesh; Material crownMat; bool ownIdLogged;

        static bool IsOwner(VRRig r)
        {
            string id = UserIdOf(r);
            if (string.IsNullOrEmpty(id) || id == "n/a") return false;
            foreach (var o in OwnerPlayFabIds) if (string.Equals(o, id, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        Mesh BuildCrownMesh()
        {
            const int pts = 5; const float rad = 0.11f, baseH = 0f, bandH = 0.05f, tipH = 0.14f;
            var v = new List<Vector3>(); var t = new List<int>();
            int n = pts * 2;
            for (int i = 0; i < n; i++)
            {
                float a = i * Mathf.PI * 2f / n;
                float x = Mathf.Cos(a) * rad, z = Mathf.Sin(a) * rad;
                v.Add(new Vector3(x, baseH, z));
                v.Add(new Vector3(x, (i % 2 == 0) ? tipH : bandH + 0.02f, z));
            }
            for (int i = 0; i < n; i++)
            {
                int j = (i + 1) % n;
                int b0 = i * 2, t0 = i * 2 + 1, b1 = j * 2, t1 = j * 2 + 1;
                t.Add(b0); t.Add(t0); t.Add(t1); t.Add(b0); t.Add(t1); t.Add(b1);
                t.Add(b0); t.Add(t1); t.Add(t0); t.Add(b0); t.Add(b1); t.Add(t1);
            }
            var m = new Mesh(); m.SetVertices(v); m.SetTriangles(t, 0); m.RecalculateNormals(); m.RecalculateBounds();
            return m;
        }

        void CrownTick()
        {
            if (!ownIdLogged)
            {
                try
                {
                    var me = PhotonNetwork.LocalPlayer;
                    if (me != null && !string.IsNullOrEmpty(me.UserId))
                    {
                        ownIdLogged = true;
                        Logger.LogInfo("Your PlayFab ID (Photon UserId): " + me.UserId + "   <- put this in OwnerPlayFabIds");
                    }
                }
                catch { }
            }
            if (crownMesh == null)
            {
                crownMesh = BuildCrownMesh();
                var sh = FindWristShader();
                crownMat = new Material(sh); crownMat.color = new Color(1f, 0.78f, 0.15f, 1f);
            }
            var seen = new HashSet<int>();
            foreach (var r in rigs)
            {
                if (r == null || r.isOfflineVRRig || !IsOwner(r)) continue;
                int id = r.GetInstanceID(); seen.Add(id);
                Transform c;
                if (!crowns.TryGetValue(id, out c) || c == null)
                {
                    var go = new GameObject("VibraiumCrown");
                    go.AddComponent<MeshFilter>().sharedMesh = crownMesh;
                    go.AddComponent<MeshRenderer>().sharedMaterial = crownMat;
                    c = go.transform; crowns[id] = c;
                }
                Transform head = HandTargetOf(r, "head");
                Vector3 basePos = head != null ? head.position : r.transform.position + Vector3.up * 0.9f;
                if (!FinitePos(basePos)) continue;
                float bob = Mathf.Sin(Time.unscaledTime * 2f) * 0.015f;
                c.position = basePos + Vector3.up * (0.2f + bob);
                c.rotation = Quaternion.Euler(0f, Time.unscaledTime * 60f, 0f);
                c.localScale = Vector3.one;
            }
            var gone = new List<int>();
            foreach (var kv in crowns) if (!seen.Contains(kv.Key)) gone.Add(kv.Key);
            foreach (var k in gone) { if (crowns[k] != null) Destroy(crowns[k].gameObject); crowns.Remove(k); }
        }

        Mesh discMesh; Material discMat;
        readonly Dictionary<int, Transform[]> discs = new Dictionary<int, Transform[]>();
        const float PlatHandStill = 0.45f;
        const float PlatHoverSecs = 0.8f;
        const float PlatLead = 0.12f;
        const float PlatRadius = 0.32f;

        void PlatformSample(VRRig r, MoveInfo m, float now)
        {
            if (m.lh == null) m.lh = HandTargetOf(r, "leftHand");
            if (m.rh == null) m.rh = HandTargetOf(r, "rightHand");
            if (m.lh == null || m.rh == null) return;
            Vector3 L = m.lh.position, R = m.rh.position;
            if (!FinitePos(L) || !FinitePos(R)) { m.hasHands = false; return; }
            float dt = now - m.lastHT;
            if (m.hasHands && dt > 0.02f && dt < 1f)
            {
                bool still = (L - m.lastL).sqrMagnitude < 1e-6f && (R - m.lastR).sqrMagnitude < 1e-6f
                          && (r.transform.position - m.lastBody).sqrMagnitude < 1e-6f;
                if (still) m.frozenT += dt;
                else { if (m.frozenT > 0.35f) m.laggyUntil = now + 10f; m.frozenT = 0f; }
                m.velL = Vector3.Lerp(m.velL, (L - m.lastL) / dt, 0.5f);
                m.velR = Vector3.Lerp(m.velR, (R - m.lastR) / dt, 0.5f);
                m.gripL = r.leftMiddle.calcT > 0.6f;
                m.gripR = r.rightMiddle.calcT > 0.6f;
                bool bodyStill = Mathf.Abs((r.transform.position - m.lastPos).y) < 0.01f || Mathf.Abs(m.velL.y) < 2f;
                m.hoverL = (m.gripL && m.velL.magnitude < PlatHandStill && HandInAir(L)) ? m.hoverL + dt : 0f;
                m.hoverR = (m.gripR && m.velR.magnitude < PlatHandStill && HandInAir(R)) ? m.hoverR + dt : 0f;
                if ((m.hoverL > PlatHoverSecs || m.hoverR > PlatHoverSecs) && now > m.platCool)
                {
                    m.platCool = now + 4f;
                    m.platSeen++;
                    Strike(m, now, "PLATFORMS (hand held in mid-air)");
                    if (m.platSeen == 2 && !m.platNotified)
                    {
                        m.platNotified = true;
                        Notify("WARN", "PLATFORMS: " + NameOf(r) + " seems to be standing on platforms.");
                    }
                }
            }
            m.lastL = L; m.lastR = R; m.lastHT = now; m.hasHands = true; m.lastBody = r.transform.position;
        }

        static bool HandInAir(Vector3 hand)
        {
            return !Physics.Raycast(hand + Vector3.up * 0.1f, Vector3.down, 0.45f);
        }

        static Mesh BuildDiscMesh(int seg, float radius)
        {
            var v = new List<Vector3> { Vector3.zero }; var t = new List<int>();
            for (int i = 0; i <= seg; i++)
            {
                float a = i * Mathf.PI * 2f / seg;
                v.Add(new Vector3(Mathf.Cos(a) * radius, 0f, Mathf.Sin(a) * radius));
            }
            for (int i = 1; i <= seg; i++)
            {
                t.Add(0); t.Add(i); t.Add(i + 1);
                t.Add(0); t.Add(i + 1); t.Add(i);
            }
            var m = new Mesh(); m.SetVertices(v); m.SetTriangles(t, 0); m.RecalculateNormals(); m.RecalculateBounds();
            return m;
        }

        void PlatformTick()
        {
            bool on = setPlat != null && setPlat.Value;
            var seen = new HashSet<int>();
            if (on)
            {
                if (discMesh == null)
                {
                    var sh = FindWristShader();
                    if (sh == null) return;
                    discMesh = BuildDiscMesh(28, PlatRadius);
                    discMat = new Material(sh); discMat.color = new Color(1f, 0.72f, 0.1f, 0.3f);
                }
                foreach (var r in rigs)
                {
                    if (r == null || r.isOfflineVRRig) continue;
                    MoveInfo m;
                    if (!moves.TryGetValue(r.GetInstanceID(), out m) || m.platSeen < 2 || m.lh == null || m.rh == null) continue;
                    int id = r.GetInstanceID(); seen.Add(id);
                    Transform[] d;
                    if (!discs.TryGetValue(id, out d) || d[0] == null)
                    {
                        d = new Transform[2];
                        for (int k = 0; k < 2; k++)
                        {
                            var go = new GameObject("VibraiumPlatform");
                            go.AddComponent<MeshFilter>().sharedMesh = discMesh;
                            var mr = go.AddComponent<MeshRenderer>();
                            mr.sharedMaterial = new Material(discMat);
                            d[k] = go.transform;
                        }
                        discs[id] = d;
                    }
                    for (int k = 0; k < 2; k++)
                    {
                        bool left = k == 0;
                        Transform h = left ? m.lh : m.rh;
                        Vector3 vel = left ? m.velL : m.velR;
                        bool grip = left ? m.gripL : m.gripR;
                        Vector3 lead = new Vector3(vel.x, 0f, vel.z) * PlatLead;
                        Vector3 dp = h.position + lead + Vector3.down * 0.04f;
                        if (!FinitePos(dp)) { d[k].gameObject.SetActive(false); continue; }
                        d[k].gameObject.SetActive(true);
                        d[k].position = dp;
                        d[k].rotation = Quaternion.identity;
                        float pulse = 0.5f + 0.5f * Mathf.Sin(Time.unscaledTime * 6f);
                        d[k].GetComponent<MeshRenderer>().sharedMaterial.color =
                            grip ? new Color(1f, 0.72f, 0.1f, 0.35f + 0.2f * pulse) : new Color(0.1f, 1f, 0.35f, 0.12f);
                    }
                }
            }
            var gone = new List<int>();
            foreach (var kv in discs) if (!seen.Contains(kv.Key)) gone.Add(kv.Key);
            foreach (var k in gone)
            {
                foreach (var t in discs[k]) if (t != null) Destroy(t.gameObject);
                discs.Remove(k);
            }
        }

        class MoveInfo
        {
            public Vector3 lastPos; public float lastT; public bool has;
            public float peak;
            public float upTime;
            public float maxReach;
            public List<float> strikes = new List<float>();
            public List<string> why = new List<string>();
            public float lastStrikeAt;
            public float medianPeak;
            public Transform lh, rh; public Vector3 lastL, lastR, velL, velR; public float lastHT; public bool hasHands;
            public float hoverL, hoverR; public bool gripL, gripR; public int platSeen; public float platCool; public bool platNotified;
            public bool laggy; public float laggyUntil, frozenT; public Vector3 lastBody;
        }
        readonly Dictionary<int, MoveInfo> moves = new Dictionary<int, MoveInfo>();
        float nextMoveSample; bool moveErr, crownErr, gunErr, alertErr, toastErr, platErr;
        const float SpeedFloor = 16f;
        const float TeleportJump = 60f;
        const float ReachFloor = 1.6f;
        const float ClimbSpeed = 6f;
        const float ClimbSecs = 2.0f;
        const int FlagStrikes = 3;

        Transform HandTargetOf(VRRig r, string side)
        {
            try
            {
                var hand = Member(r, side);
                if (hand == null) return null;
                return Member(hand, "rigTarget") as Transform;
            }
            catch { return null; }
        }

        string LagReason(VRRig r, MoveInfo m)
        {
            int f = FpsOf(r);
            if (f > 0 && f < 40) return "low FPS (" + f + ")";
            var pv = Member(r, "ping", "Ping", "pingMs");
            if (pv != null)
            {
                try { int p = Convert.ToInt32(pv); if (p > 180) return "high ping (" + p + " ms)"; } catch { }
            }
            if (m != null && Time.unscaledTime < m.laggyUntil) return "unstable connection";
            return null;
        }

        static bool FinitePos(Vector3 v)
        {
            return !(float.IsNaN(v.x) || float.IsNaN(v.y) || float.IsNaN(v.z)
                  || float.IsInfinity(v.x) || float.IsInfinity(v.y) || float.IsInfinity(v.z))
                && Mathf.Abs(v.x) < 100000f && Mathf.Abs(v.y) < 100000f && Mathf.Abs(v.z) < 100000f;
        }

        void MoveTick()
        {
            if (setMove != null && !setMove.Value) return;
            if (Time.unscaledTime < nextMoveSample) return;
            float dt0 = 0.1f;
            nextMoveSample = Time.unscaledTime + dt0;
            var seen = new HashSet<int>();
            foreach (var r in rigs)
            {
                if (r == null || r.isOfflineVRRig) continue;
                int id = r.GetInstanceID();
                seen.Add(id);
                MoveInfo m;
                if (!moves.TryGetValue(id, out m)) { m = new MoveInfo(); moves[id] = m; }
                string lagWhy = LagReason(r, m);
                m.laggy = lagWhy != null;
                Vector3 pos = r.transform.position;
                if (!FinitePos(pos)) { m.has = false; continue; }
                float now = Time.unscaledTime;
                if (m.has)
                {
                    float dt = now - m.lastT;
                    if (dt > 0.02f)
                    {
                        Vector3 d = pos - m.lastPos;
                        float spd = d.magnitude / dt;
                        if (spd >= TeleportJump) { m.upTime = 0; }
                        else
                        {
                            if (spd > m.peak && !m.laggy) m.peak = spd;
                            float vy = d.y / dt;
                            if (vy > ClimbSpeed) m.upTime += dt; else m.upTime = 0;
                            if (m.upTime >= ClimbSecs) { Strike(m, now, "FLYING (climbs " + vy.ToString("0") + " m/s)"); m.upTime = 0; }
                        }
                    }
                }
                m.lastPos = pos; m.lastT = now; m.has = true;
                try { PlatformSample(r, m, now); } catch { }

                Transform ht = HandTargetOf(r, "head");
                if (ht == null) { var hm = Member(r, "headMesh") as GameObject; if (hm != null) ht = hm.transform; }
                var lh = HandTargetOf(r, "leftHand");
                var rh = HandTargetOf(r, "rightHand");
                if (ht != null)
                {
                    float reach = 0f;
                    if (lh != null) reach = Mathf.Max(reach, Vector3.Distance(ht.position, lh.position));
                    if (rh != null) reach = Mathf.Max(reach, Vector3.Distance(ht.position, rh.position));
                    if (reach > m.maxReach) m.maxReach = reach;
                    if (reach > ReachFloor) Strike(m, now, "LONG ARMS (" + reach.ToString("0.0") + " m)");
                }
            }
            var gone = new List<int>();
            foreach (var kv in moves) if (!seen.Contains(kv.Key)) gone.Add(kv.Key);
            foreach (var k in gone) moves.Remove(k);

            var peaks = new List<float>();
            foreach (var kv in moves) peaks.Add(kv.Value.peak);
            peaks.Sort();
            float med = peaks.Count > 0 ? peaks[peaks.Count / 2] : 0f;
            foreach (var kv in moves)
            {
                var m = kv.Value;
                m.medianPeak = med;
                if (m.peak > SpeedFloor && m.peak > med * 2f)
                {
                    Strike(m, Time.unscaledTime, "SPEED (" + m.peak.ToString("0") + " m/s, lobby median " + med.ToString("0") + ")");
                    m.peak = 0f;
                }
            }
        }

        void Strike(MoveInfo m, float now, string why)
        {
            if (m.laggy) return;
            if (now - m.lastStrikeAt < 3f) return;
            m.lastStrikeAt = now;
            m.strikes.Add(now);
            m.why.Add(why);
            if (m.why.Count > 6) m.why.RemoveAt(0);
        }

        int StrikesOf(VRRig r)
        {
            MoveInfo m;
            if (r == null || !moves.TryGetValue(r.GetInstanceID(), out m)) return 0;
            m.strikes.RemoveAll(t => Time.unscaledTime - t > 60f);
            return m.strikes.Count;
        }

        bool MoveFlagged(VRRig r) { return StrikesOf(r) >= FlagStrikes; }

        string MoveSummary(VRRig r)
        {
            MoveInfo m;
            if (r == null || !moves.TryGetValue(r.GetInstanceID(), out m) || m.why.Count == 0) return "";
            return m.why[m.why.Count - 1];
        }

        bool HasRareProp(VRRig r)
        {
            if (propTotal < 4) return false;
            var p = PhotonPlayerOf(r);
            if (p == null || p.CustomProperties == null) return false;
            foreach (var key in p.CustomProperties.Keys)
            {
                string k = key as string;
                int c;
                if (k == null || IsLabelled(k) || IgnoredProp(k)) continue;
                if (propCounts.TryGetValue(k, out c) && c <= propTotal * 0.4f) return true;
            }
            return false;
        }

        static Texture2D NewTex(int w, int h)
        {
            var t = new Texture2D(w, h, TextureFormat.RGBA32, false);
            t.hideFlags = HideFlags.HideAndDontSave;
            t.wrapMode = TextureWrapMode.Clamp;
            return t;
        }

        static Texture2D MakeSolid(Color c)
        {
            var t = NewTex(1, 1);
            t.SetPixel(0, 0, c);
            t.Apply();
            return t;
        }

        static Texture2D MakeBordered(Color fill, Color border, int bw = 2, int size = 12)
        {
            var t = NewTex(size, size);
            for (int y = 0; y < size; y++)
                for (int x = 0; x < size; x++)
                {
                    bool edge = x < bw || y < bw || x >= size - bw || y >= size - bw;
                    t.SetPixel(x, y, edge ? border : fill);
                }
            t.Apply();
            return t;
        }

        static Texture2D MakeReactor(int s)
        {
            var t = NewTex(s, s);
            for (int y = 0; y < s; y++)
                for (int x = 0; x < s; x++)
                {
                    float dx = (x + 0.5f) / s * 2f - 1f;
                    float dy = (y + 0.5f) / s * 2f - 1f;
                    float r = Mathf.Sqrt(dx * dx + dy * dy);
                    float ang = Mathf.Atan2(dy, dx);
                    float seg = Mathf.Repeat(ang / (Mathf.PI * 2f) * 10f, 1f);

                    float a = 0f;
                    Color c = Cyan;

                    if (r < 0.22f)
                    {
                        a = 1f;
                        c = Color.Lerp(Color.white, Cyan, r / 0.22f);
                    }
                    else
                    {
                        a = Mathf.Max(a, Mathf.Clamp01(1f - (r - 0.22f) / 0.30f) * 0.35f);
                        if (r > 0.34f && r < 0.47f && seg > 0.14f) a = 0.95f;
                        if (r > 0.64f && r < 0.68f) a = Mathf.Max(a, 0.9f);
                        if (r > 0.86f && r < 0.92f) a = Mathf.Max(a, seg < 0.5f ? 0.85f : 0.35f);
                    }
                    if (r > 0.97f) a = 0f;

                    t.SetPixel(x, y, new Color(c.r, c.g, c.b, a));
                }
            t.Apply();
            return t;
        }

        void SetButtonStyle(GUIStyle s, Texture2D normal, Texture2D hover, Texture2D active, Color text)
        {
            s.border = new RectOffset(2, 2, 2, 2);
            s.normal.background = normal;   s.normal.textColor = text;
            s.hover.background = hover;     s.hover.textColor = Color.white;
            s.active.background = active;   s.active.textColor = Color.white;
            s.onNormal.background = active; s.onNormal.textColor = Color.white;
            s.alignment = TextAnchor.MiddleCenter;
            s.fontSize = 12;
            s.fontStyle = FontStyle.Bold;
        }

        void InitStyles()
        {
            if (skin != null) return;

            skin = UnityEngine.Object.Instantiate(GUI.skin);
            skin.hideFlags = HideFlags.HideAndDontSave;
            reactorTex = MakeReactor(128);

            var texWindow = MakeBordered(Panel, CyanDim, 2);
            var texIdle   = MakeBordered(new Color(0f, 0.04f, 0.02f, 0.9f), new Color(0.03f, 0.35f, 0.14f, 1f), 2);
            var texHover  = MakeBordered(PanelHi, Cyan, 2);
            var texOn     = MakeBordered(new Color(0.02f, 0.40f, 0.16f, 0.95f), Cyan, 2);
            var texListOn = MakeBordered(new Color(0.30f, 0.20f, 0.02f, 0.95f), Gold, 2);

            skin.window = new GUIStyle(skin.window);
            skin.window.border = new RectOffset(2, 2, 2, 2);
            skin.window.padding = new RectOffset(16, 16, 10, 10);
            skin.window.normal.background = texWindow;
            skin.window.onNormal.background = texWindow;

            skin.verticalScrollbar.normal.background = MakeSolid(new Color(0.01f, 0.10f, 0.04f, 0.8f));
            skin.verticalScrollbar.fixedWidth = 8;
            skin.verticalScrollbarThumb.normal.background = MakeSolid(CyanDim);
            skin.verticalScrollbarThumb.hover.background = MakeSolid(Cyan);
            skin.verticalScrollbarThumb.fixedWidth = 8;
            skin.verticalScrollbarUpButton.fixedHeight = 0;
            skin.verticalScrollbarDownButton.fixedHeight = 0;
            skin.horizontalScrollbar.fixedHeight = 0;
            skin.horizontalScrollbarThumb.fixedHeight = 0;
            skin.horizontalScrollbarLeftButton.fixedWidth = 0;
            skin.horizontalScrollbarRightButton.fixedWidth = 0;

            skin.label.richText = true;
            skin.label.fontSize = 13;
            skin.label.normal.textColor = Ice;
            skin.label.wordWrap = false;

            keyStyle = new GUIStyle(skin.label) { fontSize = 12, fontStyle = FontStyle.Bold };
            keyStyle.normal.textColor = Gold;
            valStyle = new GUIStyle(skin.label) { fontSize = 13 };
            valStyle.normal.textColor = Ice;
            headStyle = new GUIStyle(skin.label) { fontSize = 12, fontStyle = FontStyle.Bold };
            headStyle.normal.textColor = Cyan;
            titleStyle = new GUIStyle(skin.label) { fontSize = 20, fontStyle = FontStyle.Bold };
            titleStyle.normal.textColor = Gold;
            subStyle = new GUIStyle(skin.label) { fontSize = 11 };
            subStyle.normal.textColor = Cyan;
            footStyle = new GUIStyle(skin.label) { fontSize = 11 };
            footStyle.normal.textColor = CyanDim;

            tabOff = new GUIStyle(skin.button);
            SetButtonStyle(tabOff, texIdle, texHover, texOn, new Color(0.55f, 0.95f, 0.6f, 1f));
            tabOn = new GUIStyle(skin.button);
            SetButtonStyle(tabOn, texOn, texOn, texOn, Color.white);

            listOff = new GUIStyle(skin.button);
            SetButtonStyle(listOff, texIdle, texHover, texListOn, Ice);
            listOff.fontStyle = FontStyle.Normal;
            listOff.alignment = TextAnchor.MiddleLeft;
            listOff.padding = new RectOffset(8, 4, 3, 3);
            listOn = new GUIStyle(listOff);
            SetButtonStyle(listOn, texListOn, texListOn, texListOn, Gold);
            listOn.alignment = TextAnchor.MiddleLeft;
            listOn.padding = new RectOffset(8, 4, 3, 3);
        }

        static void Fill(Rect r, Color c)
        {
            var old = GUI.color;
            GUI.color = c;
            GUI.DrawTexture(r, Texture2D.whiteTexture);
            GUI.color = old;
        }

        static string Hex(Color c) { return ColorUtility.ToHtmlStringRGB(c); }

        void Header(string text)
        {
            GUILayout.Space(4);
            GUILayout.Label("// " + text, headStyle);
            var r = GUILayoutUtility.GetRect(1, 1, GUILayout.ExpandWidth(true));
            Fill(r, new Color(0.04f, 0.50f, 0.18f, 0.7f));
            GUILayout.Space(3);
        }

        void Row(string key, string value)
        {
            GUILayout.BeginHorizontal();
            GUILayout.Label(key.ToUpper(), keyStyle, GUILayout.Width(130));
            GUILayout.Label(value, valStyle);
            GUILayout.EndHorizontal();
        }

        void Meter(string label, float v)
        {
            v = Mathf.Clamp01(v);
            Rect r = GUILayoutUtility.GetRect(1, 18, GUILayout.ExpandWidth(true));
            GUI.Label(new Rect(r.x, r.y, 70, r.height), label, keyStyle);
            var track = new Rect(r.x + 74, r.y + 5, r.width - 74 - 50, 9);
            Fill(track, new Color(0.01f, 0.13f, 0.05f, 1f));
            Fill(new Rect(track.x, track.y, track.width * v, track.height), Color.Lerp(CyanDim, Cyan, v));
            for (int i = 1; i < 10; i++)
                Fill(new Rect(track.x + track.width * i / 10f, track.y, 1, track.height), new Color(0f, 0.03f, 0.01f, 0.9f));
            GUI.Label(new Rect(track.xMax + 6, r.y, 44, r.height), v.ToString("0.00"), valStyle);
        }

        void Led(string label, bool on)
        {
            Rect r = GUILayoutUtility.GetRect(1, 20, GUILayout.ExpandWidth(true));
            var box = new Rect(r.x + 2, r.y + 5, 11, 11);
            Fill(new Rect(box.x - 1, box.y - 1, box.width + 2, box.height + 2), on ? Red : new Color(0.03f, 0.35f, 0.14f, 1f));
            Fill(box, on ? new Color(1f, 0.45f, 0.4f, 1f) : new Color(0f, 0.05f, 0.02f, 1f));
            GUI.Label(new Rect(r.x + 22, r.y, 150, r.height), label, valStyle);
            string state = on ? "<color=#" + Hex(Red) + "><b>PRESSED</b></color>" : "<color=#" + Hex(CyanDim) + ">idle</color>";
            GUI.Label(new Rect(r.x + 170, r.y, 120, r.height), state, valStyle);
        }

        private const float PanelW = 0.34f, PanelH = 0.30f;
        private const float PanelLift = 0.25f;
        private const float PanelToward = 0.05f;
        private static readonly Vector3 FingerOffset = new Vector3(0f, 0f, 0.05f);
        private const float BodyTextSize = 0.00115f;

        private class WBtn
        {
            public float x, y, w, h;
            public Action act;
            public Material mat;
            public Color idle, hot;
            public int tabIndex = -1;
            public bool down;
            public float flash, punch;
            public Transform face;
            public GameObject group;
            public TextMesh label;
        }

        private GameObject wristRoot;
        private bool wristShow = true, prevX, wristFailed;
        private Font wfont;
        private Shader wshader;
        private Mesh quadMesh;
        private readonly List<WBtn> wbtns = new List<WBtn>();
        private TextMesh wBody, wPlayer, wFoot;
        private Transform wReactor, wFinger;
        private float nextBody, lastPress;

        private const string TitleFull = "VIBRAIUM MOD CHECKER";
        private float openAnim, bootT, tabAnim = 1f, alertUntil;
        private int lastTab = -1, lastRigCount = -1;
        private string alertText = "", lastRoomName = "";
        private TextMesh wTitle, wSub;

        static string SubtitleText()
        {
            int fps = Mathf.RoundToInt(localFps);
            return "MADE BY " + Author.ToUpper() + "  //  " + C(fps < 60 ? Red : Gold, fps + " FPS");
        }
        private Material wBorderMat, wScanMat;
        private Transform wScan;
        private Material wGlowMat, wThreatMat;
        private GameObject wGlowGo, wBackGroup;
        private float flipAngle;
        private Transform wThreatFill;
        private readonly List<Transform> wSparks = new List<Transform>();
        private readonly List<Material> wSparkMats = new List<Material>();
        private readonly List<Transform> wGrid = new List<Transform>();
        private float threat, threatShown, glitchT; private int lastSelId;
        private TextMesh wThreatLbl;
        private readonly HashSet<int> alerted = new HashSet<int>();

        private const float SfxVolume = 0.45f;
        private AudioSource wAudio;
        private AudioClip sfxTab, sfxNav, sfxOpen, sfxClose, sfxJoin, sfxLeave, sfxAlarm;

        static AudioClip Synth(string name, float dur, Func<float, float> freqAt, float decay, float harmonic, float vol)
        {
            const int sr = 44100;
            int n = (int)(dur * sr);
            var d = new float[n];
            double ph = 0;
            for (int i = 0; i < n; i++)
            {
                float t = i / (float)sr;
                ph += 2.0 * Math.PI * freqAt(t) / sr;
                float env = Mathf.Exp(-t * decay) * Mathf.Clamp01(t / 0.004f) * Mathf.Clamp01((dur - t) / 0.01f);
                float s = (float)Math.Sin(ph) + harmonic * (float)Math.Sin(ph * 2.0);
                d[i] = s * env * vol * 0.6f;
            }
            int pos = 0;
            return AudioClip.Create(name, n, 1, sr, false, (float[] data) =>
            {
                int count = Mathf.Min(data.Length, n - pos);
                if (count > 0) Array.Copy(d, pos, data, 0, count);
                for (int i = Mathf.Max(0, count); i < data.Length; i++) data[i] = 0f;
                pos += data.Length;
            });
        }

        void BuildSfx()
        {
            if (wAudio == null) wAudio = gameObject.AddComponent<AudioSource>();
            wAudio.playOnAwake = false;
            wAudio.spatialBlend = 0f;

            sfxTab   = Synth("vm_tab",   0.12f, t => t < 0.05f ? 880f : 1320f, 22f, 0.25f, 0.9f);
            sfxNav   = Synth("vm_nav",   0.07f, t => 700f + 4000f * t, 35f, 0.3f, 0.9f);
            sfxOpen  = Synth("vm_open",  0.45f, t => 250f + 2600f * (t / 0.45f) * (t / 0.45f), 4.5f, 0.4f, 0.9f);
            sfxClose = Synth("vm_close", 0.30f, t => 1800f - 1500f * (t / 0.30f), 8f, 0.3f, 0.9f);
            sfxJoin  = Synth("vm_join",  0.20f, t => t < 0.08f ? 988f : 1318f, 15f, 0.3f, 0.8f);
            sfxLeave = Synth("vm_leave", 0.20f, t => t < 0.08f ? 1318f : 988f, 15f, 0.3f, 0.8f);
            sfxAlarm = Synth("vm_alarm", 0.50f, t => Mathf.Repeat(t, 0.125f) < 0.0625f ? 1000f : 700f, 2.5f, 0.5f, 1f);
        }

        void Sfx(AudioClip c, float vol = 1f)
        {
            if (setSound != null && !setSound.Value) return;
            if (wAudio != null && c != null) wAudio.PlayOneShot(c, SfxVolume * vol);
        }

        static float EaseOutBack(float t)
        {
            const float c1 = 1.70158f, c3 = c1 + 1f;
            float u = t - 1f;
            return 1f + c3 * u * u * u + c1 * u * u;
        }

        static string C(Color c, string s) { return "<color=#" + Hex(c) + ">" + s + "</color>"; }

        static string TextBar(float v)
        {
            int n = Mathf.Clamp(Mathf.RoundToInt(v * 10f), 0, 10);
            return C(Cyan, new string('|', n)) + C(new Color(0.03f, 0.22f, 0.09f), new string('|', 10 - n));
        }

        static string LedText(bool on) { return on ? C(Red, "[#]") : C(CyanDim, "[ ]"); }

        Vector3 HandPos(bool left)
        {
            var t = Member(GorillaTagger.Instance, left ? "leftHandTransform" : "rightHandTransform") as Transform;
            if (t != null) return t.position;
            var cam = Camera.main != null ? Camera.main.transform : null;
            if (cam == null) return Vector3.zero;
            return cam.position + cam.right * (left ? -0.25f : 0.25f) - cam.up * 0.3f + cam.forward * 0.35f;
        }

        Transform RightHandT()
        {
            return Member(GorillaTagger.Instance, "rightHandTransform") as Transform;
        }

        void CycleSelection(int d)
        {
            if (rigs.Count == 0) return;
            int idx = Mathf.Max(0, rigs.IndexOf(Selected()));
            idx = (idx + d + rigs.Count) % rigs.Count;
            selectedActor = ActorOf(rigs[idx]);
        }

        void Buzz()
        {
            try
            {
                var gt = GorillaTagger.Instance;
                var m = gt.GetType().GetMethod("StartVibration");
                if (m != null) m.Invoke(gt, new object[] { false, 0.25f, 0.06f });
            }
            catch { }
        }

        static Mesh BuildQuadMesh()
        {
            var m = new Mesh();
            m.vertices = new[] { new Vector3(-.5f, -.5f, 0), new Vector3(.5f, -.5f, 0), new Vector3(-.5f, .5f, 0), new Vector3(.5f, .5f, 0) };
            m.uv = new[] { new Vector2(0, 0), new Vector2(1, 0), new Vector2(0, 1), new Vector2(1, 1) };
            m.triangles = new[] { 0, 2, 1, 2, 3, 1 };
            m.RecalculateNormals();
            return m;
        }

        static Shader FindWristShader()
        {
            foreach (var n in new[] { "Sprites/Default", "Unlit/Color", "UI/Default", "GorillaTag/UberShader" })
            {
                var s = Shader.Find(n);
                if (s != null) return s;
            }
            return null;
        }

        GameObject WQuad(Transform parent, string name, float cx, float cy, float w, float h, Color c, int order, Texture tex = null)
        {
            var go = new GameObject(name);
            go.transform.SetParent(parent, false);
            go.transform.localPosition = new Vector3(cx, cy, 0f);
            go.transform.localScale = new Vector3(w, h, 1f);
            go.AddComponent<MeshFilter>().sharedMesh = quadMesh;
            var mr = go.AddComponent<MeshRenderer>();
            var mat = new Material(wshader);
            mat.color = c;
            if (tex != null) mat.mainTexture = tex;
            mr.sharedMaterial = mat;
            mr.sortingOrder = order;
            mr.shadowCastingMode = UnityEngine.Rendering.ShadowCastingMode.Off;
            mr.receiveShadows = false;
            return go;
        }

        TextMesh WText(Transform parent, string text, float cx, float cy, float size, Color c, TextAnchor anchor, int order, bool bold = false)
        {
            var go = new GameObject("Text");
            go.transform.SetParent(parent, false);
            go.transform.localPosition = new Vector3(cx, cy, -0.002f);
            var tm = go.AddComponent<TextMesh>();
            tm.font = wfont;
            tm.fontSize = 64;
            tm.characterSize = size;
            tm.anchor = anchor;
            tm.alignment = anchor == TextAnchor.MiddleCenter || anchor == TextAnchor.UpperCenter ? TextAlignment.Center : TextAlignment.Left;
            tm.richText = true;
            tm.color = c;
            tm.fontStyle = bold ? FontStyle.Bold : FontStyle.Normal;
            tm.text = text;
            var mr = go.GetComponent<MeshRenderer>();
            mr.sharedMaterial = wfont.material;
            mr.sortingOrder = order;
            return tm;
        }

        WBtn AddBtn(string label, float cx, float cy, float w, float h, float tsize, Action act, int tabIdx = -1, Transform parent = null)
        {
            Transform par = parent != null ? parent : wristRoot.transform;
            var b = new WBtn { x = cx, y = cy, w = w, h = h, act = act, tabIndex = tabIdx,
                               idle = new Color(0f, 0.05f, 0.02f, 0.95f), hot = new Color(0.02f, 0.40f, 0.16f, 0.95f) };
            if (parent != null) b.group = parent.gameObject;
            WQuad(par, "BtnEdge", cx, cy, w + 0.003f, h + 0.003f, new Color(0.03f, 0.35f, 0.14f, 1f), 1);
            var face = WQuad(par, "Btn", cx, cy, w, h, b.idle, 2);
            b.mat = face.GetComponent<MeshRenderer>().sharedMaterial;
            b.face = face.transform;
            if (label != null) b.label = WText(par, label, cx, cy, tsize, Color.white, TextAnchor.MiddleCenter, 4, true);
            wbtns.Add(b);
            return b;
        }

        static Texture2D MakeIcon(bool gun)
        {
            const int S = 64;
            var t = NewTex(S, S);
            var px = new Color[S * S];
            for (int y = 0; y < S; y++)
                for (int x = 0; x < S; x++)
                {
                    float u = (x + 0.5f) / S * 2f - 1f, v = (y + 0.5f) / S * 2f - 1f;
                    bool on = false;
                    if (gun)
                    {
                        on |= u > -0.85f && u < 0.7f && v > 0.05f && v < 0.4f;
                        on |= u > 0.7f && u < 0.95f && v > 0.12f && v < 0.3f;
                        on |= u > -0.7f && u < -0.25f && v > -0.7f + (u + 0.7f) * -0.0f - 0.0f && v < 0.05f && (v > -0.75f - (u + 0.7f) * 0.5f);
                        on |= u > -0.15f && u < 0.35f && v > -0.12f && v < 0.05f && !(u > 0.0f && u < 0.28f && v > -0.1f && v < 0.0f);
                        on |= u > 0.28f && u < 0.35f && v > -0.12f && v < 0.05f;
                        on |= u > 0.05f && u < 0.12f && v > -0.1f && v < 0.05f;
                    }
                    else
                    {
                        float r = Mathf.Sqrt(u * u + v * v);
                        float ang = Mathf.Atan2(v, u);
                        float tooth = Mathf.Abs(Mathf.Repeat(ang / (Mathf.PI * 2f) * 8f, 1f) - 0.5f);
                        on |= r < 0.62f && r > 0.28f;
                        on |= r >= 0.62f && r < 0.9f && tooth > 0.27f;
                    }
                    px[y * S + x] = on ? Color.white : new Color(1f, 1f, 1f, 0f);
                }
            t.SetPixels(px); t.Apply();
            return t;
        }

        GameObject wSettingsGroup, wMainGroup;
        WBtn wGunBtn, wSettingsBtn;
        TextMesh wGunLbl;
        readonly List<WBtn> wSetBtns = new List<WBtn>();
        readonly List<BepInEx.Configuration.ConfigEntry<bool>> wSetEntries = new List<BepInEx.Configuration.ConfigEntry<bool>>();

        void BuildDock(Transform root, float hw, float hh)
        {
            const float gap = 0.012f, dockH = 0.05f;
            float dTop = -hh - gap, dCy = dTop - dockH / 2f;
            WQuad(root, "DockBorder", 0, dCy, PanelW + 0.008f, dockH + 0.008f, CyanDim, -2);
            WQuad(root, "DockGlass", 0, dCy, PanelW, dockH, new Color(0f, 0.02f, 0.01f, 0.97f), -1);
            WQuad(root, "DockTickL", -hw, dCy, 0.003f, dockH * 0.6f, Gold, 0);
            WQuad(root, "DockTickR", hw, dCy, 0.003f, dockH * 0.6f, Gold, 0);

            var gunTex = MakeIcon(true); var gearTex = MakeIcon(false);
            float bw = 0.11f, bh = 0.038f;

            wGunBtn = AddBtn(null, -0.07f, dCy, bw, bh, 0.001f, () =>
            {
                gunEnabled = !gunEnabled;
                gunMsg = gunEnabled ? C(Cyan, "SELECTOR GUN: ON  (right trigger to fire)") : C(CyanDim, "SELECTOR GUN: OFF");
                gunMsgUntil = Time.unscaledTime + 2.5f;
                Sfx(gunEnabled ? sfxOpen : sfxClose);
            });
            WQuad(root, "GunIcon", -0.07f - 0.026f, dCy, 0.034f, 0.034f, Gold, 4, gunTex);
            wGunLbl = WText(root, "GUN OFF", -0.07f + 0.016f, dCy, 0.00095f, Color.white, TextAnchor.MiddleCenter, 4, true);

            wSettingsGroup = new GameObject("Settings");
            wSettingsGroup.transform.SetParent(root, false);
            wSettingsGroup.SetActive(false);

            wSettingsBtn = AddBtn(null, 0.07f, dCy, bw, bh, 0.001f, () =>
            {
                SetSettingsOpen(!wSettingsGroup.activeSelf);
                Sfx(sfxTab);
            });
            WQuad(root, "GearIcon", 0.07f - 0.026f, dCy, 0.034f, 0.034f, Gold, 4, gearTex);
            WText(root, "SETTINGS", 0.07f + 0.016f, dCy, 0.00085f, Color.white, TextAnchor.MiddleCenter, 4, true);

            var g = wSettingsGroup.transform;
            string[] names = { "SOUND EFFECTS", "VISUAL EFFECTS", "MOVEMENT CHECKS", "ALERT SOUND", "LASER SIGHT", "NOTIFICATIONS", "PLATFORM PREDICT", "AUTO-REPORT (BETA)" };
            var ents = new[] { setSound, setFx, setMove, setAlarm, setLaser, setNotify, setPlat, setAuto };
            WText(g, "SETTINGS", 0f, hh - 0.085f, 0.0015f, Gold, TextAnchor.MiddleCenter, 4, true);
            WQuad(g, "SetRule", 0, hh - 0.1f, PanelW - 0.04f, 0.002f, Gold, 1);
            for (int i = 0; i < names.Length; i++)
            {
                float ry = hh - 0.121f - 0.0215f * i;
                WText(g, names[i], -hw + 0.02f, ry, 0.001f, Ice, TextAnchor.MiddleLeft, 4);
                var entry = ents[i];
                var btn = AddBtn(entry.Value ? "ON" : "OFF", hw - 0.05f, ry, 0.075f, 0.017f, 0.001f, null, -1, g);
                var cap = entry;
                btn.act = () => { cap.Value = !cap.Value; Sfx(cap.Value ? sfxNav : sfxTab); };
                wSetBtns.Add(btn); wSetEntries.Add(entry);
            }
            AddBtn("< BACK", 0f, -hh + 0.014f, 0.12f, 0.02f, 0.0011f, () => { SetSettingsOpen(false); Sfx(sfxTab); }, -1, g);
        }

        void SetSettingsOpen(bool open)
        {
            wSettingsGroup.SetActive(open);
            wMainGroup.SetActive(!open);
        }

        void DockTick()
        {
            if (wGunBtn == null) return;
            wGunBtn.idle = gunEnabled ? new Color(0.05f, 0.45f, 0.15f, 0.95f) : new Color(0f, 0.05f, 0.02f, 0.95f);
            if (wGunLbl != null) wGunLbl.text = gunEnabled ? "GUN ON" : "GUN OFF";
            wSettingsBtn.idle = wSettingsGroup.activeSelf ? new Color(0.05f, 0.45f, 0.15f, 0.95f) : new Color(0f, 0.05f, 0.02f, 0.95f);
            for (int i = 0; i < wSetBtns.Count; i++)
            {
                bool v = wSetEntries[i].Value;
                wSetBtns[i].idle = v ? new Color(0.05f, 0.45f, 0.15f, 0.95f) : new Color(0.15f, 0.04f, 0.02f, 0.95f);
                if (wSetBtns[i].label != null) { wSetBtns[i].label.text = v ? "ON" : "OFF"; wSetBtns[i].label.color = v ? Color.white : new Color(1f, 0.5f, 0.4f); }
            }
        }

        static Vector2 PerimPoint(float u, float w, float h)
        {
            float per = 2f * (w + h), d = u * per;
            if (d < w) return new Vector2(-w / 2f + d, h / 2f);
            d -= w; if (d < h) return new Vector2(w / 2f, h / 2f - d);
            d -= h; if (d < w) return new Vector2(w / 2f - d, -h / 2f);
            d -= w; return new Vector2(-w / 2f, -h / 2f + d);
        }

        void BuildWrist()
        {
            quadMesh = BuildQuadMesh();
            wshader = FindWristShader();
            if (wshader == null) throw new Exception("No usable shader found for wrist menu.");

            wfont = Resources.GetBuiltinResource<Font>("LegacyRuntime.ttf");
            if (wfont == null) wfont = Resources.GetBuiltinResource<Font>("Arial.ttf");
            if (wfont == null) wfont = Font.CreateDynamicFontFromOSFont("Arial", 32);

            wristRoot = new GameObject("VibraiumWristMenu");
            UnityEngine.Object.DontDestroyOnLoad(wristRoot);
            wbtns.Clear();
            var root = wristRoot.transform;
            float hw = PanelW / 2f, hh = PanelH / 2f;
            wMainGroup = new GameObject("MainScreen");
            wMainGroup.transform.SetParent(root, false);
            var mainT = wMainGroup.transform;

            wBorderMat = WQuad(root, "Border", 0, 0, PanelW + 0.008f, PanelH + 0.008f, CyanDim, -2).GetComponent<MeshRenderer>().sharedMaterial;
            WQuad(root, "Glass", 0, 0, PanelW, PanelH, new Color(0f, 0.02f, 0.01f, 0.97f), -1);

            float L = 0.03f, T = 0.003f;
            foreach (var sx in new[] { -1f, 1f })
                foreach (var sy in new[] { -1f, 1f })
                {
                    WQuad(root, "BrH", sx * (hw - L / 2f + 0.002f), sy * (hh + 0.002f), L, T, Gold, 0);
                    WQuad(root, "BrV", sx * (hw + 0.002f), sy * (hh - L / 2f + 0.002f), T, L, Gold, 0);
                }

            var reactor = WQuad(root, "Reactor", -hw + 0.032f, hh - 0.032f, 0.05f, 0.05f, Color.white, 1, reactorTex ?? (reactorTex = MakeReactor(128)));
            wReactor = reactor.transform;
            wTitle = WText(root, "", -hw + 0.065f, hh - 0.012f, 0.0017f, Gold, TextAnchor.UpperLeft, 4, true);
            wSub = WText(root, SubtitleText(), -hw + 0.066f, hh - 0.038f, 0.00095f, Cyan, TextAnchor.UpperLeft, 4);
            WQuad(root, "RuleGold", -hw * 0.3f, hh - 0.062f, PanelW * 0.7f - 0.02f, 0.002f, Gold, 1);
            WQuad(root, "RuleRed", hw - PanelW * 0.15f, hh - 0.062f, PanelW * 0.3f - 0.01f, 0.002f, Red, 1);

            float tw = (PanelW - 0.02f) / tabNames.Length;
            for (int i = 0; i < tabNames.Length; i++)
            {
                int idx = i;
                AddBtn(tabNames[i], -hw + 0.01f + tw * (i + 0.5f), hh - 0.08f, tw - 0.004f, 0.026f, 0.0010f, () => { tab = idx; Sfx(sfxTab); }, i, mainT);
            }

            float ny = hh - 0.117f;
            AddBtn("<", -hw + 0.03f, ny, 0.045f, 0.026f, 0.0016f, () => { CycleSelection(-1); Sfx(sfxNav); }, -1, mainT);
            AddBtn(">", hw - 0.03f, ny, 0.045f, 0.026f, 0.0016f, () => { CycleSelection(1); Sfx(sfxNav); }, -1, mainT);
            wPlayer = WText(mainT, "", 0, ny, 0.0013f, Gold, TextAnchor.MiddleCenter, 4, true);

            wBody = WText(mainT, "", -hw + 0.014f, hh - 0.143f, BodyTextSize, Ice, TextAnchor.UpperLeft, 4);
            wFoot = WText(mainT, "", 0, -hh + 0.012f, 0.00085f, CyanDim, TextAnchor.MiddleCenter, 4);

            var scan = WQuad(root, "ScanLine", 0, hh, PanelW - 0.01f, 0.004f, new Color(0.1f, 1f, 0.35f, 0f), 3);
            wScan = scan.transform;
            wScanMat = scan.GetComponent<MeshRenderer>().sharedMaterial;

            BuildDock(root, hw, hh);
            BuildSide(root, hw, hh);

            wBackGroup = new GameObject("MenuBack");
            wBackGroup.transform.SetParent(root, false);
            wBackGroup.transform.localPosition = new Vector3(0f, 0f, 0.004f);
            wBackGroup.transform.localRotation = Quaternion.Euler(0f, 180f, 0f);
            var bg = wBackGroup.transform;
            float bTop = hh + 0.006f, bBot = -hh - 0.012f - 0.05f - 0.006f;
            float bCy = (bTop + bBot) / 2f, bH = bTop - bBot, bW = PanelW + 0.056f;
            WQuad(bg, "BackEdge", 0, bCy, bW + 0.006f, bH + 0.006f, Gold, 19);
            WQuad(bg, "BackSolid", 0, bCy, bW, bH, new Color(0.0f, 0.03f, 0.01f, 1f), 20);
            WQuad(bg, "BackInner", 0, bCy, bW - 0.014f, bH - 0.014f, new Color(0.03f, 0.35f, 0.14f, 1f), 21);
            WQuad(bg, "BackInner2", 0, bCy, bW - 0.018f, bH - 0.018f, new Color(0.0f, 0.03f, 0.01f, 1f), 22);
            var q1 = WText(bg, "It can bypass", 0f, 0.07f, 0.0019f, Gold, TextAnchor.MiddleCenter, 23, true);
            var q2 = WText(bg, "Anti-Mod Checkers", 0f, 0.035f, 0.0019f, Cyan, TextAnchor.MiddleCenter, 23, true);
            var q4 = WText(bg, "-IL1kePokemon", 0f, -0.045f, 0.0016f, Gold, TextAnchor.MiddleCenter, 23, true);
            WQuad(bg, "BackRule", 0, -0.022f, 0.12f, 0.002f, Gold, 23);
            wBackGroup.SetActive(false);

            var glow = WQuad(root, "Glow", 0, 0, PanelW + 0.045f, PanelH + 0.045f, new Color(0.1f, 1f, 0.35f, 0.10f), -4);
            wGlowMat = glow.GetComponent<MeshRenderer>().sharedMaterial;
            wGlowGo = glow;

            for (int g = 0; g < 7; g++)
            {
                var gl = WQuad(root, "Grid", 0, 0, PanelW - 0.01f, 0.0012f, new Color(0.1f, 1f, 0.35f, 0.06f), 0);
                wGrid.Add(gl.transform);
            }

            for (int k = 0; k < 14; k++)
            {
                var sp = WQuad(root, "Spark", 0, 0, 0.007f, 0.007f, Gold, 5, reactorTex);
                wSparks.Add(sp.transform);
                wSparkMats.Add(sp.GetComponent<MeshRenderer>().sharedMaterial);
            }

            WQuad(root, "ThreatBack", -hw - 0.016f, 0, 0.008f, PanelH, new Color(0f, 0.04f, 0.02f, 0.95f), -1);
            var tf = WQuad(root, "ThreatFill", -hw - 0.016f, -hh, 0.006f, PanelH, Cyan, 1);
            wThreatFill = tf.transform; wThreatMat = tf.GetComponent<MeshRenderer>().sharedMaterial;
            wThreatLbl = WText(root, "THREAT", -hw - 0.016f, hh + 0.012f, 0.0007f, Cyan, TextAnchor.MiddleCenter, 4, true);

            var fing = WQuad(null, "FingerDot", 0, 0, 0.014f, 0.014f, new Color(0.1f, 1f, 0.35f, 0.9f), 6, reactorTex);
            wFinger = fing.transform;
            UnityEngine.Object.DontDestroyOnLoad(fing);

            BuildSfx();
            openAnim = 0f;
            bootT = 0f;
            Sfx(sfxOpen);
            Logger.LogInfo("Wrist menu built.");
        }

        string BuildBody(VRRig r)
        {
            var sb = new StringBuilder();
            if (r == null)
                return C(Red, "NO PLAYER RIGS FOUND") + "\n"
                     + (InRoom() ? "In room " + RoomName() + " (" + PlayerCount() + " players)" : "Not in a room") + "\n"
                     + C(CyanDim, rigSources);

            switch (tab)
            {
                case 0:
                {
                    string uid = UserIdOf(r);
                    if (uid.Length > 14) uid = uid.Substring(0, 14) + "...";
                    var c = r.playerColor;
                    sb.AppendLine(C(Gold, "NAME      ") + NameOf(r));
                    sb.AppendLine(C(Gold, "ACTOR #   ") + ActorOf(r));
                    sb.AppendLine(C(Gold, "USER ID   ") + uid);
                    sb.AppendLine(C(Gold, "MASTER    ") + (IsMasterOf(r) ? "YES" : "no"));
                    sb.AppendLine(C(Gold, "COLOUR    ") + C(new Color(c.r, c.g, c.b), "######") + string.Format("  R{0} G{1} B{2}",
                        Mathf.RoundToInt(c.r * 255), Mathf.RoundToInt(c.g * 255), Mathf.RoundToInt(c.b * 255)));
                    sb.AppendLine(C(Gold, "ROOM      ") + (InRoom() ? RoomName() : "not connected"));
                    sb.AppendLine(C(Gold, "PLAYERS   ") + (InRoom() ? PlayerCount() : 0));
                    break;
                }
                case 1:
                {
                    var mods = ModsOf(r);
                    var sus = SuspectPropsOf(r);
                    if (!r.isOfflineVRRig)
                    {
                        var md = MdcOf(r);
                        sb.AppendLine(C(Gold, "MDC ") + C(MdcColor(md.score), md.score + "/100  " + MdcLabel(md.score)));
                        sb.AppendLine(TextBar(md.score / 100f));
                        for (int w = 0; w < md.why.Count && w < 2; w++) sb.AppendLine(C(CyanDim, "- " + md.why[w]));
                    }
                    if (r.isOfflineVRRig)
                        sb.AppendLine(C(CyanDim, "This is you: your own mods aren't flagged." + (sus.Count > 0 ? " (" + sus.Count + " extra props)" : "")));
                    else if (mods.Count == 0 && sus.Count == 0)
                        sb.AppendLine(C(Cyan, "NO EXTRA PROPERTIES") + "  (menus without a property can still lag you, see NET)");
                    else
                    {
                        if (mods.Count > 0)
                        {
                            sb.AppendLine(C(Red, mods.Count + " KNOWN MENU"));
                            foreach (var m in mods.Take(4)) sb.AppendLine(C(Gold, "[!] ") + m);
                        }
                        if (sus.Count > 0)
                        {
                            sb.AppendLine(C(Gold, sus.Count + " EXTRA PROPERTIES") + C(CyanDim, "  (players with it)"));
                            for (int k = 0; k < sus.Count && k < 5; k++) sb.AppendLine(C(CyanDim, "[?] ") + sus[k]);
                            if (sus.Count > 5) sb.AppendLine(C(CyanDim, "+" + (sus.Count - 5) + " more (see log)"));
                            sb.AppendLine(C(CyanDim, "name a key: config/VibraiumMenus.txt"));
                        }
                    }
                    sb.AppendLine(C(Gold, "NET  ") + NetLine(r));
                    string top = TopSendersText();
                    if (top.Length > 0) sb.AppendLine(C(CyanDim, "TOP  " + top));
                    break;
                }
                case 2:
                {
                    if (r.isOfflineVRRig)
                    {
                        var i = ControllerInputPoller.instance;
                        if (i == null) { sb.AppendLine("Input poller not ready."); break; }
                        sb.AppendLine(C(Cyan, "LEFT"));
                        sb.AppendLine("  X " + LedText(i.leftControllerPrimaryButton) + "   Y " + LedText(i.leftControllerSecondaryButton));
                        sb.AppendLine("  GRIP " + TextBar(i.leftControllerGripFloat) + "  TRIG " + TextBar(i.leftControllerIndexFloat));
                        sb.AppendLine(C(Cyan, "RIGHT"));
                        sb.AppendLine("  A " + LedText(i.rightControllerPrimaryButton) + "   B " + LedText(i.rightControllerSecondaryButton));
                        sb.AppendLine("  GRIP " + TextBar(i.rightControllerGripFloat) + "  TRIG " + TextBar(i.rightControllerIndexFloat));
                    }
                    else
                    {
                        sb.AppendLine(C(CyanDim, "Remote players sync hand poses only."));
                        sb.AppendLine(C(Cyan, "LEFT"));
                        sb.AppendLine("  THUMB " + TextBar(r.leftThumb.calcT) + "  INDEX " + TextBar(r.leftIndex.calcT));
                        sb.AppendLine("  GRIP  " + TextBar(r.leftMiddle.calcT));
                        sb.AppendLine(C(Cyan, "RIGHT"));
                        sb.AppendLine("  THUMB " + TextBar(r.rightThumb.calcT) + "  INDEX " + TextBar(r.rightIndex.calcT));
                        sb.AppendLine("  GRIP  " + TextBar(r.rightMiddle.calcT));
                    }
                    break;
                }
                case 3:
                {
                    sb.AppendLine(C(Gold, "SELECTED  ") + PlatformOf(r));
                    sb.AppendLine(C(Cyan, "ALL PLAYERS"));
                    foreach (var o in rigs.Take(8)) sb.AppendLine("  " + NameOf(o) + "  " + C(Gold, PlatformOf(o)));
                    break;
                }
                case 4:
                {
                    int f = FpsOf(r);
                    sb.AppendLine(C(Gold, "SELECTED  ") + FpsText(f));
                    sb.AppendLine(TextBar(f / 144f));
                    sb.AppendLine(C(Cyan, "LOWEST FIRST"));
                    foreach (var o in rigs.OrderBy(FpsOf).Take(7))
                    {
                        int x = FpsOf(o);
                        Color col = x > 0 && x < 60 ? Red : x > 144 ? Gold : Cyan;
                        sb.AppendLine("  " + NameOf(o) + "  " + C(col, FpsText(x)));
                    }
                    break;
                }
            }
            return sb.ToString();
        }

        void WristTick()
        {
            if (wristFailed) return;

            var poller = ControllerInputPoller.instance;
            if (poller != null)
            {
                bool x = poller.leftControllerPrimaryButton;
                if (x && !prevX)
                {
                    wristShow = !wristShow;
                    Sfx(wristShow ? sfxOpen : sfxClose);
                    if (wristShow) bootT = 0f;
                }
                prevX = x;
            }

            if (wristRoot == null)
            {
                if (GorillaTagger.Instance == null) return;
                try { BuildWrist(); }
                catch (Exception e)
                {
                    wristFailed = true;
                    Logger.LogError("Wrist menu failed to build: " + e);
                    return;
                }
            }

            var cam = Camera.main != null ? Camera.main.transform : null;
            float dt = Time.unscaledDeltaTime;
            bool wantOpen = wristShow && cam != null;
            openAnim = Mathf.MoveTowards(openAnim, wantOpen ? 1f : 0f, dt * 3.2f);
            if (openAnim <= 0.001f && !wantOpen)
            {
                wristRoot.SetActive(false);
                if (wFinger != null) wFinger.gameObject.SetActive(false);
                return;
            }
            wristRoot.SetActive(true);

            Vector3 hand = HandPos(true);
            Vector3 pos = hand + Vector3.up * PanelLift + (cam.position - hand).normalized * PanelToward;
            var rt = wristRoot.transform;
            rt.position = pos;
            Vector3 dir = pos - cam.position;
            if (dir.sqrMagnitude > 0.0001f) rt.rotation = Quaternion.LookRotation(dir, Vector3.up);

            float sc = wantOpen ? EaseOutBack(openAnim) : openAnim * openAnim;
            rt.localScale = Vector3.one * Mathf.Max(0.0001f, sc);
            bool flipHeld = poller != null && poller.leftControllerIndexFloat > 0.8f;
            flipAngle = Mathf.MoveTowards(flipAngle, flipHeld ? 180f : 0f, dt * 700f);
            rt.rotation = rt.rotation * Quaternion.Euler(0f, (1f - openAnim) * 180f + flipAngle, 0f);
            if (wBackGroup != null)
                wBackGroup.SetActive(Vector3.Dot(rt.forward, cam.position - rt.position) > 0f);
            SideTick(Vector3.Dot(rt.forward, cam.position - rt.position) > 0f);

            bootT += dt;
            int nChars = Mathf.Min(TitleFull.Length, Mathf.FloorToInt(bootT * 45f));
            wTitle.text = TitleFull.Substring(0, nChars) + (nChars < TitleFull.Length ? "_" : "");

            float breathe = 0.5f + 0.5f * Mathf.Sin(Time.unscaledTime * 2f);
            wBorderMat.color = Time.unscaledTime < alertUntil
                ? Color.Lerp(Red, Gold, 0.5f + 0.5f * Mathf.Sin(Time.unscaledTime * 14f))
                : Color.Lerp(CyanDim, Cyan, breathe);

            float ph = Mathf.Repeat(Time.unscaledTime / 3f, 1f);
            wScan.localPosition = new Vector3(0f, PanelH / 2f - ph * PanelH, -0.001f);
            wScanMat.color = new Color(0.1f, 1f, 0.35f, 0.22f * Mathf.Sin(ph * Mathf.PI));

            if (tab != lastTab) { lastTab = tab; tabAnim = 0f; }
            tabAnim = Mathf.Min(1f, tabAnim + dt * 5f);
            float ease = 1f - Mathf.Pow(1f - tabAnim, 3f);
            wBody.transform.localPosition = new Vector3(-PanelW / 2f + 0.014f - 0.03f * (1f - ease), PanelH / 2f - 0.143f, -0.002f);
            wBody.color = new Color(Ice.r, Ice.g, Ice.b, Mathf.Clamp01(ease * 1.2f));

            DockTick();
            bool fx = setFx.Value;
            if (wGlowGo != null) wGlowGo.SetActive(fx);
            foreach (var sp in wSparks) sp.gameObject.SetActive(fx);

            Color threatCol = threatShown > 0.5f ? Red : threatShown > 0.15f ? Gold : Cyan;
            float gp = 0.5f + 0.5f * Mathf.Sin(Time.unscaledTime * (2f + threatShown * 8f));
            wGlowMat.color = new Color(threatCol.r, threatCol.g, threatCol.b, 0.06f + 0.10f * gp);

            for (int g = 0; g < wGrid.Count; g++)
            {
                float gph = Mathf.Repeat(Time.unscaledTime * 0.03f + g / (float)wGrid.Count, 1f);
                wGrid[g].localPosition = new Vector3(0f, PanelH / 2f - gph * PanelH, -0.0005f);
                float edge = Mathf.Min(gph, 1f - gph) * 8f;
                wGrid[g].gameObject.SetActive(fx && edge > 0.3f);
            }

            float orbit = Time.unscaledTime * (0.12f + threatShown * 0.5f);
            for (int k = 0; k < wSparks.Count; k++)
            {
                float tail = k % 7;
                Vector3 pp = PerimPoint(Mathf.Repeat(orbit - tail * 0.008f + (k / 7) * 0.5f, 1f), PanelW + 0.012f, PanelH + 0.012f);
                wSparks[k].localPosition = new Vector3(pp.x, pp.y, -0.003f);
                float sz = 1f - tail / 8f;
                wSparks[k].localScale = new Vector3(0.007f * sz, 0.007f * sz, 1f);
                wSparkMats[k].color = new Color(threatCol.r, threatCol.g, threatCol.b, sz * 0.9f);
            }

            threatShown = Mathf.MoveTowards(threatShown, threat, dt * 0.6f);
            float fh = PanelH * threatShown;
            wThreatFill.gameObject.SetActive(threatShown > 0.02f);
            wThreatFill.localScale = new Vector3(1f, fh / PanelH, 1f);
            wThreatFill.localPosition = new Vector3(-PanelW / 2f - 0.016f, -PanelH / 2f + fh / 2f, -0.001f);
            wThreatMat.color = threatCol;
            wThreatLbl.color = threatCol;
            wThreatLbl.text = threatShown > 0.5f ? "DANGER" : threatShown > 0.15f ? "WARN" : "SAFE";

            if (wReactor != null)
            {
                float s = 0.05f * (0.95f + 0.05f * Mathf.Sin(Time.unscaledTime * 3f));
                wReactor.localScale = new Vector3(s, s, 1f);
                wReactor.localRotation = Quaternion.Euler(0, 0, Time.unscaledTime * 25f);
            }

            if (Time.unscaledTime >= nextBody)
            {
                nextBody = Time.unscaledTime + 0.2f;
                wSub.text = SubtitleText();
                var rig = Selected();
                wBody.text = BuildBody(rig);
                int idx = rig == null ? 0 : rigs.IndexOf(rig) + 1;
                int selId = rig == null ? 0 : rig.GetInstanceID();
                if (selId != lastSelId) { lastSelId = selId; glitchT = 0.4f; }
                string pname = rig == null ? "-" : NameOf(rig);
                if (glitchT > 0f)
                {
                    const string noise = "#%&@$01/|";
                    var gb = new StringBuilder();
                    for (int q = 0; q < pname.Length; q++) gb.Append(UnityEngine.Random.value < glitchT * 1.8f ? noise[UnityEngine.Random.Range(0, noise.Length)] : pname[q]);
                    pname = gb.ToString();
                    glitchT -= 0.2f;
                }
                wPlayer.text = rig == null ? "-" : pname + (InRoom() ? C(CyanDim, "  " + idx + "/" + rigs.Count) : C(CyanDim, "  (offline)")) + (rig != null && !rig.isOfflineVRRig ? C(MdcColor(MdcOf(rig).score), "  MDC " + MdcOf(rig).score) : "");

                int others = 0, bad = 0;
                foreach (var o in rigs)
                {
                    if (o.isOfflineVRRig) continue;
                    others++;
                    if (MdcOf(o).score < MdcQuestionable) bad++;
                }
                threat = others == 0 ? 0f : Mathf.Clamp01(bad * 2f / others);
                bool inRoom = InRoom();
                string roomName = inRoom ? RoomName() : "";

                int cnt = rigs.Count;
                if (lastRigCount >= 0 && cnt != lastRigCount) Sfx(cnt > lastRigCount ? sfxJoin : sfxLeave);
                lastRigCount = cnt;

                wFoot.text = Time.unscaledTime < alertUntil
                    ? alertText
                    : Time.unscaledTime < gunMsgUntil ? gunMsg
                    : (inRoom ? "ROOM " + roomName + "  |  " + PlayerCount() + " PLAYERS" : "OFFLINE") + "  |  X: HIDE";
            }

            var rh = RightHandT();
            Vector3 fpos = rh != null ? rh.TransformPoint(FingerOffset) : HandPos(false);
            if (wFinger != null)
            {
                wFinger.gameObject.SetActive(true);
                wFinger.position = fpos;
                wFinger.rotation = Quaternion.LookRotation(fpos - cam.position, Vector3.up);
            }
            Vector3 lp = rt.InverseTransformPoint(fpos);
            const float pad = 0.004f;

            foreach (var b in wbtns)
            {
                if (b.group != null && !b.group.activeInHierarchy) { b.down = false; continue; }
                bool inside = Mathf.Abs(lp.x - b.x) < b.w / 2f + pad
                           && Mathf.Abs(lp.y - b.y) < b.h / 2f + pad
                           && lp.z > -0.02f && lp.z < 0.06f;
                if (inside && !b.down && openAnim > 0.95f && Time.unscaledTime - lastPress > 0.2f)
                {
                    b.down = true;
                    b.flash = 0.18f;
                    b.punch = 1f;
                    lastPress = Time.unscaledTime;
                    Buzz();
                    try { b.act?.Invoke(); } catch (Exception e) { Logger.LogWarning(e.Message); }
                }
                else if (!inside) b.down = false;

                if (b.flash > 0f) b.flash -= Time.unscaledDeltaTime;
                Color target = b.flash > 0f ? Gold
                             : b.tabIndex >= 0 && b.tabIndex == tab ? b.hot
                             : b.idle;
                if (b.flash <= 0f && b.tabIndex < 0 && inside) target = new Color(0.02f, 0.22f, 0.08f, 0.95f);
                b.mat.color = target;

                b.punch = Mathf.MoveTowards(b.punch, 0f, dt * 6f);
                float k = 1f - 0.12f * b.punch;
                b.face.localScale = new Vector3(b.w * k, b.h * k, 1f);
            }
        }

        private const string MotdMessage = "THANKS FOR USING VIBRAINUM MOD CHECKER! THIS IS IN BETA CAN BE BUGGY SO REPORT EVERYTHING TO THE DISCORD ENJOY!";
        private readonly List<Component> motdTexts = new List<Component>();
        private float nextMotdScan, nextMotdApply;

        static bool IsTmpText(Component c)
        {
            for (var t = c.GetType(); t != null; t = t.BaseType)
                if (t.Name == "TMP_Text") return true;
            return false;
        }

        void MotdTick()
        {
            if (Time.unscaledTime >= nextMotdScan)
            {
                nextMotdScan = Time.unscaledTime + 10f;
                motdTexts.Clear();
                foreach (var tr in UnityEngine.Object.FindObjectsByType<Transform>(FindObjectsSortMode.None))
                {
                    string n = tr.name.ToLowerInvariant();
                    if (!n.Contains("motd") || n.Contains("head") || n.Contains("title")) continue;
                    foreach (var c in tr.GetComponents<Component>())
                        if (c != null && IsTmpText(c)) motdTexts.Add(c);
                }
            }

            if (Time.unscaledTime < nextMotdApply) return;
            nextMotdApply = Time.unscaledTime + 1f;
            foreach (var c in motdTexts)
            {
                if (c == null) continue;
                try
                {
                    var p = c.GetType().GetProperty("text");
                    if (p != null && (p.GetValue(c, null) as string) != MotdMessage)
                        p.SetValue(c, MotdMessage, null);
                }
                catch { }
            }
        }

        void LateUpdate()
        {
            try { ScanTick(); }
            catch (Exception e) { Logger.LogWarning("Scan tick: " + e.Message); }
            try { WristTick(); }
            catch (Exception e) { Logger.LogWarning("Wrist tick: " + e.Message); }
            try { AlertScan(); }
            catch (Exception e) { if (!alertErr) { alertErr = true; Logger.LogWarning("Alert scan: " + e.Message); } }
            try { ToastTick(); }
            catch (Exception e) { if (!toastErr) { toastErr = true; Logger.LogWarning("Toast tick: " + e.Message); } }
            try { PlatformTick(); }
            catch (Exception e) { if (!platErr) { platErr = true; Logger.LogWarning("Platform tick: " + e.Message); } }
            try { GunTick(); }
            catch (Exception e) { if (!gunErr) { gunErr = true; Logger.LogWarning("Gun tick: " + e.Message); } }
            try { MotdTick(); }
            catch (Exception e) { Logger.LogWarning("MOTD tick: " + e.Message); }
        }

        void OnGUI()
        {
            var ev = Event.current;
            if (keysBroken && ev != null && ev.type == EventType.KeyDown)
            {
                switch (ev.keyCode)
                {
                    case KeyCode.Insert:
                    case KeyCode.F1: show = !show; break;
                    case KeyCode.F2: DumpRig(Selected()); break;
                    case KeyCode.F3: DumpNet(); break;
                    case KeyCode.F4: DumpPlatform(); break;
                }
            }

            if (!show) return;
            InitStyles();
            var prev = GUI.skin;
            GUI.skin = skin;
            window = GUI.Window(48213, window, DrawWindow, "");
            GUI.skin = prev;
        }

        void DrawWindow(int id)
        {
            float w = window.width, h = window.height;

            const float L = 22f, T = 2f;
            Fill(new Rect(3, 3, L, T), Gold);          Fill(new Rect(3, 3, T, L), Gold);
            Fill(new Rect(w - 3 - L, 3, L, T), Gold);  Fill(new Rect(w - 3 - T, 3, T, L), Gold);
            Fill(new Rect(3, h - 3 - T, L, T), Gold);  Fill(new Rect(3, h - 3 - L, T, L), Gold);
            Fill(new Rect(w - 3 - L, h - 3 - T, L, T), Gold); Fill(new Rect(w - 3 - T, h - 3 - L, T, L), Gold);

            float pulse = 0.72f + 0.28f * Mathf.Sin(Time.unscaledTime * 3f);
            var oldCol = GUI.color;
            GUI.color = new Color(1f, 1f, 1f, pulse);
            GUI.DrawTexture(new Rect(14, 10, 50, 50), reactorTex);
            GUI.color = oldCol;

            GUI.Label(new Rect(74, 8, w - 90, 28), "VIBRAIUM MOD CHECKER", titleStyle);
            GUI.Label(new Rect(76, 36, w - 90, 18),
                SubtitleText() + "  //  INSERT / F1 TO HIDE", subStyle);

            Fill(new Rect(14, 66, (w - 28) * 0.7f, 2), Gold);
            Fill(new Rect(14 + (w - 28) * 0.7f, 66, (w - 28) * 0.3f, 2), Red);

            GUILayout.Space(58);

            GUILayout.BeginHorizontal();

            GUILayout.BeginVertical(GUILayout.Width(160));
            GUILayout.Label("// PLAYERS", headStyle);
            playerScroll = GUILayout.BeginScrollView(playerScroll, GUILayout.Height(300));
            var sel = Selected();
            foreach (var r in rigs)
            {
                bool isSel = sel == r;
                if (GUILayout.Button(NameOf(r), isSel ? listOn : listOff))
                    selectedActor = ActorOf(r);
            }
            GUILayout.EndScrollView();
            GUILayout.EndVertical();

            GUILayout.Space(6);

            GUILayout.BeginVertical();
            GUILayout.BeginHorizontal();
            for (int i = 0; i < tabNames.Length; i++)
                if (GUILayout.Button(tabNames[i], i == tab ? tabOn : tabOff, GUILayout.Height(26)))
                    tab = i;
            GUILayout.EndHorizontal();
            GUILayout.Space(4);

            tabScroll = GUILayout.BeginScrollView(tabScroll, GUILayout.Height(270));
            var rig = Selected();
            if (rig == null) GUILayout.Label("<color=#" + Hex(Red) + ">NO PLAYER RIGS FOUND</color>\n" + rigSources, valStyle);
            else
            {
                switch (tab)
                {
                    case 0: DrawPlayer(rig); break;
                    case 1: DrawMods(rig); break;
                    case 2: DrawButtons(rig); break;
                    case 3: DrawPlatform(rig); break;
                    case 4: DrawFps(rig); break;
                }
            }
            GUILayout.EndScrollView();
            GUILayout.EndVertical();

            GUILayout.EndHorizontal();

            GUILayout.FlexibleSpace();
            string room = InRoom() ? RoomName() : "OFFLINE";
            GUILayout.Label("SYSTEM ONLINE  |  ROOM: " + room + "  |  PLAYERS: " + (InRoom() ? PlayerCount() : 0), footStyle);

            GUI.DragWindow(new Rect(0, 0, 10000, 64));
        }

        void DrawPlayer(VRRig r)
        {
            Header("IDENTITY");
            Row("Name", NameOf(r));
            Row("Actor #", ActorOf(r).ToString());
            Row("User ID", UserIdOf(r));
            Row("Master client", IsMasterOf(r) ? "YES" : "no");

            Header("APPEARANCE");
            var c = r.playerColor;
            Row("Colour (0-255)", string.Format("R{0}  G{1}  B{2}",
                Mathf.RoundToInt(c.r * 255), Mathf.RoundToInt(c.g * 255), Mathf.RoundToInt(c.b * 255)));
            Rect sw = GUILayoutUtility.GetRect(1, 12, GUILayout.ExpandWidth(true));
            Fill(new Rect(sw.x, sw.y, sw.width, sw.height), new Color(c.r, c.g, c.b, 1f));

            Header("LOBBY");
            Row("Room", InRoom() ? RoomName() : "not connected");
            Row("Players", (InRoom() ? PlayerCount() : 0).ToString());
        }

        void DrawMods(VRRig r)
        {
            var mods = ModsOf(r);
            var sus = SuspectPropsOf(r);
            Header("THREAT SCAN: " + NameOf(r));
            if (!r.isOfflineVRRig)
            {
                var md = MdcOf(r);
                GUILayout.Label("<color=#" + Hex(Gold) + "><b>MDC</b></color>  <color=#" + Hex(MdcColor(md.score)) + "><b>" + md.score + "/100  " + MdcLabel(md.score) + "</b></color>", valStyle);
                foreach (var w in md.why) GUILayout.Label("<color=#" + Hex(CyanDim) + ">- " + w + "</color>", valStyle);
            }
            if (mods.Count == 0 && sus.Count == 0)
                GUILayout.Label("<color=#" + Hex(Cyan) + ">CLEAR</color>" + "  no extra properties.", valStyle);
            if (mods.Count > 0)
            {
                GUILayout.Label("<color=#" + Hex(Red) + "><b>" + mods.Count + " KNOWN MENU</b></color>", valStyle);
                foreach (var m in mods)
                    GUILayout.Label("<color=#" + Hex(Gold) + ">[!]</color> " + m, valStyle);
            }
            if (sus.Count > 0)
            {
                GUILayout.Label("<color=#" + Hex(Gold) + "><b>" + sus.Count + " EXTRA PROPERTIES</b></color>", valStyle);
                foreach (var s in sus)
                    GUILayout.Label("<color=#" + Hex(CyanDim) + ">[?]</color> " + s, valStyle);
            }

            Header("NET TRAFFIC");
            Row("Events/sec", NetLine(r));
            string topS = TopSendersText();
            if (topS.Length > 0) Row("Busiest", topS);

            Header("RAW PHOTON PROPERTIES");
            var p = PhotonPlayerOf(r);
            if (p?.CustomProperties != null)
                foreach (var k in p.CustomProperties.Keys)
                    GUILayout.Label("<color=#" + Hex(CyanDim) + ">" + k + "</color> = " + p.CustomProperties[k], valStyle);
        }

        void DrawButtons(VRRig r)
        {
            if (r.isOfflineVRRig)
            {
                var i = ControllerInputPoller.instance;
                if (i == null) { GUILayout.Label("Input poller not ready.", valStyle); return; }

                Header("LEFT CONTROLLER");
                Led("X  (primary)", i.leftControllerPrimaryButton);
                Led("Y  (secondary)", i.leftControllerSecondaryButton);
                Meter("GRIP", i.leftControllerGripFloat);
                Meter("TRIGGER", i.leftControllerIndexFloat);

                Header("RIGHT CONTROLLER");
                Led("A  (primary)", i.rightControllerPrimaryButton);
                Led("B  (secondary)", i.rightControllerSecondaryButton);
                Meter("GRIP", i.rightControllerGripFloat);
                Meter("TRIGGER", i.rightControllerIndexFloat);
            }
            else
            {
                GUILayout.Label("Remote players only sync hand poses.\nThumb = A/B/X/Y or stick, Index = trigger, Middle = grip.", valStyle);

                Header("LEFT HAND");
                Meter("THUMB", r.leftThumb.calcT);
                Meter("INDEX", r.leftIndex.calcT);
                Meter("GRIP", r.leftMiddle.calcT);

                Header("RIGHT HAND");
                Meter("THUMB", r.rightThumb.calcT);
                Meter("INDEX", r.rightIndex.calcT);
                Meter("GRIP", r.rightMiddle.calcT);
            }
        }

        void DrawPlatform(VRRig r)
        {
            Header("SELECTED PLAYER");
            Row("Player", NameOf(r));
            Row("Platform", PlatformOf(r));

            Header("ALL PLAYERS");
            foreach (var other in rigs)
                Row(NameOf(other), PlatformOf(other));
        }

        void DrawFps(VRRig r)
        {
            int fps = FpsOf(r);
            Header("SELECTED PLAYER");
            Row(NameOf(r), FpsText(fps));
            Meter("RATE", fps / 144f);

            Header("ALL PLAYERS (LOWEST FIRST)");
            foreach (var other in rigs.OrderBy(FpsOf))
            {
                int f = FpsOf(other);
                string col = f > 0 && f < 60 ? Hex(Red) : f > 144 ? Hex(Gold) : Hex(Cyan);
                string flag = f > 0 && f < 60 ? "  LOW" : f > 144 ? "  UNUSUALLY HIGH" : "";
                Row(NameOf(other), "<color=#" + col + ">" + FpsText(f) + flag + "</color>");
            }
        }
    }
}
