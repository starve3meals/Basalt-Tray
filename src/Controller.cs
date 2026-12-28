using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Web.Script.Serialization;

namespace BasaltTray
{
    /// <summary>
    /// 封装经安全校验后的本地运行路径与端口配置，支持预编译发布包在自定义安装目录开箱运行。
    /// </summary>
    internal sealed class PathSettings
    {
        internal string Root = Paths.DefaultRoot;
        internal int Port = Paths.DefaultPort;
        internal string Handoff = Paths.DefaultHandoff;
        internal string GpuLock = Paths.DefaultGpuLock;
        internal string Language = "";
    }

    // 基线与运行实例分离，私有配置、会话和提示词均不进入托盘。
    internal static class Paths
    {
        internal const string DefaultRoot = @"D:\Basalt";
        internal const int DefaultPort = 17891;
        internal const string DefaultHandoff = @"D:\ComfyUI-MCP\state\gpu-reservation.json";
        internal const string DefaultGpuLock = @"Local\ComfyUI_MCP_31bb_gpu";

        internal static readonly string Home = Path.Combine(Environment.GetFolderPath(
            Environment.SpecialFolder.LocalApplicationData), "BasaltTray");
        internal static readonly string Root;
        internal static readonly string Engine;
        internal static readonly string VisionEngine;
        internal static readonly string Config;
        internal static readonly int Port;
        internal static readonly string BaseUrl;
        internal static readonly string Handoff;
        internal static readonly string GpuLock;
        internal static readonly string ConfiguredLanguage;

        static Paths()
        {
            string jsonText = null;
            try
            {
                string cfgFile = Path.Combine(Home, "paths.json");
                if (File.Exists(cfgFile))
                {
                    var fi = new FileInfo(cfgFile);
                    if (fi.Length > 0 && fi.Length <= 65536 && (fi.Attributes & FileAttributes.ReparsePoint) == 0)
                        jsonText = File.ReadAllText(cfgFile, System.Text.Encoding.UTF8);
                }
            }
            catch (Exception) { }

            PathSettings resolved = ParsePathSettings(jsonText, name => Environment.GetEnvironmentVariable(name));
            Root = resolved.Root;
            Engine = Path.Combine(Root, @"bin\basalt.exe");
            VisionEngine = Path.Combine(Root, @"bin\basalt-vision.exe");
            Config = Path.Combine(Root, "basalt_config.json");
            Port = resolved.Port;
            BaseUrl = "http://127.0.0.1:" + Port.ToString(CultureInfo.InvariantCulture) + "/";
            Handoff = resolved.Handoff;
            GpuLock = resolved.GpuLock;
            ConfiguredLanguage = resolved.Language;
        }

        /// <summary>
        /// 校验候选路径是否为合法的本机盘符绝对路径（拒绝 UNC 网络路径、相对路径、控制字符与已存在的重解析点）。
        /// </summary>
        internal static bool TryNormalizeLocalPath(string raw, out string normalized)
        {
            normalized = null;
            if (String.IsNullOrWhiteSpace(raw)) return false;
            string trimmed = raw.Trim();
            if (trimmed.Length < 3 || trimmed.Length > 248) return false;
            for (int i = 0; i < trimmed.Length; i++)
                if (Char.IsControl(trimmed[i])) return false;
            if (trimmed.StartsWith(@"\\", StringComparison.Ordinal) ||
                trimmed.StartsWith("//", StringComparison.Ordinal))
                return false;
            char drive = trimmed[0];
            bool isDrive = ((drive >= 'A' && drive <= 'Z') || (drive >= 'a' && drive <= 'z')) &&
                trimmed[1] == ':' && (trimmed[2] == '\\' || trimmed[2] == '/');
            if (!isDrive) return false;
            try
            {
                string full = Path.GetFullPath(trimmed);
                if (full.StartsWith(@"\\", StringComparison.Ordinal)) return false;
                if (full.Length > 3) full = full.TrimEnd('\\', '/');
                if (Directory.Exists(full) || File.Exists(full))
                {
                    if ((File.GetAttributes(full) & FileAttributes.ReparsePoint) != 0)
                        return false;
                }
                normalized = full;
                return true;
            }
            catch (Exception)
            {
                return false;
            }
        }

        internal static bool IsValidLocalMutexName(string raw)
        {
            if (String.IsNullOrWhiteSpace(raw)) return false;
            string s = raw.Trim();
            if (!s.StartsWith(@"Local\", StringComparison.Ordinal) || s.Length <= 6 || s.Length > 128)
                return false;
            for (int i = 6; i < s.Length; i++)
            {
                char c = s[i];
                if (Char.IsControl(c) || c == '\\' || c == '/') return false;
            }
            return true;
        }

        /// <summary>
        /// 按 `paths.json` ＞ 环境变量 ＞ 默认值优先级解析运行路径配置；非法字段自动安全回退默认值。
        /// </summary>
        internal static PathSettings ParsePathSettings(string jsonText, Func<string, string> envGetter)
        {
            var settings = new PathSettings();
            string envRoot = envGetter != null ? envGetter("BASALT_ROOT") : null;
            string envPort = envGetter != null ? envGetter("BASALT_PORT") : null;
            string envHandoff = envGetter != null ? envGetter("COMFYUI_MCP_HANDOFF") : null;
            string envLock = envGetter != null ? envGetter("COMFYUI_MCP_LOCK") : null;

            string norm;
            if (TryNormalizeLocalPath(envRoot, out norm)) settings.Root = norm;
            int parsedPort;
            if (!String.IsNullOrWhiteSpace(envPort) &&
                Int32.TryParse(envPort.Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out parsedPort) &&
                parsedPort > 0 && parsedPort <= 65535)
                settings.Port = parsedPort;
            if (TryNormalizeLocalPath(envHandoff, out norm)) settings.Handoff = norm;
            if (IsValidLocalMutexName(envLock)) settings.GpuLock = envLock.Trim();

            if (!String.IsNullOrWhiteSpace(jsonText))
            {
                try
                {
                    var doc = Basalt.ParseConfigText(jsonText);
                    object rootVal;
                    if (doc.TryGetValue("basaltRoot", out rootVal) && TryNormalizeLocalPath(rootVal as string, out norm))
                        settings.Root = norm;
                    object portVal;
                    if (doc.TryGetValue("port", out portVal) && !(portVal is bool) && portVal != null)
                    {
                        int p = Convert.ToInt32(portVal, CultureInfo.InvariantCulture);
                        if (p > 0 && p <= 65535) settings.Port = p;
                    }
                    object handoffVal;
                    if (doc.TryGetValue("handoffPath", out handoffVal) && TryNormalizeLocalPath(handoffVal as string, out norm))
                        settings.Handoff = norm;
                    object lockVal;
                    if (doc.TryGetValue("gpuLockName", out lockVal) && IsValidLocalMutexName(lockVal as string))
                        settings.GpuLock = (lockVal as string).Trim();
                    object langVal;
                    UiLanguage parsedLang;
                    if (doc.TryGetValue("language", out langVal) && LanguageTag.TryParse(langVal as string, out parsedLang))
                        settings.Language = LanguageTag.Code(parsedLang);
                }
                catch (Exception) { }
            }
            return settings;
        }
    }

    internal enum Mode
    {
        Offline, Starting, Cold, Ready, Busy, Draining, Paused, Handoff, External, Fault
    }

    internal enum ActionKind
    {
        None, Start, Pause, Resume, Finish, SelectModel, Stop, Restart, ApplyUpdate, RollbackUpdate
    }

    internal enum ResumeRisk { None, LowMemory, UnknownMemory, UnknownRelease, ExternalOwner }

    // 数据来自同一次 /v1/status。显存按整卡 MiB 显示，不能当作本程序可回收量。
    internal sealed partial class Snapshot
    {
        internal string Instance = "", Model = "", EngineVersion = "", VisionWarning = "";
        internal bool Loaded, Paused, Busy, Loading, Held, Starting;
        internal long Last, Started, Requests, InFlight;
        internal double Used = Double.NaN, Total, Temperature;
        internal bool HasMemory { get { return Total > 0 && !Double.IsInfinity(Total) && Used >= 0 && Used <= Total; } }
        internal bool Online { get { return Instance.Length > 0; } }
        internal bool Active { get { return Busy || Loading || Held || Starting; } }
    }

    internal sealed class View
    {
        internal Mode Mode;
        internal ActionKind Action;
        internal Snapshot Data;
        internal string Detail;
        internal string Target;
        internal Claim Receipt;
        internal bool Confirmed { get; private set; }

        // 只使用本次暂停的进程计量。多模型唤醒仅回到待命，不能用上一个驻留模型推算首选。
        internal long ReleasedMiB
        {
            get
            {
                if (Receipt == null || !(Receipt.After >= 0 && Receipt.Before > Receipt.After)) return 0;
                return Receipt.Before.Value - Receipt.After.Value;
            }
        }
        internal ResumeRisk Risk
        {
            get
            {
                if (Action != ActionKind.Resume) return ResumeRisk.None;
                if (Mode == Mode.External) return ResumeRisk.ExternalOwner;
                if (Data.Multiple) return ResumeRisk.None;
                if (!Data.HasMemory) return ResumeRisk.UnknownMemory;
                if (ReleasedMiB == 0) return ResumeRisk.UnknownRelease;
                return Data.Total - Data.Used < ReleasedMiB ? ResumeRisk.LowMemory : ResumeRisk.None;
            }
        }

        /// <summary>指示当前视图下托盘是否允许停止或重启本地服务（排除忙碌推理、加载、启动、ComfyUI 交接及协议异常状态）。</summary>
        internal bool CanManageService
        {
            get
            {
                return Data.Online && !Data.Busy && !Data.Loading && !Data.Starting &&
                    (Mode == Mode.Cold || Mode == Mode.Ready || Mode == Mode.Paused || Mode == Mode.External);
            }
        }

        /// <summary>指示当前视图下是否允许进入停机升级切换阶段（离线、待命、空闲就绪或本机已暂停均可，排除忙碌、交接与外部暂停）。</summary>
        internal bool CanApplyUpdate
        {
            get
            {
                return Mode == Mode.Offline || (CanManageService && Mode != Mode.External);
            }
        }

        internal bool SamePause(View other)
        {
            if (Action != ActionKind.Resume || other == null || other.Action != ActionKind.Resume)
                return false;
            if (Mode == Mode.External || other.Mode == Mode.External)
            {
                return Mode == Mode.External && other.Mode == Mode.External &&
                    Receipt == null && other.Receipt == null &&
                    Data.Instance == other.Data.Instance && Data.Model == other.Data.Model &&
                    Data.Multiple == other.Data.Multiple && Data.Paused == other.Data.Paused &&
                    Data.Held == other.Data.Held && Data.Loaded == other.Data.Loaded &&
                    Data.Last == other.Data.Last && Data.Requests == other.Data.Requests;
            }
            return Receipt != null && other.Receipt != null && Data.Instance == other.Data.Instance &&
                Data.Model == other.Data.Model && Data.Multiple == other.Data.Multiple &&
                Receipt.Since == other.Receipt.Since && Receipt.Run == other.Receipt.Run &&
                Receipt.Last == other.Receipt.Last && Receipt.Requests == other.Receipt.Requests &&
                Receipt.Before == other.Receipt.Before && Receipt.After == other.Receipt.After;
        }

        // 确认只随这次点击进入串行队列，轮询快照和磁盘回执都不保存授权。
        internal View ConfirmResume()
        {
            var intent = (View)MemberwiseClone();
            intent.Confirmed = true;
            return intent;
        }

        internal View Choose(string id)
        {
            return new View(Mode,ActionKind.SelectModel,Data,Detail) { Target=id };
        }

        /// <summary>基于当前已核验快照派生指定维护动作（停止、重启或应用更新）的串行意图。</summary>
        internal View WithAction(ActionKind nextAction, string target = null)
        {
            return new View(Mode, nextAction, Data, Detail) { Receipt = Receipt, Target = target };
        }

        internal View(Mode mode, ActionKind action, Snapshot data, string detail)
        {
            Mode = mode; Action = action; Data = data ?? new Snapshot(); Detail = detail;
        }
        internal static View Error(string detail)
        {
            return new View(Mode.Fault, ActionKind.None, null, detail);
        }
    }

    // 本机暂停凭据仅在引擎明确确认托盘发出的暂停后写入。
    internal sealed class Claim
    {
        public string Instance { get; set; } // 进程、创建时刻及服务器启动时间组成的本地标识
        public long Since { get; set; }      // 进入暂停的 UTC 秒
        public bool Pending { get; set; }    // 仅引擎返回 busy 时为真，与显存计量相互独立
        public string Model { get; set; }    // 发起暂停时的模型别名
        public string Run { get; set; }      // 未决暂停只归属于原托盘进程
        public long Admitted { get; set; }   // 暂停前已接收的推理数
        public long Requests { get; set; }  // 暂停完成时的请求数，用于发现外部恢复
        public long Last { get; set; }      // 最后活动的 UTC 秒
        public int Attempts { get; set; }   // 本轮未排空次数，不计任务执行时长
        public long CheckAt { get; set; }   // 最早确认显存的 UTC 秒
        public long? Before { get; set; }   // 暂停前推理进程专用显存，MiB，取不到则为空
        public long? After { get; set; }    // 卸载后进程专用显存，MiB，取不到则为空
    }

    internal sealed partial class LocalStore
    {
        internal static readonly int[] Choices = {5, 15, 30, 60, 0};
        private readonly string directory;
        // 含最多 512 字符的单个模型别名，给 JSON 转义和时间、显存等字段留足空间。
        private const int MaxOwnerBytes = 8192;
        private string OwnerPath { get { return Path.Combine(directory, "pause.json"); } }
        private string IdlePath { get { return Path.Combine(directory, "idle-minutes.txt"); } }
        private string LanguagePath { get { return Path.Combine(directory, "language.txt"); } }

        internal LocalStore(string path) { directory = path; }
        internal string DirectoryPath { get { return directory; } }

        /// <summary>读取用户手动保存的界面语言偏好；未设置或无效时返回空。</summary>
        internal UiLanguage? SavedLanguage
        {
            get
            {
                string raw = LanguageTag.TryReadFile(LanguagePath);
                UiLanguage lang;
                return LanguageTag.TryParse(raw, out lang) ? (UiLanguage?)lang : null;
            }
        }

        /// <summary>原子持久化用户选择的界面语言偏好。</summary>
        internal void SaveLanguage(UiLanguage language)
        {
            Save(LanguagePath, LanguageTag.Code(language));
        }

        internal int Minutes
        {
            get
            {
                int n;
                return File.Exists(IdlePath) && int.TryParse(File.ReadAllText(IdlePath), out n)
                    && Array.IndexOf(Choices, n) >= 0 ? n : 30;
            }
            set
            {
                if (Array.IndexOf(Choices, value) < 0) throw new ArgumentOutOfRangeException("value");
                Save(IdlePath, value.ToString(CultureInfo.InvariantCulture));
            }
        }

        internal Claim Owner
        {
            get
            {
                if (!File.Exists(OwnerPath)) return null;
                if (new FileInfo(OwnerPath).Length > MaxOwnerBytes)
                    throw new InvalidDataException(I18n.T("暂停标记异常", "Corrupted local pause receipt"));
                var result = new JavaScriptSerializer().Deserialize<Claim>(File.ReadAllText(OwnerPath));
                if (result == null || String.IsNullOrWhiteSpace(result.Instance) || result.Since <= 0)
                    throw new InvalidDataException(I18n.T("暂停标记不完整", "Incomplete local pause receipt"));
                return result;
            }
            set
            {
                if (value == null)
                {
                    if (File.Exists(OwnerPath)) File.Delete(OwnerPath);
                }
                else
                {
                    string record = new JavaScriptSerializer().Serialize(value);
                    if (System.Text.Encoding.UTF8.GetByteCount(record) > MaxOwnerBytes)
                        throw new InvalidDataException(I18n.T("暂停标记过长", "Local pause receipt exceeds size limit"));
                    Save(OwnerPath, record);
                }
            }
        }

        internal void VerifyWritable()
        {
            Directory.CreateDirectory(directory);
            using (var file = new FileStream(Path.Combine(directory,Guid.NewGuid().ToString("N") + ".tmp"),
                FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.DeleteOnClose))
                file.Flush(true);
        }

        private void Save(string p, string text)
        {
            Directory.CreateDirectory(directory);
            string t = p + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                using (var file = new FileStream(t, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                using (var writer = new StreamWriter(file))
                {
                    writer.Write(text); writer.Flush(); file.Flush(true);
                }
                if (File.Exists(p)) File.Replace(t, p, null);
                else File.Move(t, p);
            }
            finally { if (File.Exists(t)) File.Delete(t); }
        }
    }

    internal interface IService
    {
        Snapshot Read();
        string InstalledVersion();
        long? Dedicated(Snapshot expected);
        string Pause(Snapshot expected);
        void Resume(Snapshot expected);
        void Unload(Snapshot expected);
        void Load(Snapshot expected, string id);
        void Stop(Snapshot expected);
        Snapshot Start();
    }

    internal interface IGuard
    {
        IDisposable TryAcquire();
        bool Reserved { get; }
    }

    // 仅与已安装 MCP 共用它的短时互斥协议。绝不代写或删除它的恢复记录。
    internal sealed class GpuGuard : IGuard
    {
        private bool acquired;
        private sealed class Grip : IDisposable
        {
            private Mutex mutex;
            private readonly GpuGuard guard;
            internal Grip(Mutex handle, GpuGuard guard)
            {
                mutex = handle; this.guard = guard; guard.acquired = true;
            }
            /// <summary>在原调用线程上释放本次取得的互斥锁与系统句柄。</summary>
            public void Dispose()
            {
                if (mutex == null) return;
                try { mutex.ReleaseMutex(); }
                finally { guard.acquired = false; mutex.Dispose(); mutex = null; }
            }
        }

        /// <summary>若本机 MCP 正在运行或留有交接记录则为真。无法核实文件时抛出访问错误。</summary>
        public bool Reserved
        {
            get
            {
                // 轮询只打开已有句柄。MCP 使用零等待互斥锁，平时抢锁会让它误报显卡忙。
                Mutex existing;
                if (!acquired && Mutex.TryOpenExisting(Paths.GpuLock, out existing))
                {
                    existing.Dispose(); return true;
                }
                try { File.GetAttributes(Paths.Handoff); return true; }
                catch (FileNotFoundException) { return false; }
                catch (DirectoryNotFoundException) { return false; }
            }
        }

        /// <summary>零等待申请交接锁，冲突时返回空。调用者须在同一线程释放。</summary>
        public IDisposable TryAcquire()
        {
            var mutex = new Mutex(false, Paths.GpuLock);
            bool held = false;
            try
            {
                try { held = mutex.WaitOne(0); }
                catch (AbandonedMutexException) { held = true; }
                return held ? new Grip(mutex, this) : null;
            }
            finally { if (!held) mutex.Dispose(); }
        }
    }

    internal sealed class Controller
    {
        private readonly IService api;
        private readonly IGuard guard;
        private readonly LocalStore store;
        private readonly Func<long> seconds;
        private readonly string run = Guid.NewGuid().ToString("N");
        private long nextStart, nextAttempt;
        private string observed = "", observedModel = "", knownVersion = "";
        private long loadedSince;
        private bool initialized, wasShared;

        internal Controller(IService api, IGuard guard, LocalStore store, Func<long> seconds)
        {
            this.api = api; this.guard = guard; this.store = store; this.seconds = seconds;
        }

        private View Shared(Snapshot s)
        {
            AttachKnownVersion(s);
            return new View(Mode.Handoff, ActionKind.None, s,
                I18n.T("ComfyUI 正在接管显卡，等待交接完成", "GPU reserved by ComfyUI, waiting for handoff"));
        }

        private void AttachKnownVersion(Snapshot s)
        {
            if (s == null) return;
            if (!String.IsNullOrEmpty(s.EngineVersion))
            {
                knownVersion = s.EngineVersion;
                return;
            }
            string diskVersion = api.InstalledVersion();
            if (!String.IsNullOrEmpty(diskVersion)) knownVersion = diskVersion;
            s.EngineVersion = knownVersion;
        }

        private View State(Snapshot s, long now, Claim owner)
        {
            AttachKnownVersion(s);
            if (!s.Online)
                return now < nextStart
                    ? new View(Mode.Starting, ActionKind.None, s,
                        I18n.T("正在启动本地服务…", "Starting local service…"))
                    : new View(Mode.Offline, ActionKind.Start, s,
                        I18n.T("服务未运行，可手动启动", "Service is offline, click Start to launch"));
            nextStart = 0;
            if (s.Held || (s.Paused && owner == null))
            {
                bool canTakeOver = !s.Busy && !s.Loading && !s.Starting;
                return new View(Mode.External, canTakeOver ? ActionKind.Resume : ActionKind.None, s,
                    canTakeOver
                        ? I18n.T("由其他程序暂停，可手动确认恢复", "Paused externally, confirm to take over")
                        : I18n.T("外部程序正在操作模型，请稍候", "Another app is operating the model, please wait"));
            }
            if (s.Paused)
            {
                if (!s.Loaded && !s.Active)
                {
                    if (owner == null || owner.Pending || owner.CheckAt > 0)
                        return new View(Mode.Draining, ActionKind.None, s,
                            I18n.T("模型已卸载，正在确认释放量", "Model unloaded, verifying freed VRAM"));
                    var paused = new View(Mode.Paused, ActionKind.Resume, s,
                        I18n.T("模型已卸载", "Model unloaded")) { Receipt = owner };
                    if (paused.ReleasedMiB >= 1024)
                    {
                        string gib = (paused.ReleasedMiB / 1024.0).ToString("0.0", CultureInfo.InvariantCulture);
                        paused.Detail = I18n.IsEnglish
                            ? "Freed ~" + gib + " GiB of VRAM"
                            : "已释放约 " + gib + " GiB";
                    }
                    if (owner.After > 512)
                        paused.Detail = I18n.T("模型已卸载，仍占用部分显存", "Model unloaded, residual VRAM still in use");
                    return paused;
                }
                bool timeout = owner != null && owner.Attempts >= 5;
                return new View(Mode.Draining, timeout && !s.Active ? ActionKind.Finish : ActionKind.None,
                    s, s.Active
                        ? I18n.T("等待当前任务完成后释放显存", "Waiting for active request before freeing VRAM")
                        : (timeout
                            ? I18n.T("仍有模型占用，请重试释放", "VRAM still held, click to retry release")
                            : I18n.T("正在卸载模型并释放显存", "Unloading model and freeing VRAM")));
            }
            if (s.Starting)
                return new View(Mode.Starting, ActionKind.None, s,
                    I18n.T("正在检查本地模型…", "Checking local models…"));
            if (s.Active)
                return new View(Mode.Busy, ActionKind.Pause, s,
                    s.Loading
                        ? I18n.T("正在加载模型，请稍候", "Loading model, please wait")
                        : I18n.T("正在推理，暂停会等待本轮完成", "Generating, pause will wait for current turn"));
            if (!s.Loaded)
                return new View(Mode.Cold, ActionKind.Pause, s,
                    I18n.T("模型未加载，下次请求时自动加载", "Standby · loads on next request"));
            int minutes = store.Minutes;
            long elapsed = Math.Max(0, now - LastEvent(s));
            string detail = I18n.T("模型已加载 · 不自动卸载", "Model resident · auto-unload off");
            if (minutes > 0)
            {
                long left = Math.Max(0, minutes * 60L - elapsed);
                long minsLeft = (left + 59) / 60;
                detail = left == 0
                    ? I18n.T("模型已就绪，等待空闲检查", "Model ready, awaiting idle check")
                    : (I18n.IsEnglish
                        ? "Auto-unloads in ~" + minsLeft.ToString(CultureInfo.InvariantCulture) + " min"
                        : "约 " + minsLeft.ToString(CultureInfo.InvariantCulture) + " 分钟后自动卸载");
            }
            return new View(Mode.Ready, ActionKind.Pause, s, detail);
        }

        /// <summary>
        /// 基于已有快照无网络 I/O 即时重算当前语言的视图文案，消除顶栏热切换语言后的旧语种残留。
        /// </summary>
        internal View RelocalizeView(View previous)
        {
            if (previous == null)
                return new View(Mode.Starting, ActionKind.None, null,
                    I18n.T("正在核对服务状态…", "Checking service status…"));
            if (previous.Mode == Mode.Fault)
                return View.Error(I18n.RelocalizeText(previous.Detail));
            if (previous.Mode == Mode.Handoff)
                return Shared(previous.Data);
            if (!previous.Data.Online && previous.Mode == Mode.Starting && String.IsNullOrEmpty(previous.Data.EngineVersion))
                return new View(Mode.Starting, ActionKind.None, previous.Data,
                    I18n.T("正在核对服务状态…", "Checking service status…"));
            Claim receipt = previous.Receipt;
            if (receipt == null && previous.Data.Paused && !previous.Data.Held)
            {
                try { receipt = store.Owner; }
                catch (Exception) { receipt = null; }
            }
            return State(previous.Data, seconds(), receipt);
        }

        private long LastEvent(Snapshot s)
        {
            return s.Last > 0 ? Math.Max(s.Last, loadedSince) : loadedSince;
        }

        private void Observe(Snapshot s, long now)
        {
            if (!s.Loaded || s.Paused || wasShared) { observed = ""; loadedSince = now; }
            else if (s.Instance != observed || s.Model != observedModel)
            {
                observed = s.Instance;
                observedModel = s.Model;
                // 首次接管运行中的服务时沿用最近一次推理时间。没有该字段则从本次发现开始计时。
                loadedSince = !initialized && s.Last > 0 && s.Last <= now ? s.Last : now;
            }
            if (s.Active) loadedSince = now;
            initialized = true;
        }

        private Claim Reconcile(Snapshot s, long now)
        {
            if (!s.Online || (s.Starting && s.Started == 0)) return null;
            var claim = store.Owner;
            if (claim == null) return null;
            // 已卸载的确认从收到响应时就生效，不能因等待显存刷新而重写活动基线。
            // busy 尚未排空，只允许当前进程跟踪原有请求，重启后保守地交回原程序。
            bool changed = s.Last != claim.Last || s.Requests != claim.Requests;
            bool draining = claim.Pending && claim.Run == run && claim.Admitted > 0 &&
                s.Last >= claim.Last && s.Requests >= claim.Requests &&
                // Basalt 的 requests 已包含当前运行中的那一条。只有原本排队的请求还可能增加总数。
                s.Requests - claim.Requests < claim.Admitted;
            if (claim.Instance != s.Instance || claim.Model != s.Model || !s.Paused || s.Held ||
                claim.Since > now + 60 || (claim.Pending && claim.Run != run) ||
                (!claim.Pending && (s.Loaded || s.Active)) || (changed && !draining))
            {
                store.Owner = null;
                return null;
            }
            if (claim.Pending && !s.Active && !s.Loaded)
            {
                claim.Pending = false; claim.Last = s.Last; claim.Requests = s.Requests;
                claim.CheckAt = now + 2;
                store.Owner = claim;
            }
            if (!claim.Pending && claim.CheckAt > 0 && now >= claim.CheckAt)
            {
                claim.After = api.Dedicated(s);
                if (claim.After > 512 && now - claim.CheckAt < 8) return claim;
                claim.CheckAt = 0;
                store.Owner = claim;
            }
            return claim;
        }

        // 引擎只上报驻留信息。锁内复查沿用本轮同一实例已核实的首选，
        // 否则在换模导致操作提前返回时，界面会把缺失的本地信息当成没有首选。
        private Snapshot Recheck(Snapshot first)
        {
            var next = api.Read();
            if (next.Instance == first.Instance) next.Selected = first.Selected;
            return next;
        }

        private static bool SameChoice(Snapshot prev, Snapshot now, string target)
        {
            return prev.Instance==now.Instance && prev.Model==now.Model && prev.Loaded==now.Loaded &&
                prev.Last==now.Last && prev.Requests==now.Requests &&
                prev.CanChoose(target) && now.CanChoose(target);
        }

        private View SelectModel(View clicked, Snapshot first, View current)
        {
            string target = clicked.Target;
            if (!SameChoice(clicked.Data,first,target)) return current;
            using (var held = guard.TryAcquire())
            {
                if (held==null || guard.Reserved) { wasShared=true; return Shared(first); }
                var fresh=Recheck(first);
                if (guard.Reserved) return Shared(fresh);
                if (!SameChoice(first,fresh,target))
                    return State(fresh,seconds(),Reconcile(fresh,seconds()));
                // 只显式加载目标，不先卸载旧模型。最终排队和显存置换由 Basalt 的路由器统一完成。
                if (!fresh.Loaded || fresh.Model!=target)
                {
                    store.VerifyWritable();
                    api.Load(fresh,target);
                }
                var after=Recheck(first);
                if (guard.Reserved) return Shared(after);
                if (after.Instance!=fresh.Instance || after.Paused || after.Held || after.Loading ||
                    after.Starting || !after.Loaded || after.Model!=target || after.Find(target)==null ||
                    after.Find(target).State!="loaded")
                {
                    // 最终核验前可能又有请求换入其他模型。保留真实状态和控制入口，不能据此提交首选。
                    if (after.Instance!=fresh.Instance || after.Active || after.Paused)
                        return State(after,seconds(),null);
                    return View.Error(I18n.T("未确认目标模型就绪，已保留原来的选择",
                        "Target model readiness not confirmed; kept previous selection"));
                }
                store.SyncModels(after,target);
                long now = seconds();
                Observe(after,now);
                loadedSince=now;
                return State(after,now,null);
            }
        }

        // 停服前统一在控制器锁内排空显存：仅对本次停服新发起的暂停在遇忙时执行唤醒回滚或凭据兜底，绝不越权唤醒或认领既有外部暂停。
        private Snapshot DrainBeforeStop(Snapshot fresh)
        {
            if (fresh.Paused && !fresh.Loaded && !fresh.Busy && !fresh.Loading && !fresh.Held) return fresh;
            bool wasUnpaused = !fresh.Paused && !fresh.Held;
            store.VerifyWritable();
            string res = api.Pause(fresh);
            if (res == "unloaded" || res == "not loaded")
            {
                var paused = Recheck(fresh);
                if (!paused.Online) return paused;
                if (paused.Instance != fresh.Instance || !paused.Paused || paused.Loaded ||
                    paused.Busy || paused.Loading || paused.Starting || (!fresh.Held && paused.Held))
                    throw new InvalidOperationException(I18n.T("停服排空期间服务状态发生变化，已取消停止",
                        "Service state changed while draining; stop cancelled"));
                return paused;
            }
            if (wasUnpaused)
            {
                try
                {
                    api.Resume(fresh);
                }
                catch (Exception)
                {
                    try
                    {
                        var fallback = Recheck(fresh);
                        if (fallback.Online && fallback.Instance == fresh.Instance && fallback.Paused && !fallback.Held)
                        {
                            store.Owner = new Claim {
                                Instance = fallback.Instance,
                                Since = seconds(),
                                Pending = res == "busy" || fallback.Active || fallback.Loaded,
                                Model = fallback.Model,
                                Run = run,
                                Requests = fallback.Requests,
                                Last = fallback.Last,
                                Admitted = fallback.InFlight,
                                Attempts = 1,
                                CheckAt = 0
                            };
                        }
                    }
                    catch (Exception) { }
                    throw;
                }
            }
            if (res == "busy")
                throw new InvalidOperationException(wasUnpaused
                    ? I18n.T("刚刚有新推理请求进入，已保持服务继续运行，请稍后重试",
                        "A new inference request just arrived; kept service running, please retry later")
                    : I18n.T("外部暂停的服务仍有任务未排空，已取消停止",
                        "Externally paused service still has active work; stop cancelled"));
            throw new InvalidDataException(I18n.T("停止服务前未能确认显存卸载状态",
                "Could not confirm VRAM unload before stopping service"));
        }

        private View StopOrRestart(View clicked, Snapshot first, View current)
        {
            bool restart = clicked.Action == ActionKind.Restart;
            if (!current.CanManageService || clicked.Data.Instance != first.Instance)
                return current;
            using (var held = guard.TryAcquire())
            {
                if (held == null || guard.Reserved) { wasShared = true; return Shared(first); }
                Snapshot fresh = Recheck(first);
                if (guard.Reserved) return Shared(fresh);
                long now = seconds();
                Claim freshOwner = Reconcile(fresh, now);
                View freshView = State(fresh, now, freshOwner);
                if (!freshView.CanManageService || fresh.Instance != first.Instance)
                    return freshView;

                Snapshot drained = DrainBeforeStop(fresh);
                if (drained.Online) api.Stop(drained);
                store.Owner = null;
                observed = "";
                nextStart = 0;
                if (restart)
                {
                    nextStart = seconds() + 45;
                    try { api.Start(); }
                    catch { nextStart = 0; throw; }
                }
                Snapshot after = api.Read();
                store.SyncModels(after);
                long end = seconds();
                Observe(after, end);
                if (guard.Reserved) return Shared(after);
                return State(after, end, Reconcile(after, end));
            }
        }

        /// <summary>
        /// 在同一串行与显卡交接互斥锁内执行阶段二停机升级与自动回滚；若恰逢忙碌或交接则不改动现场并返回延后原因。
        /// </summary>
        internal View ApplyStagedUpdate(
            IUpdateEnv env,
            string basaltRoot,
            string configPath,
            string toVersion,
            int minDriver,
            bool allowSameVersion,
            string stagingDir,
            Dictionary<string, string> stagedHashes,
            out string deferredReason)
        {
            deferredReason = null;
            long now = seconds();
            Snapshot first = api.Read();
            store.SyncModels(first);
            Observe(first, now);
            wasShared = guard.Reserved;
            if (wasShared)
            {
                deferredReason = I18n.T("显卡正由 ComfyUI 接管，交接完成后可点击应用更新",
                    "GPU is reserved by ComfyUI; apply update after handoff finishes");
                return Shared(first);
            }

            using (var held = guard.TryAcquire())
            {
                if (held == null || guard.Reserved)
                {
                    wasShared = true;
                    deferredReason = I18n.T("显卡正由 ComfyUI 接管，交接完成后可点击应用更新",
                        "GPU is reserved by ComfyUI; apply update after handoff finishes");
                    return Shared(first);
                }
                Snapshot fresh = api.Read();
                store.SyncModels(fresh);
                now = seconds();
                Observe(fresh, now);
                if (guard.Reserved)
                {
                    deferredReason = I18n.T("显卡正由 ComfyUI 接管，交接完成后可点击应用更新",
                        "GPU is reserved by ComfyUI; apply update after handoff finishes");
                    return Shared(fresh);
                }
                Claim owner = Reconcile(fresh, now);
                View current = State(fresh, now, owner);
                if (!current.CanApplyUpdate)
                {
                    deferredReason = current.Mode == Mode.External
                        ? I18n.T("请先恢复或停止外部暂停的服务后再应用更新",
                            "Resume or stop the externally paused service before applying update")
                        : I18n.T("当前有推理或加载任务进行中，完成后可点击应用更新",
                            "Inference or model load in progress; apply update when finished");
                    return current;
                }

                // 在停服前完成版本防降级复核、本地存储可写检查与非破坏性环境预检，避免无谓中断在线服务。
                string fromVersion = !String.IsNullOrEmpty(fresh.EngineVersion)
                    ? fresh.EngineVersion : api.InstalledVersion();
                if (String.IsNullOrEmpty(fromVersion))
                    throw new InvalidOperationException(I18n.T("无法核实当前已安装的 Basalt 版本，已阻止自动替换",
                        "Could not verify installed Basalt version; aborted automatic replacement"));
                int cmp = ReleaseInstaller.CompareVersions(toVersion, fromVersion);
                if (allowSameVersion ? cmp < 0 : cmp <= 0)
                    throw new InvalidOperationException(cmp < 0
                        ? I18n.T("拒绝从当前版本 v" + fromVersion + " 降级至 v" + toVersion,
                            "Refused to downgrade from v" + fromVersion + " to v" + toVersion)
                        : I18n.T("当前运行版本已是 v" + fromVersion + "，无需重复升级",
                            "Already running v" + fromVersion + "; no upgrade needed"));
                store.VerifyWritable();
                ReleaseInstaller.PreflightEnvironment(env, basaltRoot, minDriver);

                bool wasOnline = fresh.Online;
                bool keepPaused = wasOnline && current.Mode == Mode.Paused && owner != null;
                if (wasOnline)
                {
                    Snapshot drained = DrainBeforeStop(fresh);
                    if (drained.Online) api.Stop(drained);
                    store.Owner = null;
                    observed = "";
                }

                Action restorePauseIfNeeded = () => {
                    Snapshot started = api.Read();
                    if (!started.Online)
                        throw new IOException(I18n.T("启动后未检测到在线服务", "Service did not come online after launch"));
                    if (keepPaused)
                    {
                        string res = api.Pause(started);
                        if (res != "unloaded" && res != "not loaded" && res != "busy")
                            throw new InvalidDataException(I18n.T("恢复暂停状态未确认", "Failed to confirm restored pause state"));
                        Snapshot pausedAck = api.Read();
                        if (!pausedAck.Online || pausedAck.Instance != started.Instance ||
                            !pausedAck.Paused || pausedAck.Held)
                            throw new InvalidDataException(I18n.T("暂停回执与新启动实例不一致",
                                "Pause receipt did not match newly started instance"));
                        store.Owner = new Claim {
                            Instance = pausedAck.Instance,
                            Since = seconds(),
                            Pending = res == "busy",
                            Model = pausedAck.Model,
                            Run = run,
                            Requests = pausedAck.Requests,
                            Last = pausedAck.Last,
                            Admitted = pausedAck.InFlight,
                            Attempts = 1,
                            CheckAt = 0
                        };
                    }
                };

                Action startAndRestoreState = () => {
                    if (!wasOnline) return;
                    nextStart = seconds() + 45;
                    try { api.Start(); }
                    finally { nextStart = 0; }
                    if (keepPaused) restorePauseIfNeeded();
                };

                bool enteredInstaller = false;
                try
                {
                    ReleaseInstaller.ApplyStagedUpgrade(
                        env,
                        basaltRoot,
                        configPath,
                        store.DirectoryPath,
                        fromVersion,
                        toVersion,
                        stagingDir,
                        stagedHashes,
                        () => {
                            enteredInstaller = true;
                            if (!wasOnline) return;
                            nextStart = seconds() + 45;
                            try { api.Start(); }
                            finally { nextStart = 0; }
                            Snapshot verify = api.Read();
                            if (!verify.Online)
                                throw new IOException(I18n.T("新版 Basalt 启动后未上线",
                                    "Upgraded Basalt did not come online after launch"));
                            if (!String.IsNullOrEmpty(verify.EngineVersion) &&
                                ReleaseInstaller.CompareVersions(verify.EngineVersion, toVersion) != 0)
                                throw new InvalidDataException(I18n.T(
                                    "运行中的引擎版本（" + verify.EngineVersion + "）与目标版本（" + toVersion + "）不一致",
                                    "Running engine version (" + verify.EngineVersion + ") does not match target (" + toVersion + ")"));
                            if (keepPaused) restorePauseIfNeeded();
                        },
                        () => {
                            enteredInstaller = true;
                            Snapshot live = api.Read();
                            if (live.Online)
                            {
                                try { api.Pause(live); live = api.Read(); }
                                catch (Exception) { }
                                if (live.Online) api.Stop(live);
                            }
                            store.Owner = null;
                        },
                        () => {
                            enteredInstaller = true;
                            startAndRestoreState();
                        });
                }
                catch
                {
                    // 若在备份创建前（尚未改写目标树）即发生异常，ApplyStagedUpgrade 未触发内部回滚，此处直接恢复原服务与暂停态。
                    if (!enteredInstaller && wasOnline)
                    {
                        try
                        {
                            Snapshot probe = api.Read();
                            if (!probe.Online) startAndRestoreState();
                        }
                        catch (Exception) { }
                    }
                    throw;
                }

                knownVersion = toVersion;
                Snapshot finalSnap = api.Read();
                store.SyncModels(finalSnap);
                long doneAt = seconds();
                Observe(finalSnap, doneAt);
                if (guard.Reserved) return Shared(finalSnap);
                return State(finalSnap, doneAt, Reconcile(finalSnap, doneAt));
            }
        }

        /// <summary>
        /// 在同一串行与显卡交接互斥锁内将 Basalt 回退至上一受管升级备份；若恰逢忙碌或交接则不改动现场并返回延后原因。
        /// </summary>
        internal View ApplyRollback(
            IUpdateEnv env,
            string basaltRoot,
            string configPath,
            string backupDir,
            out string restoredVersion,
            out string deferredReason)
        {
            restoredVersion = null;
            deferredReason = null;
            long now = seconds();
            Snapshot first = api.Read();
            store.SyncModels(first);
            Observe(first, now);
            wasShared = guard.Reserved;
            if (wasShared)
            {
                deferredReason = I18n.T("显卡正由 ComfyUI 接管，交接完成后可再次确认回滚",
                    "GPU is reserved by ComfyUI; confirm rollback after handoff finishes");
                return Shared(first);
            }

            using (var held = guard.TryAcquire())
            {
                if (held == null || guard.Reserved)
                {
                    wasShared = true;
                    deferredReason = I18n.T("显卡正由 ComfyUI 接管，交接完成后可再次确认回滚",
                        "GPU is reserved by ComfyUI; confirm rollback after handoff finishes");
                    return Shared(first);
                }
                Snapshot fresh = api.Read();
                store.SyncModels(fresh);
                now = seconds();
                Observe(fresh, now);
                if (guard.Reserved)
                {
                    deferredReason = I18n.T("显卡正由 ComfyUI 接管，交接完成后可再次确认回滚",
                        "GPU is reserved by ComfyUI; confirm rollback after handoff finishes");
                    return Shared(fresh);
                }
                Claim owner = Reconcile(fresh, now);
                View current = State(fresh, now, owner);
                if (!current.CanApplyUpdate)
                {
                    deferredReason = current.Mode == Mode.External
                        ? I18n.T("请先恢复或停止外部暂停的服务后再执行回滚",
                            "Resume or stop the externally paused service before rolling back")
                        : I18n.T("当前有推理或加载任务进行中，完成后可再次确认回滚",
                            "Inference or model load in progress; confirm rollback when finished");
                    return current;
                }

                string currentVer = !String.IsNullOrEmpty(fresh.EngineVersion)
                    ? fresh.EngineVersion : api.InstalledVersion();
                if (String.IsNullOrEmpty(currentVer))
                    throw new InvalidOperationException(I18n.T("无法核实当前已安装的 Basalt 版本，已取消回滚",
                        "Could not verify installed Basalt version; rollback cancelled"));

                ManagedBackup backup;
                if (!ReleaseInstaller.TryLoadManagedBackup(basaltRoot, backupDir, out backup))
                    throw new InvalidDataException(I18n.T("所选备份目录缺失或清单校验未通过",
                        "Selected backup folder is missing or failed manifest verification"));
                if (ReleaseInstaller.CompareVersions(backup.ToVersion, currentVer) != 0)
                    throw new InvalidOperationException(I18n.T(
                        "该备份针对 v" + backup.ToVersion + "，与当前运行版本 v" + currentVer + " 不匹配",
                        "Backup targets v" + backup.ToVersion + ", which does not match running v" + currentVer));
                if (String.IsNullOrEmpty(env.FindUvExecutable()))
                    throw new InvalidOperationException(I18n.T("未找到 uv.exe，无法同步回滚后的 Python 依赖",
                        "uv.exe not found; cannot sync Python dependencies after rollback"));
                store.VerifyWritable();

                bool wasOnline = fresh.Online;
                bool keepPaused = wasOnline && current.Mode == Mode.Paused && owner != null;
                if (wasOnline)
                {
                    Snapshot drained = DrainBeforeStop(fresh);
                    if (drained.Online) api.Stop(drained);
                    store.Owner = null;
                    observed = "";
                }

                Action restorePauseIfNeeded = () => {
                    Snapshot started = api.Read();
                    if (!started.Online)
                        throw new IOException(I18n.T("启动后未检测到在线服务", "Service did not come online after launch"));
                    if (keepPaused)
                    {
                        string res = api.Pause(started);
                        if (res != "unloaded" && res != "not loaded" && res != "busy")
                            throw new InvalidDataException(I18n.T("恢复暂停状态未确认", "Failed to confirm restored pause state"));
                        Snapshot pausedAck = api.Read();
                        if (!pausedAck.Online || pausedAck.Instance != started.Instance ||
                            !pausedAck.Paused || pausedAck.Held)
                            throw new InvalidDataException(I18n.T("暂停回执与新启动实例不一致",
                                "Pause receipt did not match newly started instance"));
                        store.Owner = new Claim {
                            Instance = pausedAck.Instance,
                            Since = seconds(),
                            Pending = res == "busy",
                            Model = pausedAck.Model,
                            Run = run,
                            Requests = pausedAck.Requests,
                            Last = pausedAck.Last,
                            Admitted = pausedAck.InFlight,
                            Attempts = 1,
                            CheckAt = 0
                        };
                    }
                };

                Action startAndRestoreState = () => {
                    if (!wasOnline) return;
                    nextStart = seconds() + 45;
                    try { api.Start(); }
                    finally { nextStart = 0; }
                    if (keepPaused) restorePauseIfNeeded();
                };

                bool enteredRollback = false;
                try
                {
                    ReleaseInstaller.ApplyRollback(
                        env,
                        basaltRoot,
                        configPath,
                        store.DirectoryPath,
                        currentVer,
                        backupDir,
                        () => {
                            enteredRollback = true;
                            if (!wasOnline) return;
                            nextStart = seconds() + 45;
                            try { api.Start(); }
                            finally { nextStart = 0; }
                            Snapshot verify = api.Read();
                            if (!verify.Online)
                                throw new IOException(I18n.T("回滚后的 Basalt 启动后未上线",
                                    "Rolled-back Basalt did not come online after launch"));
                            if (!String.IsNullOrEmpty(verify.EngineVersion) &&
                                ReleaseInstaller.CompareVersions(verify.EngineVersion, backup.FromVersion) != 0)
                                throw new InvalidDataException(I18n.T(
                                    "运行中的引擎版本（" + verify.EngineVersion + "）与回滚目标版本（" + backup.FromVersion + "）不一致",
                                    "Running engine version (" + verify.EngineVersion + ") does not match rollback target (" + backup.FromVersion + ")"));
                            if (keepPaused) restorePauseIfNeeded();
                        },
                        () => {
                            enteredRollback = true;
                            Snapshot live = api.Read();
                            if (live.Online)
                            {
                                try { api.Pause(live); live = api.Read(); }
                                catch (Exception) { }
                                if (live.Online) api.Stop(live);
                            }
                            store.Owner = null;
                        },
                        () => {
                            enteredRollback = true;
                            startAndRestoreState();
                        });
                }
                catch
                {
                    if (!enteredRollback && wasOnline)
                    {
                        try
                        {
                            Snapshot probe = api.Read();
                            if (!probe.Online) startAndRestoreState();
                        }
                        catch (Exception) { }
                    }
                    throw;
                }

                restoredVersion = backup.FromVersion;
                knownVersion = backup.FromVersion;
                Snapshot finalSnap = api.Read();
                store.SyncModels(finalSnap);
                long doneAt = seconds();
                Observe(finalSnap, doneAt);
                if (guard.Reserved) return Shared(finalSnap);
                return State(finalSnap, doneAt, Reconcile(finalSnap, doneAt));
            }
        }

        // 轮询和按钮共用一条串行队列。在实际操作前重新判定状态，拒绝过期的菜单选择。
        internal View Step(View clicked = null, bool login = false, bool passive = false)
        {
            long now = seconds();
            Snapshot s = api.Read();
            store.SyncModels(s);
            Observe(s, now);
            wasShared = guard.Reserved;
            if (wasShared) return Shared(s);
            Claim owner = Reconcile(s, now);
            View v = State(s, now, owner);
            // 登录只负责确保服务运行，已有服务的空闲回收由正常轮询处理。
            if (passive || (login && s.Online)) return v;
            if (clicked!=null && clicked.Action==ActionKind.SelectModel)
                return SelectModel(clicked,s,v);
            if (clicked != null && (clicked.Action == ActionKind.Stop || clicked.Action == ActionKind.Restart))
                return StopOrRestart(clicked, s, v);
            if (clicked != null && (clicked.Action != v.Action || clicked.Data.Instance != s.Instance ||
                clicked.Data.Model != s.Model))
                return v;
            ActionKind action = clicked == null ? ActionKind.None : clicked.Action;
            bool start = (action == ActionKind.Start || login) && v.Mode == Mode.Offline;
            bool release = owner != null && owner.Pending && v.Mode == Mode.Draining &&
                s.Loaded && !s.Active && owner.Attempts < 5 && now >= nextAttempt;
            int mins = store.Minutes;
            bool idle = v.Mode == Mode.Ready && mins > 0 && now >= nextAttempt &&
                now - LastEvent(s) >= mins * 60L;
            if (action == ActionKind.None && !start && !release && !idle) return v;
            using (var held = guard.TryAcquire())
            {
                if (held == null || guard.Reserved) { wasShared = true; return Shared(s); }
                if (start)
                {
                    nextStart = now + 45;
                    Snapshot started;
                    try { started = api.Start(); }
                    catch { nextStart = 0; throw; }
                    long end = seconds();
                    store.SyncModels(started);
                    Observe(started, end);
                    if (guard.Reserved) return Shared(started);
                    return State(started, end, Reconcile(started, end));
                }
                if (!s.Online) return v;

                Snapshot fresh = Recheck(s);
                if (guard.Reserved) return Shared(fresh);
                if (fresh.Instance != s.Instance || !fresh.Online || fresh.Paused != s.Paused ||
                    fresh.Held != s.Held || fresh.Model != s.Model || fresh.Starting)
                    return State(fresh, now, Reconcile(fresh, now));
                if (action == ActionKind.Resume)
                {
                    var check = Reconcile(fresh, now);
                    var resume = State(fresh, now, check);
                    // 排队或等待互斥锁期间，暂停归属和其他程序的显存用量都可能变化。
                    // 风险已消失可直接继续。仍有风险时必须确认过当前这一类风险。
                    if (!resume.SamePause(clicked) || (resume.Risk != ResumeRisk.None &&
                        (!clicked.Confirmed || resume.Risk != clicked.Risk)))
                        return resume;
                    api.Resume(fresh);
                }
                else if (action == ActionKind.Pause || action == ActionKind.Finish || release)
                {
                    if (fresh.Paused)
                    {
                        owner = Reconcile(fresh, now);
                        if (owner == null || !owner.Pending || fresh.Active || !fresh.Loaded)
                            return State(fresh, now, owner);
                    }
                    store.VerifyWritable();
                    long? before = fresh.Loaded ? api.Dedicated(fresh) : null;
                    if (owner != null && owner.Before > before.GetValueOrDefault()) before = owner.Before;
                    // 显存枚举可能跨过一次请求或外部控制切换，不能沿用枚举前的快照。
                    Snapshot latest = Recheck(s);
                    if (guard.Reserved) return Shared(latest);
                    if (!latest.Online || latest.Instance != fresh.Instance || latest.Model != fresh.Model ||
                        latest.Paused != fresh.Paused || latest.Held || latest.Starting)
                        return State(latest, now, Reconcile(latest,now));
                    if (latest.Paused)
                    {
                        owner = Reconcile(latest,now);
                        if (owner == null || !owner.Pending || latest.Active || !latest.Loaded)
                            return State(latest,now,owner);
                    }
                    nextAttempt = now + 3;
                    string result = api.Pause(latest);
                    if (result != "unloaded" && result != "not loaded" && result != "busy")
                        throw new InvalidDataException(I18n.T("未能确认暂停", "Could not confirm pause"));
                    // 已收到明确的暂停响应。先保留严格匹配的回执，避免后续状态请求中断时丢失本次暂停。
                    var receipt = new Claim {
                        Instance = latest.Instance, Since = release ? owner.Since : now, Pending = result == "busy",
                        Model = latest.Model, Run = run, Requests = latest.Requests, Last = latest.Last,
                        Admitted = latest.InFlight, Attempts = release ? owner.Attempts + 1 : 1,
                        Before = before, CheckAt = result == "busy" ? 0 : seconds() + (latest.Loaded ? 2 : 0)
                    };
                    store.Owner = receipt;
                    // 只有停止接收新请求后才知道最终入队情况。仅在原进程的同一持锁操作内核准一次，
                    // 不因托盘重开或显存刷新而覆盖已确认的活动基线。
                    var ack = Recheck(s);
                    // 非首模型被本次全局暂停卸载后，路由器会改用 front 的活动计数。仅在明确
                    // 卸载回执、持锁且全冷的同一目录上接受这一变化，之后按新基线核验。
                    bool reset = result=="unloaded" && latest.Multiple && ack.Multiple && !ack.Loaded &&
                        !ack.Active && ack.Model!=latest.Model && ack.Find(latest.Model)!=null;
                    if (!ack.Paused || ack.Held || ack.Instance != latest.Instance || (ack.Model != latest.Model && !reset))
                        return State(ack,now,Reconcile(ack,now));
                    if (reset || receipt.Requests != ack.Requests || receipt.Last != ack.Last || receipt.Admitted != ack.InFlight)
                    {
                        receipt.Model = ack.Model;
                        receipt.Requests = ack.Requests; receipt.Last = ack.Last; receipt.Admitted = ack.InFlight;
                        store.Owner = receipt;
                    }
                }
                else if (idle)
                {
                    // 交接锁内再次确认没有标题等新请求。引擎也会对正在处理的请求拒绝卸载。
                    if (fresh.Active || !fresh.Loaded || fresh.Last != s.Last || fresh.Requests != s.Requests ||
                        fresh.Model != s.Model || store.Minutes != mins)
                        return State(fresh, now, Reconcile(fresh, now));
                    nextAttempt = now + 12;
                    api.Unload(fresh);
                }
                else return v;
                var resultState = api.Read();
                store.SyncModels(resultState);
                Observe(resultState, seconds());
                if (guard.Reserved) return Shared(resultState);
                return State(resultState, seconds(), Reconcile(resultState, seconds()));
            }
        }
    }
}
