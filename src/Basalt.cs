using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Management;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace BasaltTray
{
    /// <summary>
    /// 记录经过端口与启动参数双重认证的本机进程及其创建时间，防止终止服务时因 PID 复用误杀其他进程。
    /// </summary>
    internal struct VerifiedProcess
    {
        internal readonly int Id;
        internal readonly long BornTicks;
        internal VerifiedProcess(int id, long bornTicks)
        {
            Id = id; BornTicks = bornTicks;
        }
    }

    // 绑定到已建立连接的服务端，而非只看端口。服务重启、端口换人时不发送控制请求。
    internal sealed class Peer
    {
        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedTcpTable(IntPtr buffer, ref int length,
            bool sort, int family, int table, int reserved);

        private string cached = "";
        private VerifiedProcess[] lineage = new VerifiedProcess[0];

        private static int Port(int port)
        {
            return (ushort)IPAddress.NetworkToHostOrder((short)port);
        }

        private static int Owner(int clientPort)
        {
            int length = 0;
            for (int attempt = 0; attempt < 4; attempt++)
            {
                IntPtr memory = length == 0 ? IntPtr.Zero : Marshal.AllocHGlobal(length);
                try
                {
                    uint error = GetExtendedTcpTable(memory, ref length, false, 2, 5, 0);
                    if (error == 122) continue;
                    if (error != 0 || memory == IntPtr.Zero) throw new Win32Exception((int)error);
                    int count = Marshal.ReadInt32(memory);
                    for (int i = 0; i < count; i++)
                    {
                        IntPtr row = IntPtr.Add(memory, 4 + 24 * i);
                        if (Marshal.ReadInt32(row) == 5 &&
                            Marshal.ReadInt32(row, 4) == 0x0100007f && Marshal.ReadInt32(row, 12) == 0x0100007f &&
                            Port(Marshal.ReadInt32(row, 8)) == Paths.Port && Port(Marshal.ReadInt32(row, 16)) == clientPort)
                            return Marshal.ReadInt32(row, 20);
                    }
                    Thread.Sleep(15);
                }
                finally { if (memory != IntPtr.Zero) Marshal.FreeHGlobal(memory); }
            }
            throw new InvalidDataException("无法确认本机监听进程");
        }

        [DllImport("shell32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
        private static extern IntPtr CommandLineToArgvW(string command, out int count);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);

        // 按 Windows 的引号及空格语义比较完整参数，拒绝备份配置、重复参数或相似路径。
        internal static bool Matches(string command, bool direct)
        {
            if (String.IsNullOrWhiteSpace(command)) return false;
            int count;
            IntPtr argv = CommandLineToArgvW(command,out count);
            if (argv == IntPtr.Zero) return false;
            try
            {
                bool config = false, engine = direct;
                for (int i=1; i<count; i++)
                {
                    string arg = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv,i*IntPtr.Size));
                    int eq = arg.IndexOf('=');
                    string key = eq < 0 ? arg : arg.Substring(0,eq);
                    if (key != "--config" && key != "--engine-bin") continue;
                    if (eq < 0 && ++i >= count) return false;
                    string value = eq < 0 ? Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv,i*IntPtr.Size)) : arg.Substring(eq+1);
                    bool isConfig = key == "--config";
                    if (isConfig ? config : engine) return false;
                    if (!String.Equals(value.Replace('/','\\'), isConfig ? Paths.Config : Paths.Engine,
                        StringComparison.OrdinalIgnoreCase)) return false;
                    if (isConfig) config=true; else engine=true;
                }
                return config && engine;
            }
            finally { LocalFree(argv); }
        }

        internal uint Launcher { get; private set; }
        internal VerifiedProcess[] Lineage { get { return (VerifiedProcess[])lineage.Clone(); } }

        private bool HasLauncher(Process server)
        {
            int id = server.Id;
            long born = server.StartTime.ToUniversalTime().Ticks;
            var chain = new List<VerifiedProcess>(4);
            for (int depth = 0; depth < 4; depth++)
            {
                using (var p = Process.GetProcessById(id))
                {
                    long time = p.StartTime.ToUniversalTime().Ticks;
                    if (time > born || p.SessionId != EnvironmentSession) return false;
                    chain.Add(new VerifiedProcess(p.Id, time));
                    bool direct = String.Equals(p.MainModule.FileName, Paths.Engine, StringComparison.OrdinalIgnoreCase);
                    if (direct && depth != 0) { Launcher = (uint)p.Id; lineage = chain.ToArray(); return true; }
                    if (!direct && !String.Equals(p.ProcessName, "python", StringComparison.OrdinalIgnoreCase) &&
                        !String.Equals(p.ProcessName, "pythonw", StringComparison.OrdinalIgnoreCase)) return false;
                    using (var data = new ManagementObject("Win32_Process.Handle='" + p.Id + "'"))
                    {
                        data.Get();
                        if (depth == 0 && !Matches(Convert.ToString(data["CommandLine"]),direct)) return false;
                        if (direct) { Launcher = (uint)p.Id; lineage = chain.ToArray(); return true; }
                        id = Convert.ToInt32(data["ParentProcessId"]);
                    }
                    born = time;
                }
            }
            return false;
        }

        private static readonly int EnvironmentSession = Process.GetCurrentProcess().SessionId;

        internal string Verify(TcpClient client)
        {
            int port = ((IPEndPoint)client.Client.LocalEndPoint).Port;
            using (var p = Process.GetProcessById(Owner(port)))
            {
                string stamp = p.Id + "-" + p.StartTime.ToUniversalTime().Ticks;
                if (cached != stamp)
                {
                    if (!HasLauncher(p)) throw new InvalidDataException("端口被其他程序占用");
                    cached = stamp;
                }
                return stamp;
            }
        }
    }

    internal sealed class Basalt : IService
    {
        private readonly Peer peer = new Peer();
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;
        private readonly object versionLock = new object();
        private long cachedExeTicks;
        private long cachedExeLength = -1;
        private string cachedExeVersion = "";

        internal static string NormalizeVersion(string raw)
        {
            if (String.IsNullOrWhiteSpace(raw)) return "";
            string clean = raw.Trim();
            int space = clean.IndexOf(' ');
            if (space > 0) clean = clean.Substring(0, space);
            if (clean.StartsWith("v", StringComparison.OrdinalIgnoreCase))
                clean = clean.Substring(1);
            int[] parsed;
            return ReleaseInstaller.TryParseVersion(clean, out parsed) ? clean : "";
        }

        // 只接受本机服务的有界定长 JSON；不使用系统代理、跳转或远程地址。
        internal static Dictionary<string,object> Decode(Stream stream)
        {
            string header;
            using (var head = new MemoryStream())
            {
                int tail = 0;
                do
                {
                    int c = stream.ReadByte();
                    if (c < 0 || head.Length >= 16384) throw new InvalidDataException("响应头异常");
                    head.WriteByte((byte)c);
                    tail = (tail << 8) | c;
                } while (tail != 0x0d0a0d0a);
                header = Encoding.ASCII.GetString(head.ToArray());
            }
            string[] lines = header.Split(new[] {"\r\n"}, StringSplitOptions.None);
            if (!lines[0].StartsWith("HTTP/1.0 200 ", StringComparison.Ordinal) &&
                !lines[0].StartsWith("HTTP/1.1 200 ", StringComparison.Ordinal))
                throw new InvalidDataException("本地服务暂时拒绝操作");
            int length = -1;
            foreach (string line in lines)
            {
                if (line.StartsWith("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException("响应分帧异常");
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                {
                    if (length != -1 || !int.TryParse(line.Substring(15).Trim(), NumberStyles.None, Inv, out length))
                        throw new InvalidDataException("响应长度异常");
                }
            }
            if (length <= 0 || length > 1048576) throw new InvalidDataException("响应过大或为空");
            byte[] buffer = new byte[length];
            for (int at = 0; at < length;)
            {
                int n = stream.Read(buffer, at, length - at);
                if (n == 0) throw new EndOfStreamException();
                at += n;
            }
            var result = new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(Utf8.GetString(buffer));
            if (result == null) throw new InvalidDataException("空响应");
            return result;
        }

        private Dictionary<string,object> Call(string path, string body, string expected, out string stamp)
        {
            bool post = body != null;
            using (var client = new TcpClient(AddressFamily.InterNetwork))
            {
                client.SendTimeout = 2500;
                client.ReceiveTimeout = post ? 180000 : 3200;
                client.NoDelay = true;
                // 未连接是唯一的离线信号。其他错误不能被误判为需要再启动引擎。
                try { client.Connect(IPAddress.Loopback, Paths.Port); }
                catch (SocketException ex)
                {
                    if (post || ex.SocketErrorCode != SocketError.ConnectionRefused) throw;
                    stamp = ""; return null;
                }
                stamp = peer.Verify(client);
                if (post && (String.IsNullOrEmpty(expected) || !expected.StartsWith(stamp + "-", StringComparison.Ordinal)))
                    throw new InvalidOperationException("服务已更换");
                string request = (post ? "POST " : "GET ") + path + " HTTP/1.0\r\nHost: 127.0.0.1:17891\r\n" +
                    "Connection: close\r\nAccept: application/json\r\n" +
                    (post ? "Content-Type: application/json\r\nContent-Length: " + Utf8.GetByteCount(body) + "\r\n" : "") +
                    "\r\n" + body;
                byte[] bytes = Utf8.GetBytes(request);
                using (var stream = client.GetStream())
                {
                    stream.Write(bytes, 0, bytes.Length);
                    return Decode(stream);
                }
            }
        }

        private static object Value(Dictionary<string,object> d, string key)
        {
            object v;
            return d != null && d.TryGetValue(key, out v) ? v : null;
        }

        private static Dictionary<string,object> Block(Dictionary<string,object> d, string key)
        {
            return Value(d,key) as Dictionary<string,object>;
        }

        private static bool Flag(Dictionary<string,object> d, string key)
        {
            object val = Value(d,key);
            return val is bool ? (bool)val : val != null && !String.IsNullOrEmpty(val.ToString());
        }

        private static long Number(Dictionary<string,object> d, string key)
        {
            return Convert.ToInt64(Value(d,key), Inv);
        }

        // 缺少 used_mib 不代表整卡空闲。无效的遥测只影响展示和恢复提醒。
        private static double Reading(Dictionary<string,object> gpu, string key)
        {
            double value;
            return Double.TryParse(Convert.ToString(Value(gpu,key), Inv), NumberStyles.Float, Inv, out value)
                && !Double.IsInfinity(value) ? value : Double.NaN;
        }

        private static Dictionary<string, string> ParseStartupFailures(Dictionary<string, object> startup)
        {
            var result = new Dictionary<string, string>(StringComparer.Ordinal);
            var failed = Value(startup, "failed") as System.Collections.IList;
            if (failed == null) return result;
            foreach (object item in failed)
            {
                var row = item as Dictionary<string, object>;
                if (row == null) continue;
                string id = (Value(row, "model") ?? Value(row, "id") ?? Value(row, "name")) as string;
                string err = (Value(row, "error") ?? Value(row, "reason") ?? Value(row, "message")) as string;
                if (!String.IsNullOrWhiteSpace(id) && !String.IsNullOrWhiteSpace(err))
                    result[id] = err.Trim();
            }
            return result;
        }

        private static ModelOption ParseModel(object raw, Dictionary<string, string> failures)
        {
            var row = raw as Dictionary<string,object>;
            var id = Value(row,"id") as string;
            var stateBlock = Block(row,"status");
            var state = Value(stateBlock,"value") as string;
            long created = Number(row,"created");
            if (String.IsNullOrWhiteSpace(id) || id!=id.Trim() || id.Length>512 || id.Any(Char.IsControl) ||
                id=="tray-follow" || created<=0 ||
                (state!="loaded" && state!="unloaded" && state!="failed" && state!="starting" && state!="loading"))
                throw new InvalidDataException("无效的模型记录");
            var modes = Value(Block(row,"architecture"),"input_modalities") as System.Collections.IList;
            long context = Number(row,"context_length");
            if (context<=0) context = Number(Block(row,"meta"),"n_ctx");
            string failure = Value(stateBlock, "error") as string;
            if (String.IsNullOrWhiteSpace(failure) && failures != null)
                failures.TryGetValue(id, out failure);
            return new ModelOption(id, state, created, Math.Max(0,context),
                modes != null && modes.Contains("image"),
                modes != null && modes.Contains("video"),
                String.IsNullOrWhiteSpace(failure) ? null : failure.Trim());
        }

        internal static Snapshot Parse(Dictionary<string,object> info, string stamp)
        {
            var activity = Block(info, "activity");
            var running = Block(info, "concurrency");
            var gpu = Block(Block(info, "machine"), "gpu");
            if ((string)Value(info, "service") != "basalt" || Number(info,"started") <= 0 ||
                !(Value(info, "loaded") is bool) ||
                (info.ContainsKey("loading") ? !(info["loading"] is bool) : !info.ContainsKey("models")) ||
                Value(activity, "in_flight") == null || String.IsNullOrWhiteSpace(stamp))
                throw new InvalidDataException("无法识别服务状态");
            var startup = Block(info, "startup");
            var vision = Block(info, "vision");
            string visionErr = "";
            if (vision != null && Flag(vision, "enabled") && !Flag(vision, "available"))
                visionErr = (Value(vision, "error") as string ?? "").Trim();
            var result = new Snapshot {
                Instance = stamp + "-" + Number(info,"started"),
                EngineVersion = NormalizeVersion(Value(info, "engine") as string),
                VisionWarning = visionErr,
                Model = Convert.ToString(Value(info,"model"), Inv),
                Started = Number(info,"started"), InFlight = Number(activity,"in_flight"),
                Loaded = Flag(info,"loaded"), Paused = Flag(info,"paused"),
                Busy = Number(activity,"in_flight") != 0 || Number(activity,"queued") != 0 ||
                    Number(running,"running") != 0 ||
                    Number(Block(info,"queue_limits"),"waiting") != 0 ||
                    Number(running,"queued") != 0 || Number(info,"queued") != 0 || Number(info,"queue_depth") != 0,
                Starting = startup != null && (string)Value(startup,"state") != "ready",
                Loading = Flag(info,"loading") || Flag(info,"swap"),
                Held = Flag(info,"external_sleep") || Flag(info,"asleep"),
                Last = Number(activity,"last_request_at"), Requests = Number(activity,"requests"),
                Used = Reading(gpu,"used_mib"), Total = Reading(gpu,"total_mib"),
                Temperature = Reading(gpu,"temp_c")
            };
            if (info.ContainsKey("models"))
            {
                var rows = Value(info,"models") as System.Collections.IList;
                if (rows==null) throw new InvalidDataException("模型列表无效");
                var failures = ParseStartupFailures(startup);
                result.SetModels(stamp, rows.Cast<object>().Select(r => ParseModel(r, failures)).ToArray(),
                    info.ContainsKey("loaded_models"));
                result.Held |= rows.Cast<object>().Any(row=>Flag(row as Dictionary<string,object>,"asleep"));
            }
            return result;
        }

        /// <summary>查询本机 Basalt 状态。断开连接返回离线状态，身份不明或协议异常时拒绝操作。</summary>
        public Snapshot Read()
        {
            string stamp;
            var info = Call("/v1/status", null, null, out stamp);
            return info == null ? new Snapshot() : Parse(info, stamp);
        }

        /// <summary>按引擎可执行文件指纹缓存读取本地安装的 Basalt 版本号，离线时亦可使用。</summary>
        public string InstalledVersion()
        {
            try
            {
                if (!File.Exists(Paths.Engine)) return "";
                var fi = new FileInfo(Paths.Engine);
                long ticks = fi.LastWriteTimeUtc.Ticks;
                long len = fi.Length;
                lock (versionLock)
                {
                    if (ticks == cachedExeTicks && len == cachedExeLength)
                        return cachedExeVersion;
                }
                string line = Launch.ReadFirstLine(Paths.Engine, "--version", Paths.Root, 3500);
                string parsed = NormalizeVersion(line);
                lock (versionLock)
                {
                    cachedExeTicks = ticks;
                    cachedExeLength = len;
                    cachedExeVersion = parsed;
                }
                return parsed;
            }
            catch (IOException) { return ""; }
            catch (UnauthorizedAccessException) { return ""; }
        }

        internal static bool MatchesGpuCounterInstance(string instanceName, HashSet<int> trackedPids)
        {
            if (String.IsNullOrEmpty(instanceName) || !instanceName.StartsWith("pid_", StringComparison.Ordinal))
                return false;
            int firstUnderscore = 3;
            int secondUnderscore = instanceName.IndexOf('_', firstUnderscore + 1);
            if (secondUnderscore <= firstUnderscore + 1) return false;
            int pid;
            if (!Int32.TryParse(instanceName.Substring(firstUnderscore + 1, secondUnderscore - firstUnderscore - 1),
                    NumberStyles.None, Inv, out pid) || !trackedPids.Contains(pid))
                return false;
            int phys = instanceName.LastIndexOf("_phys_", StringComparison.Ordinal);
            if (phys < 0 || phys + 6 >= instanceName.Length) return false;
            for (int i = phys + 6; i < instanceName.Length; i++)
                if (instanceName[i] < '0' || instanceName[i] > '9') return false;
            return true;
        }

        /// <summary>核对当前服务及本机推理、视觉编码子进程在全部物理适配器上的 WDDM 专用显存。单位 MiB，计数器不可用则返回空。</summary>
        public long? Dedicated(Snapshot expected)
        {
            int id;
            if (!Int32.TryParse(expected.Instance.Split('-')[0],out id)) return null;
            try
            {
                var ids = new HashSet<int> {id};
                using (var service = Process.GetProcessById(id))
                    if (!expected.Instance.StartsWith(id + "-" + service.StartTime.ToUniversalTime().Ticks + "-",
                            StringComparison.Ordinal)) return null;
                using (var search = new ManagementObjectSearcher(
                    "SELECT ProcessId,ExecutablePath FROM Win32_Process WHERE ParentProcessId=" + id +
                    " AND (Name='basalt.exe' OR Name='basalt-vision.exe')"))
                using (var children = search.Get())
                    foreach (ManagementObject p in children)
                        using (p)
                        {
                            string exePath = Convert.ToString(p["ExecutablePath"]);
                            if (String.Equals(exePath, Paths.Engine, StringComparison.OrdinalIgnoreCase) ||
                                String.Equals(exePath, Paths.VisionEngine, StringComparison.OrdinalIgnoreCase))
                                ids.Add(Convert.ToInt32(p["ProcessId"]));
                        }
                var category = new PerformanceCounterCategory("GPU Process Memory");
                long bytes = 0;
                foreach (string name in category.GetInstanceNames())
                {
                    if (!MatchesGpuCounterInstance(name, ids)) continue;
                    using (var counter = new PerformanceCounter("GPU Process Memory","Dedicated Usage",name,true))
                        bytes += counter.RawValue;
                }
                return bytes >> 20;
            }
            catch (InvalidOperationException) { return null; }
            catch (Win32Exception) { return null; }
            catch (ManagementException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (ArgumentException) { return null; }
        }

        /// <summary>暂停接收新请求并尝试卸载模型，返回卸载结果。忙碌时让已有请求自行结束。</summary>
        public string Pause(Snapshot expected)
        {
            string stamp;
            var r = Call("/pause", "{\"unload\":true}", expected.Instance, out stamp);
            if ((string)Value(r,"status") != "paused") throw new InvalidDataException("无法确认暂停");
            return (string)Value(r,"unload");
        }

        /// <summary>恢复已核验的本地暂停。该版本可能立即加载模型，等待完成后方可再次操作。</summary>
        public void Resume(Snapshot expected)
        {
            string stamp;
            var r = Call("/wake", "{}", expected.Instance, out stamp);
            if ((string)Value(r,"status") != "awake") throw new InvalidDataException("恢复尚未完成");
        }

        /// <summary>让引擎将已确认的模型加载到显存。目标必须在最新目录内，协议异常时不重复提交。</summary>
        public void Load(Snapshot expected, string id)
        {
            if (!expected.CanChoose(id)) throw new InvalidOperationException("当前无法加载该模型");
            string stamp;
            var json = new JavaScriptSerializer().Serialize(new { model = id });
            var reply = Call("/v1/load", json, expected.Instance, out stamp);
            if ((string)Value(reply,"status")!="loaded" || (string)Value(reply,"model")!=id || !Flag(reply,"loaded"))
                throw new InvalidDataException("没有收到目标模型加载回执");
        }

        /// <summary>通过引擎卸载接口释放当前模型，保持后续请求可按需加载。</summary>
        public void Unload(Snapshot expected)
        {
            string stamp;
            if (String.IsNullOrEmpty(expected.Model)) throw new InvalidDataException("缺少当前模型");
            var json = new JavaScriptSerializer().Serialize(new { model = expected.Model });
            Call("/v1/unload", json, expected.Instance, out stamp);
        }

        private static void KillVerified(VerifiedProcess target, int waitMs)
        {
            try
            {
                using (var proc = Process.GetProcessById(target.Id))
                {
                    if (proc.StartTime.ToUniversalTime().Ticks != target.BornTicks) return;
                    if (!proc.HasExited)
                    {
                        try { proc.Kill(); }
                        catch (InvalidOperationException) { return; }
                        catch (Win32Exception) { if (proc.HasExited) return; throw; }
                    }
                    proc.WaitForExit(waitMs);
                }
            }
            catch (ArgumentException) { }
            catch (InvalidOperationException) { }
        }

        private static bool IsStillAlive(VerifiedProcess target)
        {
            try
            {
                using (var proc = Process.GetProcessById(target.Id))
                    return !proc.HasExited && proc.StartTime.ToUniversalTime().Ticks == target.BornTicks;
            }
            catch (ArgumentException) { return false; }
            catch (InvalidOperationException) { return false; }
        }

        /// <summary>
        /// 核验进程归属后先暂停排空显存，再有序终止本机 Basalt 服务链并确认端口与二进制写锁完全释放。
        /// </summary>
        public void Stop(Snapshot expected)
        {
            if (expected == null || String.IsNullOrEmpty(expected.Instance)) return;
            VerifiedProcess[] chain;
            using (var probe = new TcpClient(AddressFamily.InterNetwork))
            {
                try { probe.Connect(IPAddress.Loopback, Paths.Port); }
                catch (SocketException ex)
                {
                    if (ex.SocketErrorCode == SocketError.ConnectionRefused)
                    {
                        ReleaseInstaller.WaitBinariesUnlocked(Paths.Root, 5000);
                        return;
                    }
                    throw;
                }
                string stamp = peer.Verify(probe);
                if (!expected.Instance.StartsWith(stamp + "-", StringComparison.Ordinal))
                    throw new InvalidOperationException("服务已更换");
                chain = peer.Lineage;
            }
            if (chain.Length == 0) throw new InvalidDataException("缺少已核验的服务进程链");

            // 若调用方尚未预先排空，停止前先通过 /pause 拒绝新请求并优雅归还显存；仅对原本未暂停的服务在遇忙时 /wake 撤销。
            if (!expected.Paused || expected.Loaded)
            {
                bool wasUnpaused = !expected.Paused && !expected.Held;
                string unloadResult = Pause(expected);
                if (unloadResult != "unloaded" && unloadResult != "not loaded")
                {
                    if (wasUnpaused) Resume(expected);
                    throw unloadResult == "busy"
                        ? (Exception)new InvalidOperationException("当前有推理任务未排空，已取消停止")
                        : new InvalidDataException("停止服务前未能确认显存卸载状态");
                }
            }

            int currentSession = Process.GetCurrentProcess().SessionId;
            var engineChildren = new List<VerifiedProcess>();
            try
            {
                using (var search = new ManagementObjectSearcher(
                    "SELECT ProcessId,ExecutablePath FROM Win32_Process WHERE ParentProcessId=" + chain[0].Id +
                    " AND (Name='basalt.exe' OR Name='basalt-vision.exe')"))
                using (var rows = search.Get())
                    foreach (ManagementObject row in rows)
                        using (row)
                        {
                            string exePath = Convert.ToString(row["ExecutablePath"]);
                            if (!String.Equals(exePath, Paths.Engine, StringComparison.OrdinalIgnoreCase) &&
                                !String.Equals(exePath, Paths.VisionEngine, StringComparison.OrdinalIgnoreCase))
                                continue;
                            int childPid = Convert.ToInt32(row["ProcessId"]);
                            try
                            {
                                using (var cp = Process.GetProcessById(childPid))
                                {
                                    long childBorn = cp.StartTime.ToUniversalTime().Ticks;
                                    if (cp.SessionId == currentSession && childBorn >= chain[0].BornTicks &&
                                        (String.Equals(cp.MainModule.FileName, Paths.Engine, StringComparison.OrdinalIgnoreCase) ||
                                         String.Equals(cp.MainModule.FileName, Paths.VisionEngine, StringComparison.OrdinalIgnoreCase)))
                                        engineChildren.Add(new VerifiedProcess(childPid, childBorn));
                                }
                            }
                            catch (ArgumentException) { }
                            catch (InvalidOperationException) { }
                            catch (Win32Exception) { }
                        }
            }
            catch (ManagementException) { }

            // 先终止监听服务端（触发其 lifeline 作业对象自动回收推理/视觉子进程），再等待外层启动器退出。
            KillVerified(chain[0], 3000);
            var wait = Stopwatch.StartNew();
            while (wait.ElapsedMilliseconds < 2000)
            {
                bool anyOuter = false;
                for (int i = 1; i < chain.Length; i++)
                    if (IsStillAlive(chain[i])) { anyOuter = true; break; }
                if (!anyOuter) break;
                Thread.Sleep(100);
            }
            for (int i = 0; i < engineChildren.Count; i++)
                if (IsStillAlive(engineChildren[i])) KillVerified(engineChildren[i], 2000);
            for (int i = 1; i < chain.Length; i++)
                if (IsStillAlive(chain[i])) KillVerified(chain[i], 2000);

            var portWait = Stopwatch.StartNew();
            while (portWait.ElapsedMilliseconds < 5000)
            {
                if (!Read().Online) break;
                Thread.Sleep(120);
            }
            if (Read().Online) throw new IOException("本地服务端口未能及时释放");
            ReleaseInstaller.WaitBinariesUnlocked(Paths.Root, 6000);
        }

        // 保持同线程的显卡锁直到实际可连接，避免 MCP 将启动中的服务误判为离线。
        internal static void WaitForBinding(Func<bool> online, Func<int,bool> exited, int timeoutMs)
        {
            var elapsed = Stopwatch.StartNew();
            while (elapsed.ElapsedMilliseconds < timeoutMs)
            {
                bool stopped = exited(150);
                if (online()) return;
                if (stopped) throw new IOException("引擎已退出");
            }
            throw new TimeoutException("引擎未及时开始监听");
        }

        /// <summary>核对配置，后台启动本机服务并确认监听。启动失败或超时会报告异常。</summary>
        public void Start()
        {
            var cfg = new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(File.ReadAllText(Paths.Config));
            var server = Block(cfg,"server");
            if ((string)Value(server,"host") != "127.0.0.1" || Number(server,"port") != Paths.Port ||
                Flag(server,"open") || Flag(server,"web-port") || Flag(server,"web-host"))
                throw new InvalidDataException("监听或网页配置已变更");
            if (Read().Online) return;
            Launch.UntilReady(Paths.Engine,"serve --config \"" + Paths.Config + "\" --lazy",Paths.Root,
                id => Read().Online && peer.Launcher == id,45000);
        }
    }
}
