using System;
using System.Collections;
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
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace BasaltTray
{
    /// <summary>
    /// 表示本机 Basalt 服务返回的非 200 HTTP 错误，携带状态码与经过控制字符过滤和长度截断的单行诊断摘要。
    /// </summary>
    internal sealed class BasaltApiException : IOException
    {
        internal readonly int StatusCode;
        internal readonly string ServerMessage;

        internal BasaltApiException(int statusCode, string serverMessage, string displayMessage)
            : base(displayMessage)
        {
            StatusCode = statusCode;
            ServerMessage = serverMessage ?? "";
        }
    }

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
        private string cachedApiKey = "";
        private string cachedApiKeyFile = "";
        private VerifiedProcess[] lineage = new VerifiedProcess[0];

        private static int Port(int port)
        {
            return (ushort)IPAddress.NetworkToHostOrder((short)port);
        }

        private static int Owner(int clientPort, int serverPort)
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
                            Port(Marshal.ReadInt32(row, 8)) == serverPort && Port(Marshal.ReadInt32(row, 16)) == clientPort)
                            return Marshal.ReadInt32(row, 20);
                    }
                    Thread.Sleep(15);
                }
                finally { if (memory != IntPtr.Zero) Marshal.FreeHGlobal(memory); }
            }
            throw new InvalidDataException(I18n.T("无法确认本机监听进程", "Could not verify local listening process"));
        }

        /// <summary>
        /// 在内核 TCP 表中查找指定已核验服务进程在 `127.0.0.1` 上额外监听的管理端口（分离 `web-port` 模式）；单端口模式返回 `primaryPort`。
        /// </summary>
        internal static int FindSiblingLoopbackListenerPort(int owningPid, int primaryPort, int preferredPort = 0)
        {
            if (owningPid <= 0) return primaryPort;
            int length = 0;
            for (int attempt = 0; attempt < 3; attempt++)
            {
                IntPtr memory = length == 0 ? IntPtr.Zero : Marshal.AllocHGlobal(length);
                try
                {
                    uint error = GetExtendedTcpTable(memory, ref length, false, 2, 5, 0);
                    if (error == 122) continue;
                    if (error != 0 || memory == IntPtr.Zero) return primaryPort;
                    int count = Marshal.ReadInt32(memory);
                    var candidates = new List<int>(2);
                    for (int i = 0; i < count; i++)
                    {
                        IntPtr row = IntPtr.Add(memory, 4 + 24 * i);
                        // MIB_TCP_STATE_LISTEN == 2，仅信任绑定在 127.0.0.1 回环上的同 PID 监听端口
                        if (Marshal.ReadInt32(row) == 2 &&
                            Marshal.ReadInt32(row, 4) == 0x0100007f &&
                            Marshal.ReadInt32(row, 20) == owningPid)
                        {
                            int p = Port(Marshal.ReadInt32(row, 8));
                            if (p > 0 && p != primaryPort && !candidates.Contains(p))
                                candidates.Add(p);
                        }
                    }
                    if (candidates.Count == 0) return primaryPort;
                    if (preferredPort > 0 && preferredPort != primaryPort && candidates.Contains(preferredPort))
                        return preferredPort;
                    return candidates.Count == 1 ? candidates[0] : primaryPort;
                }
                finally { if (memory != IntPtr.Zero) Marshal.FreeHGlobal(memory); }
            }
            return primaryPort;
        }

        [DllImport("shell32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
        private static extern IntPtr CommandLineToArgvW(string command, out int count);

        [DllImport("kernel32.dll")]
        private static extern IntPtr LocalFree(IntPtr memory);

        // 按 Windows 的引号及空格语义比较完整参数，拒绝备份配置、重复参数或相似路径，并提取可选的本机 API 密钥参数。
        internal static bool Matches(string command, bool direct)
        {
            string unusedKey, unusedFile;
            return Matches(command, direct, out unusedKey, out unusedFile);
        }

        internal static bool Matches(string command, bool direct, out string apiKey, out string apiKeyFile)
        {
            apiKey = "";
            apiKeyFile = "";
            if (String.IsNullOrWhiteSpace(command)) return false;
            int count;
            IntPtr argv = CommandLineToArgvW(command,out count);
            if (argv == IntPtr.Zero) return false;
            try
            {
                bool config = false, engine = direct;
                string foundKey = "", foundKeyFile = "";
                for (int i=1; i<count; i++)
                {
                    string arg = Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv,i*IntPtr.Size));
                    int eq = arg.IndexOf('=');
                    string key = eq < 0 ? arg : arg.Substring(0,eq);
                    if (key == "--api-key" || key == "--api-key-file")
                    {
                        if (eq < 0 && ++i >= count) return false;
                        string secretArg = eq < 0
                            ? Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv, i * IntPtr.Size))
                            : arg.Substring(eq + 1);
                        if (key == "--api-key") { foundKey = secretArg ?? ""; foundKeyFile = ""; }
                        else { foundKeyFile = secretArg ?? ""; foundKey = ""; }
                        continue;
                    }
                    if (key != "--config" && key != "--engine-bin") continue;
                    if (eq < 0 && ++i >= count) return false;
                    string value = eq < 0 ? Marshal.PtrToStringUni(Marshal.ReadIntPtr(argv,i*IntPtr.Size)) : arg.Substring(eq+1);
                    bool isConfig = key == "--config";
                    if (isConfig ? config : engine) return false;
                    if (!String.Equals(value.Replace('/','\\'), isConfig ? Paths.Config : Paths.Engine,
                        StringComparison.OrdinalIgnoreCase)) return false;
                    if (isConfig) config=true; else engine=true;
                }
                if (!(config && engine)) return false;
                apiKey = foundKey;
                apiKeyFile = foundKeyFile;
                return true;
            }
            finally { LocalFree(argv); }
        }

        internal uint Launcher { get; private set; }
        internal VerifiedProcess[] Lineage { get { return (VerifiedProcess[])lineage.Clone(); } }

        internal string ResolveApiKey(string homeDir)
        {
            if (!String.IsNullOrEmpty(cachedApiKey))
                return Basalt.SanitizeHeaderToken(cachedApiKey);
            if (!String.IsNullOrEmpty(cachedApiKeyFile))
                return Basalt.ReadApiKeyFromFile(cachedApiKeyFile, false);
            if (!String.IsNullOrEmpty(homeDir))
            {
                string managedKeyFile = Path.Combine(homeDir, "api-key.txt");
                return Basalt.ReadApiKeyFromFile(managedKeyFile, true);
            }
            return "";
        }

        private bool HasLauncher(Process server)
        {
            int id = server.Id;
            long born = server.StartTime.ToUniversalTime().Ticks;
            var chain = new List<VerifiedProcess>(4);
            string parsedKey = "", parsedKeyFile = "";
            for (int depth = 0; depth < 4; depth++)
            {
                using (var p = Process.GetProcessById(id))
                {
                    long time = p.StartTime.ToUniversalTime().Ticks;
                    if (time > born || p.SessionId != EnvironmentSession) return false;
                    chain.Add(new VerifiedProcess(p.Id, time));
                    bool direct = String.Equals(p.MainModule.FileName, Paths.Engine, StringComparison.OrdinalIgnoreCase);
                    if (direct && depth != 0)
                    {
                        Launcher = (uint)p.Id;
                        lineage = chain.ToArray();
                        cachedApiKey = parsedKey;
                        cachedApiKeyFile = parsedKeyFile;
                        return true;
                    }
                    if (!direct && !String.Equals(p.ProcessName, "python", StringComparison.OrdinalIgnoreCase) &&
                        !String.Equals(p.ProcessName, "pythonw", StringComparison.OrdinalIgnoreCase)) return false;
                    using (var data = new ManagementObject("Win32_Process.Handle='" + p.Id + "'"))
                    {
                        data.Get();
                        if (depth == 0 && !Matches(Convert.ToString(data["CommandLine"]), direct, out parsedKey, out parsedKeyFile))
                            return false;
                        if (direct)
                        {
                            Launcher = (uint)p.Id;
                            lineage = chain.ToArray();
                            cachedApiKey = parsedKey;
                            cachedApiKeyFile = parsedKeyFile;
                            return true;
                        }
                        id = Convert.ToInt32(data["ParentProcessId"]);
                    }
                    born = time;
                }
            }
            return false;
        }

        private static readonly int EnvironmentSession = Process.GetCurrentProcess().SessionId;

        internal string CachedStamp { get { return cached; } }

        internal static int ParsePidFromStamp(string stampOrInstance)
        {
            if (String.IsNullOrEmpty(stampOrInstance)) return 0;
            int dash = stampOrInstance.IndexOf('-');
            if (dash <= 0) return 0;
            int pid;
            return Int32.TryParse(stampOrInstance.Substring(0, dash), NumberStyles.None, CultureInfo.InvariantCulture, out pid) && pid > 0
                ? pid : 0;
        }

        internal static string ExtractProcessStamp(string stampOrInstance)
        {
            if (String.IsNullOrEmpty(stampOrInstance)) return "";
            int first = stampOrInstance.IndexOf('-');
            if (first <= 0) return "";
            int second = stampOrInstance.IndexOf('-', first + 1);
            return second < 0 ? stampOrInstance : stampOrInstance.Substring(0, second);
        }

        internal int ResolveActiveWebPort(string stampOrInstance, int configuredWebPort)
        {
            string procStamp = ExtractProcessStamp(stampOrInstance);
            if (String.IsNullOrEmpty(procStamp)) procStamp = cached;
            int pid = ParsePidFromStamp(procStamp);
            return pid > 0 ? FindSiblingLoopbackListenerPort(pid, Paths.Port, configuredWebPort) : Paths.Port;
        }

        internal string Verify(TcpClient client, int serverPort = 0, string requiredStamp = null)
        {
            if (serverPort <= 0) serverPort = Paths.Port;
            int port = ((IPEndPoint)client.Client.LocalEndPoint).Port;
            using (var p = Process.GetProcessById(Owner(port, serverPort)))
            {
                string stamp = p.Id + "-" + p.StartTime.ToUniversalTime().Ticks;
                if (!String.IsNullOrEmpty(requiredStamp) && !String.Equals(stamp, requiredStamp, StringComparison.Ordinal))
                    throw new InvalidOperationException(I18n.T("管理端口与主服务进程不一致",
                        "Web management port belongs to a different process"));
                if (cached != stamp)
                {
                    if (!HasLauncher(p))
                        throw new InvalidDataException(I18n.T("端口被其他程序占用", "Port is occupied by another application"));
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

        private readonly object configWatchLock = new object();
        private string watchedStamp = "";
        private string baselineConfigDigest = "";
        private long watchedConfigTicks = -1;
        private long watchedConfigLength = -1;
        private long watchedModelsDirTicks = -1;
        private bool cachedConfigChanged;
        private string[] cachedUnregisteredPacks = new string[0];

        internal static string SanitizeHeaderToken(string raw)
        {
            if (String.IsNullOrWhiteSpace(raw)) return "";
            string trimmed = raw.Trim();
            for (int i = 0; i < trimmed.Length; i++)
                if (Char.IsControl(trimmed[i])) return "";
            return trimmed.Length <= 1024 ? trimmed : "";
        }

        internal static string ReadApiKeyFromFile(string path, bool rejectReparse)
        {
            try
            {
                if (String.IsNullOrWhiteSpace(path) || !File.Exists(path)) return "";
                var info = new FileInfo(path);
                if (info.Length <= 0 || info.Length > 16384) return "";
                if (rejectReparse && (info.Attributes & FileAttributes.ReparsePoint) != 0) return "";
                using (var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                using (var reader = new StreamReader(stream, Encoding.UTF8, true))
                {
                    string firstLine = reader.ReadLine();
                    return SanitizeHeaderToken(firstLine);
                }
            }
            catch (IOException) { return ""; }
            catch (UnauthorizedAccessException) { return ""; }
            catch (ArgumentException) { return ""; }
        }

        /// <summary>
        /// 剥离 UTF-8 BOM 与字符串字面量外的 `//` 单行注释，保持与 Basalt `without_comments` 相同的配置解析语义。
        /// </summary>
        internal static string StripLineComments(string text)
        {
            if (String.IsNullOrEmpty(text)) return "";
            int offset = text[0] == '\uFEFF' ? 1 : 0;
            if (text.IndexOf("//", offset, StringComparison.Ordinal) < 0)
                return offset == 0 ? text : text.Substring(offset);
            var sb = new StringBuilder(text.Length - offset);
            bool quoted = false;
            int i = offset;
            while (i < text.Length)
            {
                char c = text[i];
                if (quoted)
                {
                    sb.Append(c);
                    if (c == '\\' && i + 1 < text.Length)
                    {
                        sb.Append(text[i + 1]);
                        i += 2;
                        continue;
                    }
                    if (c == '"') quoted = false;
                    i++;
                    continue;
                }
                if (c == '"')
                {
                    quoted = true;
                    sb.Append(c);
                    i++;
                    continue;
                }
                if (c == '/' && i + 1 < text.Length && text[i + 1] == '/')
                {
                    while (i < text.Length && text[i] != '\n' && text[i] != '\r')
                    {
                        sb.Append(' ');
                        i++;
                    }
                    continue;
                }
                sb.Append(c);
                i++;
            }
            return sb.ToString();
        }

        internal static Dictionary<string, object> ParseConfigText(string text)
        {
            string clean = StripLineComments(text);
            var serializer = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
            var cfg = serializer.Deserialize<Dictionary<string, object>>(clean);
            if (cfg == null)
                throw new InvalidDataException(I18n.T("配置文件为空或格式无效", "Config file is empty or malformed"));
            return cfg;
        }

        internal static Dictionary<string, object> ParseConfigFile(string path)
        {
            return ParseConfigText(File.ReadAllText(path, Encoding.UTF8));
        }

        private static object ConfigOption(Dictionary<string, object> block, string hyphenName)
        {
            if (block == null) return null;
            object v;
            if (block.TryGetValue(hyphenName, out v)) return v;
            string under = hyphenName.Replace('-', '_');
            if (under != hyphenName && block.TryGetValue(under, out v)) return v;
            foreach (var kv in block)
            {
                string norm = (kv.Key ?? "").Trim().ToLowerInvariant().Replace('_', '-');
                if (norm.StartsWith("--", StringComparison.Ordinal)) norm = norm.Substring(2);
                if (norm == hyphenName) return kv.Value;
            }
            return null;
        }

        private static bool TryReadIntOption(object raw, out int number)
        {
            number = 0;
            if (raw == null || raw is bool) return false;
            if (raw is int) { number = (int)raw; return true; }
            if (raw is long)
            {
                long lv = (long)raw;
                if (lv < Int32.MinValue || lv > Int32.MaxValue) return false;
                number = (int)lv;
                return true;
            }
            return false;
        }

        /// <summary>
        /// 校验 `basalt_config.json` 的监听地址与可选分离管理端口，返回合法的本地管理页面端口（默认 17891）。
        /// </summary>
        internal static int ValidateServerConfig(Dictionary<string, object> cfg)
        {
            var server = Block(cfg, "server");
            string host = ConfigOption(server, "host") as string;
            int port;
            object openRaw = ConfigOption(server, "open");
            bool openSet = openRaw is bool ? (bool)openRaw : openRaw != null && !String.IsNullOrEmpty(openRaw.ToString());
            if (host != "127.0.0.1" || !TryReadIntOption(ConfigOption(server, "port"), out port) ||
                port != Paths.Port || openSet)
                throw new InvalidDataException(I18n.T("监听或网页配置已变更", "Server listen or web config changed"));

            object webHostRaw = ConfigOption(server, "web-host");
            object webPortRaw = ConfigOption(server, "web-port");
            if (webHostRaw != null)
            {
                string webHost = webHostRaw as string;
                if (webHost != "127.0.0.1" || webPortRaw == null)
                    throw new InvalidDataException(I18n.T("监听或网页配置已变更", "Server listen or web config changed"));
            }
            if (webPortRaw == null) return Paths.Port;
            int webPort;
            if (!TryReadIntOption(webPortRaw, out webPort) || webPort <= 0 || webPort > 65535 || webPort == Paths.Port)
                throw new InvalidDataException(I18n.T("监听或网页配置已变更", "Server listen or web config changed"));
            return webPort;
        }

        internal static int TryReadConfiguredWebPort(string configPath = null)
        {
            if (configPath == null) configPath = Paths.Config;
            try
            {
                if (!File.Exists(configPath)) return Paths.Port;
                return ValidateServerConfig(ParseConfigFile(configPath));
            }
            catch (Exception)
            {
                return Paths.Port;
            }
        }

        /// <summary>
        /// 解析本机 Basalt Web 管理控制台 URL；当配置了合法的回环 `web-port` 时自动返回该端口地址。
        /// </summary>
        internal static string ResolvePanelUrl(string configPath = null)
        {
            if (configPath == null) configPath = Paths.Config;
            int webPort = TryReadConfiguredWebPort(configPath);
            return "http://127.0.0.1:" + webPort.ToString(Inv) + "/";
        }

        /// <summary>
        /// 返回当前在线服务进程实际正在监听的本机管理页面地址（兼容配置已修改但尚未重启服务的过渡窗口）。
        /// </summary>
        internal string ActivePanelUrl()
        {
            int configured = TryReadConfiguredWebPort(Paths.Config);
            int activePort = peer.ResolveActiveWebPort(peer.CachedStamp, configured);
            return "http://127.0.0.1:" + activePort.ToString(Inv) + "/";
        }

        /// <summary>
        /// 判定指定请求路径在 Basalt 分离 `web-port` 模式下是否归属于 `surface="web"` 管理监听器（对应 `handler.py` `WEB_PATHS`）。
        /// </summary>
        internal static bool IsWebSurfacePath(string path)
        {
            if (String.IsNullOrEmpty(path)) return false;
            return path == "/pause" || path == "/wake" || path == "/v1/load" ||
                path == "/v1/unload" || path == "/api/salty/config";
        }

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

        private static string SanitizeDiagnostic(string raw, int maxChars)
        {
            if (String.IsNullOrWhiteSpace(raw)) return "";
            var sb = new StringBuilder(Math.Min(raw.Length, maxChars + 16));
            bool prevSpace = false;
            for (int i = 0; i < raw.Length; i++)
            {
                char c = raw[i];
                if (Char.IsControl(c) || Char.IsWhiteSpace(c))
                {
                    if (!prevSpace && sb.Length > 0) { sb.Append(' '); prevSpace = true; }
                    continue;
                }
                prevSpace = false;
                sb.Append(c);
                if (sb.Length >= maxChars)
                {
                    if (i + 1 < raw.Length) sb.Append('…');
                    break;
                }
            }
            return sb.ToString().Trim();
        }

        private static bool TryParseHttpStatus(string statusLine, out int statusCode)
        {
            statusCode = 0;
            if (String.IsNullOrEmpty(statusLine) || statusLine.Length < 12) return false;
            if (!statusLine.StartsWith("HTTP/1.0 ", StringComparison.Ordinal) &&
                !statusLine.StartsWith("HTTP/1.1 ", StringComparison.Ordinal))
                return false;
            if (statusLine.Length > 12 && statusLine[12] != ' ') return false;
            return Int32.TryParse(statusLine.Substring(9, 3), NumberStyles.None, Inv, out statusCode) &&
                statusCode >= 100 && statusCode <= 599;
        }

        private static string ExtractJsonErrorMessage(byte[] bodyBytes)
        {
            try
            {
                string text = Utf8.GetString(bodyBytes);
                var doc = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(text);
                if (doc == null) return "";
                object errObj = Value(doc, "error");
                var errDict = errObj as Dictionary<string, object>;
                string msg = errDict != null
                    ? (Value(errDict, "message") as string ?? Value(errDict, "reason") as string)
                    : (errObj as string ?? Value(doc, "message") as string);
                return SanitizeDiagnostic(msg, 140);
            }
            catch (Exception)
            {
                return "";
            }
        }

        private static string FormatHttpErrorMessage(int statusCode, string serverMsg)
        {
            string prefix;
            switch (statusCode)
            {
                case 401:
                case 403:
                    prefix = I18n.T("本地服务鉴权未通过", "Local service authentication failed");
                    break;
                case 409:
                    prefix = I18n.T("服务当前状态冲突", "Service state conflict");
                    break;
                case 429:
                    prefix = I18n.T("服务请求队列已满", "Service request queue is full");
                    break;
                case 503:
                    prefix = I18n.T("服务暂未就绪或资源不足", "Service not ready or insufficient resources");
                    break;
                default:
                    prefix = I18n.IsEnglish
                        ? "Local service rejected action (HTTP " + statusCode.ToString(Inv) + ")"
                        : "本地服务拒绝操作（HTTP " + statusCode.ToString(Inv) + "）";
                    break;
            }
            string sep = I18n.IsEnglish ? ": " : "：";
            return String.IsNullOrEmpty(serverMsg) ? prefix : prefix + sep + serverMsg;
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
                    if (c < 0) throw new EndOfStreamException(I18n.T("响应头提前结束", "Truncated HTTP response header"));
                    if (head.Length >= 16384)
                        throw new InvalidDataException(I18n.T("响应头异常", "Malformed HTTP response header"));
                    head.WriteByte((byte)c);
                    tail = (tail << 8) | c;
                } while (tail != 0x0d0a0d0a);
                header = Encoding.ASCII.GetString(head.ToArray());
            }
            string[] lines = header.Split(new[] {"\r\n"}, StringSplitOptions.None);
            int statusCode;
            if (!TryParseHttpStatus(lines[0], out statusCode))
                throw new InvalidDataException(I18n.T("响应状态行异常", "Malformed HTTP status line"));
            if (statusCode >= 300 && statusCode < 400)
                throw new InvalidDataException(I18n.T("拒绝重定向响应", "HTTP redirect response rejected"));
            int length = -1;
            bool chunked = false;
            foreach (string line in lines)
            {
                if (line.StartsWith("Transfer-Encoding:", StringComparison.OrdinalIgnoreCase))
                    chunked = true;
                if (line.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                {
                    if (length != -1 || !int.TryParse(line.Substring(15).Trim(), NumberStyles.None, Inv, out length))
                        throw new InvalidDataException(I18n.T("响应长度异常", "Invalid HTTP Content-Length"));
                }
            }
            if (statusCode != 200)
            {
                string detail = "";
                if (!chunked && length > 0 && length <= 65536)
                {
                    byte[] errBuf = new byte[length];
                    int readTotal = 0;
                    while (readTotal < length)
                    {
                        int n = stream.Read(errBuf, readTotal, length - readTotal);
                        if (n <= 0) break;
                        readTotal += n;
                    }
                    if (readTotal == length) detail = ExtractJsonErrorMessage(errBuf);
                }
                throw new BasaltApiException(statusCode, detail, FormatHttpErrorMessage(statusCode, detail));
            }
            if (chunked) throw new InvalidDataException(I18n.T("响应分帧异常", "Chunked transfer encoding not supported"));
            if (length <= 0 || length > 1048576)
                throw new InvalidDataException(I18n.T("响应过大或为空", "HTTP response is empty or oversized"));
            byte[] buffer = new byte[length];
            for (int at = 0; at < length;)
            {
                int n = stream.Read(buffer, at, length - at);
                if (n == 0) throw new EndOfStreamException();
                at += n;
            }
            var result = new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(Utf8.GetString(buffer));
            if (result == null) throw new InvalidDataException(I18n.T("空响应", "Empty JSON response"));
            return result;
        }

        internal static Dictionary<string, object> SendVerifiedLoopbackRequest(
            int targetPort,
            string path,
            string body,
            string expectedInstance,
            Func<TcpClient, int, string> verifyPeer,
            Func<string> resolveApiKey,
            out string stamp)
        {
            bool post = body != null;
            using (var client = new TcpClient(AddressFamily.InterNetwork))
            {
                client.SendTimeout = 2500;
                client.ReceiveTimeout = post ? 180000 : 3200;
                client.NoDelay = true;
                // 未连接是唯一的离线信号。其他错误不能被误判为需要再启动引擎。
                try { client.Connect(IPAddress.Loopback, targetPort); }
                catch (SocketException ex)
                {
                    if (post || targetPort != Paths.Port || ex.SocketErrorCode != SocketError.ConnectionRefused) throw;
                    stamp = ""; return null;
                }
                stamp = verifyPeer(client, targetPort);
                if (post && (String.IsNullOrEmpty(expectedInstance) ||
                    !expectedInstance.StartsWith(stamp + "-", StringComparison.Ordinal)))
                    throw new InvalidOperationException(I18n.T("服务已更换", "Service instance changed"));
                string apiKey = resolveApiKey != null ? SanitizeHeaderToken(resolveApiKey()) : "";
                string authHeader = String.IsNullOrEmpty(apiKey) ? "" : "Authorization: Bearer " + apiKey + "\r\n";
                string request = (post ? "POST " : "GET ") + path + " HTTP/1.0\r\nHost: 127.0.0.1:" +
                    targetPort.ToString(Inv) + "\r\n" +
                    "Connection: close\r\nAccept: application/json\r\n" + authHeader +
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

        private string EnsurePrimaryStamp(string expected)
        {
            string fromExpected = Peer.ExtractProcessStamp(expected);
            if (!String.IsNullOrEmpty(fromExpected)) return fromExpected;
            if (!String.IsNullOrEmpty(peer.CachedStamp)) return peer.CachedStamp;
            using (var probe = new TcpClient(AddressFamily.InterNetwork))
            {
                probe.SendTimeout = 2500;
                probe.ReceiveTimeout = 2500;
                probe.Connect(IPAddress.Loopback, Paths.Port);
                return peer.Verify(probe, Paths.Port);
            }
        }

        private Dictionary<string,object> Call(string path, string body, string expected, out string stamp)
        {
            int targetPort = Paths.Port;
            string requiredStamp = null;
            if (IsWebSurfacePath(path))
            {
                requiredStamp = EnsurePrimaryStamp(expected);
                targetPort = peer.ResolveActiveWebPort(requiredStamp, TryReadConfiguredWebPort(Paths.Config));
            }
            return SendVerifiedLoopbackRequest(
                targetPort,
                path,
                body,
                expected,
                (c, port) => peer.Verify(c, port, requiredStamp),
                () => peer.ResolveApiKey(Paths.Home),
                out stamp);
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

        private static bool IsSafeEffortToken(string token)
        {
            if (String.IsNullOrWhiteSpace(token) || token.Length > 32) return false;
            for (int i = 0; i < token.Length; i++)
            {
                char c = token[i];
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                      (c >= '0' && c <= '9') || c == '-' || c == '_'))
                    return false;
            }
            return true;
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
                throw new InvalidDataException(I18n.T("无效的模型记录", "Invalid model entry in status payload"));
            var modes = Value(Block(row,"architecture"),"input_modalities") as System.Collections.IList;
            long context = Number(row,"context_length");
            if (context<=0) context = Number(Block(row,"meta"),"n_ctx");
            string failure = Value(stateBlock, "error") as string;
            if (String.IsNullOrWhiteSpace(failure) && failures != null)
                failures.TryGetValue(id, out failure);

            var reasoningBlock = Block(row, "reasoning");
            var rawEfforts = Value(reasoningBlock, "supported_efforts") as System.Collections.IList;
            var efforts = new List<string>();
            if (rawEfforts != null)
            {
                foreach (object item in rawEfforts)
                {
                    string s = item as string;
                    if (IsSafeEffortToken(s) && !efforts.Contains(s))
                        efforts.Add(s);
                }
            }
            string defEffort = Value(reasoningBlock, "default_effort") as string;
            if (!IsSafeEffortToken(defEffort) || (efforts.Count > 0 && !efforts.Contains(defEffort)))
                defEffort = null;

            return new ModelOption(id, state, created, Math.Max(0,context),
                modes != null && modes.Contains("image"),
                modes != null && modes.Contains("video"),
                String.IsNullOrWhiteSpace(failure) ? null : failure.Trim(),
                efforts.ToArray(),
                defEffort);
        }

        // 监听先于首个模型注册。这一阶段没有服务快照，只有模型目录和注册进度。
        private static bool CatalogOnly(Dictionary<string,object> info)
        {
            return Value(info,"service") as string == "basalt" && !info.ContainsKey("started") &&
                !info.ContainsKey("loaded") && !info.ContainsKey("activity") && Value(info,"models") is IList;
        }

        internal static Snapshot Parse(Dictionary<string,object> info, string stamp)
        {
            var startup = Block(info, "startup");
            if (CatalogOnly(info) && Value(startup,"state") as string == "starting" &&
                !String.IsNullOrWhiteSpace(stamp))
            {
                var rows = (IList)info["models"];
                if (rows.Count > 0)
                {
                    // 校验占位行，但不让尚未稳定的目录参与选模或暂停归属判断。
                    foreach (object row in rows) ParseModel(row, null);
                    return new Snapshot { Instance = stamp + "-starting", Starting = true,
                        EngineVersion = NormalizeVersion(Value(info, "engine") as string) };
                }
            }
            var activity = Block(info, "activity");
            var running = Block(info, "concurrency");
            var machine = Block(info, "machine");
            var gpu = Block(machine, "gpu");
            var ram = Block(machine, "ram");
            if ((string)Value(info, "service") != "basalt" || Number(info,"started") <= 0 ||
                !(Value(info, "loaded") is bool) ||
                (info.ContainsKey("loading") ? !(info["loading"] is bool) : !info.ContainsKey("models")) ||
                Value(activity, "in_flight") == null || String.IsNullOrWhiteSpace(stamp))
                throw new InvalidDataException(I18n.T("无法识别服务状态", "Unrecognized service status payload"));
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
                Temperature = Reading(gpu,"temp_c"),
                RamUsedGiB = Reading(ram, "used_gib"),
                RamTotalGiB = Reading(ram, "total_gib")
            };
            if (info.ContainsKey("models"))
            {
                var rows = Value(info,"models") as System.Collections.IList;
                if (rows==null) throw new InvalidDataException(I18n.T("模型列表无效", "Invalid models array in status payload"));
                var failures = ParseStartupFailures(startup);
                result.SetModels(stamp, rows.Cast<object>().Select(r => ParseModel(r, failures)).ToArray(),
                    info.ContainsKey("loaded_models"));
                result.Held |= rows.Cast<object>().Any(row=>Flag(row as Dictionary<string,object>,"asleep"));
            }
            return result;
        }

        private static bool IsNonFirstSplitShard(string fileName)
        {
            if (String.IsNullOrEmpty(fileName) || !fileName.EndsWith(".basalt", StringComparison.OrdinalIgnoreCase))
                return false;
            int stemLen = fileName.Length - 7;
            if (stemLen < 4 || fileName[stemLen - 3] != '-') return false;
            char d1 = fileName[stemLen - 2], d2 = fileName[stemLen - 1];
            if (d1 < '0' || d1 > '9' || d2 < '0' || d2 > '9') return false;
            return !(d1 == '0' && d2 == '1');
        }

        /// <summary>
        /// 扫描配置文件所涉模型目录（及默认 `models` 目录）下尚未写入 `models` 列表的 `.basalt` 首卷权重文件名。
        /// </summary>
        internal static string[] ScanUnregisteredPacks(string configPath, Dictionary<string, object> parsedConfig = null)
        {
            try
            {
                if (String.IsNullOrWhiteSpace(configPath)) return new string[0];
                string fullConfig = Path.GetFullPath(configPath);
                string configDir = Path.GetDirectoryName(fullConfig) ?? "";
                if (parsedConfig == null && File.Exists(fullConfig))
                {
                    try { parsedConfig = ParseConfigFile(fullConfig); }
                    catch (Exception) { parsedConfig = null; }
                }

                var usedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var folders = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var entries = Value(parsedConfig, "models") as IList;
                if (entries != null)
                {
                    foreach (object item in entries)
                    {
                        var row = item as Dictionary<string, object>;
                        string modelRel = Value(row, "model") as string;
                        if (String.IsNullOrWhiteSpace(modelRel)) continue;
                        string expanded = modelRel.Trim();
                        if (expanded.StartsWith("~/", StringComparison.Ordinal) ||
                            expanded.StartsWith("~\\", StringComparison.Ordinal))
                        {
                            string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                            if (!String.IsNullOrEmpty(profile))
                                expanded = Path.Combine(profile, expanded.Substring(2));
                        }
                        string abs = Path.GetFullPath(Path.IsPathRooted(expanded)
                            ? expanded : Path.Combine(configDir, expanded));
                        usedPaths.Add(abs);
                        string parent = Path.GetDirectoryName(abs);
                        if (!String.IsNullOrEmpty(parent)) folders.Add(parent);
                    }
                }
                string defaultModelsDir = Path.Combine(configDir, "models");
                if (Directory.Exists(defaultModelsDir)) folders.Add(Path.GetFullPath(defaultModelsDir));

                var names = new List<string>();
                foreach (string folder in folders.OrderBy(f => f, StringComparer.OrdinalIgnoreCase))
                {
                    if (!Directory.Exists(folder)) continue;
                    if ((File.GetAttributes(folder) & FileAttributes.ReparsePoint) != 0) continue;
                    foreach (string file in Directory.GetFiles(folder, "*.basalt", SearchOption.TopDirectoryOnly))
                    {
                        string fullFile = Path.GetFullPath(file);
                        if (usedPaths.Contains(fullFile)) continue;
                        string name = Path.GetFileName(fullFile);
                        if (IsNonFirstSplitShard(name)) continue;
                        if (!names.Contains(name, StringComparer.OrdinalIgnoreCase))
                            names.Add(name);
                    }
                }
                names.Sort(StringComparer.OrdinalIgnoreCase);
                return names.Count <= 20 ? names.ToArray() : names.Take(20).ToArray();
            }
            catch (Exception)
            {
                return new string[0];
            }
        }

        private static void WriteCanonicalJson(object node, StringBuilder sb)
        {
            if (node == null) { sb.Append("null"); return; }
            var dict = node as Dictionary<string, object>;
            if (dict != null)
            {
                sb.Append('{');
                bool first = true;
                foreach (var kv in dict.OrderBy(k => k.Key, StringComparer.Ordinal))
                {
                    if (!first) sb.Append(',');
                    first = false;
                    sb.Append(new JavaScriptSerializer().Serialize(kv.Key));
                    sb.Append(':');
                    WriteCanonicalJson(kv.Value, sb);
                }
                sb.Append('}');
                return;
            }
            var list = node as IList;
            if (list != null)
            {
                sb.Append('[');
                for (int i = 0; i < list.Count; i++)
                {
                    if (i > 0) sb.Append(',');
                    WriteCanonicalJson(list[i], sb);
                }
                sb.Append(']');
                return;
            }
            sb.Append(new JavaScriptSerializer().Serialize(node));
        }

        internal static string ComputeConfigDigest(Dictionary<string, object> cfg)
        {
            if (cfg == null) return "";
            var sb = new StringBuilder(512);
            WriteCanonicalJson(cfg, sb);
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(Encoding.UTF8.GetBytes(sb.ToString()));
                var hex = new StringBuilder(64);
                for (int i = 0; i < hash.Length; i++) hex.Append(hash[i].ToString("x2", Inv));
                return hex.ToString();
            }
        }

        private void AttachConfigAndPackObservation(Snapshot result, string instanceKey)
        {
            long cfgTicks = 0, cfgLen = -1, dirTicks = 0;
            try
            {
                if (File.Exists(Paths.Config))
                {
                    var fi = new FileInfo(Paths.Config);
                    cfgTicks = fi.LastWriteTimeUtc.Ticks;
                    cfgLen = fi.Length;
                }
                string modelsDir = Path.Combine(Paths.Root, "models");
                if (Directory.Exists(modelsDir))
                    dirTicks = Directory.GetLastWriteTimeUtc(modelsDir).Ticks;
            }
            catch (Exception) { }

            string key = instanceKey ?? "";
            lock (configWatchLock)
            {
                if (watchedStamp == key && watchedConfigTicks == cfgTicks &&
                    watchedConfigLength == cfgLen && watchedModelsDirTicks == dirTicks)
                {
                    result.ConfigChanged = key.Length > 0 && cachedConfigChanged;
                    result.UnregisteredPacks = cachedUnregisteredPacks;
                    return;
                }
            }

            bool changed = false;
            string[] packs = null;
            bool saltyResolved = false;

            if (key.Length > 0)
            {
                try
                {
                    string saltyStamp;
                    var salty = Call("/api/salty/config", null, null, out saltyStamp);
                    if (salty != null && salty.ContainsKey("config"))
                    {
                        changed = salty.ContainsKey("config_on_disk") && salty["config_on_disk"] != null;
                        var rawPacks = Value(salty, "packs") as IList;
                        if (rawPacks != null)
                        {
                            var list = new List<string>();
                            foreach (object p in rawPacks)
                            {
                                string ps = p as string;
                                if (!String.IsNullOrWhiteSpace(ps))
                                {
                                    string fn = Path.GetFileName(ps.Trim());
                                    if (!String.IsNullOrEmpty(fn) && !list.Contains(fn, StringComparer.OrdinalIgnoreCase))
                                        list.Add(fn);
                                }
                            }
                            list.Sort(StringComparer.OrdinalIgnoreCase);
                            packs = list.ToArray();
                        }
                        saltyResolved = true;
                    }
                }
                catch (Exception) { }
            }

            Dictionary<string, object> localCfg = null;
            if (!saltyResolved || packs == null)
            {
                try { if (File.Exists(Paths.Config)) localCfg = ParseConfigFile(Paths.Config); }
                catch (Exception) { localCfg = null; }
            }
            if (packs == null) packs = ScanUnregisteredPacks(Paths.Config, localCfg);

            lock (configWatchLock)
            {
                string digest = localCfg != null ? ComputeConfigDigest(localCfg) : "";
                if (watchedStamp != key)
                {
                    watchedStamp = key;
                    baselineConfigDigest = digest;
                }
                if (!saltyResolved && key.Length > 0)
                {
                    if (String.IsNullOrEmpty(baselineConfigDigest) && !String.IsNullOrEmpty(digest))
                        baselineConfigDigest = digest;
                    changed = !String.IsNullOrEmpty(baselineConfigDigest) &&
                        !String.IsNullOrEmpty(digest) && baselineConfigDigest != digest;
                }
                watchedConfigTicks = cfgTicks;
                watchedConfigLength = cfgLen;
                watchedModelsDirTicks = dirTicks;
                cachedConfigChanged = key.Length > 0 && changed;
                cachedUnregisteredPacks = packs ?? new string[0];
                result.ConfigChanged = cachedConfigChanged;
                result.UnregisteredPacks = cachedUnregisteredPacks;
            }
        }

        private Snapshot ReadStatus(bool binding = false)
        {
            string stamp;
            var info = Call("/v1/status", null, null, out stamp);
            // 引擎分开采样服务和注册表。首个服务恰在两次采样之间注册时，只复核一次，仍须完整解析。
            if (binding && CatalogOnly(info) && Value(Block(info,"startup"),"state") as string == "ready")
                info = Call("/v1/status", null, null, out stamp);
            return info == null ? new Snapshot() : Parse(info, stamp);
        }

        /// <summary>查询本机 Basalt 状态。断开连接返回离线状态，身份不明或协议异常时拒绝操作。</summary>
        public Snapshot Read()
        {
            var snap = ReadStatus();
            if (!snap.Starting || snap.Started > 0)
                AttachConfigAndPackObservation(snap, snap.Online ? snap.Instance : "");
            return snap;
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
            if ((string)Value(r,"status") != "paused")
                throw new InvalidDataException(I18n.T("无法确认暂停", "Could not confirm service pause"));
            return (string)Value(r,"unload");
        }

        /// <summary>恢复已核验的本地暂停。该版本可能立即加载模型，等待完成后方可再次操作。</summary>
        public void Resume(Snapshot expected)
        {
            string stamp;
            var r = Call("/wake", "{}", expected.Instance, out stamp);
            if ((string)Value(r,"status") != "awake")
                throw new InvalidDataException(I18n.T("恢复尚未完成", "Service wakeup not yet completed"));
        }

        /// <summary>让引擎将已确认的模型加载到显存。目标必须在最新目录内，协议异常时不重复提交。</summary>
        public void Load(Snapshot expected, string id)
        {
            if (!expected.CanChoose(id))
                throw new InvalidOperationException(I18n.T("当前无法加载该模型", "Cannot load the selected model right now"));
            string stamp;
            var json = new JavaScriptSerializer().Serialize(new { model = id });
            var reply = Call("/v1/load", json, expected.Instance, out stamp);
            if ((string)Value(reply,"status")!="loaded" || (string)Value(reply,"model")!=id || !Flag(reply,"loaded"))
                throw new InvalidDataException(I18n.T("没有收到目标模型加载回执", "Did not receive model load acknowledgment"));
        }

        /// <summary>通过引擎卸载接口释放当前模型，保持后续请求可按需加载。</summary>
        public void Unload(Snapshot expected)
        {
            string stamp;
            if (String.IsNullOrEmpty(expected.Model))
                throw new InvalidDataException(I18n.T("缺少当前模型", "No active model specified for unload"));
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
                    throw new InvalidOperationException(I18n.T("服务已更换", "Service instance changed"));
                chain = peer.Lineage;
            }
            if (chain.Length == 0)
                throw new InvalidDataException(I18n.T("缺少已核验的服务进程链", "Missing verified service process lineage"));

            // 若调用方尚未预先排空，停止前先通过 /pause 拒绝新请求并优雅归还显存；仅对原本未暂停的服务在遇忙时 /wake 撤销。
            if (!expected.Paused || expected.Loaded)
            {
                bool wasUnpaused = !expected.Paused && !expected.Held;
                string unloadResult = Pause(expected);
                if (unloadResult != "unloaded" && unloadResult != "not loaded")
                {
                    if (wasUnpaused) Resume(expected);
                    throw unloadResult == "busy"
                        ? (Exception)new InvalidOperationException(I18n.T("当前有推理任务未排空，已取消停止",
                            "Active inference request in progress; stop cancelled"))
                        : new InvalidDataException(I18n.T("停止服务前未能确认显存卸载状态",
                            "Could not confirm VRAM unload before stopping service"));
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
            if (Read().Online)
                throw new IOException(I18n.T("本地服务端口未能及时释放", "Local service port was not released in time"));
            ReleaseInstaller.WaitBinariesUnlocked(Paths.Root, 6000);
        }

        internal sealed class EarlyExitException : IOException
        {
            internal EarlyExitException() : base(I18n.T("引擎在就绪前退出", "Engine exited before startup completed")) { }
        }

        // 同线程保持显卡锁。只在等待预算内发起探测，已返回的有效快照不因跨过截止点而丢弃。
        internal static void WaitForBinding(Func<bool> online, Func<int,bool> exited, int timeoutMs)
        {
            var elapsed = Stopwatch.StartNew();
            long remaining;
            while ((remaining = timeoutMs - elapsed.ElapsedMilliseconds) > 0)
            {
                if (exited((int)Math.Min(150, remaining))) throw new EarlyExitException();
                if (elapsed.ElapsedMilliseconds >= timeoutMs) break;
                try
                {
                    if (online()) return;
                }
                catch (EndOfStreamException)
                {
                    // 不把仍在运行的服务返回的损坏响应归为进程早退。
                    remaining = Math.Max(0, timeoutMs - elapsed.ElapsedMilliseconds);
                    if (exited((int)Math.Min(150, remaining))) throw new EarlyExitException();
                    throw;
                }
            }
            throw new TimeoutException(I18n.T("引擎未在时限内就绪", "Engine did not become ready in time"));
        }

        internal static bool BindingReady(Snapshot state, uint actualLauncher, uint expectedLauncher)
        {
            if (!state.Online) return false;
            if (actualLauncher != expectedLauncher)
                throw new InvalidDataException(I18n.T("监听进程与本次启动不符", "Unexpected engine launcher"));
            // 首个模型已有完整服务快照即可解除启动作业保护，其他模型注册期间界面仍限制操作。
            return state.Started > 0;
        }

        /// <summary>核对配置并返回已验证的服务快照。维护操作须新建进程，启动失败或超时会报告异常。</summary>
        /// <param name="requireNew">为真时拒绝复用其他程序在停服后启动的实例。</param>
        public Snapshot Start(bool requireNew = false)
        {
            var cfg = ParseConfigFile(Paths.Config);
            ValidateServerConfig(cfg);
            Snapshot state = ReadStatus();
            if (state.Online)
            {
                if (requireNew) throw new InvalidOperationException(I18n.T("已有其他服务启动，已取消本次启动",
                    "Another service is already running. Launch cancelled."));
                return state;
            }
            string managedKeyFile = Path.Combine(Paths.Home, "api-key.txt");
            string keyToken = ReadApiKeyFromFile(managedKeyFile, true);
            string args = "serve --config \"" + Paths.Config + "\" --lazy";
            if (!String.IsNullOrEmpty(keyToken))
                args += " --api-key-file \"" + managedKeyFile + "\"";
            Launch.UntilReady(Paths.Engine, args, Paths.Root, id => {
                state = ReadStatus(true);
                return BindingReady(state, peer.Launcher, id);
            }, 45000);
            return state;
        }
    }
}
