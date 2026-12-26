using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace BasaltTray
{
    internal static partial class Tests
    {
        private static string ComputeSha256Lower(byte[] bytes)
        {
            using (var sha = SHA256.Create())
            {
                byte[] hash = sha.ComputeHash(bytes);
                var sb = new StringBuilder(64);
                for (int i = 0; i < hash.Length; i++) sb.Append(hash[i].ToString("x2"));
                return sb.ToString();
            }
        }

        private static void WriteRawZip(string zipPath, Dictionary<string, byte[]> entries)
        {
            if (File.Exists(zipPath)) File.Delete(zipPath);
            using (var fs = new FileStream(zipPath, FileMode.CreateNew, FileAccess.Write))
            using (var zip = new ZipArchive(fs, ZipArchiveMode.Create))
            {
                foreach (var kv in entries)
                {
                    var entry = zip.CreateEntry(kv.Key);
                    using (var s = entry.Open())
                        s.Write(kv.Value, 0, kv.Value.Length);
                }
            }
        }

        private static void PathConfigScenarios()
        {
            // 1. 缺省保持本机默认 D:\Basalt 与 17891
            var def = Paths.ParsePathSettings(null, k => null);
            Check(def.Root == @"D:\Basalt" && def.Port == 17891 &&
                def.Handoff == @"D:\ComfyUI-MCP\state\gpu-reservation.json" &&
                def.GpuLock == @"Local\ComfyUI_MCP_31bb_gpu", "无外部配置时保持本机默认路径");

            // 2. 环境变量覆盖与尾斜杠规范化
            var fromEnv = Paths.ParsePathSettings(null, k => {
                if (k == "BASALT_ROOT") return @"C:\AI\Basalt\";
                if (k == "BASALT_PORT") return "18090";
                return null;
            });
            Check(fromEnv.Root == @"C:\AI\Basalt" && fromEnv.Port == 18090, "环境变量可覆盖引擎目录与端口");

            // 3. paths.json（含 // 注释）优先级高于环境变量
            string jsonc = "{\n  // 自定义路径\n  \"basaltRoot\": \"E:/LocalLLM/Basalt/\",\n  \"port\": 17999,\n  \"gpuLockName\": \"Local\\\\Custom_Gpu_Lock\"\n}";
            var fromJson = Paths.ParsePathSettings(jsonc, k => k == "BASALT_ROOT" ? @"C:\AI\Basalt" : null);
            Check(fromJson.Root == @"E:\LocalLLM\Basalt" && fromJson.Port == 17999 &&
                fromJson.GpuLock == @"Local\Custom_Gpu_Lock", "paths.json 优先于环境变量并兼容 JSONC 行注释");

            // 4. 安全反例（S-3）：拒绝 UNC 网络路径、相对路径、越界端口与跨会话 Global 锁名注入
            var malicious = Paths.ParsePathSettings(
                "{\"basaltRoot\":\"\\\\\\\\attacker\\\\share\\\\Basalt\",\"port\":true,\"gpuLockName\":\"Global\\\\Escape\"}",
                k => k == "BASALT_ROOT" ? "relative\\path" : (k == "BASALT_PORT" ? "99999" : null));
            Check(malicious.Root == @"D:\Basalt" && malicious.Port == 17891 &&
                malicious.GpuLock == @"Local\ComfyUI_MCP_31bb_gpu",
                "拦截 UNC 远程路径、相对路径与非法端口并安全回退默认值");
        }

        private static void TraySelfUpdateCoreScenarios(string sandbox)
        {
            Check(SystemUpdateEnv.IsAllowedReleaseUrl("https://github.com/jesdga95/basalt/releases/latest/download/release.json") &&
                SystemUpdateEnv.IsAllowedReleaseUrl(TraySelfUpdater.LatestManifestUrl) &&
                !SystemUpdateEnv.IsAllowedReleaseUrl("https://github.com/other/repo/releases/latest/download/tray-release.json") &&
                !SystemUpdateEnv.IsAllowedReleaseUrl("http://github.com/starve3meals/Basalt-Tray/releases/latest/download/tray-release.json"),
                "官方发布域名白名单严格锁定 Basalt 与 Basalt-Tray 两个 HTTPS 仓库");

            string goodZip = Path.Combine(sandbox, "BasaltTray-v1.5.0-windows-x64.zip");
            WriteRawZip(goodZip, new Dictionary<string, byte[]> {
                { "BasaltTray.exe", Encoding.UTF8.GetBytes("NEW-TRAY-EXE-1.5.0") },
                { "BasaltTray.exe.config", Encoding.UTF8.GetBytes("NEW-TRAY-CFG") },
                { "opencode/basalt-tray.js", Encoding.UTF8.GetBytes("export default { id: \"basalt.tray\", v: \"1.5.0\" }") },
                { "README.md", Encoding.UTF8.GetBytes("# README") },
                { "LICENSE", Encoding.UTF8.GetBytes("MIT") }
            });
            byte[] zipBytes = File.ReadAllBytes(goodZip);
            string zipSha = ComputeSha256Lower(zipBytes);

            string mfJson = "{\"schema\":1,\"product\":\"BasaltTray\",\"version\":\"1.5.0\",\"tag\":\"v1.5.0\"," +
                "\"asset\":{\"name\":\"BasaltTray-v1.5.0-windows-x64.zip\",\"size\":" + zipBytes.Length +
                ",\"sha256\":\"" + zipSha + "\"}}";
            TrayReleaseAsset asset = TraySelfUpdater.ParseManifest(Encoding.UTF8.GetBytes(mfJson));
            Check(asset.Version == "1.5.0" && asset.Size == zipBytes.Length && asset.Sha256 == zipSha &&
                asset.DownloadUrl == "https://github.com/starve3meals/Basalt-Tray/releases/download/v1.5.0/BasaltTray-v1.5.0-windows-x64.zip",
                "解析合法的 tray-release.json 清单");

            Reject<InvalidDataException>(() => TraySelfUpdater.ParseManifest(
                Encoding.UTF8.GetBytes(mfJson.Replace("BasaltTray", "OtherProduct"))), "拒绝错误产品标识");
            Reject<InvalidDataException>(() => TraySelfUpdater.ParseManifest(
                Encoding.UTF8.GetBytes(mfJson.Replace("BasaltTray-v1.5.0-windows-x64.zip", "../evil.zip"))), "拒绝非法归档文件名");

            // 解包安全测试：拦截 SHA-256 篡改与未授权夹带文件
            string stageOk = Path.Combine(sandbox, "stage-ok");
            StagedTrayBundle bundle = TraySelfUpdater.ExtractAndVerifyArchive(
                goodZip, zipSha, "1.5.0", stageOk, CancellationToken.None, false);
            Check(File.Exists(bundle.ExePath) && File.Exists(bundle.ConfigPath) && File.Exists(bundle.OpenCodePluginPath),
                "单句柄 SHA-256 核验通过并解出核心受管文件");

            Reject<InvalidDataException>(() => TraySelfUpdater.ExtractAndVerifyArchive(
                goodZip, new String('0', 64), "1.5.0", Path.Combine(sandbox, "stage-badsha"), CancellationToken.None, false),
                "拦截 SHA-256 不匹配的托盘更新包");

            string unauthorizedZip = Path.Combine(sandbox, "unauth.zip");
            WriteRawZip(unauthorizedZip, new Dictionary<string, byte[]> {
                { "BasaltTray.exe", Encoding.UTF8.GetBytes("EXE") },
                { "malicious.dll", Encoding.UTF8.GetBytes("DLL") }
            });
            Reject<InvalidDataException>(() => TraySelfUpdater.ExtractAndVerifyArchive(
                unauthorizedZip, null, "1.5.0", Path.Combine(sandbox, "stage-unauth"), CancellationToken.None, false),
                "拦截包含未授权附加文件的托盘归档");

            // 原位 .old 原子热替换、拉起失败无损回滚（S-2）与 OpenCode 插件签名保护同步（S-4）
            string installRoot = Path.Combine(sandbox, "InstallRepo");
            string binDir = Path.Combine(installRoot, "bin");
            string repoOcDir = Path.Combine(installRoot, "opencode");
            string userOcDir = Path.Combine(sandbox, "UserOpenCode");
            Directory.CreateDirectory(binDir);
            Directory.CreateDirectory(repoOcDir);
            Directory.CreateDirectory(userOcDir);

            string targetExe = Path.Combine(binDir, "BasaltTray.exe");
            string targetCfg = targetExe + ".config";
            string repoPlugin = Path.Combine(repoOcDir, "basalt-tray.js");
            string userManagedPlugin = Path.Combine(userOcDir, "managed.js");
            string userForeignPlugin = Path.Combine(userOcDir, "foreign.js");
            File.WriteAllText(targetExe, "OLD-RUNNING-EXE");
            File.WriteAllText(targetCfg, "OLD-CFG");
            File.WriteAllText(repoPlugin, "export default { id: \"basalt.tray\", v: \"1.3.0\" }");
            File.WriteAllText(userManagedPlugin, "export default { id: \"basalt.tray\", v: \"1.3.0\" }");
            File.WriteAllText(userForeignPlugin, "export default { id: \"custom.user.script\" }");

            // 反例 1：非受管用户脚本绝不被覆盖；且当拉起新进程失败时，已改名的 .old 原位无损回滚！
            Reject<IOException>(() => TraySelfUpdater.ApplyStagedBundleAndRelaunch(
                bundle, targetExe, userForeignPlugin, (exe, arg) => false),
                "接力进程启动失败时抛出异常触发回滚");
            Check(File.ReadAllText(targetExe) == "OLD-RUNNING-EXE" &&
                File.ReadAllText(targetCfg) == "OLD-CFG" &&
                !File.Exists(targetExe + ".old") &&
                File.ReadAllText(userForeignPlugin) == "export default { id: \"custom.user.script\" }",
                "自更新接力失败时原二进制与配置 100% 无损恢复，且不覆盖非受管插件文件");

            // 正例：成功原位替换、同步已安装受管 OpenCode 插件并以 --relaunch 拉起新实例，随后清理 .old
            string launchedExe = "", launchedArg = "";
            TraySelfUpdater.ApplyStagedBundleAndRelaunch(
                bundle, targetExe, userManagedPlugin, (exe, arg) => { launchedExe = exe; launchedArg = arg; return true; });
            Check(launchedExe == targetExe && launchedArg == "--relaunch" &&
                File.ReadAllText(targetExe) == "NEW-TRAY-EXE-1.5.0" &&
                File.ReadAllText(targetCfg) == "NEW-TRAY-CFG" &&
                File.ReadAllText(targetExe + ".old") == "OLD-RUNNING-EXE" &&
                File.ReadAllText(userManagedPlugin).Contains("1.5.0") &&
                File.ReadAllText(repoPlugin).Contains("1.5.0"),
                "原位 .old 原子替换成功、受管 OpenCode 插件自动同步并以 --relaunch 唤醒接力实例");

            TraySelfUpdater.CleanupOldBinaries(targetExe);
            Check(!File.Exists(targetExe + ".old") && !File.Exists(targetCfg + ".old") &&
                File.ReadAllText(targetExe) == "NEW-TRAY-EXE-1.5.0",
                "新实例启动后自动清理遗留的 .old 二进制与配置备份");

            // 后台提交期双向互锁测试（HIGH-1）：宿主执行引擎操作期间阻止替换退出，拉起异常时可靠释放提交门禁
            string emitDir = Path.Combine(sandbox, "emit-pe");
            Directory.CreateDirectory(emitDir);
            var asmName = new System.Reflection.AssemblyName("BasaltTray") { Version = new Version(1, 5, 0, 0) };
            var asmBuilder = AppDomain.CurrentDomain.DefineDynamicAssembly(
                asmName, System.Reflection.Emit.AssemblyBuilderAccess.Save, emitDir);
            asmBuilder.DefineDynamicModule("BasaltTray.exe", "BasaltTray.exe");
            asmBuilder.Save("BasaltTray.exe");
            string emittedPe = Path.Combine(emitDir, "BasaltTray.exe");

            string realZip = Path.Combine(sandbox, "BasaltTray-v1.5.0-pe.zip");
            WriteRawZip(realZip, new Dictionary<string, byte[]> {
                { "BasaltTray.exe", File.ReadAllBytes(emittedPe) }
            });
            byte[] realZipBytes = File.ReadAllBytes(realZip);
            string realZipSha = ComputeSha256Lower(realZipBytes);
            string realMf = "{\"schema\":1,\"product\":\"BasaltTray\",\"version\":\"1.5.0\",\"tag\":\"v1.5.0\"," +
                "\"asset\":{\"name\":\"BasaltTray-v1.5.0-windows-x64.zip\",\"size\":" + realZipBytes.Length +
                ",\"sha256\":\"" + realZipSha + "\"}}";
            var stubEnv = new StubTrayUpdateEnv(Encoding.UTF8.GetBytes(realMf), realZipBytes);

            string gatedExe = Path.Combine(sandbox, "gated", "BasaltTray.exe");
            Directory.CreateDirectory(Path.GetDirectoryName(gatedExe));
            File.WriteAllText(gatedExe, "RUNNING-1.4.0");
            bool hostBusy = true;
            int gateAcquires = 0, gateReleases = 0, relaunches = 0;
            bool allowRelaunch = false;
            var doneEvent = new ManualResetEventSlim(false);
            using (var coord = new TraySelfUpdater(
                stubEnv,
                Path.Combine(sandbox, "store"),
                "1.4.0",
                gatedExe,
                "",
                (exe, arg) => { relaunches++; return allowRelaunch; },
                () => {
                    gateAcquires++;
                    return hostBusy ? "引擎正在执行操作，请待完成后再点击立即更新" : null;
                },
                () => { gateReleases++; }))
            {
                coord.RelaunchReady += () => doneEvent.Set();
                coord.BeginCheck();
                WaitTrayPhase(coord, TrayUpdatePhase.Available);

                // 情况 A：宿主正忙（如引擎正在升级），下载校验后提交门禁拦截，绝不改写二进制亦不退出
                coord.BeginDownloadAndApply();
                WaitTrayPhase(coord, TrayUpdatePhase.Available, "引擎正在执行操作");
                Check(gateAcquires == 1 && gateReleases == 0 && relaunches == 0 &&
                    !doneEvent.IsSet && File.ReadAllText(gatedExe) == "RUNNING-1.4.0" &&
                    coord.Snapshot().Candidate != null,
                    "宿主忙碌时托盘热更新在提交门禁处安全退回待更新态，绝不腰斩在途引擎操作");

                // 情况 B：宿主空闲获取门禁成功，但拉起接力进程失败 -> 无损回滚且必调 releaseCommitGate 解锁宿主
                hostBusy = false;
                allowRelaunch = false;
                coord.BeginDownloadAndApply();
                WaitTrayPhase(coord, TrayUpdatePhase.Failed);
                Check(gateAcquires == 2 && gateReleases == 1 && relaunches == 1 &&
                    !doneEvent.IsSet && File.ReadAllText(gatedExe) == "RUNNING-1.4.0",
                    "提交期拉起接力进程失败时原二进制无损回滚且可靠释放宿主提交门禁");
            }
        }

        private static void WaitTrayPhase(TraySelfUpdater coord, TrayUpdatePhase expected, string msgContains = null)
        {
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (sw.ElapsedMilliseconds < 4000)
            {
                var s = coord.Snapshot();
                if (s.Phase == expected && (msgContains == null || (s.Message != null && s.Message.Contains(msgContains))))
                    return;
                Thread.Sleep(15);
            }
            throw new InvalidOperationException("等待托盘自更新状态超时：" + expected + "（当前：" + coord.Snapshot().Phase + "）");
        }

        private sealed class StubTrayUpdateEnv : IUpdateEnv
        {
            private readonly byte[] manifest;
            private readonly byte[] archive;
            internal StubTrayUpdateEnv(byte[] manifest, byte[] archive)
            {
                this.manifest = manifest;
                this.archive = archive;
            }
            public byte[] FetchSmall(string url, int maxBytes, CancellationToken cancel) { return manifest; }
            public void DownloadFile(string url, string destinationPath, long expectedBytes, Action<int> progress, CancellationToken cancel)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(destinationPath));
                File.WriteAllBytes(destinationPath, archive);
                if (progress != null) progress(100);
            }
            public int? ReadNvidiaDriverMajor() { return 580; }
            public string FindUvExecutable() { return @"C:\uv\uv.exe"; }
            public long GetAvailableFreeBytes(string directory) { return 10L << 30; }
            public void RunChecked(string exe, string arguments, string workingDirectory, int timeoutMs, string stepLabel) { }
            public string ReadBinaryVersion(string engineExe, string workingDirectory) { return "0.11.0"; }
        }

        private static void TraySelfUpdateFlyoutScenarios()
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
                    Instance = "srv-self", Model = "qwen4-35b-a3b", EngineVersion = "0.11.0",
                    Loaded = true, Used = 22600, Total = 24463, Temperature = 54,
                    RamUsedGiB = 39.4, RamTotalGiB = 63.4
                };
                var ready = new View(Mode.Ready, ActionKind.Pause, snap, "约 22 分钟后自动卸载");
                int trayChecks = 0, trayApplies = 0, trayDismisses = 0;
                f.CheckTrayUpdate += () => trayChecks++;
                f.ApplyTrayUpdate += () => trayApplies++;
                f.DismissTrayUpdate += () => trayDismisses++;

                f.Theme(false);
                f.UpdateOptions(30, true);
                f.UpdateUpgrade(new UpdateStatus { InstalledVersion = "0.11.0", Phase = UpdatePhase.Idle });
                f.UpdateTraySelf(new TrayUpdateStatus { CurrentVersion = "1.4.0", Phase = TrayUpdatePhase.Idle });
                f.Display(ready);
                win.Show();
                win.UpdateLayout();
                double baseHeight = win.ActualHeight;

                Check(f.Part<TextBlock>("FooterVersion").Text == "Basalt Tray · v1.4.0" &&
                    !f.Part<Border>("TrayUpdateBar").IsVisible &&
                    !f.Part<TextBlock>("TrayUpdateBadge").IsVisible,
                    "静止态页脚显示 v1.4.0 微胶囊且隐藏自更新条");

                Click(f.Part<Button>("TrayUpdateBtn"));
                Check(trayChecks == 1, "点击页脚版本号触发托盘自更新检查");

                // 已是最新时仅在页脚右侧显示温和徽标，不撑高窗口
                f.UpdateTraySelf(new TrayUpdateStatus {
                    CurrentVersion = "1.4.0", Phase = TrayUpdatePhase.UpToDate
                });
                win.UpdateLayout();
                Check(f.Part<TextBlock>("TrayUpdateBadge").IsVisible &&
                    f.Part<TextBlock>("TrayUpdateBadge").Text == "· 已是最新" &&
                    !f.Part<Border>("TrayUpdateBar").IsVisible &&
                    Math.Abs(win.ActualHeight - baseHeight) < 0.5,
                    "托盘已是最新时原位显示徽标且窗口高度零膨胀");

                // 发现新版本时展开紧凑原位更新条，支持明暗渲染与 Esc 收起
                f.UpdateTraySelf(new TrayUpdateStatus {
                    CurrentVersion = "1.4.0",
                    TargetVersion = "1.5.0",
                    Phase = TrayUpdatePhase.Available,
                    Message = "发现托盘新版本 v1.5.0 · 98 KB\n热更新全程不中断模型服务"
                });
                win.UpdateLayout();
                Check(f.Part<Border>("TrayUpdateBar").IsVisible &&
                    f.Part<TextBlock>("TrayUpdateBadge").Text == "· 可升 v1.5.0" &&
                    (string)f.Part<Button>("TrayUpdateAction").Content == "立即更新",
                    "发现新版托盘时原位展开紧凑自更新条");
                Keyboard.ClearFocus();
                Capture(f, "light-tray-self-update");
                f.Theme(true);
                Capture(f, "dark-tray-self-update");

                Click(f.Part<Button>("TrayUpdateAction"));
                Check(trayApplies == 1, "点击立即更新触发托盘热更新流程");

                // 双向 UI 互锁断言：托盘热更新下载期间禁用引擎切换/回滚/服务管理；引擎切换期间禁用托盘立即更新
                f.UpdateUpgrade(new UpdateStatus {
                    InstalledVersion = "0.10.0", TargetVersion = "0.11.0",
                    Phase = UpdatePhase.ReadyToApply, StagedDir = @"D:\Basalt\staged"
                });
                f.UpdateTraySelf(new TrayUpdateStatus {
                    CurrentVersion = "1.4.0", TargetVersion = "1.5.0",
                    Phase = TrayUpdatePhase.Downloading, Percent = 45, Message = "正在下载托盘 v1.5.0 · 45%"
                });
                win.UpdateLayout();
                Check(!f.Part<Button>("UpdatePrimary").IsEnabled &&
                    !f.Part<Button>("ServiceMenu").IsEnabled &&
                    !f.Part<Button>("Primary").IsEnabled &&
                    !f.Part<Button>("Quit").IsEnabled,
                    "托盘热更新下载期间自动灰置引擎升级应用、服务管理与主操作按钮");

                f.UpdateTraySelf(new TrayUpdateStatus {
                    CurrentVersion = "1.4.0", TargetVersion = "1.5.0",
                    Phase = TrayUpdatePhase.Available, Message = "发现托盘新版本 v1.5.0 · 98 KB\n热更新全程不中断模型服务"
                });
                f.UpdateUpgrade(new UpdateStatus {
                    InstalledVersion = "0.10.0", TargetVersion = "0.11.0", Phase = UpdatePhase.Applying
                });
                win.UpdateLayout();
                Check(!f.Part<Button>("TrayUpdateAction").IsEnabled && !f.Part<Button>("TrayUpdateBtn").IsEnabled,
                    "引擎停机升级期间自动灰置托盘自更新触发按钮");

                f.UpdateUpgrade(new UpdateStatus { InstalledVersion = "0.11.0", Phase = UpdatePhase.Idle });
                win.UpdateLayout();

                // ReadyToApply 自动展开了引擎更新抽屉：首次 Esc 先收起抽屉，再次 Esc 收起页脚自更新条并归还焦点
                if (f.Part<Border>("UpdateBox").IsVisible)
                    PressEscape(win);
                PressEscape(win);
                win.UpdateLayout();
                Check(!f.Part<Border>("TrayUpdateBar").IsVisible && trayDismisses == 1 &&
                    f.Part<Button>("TrayUpdateBtn").IsKeyboardFocused,
                    "Esc 可收起托盘自更新条并将键盘焦点归还页脚版本号按钮");
            }
            finally { f.AllowClose = true; win.Close(); }
        }

        private static void TraySelfUpdateSuite()
        {
            string sandbox = Path.Combine(Drive, "tray-self-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(sandbox);
            try
            {
                PathConfigScenarios();
                TraySelfUpdateCoreScenarios(sandbox);
                TraySelfUpdateFlyoutScenarios();
            }
            finally
            {
                if (Directory.Exists(sandbox)) Directory.Delete(sandbox, true);
            }
        }
    }
}
