using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Input;

namespace BasaltTray
{
    internal static partial class Tests
    {
        private const string RealV011Manifest =
"{\n" +
"  \"schema\": 1,\n" +
"  \"version\": \"0.11.0\",\n" +
"  \"tag\": \"v0.11.0\",\n" +
"  \"commit\": \"14a54d72362ff3c92d15acc19fd3054cf20bc3b6\",\n" +
"  \"min_driver\": 580,\n" +
"  \"assets\": [\n" +
"    {\n" +
"      \"name\": \"basalt-v0.11.0-linux-arm64.tar.gz\",\n" +
"      \"platform\": \"linux-arm64\",\n" +
"      \"size\": 108422552,\n" +
"      \"sha256\": \"bb0a8b880d118b54238ae6a092bdcb74f05839545360c92849776731c3321bdb\",\n" +
"      \"cuda_version\": \"13.0.2\"\n" +
"    },\n" +
"    {\n" +
"      \"name\": \"basalt-v0.11.0-linux-x64.tar.gz\",\n" +
"      \"platform\": \"linux-x64\",\n" +
"      \"size\": 111094181,\n" +
"      \"sha256\": \"393250d0c20e77e64867fb1edc11b9703d5d31d4ea129343b500070515854fdc\",\n" +
"      \"cuda_version\": \"13.0.2\"\n" +
"    },\n" +
"    {\n" +
"      \"name\": \"basalt-v0.11.0-windows-arm64.zip\",\n" +
"      \"platform\": \"windows-arm64\",\n" +
"      \"size\": 104911489,\n" +
"      \"sha256\": \"ea50cdd760b3433482ca5d22a0e5e05864d06523fc2e59cc18e4d6fd2f894dfc\",\n" +
"      \"cuda_version\": \"13.5.0\"\n" +
"    },\n" +
"    {\n" +
"      \"name\": \"basalt-v0.11.0-windows-x64.zip\",\n" +
"      \"platform\": \"windows-x64\",\n" +
"      \"size\": 106434979,\n" +
"      \"sha256\": \"9858b53058cb57808cb44b49049cc90360767dee3efe430eceeefa06fdb1db65\",\n" +
"      \"cuda_version\": \"13.0.2\"\n" +
"    }\n" +
"  ]\n" +
"}\n";

        private const string RealV011Minisig =
"untrusted comment: signature from minisign secret key\n" +
"RURhA2IaIZdjqvSfVpRYZF15Mdxx6Z6SLMzL8t1QDcWnTHhCr7TY2GMgUaXHLbt9Jbr4SEl5FuHaDDHeIxafPCWGzQjdxOHgfAU=\n" +
"trusted comment: basalt v0.11.0\n" +
"tgbZKspdwoH7VrInNTE9vBtRoQv9AHzrgWTRz19/znHZRMdmugf3y6Z5dOk8rKp2v2w4/SiiUGDYgthxxGvmBA==\n";

        private static byte[] FromHex(string hex)
        {
            var bytes = new byte[hex.Length / 2];
            for (int i = 0; i < bytes.Length; i++)
                bytes[i] = Byte.Parse(hex.Substring(i * 2, 2), NumberStyles.HexNumber, CultureInfo.InvariantCulture);
            return bytes;
        }

        private static string HexOf(byte[] bytes)
        {
            var sb = new StringBuilder(bytes.Length * 2);
            for (int i = 0; i < bytes.Length; i++)
                sb.Append(bytes[i].ToString("x2", CultureInfo.InvariantCulture));
            return sb.ToString();
        }

        private static void CryptoVectors()
        {
            // RFC 7693 BLAKE2b-512 官方标准向量
            Check(HexOf(Blake2b.Hash512(new byte[0])) ==
                "786a02f742015903c6c6fd852552d272912f4740e15847618a86e217f71f5419" +
                "d25e1031afee585313896444934eb04b903a685b1448b755d56f701afe9be2ce", "BLAKE2b-512 空串向量");
            Check(HexOf(Blake2b.Hash512(Encoding.ASCII.GetBytes("abc"))) ==
                "ba80a53f981c4d0d6a2797b69f12f6e94c212f14685ac4b74b12bb6fdbffa2d1" +
                "7d87c5392aab792dc252d5de4533cc9518d38aa8dbf1925ab92386edd4009923", "BLAKE2b-512 abc 向量");
            var longMsg = new byte[300];
            for (int i = 0; i < longMsg.Length; i++) longMsg[i] = (byte)(i & 0xff);
            Check(Blake2b.Hash512(longMsg).Length == 64, "BLAKE2b-512 多分块哈希");

            // RFC 8032 §7.1 Ed25519 Test 1 (空消息) 与 Test 2 (0x72)
            byte[] pk1 = FromHex("d75a980182b10ab7d54bfed3c964073a0ee172f3daa62325af021a68f707511a");
            byte[] sig1 = FromHex("e5564300c360ac729086e2cc806e828a84877f1eb8e5d974d873e06522490155" +
                                  "5fb8821590a33bacc61e39701cf9b46bd25bf5f0595bbe24655141438e7a100b");
            Check(Ed25519.Verify(pk1, new byte[0], sig1), "RFC 8032 Ed25519 向量 1");
            Check(!Ed25519.Verify(pk1, new byte[] { 0 }, sig1), "Ed25519 消息变更拒绝");

            byte[] pk2 = FromHex("3d4017c3e843895a92b70aa74d1b7ebc9c982ccf2ec4968cc0cd55f12af4660c");
            byte[] sig2 = FromHex("92a009a9f0d4cab8720e820b5f642540a2b27b5416503f8fb3762223ebdb69da" +
                                  "085ac1e43e15996e458f3613d0f11d8c387b2eaeb4302aeeb00d291612bb0c00");
            Check(Ed25519.Verify(pk2, new byte[] { 0x72 }, sig2), "RFC 8032 Ed25519 向量 2");

            var badS = (byte[])sig2.Clone();
            for (int i = 32; i < 64; i++) badS[i] = 0xff;
            Check(!Ed25519.Verify(pk2, new byte[] { 0x72 }, badS), "Ed25519 拒绝 S >= L 延展性签名");

            // 真实 Basalt v0.11.0 官方签名清单校验与篡改反例
            byte[] mfBytes = Encoding.UTF8.GetBytes(RealV011Manifest);
            ReleaseAsset asset = ReleaseInstaller.VerifyAndParseManifest(mfBytes, RealV011Minisig, Minisign.BasaltPublicKey);
            Check(asset.Version == "0.11.0" && asset.Tag == "v0.11.0" && asset.MinDriver == 580 &&
                asset.AssetName == "basalt-v0.11.0-windows-x64.zip" && asset.Size == 106434979L &&
                asset.Sha256 == "9858b53058cb57808cb44b49049cc90360767dee3efe430eceeefa06fdb1db65",
                "真实 Basalt v0.11.0 清单双层验签与解析");

            byte[] tamperedMf = Encoding.UTF8.GetBytes(RealV011Manifest.Replace("9858b530", "0058b530"));
            Reject<InvalidDataException>(() => ReleaseInstaller.VerifyAndParseManifest(
                tamperedMf, RealV011Minisig, Minisign.BasaltPublicKey), "清单哈希被篡改拒绝");

            string tamperedComment = RealV011Minisig.Replace("basalt v0.11.0", "basalt v0.12.0");
            Reject<InvalidDataException>(() => ReleaseInstaller.VerifyAndParseManifest(
                mfBytes, tamperedComment, Minisign.BasaltPublicKey), "受信任注释被篡改拒绝");

            Check(ReleaseInstaller.CompareVersions("0.11.0", "0.10.0") > 0 &&
                ReleaseInstaller.CompareVersions("v0.10.0", "0.10.0") == 0 &&
                ReleaseInstaller.CompareVersions("0.9.4", "0.10.0") < 0, "语义化版本比较");
        }

        private sealed class FakeUpdateEnv : IUpdateEnv
        {
            internal readonly Dictionary<string, byte[]> Http = new Dictionary<string, byte[]>(StringComparer.Ordinal);
            internal readonly List<string> Commands = new List<string>();
            internal int? Driver = 581;
            internal string UvPath;
            internal long FreeSpace = 10L << 30;
            internal string FailStepSubstring;

            public byte[] FetchSmall(string url, int maxBytes, CancellationToken cancel)
            {
                byte[] data;
                if (!Http.TryGetValue(url, out data)) throw new IOException("404 " + url);
                if (data.Length > maxBytes) throw new InvalidDataException("超出上限");
                return data;
            }

            public void DownloadFile(string url, string destination, long expectedBytes, Action<int> onProgress, CancellationToken cancel)
            {
                byte[] data;
                if (!Http.TryGetValue(url, out data)) throw new IOException("404 " + url);
                if (data.Length != expectedBytes) throw new InvalidDataException("字节数不符");
                Directory.CreateDirectory(Path.GetDirectoryName(destination));
                if (onProgress != null) onProgress(50);
                File.WriteAllBytes(destination, data);
                if (onProgress != null) onProgress(100);
            }

            public int? ReadNvidiaDriverMajor() { return Driver; }
            public string FindUvExecutable() { return UvPath; }
            public long GetAvailableFreeBytes(string directory) { return FreeSpace; }

            public void RunChecked(string exe, string arguments, string workingDirectory, int timeoutMs, string stepLabel)
            {
                string record = stepLabel + ": " + Path.GetFileName(exe) + " " + arguments;
                Commands.Add(record);
                if (!String.IsNullOrEmpty(FailStepSubstring) &&
                    stepLabel.IndexOf(FailStepSubstring, StringComparison.Ordinal) >= 0)
                    throw new InvalidOperationException(stepLabel + "未通过（退出码 1）");
            }
        }

        private static void WriteZip(string zipPath, string prefix, Dictionary<string, string> entries)
        {
            Directory.CreateDirectory(Path.GetDirectoryName(zipPath));
            if (File.Exists(zipPath)) File.Delete(zipPath);
            using (var fs = new FileStream(zipPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var archive = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                foreach (var kv in entries)
                {
                    string name = String.IsNullOrEmpty(prefix) ? kv.Key : prefix + "/" + kv.Key;
                    var entry = archive.CreateEntry(name);
                    using (var writer = new StreamWriter(entry.Open(), new UTF8Encoding(false)))
                        writer.Write(kv.Value);
                }
            }
        }

        private static void ArchiveSecurityScenarios(string sandbox)
        {
            string goodZip = Path.Combine(sandbox, "basalt-v0.11.0-windows-x64.zip");
            WriteZip(goodZip, "basalt-v0.11.0-windows-x64", new Dictionary<string, string> {
                { "bin/basalt.exe", "EXE-0.11.0" },
                { "bin/basalt-vision.exe", "VISION-0.11.0" },
                { "pyproject.toml", "[project]\nname='basalt'\n" },
                { "uv.lock", "lock-0.11.0" },
                { "serve/server.py", "# server 0.11.0" },
                { "serve/new_v11.py", "# added in 0.11.0" }
            });
            Check(ReleaseInstaller.ExtractVersionFromArchive(goodZip) == "0.11.0", "本地包名提取版本号");
            string stage = Path.Combine(sandbox, "stage-good");
            var map = ReleaseInstaller.ExtractToStaging(goodZip, stage, CancellationToken.None);
            Check(map.Count == 6 && File.Exists(Path.Combine(stage, @"bin\basalt.exe")), "剥离单顶层目录解压");

            string slipZip = Path.Combine(sandbox, "slip.zip");
            WriteZip(slipZip, "basalt-v0.11.0-windows-x64", new Dictionary<string, string> {
                { "bin/basalt.exe", "1" }, { "pyproject.toml", "1" }, { "uv.lock", "1" }, { "serve/server.py", "1" },
                { "../outside.txt", "evil" }
            });
            Reject<InvalidDataException>(() => ReleaseInstaller.ExtractToStaging(
                slipZip, Path.Combine(sandbox, "stage-slip"), CancellationToken.None), "拦截 Zip Slip 路径穿越");

            string protectedZip = Path.Combine(sandbox, "protected.zip");
            WriteZip(protectedZip, "basalt-v0.11.0-windows-x64", new Dictionary<string, string> {
                { "bin/basalt.exe", "1" }, { "pyproject.toml", "1" }, { "uv.lock", "1" }, { "serve/server.py", "1" },
                { "basalt_config.json", "{}" }
            });
            Reject<InvalidDataException>(() => ReleaseInstaller.ExtractToStaging(
                protectedZip, Path.Combine(sandbox, "stage-prot"), CancellationToken.None), "禁止归档覆盖用户 basalt_config.json");

            string incompleteZip = Path.Combine(sandbox, "incomplete.zip");
            WriteZip(incompleteZip, "basalt-v0.11.0-windows-x64", new Dictionary<string, string> {
                { "pyproject.toml", "1" }, { "uv.lock", "1" }, { "serve/server.py", "1" }
            });
            Reject<InvalidDataException>(() => ReleaseInstaller.ExtractToStaging(
                incompleteZip, Path.Combine(sandbox, "stage-inc"), CancellationToken.None), "缺少核心引擎二进制拒绝");
        }

        private static void UpgradeAndRollbackScenarios(string sandbox)
        {
            string basaltRoot = Path.Combine(sandbox, "BasaltRoot");
            string storeDir = Path.Combine(sandbox, "TrayStore");
            Directory.CreateDirectory(Path.Combine(basaltRoot, "bin"));
            Directory.CreateDirectory(Path.Combine(basaltRoot, "serve"));
            Directory.CreateDirectory(Path.Combine(basaltRoot, "models"));

            // 布置模拟的 v0.10.0 现场，包含必须受保护的 FFmpeg/cuBLAS DLL、用户配置、模型权重与手改文件
            File.WriteAllText(Path.Combine(basaltRoot, @"bin\basalt.exe"), "EXE-0.10.0");
            File.WriteAllText(Path.Combine(basaltRoot, @"bin\basalt-vision.exe"), "VISION-0.10.0");
            File.WriteAllText(Path.Combine(basaltRoot, @"bin\avcodec-62.dll"), "USER-FFMPEG-DLL");
            File.WriteAllText(Path.Combine(basaltRoot, @"bin\cublas64_13.dll"), "USER-CUBLAS-DLL");
            File.WriteAllText(Path.Combine(basaltRoot, "basalt_config.json"), "{\"version\":2}");
            File.WriteAllText(Path.Combine(basaltRoot, "Basalt.ico"), "ICON");
            File.WriteAllText(Path.Combine(basaltRoot, @"models\qwen4.basalt"), "WEIGHTS");
            File.WriteAllText(Path.Combine(basaltRoot, "pyproject.toml"), "TOML-0.10.0");
            File.WriteAllText(Path.Combine(basaltRoot, "uv.lock"), "LOCK-0.10.0");
            File.WriteAllText(Path.Combine(basaltRoot, @"serve\server.py"), "SERVER-0.10.0");
            File.WriteAllText(Path.Combine(basaltRoot, @"serve\removed_in_11.py"), "OLD-MANAGED");
            File.WriteAllText(Path.Combine(basaltRoot, @"serve\user_edited.py"), "USER-MODIFIED-CONTENT");

            // 写入旧版备份清单，测试首次升级推导受管清单并保护用户手改文件
            string prevBackup = Path.Combine(basaltRoot, @"backups\v0.9.0-before-0.10.0-20261220-221600");
            Directory.CreateDirectory(prevBackup);
            var js = new JavaScriptSerializer();
            File.WriteAllText(Path.Combine(prevBackup, "manifest.json"), js.Serialize(new {
                from = "0.9.0",
                to = "0.10.0",
                files = new Dictionary<string, string> {
                    { "bin/basalt.exe", "old" },
                    { "serve/removed_in_11.py", "old" }
                },
                added = new[] { "bin/basalt-vision.exe" }
            }));

            string uvExe = Path.Combine(sandbox, "uv.exe");
            File.WriteAllText(uvExe, "stub");
            var env = new FakeUpdateEnv { UvPath = uvExe, Driver = 575 };
            Reject<InvalidOperationException>(() => ReleaseInstaller.PreflightEnvironment(env, basaltRoot, 580),
                "显卡驱动低于 min_driver 在停服前拦截");
            env.Driver = 585;

            // 准备 v0.11.0 staging 目录
            string zip11 = Path.Combine(sandbox, "basalt-v0.11.0-windows-x64.zip");
            WriteZip(zip11, "basalt-v0.11.0-windows-x64", new Dictionary<string, string> {
                { "bin/basalt.exe", "EXE-0.11.0" },
                { "bin/basalt-vision.exe", "VISION-0.11.0" },
                { "pyproject.toml", "TOML-0.11.0" },
                { "uv.lock", "LOCK-0.11.0" },
                { "serve/server.py", "SERVER-0.11.0" },
                { "serve/added_in_11.py", "NEW-0.11.0" }
            });
            string stage11 = Path.Combine(storeDir, @"staging\v0.11.0");
            var hashes11 = ReleaseInstaller.ExtractToStaging(zip11, stage11, CancellationToken.None);

            // 测试服务停止/重启控制与升级期间的状态互锁和暂停状态继承
            var r = new Rig();
            r.Data.EngineVersion = "0.10.0";
            r.DiskVersion = "0.10.0";
            Check(r.Look().Data.EngineVersion == "0.10.0" && r.Look().CanManageService, "在线空闲允许管理服务");

            // 忙碌与 ComfyUI 交接时拒绝停止、重启或应用升级
            r.Data.Busy = true;
            string deferred;
            var busyView = r.Engine.ApplyStagedUpdate(env, basaltRoot, Path.Combine(basaltRoot, "basalt_config.json"),
                "0.11.0", stage11, hashes11, out deferred);
            Check(busyView.Mode == Mode.Busy && deferred != null && r.Stops == 0 && Directory.Exists(stage11),
                "推理进行中不打断服务并保留就绪 staging 目录");
            r.Data.Busy = false;

            r.Occupied = true;
            var handoffView = r.Engine.ApplyStagedUpdate(env, basaltRoot, Path.Combine(basaltRoot, "basalt_config.json"),
                "0.11.0", stage11, hashes11, out deferred);
            Check(handoffView.Mode == Mode.Handoff && deferred != null && r.Stops == 0,
                "ComfyUI 接管期间不抢占升级");
            r.Occupied = false;

            // 验证停止服务与重启服务
            var stopped = r.Run(r.Look().WithAction(ActionKind.Stop));
            Check(stopped.Mode == Mode.Offline && r.Stops == 1 && stopped.Data.EngineVersion == "0.10.0",
                "停止服务后进入离线且仍保留已知引擎版本号");
            r.OnStart = () => { r.Data.Instance = "server-10-restarted"; r.Data.EngineVersion = r.DiskVersion; r.Data.Loaded = false; };
            r.Run(r.Look());
            Check(r.Look().Mode == Mode.Cold && r.Starts == 1, "启动回到按需待命");
            var restarted = r.Run(r.Look().WithAction(ActionKind.Restart));
            Check(restarted.Mode == Mode.Cold && r.Stops == 2 && r.Starts == 2 &&
                restarted.Data.Instance == "server-10-restarted", "一键重启服务重读配置");

            // 先由本托盘暂停服务，再执行 0.10.0 -> 0.11.0 升级，验证升级后保持本托盘暂停态！
            var pausedBefore = PauseAndMeasure(r);
            Check(pausedBefore.Mode == Mode.Paused, "升级前处于本机暂停态");
            r.OnStart = () => {
                r.DiskVersion = "0.11.0";
                r.Data.Instance = "server-11";
                r.Data.EngineVersion = "0.11.0";
                r.Data.Loaded = false;
                r.Data.Paused = false;
            };
            var upgraded = r.Engine.ApplyStagedUpdate(env, basaltRoot, Path.Combine(basaltRoot, "basalt_config.json"),
                "0.11.0", stage11, hashes11, out deferred);
            Check(deferred == null && upgraded.Mode == Mode.Paused && upgraded.Action == ActionKind.Resume &&
                upgraded.Data.EngineVersion == "0.11.0", "升级成功并继承升级前的本托盘暂停状态");
            Check(File.ReadAllText(Path.Combine(basaltRoot, @"bin\basalt.exe")) == "EXE-0.11.0" &&
                File.Exists(Path.Combine(basaltRoot, @"serve\added_in_11.py")) &&
                !File.Exists(Path.Combine(basaltRoot, @"serve\removed_in_11.py")),
                "新文件写入且废弃受管文件已清理");
            Check(File.ReadAllText(Path.Combine(basaltRoot, @"bin\avcodec-62.dll")) == "USER-FFMPEG-DLL" &&
                File.ReadAllText(Path.Combine(basaltRoot, @"bin\cublas64_13.dll")) == "USER-CUBLAS-DLL" &&
                File.ReadAllText(Path.Combine(basaltRoot, "basalt_config.json")) == "{\"version\":2}" &&
                File.ReadAllText(Path.Combine(basaltRoot, "Basalt.ico")) == "ICON" &&
                File.ReadAllText(Path.Combine(basaltRoot, @"models\qwen4.basalt")) == "WEIGHTS" &&
                File.ReadAllText(Path.Combine(basaltRoot, @"serve\user_edited.py")) == "USER-MODIFIED-CONTENT",
                "第三方 FFmpeg/cuBLAS DLL、配置、模型权重及非清单用户文件 100% 完好保留");

            // 跨引擎版本升级后旧版释放量不再冒充新版占用，验证须经显式确认后正常恢复
            Check(r.Look().Risk == ResumeRisk.UnknownRelease && r.Run(r.Look()).Mode == Mode.Paused &&
                r.Run(r.Look().ConfirmResume()).Mode == Mode.Ready, "跨版本继承暂停要求确认释放风险后正常恢复");
            string zip12 = Path.Combine(sandbox, "basalt-v0.12.0-windows-x64.zip");
            WriteZip(zip12, "basalt-v0.12.0-windows-x64", new Dictionary<string, string> {
                { "bin/basalt.exe", "BROKEN-0.12.0" },
                { "bin/basalt-vision.exe", "BROKEN-VISION-0.12.0" },
                { "pyproject.toml", "TOML-0.12.0" },
                { "uv.lock", "LOCK-0.12.0" },
                { "serve/server.py", "SERVER-0.12.0" },
                { "serve/only_in_12.py", "SHOULD-BE-ROLLED-BACK" }
            });
            string stage12 = Path.Combine(storeDir, @"staging\v0.12.0");
            var hashes12 = ReleaseInstaller.ExtractToStaging(zip12, stage12, CancellationToken.None);

            // 写入了 release-files.json 到 r.Store (Drive)，保持一致以便测试 removed 文件还原
            File.Copy(Path.Combine(r.Store.DirectoryPath, "release-files.json"),
                Path.Combine(storeDir, "release-files.json"), true);

            env.FailStepSubstring = "新版运行环境诊断";
            r.OnStart = () => {
                r.DiskVersion = "0.11.0";
                r.Data.Instance = "server-11-restored";
                r.Data.EngineVersion = "0.11.0";
                r.Data.Loaded = false;
                r.Data.Paused = false;
            };
            bool rolledBack = false;
            try
            {
                r.Engine.ApplyStagedUpdate(env, basaltRoot, Path.Combine(basaltRoot, "basalt_config.json"),
                    "0.12.0", stage12, hashes12, out deferred);
            }
            catch (InvalidOperationException ex)
            {
                rolledBack = ex.Message.Contains("自动回滚至 v0.11.0");
            }
            Check(rolledBack, "doctor 失败触发确定性自动回滚报告");
            Check(File.ReadAllText(Path.Combine(basaltRoot, @"bin\basalt.exe")) == "EXE-0.11.0" &&
                File.ReadAllText(Path.Combine(basaltRoot, "uv.lock")) == "LOCK-0.11.0" &&
                File.Exists(Path.Combine(basaltRoot, @"serve\added_in_11.py")) &&
                !File.Exists(Path.Combine(basaltRoot, @"serve\only_in_12.py")) &&
                File.ReadAllText(Path.Combine(basaltRoot, @"bin\avcodec-62.dll")) == "USER-FFMPEG-DLL" &&
                r.Look().Data.Online && r.Look().Data.EngineVersion == "0.11.0",
                "回滚后所有受管文件、新增文件清理、外部 DLL 与在线服务均 100% 恢复至 v0.11.0");

            string trackedInDrive = Path.Combine(r.Store.DirectoryPath, "release-files.json");
            if (File.Exists(trackedInDrive)) File.Delete(trackedInDrive);
        }

        private static void DiagnosticsAndGpuCounterScenarios(string sandbox)
        {
            var pids = new HashSet<int> { 12104, 27180 };
            Check(Basalt.MatchesGpuCounterInstance("pid_12104_luid_0x00000000_0x0001599E_phys_0", pids) &&
                Basalt.MatchesGpuCounterInstance("pid_27180_luid_0x00000000_0x000199B1_phys_1", pids),
                "匹配多物理适配器与子进程专用显存实例");
            Check(!Basalt.MatchesGpuCounterInstance("pid_99999_luid_0x00000000_0x0001599E_phys_0", pids) &&
                !Basalt.MatchesGpuCounterInstance("pid_12104_luid_0x00000000_0x0001599E_phys_0_eng_0", pids),
                "拒绝非目标进程与非物理适配器后缀");

            var raw = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(
                "{\"service\":\"basalt\",\"engine\":\"0.10.0\",\"started\":1500,\"model\":\"m1\",\"loaded\":false," +
                "\"loading\":false,\"activity\":{\"requests\":1,\"in_flight\":0,\"last_request_at\":0}," +
                "\"vision\":{\"enabled\":true,\"available\":false,\"error\":\"missing FFmpeg\"}," +
                "\"startup\":{\"state\":\"ready\",\"failed\":[{\"model\":\"m2\",\"error\":\"bad weights\"}]}," +
                "\"models\":[{\"id\":\"m1\",\"created\":1500,\"status\":{\"value\":\"unloaded\"},\"context_length\":8192," +
                "\"architecture\":{\"input_modalities\":[\"text\",\"image\",\"video\"]}}," +
                "{\"id\":\"m2\",\"created\":1501,\"status\":{\"value\":\"failed\"},\"context_length\":4096}]}");
            Snapshot parsed = Basalt.Parse(raw, "10-20");
            Check(parsed.EngineVersion == "0.10.0" && parsed.VisionWarning == "missing FFmpeg" &&
                parsed.Find("m1").Video && parsed.Find("m2").Error == "bad weights",
                "解析引擎版本、视频模态、视觉警告与模型启动错误");

            string logHome = Path.Combine(sandbox, "LogHome");
            for (int i = 0; i < 15; i++)
                ErrorLog.Record(logHome, "操作", ErrorCode.ServiceControlFault, new InvalidDataException("不落盘的内部详情 " + i));
            string logPath = Path.Combine(logHome, "last-error.txt");
            string[] lines = File.ReadAllLines(logPath, Encoding.UTF8);
            Check(lines.Length == 10 && new FileInfo(logPath).Length <= 2048 &&
                lines[9].Contains("ServiceControlFault") && !File.ReadAllText(logPath).Contains("不落盘"),
                "定长 10 条环形错误码日志且不泄露异常消息正文");
        }

        private static void MaintenanceFlyoutScenarios()
        {
            Directory.CreateDirectory(Path.Combine(Dir, "previews"));
            var f = new Flyout();
            var win = f.Window;
            win.ShowActivated = false;
            win.Topmost = false;
            win.Opacity = 0; win.Left = -5000; win.Top = -5000;
            try
            {
                var snap = new Snapshot {
                    Instance = "srv-1", Model = "qwen4-35b-a3b", EngineVersion = "0.10.0",
                    Loaded = true, Used = 22647, Total = 24463, Temperature = 53
                };
                var ready = new View(Mode.Ready, ActionKind.Pause, snap, "约 25 分钟后自动卸载");
                View executed = null;
                int checks = 0, starts = 0, cancels = 0;
                f.Execute += v => executed = v;
                f.CheckUpdate += () => checks++;
                f.StartUpdate += () => starts++;
                f.CancelUpdate += () => cancels++;

                f.Theme(false);
                f.UpdateOptions(30, true);
                f.UpdateUpgrade(new UpdateStatus { InstalledVersion = "0.10.0", Phase = UpdatePhase.Idle });
                f.Display(ready);
                win.Show();

                // 验证三个抽屉手风琴互斥展开与 Esc 归还焦点
                Click(f.Part<Button>("IdleMenu"));
                Check(f.Part<Border>("Options").IsVisible && !f.Part<Border>("ServiceBox").IsVisible, "展开空闲时长");
                Click(f.Part<Button>("ServiceMenu"));
                Check(!f.Part<Border>("Options").IsVisible && f.Part<Border>("ServiceBox").IsVisible, "手风琴切换至服务管理");
                Keyboard.ClearFocus();
                Capture(f, "light-service");
                f.Theme(true);
                Capture(f, "dark-service");

                PressEscape(win);
                Check(!f.Part<Border>("ServiceBox").IsVisible && f.Part<Button>("ServiceMenu").IsKeyboardFocused,
                    "Esc 收起服务管理并归还焦点");

                Click(f.Part<Button>("ServiceMenu"));
                Click(f.Part<Button>("RestartService"));
                Check(executed != null && executed.Action == ActionKind.Restart && !f.Part<Border>("ServiceBox").IsVisible,
                    "提交重启服务意图并收起子面板");
                f.Display(ready, ActionKind.Restart);
                CheckAction(f, "重启中", "重启中", "正在重启服务…", false);
                Check(!f.Part<Button>("ServiceMenu").IsEnabled && !f.Part<Button>("Quit").IsEnabled, "重启期间互锁");

                // 验证版本更新面板：发现新版、下载进度与双外观渲染
                f.Display(ready);
                Click(f.Part<Button>("UpdateMenu"));
                Check(f.Part<Border>("UpdateBox").IsVisible, "展开版本更新抽屉");
                Click(f.Part<Button>("UpdatePrimary"));
                Check(checks == 1, "触发在线检查更新");

                f.UpdateUpgrade(new UpdateStatus {
                    InstalledVersion = "0.10.0",
                    TargetVersion = "0.11.0",
                    TargetBytes = 106434979L,
                    Phase = UpdatePhase.Available,
                    Message = "发现新版本 v0.11.0（101.5 MiB）"
                });
                Check(f.Part<TextBlock>("EngineVersionText").Text == "可升 v0.11.0" &&
                    (string)f.Part<Button>("UpdatePrimary").Content == "升级至 v0.11.0", "展示可升级版本");
                f.Theme(false);
                Keyboard.ClearFocus();
                Capture(f, "light-update");
                f.Theme(true);
                Capture(f, "dark-update");

                Click(f.Part<Button>("UpdatePrimary"));
                Check(starts == 1, "触发下载升级");

                f.UpdateUpgrade(new UpdateStatus {
                    InstalledVersion = "0.10.0",
                    TargetVersion = "0.11.0",
                    Phase = UpdatePhase.Preparing,
                    Percent = 58,
                    Message = "正在下载 v0.11.0 · 58%"
                });
                win.UpdateLayout();
                Check(f.Part<Grid>("UpdateProgressRail").IsVisible &&
                    f.Part<Border>("UpdateProgressBar").Width > 150 &&
                    (string)f.Part<Button>("UpdateSecondary").Content == "取消", "展示下载进度条与取消入口");
                Keyboard.ClearFocus();
                Capture(f, "dark-update-progress");
                Click(f.Part<Button>("UpdateSecondary"));
                Check(cancels == 1, "可取消后台下载");
            }
            finally { f.AllowClose = true; win.Close(); }
        }

        private static void UpdaterScenarios()
        {
            string sandbox = Path.Combine(Drive, "updater-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(sandbox);
            try
            {
                CryptoVectors();
                ArchiveSecurityScenarios(sandbox);
                UpgradeAndRollbackScenarios(sandbox);
                DiagnosticsAndGpuCounterScenarios(sandbox);
                MaintenanceFlyoutScenarios();
            }
            finally
            {
                if (Directory.Exists(sandbox)) Directory.Delete(sandbox, true);
            }
        }
    }
}
