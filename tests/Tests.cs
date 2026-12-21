using System;
using System.IO;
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
            d["concurrency"]=new Dictionary<string,object>{{"queued",1}};
            Check(Basalt.Parse(d,"1").Active,"队列");
            d["service"]="other";
            Reject<InvalidDataException>(()=>Basalt.Parse(d,"1"),"其他服务");
            Reject<InvalidDataException>(()=>decode(message.Replace("200","302")),"不跟随重定向");
            Reject<InvalidDataException>(()=>decode(message.Replace("Content-Length","Transfer-Encoding: chunked\r\nContent-Length")),"未知分帧");
            Reject<InvalidDataException>(()=>decode(message.Replace("Content-Length","Content-Length: 1\r\nContent-Length")),"重复长度");
            Reject<EndOfStreamException>(()=>decode(message.Substring(0,message.Length-1)),"截断");
            Reject<InvalidDataException>(()=>decode("HTTP/1.0 200 OK\r\nContent-Length: 99999999\r\n\r\n"),"长度上限");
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

        [STAThread]
        private static int Main()
        {
            Console.OutputEncoding=new UTF8Encoding(false);
            try
            {
                Directory.CreateDirectory(Drive);
                System.Windows.Media.RenderOptions.ProcessRenderMode=RenderMode.SoftwareOnly;
                Scenarios();
                Protocol();
                Links();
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
