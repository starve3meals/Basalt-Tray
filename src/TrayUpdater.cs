using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace BasaltTray
{
    /// <summary>
    /// 表示托盘程序自身在线检查与原子热自更新所处的阶段。
    /// </summary>
    internal enum TrayUpdatePhase
    {
        Idle,
        Checking,
        UpToDate,
        Available,
        Downloading,
        Applying,
        Failed
    }

    /// <summary>
    /// 描述经校验的 Basalt-Tray 官方 GitHub Release 归档元数据。
    /// </summary>
    internal sealed class TrayReleaseAsset
    {
        internal string Version = "";
        internal string Tag = "";
        internal string AssetName = "";
        internal long Size;
        internal string Sha256 = "";
        internal string DownloadUrl = "";
    }

    /// <summary>
    /// 供页脚微胶囊与原位更新条渲染的无锁托盘自更新状态快照。
    /// </summary>
    internal sealed class TrayUpdateStatus
    {
        internal TrayUpdatePhase Phase = TrayUpdatePhase.Idle;
        internal string CurrentVersion = "";
        internal string TargetVersion = "";
        internal long TargetBytes;
        internal int Percent;
        internal string Message = "";
        internal TrayReleaseAsset Candidate;

        internal TrayUpdateStatus Clone()
        {
            return (TrayUpdateStatus)MemberwiseClone();
        }
    }

    /// <summary>
    /// 解包并校验通过的托盘自更新暂存产物。
    /// </summary>
    internal sealed class StagedTrayBundle
    {
        internal string StagingDir = "";
        internal string ExePath = "";
        internal string ExeSha256 = "";
        internal string ConfigPath;
        internal string OpenCodePluginPath;
    }

    /// <summary>
    /// 负责 Basalt-Tray 自身在线版本检查、单句柄 SHA-256 与程序集元数据核验、原位 `.old` 原子热替换、OpenCode 插件同步与 `--relaunch` 接力重启。
    /// </summary>
    internal sealed class TraySelfUpdater : IDisposable
    {
        internal const string LatestManifestUrl = "https://github.com/starve3meals/Basalt-Tray/releases/latest/download/tray-release.json";
        private const string ReleaseDownloadBase = "https://github.com/starve3meals/Basalt-Tray/releases/download/";
        private const long MaxTrayArchiveBytes = 32L << 20;
        private const int MaxTrayZipEntries = 64;

        private readonly IUpdateEnv env;
        private readonly string storeDir;
        private readonly string currentVersion;
        private readonly string currentExePath;
        private readonly string userOpenCodePluginPath;
        private readonly Func<string, string, bool> relauncher;
        private readonly Func<string> acquireCommitGate;
        private readonly Action releaseCommitGate;
        private readonly object sync = new object();
        private CancellationTokenSource cts;
        private long generation;
        private TrayUpdateStatus status;
        private string deferredGateReason;
        internal event Action Changed;
        internal event Action RelaunchReady;

        internal TraySelfUpdater(
            IUpdateEnv env,
            string storeDir,
            string currentVersion,
            string currentExePath,
            string userOpenCodePluginPath = null,
            Func<string, string, bool> relauncher = null,
            Func<string> acquireCommitGate = null,
            Action releaseCommitGate = null)
        {
            this.env = env;
            this.storeDir = storeDir;
            this.currentVersion = NormalizeThreePartVersion(currentVersion);
            this.currentExePath = currentExePath;
            if (userOpenCodePluginPath != null)
            {
                this.userOpenCodePluginPath = userOpenCodePluginPath;
            }
            else
            {
                string profile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                this.userOpenCodePluginPath = String.IsNullOrEmpty(profile) ? ""
                    : Path.Combine(profile, @".config\opencode\plugins\basalt-tray.js");
            }
            this.relauncher = relauncher ?? DefaultRelaunch;
            this.acquireCommitGate = acquireCommitGate;
            this.releaseCommitGate = releaseCommitGate;
            status = new TrayUpdateStatus { CurrentVersion = this.currentVersion };
        }

        internal static string CurrentAssemblyDisplayVersion()
        {
            Version v = Assembly.GetExecutingAssembly().GetName().Version;
            if (v == null) return "1.5.0";
            return v.Major.ToString(CultureInfo.InvariantCulture) + "." +
                v.Minor.ToString(CultureInfo.InvariantCulture) + "." +
                Math.Max(0, v.Build).ToString(CultureInfo.InvariantCulture);
        }

        internal static string NormalizeThreePartVersion(string raw)
        {
            int[] parts;
            if (!ReleaseInstaller.TryParseVersion(raw, out parts)) return "1.5.0";
            int major = parts.Length > 0 ? parts[0] : 0;
            int minor = parts.Length > 1 ? parts[1] : 0;
            int patch = parts.Length > 2 ? parts[2] : 0;
            return major.ToString(CultureInfo.InvariantCulture) + "." +
                minor.ToString(CultureInfo.InvariantCulture) + "." +
                patch.ToString(CultureInfo.InvariantCulture);
        }

        private static bool DefaultRelaunch(string exePath, string arguments)
        {
            var info = new ProcessStartInfo(exePath, arguments) {
                WorkingDirectory = Path.GetDirectoryName(exePath) ?? "",
                UseShellExecute = false,
                CreateNoWindow = true
            };
            using (Process child = Process.Start(info))
                return child != null;
        }

        /// <summary>
        /// 新进程启动并取得单例锁后静默清理上一次自更新遗留的 `.old` 旧二进制备份。
        /// </summary>
        internal static void CleanupOldBinaries(string exePath)
        {
            try
            {
                if (String.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return;
                string dir = Path.GetDirectoryName(exePath);
                string baseName = Path.GetFileName(exePath);
                if (String.IsNullOrEmpty(dir) || String.IsNullOrEmpty(baseName)) return;
                foreach (string file in Directory.GetFiles(dir, baseName + "*.old", SearchOption.TopDirectoryOnly))
                {
                    try
                    {
                        if ((File.GetAttributes(file) & FileAttributes.ReparsePoint) == 0)
                            File.Delete(file);
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
            catch (Exception) { }
        }

        private static bool IsSafeArchiveName(string name)
        {
            if (String.IsNullOrWhiteSpace(name) || name.Length > 128 || name.Contains("..")) return false;
            if (!name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)) return false;
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                      (c >= '0' && c <= '9') || c == '.' || c == '-' || c == '_'))
                    return false;
            }
            return true;
        }

        private static bool IsHex64(string text)
        {
            if (text == null || text.Length != 64) return false;
            for (int i = 0; i < 64; i++)
            {
                char c = text[i];
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F')))
                    return false;
            }
            return true;
        }

        private static string ToLowerHex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++)
                sb.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        /// <summary>
        /// 解析并校验 `tray-release.json` 发布清单。
        /// </summary>
        internal static TrayReleaseAsset ParseManifest(byte[] manifestBytes)
        {
            if (manifestBytes == null || manifestBytes.Length == 0 || manifestBytes.Length > 65536)
                throw new InvalidDataException(I18n.T("托盘发布清单为空或体积异常", "Tray release manifest is empty or oversized"));
            string text = new UTF8Encoding(false, true).GetString(manifestBytes);
            if (text.Length > 0 && text[0] == '\uFEFF') text = text.Substring(1);
            var root = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(text);
            if (root == null || !Equals(root.ContainsKey("schema") ? root["schema"] : null, 1))
                throw new InvalidDataException(I18n.T("不支持的托盘发布清单格式", "Unsupported tray release manifest schema"));
            string product = root.ContainsKey("product") ? root["product"] as string : null;
            if (!String.Equals(product, "BasaltTray", StringComparison.Ordinal))
                throw new InvalidDataException(I18n.T("发布清单产品标识不匹配", "Manifest product identifier mismatch"));

            string version = root.ContainsKey("version") ? root["version"] as string : null;
            string tag = root.ContainsKey("tag") ? root["tag"] as string : null;
            int[] parsed;
            if (!ReleaseInstaller.TryParseVersion(version, out parsed) || String.IsNullOrWhiteSpace(tag) ||
                !String.Equals(tag, "v" + version, StringComparison.Ordinal))
                throw new InvalidDataException(I18n.T("托盘发布清单版本号与标签不一致", "Tray manifest version and tag mismatch"));

            var asset = root.ContainsKey("asset") ? root["asset"] as Dictionary<string, object> : null;
            if (asset == null)
                throw new InvalidDataException(I18n.T("托盘发布清单缺少归档信息", "Tray manifest missing asset block"));
            string name = asset.ContainsKey("name") ? asset["name"] as string : null;
            string sha = asset.ContainsKey("sha256") ? asset["sha256"] as string : null;
            long size = asset.ContainsKey("size") && asset["size"] != null && !(asset["size"] is bool)
                ? Convert.ToInt64(asset["size"], CultureInfo.InvariantCulture) : -1;
            if (!IsSafeArchiveName(name) || size <= 0 || size > MaxTrayArchiveBytes || !IsHex64(sha))
                throw new InvalidDataException(I18n.T("托盘归档元数据无效", "Invalid tray archive metadata"));

            return new TrayReleaseAsset {
                Version = version,
                Tag = tag,
                AssetName = name,
                Size = size,
                Sha256 = sha.ToLowerInvariant(),
                DownloadUrl = ReleaseDownloadBase + tag + "/" + name
            };
        }

        /// <summary>
        /// 单文件句柄核验归档 SHA-256、安全解包受管组件并只读验证新 `BasaltTray.exe` 的程序集签名名称与版本号。
        /// </summary>
        internal static StagedTrayBundle ExtractAndVerifyArchive(
            string zipPath,
            string expectedSha256,
            string expectedVersion,
            string stagingDir,
            CancellationToken cancel,
            bool verifyAssemblyVersion = true)
        {
            if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, true);
            Directory.CreateDirectory(stagingDir);
            ReleaseInstaller.RejectReparsePoints(stagingDir, stagingDir);
            string fullStageRoot = Path.GetFullPath(stagingDir);
            if (!fullStageRoot.EndsWith("\\", StringComparison.Ordinal)) fullStageRoot += "\\";

            var bundle = new StagedTrayBundle { StagingDir = stagingDir };
            using (var stream = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536))
            {
                var buffer = new byte[65536];
                if (!String.IsNullOrEmpty(expectedSha256))
                {
                    using (var sha = SHA256.Create())
                    {
                        while (true)
                        {
                            cancel.ThrowIfCancellationRequested();
                            int n = stream.Read(buffer, 0, buffer.Length);
                            if (n <= 0) break;
                            sha.TransformBlock(buffer, 0, n, null, 0);
                        }
                        sha.TransformFinalBlock(buffer, 0, 0);
                        if (!String.Equals(ToLowerHex(sha.Hash), expectedSha256, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException(I18n.T("托盘更新包 SHA-256 与官方清单不一致",
                                "Tray archive SHA-256 does not match official manifest"));
                    }
                    stream.Position = 0;
                }

                using (var archive = new ZipArchive(stream, ZipArchiveMode.Read, true))
                {
                    if (archive.Entries.Count == 0 || archive.Entries.Count > MaxTrayZipEntries)
                        throw new InvalidDataException(I18n.T("托盘归档条目数异常", "Unexpected entry count in tray archive"));

                    var fileEntries = new List<ZipArchiveEntry>();
                    string commonRoot = null;
                    bool hasSingleRoot = true;
                    foreach (var entry in archive.Entries)
                    {
                        string norm = entry.FullName.Replace('\\', '/').Trim('/');
                        if (norm.Length == 0) continue;
                        bool isDir = entry.FullName.EndsWith("/", StringComparison.Ordinal) ||
                                     entry.FullName.EndsWith("\\", StringComparison.Ordinal);
                        if (isDir && entry.Length == 0) continue;
                        fileEntries.Add(entry);
                        int slash = norm.IndexOf('/');
                        if (slash <= 0) { hasSingleRoot = false; }
                        else
                        {
                            string head = norm.Substring(0, slash);
                            if (String.Equals(head, "opencode", StringComparison.OrdinalIgnoreCase))
                                hasSingleRoot = false;
                            else if (commonRoot == null) commonRoot = head;
                            else if (!String.Equals(commonRoot, head, StringComparison.Ordinal)) hasSingleRoot = false;
                        }
                    }
                    if (fileEntries.Count == 0)
                        throw new InvalidDataException(I18n.T("托盘归档无有效文件", "Tray archive contains no valid files"));

                    long totalBytes = 0;
                    var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var entry in fileEntries)
                    {
                        cancel.ThrowIfCancellationRequested();
                        string norm = entry.FullName.Replace('\\', '/');
                        if (norm.StartsWith("/", StringComparison.Ordinal) || norm.Contains("..") || norm.Contains(":"))
                            throw new InvalidDataException(I18n.T("托盘归档包含非法路径", "Tray archive contains unsafe path"));
                        if (hasSingleRoot && commonRoot != null)
                            norm = norm.Substring(commonRoot.Length + 1);
                        if (!seen.Add(norm))
                            throw new InvalidDataException(I18n.T("托盘归档存在重复条目: ", "Duplicate file in tray archive: ") + norm);

                        bool isExe = String.Equals(norm, "BasaltTray.exe", StringComparison.OrdinalIgnoreCase);
                        bool isCfg = String.Equals(norm, "BasaltTray.exe.config", StringComparison.OrdinalIgnoreCase);
                        bool isPlugin = String.Equals(norm, "opencode/basalt-tray.js", StringComparison.OrdinalIgnoreCase);
                        bool isDoc = String.Equals(norm, "README.md", StringComparison.OrdinalIgnoreCase) ||
                                     String.Equals(norm, "README.en.md", StringComparison.OrdinalIgnoreCase) ||
                                     String.Equals(norm, "LICENSE", StringComparison.OrdinalIgnoreCase);
                        if (!isExe && !isCfg && !isPlugin && !isDoc)
                            throw new InvalidDataException(I18n.T("托盘归档包含未授权文件: ", "Unauthorized file in tray archive: ") + norm);
                        if (isDoc) continue;

                        string dest = Path.GetFullPath(Path.Combine(stagingDir, norm.Replace('/', '\\')));
                        if (!dest.StartsWith(fullStageRoot, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException(I18n.T("托盘归档解包路径越界", "Tray archive extraction path out of bounds"));
                        Directory.CreateDirectory(Path.GetDirectoryName(dest));
                        ReleaseInstaller.RejectReparsePoints(stagingDir, dest);

                        using (var sha = SHA256.Create())
                        using (var input = entry.Open())
                        using (var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
                        {
                            long written = 0;
                            while (true)
                            {
                                cancel.ThrowIfCancellationRequested();
                                int n = input.Read(buffer, 0, buffer.Length);
                                if (n <= 0) break;
                                written += n;
                                totalBytes += n;
                                if (totalBytes > MaxTrayArchiveBytes)
                                    throw new InvalidDataException(I18n.T("托盘归档解压体积超限", "Tray archive unpacked size limit exceeded"));
                                sha.TransformBlock(buffer, 0, n, null, 0);
                                output.Write(buffer, 0, n);
                            }
                            if (entry.Length >= 0 && written != entry.Length)
                                throw new InvalidDataException(I18n.T("托盘归档条目长度不一致", "Tray archive entry length mismatch"));
                            sha.TransformFinalBlock(buffer, 0, 0);
                            output.Flush(true);
                            if (isExe)
                            {
                                bundle.ExePath = dest;
                                bundle.ExeSha256 = ToLowerHex(sha.Hash);
                            }
                            else if (isCfg) bundle.ConfigPath = dest;
                            else if (isPlugin) bundle.OpenCodePluginPath = dest;
                        }
                    }
                }
            }

            if (String.IsNullOrEmpty(bundle.ExePath) || !File.Exists(bundle.ExePath))
                throw new InvalidDataException(I18n.T("托盘更新包缺少 BasaltTray.exe", "Tray archive missing BasaltTray.exe"));

            if (verifyAssemblyVersion)
            {
                AssemblyName asm = AssemblyName.GetAssemblyName(bundle.ExePath);
                if (asm == null || !String.Equals(asm.Name, "BasaltTray", StringComparison.Ordinal) || asm.Version == null)
                    throw new InvalidDataException(I18n.T("更新包程序集名称校验未通过", "Tray assembly identity verification failed"));
                string actualVer = asm.Version.Major.ToString(CultureInfo.InvariantCulture) + "." +
                    asm.Version.Minor.ToString(CultureInfo.InvariantCulture) + "." +
                    Math.Max(0, asm.Version.Build).ToString(CultureInfo.InvariantCulture);
                if (ReleaseInstaller.CompareVersions(actualVer, expectedVersion) != 0)
                    throw new InvalidDataException(I18n.T(
                        "更新包内程序集版本（v" + actualVer + "）与目标版本（v" + expectedVersion + "）不符",
                        "Bundled assembly version (v" + actualVer + ") does not match target (v" + expectedVersion + ")"));
            }
            return bundle;
        }

        private static void TryUpdateManagedOpenCodePlugin(string sourcePluginPath, string targetPluginPath)
        {
            try
            {
                if (String.IsNullOrEmpty(sourcePluginPath) || !File.Exists(sourcePluginPath)) return;
                if (String.IsNullOrEmpty(targetPluginPath) || !File.Exists(targetPluginPath)) return;
                var info = new FileInfo(targetPluginPath);
                if (info.Length <= 0 || info.Length > 262144 || (info.Attributes & FileAttributes.ReparsePoint) != 0)
                    return;
                string existing = File.ReadAllText(targetPluginPath, Encoding.UTF8);
                if (existing.IndexOf("id: \"basalt.tray\"", StringComparison.Ordinal) < 0 &&
                    existing.IndexOf("id:\"basalt.tray\"", StringComparison.Ordinal) < 0)
                    return;

                string newContent = File.ReadAllText(sourcePluginPath, Encoding.UTF8);
                if (String.Equals(existing, newContent, StringComparison.Ordinal)) return;
                string dir = Path.GetDirectoryName(targetPluginPath);
                if (String.IsNullOrEmpty(dir) || (File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                    return;
                string temp = targetPluginPath + "." + Guid.NewGuid().ToString("N").Substring(0, 8) + ".tmp";
                try
                {
                    File.WriteAllText(temp, newContent, new UTF8Encoding(false));
                    File.Replace(temp, targetPluginPath, null);
                }
                finally { if (File.Exists(temp)) File.Delete(temp); }
            }
            catch (Exception) { }
        }

        private static string PickAvailableOldPath(string targetPath)
        {
            string candidate = targetPath + ".old";
            if (!File.Exists(candidate)) return candidate;
            try { File.Delete(candidate); return candidate; }
            catch (Exception)
            {
                return targetPath + "." + Guid.NewGuid().ToString("N").Substring(0, 6) + ".old";
            }
        }

        /// <summary>
        /// 执行 Windows 运行中映像原位 `.old` 原子改名替换、复核落盘哈希、同步已安装的 OpenCode 插件并以 `--relaunch` 拉起接力实例；任一步失败均无损回滚原文件。
        /// </summary>
        internal static void ApplyStagedBundleAndRelaunch(
            StagedTrayBundle bundle,
            string targetExePath,
            string userPluginPath,
            Func<string, string, bool> relaunch)
        {
            if (bundle == null || String.IsNullOrEmpty(bundle.ExePath) || !File.Exists(bundle.ExePath))
                throw new InvalidOperationException(I18n.T("缺少已验证的托盘更新预备文件", "Staged tray update files not found"));
            if (String.IsNullOrWhiteSpace(targetExePath) || !File.Exists(targetExePath))
                throw new FileNotFoundException(I18n.T("找不到当前托盘可执行文件路径", "Current tray executable path not found"));

            string appDir = Path.GetDirectoryName(Path.GetFullPath(targetExePath));
            if (String.IsNullOrEmpty(appDir))
                throw new InvalidDataException(I18n.T("托盘安装目录无效", "Invalid tray installation directory"));
            if ((File.GetAttributes(appDir) & FileAttributes.ReparsePoint) != 0 ||
                (File.GetAttributes(targetExePath) & FileAttributes.ReparsePoint) != 0)
                throw new InvalidDataException(I18n.T("拒绝在包含重解析点的目录执行自更新",
                    "Refused to self-update inside a reparse-point directory"));

            string oldExePath = PickAvailableOldPath(targetExePath);
            string targetCfgPath = targetExePath + ".config";
            string oldCfgPath = null;
            bool movedExe = false;
            bool movedCfg = false;
            bool createdNewCfg = false;

            try
            {
                File.Move(targetExePath, oldExePath);
                movedExe = true;

                if (!String.IsNullOrEmpty(bundle.ConfigPath) && File.Exists(bundle.ConfigPath))
                {
                    if (File.Exists(targetCfgPath))
                    {
                        if ((File.GetAttributes(targetCfgPath) & FileAttributes.ReparsePoint) != 0)
                            throw new InvalidDataException(I18n.T("拒绝替换重解析点配置文件",
                                "Refused to overwrite reparse-point config file"));
                        oldCfgPath = PickAvailableOldPath(targetCfgPath);
                        File.Move(targetCfgPath, oldCfgPath);
                        movedCfg = true;
                    }
                    else
                    {
                        createdNewCfg = true;
                    }
                    File.Copy(bundle.ConfigPath, targetCfgPath, true);
                }

                File.Copy(bundle.ExePath, targetExePath, false);
                string writtenSha = Minisign.Sha256File(targetExePath);
                if (!String.Equals(writtenSha, bundle.ExeSha256, StringComparison.OrdinalIgnoreCase))
                    throw new InvalidDataException(I18n.T("托盘新二进制写入后哈希复核不一致",
                        "Post-write SHA-256 mismatch on updated tray binary"));

                if (!String.IsNullOrEmpty(bundle.OpenCodePluginPath))
                {
                    TryUpdateManagedOpenCodePlugin(bundle.OpenCodePluginPath, userPluginPath);
                    TryUpdateManagedOpenCodePlugin(bundle.OpenCodePluginPath,
                        Path.Combine(appDir, @"opencode\basalt-tray.js"));
                    if (String.Equals(Path.GetFileName(appDir), "bin", StringComparison.OrdinalIgnoreCase))
                    {
                        string parentDir = Path.GetDirectoryName(appDir);
                        if (!String.IsNullOrEmpty(parentDir))
                            TryUpdateManagedOpenCodePlugin(bundle.OpenCodePluginPath,
                                Path.Combine(parentDir, @"opencode\basalt-tray.js"));
                    }
                }

                if (relaunch == null || !relaunch(targetExePath, "--relaunch"))
                    throw new IOException(I18n.T("未能启动新版托盘接力进程", "Failed to launch updated tray process"));
            }
            catch
            {
                if (movedExe)
                {
                    try
                    {
                        if (File.Exists(targetExePath)) File.Delete(targetExePath);
                        if (File.Exists(oldExePath)) File.Move(oldExePath, targetExePath);
                    }
                    catch (Exception) { }
                }
                if (movedCfg && oldCfgPath != null)
                {
                    try
                    {
                        if (File.Exists(targetCfgPath)) File.Delete(targetCfgPath);
                        if (File.Exists(oldCfgPath)) File.Move(oldCfgPath, targetCfgPath);
                    }
                    catch (Exception) { }
                }
                else if (createdNewCfg)
                {
                    try { if (File.Exists(targetCfgPath)) File.Delete(targetCfgPath); }
                    catch (Exception) { }
                }
                throw;
            }
        }

        internal TrayUpdateStatus Snapshot()
        {
            lock (sync) { return status.Clone(); }
        }

        private bool PublishIfCurrent(long expectedGen, Action<TrayUpdateStatus> mutate)
        {
            lock (sync)
            {
                if (generation != expectedGen) return false;
                mutate(status);
            }
            var handler = Changed;
            if (handler != null) handler();
            return true;
        }

        internal void Dismiss()
        {
            CancellationTokenSource current;
            lock (sync)
            {
                if (status.Phase == TrayUpdatePhase.Applying) return;
                generation++;
                current = cts;
                cts = null;
                deferredGateReason = null;
                status.Phase = TrayUpdatePhase.Idle;
                status.Percent = 0;
                status.Message = "";
                status.Candidate = null;
            }
            if (current != null) current.Cancel();
            var handler = Changed;
            if (handler != null) handler();
        }

        private static string FormatAvailableMessage(string version, long bytes)
        {
            string sizeText = bytes >= 1048576
                ? (bytes / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " MiB"
                : Math.Max(1, (int)Math.Round(bytes / 1024.0)).ToString(CultureInfo.InvariantCulture) + " KB";
            return I18n.IsEnglish
                ? "Tray v" + version + " ready · " + sizeText + "\nZero-downtime tray update"
                : "发现托盘新版本 v" + version + " · " + sizeText + "\n热更新全程不中断模型服务";
        }

        /// <summary>在用户即时切换界面语言后刷新当前自更新状态文案（涵盖失败提示与宿主忙碌暂缓原因）。</summary>
        internal void Relocalize()
        {
            bool changed = false;
            lock (sync)
            {
                switch (status.Phase)
                {
                    case TrayUpdatePhase.Checking:
                        status.Message = I18n.T("正在检查托盘更新…", "Checking for tray updates…");
                        changed = true;
                        break;
                    case TrayUpdatePhase.UpToDate:
                        status.Message = I18n.T("当前托盘已是最新版本 v", "Basalt Tray is up to date (v") +
                            currentVersion + (I18n.IsEnglish ? ")" : "");
                        changed = true;
                        break;
                    case TrayUpdatePhase.Available:
                        if (!String.IsNullOrEmpty(deferredGateReason))
                        {
                            deferredGateReason = I18n.RelocalizeText(deferredGateReason);
                            status.Message = deferredGateReason;
                            changed = true;
                        }
                        else if (!String.IsNullOrEmpty(status.TargetVersion) && status.TargetBytes > 0)
                        {
                            status.Message = FormatAvailableMessage(status.TargetVersion, status.TargetBytes);
                            changed = true;
                        }
                        break;
                    case TrayUpdatePhase.Downloading:
                        status.Message = status.Percent > 0
                            ? I18n.T("正在下载托盘 v" + status.TargetVersion + " · " + status.Percent + "%",
                                "Downloading tray v" + status.TargetVersion + " · " + status.Percent + "%")
                            : I18n.T("正在下载托盘 v" + status.TargetVersion + "…",
                                "Downloading tray v" + status.TargetVersion + "…");
                        changed = true;
                        break;
                    case TrayUpdatePhase.Applying:
                        status.Message = I18n.T("正在热替换托盘并无缝重启至 v" + status.TargetVersion + "…",
                            "Applying hot update and restarting to v" + status.TargetVersion + "…");
                        changed = true;
                        break;
                    case TrayUpdatePhase.Failed:
                        if (!String.IsNullOrEmpty(status.Message))
                        {
                            status.Message = I18n.RelocalizeText(status.Message);
                            changed = true;
                        }
                        break;
                }
            }
            if (changed)
            {
                var handler = Changed;
                if (handler != null) handler();
            }
        }

        private static string FormatCheckError(Exception ex)
        {
            var webEx = ex as WebException;
            if (webEx != null)
            {
                var httpResp = webEx.Response as HttpWebResponse;
                if (httpResp != null && httpResp.StatusCode == HttpStatusCode.NotFound)
                    return I18n.T("暂未检测到公开的托盘发布包（HTTP 404）",
                        "No public tray release found yet (HTTP 404)");
            }
            return I18n.T("检查托盘更新未完成：", "Tray update check failed: ") + ex.Message;
        }

        /// <summary>
        /// 异步拉取 `tray-release.json` 检查是否有高于当前运行版本的托盘更新。
        /// </summary>
        internal void BeginCheck()
        {
            CancellationToken token;
            long myGen;
            lock (sync)
            {
                if (status.Phase == TrayUpdatePhase.Checking || status.Phase == TrayUpdatePhase.Downloading ||
                    status.Phase == TrayUpdatePhase.Applying)
                    return;
                myGen = ++generation;
                deferredGateReason = null;
                if (cts != null) cts.Dispose();
                cts = new CancellationTokenSource();
                token = cts.Token;
                status.Phase = TrayUpdatePhase.Checking;
                status.Percent = 0;
                status.Message = I18n.T("正在检查托盘更新…", "Checking for tray updates…");
            }
            var notify = Changed;
            if (notify != null) notify();

            ThreadPool.QueueUserWorkItem(delegate {
                try
                {
                    byte[] raw = env.FetchSmall(LatestManifestUrl, 65536, token);
                    TrayReleaseAsset asset = ParseManifest(raw);
                    token.ThrowIfCancellationRequested();

                    if (ReleaseInstaller.CompareVersions(asset.Version, currentVersion) <= 0)
                    {
                        PublishIfCurrent(myGen, s => {
                            s.Phase = TrayUpdatePhase.UpToDate;
                            s.TargetVersion = asset.Version;
                            s.Candidate = null;
                            s.Message = I18n.T("当前托盘已是最新版本 v", "Basalt Tray is up to date (v") +
                                currentVersion + (I18n.IsEnglish ? ")" : "");
                        });
                        return;
                    }

                    PublishIfCurrent(myGen, s => {
                        s.Phase = TrayUpdatePhase.Available;
                        s.TargetVersion = asset.Version;
                        s.TargetBytes = asset.Size;
                        s.Candidate = asset;
                        s.Message = FormatAvailableMessage(asset.Version, asset.Size);
                    });
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    PublishIfCurrent(myGen, s => {
                        s.Phase = TrayUpdatePhase.Failed;
                        s.Message = FormatCheckError(ex);
                    });
                }
            });
        }

        /// <summary>
        /// 异步下载、单句柄校验并原位热替换托盘可执行文件，完成后触发 `RelaunchReady` 优雅交接退出。
        /// </summary>
        internal void BeginDownloadAndApply()
        {
            TrayReleaseAsset candidate;
            CancellationToken token;
            long myGen;
            lock (sync)
            {
                if (status.Candidate == null || status.Phase == TrayUpdatePhase.Downloading ||
                    status.Phase == TrayUpdatePhase.Applying)
                    return;
                if (ReleaseInstaller.CompareVersions(status.Candidate.Version, currentVersion) <= 0)
                    return;
                myGen = ++generation;
                deferredGateReason = null;
                candidate = status.Candidate;
                if (cts != null) cts.Dispose();
                cts = new CancellationTokenSource();
                token = cts.Token;
                status.Phase = TrayUpdatePhase.Downloading;
                status.Percent = 0;
                status.Message = I18n.T("正在下载托盘 v" + candidate.Version + "…",
                    "Downloading tray v" + candidate.Version + "…");
            }
            var notify = Changed;
            if (notify != null) notify();

            ThreadPool.QueueUserWorkItem(delegate {
                string opTag = myGen + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                string stageRoot = Path.Combine(storeDir, "tray-staging");
                string zipPath = Path.Combine(stageRoot, "BasaltTray-v" + candidate.Version + "-" + opTag + ".zip");
                string unpackDir = Path.Combine(stageRoot, "v" + candidate.Version + "-" + opTag);
                bool gateAcquired = false;
                try
                {
                    env.DownloadFile(candidate.DownloadUrl, zipPath, candidate.Size, pct => {
                        PublishIfCurrent(myGen, s => {
                            if (s.Phase == TrayUpdatePhase.Downloading)
                            {
                                s.Percent = pct;
                                s.Message = I18n.T("正在下载托盘 v" + candidate.Version + " · " + pct + "%",
                                    "Downloading tray v" + candidate.Version + " · " + pct + "%");
                            }
                        });
                    }, token);
                    token.ThrowIfCancellationRequested();

                    StagedTrayBundle bundle = ExtractAndVerifyArchive(
                        zipPath, candidate.Sha256, candidate.Version, unpackDir, token, true);
                    if (File.Exists(zipPath)) { try { File.Delete(zipPath); } catch (IOException) { } }

                    lock (sync)
                    {
                        if (generation != myGen)
                        {
                            try { if (Directory.Exists(unpackDir)) Directory.Delete(unpackDir, true); }
                            catch (IOException) { }
                            return;
                        }
                    }

                    if (acquireCommitGate != null)
                    {
                        string busyReason = acquireCommitGate();
                        if (!String.IsNullOrEmpty(busyReason))
                        {
                            try { if (Directory.Exists(unpackDir)) Directory.Delete(unpackDir, true); }
                            catch (IOException) { }
                            PublishIfCurrent(myGen, s => {
                                deferredGateReason = busyReason;
                                s.Phase = TrayUpdatePhase.Available;
                                s.Percent = 0;
                                s.Candidate = candidate;
                                s.Message = busyReason;
                            });
                            return;
                        }
                        gateAcquired = true;
                    }

                    bool canApply = PublishIfCurrent(myGen, s => {
                        s.Phase = TrayUpdatePhase.Applying;
                        s.Percent = 100;
                        s.Message = I18n.T("正在热替换托盘并无缝重启至 v" + candidate.Version + "…",
                            "Applying hot update and restarting to v" + candidate.Version + "…");
                    });
                    if (!canApply)
                    {
                        if (gateAcquired && releaseCommitGate != null) { gateAcquired = false; releaseCommitGate(); }
                        try { if (Directory.Exists(unpackDir)) Directory.Delete(unpackDir, true); }
                        catch (IOException) { }
                        return;
                    }

                    ApplyStagedBundleAndRelaunch(bundle, currentExePath, userOpenCodePluginPath, relauncher);
                    try { if (Directory.Exists(unpackDir)) Directory.Delete(unpackDir, true); }
                    catch (IOException) { }

                    var done = RelaunchReady;
                    if (done != null) done();
                }
                catch (OperationCanceledException)
                {
                    if (gateAcquired && releaseCommitGate != null) releaseCommitGate();
                    try { if (Directory.Exists(unpackDir)) Directory.Delete(unpackDir, true); } catch (IOException) { }
                    try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch (IOException) { }
                }
                catch (Exception ex)
                {
                    if (gateAcquired && releaseCommitGate != null) releaseCommitGate();
                    try { if (Directory.Exists(unpackDir)) Directory.Delete(unpackDir, true); } catch (IOException) { }
                    try { if (File.Exists(zipPath)) File.Delete(zipPath); } catch (IOException) { }
                    ErrorLog.Record(storeDir, "自更新", ErrorCode.TraySelfUpdateFault, ex);
                    PublishIfCurrent(myGen, s => {
                        s.Phase = TrayUpdatePhase.Failed;
                        s.Percent = 0;
                        s.Message = I18n.T("托盘自更新失败：", "Tray self-update failed: ") + ex.Message;
                    });
                }
            });
        }

        /// <summary>释放取消令牌句柄。</summary>
        public void Dispose()
        {
            CancellationTokenSource current;
            lock (sync) { generation++; current = cts; cts = null; }
            if (current != null) { current.Cancel(); current.Dispose(); }
        }
    }
}
