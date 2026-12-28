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
            Check(HexOf(Blake2b.Hash512(new byte[0])) ==
                "786a02f742015903c6c6fd852552d272912f4740e15847618a86e217f71f5419" +
                "d25e1031afee585313896444934eb04b903a685b1448b755d56f701afe9be2ce", "BLAKE2b-512 空串向量");
            Check(HexOf(Blake2b.Hash512(Encoding.ASCII.GetBytes("abc"))) ==
                "ba80a53f981c4d0d6a2797b69f12f6e94c212f14685ac4b74b12bb6fdbffa2d1" +
                "7d87c5392aab792dc252d5de4533cc9518d38aa8dbf1925ab92386edd4009923", "BLAKE2b-512 abc 向量");
            var longMsg = new byte[300];
            for (int i = 0; i < longMsg.Length; i++) longMsg[i] = (byte)(i & 0xff);
            Check(Blake2b.Hash512(longMsg).Length == 64, "BLAKE2b-512 多分块哈希");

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
            internal ManualResetEvent DownloadGate;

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
                if (DownloadGate != null) DownloadGate.WaitOne(3000);
                cancel.ThrowIfCancellationRequested();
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

            public string ReadBinaryVersion(string engineExe, string workingDirectory)
            {
                if (!File.Exists(engineExe)) return "";
                string content = File.ReadAllText(engineExe).Trim();
                int idx = content.IndexOf("EXE-", StringComparison.Ordinal);
                return idx >= 0 ? content.Substring(idx + 4) : "";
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
            string goodSha = Minisign.Sha256File(goodZip);
            string stage = Path.Combine(sandbox, "stage-good");
            var map = ReleaseInstaller.ExtractToStaging(goodZip, stage, CancellationToken.None, goodSha);
            Check(map.Count == 6 && File.Exists(Path.Combine(stage, @"bin\basalt.exe")), "单句柄 SHA-256 核验并剥离顶层目录解压");

            Reject<InvalidDataException>(() => ReleaseInstaller.ExtractToStaging(
                goodZip, Path.Combine(sandbox, "stage-badsha"), CancellationToken.None,
                new String('0', 64)), "单句柄归档 SHA-256 不符拒绝解包");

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
            Directory.CreateDirectory(Path.Combine(basaltRoot, "bin"));
            Directory.CreateDirectory(Path.Combine(basaltRoot, "serve"));
            Directory.CreateDirectory(Path.Combine(basaltRoot, "models"));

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
            File.WriteAllText(Path.Combine(basaltRoot, @"serve\historical_user_edited.py"), "USER-MODIFIED-AFTER-0.9");

            // 即使历史备份清单曾记录 historical_user_edited.py，在缺少可信原始摘要 release-files.json 时也绝不盲删用户文件
            string prevBackup = Path.Combine(basaltRoot, @"backups\v0.9.0-before-0.10.0-20261220-221600");
            Directory.CreateDirectory(prevBackup);
            var js = new JavaScriptSerializer();
            File.WriteAllText(Path.Combine(prevBackup, "manifest.json"), js.Serialize(new {
                from = "0.9.0",
                to = "0.10.0",
                files = new Dictionary<string, string> {
                    { "bin/basalt.exe", "old" },
                    { "serve/historical_user_edited.py", "old" }
                }
            }));

            string uvExe = Path.Combine(sandbox, "uv.exe");
            File.WriteAllText(uvExe, "stub");
            var env = new FakeUpdateEnv { UvPath = uvExe, Driver = 575 };
            Reject<InvalidOperationException>(() => ReleaseInstaller.PreflightEnvironment(env, basaltRoot, 580),
                "显卡驱动低于 min_driver 在停服前拦截");
            env.Driver = 585;

            // 构造包含同名 bin/avcodec-62.dll 的归档，验证第三方运行库即使同名也不被覆盖！
            string zip11 = Path.Combine(sandbox, "basalt-v0.11.0-windows-x64.zip");
            WriteZip(zip11, "basalt-v0.11.0-windows-x64", new Dictionary<string, string> {
                { "bin/basalt.exe", "EXE-0.11.0" },
                { "bin/basalt-vision.exe", "VISION-0.11.0" },
                { "bin/avcodec-62.dll", "ARCHIVE-CONFLICT-DLL" },
                { "pyproject.toml", "TOML-0.11.0" },
                { "uv.lock", "LOCK-0.11.0" },
                { "serve/server.py", "SERVER-0.11.0" },
                { "serve/added_in_11.py", "NEW-0.11.0" },
                { "serve/user_will_edit_in_11.py", "ORIGINAL-11" }
            });

            var r = new Rig();
            r.Data.EngineVersion = "0.10.0";
            r.DiskVersion = "0.10.0";
            string storeDir = r.Store.DirectoryPath;
            string stage11 = Path.Combine(storeDir, @"staging\v0.11.0");
            var hashes11 = ReleaseInstaller.ExtractToStaging(zip11, stage11, CancellationToken.None);

            // 测试停服前恰好进入推理（Pause 返回 busy）：① Resume 唤醒正常则保持运行；② Resume 通信故障则保存 Pending 凭据不变 External
            r.DuringPause = () => { r.Data.Busy = true; r.Data.InFlight = 1; };
            Reject<InvalidOperationException>(() => r.Run(r.Look().WithAction(ActionKind.Stop)),
                "停服瞬间进入推理则自动唤醒并取消停止");
            Check(!r.Data.Paused && r.Stops == 0 && r.Resumes == 1, "已自动唤醒不留无主暂停");
            r.Data.Busy = false; r.Data.InFlight = 0;

            r.FailResume = true;
            r.DuringPause = () => { r.Data.Busy = true; r.Data.InFlight = 1; };
            Reject<IOException>(() => r.Run(r.Look().WithAction(ActionKind.Stop)),
                "唤醒亦失败时向上报告通信故障");
            Check(r.Store.Owner != null && r.Store.Owner.Pending && r.Look().Mode == Mode.Draining,
                "唤醒失败仍保留本托盘 Pending 暂停归属，绝不沦为无法恢复的 External");
            r.FailResume = false; r.Data.Busy = false; r.Data.InFlight = 0; r.Data.Paused = false; r.Store.Owner = null;

            // 验证外部休眠（Held）与外部带权重暂停（Paused && Loaded）下的停服排空边界
            int pausesBeforeHeld = r.Pauses, resumesBeforeHeld = r.Resumes;
            r.Data.Held = true; r.Data.Loaded = true;
            Check(r.Look().Mode == Mode.External && r.Look().CanManageService, "外部休眠无交接锁时允许停止或重启");
            var heldStopped = r.Run(r.Look().WithAction(ActionKind.Stop));
            Check(heldStopped.Mode == Mode.Offline && r.Pauses == pausesBeforeHeld + 1 &&
                r.Resumes == resumesBeforeHeld && r.Stops == 1, "外部休眠停服正常排空一次且不误抛异常");
            r.Data.Instance = "server-A"; r.Data.Held = false; r.Data.Paused = true; r.Data.Loaded = true;
            r.Stuck = true; r.Stops = 0;
            Reject<InvalidOperationException>(() => r.Run(r.Look().WithAction(ActionKind.Stop)),
                "外部带权重暂停排空遇忙时中止停止");
            Check(r.Resumes == resumesBeforeHeld && r.Store.Owner == null && r.Stops == 0 && r.Data.Paused,
                "外部暂停排空失败绝不越权发送 Resume 唤醒，亦不伪造本机暂停凭据");
            r.Stuck = false; r.Data.Paused = false;

            // 测试忙碌、交接与防降级拦截
            r.Data.Busy = true;
            string deferred;
            var busyView = r.Engine.ApplyStagedUpdate(env, basaltRoot, Path.Combine(basaltRoot, "basalt_config.json"),
                "0.11.0", 580, false, stage11, hashes11, out deferred);
            Check(busyView.Mode == Mode.Busy && deferred != null && r.Stops == 0 && Directory.Exists(stage11),
                "推理进行中不打断服务并保留就绪 staging 目录");
            r.Data.Busy = false;

            Reject<InvalidOperationException>(() => r.Engine.ApplyStagedUpdate(env, basaltRoot,
                Path.Combine(basaltRoot, "basalt_config.json"), "0.9.0", 580, true, stage11, hashes11, out deferred),
                "持锁停服前拦截降级请求且不停止当前在线服务");
            Check(r.Stops == 0 && r.Look().Data.Online, "防降级拦截未误停在线服务");

            // 测试停服后、替换目标树前的异常（如暂存文件被意外移走）可自动恢复原在线服务与原本机暂停凭据！
            var pausedBefore = PauseAndMeasure(r);
            Check(pausedBefore.Mode == Mode.Paused, "进入本机暂停态");
            r.OnStart = () => {
                r.Data.Instance = "server-10-recovered";
                r.Data.EngineVersion = "0.10.0";
                r.Data.Loaded = false;
                r.Data.Paused = false;
            };
            string missingStage = Path.Combine(storeDir, @"staging\missing-dir");
            Reject<InvalidDataException>(() => r.Engine.ApplyStagedUpdate(env, basaltRoot,
                Path.Combine(basaltRoot, "basalt_config.json"), "0.11.0", 580, false, missingStage, hashes11, out deferred),
                "暂存缺失在改写目标前报错");
            Check(r.Look().Mode == Mode.Paused && r.Look().Action == ActionKind.Resume &&
                r.Look().Data.EngineVersion == "0.10.0", "停服后未改写文件失败时，原服务与本机暂停凭据均已自动恢复");

            // 测试延后期间暂存文件内容被外部篡改 1 字节 -> VerifiedAtomicCopy 拒绝并自动回滚
            string stageTampered = Path.Combine(storeDir, @"staging\v0.11.0-tampered");
            var hashesTampered = ReleaseInstaller.ExtractToStaging(zip11, stageTampered, CancellationToken.None);
            File.WriteAllText(Path.Combine(stageTampered, @"serve\server.py"), "TAMPERED-AFTER-STAGING");
            bool tamperRolledBack = false;
            try
            {
                r.Engine.ApplyStagedUpdate(env, basaltRoot, Path.Combine(basaltRoot, "basalt_config.json"),
                    "0.11.0", 580, false, stageTampered, hashesTampered, out deferred);
            }
            catch (InvalidOperationException ex)
            {
                tamperRolledBack = ex.Message.Contains("暂存升级文件校验失败") && ex.Message.Contains("自动回滚至 v0.10.0");
            }
            Check(tamperRolledBack && File.ReadAllText(Path.Combine(basaltRoot, @"serve\server.py")) == "SERVER-0.10.0" &&
                r.Look().Mode == Mode.Paused, "暂存文件被篡改时拒绝替换并回滚恢复原暂停服务");

            // 正向执行 0.10.0 -> 0.11.0 升级
            r.OnStart = () => {
                r.DiskVersion = "0.11.0";
                r.Data.Instance = "101-500-registering";
                r.Data.EngineVersion = "0.11.0";
                r.Data.Loaded = false;
                r.Data.Paused = false;
                r.Data.Started = 1000;
                r.Data.Starting = true;
                r.DuringPause = () => { r.Data.Starting = false; r.Data.Instance = "101-500-complete"; };
            };
            var upgraded = r.Engine.ApplyStagedUpdate(env, basaltRoot, Path.Combine(basaltRoot, "basalt_config.json"),
                "0.11.0", 580, false, stage11, hashes11, out deferred);
            Check(deferred == null && upgraded.Mode == Mode.Paused && upgraded.Action == ActionKind.Resume &&
                upgraded.Data.EngineVersion == "0.11.0", "升级成功并继承升级前的本托盘暂停状态");
            Check(r.Store.Owner.Instance == "101-500-complete", "暂停跨越目录注册时按同一进程的最终目录记录归属");
            Check(File.ReadAllText(Path.Combine(basaltRoot, @"bin\basalt.exe")) == "EXE-0.11.0" &&
                File.Exists(Path.Combine(basaltRoot, @"serve\added_in_11.py")) &&
                File.Exists(Path.Combine(basaltRoot, @"serve\historical_user_edited.py")),
                "无原始归档摘要基线时不盲删既有文件，并成功建立 v0.11.0 受管清单");
            Check(File.ReadAllText(Path.Combine(basaltRoot, @"bin\avcodec-62.dll")) == "USER-FFMPEG-DLL" &&
                File.ReadAllText(Path.Combine(basaltRoot, @"bin\cublas64_13.dll")) == "USER-CUBLAS-DLL" &&
                File.ReadAllText(Path.Combine(basaltRoot, "basalt_config.json")) == "{\"version\":2}" &&
                File.ReadAllText(Path.Combine(basaltRoot, "Basalt.ico")) == "ICON" &&
                File.ReadAllText(Path.Combine(basaltRoot, @"models\qwen4.basalt")) == "WEIGHTS",
                "即使归档含同名 DLL，用户原有的第三方 FFmpeg/cuBLAS DLL、配置与模型仍 100% 保留原件");

            Check(r.Look().Risk == ResumeRisk.UnknownRelease && r.Run(r.Look()).Mode == Mode.Paused &&
                r.Run(r.Look().ConfirmResume()).Mode == Mode.Ready, "跨版本继承暂停要求确认释放风险后正常恢复");

            // 用户在 v0.11.0 上手改了 user_will_edit_in_11.py，而 added_in_11.py 保持原样；
            // 升级至 v0.12.0（移除了这两个文件）时，未修改的 added_in_11.py 应被清理，用户修改过的 user_will_edit_in_11.py 必须保留！
            File.WriteAllText(Path.Combine(basaltRoot, @"serve\user_will_edit_in_11.py"), "EDITED-BY-USER");
            string zip12 = Path.Combine(sandbox, "basalt-v0.12.0-windows-x64.zip");
            WriteZip(zip12, "basalt-v0.12.0-windows-x64", new Dictionary<string, string> {
                { "bin/basalt.exe", "EXE-0.12.0" },
                { "bin/basalt-vision.exe", "VISION-0.12.0" },
                { "pyproject.toml", "TOML-0.12.0" },
                { "uv.lock", "LOCK-0.12.0" },
                { "serve/server.py", "SERVER-0.12.0" },
                { "serve/only_in_12.py", "NEW-0.12.0" }
            });

            // 反例：doctor 诊断失败在启动前触发自动回滚
            string stage12DocFail = Path.Combine(storeDir, @"staging\v0.12.0-docfail");
            var hashes12DocFail = ReleaseInstaller.ExtractToStaging(zip12, stage12DocFail, CancellationToken.None);
            env.FailStepSubstring = "新版运行环境诊断";
            r.OnStart = () => {
                r.DiskVersion = "0.11.0";
                r.Data.Instance = "server-11-doc-rb";
                r.Data.EngineVersion = "0.11.0";
                r.Data.Loaded = false;
            };
            Reject<InvalidOperationException>(() => r.Engine.ApplyStagedUpdate(env, basaltRoot,
                Path.Combine(basaltRoot, "basalt_config.json"), "0.12.0", 580, false, stage12DocFail, hashes12DocFail, out deferred),
                "doctor 失败自动回滚");
            env.FailStepSubstring = null;
            Check(File.ReadAllText(Path.Combine(basaltRoot, @"bin\basalt.exe")) == "EXE-0.11.0" && r.Look().Data.Online,
                "doctor 失败回滚后原服务与文件完好");

            // 反例：新版服务已启动上线，但运行中上报的版本与目标版本不符 -> 必须先 Stop 新启动的实例再完整回滚至 v0.11.0！
            string stage12BadRun = Path.Combine(storeDir, @"staging\v0.12.0-badrun");
            var hashes12BadRun = ReleaseInstaller.ExtractToStaging(zip12, stage12BadRun, CancellationToken.None);
            int stopsBefore = r.Stops;
            bool firstStart = true;
            r.OnStart = () => {
                if (firstStart)
                {
                    firstStart = false;
                    r.Data.Instance = "server-12-wrong-ver";
                    r.Data.EngineVersion = "0.11.9"; // 模拟启动后上报版本不符
                    r.Data.Loaded = false;
                }
                else
                {
                    r.DiskVersion = "0.11.0";
                    r.Data.Instance = "server-11-rolled-back";
                    r.Data.EngineVersion = "0.11.0";
                    r.Data.Loaded = false;
                }
            };
            bool postStartRolledBack = false;
            try
            {
                r.Engine.ApplyStagedUpdate(env, basaltRoot, Path.Combine(basaltRoot, "basalt_config.json"),
                    "0.12.0", 580, false, stage12BadRun, hashes12BadRun, out deferred);
            }
            catch (InvalidOperationException ex)
            {
                postStartRolledBack = ex.Message.Contains("自动回滚至 v0.11.0");
            }
            Check(postStartRolledBack && r.Stops >= stopsBefore + 2 &&
                File.ReadAllText(Path.Combine(basaltRoot, @"bin\basalt.exe")) == "EXE-0.11.0" &&
                File.Exists(Path.Combine(basaltRoot, @"serve\added_in_11.py")) &&
                !File.Exists(Path.Combine(basaltRoot, @"serve\only_in_12.py")) &&
                r.Look().Data.Online && r.Look().Data.EngineVersion == "0.11.0",
                "新版上线后校验失败时先停止新实例再完整回滚文件与旧服务");

            // 反例：离线状态下无签名归档标称 0.12.0 但内部 basalt.exe --version 实为 0.10.0 -> 拦截并回滚
            r.Run(r.Look().WithAction(ActionKind.Stop));
            Check(r.Look().Mode == Mode.Offline, "切换至离线态测试离线升级校验");
            string fakeVerZip = Path.Combine(sandbox, "basalt-v0.12.0-fake.zip");
            WriteZip(fakeVerZip, "basalt-v0.12.0-windows-x64", new Dictionary<string, string> {
                { "bin/basalt.exe", "EXE-0.10.0" },
                { "bin/basalt-vision.exe", "VISION-0.12.0" },
                { "pyproject.toml", "TOML-0.12.0" },
                { "uv.lock", "LOCK-0.12.0" },
                { "serve/server.py", "SERVER-0.12.0" }
            });
            string stageFake = Path.Combine(storeDir, @"staging\v0.12.0-fake");
            var hashesFake = ReleaseInstaller.ExtractToStaging(fakeVerZip, stageFake, CancellationToken.None);
            bool fakeBlocked = false;
            try
            {
                r.Engine.ApplyStagedUpdate(env, basaltRoot, Path.Combine(basaltRoot, "basalt_config.json"),
                    "0.12.0", 0, false, stageFake, hashesFake, out deferred);
            }
            catch (InvalidOperationException ex)
            {
                fakeBlocked = ex.Message.Contains("实测版本") && ex.Message.Contains("自动回滚至 v0.11.0");
            }
            Check(fakeBlocked && File.ReadAllText(Path.Combine(basaltRoot, @"bin\basalt.exe")) == "EXE-0.11.0",
                "离线升级核验新二进制真实版本，假版本号归档被拦截并回滚");

            // 离线正向升级至真实 0.12.0：验证未修改的废弃受管文件 added_in_11.py 被清理，手改的 user_will_edit_in_11.py 保留！
            string stage12Ok = Path.Combine(storeDir, @"staging\v0.12.0-ok");
            var hashes12Ok = ReleaseInstaller.ExtractToStaging(zip12, stage12Ok, CancellationToken.None);
            r.DiskVersion = "0.12.0";
            var offlineUpgraded = r.Engine.ApplyStagedUpdate(env, basaltRoot, Path.Combine(basaltRoot, "basalt_config.json"),
                "0.12.0", 580, false, stage12Ok, hashes12Ok, out deferred);
            Check(offlineUpgraded.Mode == Mode.Offline &&
                File.ReadAllText(Path.Combine(basaltRoot, @"bin\basalt.exe")) == "EXE-0.12.0" &&
                !File.Exists(Path.Combine(basaltRoot, @"serve\added_in_11.py")) &&
                File.ReadAllText(Path.Combine(basaltRoot, @"serve\user_will_edit_in_11.py")) == "EDITED-BY-USER",
                "精准清理原始哈希匹配的废弃受管文件，完整保留用户修改过的文件且离线升级保持离线");

            // 受管备份配额保护手工备份测试（反例 C-4）
            string backupsDir = Path.Combine(basaltRoot, "backups");
            string manualDir1 = Path.Combine(backupsDir, "chat-media-20261219-180437");
            string manualDir2 = Path.Combine(backupsDir, "before-qwen-tuning-20261221-094559");
            string manualJson = Path.Combine(backupsDir, "basalt_config.before-256k.json");
            Directory.CreateDirectory(manualDir1);
            Directory.CreateDirectory(manualDir2);
            File.WriteAllText(Path.Combine(manualDir1, "note.txt"), "USER-MANUAL-1");
            File.WriteAllText(Path.Combine(manualDir2, "note.txt"), "USER-MANUAL-2");
            File.WriteAllText(manualJson, "{\"user\":true}");

            // 再升一次 0.12.0 -> 0.13.0，使受管升级备份达到 3 份，验证自动淘汰最老的第 3 份受管备份而手工备份丝毫无损
            string zip13 = Path.Combine(sandbox, "basalt-v0.13.0-windows-x64.zip");
            WriteZip(zip13, "basalt-v0.13.0-windows-x64", new Dictionary<string, string> {
                { "bin/basalt.exe", "EXE-0.13.0" },
                { "bin/basalt-vision.exe", "VISION-0.13.0" },
                { "pyproject.toml", "TOML-0.13.0" },
                { "uv.lock", "LOCK-0.13.0" },
                { "serve/server.py", "SERVER-0.13.0" },
                { "serve/only_in_13.py", "NEW-0.13.0" },
                { "serve/user_edited_in_13.py", "ORIG-0.13.0" }
            });
            string stage13 = Path.Combine(storeDir, @"staging\v0.13.0-ok");
            var hashes13 = ReleaseInstaller.ExtractToStaging(zip13, stage13, CancellationToken.None);
            r.OnStart = () => {
                r.DiskVersion = "0.13.0";
                r.Data.Instance = "server-13";
                r.Data.EngineVersion = "0.13.0";
                r.Data.Loaded = false;
                r.Data.Paused = false;
            };
            r.Run(r.Look()); // 先启动离线服务至在线待命（模拟在线升级）
            r.Data.Instance = "server-12-online";
            r.Data.EngineVersion = "0.12.0";
            var up13 = r.Engine.ApplyStagedUpdate(env, basaltRoot, Path.Combine(basaltRoot, "basalt_config.json"),
                "0.13.0", 580, false, stage13, hashes13, out deferred);
            Check(up13.Data.Online && up13.Data.EngineVersion == "0.13.0", "升级至 v0.13.0 在线就绪");

            var keptManaged = ReleaseInstaller.ListManagedBackups(basaltRoot);
            Check(keptManaged.Count == 2 && keptManaged[0].ToVersion == "0.13.0" && keptManaged[1].ToVersion == "0.12.0",
                "自动配额仅保留最近 2 份受管升级备份并淘汰最旧受管备份");
            Check(File.ReadAllText(Path.Combine(manualDir1, "note.txt")) == "USER-MANUAL-1" &&
                File.ReadAllText(Path.Combine(manualDir2, "note.txt")) == "USER-MANUAL-2" &&
                File.Exists(manualJson), "配额淘汰绝不触碰任何用户手工备份目录与配置备份文件");

            // 一键手动回滚验证：校验跨版本拒绝、doctor 失败正向恢复及成功回退至 v0.12.0
            ManagedBackup candidate12 = ReleaseInstaller.FindRollbackCandidate(basaltRoot, "0.13.0");
            Check(candidate12 != null && candidate12.FromVersion == "0.12.0", "精确匹配当前 v0.13.0 对应的紧邻备份 v0.12.0");
            Check(ReleaseInstaller.FindRollbackCandidate(basaltRoot, "0.99.0") == null, "版本不匹配时不暴露跨代回滚");

            // 用户在 0.13.0 修改了 user_edited_in_13.py，回滚时应保留用户修改，仅移除未改动的 only_in_13.py
            File.WriteAllText(Path.Combine(basaltRoot, @"serve\user_edited_in_13.py"), "USER-CUSTOMIZED-13");

            // 反例：回滚后 doctor 失败时自动正向恢复回 v0.13.0 并拉起原服务
            string restoredVer;
            env.FailStepSubstring = "回滚后运行环境诊断";
            r.OnStart = () => {
                r.DiskVersion = "0.13.0";
                r.Data.Instance = "server-13-recovered";
                r.Data.EngineVersion = "0.13.0";
                r.Data.Loaded = false;
            };
            bool rbRecovered = false;
            try
            {
                r.Engine.ApplyRollback(env, basaltRoot, Path.Combine(basaltRoot, "basalt_config.json"),
                    candidate12.BackupDir, out restoredVer, out deferred);
            }
            catch (InvalidOperationException ex)
            {
                rbRecovered = ex.Message.Contains("已恢复至原版本 v0.13.0");
            }
            env.FailStepSubstring = null;
            Check(rbRecovered && File.ReadAllText(Path.Combine(basaltRoot, @"bin\basalt.exe")) == "EXE-0.13.0" &&
                File.Exists(Path.Combine(basaltRoot, @"serve\only_in_13.py")) && r.Look().Data.Online,
                "回滚预检失败时自动正向还原回 v0.13.0 且不丢已消费备份");

            // 正向成功回滚 v0.13.0 -> v0.12.0
            r.OnStart = () => {
                r.DiskVersion = "0.12.0";
                r.Data.Instance = "server-12-restored";
                r.Data.EngineVersion = "0.12.0";
                r.Data.Loaded = false;
            };
            var rolledView = r.Engine.ApplyRollback(env, basaltRoot, Path.Combine(basaltRoot, "basalt_config.json"),
                candidate12.BackupDir, out restoredVer, out deferred);
            Check(deferred == null && restoredVer == "0.12.0" && rolledView.Data.Online &&
                rolledView.Data.EngineVersion == "0.12.0" &&
                File.ReadAllText(Path.Combine(basaltRoot, @"bin\basalt.exe")) == "EXE-0.12.0" &&
                File.Exists(Path.Combine(basaltRoot, @"serve\only_in_12.py")) &&
                !File.Exists(Path.Combine(basaltRoot, @"serve\only_in_13.py")) &&
                File.ReadAllText(Path.Combine(basaltRoot, @"serve\user_edited_in_13.py")) == "USER-CUSTOMIZED-13",
                "持锁一键回滚成功恢复 v0.12.0 文件与服务，清理未改新增项并保护用户手改文件");

            string trackedInDrive = Path.Combine(storeDir, "release-files.json");
            if (File.Exists(trackedInDrive)) File.Delete(trackedInDrive);
        }

        // 停服到启动之间若被其他实例抢占，升级与反向恢复均不能操作占用端口的进程。
        private static void MaintenanceOwnershipScenarios(string sandbox)
        {
            var env = new FakeUpdateEnv { UvPath = Path.Combine(sandbox, "uv.exe"), Driver = 585 };
            string zip = Path.Combine(sandbox, "basalt-v0.11.0-windows-x64.zip");
            foreach (bool rollback in new[] { false, true })
            {
                var r = new Rig();
                string root = Path.Combine(sandbox, rollback ? "rollback-race" : "upgrade-race");
                Directory.CreateDirectory(Path.Combine(root, "bin"));
                File.WriteAllText(Path.Combine(root, @"bin\basalt.exe"), "EXE-0.10.0");
                string cfg = Path.Combine(root, "basalt_config.json");
                File.WriteAllText(cfg, "{\"version\":2}");
                string stage = Path.Combine(root, "staging");
                var hashes = ReleaseInstaller.ExtractToStaging(zip, stage, CancellationToken.None);
                string deferred, restored;
                r.Data.EngineVersion = "0.10.0";
                if (rollback)
                {
                    r.OnStart = () => {
                        r.Data.Instance = "201-100-registered";
                        r.Data.EngineVersion = "0.11.0";
                    };
                    r.Engine.ApplyStagedUpdate(env, root, cfg, "0.11.0", 580, false, stage, hashes, out deferred);
                }
                int stops = r.Stops, pauses = r.Pauses;
                bool newOnly = false;
                r.BeforeStart = requireNew => {
                    newOnly = requireNew;
                    if (!rollback)
                    {
                        r.Data.Instance = "202-200-starting";
                        r.Data.Starting = true;
                        r.Data.EngineVersion = "0.11.0";
                    }
                };
                if (rollback)
                {
                    var backup = ReleaseInstaller.FindRollbackCandidate(root, "0.11.0");
                    r.OnStart = () => {
                        r.Data.Instance = "203-300-registered";
                        r.Data.EngineVersion = "0.10.0";
                    };
                    // 本次启动已返回，下一次读取时 PID 相同但创建时间不同。
                    r.AfterStart = () => r.Data.Instance = "203-400-registered";
                    Reject<InvalidOperationException>(() => r.Engine.ApplyRollback(env, root, cfg,
                        backup.BackupDir, out restored, out deferred), "回滚拒绝已替换的实例");
                }
                else
                    Reject<InvalidOperationException>(() => r.Engine.ApplyStagedUpdate(env, root, cfg,
                        "0.11.0", 580, false, stage, hashes, out deferred), "升级拒绝抢先监听的实例");
                Check(newOnly && r.Stops == stops + 1 && r.Pauses == pauses + 1 && !r.Data.Paused &&
                    r.Data.Instance == (rollback ? "203-400-registered" : "202-200-starting"),
                    "只排空停服前的原进程，失败清理不接管其他实例");
                File.Delete(Path.Combine(r.Store.DirectoryPath, "release-files.json"));
            }
        }

        private static void CoordinatorCancelRaceScenarios(string sandbox)
        {
            string basaltRoot = Path.Combine(sandbox, "CoordRoot");
            string storeDir = Path.Combine(sandbox, "CoordStore");
            Directory.CreateDirectory(Path.Combine(basaltRoot, "bin"));
            string uvExe = Path.Combine(sandbox, "uv.exe");
            File.WriteAllText(uvExe, "stub");

            string zipPath = Path.Combine(sandbox, "basalt-v0.11.0-windows-x64.zip");
            WriteZip(zipPath, "basalt-v0.11.0-windows-x64", new Dictionary<string, string> {
                { "bin/basalt.exe", "EXE-0.11.0" },
                { "pyproject.toml", "1" },
                { "uv.lock", "1" },
                { "serve/server.py", "1" }
            });
            byte[] zipBytes = File.ReadAllBytes(zipPath);

            using (var gate = new ManualResetEvent(false))
            {
                var env = new FakeUpdateEnv { UvPath = uvExe, DownloadGate = gate };
                string dlUrl = "https://github.com/jesdga95/basalt/releases/download/v0.11.0/basalt-v0.11.0-windows-x64.zip";
                env.Http[dlUrl] = zipBytes;

                int readyFired = 0;
                using (var coord = new UpdateCoordinator(env, basaltRoot, storeDir))
                {
                    coord.ReadyForApply += () => Interlocked.Increment(ref readyFired);
                    coord.SelectLocalArchive(zipPath, "0.10.0");
                    var sw = System.Diagnostics.Stopwatch.StartNew();
                    while (coord.Snapshot("0.10.0").Phase == UpdatePhase.Checking && sw.ElapsedMilliseconds < 2000)
                        Thread.Sleep(20);
                    Check(coord.Snapshot("0.10.0").Phase == UpdatePhase.NeedTrustConfirm, "后台线程识别无签名本地包");

                    // 确认信任开始预备后立即取消，再放行闸门，验证旧代际任务绝不触发 ReadyForApply
                    coord.BeginPrepare(true);
                    coord.Cancel();
                    gate.Set();
                    Thread.Sleep(120);
                    Check(readyFired == 0 && coord.Snapshot("0.10.0").Phase != UpdatePhase.ReadyToApply,
                        "取消后的后台预备线程被代际令牌阻断，不会误触发自动切换");
                }
            }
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
                "{\"service\":\"basalt\",\"engine\":\"0.11.0\",\"started\":1500,\"model\":\"m1\",\"loaded\":false," +
                "\"loading\":false,\"activity\":{\"requests\":1,\"in_flight\":0,\"last_request_at\":0}," +
                "\"machine\":{\"gpu\":{\"used_mib\":22042,\"total_mib\":24463,\"temp_c\":54},\"ram\":{\"used_gib\":37.5,\"total_gib\":63.4}}," +
                "\"vision\":{\"enabled\":true,\"available\":false,\"error\":\"missing FFmpeg\"}," +
                "\"startup\":{\"state\":\"ready\",\"failed\":[{\"model\":\"m2\",\"error\":\"bad weights\"}]}," +
                "\"models\":[{\"id\":\"m1\",\"created\":1500,\"status\":{\"value\":\"unloaded\"},\"context_length\":65536," +
                "\"architecture\":{\"input_modalities\":[\"text\",\"image\",\"video\"]}," +
                "\"reasoning\":{\"supported_efforts\":[\"xhigh\",\"high\",\"low\",\"none\"],\"default_effort\":\"high\"}}," +
                "{\"id\":\"m2\",\"created\":1501,\"status\":{\"value\":\"failed\"},\"context_length\":4096}]}");
            Snapshot parsed = Basalt.Parse(raw, "10-20");
            Check(parsed.EngineVersion == "0.11.0" && parsed.VisionWarning == "missing FFmpeg" &&
                parsed.HasRam && Math.Abs(parsed.RamUsedGiB - 37.5) < 0.01 && Math.Abs(parsed.RamTotalGiB - 63.4) < 0.01 &&
                parsed.Find("m1").Video && parsed.Find("m1").ReasoningEfforts.Length == 4 &&
                parsed.Find("m1").DefaultEffort == "high" && parsed.Find("m2").Error == "bad weights",
                "解析引擎版本、主机 RAM、推理思考档位、视频模态、视觉警告与模型启动错误");

            string logHome = Path.Combine(sandbox, "LogHome");
            for (int i = 0; i < 14; i++)
                ErrorLog.Record(logHome, "操作", ErrorCode.ServiceControlFault, new InvalidDataException("不落盘的内部详情 " + i));
            ErrorLog.Record(logHome, "操作", ErrorCode.ModelSwitchFault,
                new BasaltApiException(503, "secret pagefile detail", "服务暂未就绪：secret pagefile detail"));
            string logPath = Path.Combine(logHome, "last-error.txt");
            string[] lines = File.ReadAllLines(logPath, Encoding.UTF8);
            Check(lines.Length == 10 && new FileInfo(logPath).Length <= 2048 &&
                lines[9].Contains("BasaltApiException:503") &&
                !File.ReadAllText(logPath).Contains("不落盘") &&
                !File.ReadAllText(logPath).Contains("secret"),
                "定长 10 条环形错误码日志仅记录 HTTP 状态码且绝不泄露响应消息正文");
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

                // 验证失败提示首次自动展开后，用户按 Esc 收起，后续轮询相同状态绝不再自动弹开抢走键盘焦点
                PressEscape(win);
                Check(!f.Part<Border>("UpdateBox").IsVisible, "收起更新面板");
                var failState = new UpdateStatus {
                    InstalledVersion = "0.10.0",
                    Phase = UpdatePhase.Failed,
                    Message = "模拟升级异常"
                };
                f.UpdateUpgrade(failState);
                Check(f.Part<Border>("UpdateBox").IsVisible, "进入新的失败提示时自动展开一次");
                PressEscape(win);
                Check(!f.Part<Border>("UpdateBox").IsVisible && f.Part<Button>("UpdateMenu").IsKeyboardFocused,
                    "用户按 Esc 主动收起失败提示");
                f.UpdateUpgrade(failState);
                f.Display(ready);
                Check(!f.Part<Border>("UpdateBox").IsVisible && f.Part<Button>("UpdateMenu").IsKeyboardFocused,
                    "相同状态重复轮询不重新弹开已收起的面板且保持当前键盘焦点");

                // 验证外部暂停下允许二次确认恢复及服务重启/停止管理，并生成浅深双外观预览
                var extSnap = new Snapshot {
                    Instance = "srv-ext", Model = "qwen4-35b-a3b", EngineVersion = "0.11.0",
                    Paused = true, Loaded = false, Used = 1536, Total = 24463, Temperature = 50
                };
                var extView = new View(Mode.External, ActionKind.Resume, extSnap, "由其他程序暂停，可手动确认恢复");
                f.UpdateUpgrade(new UpdateStatus { InstalledVersion = "0.11.0", Phase = UpdatePhase.UpToDate });
                f.Theme(false);
                f.Display(extView);
                CheckAction(f, "外部暂停", "恢复", "接管并恢复 Basalt", true);
                Check(f.Part<Button>("ServiceMenu").IsEnabled &&
                    f.Part<TextBlock>("ServiceCaption").Text == "重启 / 停止", "外部暂停且无交接锁时允许服务管理与恢复入口");
                Keyboard.ClearFocus();
                Capture(f, "light-external");

                executed = null;
                Click(f.Part<Button>("Primary"));
                win.UpdateLayout();
                Check(f.Part<Grid>("Question").IsVisible &&
                    f.Part<TextBlock>("QuestionText").Text == "接管外部暂停" &&
                    f.Part<TextBlock>("Hint").Text.Contains("GiB") && executed == null,
                    "点击外部暂停恢复先弹出原位确认并提示当前可用显存");
                f.Theme(true);
                Capture(f, "dark-external-confirm");
                f.Display(extView);
                Check(f.Part<Grid>("Question").IsVisible, "相同外部暂停轮询不打断用户确认");
                Click(f.Part<Button>("ConfirmResume"));
                Check(executed != null && executed.Confirmed && executed.Mode == Mode.External &&
                    executed.Action == ActionKind.Resume, "确认后提交受控接管恢复意图");

                // 验证外部暂停且显存读数缺失时的提示补全
                var extNoMem = new View(Mode.External, ActionKind.Resume,
                    new Snapshot { Instance = "srv-ext2", Model = "qwen4-35b-a3b", Paused = true }, "由其他程序暂停");
                f.Display(extNoMem);
                Click(f.Part<Button>("Primary"));
                Check(f.Part<TextBlock>("Hint").Text.Contains("可用显存未知"), "外部暂停无显存读数时明确标明可用显存未知");
                Click(f.Part<Button>("CancelResume"));

                // 验证 v1.3.0 主机 RAM 展示、配置变更待重启提醒、未登记权重提示与一键回滚二次确认（浅深双外观预览）
                var v130Snap = new Snapshot {
                    Instance = "srv-v130", Model = "qwen4-35b-a3b", EngineVersion = "0.11.0",
                    Loaded = true, Used = 22042, Total = 24463, Temperature = 54,
                    RamUsedGiB = 37.5, RamTotalGiB = 63.4,
                    ConfigChanged = true,
                    UnregisteredPacks = new[] { "DeepSeek-R1-NVFP4.basalt" }
                };
                var v130View = new View(Mode.Ready, ActionKind.Pause, v130Snap, "约 18 分钟后自动卸载");
                int rollbackPrompts = 0, rollbackConfirms = 0;
                f.RequestRollbackPrompt += () => rollbackPrompts++;
                f.ConfirmRollback += () => rollbackConfirms++;

                f.UpdateUpgrade(new UpdateStatus {
                    InstalledVersion = "0.11.0",
                    Phase = UpdatePhase.UpToDate,
                    RollbackVersion = "0.10.0",
                    RollbackBackupDir = @"D:\Basalt\backups\v0.10.0-before-0.11.0-20261225-213839",
                    Message = "当前已是最新版本 v0.11.0"
                });
                f.Theme(false);
                f.Display(v130View);
                win.UpdateLayout();
                double baseHeight = win.ActualHeight;
                Check(f.Part<Grid>("RamRow").IsVisible &&
                    f.Part<TextBlock>("RamUsed").Text == "37.5" &&
                    f.Part<TextBlock>("RamCapacity").Text == "/ 63.4 GiB" &&
                    f.Part<TextBlock>("RamPercent").Text == "59%" &&
                    f.Part<Border>("Meter").Width > 115 && f.Part<Border>("Meter").Width <= 134 &&
                    f.Part<Border>("RamMeter").Width > 74 && f.Part<Border>("RamMeter").Width < 85 &&
                    f.Part<TextBlock>("Used").FontSize == f.Part<TextBlock>("RamUsed").FontSize &&
                    f.Part<TextBlock>("ServiceCaption").Text == "配置已改 · 需重启",
                    "独立双列 Bento 硬件小卡以统一字号同屏展示显存、温度与系统内存及百分比，服务管理行提示配置变更需重启");
                Click(f.Part<Button>("ServiceMenu"));
                Check(f.Part<TextBlock>("ServiceHint").IsVisible &&
                    f.Part<TextBlock>("ServiceHint").Text.Contains("DeepSeek-R1-NVFP4.basalt"),
                    "展开服务管理同步展示配置变更与未登记权重提示");
                Keyboard.ClearFocus();
                Capture(f, "light-v130-ram-config");
                f.Theme(true);
                Capture(f, "dark-v130-ram-config");

                // 切换到版本更新抽屉验证回滚按钮与原位二次确认
                Click(f.Part<Button>("UpdateMenu"));
                win.UpdateLayout();
                Check(f.Part<Button>("UpdateRollback").IsVisible &&
                    (string)f.Part<Button>("UpdateRollback").Content == "回滚 v0.10.0",
                    "存在匹配备份时展示回滚上一版本按钮");
                Click(f.Part<Button>("UpdateRollback"));
                Check(rollbackPrompts == 1, "点击回滚触发二次确认状态切换请求");

                f.UpdateUpgrade(new UpdateStatus {
                    InstalledVersion = "0.11.0",
                    TargetVersion = "0.10.0",
                    RollbackVersion = "0.10.0",
                    RollbackBackupDir = @"D:\Basalt\backups\v0.10.0-before-0.11.0-20261225-213839",
                    Phase = UpdatePhase.ConfirmingRollback,
                    Message = "确认停机并将 Basalt 回退至备份版本 v0.10.0？"
                });
                win.UpdateLayout();
                Check(!f.Part<Button>("UpdateRollback").IsVisible &&
                    (string)f.Part<Button>("UpdatePrimary").Content == "确认回滚" &&
                    (string)f.Part<Button>("UpdateSecondary").Content == "取消",
                    "进入回滚二次确认界面");
                f.Theme(false);
                Keyboard.ClearFocus();
                Capture(f, "light-v130-rollback-confirm");
                f.Theme(true);
                Capture(f, "dark-v130-rollback-confirm");
                Click(f.Part<Button>("UpdatePrimary"));
                Check(rollbackConfirms == 1, "显式点击确认回滚后才派发回滚执行动作");

                // 验证 100% 满载与切换进度条宽度与各自底轨 ActualWidth 精确相等、零像素溢出
                var fullSnap = new Snapshot {
                    Instance = "srv-full", Model = "qwen4-35b-a3b", EngineVersion = "0.11.0",
                    Loaded = true, Used = 24463, Total = 24463, Temperature = 65,
                    RamUsedGiB = 63.4, RamTotalGiB = 63.4
                };
                f.UpdateUpgrade(new UpdateStatus {
                    InstalledVersion = "0.11.0", TargetVersion = "0.12.0",
                    Phase = UpdatePhase.Applying, Percent = 100, Message = "正在切换…"
                });
                f.Display(new View(Mode.Ready, ActionKind.Pause, fullSnap, "已加载"));
                win.UpdateLayout();
                Check(Math.Abs(f.Part<Border>("Meter").ActualWidth - f.Part<Grid>("Bar").ActualWidth) < 0.01 &&
                    Math.Abs(f.Part<Border>("RamMeter").ActualWidth - f.Part<Grid>("RamBar").ActualWidth) < 0.01 &&
                    Math.Abs(f.Part<Border>("UpdateProgressBar").ActualWidth - f.Part<Grid>("UpdateProgressRail").ActualWidth) < 0.01,
                    "100% 满载时显存条、内存条与更新条均与各自底轨宽度严丝合缝零溢出");
                f.UpdateUpgrade(new UpdateStatus { InstalledVersion = "0.11.0", Phase = UpdatePhase.Idle });

                // 验证含 RAM 行时切换恢复确认不改变窗口总高（反例 C-5）
                SetDrawerNoneForCheck(f, win);
                var lowWithRam = new View(Mode.Paused, ActionKind.Resume, new Snapshot {
                    Instance = "srv-v130", Model = "qwen4-35b-a3b", Paused = true,
                    Used = 20000, Total = 24463, Temperature = 48,
                    RamUsedGiB = 18.2, RamTotalGiB = 63.4
                }, "已释放约 20.0 GiB") { Receipt = new Claim { Since = 100, Before = 21000, After = 500 } };
                f.Display(lowWithRam);
                win.UpdateLayout();
                double pausedHeightWithRam = win.ActualHeight;
                Check(Math.Abs(pausedHeightWithRam - baseHeight) < 0.5, "增加系统内存行后卡片与窗口基准高度保持恒定");
                Click(f.Part<Button>("Primary"));
                win.UpdateLayout();
                Check(f.Part<Grid>("Question").IsVisible && !f.Part<Grid>("ModelControlRow").IsVisible &&
                    f.Part<Grid>("Readings").IsVisible &&
                    Math.Abs(win.ActualHeight - pausedHeightWithRam) < 0.5,
                    "含系统内存读数时进入二次确认不遮挡下方独立硬件小卡且窗口高度零抖动");
                Click(f.Part<Button>("CancelResume"));
            }
            finally { f.AllowClose = true; win.Close(); }
        }

        private static void SetDrawerNoneForCheck(Flyout f, Window win)
        {
            if (f.Part<Border>("UpdateBox").IsVisible || f.Part<Border>("ServiceBox").IsVisible ||
                f.Part<Border>("Options").IsVisible)
            {
                PressEscape(win);
                if (f.Part<Border>("UpdateBox").IsVisible) PressEscape(win);
            }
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
                MaintenanceOwnershipScenarios(sandbox);
                CoordinatorCancelRaceScenarios(sandbox);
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
