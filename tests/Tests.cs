using System;
using System.IO;
using System.Diagnostics;
using System.Text;
using System.Windows.Interop;
using System.Web.Script.Serialization;
using System.Collections.Generic;

namespace BasaltTray
{
    internal static partial class Tests
    {
        private static readonly string Dir = AppDomain.CurrentDomain.BaseDirectory;
        private static readonly string Drive = Path.Combine(Dir, "case-" + Guid.NewGuid().ToString("N"));
        private static int count;

        private static void Check(bool condition, string name)
        {
            if (!condition) throw new InvalidOperationException("未通过 " + name);
            count++;
        }

        private static void Reject<T>(Action action, string label) where T: Exception
        {
            try { action(); }
            catch (T) { Check(true,label); return; }
            throw new InvalidOperationException("未拒绝 " + label);
        }

        private static void Protocol()
        {
            var good = "{\"service\":\"basalt\",\"started\":1500,\"model\":\"test\",\"loaded\":true," +
                "\"loading\":false,\"activity\":{\"requests\":12,\"in_flight\":0,\"last_request_at\":1901}}";
            string message = "HTTP/1.1 200 OK\r\nContent-Length: " + good.Length + "\r\n\r\n"+good;
            Func<string,Dictionary<string,object>> decode = body =>
                Basalt.Decode(new MemoryStream(Encoding.UTF8.GetBytes(body)));
            string args = "python --engine-bin \"" + Paths.Engine + "\" --config=" + Paths.Config;
            Check(Peer.Matches(args,false),"完整启动参数");
            Check(!Peer.Matches(args+".old",false),"相似配置路径不接管");
            Check(!Peer.Matches(args+" --config "+Paths.Config,false),"重复参数不接管");
            Check(!Peer.Matches("python --config "+Paths.Config,false),"非引擎子进程不接管");
            var d = decode(message);
            var s = Basalt.Parse(d,"123-456");
            Check(s.Loaded && !s.Busy && s.Requests==12 && s.Last==1901 && s.Instance=="123-456-1500","状态解析");
            Check(Basalt.Parse(decode(message.Replace("in_flight\":0","in_flight\":1")),"1").Busy,"推理状态");
            foreach (string field in new[] {"swap","external_sleep","asleep","loading"})
            {
                d[field]=true;
                Check(Basalt.Parse(d,"1").Active,"识别活动或外部控制 " + field);
                d[field]=false;
            }
            d["queue_limits"]=new Dictionary<string,object>{{"waiting",1}};
            Check(Basalt.Parse(d,"1").Busy,"跨模型等待队列");
            d.Remove("queue_limits");
            d["concurrency"]=new Dictionary<string,object>{{"queued",1}};
            Check(Basalt.Parse(d,"1").Active,"队列");
            d["service"]="other";
            Reject<InvalidDataException>(()=>Basalt.Parse(d,"1"),"其他服务");
            Reject<InvalidDataException>(()=>decode(message.Replace("200","302")),"不跟随重定向");
            Reject<InvalidDataException>(()=>decode(message.Replace("Content-Length","Transfer-Encoding: chunked\r\nContent-Length")),"未知分帧");
            Reject<InvalidDataException>(()=>decode(message.Replace("Content-Length","Content-Length: 1\r\nContent-Length")),"重复长度");
            Reject<EndOfStreamException>(()=>decode(message.Substring(0,message.Length-1)),"截断");
            Reject<InvalidDataException>(()=>decode("HTTP/1.0 200 OK\r\nContent-Length: 99999999\r\n\r\n"),"长度上限");

            // 非 200 JSON 诊断透传（反例 C-3：过滤多行控制字符并提取引擎错误原因）
            string errJson = "{\"error\":{\"type\":\"server_error\",\"message\":\"insufficient Windows commit limit\\nplease increase pagefile\"}}";
            string resp503 = "HTTP/1.1 503 Service Unavailable\r\nContent-Type: application/json\r\nContent-Length: " +
                Encoding.UTF8.GetByteCount(errJson) + "\r\n\r\n" + errJson;
            BasaltApiException caught503 = null;
            try { decode(resp503); }
            catch (BasaltApiException ex) { caught503 = ex; }
            Check(caught503 != null && caught503.StatusCode == 503 &&
                caught503.Message.Contains("服务暂未就绪或资源不足") &&
                caught503.Message.Contains("insufficient Windows commit limit please increase pagefile") &&
                !caught503.Message.Contains("\n"), "非 200 JSON 错误体净化透传且消除控制换行");

            string err401 = "{\"error\":{\"type\":\"authentication_error\",\"message\":\"missing or wrong API key\"}}";
            string resp401 = "HTTP/1.1 401 Unauthorized\r\nContent-Length: " +
                Encoding.UTF8.GetByteCount(err401) + "\r\n\r\n" + err401;
            BasaltApiException caught401 = null;
            try { decode(resp401); }
            catch (BasaltApiException ex) { caught401 = ex; }
            Check(caught401 != null && caught401.StatusCode == 401 &&
                caught401.Message.Contains("本地服务鉴权未通过"), "识别 401 API Key 鉴权拦截");

            // JSONC 行注释解析与字符串内 URL/转义保护（反例 C-1）
            string jsonc = "\uFEFF{\r\n" +
                "  // 顶层行注释\r\n" +
                "  \"version\": 2,\r\n" +
                "  \"server\": {\r\n" +
                "    \"host\": \"127.0.0.1\", // 行尾注释\r\n" +
                "    \"port\": 17891,\r\n" +
                "    \"web-port\": 17895,\r\n" +
                "    \"cors-origin\": \"http://localhost:3000/a\\\"//not-comment\"\r\n" +
                "  },\r\n" +
                "  \"models\": [ { \"model\": \"models/qwen4.basalt\" } ]\r\n" +
                "}";
            var parsedCfg = Basalt.ParseConfigText(jsonc);
            Check(Basalt.ValidateServerConfig(parsedCfg) == 17895, "兼容 UTF-8 BOM、行注释及分离式回环 web-port");
            var srvBlock = (Dictionary<string, object>)parsedCfg["server"];
            Check(Convert.ToString(srvBlock["cors-origin"]).Contains("//not-comment"), "字符串字面量与转义引号内的 // 不被误剥离");

            string cfgDir = Path.Combine(Drive, "cfg-check");
            Directory.CreateDirectory(Path.Combine(cfgDir, "models"));
            string cfgPath = Path.Combine(cfgDir, "basalt_config.json");
            File.WriteAllText(cfgPath, jsonc, Encoding.UTF8);
            Check(Basalt.ResolvePanelUrl(cfgPath) == "http://127.0.0.1:17895/", "管理页面 URL 自动跟随分离 web-port");
            Check(Basalt.ComputeConfigDigest(parsedCfg) ==
                Basalt.ComputeConfigDigest(Basalt.ParseConfigText(jsonc + "\n// 仅追加注释不改变配置语义摘要\n")),
                "仅修改注释或空白不触发配置变更误报");

            Reject<InvalidDataException>(() => Basalt.ValidateServerConfig(Basalt.ParseConfigText(
                "{\"server\":{\"host\":\"127.0.0.1\",\"port\":17891,\"web-host\":\"0.0.0.0\",\"web-port\":17895}}")),
                "拒绝暴露到非回环地址的 web-host");
            Reject<InvalidDataException>(() => Basalt.ValidateServerConfig(Basalt.ParseConfigText(
                "{\"server\":{\"host\":\"127.0.0.1\",\"port\":17891,\"web-port\":17891}}")),
                "拒绝与 API 端口冲突的 web-port");
            Reject<InvalidDataException>(() => Basalt.ValidateServerConfig(Basalt.ParseConfigText(
                "{\"server\":{\"host\":\"127.0.0.1\",\"port\":17891,\"web-port\":true}}")),
                "拒绝布尔值冒充 web-port");

            // 未登记 .basalt 权重发现与分卷非首卷过滤
            File.WriteAllText(Path.Combine(cfgDir, @"models\qwen4.basalt"), "used");
            File.WriteAllText(Path.Combine(cfgDir, @"models\DeepSeek-R1.basalt"), "new1");
            File.WriteAllText(Path.Combine(cfgDir, @"models\BigMoE-01.basalt"), "shard1");
            File.WriteAllText(Path.Combine(cfgDir, @"models\BigMoE-02.basalt"), "shard2");
            string[] unreg = Basalt.ScanUnregisteredPacks(cfgPath);
            Check(unreg.Length == 2 && unreg[0] == "BigMoE-01.basalt" && unreg[1] == "DeepSeek-R1.basalt",
                "精准识别未登记 .basalt 权重并排除已登记项与分卷非首卷");
            Directory.Delete(cfgDir, true);

            // 进程命令行 API Key 提取与头部注入防护（反例 C-2）
            string parsedKey, parsedKeyFile;
            Check(Peer.Matches(args + " --api-key sk-local-99", false, out parsedKey, out parsedKeyFile) &&
                parsedKey == "sk-local-99" && parsedKeyFile == "", "提取命令行 --api-key");
            Check(Peer.Matches(args + " --api-key-file=\"D:\\Basalt\\key.txt\"", false, out parsedKey, out parsedKeyFile) &&
                parsedKey == "" && parsedKeyFile == "D:\\Basalt\\key.txt", "提取命令行 --api-key-file");
            Check(Basalt.SanitizeHeaderToken("bad\r\nInjected: 1") == "", "拦截含换行控制字符的非法密钥防头部注入");
        }

        private static void Links()
        {
            var first = new Shortcut(Drive,"--show",System.Reflection.Assembly.GetExecutingAssembly().Location);
            var other = new Shortcut(Drive,"--other",System.Reflection.Assembly.GetExecutingAssembly().Location);
            first.Set(true);first.Set(true);
            Check(first.Exists,"仅在测试专属目录创建、核对快捷方式");
            Reject<IOException>(()=>other.Set(false),"不删除不同参数的快捷方式");
            Reject<IOException>(()=>other.Set(true),"不覆盖同名快捷方式");
            first.Set(false);first.Set(false);
            Check(!first.Exists,"仅移除本项");
        }

        // 缩短超时时间并使用本测试自身作双层启动树，无须在本机启动第二个真实推理服务。
        private static void StartupTimeout()
        {
            Process parent=null,descendant=null;
            string file=Path.Combine(Drive,"slow.pid");
            try
            {
                string current=System.Reflection.Assembly.GetExecutingAssembly().Location;
                Reject<TimeoutException>(()=>Launch.UntilReady(current,"--slow-parent",Drive,id=>{
                    if (parent==null) parent=Process.GetProcessById((int)id);
                    if (descendant==null && File.Exists(file))
                        descendant=Process.GetProcessById(Int32.Parse(File.ReadAllText(file)));
                    return false;
                },2400),"未就绪启动树超时");
                Check(parent!=null && parent.WaitForExit(3000),"超时后本次启动器已退出");
                Check(descendant!=null && descendant.WaitForExit(3000),"超时后子进程不能迟到监听");
            }
            finally
            {
                if(parent!=null) parent.Dispose();
                if(descendant!=null) descendant.Dispose();
                if(File.Exists(file))File.Delete(file);
            }
        }

        [STAThread]
        private static int Main(string[] args)
        {
            if (args.Length==1 && args[0]=="--slow-child") { System.Threading.Thread.Sleep(12000); return 0; }
            if (args.Length==1 && args[0]=="--slow-parent")
            {
                var options=new ProcessStartInfo(System.Reflection.Assembly.GetExecutingAssembly().Location,"--slow-child")
                    { UseShellExecute=false,CreateNoWindow=true };
                using (var child=Process.Start(options))
                {
                    string dest=Path.Combine(Environment.CurrentDirectory,"slow.pid");
                    string temp=dest+"."+Guid.NewGuid().ToString("N");
                    File.WriteAllText(temp,child.Id.ToString());
                    File.Move(temp,dest);
                    child.WaitForExit(11000);
                }
                return 0;
            }
            Console.OutputEncoding=new UTF8Encoding(false);
            try
            {
                Directory.CreateDirectory(Drive);
                System.Windows.Media.RenderOptions.ProcessRenderMode=RenderMode.SoftwareOnly;
                StartupTimeout();
                Scenarios();
                Protocol();
                ModelScenarios();
                Links();
                UpdaterScenarios();
                Render();
                Console.WriteLine("PASS {0} · {1}",count,Path.Combine(Dir,"previews"));
                return 0;
            }
            catch(Exception e) { Console.Error.WriteLine(e); return 1; }
            finally
            {
                if(Directory.Exists(Drive) && Directory.GetFileSystemEntries(Drive).Length==0)
                    Directory.Delete(Drive);
            }
        }
    }
}
