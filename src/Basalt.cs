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
    // 绑定到已建立连接的服务端，而非只看端口。服务重启、端口换人时不发送控制请求。
    internal sealed class Peer
    {
        [DllImport("iphlpapi.dll", SetLastError = true)]
        private static extern uint GetExtendedTcpTable(IntPtr buffer, ref int length,
            bool sort, int family, int table, int reserved);

        private string cached = "";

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

        private bool HasLauncher(Process server)
        {
            int id = server.Id;
            long born = server.StartTime.ToUniversalTime().Ticks;
            for (int depth = 0; depth < 4; depth++)
            {
                using (var p = Process.GetProcessById(id))
                {
                    long time = p.StartTime.ToUniversalTime().Ticks;
                    if (time > born || p.SessionId != EnvironmentSession) return false;
                    bool direct = String.Equals(p.MainModule.FileName, Paths.Engine, StringComparison.OrdinalIgnoreCase);
                    if (direct && depth != 0) { Launcher = (uint)p.Id; return true; }
                    if (!direct && !String.Equals(p.ProcessName, "python", StringComparison.OrdinalIgnoreCase) &&
                        !String.Equals(p.ProcessName, "pythonw", StringComparison.OrdinalIgnoreCase)) return false;
                    using (var data = new ManagementObject("Win32_Process.Handle='" + p.Id + "'"))
                    {
                        data.Get();
                        if (depth == 0 && !Matches(Convert.ToString(data["CommandLine"]),direct)) return false;
                        if (direct) { Launcher = (uint)p.Id; return true; }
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

        private static ModelOption ParseModel(object raw)
        {
            var row = raw as Dictionary<string,object>;
            var id = Value(row,"id") as string;
            var state = Value(Block(row,"status"),"value") as string;
            long created = Number(row,"created");
            if (String.IsNullOrWhiteSpace(id) || id!=id.Trim() || id.Length>512 || id.Any(Char.IsControl) ||
                id=="tray-follow" || created<=0 ||
                (state!="loaded" && state!="unloaded" && state!="failed" && state!="starting" && state!="loading"))
                throw new InvalidDataException("无效的模型记录");
            var modes = Value(Block(row,"architecture"),"input_modalities") as System.Collections.IList;
            long context = Number(row,"context_length");
            if (context<=0) context = Number(Block(row,"meta"),"n_ctx");
            return new ModelOption(id,state,created,Math.Max(0,context),modes!=null && modes.Contains("image"));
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
            var result = new Snapshot {
                Instance = stamp + "-" + Number(info,"started"),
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
                result.SetModels(stamp,rows.Cast<object>().Select(ParseModel).ToArray(),info.ContainsKey("loaded_models"));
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

        /// <summary>仅在手动交接时核对当前服务及本机引擎子进程的 WDDM 专用显存。单位 MiB，计数器不可用则返回空。</summary>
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
                    "SELECT ProcessId,ExecutablePath FROM Win32_Process WHERE ParentProcessId=" + id + " AND Name='basalt.exe'"))
                using (var children = search.Get())
                    foreach (ManagementObject p in children)
                        using (p)
                            if (String.Equals(Convert.ToString(p["ExecutablePath"]),Paths.Engine,StringComparison.OrdinalIgnoreCase))
                                ids.Add(Convert.ToInt32(p["ProcessId"]));
                var category = new PerformanceCounterCategory("GPU Process Memory");
                long bytes = 0;
                foreach (string name in category.GetInstanceNames())
                {
                    if (!name.StartsWith("pid_",StringComparison.Ordinal) || !name.EndsWith("_phys_0",StringComparison.Ordinal))
                        continue;
                    int pid;
                    if (!Int32.TryParse(name.Split('_')[1],out pid) || !ids.Contains(pid)) continue;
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
