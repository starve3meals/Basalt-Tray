using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;

namespace BasaltTray
{
    /// <summary>
    /// 表示 Basalt 升级流程所处的阶段。
    /// </summary>
    internal enum UpdatePhase
    {
        Idle,
        Checking,
        UpToDate,
        Available,
        NeedTrustConfirm,
        Preparing,
        ReadyToApply,
        Applying,
        Succeeded,
        Failed
    }

    /// <summary>
    /// 描述解析并校验通过的 Basalt 发布归档元数据。
    /// </summary>
    internal sealed class ReleaseAsset
    {
        internal string Version = "";
        internal string Tag = "";
        internal int MinDriver;
        internal string AssetName = "";
        internal long Size;
        internal string Sha256 = "";
        internal string DownloadUrl = "";
        internal string LocalZipPath;
        internal bool Signed;
    }

    /// <summary>
    /// 供界面渲染的无锁升级状态快照。
    /// </summary>
    internal sealed class UpdateStatus
    {
        internal UpdatePhase Phase = UpdatePhase.Idle;
        internal string InstalledVersion = "";
        internal string TargetVersion = "";
        internal long TargetBytes;
        internal int Percent;
        internal string Message = "";
        internal string StagedDir;
        internal ReleaseAsset Candidate;

        internal UpdateStatus Clone()
        {
            return (UpdateStatus)MemberwiseClone();
        }
    }

    /// <summary>
    /// 抽象升级所需的外部网络与本机环境能力，支持单元测试完整隔离模拟。
    /// </summary>
    internal interface IUpdateEnv
    {
        byte[] FetchSmall(string url, int maxBytes, CancellationToken cancel);
        void DownloadFile(string url, string destination, long expectedBytes, Action<int> onProgress, CancellationToken cancel);
        int? ReadNvidiaDriverMajor();
        string FindUvExecutable();
        long GetAvailableFreeBytes(string directory);
        void RunChecked(string exe, string arguments, string workingDirectory, int timeoutMs, string stepLabel);
        string ReadBinaryVersion(string engineExe, string workingDirectory);
    }

    /// <summary>
    /// 生产环境下的 HTTPS 直连下载与本机 NVML / uv / Job 隔离命令执行器。
    /// </summary>
    internal sealed class SystemUpdateEnv : IUpdateEnv
    {
        private const string ManifestBase = "https://github.com/jesdga95/basalt/releases/";

        [DllImport("nvml.dll", EntryPoint = "nvmlInit_v2", ExactSpelling = true)]
        private static extern int NvmlInit();

        [DllImport("nvml.dll", EntryPoint = "nvmlShutdown", ExactSpelling = true)]
        private static extern int NvmlShutdown();

        [DllImport("nvml.dll", EntryPoint = "nvmlSystemGetDriverVersion", ExactSpelling = true)]
        private static extern int NvmlGetDriverVersion(byte[] version, uint length);

        static SystemUpdateEnv()
        {
            ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        }

        private static bool IsTrustedHost(Uri uri)
        {
            if (uri == null || uri.Scheme != Uri.UriSchemeHttps) return false;
            string host = uri.Host.ToLowerInvariant();
            return host == "github.com" || host == "objects.githubusercontent.com" ||
                host == "release-assets.githubusercontent.com" || host.EndsWith(".githubusercontent.com", StringComparison.Ordinal);
        }

        private static HttpWebRequest CreateRequest(string url)
        {
            var uri = new Uri(url, UriKind.Absolute);
            if (!IsTrustedHost(uri)) throw new InvalidDataException("拒绝访问非官方发布地址");
            var req = (HttpWebRequest)WebRequest.Create(uri);
            req.Method = "GET";
            req.UserAgent = "BasaltTray/1.2";
            req.AllowAutoRedirect = false;
            req.Timeout = 15000;
            req.ReadWriteTimeout = 30000;
            return req;
        }

        private static HttpWebResponse OpenFollowingTrustedRedirects(string url)
        {
            string current = url;
            for (int hop = 0; hop < 6; hop++)
            {
                var req = CreateRequest(current);
                var resp = (HttpWebResponse)req.GetResponse();
                int code = (int)resp.StatusCode;
                if (code == 301 || code == 302 || code == 303 || code == 307 || code == 308)
                {
                    string location = resp.Headers["Location"];
                    resp.Close();
                    if (String.IsNullOrWhiteSpace(location)) throw new InvalidDataException("发布重定向缺少目标地址");
                    var next = new Uri(new Uri(current), location);
                    if (!IsTrustedHost(next)) throw new InvalidDataException("拒绝跳转到非官方下载域名");
                    current = next.AbsoluteUri;
                    continue;
                }
                if (resp.StatusCode != HttpStatusCode.OK)
                {
                    resp.Close();
                    throw new IOException("远端发布服务器返回状态异常");
                }
                return resp;
            }
            throw new IOException("发布地址重定向次数过多");
        }

        /// <summary>下载有界小型元数据文件（如 release.json 与 .minisig）。</summary>
        public byte[] FetchSmall(string url, int maxBytes, CancellationToken cancel)
        {
            if (!url.StartsWith(ManifestBase, StringComparison.Ordinal))
                throw new InvalidDataException("非预期的发布清单地址");
            using (var resp = OpenFollowingTrustedRedirects(url))
            using (var stream = resp.GetResponseStream())
            using (var ms = new MemoryStream())
            {
                if (resp.ContentLength > maxBytes) throw new InvalidDataException("发布清单体积超出安全上限");
                var buffer = new byte[8192];
                while (true)
                {
                    cancel.ThrowIfCancellationRequested();
                    int read = stream.Read(buffer, 0, buffer.Length);
                    if (read <= 0) break;
                    if (ms.Length + read > maxBytes) throw new InvalidDataException("发布清单体积超出安全上限");
                    ms.Write(buffer, 0, read);
                }
                if (ms.Length == 0) throw new InvalidDataException("发布清单为空");
                return ms.ToArray();
            }
        }

        /// <summary>流式下载指定字节长度的发布归档并实时上报进度百分比。</summary>
        public void DownloadFile(string url, string destination, long expectedBytes, Action<int> onProgress, CancellationToken cancel)
        {
            if (!url.StartsWith(ManifestBase, StringComparison.Ordinal))
                throw new InvalidDataException("非预期的归档下载地址");
            if (expectedBytes <= 0 || expectedBytes > (1024L << 20))
                throw new InvalidDataException("归档声明大小超出允许范围");
            Directory.CreateDirectory(Path.GetDirectoryName(destination));
            string part = destination + ".part";
            try
            {
                using (var resp = OpenFollowingTrustedRedirects(url))
                using (var stream = resp.GetResponseStream())
                using (var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None, 65536))
                {
                    if (resp.ContentLength > 0 && resp.ContentLength != expectedBytes)
                        throw new InvalidDataException("远端归档长度与签名清单不一致");
                    var buffer = new byte[65536];
                    long total = 0;
                    int lastPercent = -1;
                    while (true)
                    {
                        cancel.ThrowIfCancellationRequested();
                        int read = stream.Read(buffer, 0, buffer.Length);
                        if (read <= 0) break;
                        total += read;
                        if (total > expectedBytes) throw new InvalidDataException("下载字节数超出签名清单上限");
                        output.Write(buffer, 0, read);
                        int pct = (int)((total * 100L) / expectedBytes);
                        if (pct != lastPercent)
                        {
                            lastPercent = pct;
                            if (onProgress != null) onProgress(pct);
                        }
                    }
                    if (total != expectedBytes) throw new EndOfStreamException("归档下载未完整结束");
                    output.Flush(true);
                }
                if (File.Exists(destination)) File.Delete(destination);
                File.Move(part, destination);
            }
            finally
            {
                if (File.Exists(part)) { try { File.Delete(part); } catch (IOException) { } }
            }
        }

        /// <summary>通过本机 NVML 读取 NVIDIA 显卡驱动主版本号；不可读时返回空而不误拦。</summary>
        public int? ReadNvidiaDriverMajor()
        {
            try
            {
                if (NvmlInit() != 0) return null;
                try
                {
                    var buf = new byte[96];
                    if (NvmlGetDriverVersion(buf, (uint)buf.Length) != 0) return null;
                    int end = Array.IndexOf(buf, (byte)0);
                    string ver = Encoding.ASCII.GetString(buf, 0, end < 0 ? buf.Length : end).Trim();
                    int dot = ver.IndexOf('.');
                    string head = dot < 0 ? ver : ver.Substring(0, dot);
                    int major;
                    return Int32.TryParse(head, NumberStyles.None, CultureInfo.InvariantCulture, out major) && major > 0
                        ? (int?)major : null;
                }
                finally { NvmlShutdown(); }
            }
            catch (DllNotFoundException) { return null; }
            catch (EntryPointNotFoundException) { return null; }
            catch (BadImageFormatException) { return null; }
        }

        /// <summary>定位本机 uv.exe 路径（依次查找当前 PATH、用户 .local\bin 与 WinGet Links）。</summary>
        public string FindUvExecutable()
        {
            var candidates = new List<string>();
            string pathEnv = Environment.GetEnvironmentVariable("PATH") ?? "";
            foreach (string seg in pathEnv.Split(new[] { ';' }, StringSplitOptions.RemoveEmptyEntries))
            {
                try { candidates.Add(Path.Combine(seg.Trim(), "uv.exe")); }
                catch (ArgumentException) { }
            }
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!String.IsNullOrEmpty(userProfile))
                candidates.Add(Path.Combine(userProfile, @".local\bin\uv.exe"));
            string localApp = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (!String.IsNullOrEmpty(localApp))
                candidates.Add(Path.Combine(localApp, @"Microsoft\WinGet\Links\uv.exe"));
            foreach (string file in candidates)
                if (File.Exists(file)) return file;
            return null;
        }

        /// <summary>查询目标目录所在卷的当前用户可用字节数。</summary>
        public long GetAvailableFreeBytes(string directory)
        {
            string root = Path.GetPathRoot(Path.GetFullPath(directory));
            return new DriveInfo(root).AvailableFreeSpace;
        }

        /// <summary>在无窗口 Windows Job Object 保护下执行外部命令，超时自动终止整棵子进程树。</summary>
        public void RunChecked(string exe, string arguments, string workingDirectory, int timeoutMs, string stepLabel)
        {
            int exitCode = Launch.RunProcess(exe, arguments, workingDirectory, timeoutMs);
            if (exitCode != 0)
                throw new InvalidOperationException(stepLabel + "未通过（退出码 " + exitCode + "）");
        }

        /// <summary>在无窗口作业保护下读取指定引擎二进制的真实版本号。</summary>
        public string ReadBinaryVersion(string engineExe, string workingDirectory)
        {
            return Basalt.NormalizeVersion(Launch.ReadFirstLine(engineExe, "--version", workingDirectory, 5000));
        }
    }

    /// <summary>
    /// 负责语义化版本解析、发布清单验签、安全解压及受管文件原子备份/替换/回滚事务。
    /// </summary>
    internal static class ReleaseInstaller
    {
        internal const string LatestManifestUrl = "https://github.com/jesdga95/basalt/releases/latest/download/release.json";
        internal const string LatestSignatureUrl = "https://github.com/jesdga95/basalt/releases/latest/download/release.json.minisig";
        private const long MinFreeDiskBytes = 1536L << 20;
        private const int MaxZipEntries = 8192;
        private const long MaxUnpackedBytes = 1536L << 20;

        // 严格限定归档允许写入的顶层目录与顶层单文件，彻底隔离 models、backups、.venv 及 basalt_config*.json。
        private static readonly HashSet<string> AllowedTopDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "bin", "serve", "tools", "data", "docs"
        };
        private static readonly HashSet<string> AllowedTopFiles = new HashSet<string>(StringComparer.OrdinalIgnoreCase) {
            "pyproject.toml", "uv.lock", "README.md", "LICENSE", "THIRD_PARTY_LICENSES", "CONTRIBUTING.md", "AGENTS.md"
        };

        /// <summary>
        /// 解析类似 `v0.11.0` 或 `0.10.0` 的语义化三段版本号。
        /// </summary>
        internal static bool TryParseVersion(string text, out int[] parts)
        {
            parts = null;
            if (String.IsNullOrWhiteSpace(text)) return false;
            string clean = text.Trim();
            if (clean.StartsWith("v", StringComparison.OrdinalIgnoreCase)) clean = clean.Substring(1);
            int dash = clean.IndexOf('-');
            if (dash >= 0) return false;
            string[] tokens = clean.Split('.');
            if (tokens.Length < 2 || tokens.Length > 4) return false;
            var nums = new int[tokens.Length];
            for (int i = 0; i < tokens.Length; i++)
                if (!Int32.TryParse(tokens[i], NumberStyles.None, CultureInfo.InvariantCulture, out nums[i]) || nums[i] < 0)
                    return false;
            parts = nums;
            return true;
        }

        /// <summary>
        /// 比较两个语义化版本号：大于返回正数，等于返回 0，小于返回负数。
        /// </summary>
        internal static int CompareVersions(string left, string right)
        {
            int[] a, b;
            if (!TryParseVersion(left, out a)) throw new InvalidDataException("无法识别版本号 " + left);
            if (!TryParseVersion(right, out b)) throw new InvalidDataException("无法识别版本号 " + right);
            int max = Math.Max(a.Length, b.Length);
            for (int i = 0; i < max; i++)
            {
                int va = i < a.Length ? a[i] : 0;
                int vb = i < b.Length ? b[i] : 0;
                if (va != vb) return va.CompareTo(vb);
            }
            return 0;
        }

        /// <summary>
        /// 校验 `release.json` 与 `release.json.minisig` 签名并提取 `windows-x64` 归档条目。
        /// </summary>
        internal static ReleaseAsset VerifyAndParseManifest(byte[] manifestBytes, string minisigText, string publicKey)
        {
            string trusted;
            if (!Minisign.Verify(manifestBytes, minisigText, publicKey, out trusted))
                throw new InvalidDataException("发布清单签名校验未通过");

            string jsonText = new UTF8Encoding(false, true).GetString(manifestBytes);
            var root = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(jsonText);
            if (root == null || !Equals(root.ContainsKey("schema") ? root["schema"] : null, 1))
                throw new InvalidDataException("不支持的发布清单格式版本");

            string version = root.ContainsKey("version") ? root["version"] as string : null;
            string tag = root.ContainsKey("tag") ? root["tag"] as string : null;
            int[] parsedVer;
            if (!TryParseVersion(version, out parsedVer) || String.IsNullOrWhiteSpace(tag) || tag != "v" + version)
                throw new InvalidDataException("发布清单版本标签不一致");

            if (String.IsNullOrWhiteSpace(trusted) ||
                (!String.Equals(trusted.Trim(), "basalt " + tag, StringComparison.Ordinal) &&
                 !trusted.Trim().EndsWith(" " + tag, StringComparison.Ordinal)))
                throw new InvalidDataException("签名受信任注释与版本标签不匹配");

            int minDriver = 0;
            if (root.ContainsKey("min_driver") && root["min_driver"] != null)
                minDriver = Convert.ToInt32(root["min_driver"], CultureInfo.InvariantCulture);

            var assets = root.ContainsKey("assets") ? root["assets"] as IList : null;
            if (assets == null) throw new InvalidDataException("发布清单缺少归档列表");

            foreach (object item in assets)
            {
                var row = item as Dictionary<string, object>;
                if (row == null) continue;
                string platform = row.ContainsKey("platform") ? row["platform"] as string : null;
                if (platform != "windows-x64") continue;
                string name = row.ContainsKey("name") ? row["name"] as string : null;
                string sha = row.ContainsKey("sha256") ? row["sha256"] as string : null;
                long size = row.ContainsKey("size") && row["size"] != null
                    ? Convert.ToInt64(row["size"], CultureInfo.InvariantCulture) : -1;
                if (String.IsNullOrWhiteSpace(name) || !IsSafeFileName(name) ||
                    !name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) ||
                    size <= 0 || !IsHex64(sha))
                    throw new InvalidDataException("windows-x64 归档元数据无效");
                return new ReleaseAsset {
                    Version = version,
                    Tag = tag,
                    MinDriver = minDriver,
                    AssetName = name,
                    Size = size,
                    Sha256 = sha.ToLowerInvariant(),
                    DownloadUrl = "https://github.com/jesdga95/basalt/releases/download/" + tag + "/" + name,
                    Signed = true
                };
            }
            throw new InvalidDataException("该版本未提供 windows-x64 发行包");
        }

        /// <summary>
        /// 从本地 `.zip` 文件名（如 `basalt-v0.11.0-windows-x64.zip`）或有限目录项内提取版本号。
        /// </summary>
        internal static string ExtractVersionFromArchive(string zipPath)
        {
            string fileName = Path.GetFileNameWithoutExtension(zipPath) ?? "";
            string fromName = ParseVersionToken(fileName);
            if (fromName != null) return fromName;
            using (var stream = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read))
            using (var archive = new ZipArchive(stream, ZipArchiveMode.Read))
            {
                if (archive.Entries.Count > MaxZipEntries)
                    throw new InvalidDataException("归档条目数量超出安全上限");
                foreach (var entry in archive.Entries)
                {
                    int slash = entry.FullName.IndexOfAny(new[] { '/', '\\' });
                    if (slash > 0)
                    {
                        string prefix = ParseVersionToken(entry.FullName.Substring(0, slash));
                        if (prefix != null) return prefix;
                    }
                }
            }
            throw new InvalidDataException("无法从本地归档识别目标版本号，请保留官方包名 basalt-vX.Y.Z-windows-x64.zip");
        }

        private static string ParseVersionToken(string name)
        {
            const string head = "basalt-v";
            if (!name.StartsWith(head, StringComparison.OrdinalIgnoreCase)) return null;
            string rest = name.Substring(head.Length);
            int dash = rest.IndexOf('-');
            string candidate = dash < 0 ? rest : rest.Substring(0, dash);
            int[] parts;
            return TryParseVersion(candidate, out parts) ? candidate : null;
        }

        private static bool IsSafeFileName(string name)
        {
            for (int i = 0; i < name.Length; i++)
            {
                char c = name[i];
                if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') ||
                      (c >= '0' && c <= '9') || c == '.' || c == '-' || c == '_'))
                    return false;
            }
            return !name.Contains("..");
        }

        private static bool IsHex64(string text)
        {
            if (text == null || text.Length != 64) return false;
            for (int i = 0; i < 64; i++)
            {
                char c = text[i];
                if (!((c >= '0' && c <= '9') || (c >= 'a' && c <= 'f') || (c >= 'A' && c <= 'F'))) return false;
            }
            return true;
        }

        internal static bool IsAllowedManagedPath(string relPath)
        {
            if (String.IsNullOrWhiteSpace(relPath)) return false;
            string normalized = relPath.Replace('\\', '/');
            if (normalized.StartsWith("/", StringComparison.Ordinal) || normalized.Contains("//") || normalized.Contains(":"))
                return false;
            string[] segments = normalized.Split('/');
            for (int i = 0; i < segments.Length; i++)
            {
                string s = segments[i];
                if (s.Length == 0 || s == "." || s == ".." || s.Any(Char.IsControl)) return false;
            }
            if (segments.Length == 1) return AllowedTopFiles.Contains(segments[0]);
            return AllowedTopDirs.Contains(segments[0]);
        }

        /// <summary>
        /// 逐级校验目标路径及其已存在父目录均不包含符号链接或目录联接（重解析点），防止越界读写。
        /// </summary>
        internal static void RejectReparsePoints(string rootDir, string targetPath)
        {
            string fullRoot = Path.GetFullPath(rootDir).TrimEnd('\\');
            string current = Path.GetFullPath(targetPath).TrimEnd('\\');
            if (!String.Equals(current, fullRoot, StringComparison.OrdinalIgnoreCase) &&
                !current.StartsWith(fullRoot + "\\", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("目标路径超出受管根目录");

            while (!String.IsNullOrEmpty(current) && current.Length >= fullRoot.Length)
            {
                if (Directory.Exists(current) || File.Exists(current))
                {
                    FileAttributes attr = File.GetAttributes(current);
                    if ((attr & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException("拒绝操作包含重解析点或目录联接的路径");
                }
                if (String.Equals(current, fullRoot, StringComparison.OrdinalIgnoreCase)) break;
                current = Path.GetDirectoryName(current);
            }
        }

        private static string ToLowerHex(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++)
                sb.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        /// <summary>
        /// 使用同一只读文件流原子完成可选 SHA-256 核验与安全解压，消除校验与解包间的二次打开竞态（TOCTOU）。
        /// </summary>
        internal static Dictionary<string, string> ExtractToStaging(
            string zipPath,
            string stagingDir,
            CancellationToken cancel,
            string expectedArchiveSha256 = null)
        {
            if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, true);
            Directory.CreateDirectory(stagingDir);
            RejectReparsePoints(stagingDir, stagingDir);
            string fullStageRoot = Path.GetFullPath(stagingDir);
            if (!fullStageRoot.EndsWith("\\", StringComparison.Ordinal)) fullStageRoot += "\\";

            var extracted = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            // 以 FileShare.Read 打开并锁定写入，同一句柄内先验哈希再回绕解压，外部进程无法在验签后篡改归档内容。
            using (var stream = new FileStream(zipPath, FileMode.Open, FileAccess.Read, FileShare.Read, 65536))
            {
                var buffer = new byte[65536];
                if (!String.IsNullOrEmpty(expectedArchiveSha256))
                {
                    using (var archiveSha = SHA256.Create())
                    {
                        while (true)
                        {
                            cancel.ThrowIfCancellationRequested();
                            int n = stream.Read(buffer, 0, buffer.Length);
                            if (n <= 0) break;
                            archiveSha.TransformBlock(buffer, 0, n, null, 0);
                        }
                        archiveSha.TransformFinalBlock(buffer, 0, 0);
                        string actualSha = ToLowerHex(archiveSha.Hash);
                        if (!String.Equals(actualSha, expectedArchiveSha256, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("归档 SHA-256 与官方签名清单不一致");
                    }
                    stream.Position = 0;
                }

                using (var archive = new ZipArchive(stream, ZipArchiveMode.Read, true))
                {
                    if (archive.Entries.Count == 0 || archive.Entries.Count > MaxZipEntries)
                        throw new InvalidDataException("归档条目数异常");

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
                            if (AllowedTopDirs.Contains(head)) hasSingleRoot = false;
                            else if (commonRoot == null) commonRoot = head;
                            else if (!String.Equals(commonRoot, head, StringComparison.Ordinal)) hasSingleRoot = false;
                        }
                    }
                    if (fileEntries.Count == 0) throw new InvalidDataException("归档内无有效文件");

                    long totalBytes = 0;
                    foreach (var entry in fileEntries)
                    {
                        cancel.ThrowIfCancellationRequested();
                        string norm = entry.FullName.Replace('\\', '/');
                        if (norm.StartsWith("/", StringComparison.Ordinal))
                            throw new InvalidDataException("归档包含非法绝对路径");
                        if (hasSingleRoot && commonRoot != null)
                            norm = norm.Substring(commonRoot.Length + 1);
                        if (!IsAllowedManagedPath(norm))
                            throw new InvalidDataException("归档包含受保护范围外的路径: " + norm);
                        if (extracted.ContainsKey(norm))
                            throw new InvalidDataException("归档存在大小写冲突的重复文件: " + norm);

                        string dest = Path.GetFullPath(Path.Combine(stagingDir, norm.Replace('/', '\\')));
                        if (!dest.StartsWith(fullStageRoot, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("归档路径越界");
                        Directory.CreateDirectory(Path.GetDirectoryName(dest));
                        RejectReparsePoints(stagingDir, dest);

                        using (var sha = SHA256.Create())
                        using (var input = entry.Open())
                        using (var output = new FileStream(dest, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
                        {
                            long entryWritten = 0;
                            while (true)
                            {
                                cancel.ThrowIfCancellationRequested();
                                int n = input.Read(buffer, 0, buffer.Length);
                                if (n <= 0) break;
                                entryWritten += n;
                                totalBytes += n;
                                if (totalBytes > MaxUnpackedBytes)
                                    throw new InvalidDataException("归档解压体积超出安全上限");
                                sha.TransformBlock(buffer, 0, n, null, 0);
                                output.Write(buffer, 0, n);
                            }
                            if (entry.Length >= 0 && entryWritten != entry.Length)
                                throw new InvalidDataException("归档条目解压长度不一致");
                            sha.TransformFinalBlock(buffer, 0, 0);
                            output.Flush(true);
                            extracted[norm] = ToLowerHex(sha.Hash);
                        }
                    }
                }
            }

            cancel.ThrowIfCancellationRequested();
            string[] requiredAnchors = { "bin/basalt.exe", "pyproject.toml", "uv.lock", "serve/server.py" };
            for (int i = 0; i < requiredAnchors.Length; i++)
                if (!extracted.ContainsKey(requiredAnchors[i]))
                    throw new InvalidDataException("归档缺少核心组件 " + requiredAnchors[i]);
            return extracted;
        }

        /// <summary>
        /// 在升级前预检驱动主版本、`uv` 工具与目标磁盘剩余空间。
        /// </summary>
        internal static string PreflightEnvironment(IUpdateEnv env, string basaltRoot, int minDriver)
        {
            if (minDriver > 0)
            {
                int? driver = env.ReadNvidiaDriverMajor();
                if (driver.HasValue && driver.Value < minDriver)
                    throw new InvalidOperationException("当前显卡驱动版本 " + driver.Value + " 低于新版要求的 R" + minDriver);
            }
            string uv = env.FindUvExecutable();
            if (String.IsNullOrEmpty(uv))
                throw new InvalidOperationException("未找到 uv.exe，无法同步 Basalt Python 依赖");
            if (env.GetAvailableFreeBytes(basaltRoot) < MinFreeDiskBytes)
                throw new InvalidOperationException("Basalt 所在磁盘可用空间不足 1.5 GiB，已取消升级");
            return uv;
        }

        // 仅信任由托盘安装时记录的原始归档发布摘要（release-files.json），绝不拿当前磁盘哈希冒充原始基线删除文件。
        private static Dictionary<string, string> LoadVerifiedManagedFiles(string storeDir)
        {
            var serializer = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
            string trackedFile = Path.Combine(storeDir, "release-files.json");
            if (File.Exists(trackedFile))
            {
                try
                {
                    var doc = serializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(trackedFile));
                    var files = doc != null && doc.ContainsKey("files") ? doc["files"] as Dictionary<string, object> : null;
                    if (files != null)
                    {
                        var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                        foreach (var kv in files)
                        {
                            string hash = kv.Value as string;
                            if (IsAllowedManagedPath(kv.Key) && IsHex64(hash))
                                map[kv.Key.Replace('\\', '/')] = hash.ToLowerInvariant();
                        }
                        return map;
                    }
                }
                catch (Exception) { }
            }
            return new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        }

        private static bool IsProtectedThirdPartyDll(string relPath, string basaltRoot, Dictionary<string, string> verifiedManaged)
        {
            if (!relPath.StartsWith("bin/", StringComparison.OrdinalIgnoreCase) ||
                !relPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                return false;
            string diskPath = Path.Combine(basaltRoot, relPath.Replace('/', '\\'));
            // 用户自行部署在 bin\ 下的 FFmpeg / cuBLAS 等外部 DLL（不在受管归档记录中）始终保留原件，不被同名项覆盖或删除。
            return File.Exists(diskPath) && !verifiedManaged.ContainsKey(relPath);
        }

        private static void SaveManagedFiles(string storeDir, string version, Dictionary<string, string> files)
        {
            Directory.CreateDirectory(storeDir);
            var serializer = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
            var sorted = new SortedDictionary<string, string>(StringComparer.Ordinal);
            foreach (var kv in files) sorted[kv.Key] = kv.Value;
            string json = serializer.Serialize(new { version = version, files = sorted });
            string target = Path.Combine(storeDir, "release-files.json");
            string temp = target + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                File.WriteAllText(temp, json, new UTF8Encoding(false));
                if (File.Exists(target)) File.Replace(temp, target, null);
                else File.Move(temp, target);
            }
            finally { if (File.Exists(temp)) File.Delete(temp); }
        }

        /// <summary>
        /// 将源文件写入目标同目录独占临时文件并实时核验预期 SHA-256，校验通过后方可执行原子替换，彻底阻断暂存文件被篡改（TOCTOU）。
        /// </summary>
        private static void VerifiedAtomicCopy(string rootGuard, string source, string destination, string expectedSha256)
        {
            RejectReparsePoints(rootGuard, destination);
            string parent = Path.GetDirectoryName(destination);
            Directory.CreateDirectory(parent);
            RejectReparsePoints(rootGuard, parent);
            string temp = destination + "." + Guid.NewGuid().ToString("N") + ".tmp";
            try
            {
                var buffer = new byte[65536];
                using (var sha = SHA256.Create())
                using (var input = new FileStream(source, FileMode.Open, FileAccess.Read, FileShare.Read, 65536))
                using (var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536))
                {
                    while (true)
                    {
                        int n = input.Read(buffer, 0, buffer.Length);
                        if (n <= 0) break;
                        sha.TransformBlock(buffer, 0, n, null, 0);
                        output.Write(buffer, 0, n);
                    }
                    sha.TransformFinalBlock(buffer, 0, 0);
                    output.Flush(true);
                    if (!String.IsNullOrEmpty(expectedSha256))
                    {
                        string actual = ToLowerHex(sha.Hash);
                        if (!String.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
                            throw new InvalidDataException("暂存升级文件校验失败，内容已被外部修改: " + Path.GetFileName(destination));
                    }
                }
                if (File.Exists(destination))
                {
                    FileAttributes attrs = File.GetAttributes(destination);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                        throw new InvalidDataException("拒绝替换重解析点文件");
                    if ((attrs & FileAttributes.ReadOnly) != 0)
                        File.SetAttributes(destination, attrs & ~FileAttributes.ReadOnly);
                    File.Replace(temp, destination, null);
                }
                else File.Move(temp, destination);
            }
            finally
            {
                if (File.Exists(temp)) { try { File.Delete(temp); } catch (IOException) { } }
            }
        }

        // 仅清理受管目录且跳过任何重解析点子目录，避免越界递归删除。
        private static void ClearPycacheSafe(string basaltRoot)
        {
            foreach (string sub in new[] { "serve", "tools" })
            {
                string start = Path.Combine(basaltRoot, sub);
                if (!Directory.Exists(start)) continue;
                var stack = new Stack<string>();
                stack.Push(start);
                while (stack.Count > 0)
                {
                    string current = stack.Pop();
                    try
                    {
                        if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0) continue;
                        foreach (string child in Directory.GetDirectories(current))
                        {
                            if ((File.GetAttributes(child) & FileAttributes.ReparsePoint) != 0) continue;
                            if (String.Equals(Path.GetFileName(child), "__pycache__", StringComparison.OrdinalIgnoreCase))
                            {
                                foreach (string pyc in Directory.GetFiles(child, "*.pyc", SearchOption.TopDirectoryOnly))
                                    try { File.Delete(pyc); } catch (IOException) { }
                                try
                                {
                                    if (Directory.GetFileSystemEntries(child).Length == 0)
                                        Directory.Delete(child, false);
                                }
                                catch (IOException) { }
                            }
                            else stack.Push(child);
                        }
                    }
                    catch (IOException) { }
                    catch (UnauthorizedAccessException) { }
                }
            }
        }

        /// <summary>
        /// 探测 `bin` 目录下的全部 `.exe` 是否均已释放进程句柄并可读写打开（最多等待 `timeoutMs`）。
        /// </summary>
        internal static void WaitBinariesUnlocked(string basaltRoot, int timeoutMs)
        {
            string binDir = Path.Combine(basaltRoot, "bin");
            if (!Directory.Exists(binDir)) return;
            string[] exes = Directory.GetFiles(binDir, "*.exe", SearchOption.TopDirectoryOnly);
            var sw = Stopwatch.StartNew();
            while (true)
            {
                bool locked = false;
                for (int i = 0; i < exes.Length; i++)
                {
                    try
                    {
                        using (new FileStream(exes[i], FileMode.Open, FileAccess.ReadWrite, FileShare.None)) { }
                    }
                    catch (IOException) { locked = true; break; }
                    catch (UnauthorizedAccessException) { locked = true; break; }
                }
                if (!locked) return;
                if (sw.ElapsedMilliseconds >= timeoutMs)
                    throw new IOException("Basalt 可执行文件仍被进程占用，未做任何磁盘修改");
                Thread.Sleep(150);
            }
        }

        /// <summary>
        /// 在目标服务已停止且持锁的前提下，执行精确备份、摘要复核原子替换、`uv sync`、真实二进制版本核验、`config check`、`doctor` 与启动校验；
        /// 任一步骤失败均先停止可能已拉起的新进程，再从本次备份完整回滚文件与 Python 环境并恢复原服务。
        /// </summary>
        internal static string ApplyStagedUpgrade(
            IUpdateEnv env,
            string basaltRoot,
            string configPath,
            string storeDir,
            string fromVersion,
            string toVersion,
            string stagingDir,
            Dictionary<string, string> stagedHashes,
            Action postVerifyStart,
            Action stopBeforeRollback,
            Action rollbackRestart)
        {
            RejectReparsePoints(basaltRoot, basaltRoot);
            string uv = PreflightEnvironment(env, basaltRoot, 0);
            WaitBinariesUnlocked(basaltRoot, 8000);

            var previous = LoadVerifiedManagedFiles(storeDir);
            var effectiveStaged = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var oldDiskHashes = new SortedDictionary<string, string>(StringComparer.Ordinal);
            var changed = new List<string>();
            var added = new List<string>();
            var removed = new List<string>();

            foreach (var kv in stagedHashes.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                string rel = kv.Key;
                if (IsProtectedThirdPartyDll(rel, basaltRoot, previous))
                    continue;
                effectiveStaged[rel] = kv.Value;
                string stageFile = Path.Combine(stagingDir, rel.Replace('/', '\\'));
                if (!File.Exists(stageFile))
                    throw new InvalidDataException("升级暂存文件缺失: " + rel);

                string diskPath = Path.Combine(basaltRoot, rel.Replace('/', '\\'));
                RejectReparsePoints(basaltRoot, diskPath);
                if (File.Exists(diskPath))
                {
                    string oldHash = Minisign.Sha256File(diskPath);
                    oldDiskHashes[rel] = oldHash;
                    if (!String.Equals(oldHash, kv.Value, StringComparison.OrdinalIgnoreCase))
                        changed.Add(rel);
                }
                else added.Add(rel);
            }

            foreach (var kv in previous.OrderBy(k => k.Key, StringComparer.Ordinal))
            {
                string rel = kv.Key;
                if (stagedHashes.ContainsKey(rel)) continue;
                if (rel.StartsWith("bin/", StringComparison.OrdinalIgnoreCase) &&
                    rel.EndsWith(".dll", StringComparison.OrdinalIgnoreCase))
                    continue;
                string diskPath = Path.Combine(basaltRoot, rel.Replace('/', '\\'));
                if (!File.Exists(diskPath)) continue;
                RejectReparsePoints(basaltRoot, diskPath);
                string currentHash = Minisign.Sha256File(diskPath);
                if (!String.IsNullOrEmpty(kv.Value) &&
                    String.Equals(currentHash, kv.Value, StringComparison.OrdinalIgnoreCase))
                {
                    oldDiskHashes[rel] = currentHash;
                    removed.Add(rel);
                }
            }

            string stamp = DateTime.Now.ToString("yyyyMMdd-HHmmss", CultureInfo.InvariantCulture);
            string fromTag = String.IsNullOrWhiteSpace(fromVersion) ? "unknown" : fromVersion.TrimStart('v', 'V');
            string backupsRoot = Path.Combine(basaltRoot, "backups");
            Directory.CreateDirectory(backupsRoot);
            RejectReparsePoints(basaltRoot, backupsRoot);
            string backupDir = Path.Combine(backupsRoot, "v" + fromTag + "-before-" + toVersion + "-" + stamp);
            if (Directory.Exists(backupDir))
                backupDir += "-" + Guid.NewGuid().ToString("N").Substring(0, 6);
            string backupFilesDir = Path.Combine(backupDir, "files");
            Directory.CreateDirectory(backupFilesDir);

            foreach (string rel in changed.Concat(removed))
            {
                string src = Path.Combine(basaltRoot, rel.Replace('/', '\\'));
                string dst = Path.Combine(backupFilesDir, rel.Replace('/', '\\'));
                Directory.CreateDirectory(Path.GetDirectoryName(dst));
                File.Copy(src, dst, true);
            }

            var serializer = new JavaScriptSerializer { MaxJsonLength = 4 * 1024 * 1024 };
            string manifestJson = serializer.Serialize(new {
                from = fromTag,
                to = toVersion,
                files = oldDiskHashes,
                changed = changed.ToArray(),
                added = added.ToArray(),
                removed = removed.ToArray()
            });
            File.WriteAllText(Path.Combine(backupDir, "manifest.json"), manifestJson, new UTF8Encoding(false));

            var writtenAdded = new List<string>();
            bool touchedTarget = false;
            try
            {
                touchedTarget = true;
                foreach (string rel in changed)
                {
                    string src = Path.Combine(stagingDir, rel.Replace('/', '\\'));
                    string dst = Path.Combine(basaltRoot, rel.Replace('/', '\\'));
                    VerifiedAtomicCopy(basaltRoot, src, dst, effectiveStaged[rel]);
                }
                foreach (string rel in added)
                {
                    string src = Path.Combine(stagingDir, rel.Replace('/', '\\'));
                    string dst = Path.Combine(basaltRoot, rel.Replace('/', '\\'));
                    VerifiedAtomicCopy(basaltRoot, src, dst, effectiveStaged[rel]);
                    writtenAdded.Add(rel);
                }
                foreach (string rel in removed)
                {
                    string dst = Path.Combine(basaltRoot, rel.Replace('/', '\\'));
                    RejectReparsePoints(basaltRoot, dst);
                    if (File.Exists(dst)) File.Delete(dst);
                }
                ClearPycacheSafe(basaltRoot);

                string engineExe = Path.Combine(basaltRoot, @"bin\basalt.exe");
                string actualBinVer = env.ReadBinaryVersion(engineExe, basaltRoot);
                if (String.IsNullOrEmpty(actualBinVer) || CompareVersions(actualBinVer, toVersion) != 0)
                    throw new InvalidDataException("新引擎二进制实测版本（" +
                        (String.IsNullOrEmpty(actualBinVer) ? "未知" : actualBinVer) +
                        "）与归档目标版本（" + toVersion + "）不一致");

                env.RunChecked(uv, "sync --frozen", basaltRoot, 180000, "uv sync 依赖同步");
                if (File.Exists(configPath))
                {
                    env.RunChecked(engineExe, "config check \"" + configPath + "\" --json", basaltRoot, 45000, "新版配置兼容性检查");
                    env.RunChecked(engineExe, "doctor --config \"" + configPath + "\" --json", basaltRoot, 60000, "新版运行环境诊断");
                }
                else
                {
                    env.RunChecked(engineExe, "doctor --json", basaltRoot, 60000, "新版运行环境诊断");
                }

                if (postVerifyStart != null) postVerifyStart();
            }
            catch (Exception failure)
            {
                string rollbackNote = "已自动回滚至 v" + fromTag;
                if (touchedTarget)
                {
                    try
                    {
                        if (stopBeforeRollback != null) stopBeforeRollback();
                        WaitBinariesUnlocked(basaltRoot, 6000);
                        for (int i = writtenAdded.Count - 1; i >= 0; i--)
                        {
                            string dst = Path.Combine(basaltRoot, writtenAdded[i].Replace('/', '\\'));
                            if (File.Exists(dst)) File.Delete(dst);
                        }
                        foreach (string rel in changed.Concat(removed))
                        {
                            string backupCopy = Path.Combine(backupFilesDir, rel.Replace('/', '\\'));
                            string dst = Path.Combine(basaltRoot, rel.Replace('/', '\\'));
                            if (File.Exists(backupCopy))
                                VerifiedAtomicCopy(basaltRoot, backupCopy, dst, oldDiskHashes[rel]);
                        }
                        ClearPycacheSafe(basaltRoot);
                        if (File.Exists(Path.Combine(basaltRoot, "uv.lock")))
                            env.RunChecked(uv, "sync --frozen", basaltRoot, 180000, "回滚 uv sync");
                        if (rollbackRestart != null) rollbackRestart();
                    }
                    catch (Exception rbEx)
                    {
                        rollbackNote = "自动回滚遇到异常（" + rbEx.Message + "），备份保留于 " + Path.GetFileName(backupDir);
                    }
                }
                throw new InvalidOperationException("升级失败：" + failure.Message + "；" + rollbackNote, failure);
            }

            // 新版引擎与服务已完全就绪后再持久化清单与清理暂存目录，辅助元数据异常不推翻已上线的新服务。
            try { SaveManagedFiles(storeDir, toVersion, effectiveStaged); }
            catch (Exception) { }
            try { if (Directory.Exists(stagingDir)) Directory.Delete(stagingDir, true); }
            catch (IOException) { }
            return backupDir;
        }
    }

    /// <summary>
    /// 管理异步无锁检查、下载、验签与本地归档预备，使用代数令牌隔离任务生命周期，杜绝取消与重试竞态。
    /// </summary>
    internal sealed class UpdateCoordinator : IDisposable
    {
        private readonly IUpdateEnv env;
        private readonly string basaltRoot;
        private readonly string storeDir;
        private readonly object sync = new object();
        private CancellationTokenSource cts;
        private long generation;
        private UpdateStatus status = new UpdateStatus();
        private Dictionary<string, string> stagedHashes;
        internal event Action Changed;
        internal event Action ReadyForApply;

        internal UpdateCoordinator(IUpdateEnv env, string basaltRoot, string storeDir)
        {
            this.env = env;
            this.basaltRoot = basaltRoot;
            this.storeDir = storeDir;
        }

        internal UpdateStatus Snapshot(string currentEngineVersion)
        {
            lock (sync)
            {
                if (!String.IsNullOrEmpty(currentEngineVersion))
                    status.InstalledVersion = currentEngineVersion;
                return status.Clone();
            }
        }

        internal Dictionary<string, string> GetStagedHashes()
        {
            lock (sync)
            {
                return stagedHashes == null ? null :
                    new Dictionary<string, string>(stagedHashes, StringComparer.OrdinalIgnoreCase);
            }
        }

        private bool PublishIfCurrent(long expectedGen, Action<UpdateStatus> mutate)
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

        private void Publish(Action<UpdateStatus> mutate)
        {
            lock (sync) { mutate(status); }
            var handler = Changed;
            if (handler != null) handler();
        }

        /// <summary>
        /// 取消当前正在进行的在线检查、本地解析或归档下载任务，并推进代数令牌使旧后台线程失效。
        /// </summary>
        internal void Cancel()
        {
            CancellationTokenSource current;
            lock (sync)
            {
                generation++;
                current = cts;
                cts = null;
                if (status.Phase == UpdatePhase.Checking || status.Phase == UpdatePhase.Preparing ||
                    status.Phase == UpdatePhase.NeedTrustConfirm)
                {
                    status.Phase = status.Candidate != null && status.Candidate.LocalZipPath == null
                        ? UpdatePhase.Available : UpdatePhase.Idle;
                    status.Percent = 0;
                    status.Message = "已取消更新预备";
                }
            }
            if (current != null) current.Cancel();
            var handler = Changed;
            if (handler != null) handler();
        }

        /// <summary>
        /// 异步拉取上游签名发布清单并与本机当前引擎版本比较。
        /// </summary>
        internal void BeginCheck(string installedVersion)
        {
            CancellationToken token;
            long myGen;
            lock (sync)
            {
                if (status.Phase == UpdatePhase.Checking || status.Phase == UpdatePhase.Preparing ||
                    status.Phase == UpdatePhase.Applying)
                    return;
                myGen = ++generation;
                if (cts != null) cts.Dispose();
                cts = new CancellationTokenSource();
                token = cts.Token;
                if (!String.IsNullOrEmpty(installedVersion)) status.InstalledVersion = installedVersion;
                status.Phase = UpdatePhase.Checking;
                status.Percent = 0;
                status.Message = "正在检查官方签名清单…";
            }
            var notify = Changed;
            if (notify != null) notify();

            ThreadPool.QueueUserWorkItem(delegate {
                try
                {
                    byte[] manifest = env.FetchSmall(ReleaseInstaller.LatestManifestUrl, 262144, token);
                    byte[] sigBytes = env.FetchSmall(ReleaseInstaller.LatestSignatureUrl, 16384, token);
                    string sigText = new UTF8Encoding(false, true).GetString(sigBytes);
                    ReleaseAsset asset = ReleaseInstaller.VerifyAndParseManifest(
                        manifest, sigText, Minisign.BasaltPublicKey);
                    token.ThrowIfCancellationRequested();

                    string current;
                    lock (sync)
                    {
                        if (generation != myGen) return;
                        current = status.InstalledVersion;
                    }
                    if (!String.IsNullOrEmpty(current) &&
                        ReleaseInstaller.CompareVersions(asset.Version, current) <= 0)
                    {
                        PublishIfCurrent(myGen, s => {
                            s.Phase = UpdatePhase.UpToDate;
                            s.TargetVersion = asset.Version;
                            s.TargetBytes = asset.Size;
                            s.Candidate = null;
                            s.Message = "当前已是最新版本 v" + current;
                        });
                        return;
                    }
                    PublishIfCurrent(myGen, s => {
                        s.Phase = UpdatePhase.Available;
                        s.TargetVersion = asset.Version;
                        s.TargetBytes = asset.Size;
                        s.Candidate = asset;
                        s.Message = "发现新版本 v" + asset.Version + "（" +
                            (asset.Size / 1048576.0).ToString("0.0", CultureInfo.InvariantCulture) + " MiB）";
                    });
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    PublishIfCurrent(myGen, s => {
                        s.Phase = UpdatePhase.Failed;
                        s.Message = "检查更新失败：" + ex.Message;
                    });
                }
            });
        }

        /// <summary>
        /// 在后台线程解析并核验本地 `.zip` 归档（不阻塞 UI 线程）：同目录存在有界 `release.json` + `.minisig` 时自动验签；缺失签名时转入显式确认。
        /// </summary>
        internal void SelectLocalArchive(string zipPath, string installedVersion)
        {
            if (String.IsNullOrWhiteSpace(zipPath)) return;
            CancellationToken token;
            long myGen;
            lock (sync)
            {
                if (status.Phase == UpdatePhase.Checking || status.Phase == UpdatePhase.Preparing ||
                    status.Phase == UpdatePhase.Applying)
                    return;
                myGen = ++generation;
                if (cts != null) cts.Dispose();
                cts = new CancellationTokenSource();
                token = cts.Token;
                if (!String.IsNullOrEmpty(installedVersion)) status.InstalledVersion = installedVersion;
                status.Phase = UpdatePhase.Checking;
                status.Percent = 0;
                status.Message = "正在核验本地归档元数据…";
            }
            var notify = Changed;
            if (notify != null) notify();

            ThreadPool.QueueUserWorkItem(delegate {
                try
                {
                    if (!File.Exists(zipPath)) throw new FileNotFoundException("找不到指定的本地归档文件");
                    var info = new FileInfo(zipPath);
                    if (info.Length <= 0 || info.Length > (1024L << 20))
                        throw new InvalidDataException("本地归档体积超出允许范围");
                    string folder = Path.GetDirectoryName(zipPath) ?? "";
                    string mfPath = Path.Combine(folder, "release.json");
                    string sigPath = Path.Combine(folder, "release.json.minisig");
                    token.ThrowIfCancellationRequested();

                    string currentVer;
                    lock (sync) { currentVer = status.InstalledVersion; }

                    if (File.Exists(mfPath) && File.Exists(sigPath))
                    {
                        if (new FileInfo(mfPath).Length > 262144 || new FileInfo(sigPath).Length > 16384)
                            throw new InvalidDataException("同目录签名清单文件体积超出安全上限");
                        ReleaseAsset signedAsset = ReleaseInstaller.VerifyAndParseManifest(
                            File.ReadAllBytes(mfPath), File.ReadAllText(sigPath, Encoding.UTF8), Minisign.BasaltPublicKey);
                        if (info.Length != signedAsset.Size)
                            throw new InvalidDataException("本地归档大小与同目录签名清单不一致");
                        if (!String.IsNullOrEmpty(currentVer) &&
                            ReleaseInstaller.CompareVersions(signedAsset.Version, currentVer) < 0)
                            throw new InvalidDataException("拒绝降级至旧版本 v" + signedAsset.Version);
                        signedAsset.LocalZipPath = zipPath;
                        token.ThrowIfCancellationRequested();

                        bool accepted = PublishIfCurrent(myGen, s => {
                            s.Phase = UpdatePhase.Available;
                            s.Candidate = signedAsset;
                            s.TargetVersion = signedAsset.Version;
                            s.TargetBytes = signedAsset.Size;
                        });
                        if (accepted) BeginPrepare(false);
                        return;
                    }

                    string version = ReleaseInstaller.ExtractVersionFromArchive(zipPath);
                    if (!String.IsNullOrEmpty(currentVer) &&
                        ReleaseInstaller.CompareVersions(version, currentVer) < 0)
                        throw new InvalidDataException("拒绝降级至旧版本 v" + version);
                    token.ThrowIfCancellationRequested();

                    var unsignedAsset = new ReleaseAsset {
                        Version = version,
                        Tag = "v" + version,
                        AssetName = info.Name,
                        Size = info.Length,
                        LocalZipPath = zipPath,
                        Signed = false
                    };
                    PublishIfCurrent(myGen, s => {
                        s.Phase = UpdatePhase.NeedTrustConfirm;
                        s.Candidate = unsignedAsset;
                        s.TargetVersion = version;
                        s.TargetBytes = info.Length;
                        s.Message = "同目录未附带 release.json.minisig，确认信任本地 v" + version + " 归档？";
                    });
                }
                catch (OperationCanceledException) { }
                catch (Exception ex)
                {
                    PublishIfCurrent(myGen, s => {
                        s.Phase = UpdatePhase.Failed;
                        s.Message = "本地归档校验未通过：" + ex.Message;
                    });
                }
            });
        }

        /// <summary>
        /// 异步执行阶段一：环境预检、下载（或读取已选本地包）、单句柄核验 SHA-256 并安全解压到独立代际 staging 目录。
        /// </summary>
        internal void BeginPrepare(bool confirmUnsignedLocal = false)
        {
            ReleaseAsset candidate;
            CancellationToken token;
            long myGen;
            lock (sync)
            {
                if (status.Candidate == null) return;
                if (status.Phase == UpdatePhase.NeedTrustConfirm && !confirmUnsignedLocal) return;
                if (status.Phase == UpdatePhase.Preparing || status.Phase == UpdatePhase.Applying) return;
                if (!String.IsNullOrEmpty(status.InstalledVersion) && status.Candidate.LocalZipPath == null &&
                    ReleaseInstaller.CompareVersions(status.Candidate.Version, status.InstalledVersion) <= 0)
                    return;
                myGen = ++generation;
                candidate = status.Candidate;
                if (cts != null) cts.Dispose();
                cts = new CancellationTokenSource();
                token = cts.Token;
                status.Phase = UpdatePhase.Preparing;
                status.Percent = 0;
                status.Message = candidate.LocalZipPath == null
                    ? "正在预检环境并下载 v" + candidate.Version + "…"
                    : "正在校验并解包本地 v" + candidate.Version + "…";
            }
            var notify = Changed;
            if (notify != null) notify();

            ThreadPool.QueueUserWorkItem(delegate {
                string opTag = myGen + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                string stageRoot = Path.Combine(storeDir, "staging");
                string zipTarget = candidate.LocalZipPath ??
                    Path.Combine(stageRoot, "basalt-v" + candidate.Version + "-" + opTag + ".zip");
                string unpackDir = Path.Combine(stageRoot, "v" + candidate.Version + "-" + opTag);
                string obsoleteStageDir = null;
                try
                {
                    ReleaseInstaller.PreflightEnvironment(env, basaltRoot, candidate.MinDriver);
                    token.ThrowIfCancellationRequested();

                    if (candidate.LocalZipPath == null)
                    {
                        env.DownloadFile(candidate.DownloadUrl, zipTarget, candidate.Size, pct => {
                            PublishIfCurrent(myGen, s => {
                                if (s.Phase == UpdatePhase.Preparing)
                                {
                                    s.Percent = Math.Min(92, pct);
                                    s.Message = "正在下载 v" + candidate.Version + " · " + pct + "%";
                                }
                            });
                        }, token);
                    }
                    token.ThrowIfCancellationRequested();

                    PublishIfCurrent(myGen, s => {
                        s.Percent = 95;
                        s.Message = candidate.Signed ? "正在单句柄核验 SHA-256 并安全解包…" : "正在安全解包至临时目录…";
                    });
                    var hashes = ReleaseInstaller.ExtractToStaging(
                        zipTarget, unpackDir, token, candidate.Signed ? candidate.Sha256 : null);

                    string stageEngine = Path.Combine(unpackDir, @"bin\basalt.exe");
                    string stageBinVer = env.ReadBinaryVersion(stageEngine, unpackDir);
                    if (!String.IsNullOrEmpty(stageBinVer) &&
                        ReleaseInstaller.CompareVersions(stageBinVer, candidate.Version) != 0)
                        throw new InvalidDataException("归档内引擎二进制实测版本（" + stageBinVer +
                            "）与声明版本（" + candidate.Version + "）不一致");

                    if (candidate.LocalZipPath == null && File.Exists(zipTarget))
                        try { File.Delete(zipTarget); } catch (IOException) { }

                    bool committed = false;
                    lock (sync)
                    {
                        if (!token.IsCancellationRequested && generation == myGen)
                        {
                            obsoleteStageDir = status.StagedDir;
                            stagedHashes = hashes;
                            status.Phase = UpdatePhase.ReadyToApply;
                            status.Percent = 100;
                            status.StagedDir = unpackDir;
                            status.Message = "v" + candidate.Version + " 已验证就绪，等待空闲切换";
                            committed = true;
                        }
                    }

                    if (!committed)
                    {
                        try { if (Directory.Exists(unpackDir)) Directory.Delete(unpackDir, true); } catch (IOException) { }
                        return;
                    }
                    if (!String.IsNullOrEmpty(obsoleteStageDir) &&
                        !String.Equals(obsoleteStageDir, unpackDir, StringComparison.OrdinalIgnoreCase))
                    {
                        try { if (Directory.Exists(obsoleteStageDir)) Directory.Delete(obsoleteStageDir, true); }
                        catch (IOException) { }
                    }

                    var ch = Changed;
                    if (ch != null) ch();
                    var ready = ReadyForApply;
                    if (ready != null) ready();
                }
                catch (OperationCanceledException)
                {
                    try { if (Directory.Exists(unpackDir)) Directory.Delete(unpackDir, true); } catch (IOException) { }
                    if (candidate.LocalZipPath == null && File.Exists(zipTarget))
                        try { File.Delete(zipTarget); } catch (IOException) { }
                }
                catch (Exception ex)
                {
                    try { if (Directory.Exists(unpackDir)) Directory.Delete(unpackDir, true); } catch (IOException) { }
                    if (candidate.LocalZipPath == null && File.Exists(zipTarget))
                        try { File.Delete(zipTarget); } catch (IOException) { }
                    PublishIfCurrent(myGen, s => {
                        s.Phase = UpdatePhase.Failed;
                        s.Percent = 0;
                        s.Message = ex.Message;
                    });
                }
            });
        }

        internal void MarkApplying()
        {
            Publish(s => {
                s.Phase = UpdatePhase.Applying;
                s.Message = "正在停止服务、备份并切换至 v" + s.TargetVersion + "…";
            });
        }

        internal void MarkDeferredBusy(string reason)
        {
            Publish(s => {
                if (s.Phase == UpdatePhase.Applying || s.Phase == UpdatePhase.ReadyToApply)
                {
                    s.Phase = UpdatePhase.ReadyToApply;
                    s.Message = "v" + s.TargetVersion + " 已就绪，" + reason;
                }
            });
        }

        internal void MarkSucceeded(string newVersion)
        {
            lock (sync)
            {
                generation++;
                stagedHashes = null;
                status.InstalledVersion = newVersion;
                status.Phase = UpdatePhase.Succeeded;
                status.StagedDir = null;
                status.Candidate = null;
                status.Message = "已成功升级至 Basalt v" + newVersion;
            }
            var handler = Changed;
            if (handler != null) handler();
        }

        internal void MarkApplyFailed(string message)
        {
            Publish(s => {
                s.Phase = UpdatePhase.Failed;
                s.Message = message;
            });
        }

        /// <summary>取消进行中的任务并释放令牌句柄。</summary>
        public void Dispose()
        {
            CancellationTokenSource current;
            lock (sync) { generation++; current = cts; cts = null; }
            if (current != null) { current.Cancel(); current.Dispose(); }
        }
    }
}
