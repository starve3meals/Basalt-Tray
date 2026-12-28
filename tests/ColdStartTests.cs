using System;
using System.Collections.Generic;
using System.IO;
using System.Net.Sockets;
using System.Text;

namespace BasaltTray
{
    internal static partial class Tests
    {
        private static Dictionary<string,object> StartupPayload(string body)
        {
            string header = "HTTP/1.0 200 OK\r\nContent-Type: application/json\r\nContent-Length: " +
                Encoding.UTF8.GetByteCount(body) + "\r\n\r\n";
            using (var stream = new MemoryStream(Encoding.UTF8.GetBytes(header + body)))
                return Basalt.Decode(stream);
        }

        private static void ColdStartScenarios()
        {
            // 首个模型注册前，Basalt 0.11 只返回目录和注册进度。
            const string row = "{\"id\":\"example\",\"object\":\"model\",\"created\":1500," +
                "\"owned_by\":\"basalt\",\"status\":{\"value\":\"starting\"}}";
            const string early = "{\"service\":\"basalt\",\"engine\":\"0.11.0\",\"models\":[" + row +
                "],\"swap\":null,\"startup\":{\"state\":\"starting\",\"total\":1,\"checked\":0,\"failed\":[]}}";
            var pending = Basalt.Parse(StartupPayload(early), "123-456");
            Check(pending.Online && pending.Starting && pending.Active && pending.Started == 0,
                "首个模型注册前已监听，但还不能操作");
            Reject<InvalidDataException>(() => Basalt.Parse(StartupPayload(early), ""), "缺少进程标识");
            Reject<InvalidDataException>(() => Basalt.Parse(StartupPayload(early.Replace("basalt","other")), "1"),
                "其他服务的启动响应");
            Reject<InvalidDataException>(() => Basalt.Parse(StartupPayload(early.Replace(row,"")), "1"),
                "启动目录不可为空");
            Reject<InvalidDataException>(() => Basalt.Parse(StartupPayload(early.Replace(row,"{}")), "1"),
                "损坏的启动目录");
            Reject<InvalidDataException>(() => Basalt.Parse(StartupPayload(early.Replace("starting","ready")), "1"),
                "已就绪仍缺少完整服务字段");
            foreach (string field in new[] { "started", "activity", "loaded" })
            {
                var broken = StartupPayload(early);
                broken[field] = null;
                Reject<InvalidDataException>(() => Basalt.Parse(broken, "1"), "残缺的常规状态 " + field);
            }

            var partial = Basalt.Parse(StartupPayload(
                "{\"service\":\"basalt\",\"model\":\"first\",\"started\":1499,\"loaded\":false," +
                "\"activity\":{\"in_flight\":0},\"startup\":{\"state\":\"starting\"},\"models\":[" +
                "{\"id\":\"first\",\"created\":1499,\"status\":{\"value\":\"unloaded\"}}," + row + "]}"), "123-456");
            var frames = new Queue<Snapshot>(new[] { new Snapshot(), pending, partial });
            Basalt.WaitForBinding(() => Basalt.BindingReady(frames.Dequeue(), 12, 12), ms => false, 1000);
            Check(frames.Count == 0 && partial.Starting && partial.Multiple,
                "从离线到监听再到首个模型注册，不必等待整个目录");
            Reject<InvalidDataException>(() => Basalt.BindingReady(pending, 13, 12), "启动中拒绝其他进程");
            Reject<InvalidDataException>(() => Basalt.BindingReady(partial, 13, 12), "注册后拒绝其他进程");
            Reject<EndOfStreamException>(() => Basalt.Decode(new MemoryStream(Encoding.ASCII.GetBytes("HTTP/1.0 2"))),
                "响应头截断");
            int waits = 0;
            Reject<Basalt.EarlyExitException>(() => Basalt.WaitForBinding(
                () => { throw new EndOfStreamException(); }, ms => ++waits == 2, 1000), "读取期间启动器退出");
            Reject<EndOfStreamException>(() => Basalt.WaitForBinding(
                () => { throw new EndOfStreamException(); }, ms => false, 1000), "截断不能冒充启动器退出");
            Reject<Basalt.EarlyExitException>(() => Basalt.WaitForBinding(
                () => { throw new InvalidOperationException(); }, ms => true, 1000), "进程已退出不再探测其他监听者");
            Reject<TimeoutException>(() => Basalt.WaitForBinding(
                () => { throw new InvalidOperationException(); }, ms => { System.Threading.Thread.Sleep(ms + 15); return false; },
                25), "最后一次等待不超额发起探测");

            var r = new Rig();
            r.Data.Starting = true;
            r.Store.Owner = new Claim { Instance = "previous", Since = 1000 };
            var pendingView = r.Engine.Step(null, true);
            Check(pendingView.Mode == Mode.Starting && !pendingView.CanManageService && !pendingView.CanApplyUpdate &&
                r.Starts == 0 && r.Store.Owner != null, "临时状态不重复启动、不改暂停凭证、不允许停服或升级");
            r = new Rig();
            r.Time = 9000;
            Check(r.Engine.Step(null, true).Mode == Mode.Ready && r.Unloads == 0 && r.Locks == 0,
                "登录复用服务时不顺带卸载已有模型");

            string log = Path.Combine(Drive, "startup.log");
            var delays = new List<int>();
            Func<View> login = () => ServiceStartup.Run(r.Engine, null, true, Drive, delays.Add);
            r = new Rig();
            r.Data.Instance = "";
            r.OnStart = () => {
                if (r.Starts == 1) throw new Basalt.EarlyExitException();
                if (r.Starts == 2) throw new IOException("private", new SocketException((int)SocketError.ConnectionReset));
                r.Data.Instance = "new";
                r.Data.Started = 1100;
                r.Data.Loaded = false;
            };
            var started = login();
            Check(r.Starts == 3 && r.Locks == 3 && delays.Count == 2 && delays[0] == 2000 && delays[1] == 4000,
                "登录暂时失败按间隔重试且每次重新持锁");
            Check(started.Mode == Mode.Cold && started.Data.Instance == "new" && File.ReadAllText(log).Contains("已注册 Cold"),
                "界面与日志使用实际启动完成的快照");
            r.Data.Instance = "";
            r.Time += 60;
            Check(ServiceStartup.Run(r.Engine, null, false, Drive, delays.Add).Mode == Mode.Offline && r.Starts == 3,
                "成功后轮询不重启已停止的服务");
            delays.Clear();
            r = new Rig();
            r.Data.Instance = "";
            r.OnStart = () => { throw new TimeoutException("private"); };
            Reject<TimeoutException>(() => login(), "登录持续超时必须上报");
            Check(r.Starts == 3 && delays.Count == 2, "登录仅允许两次重试");
            delays.Clear();
            Reject<TimeoutException>(() => ServiceStartup.Run(r.Engine, r.Look(), false, Drive, delays.Add),
                "手动失败直接上报");
            Check(r.Starts == 4 && delays.Count == 0, "手动操作不自动重试");
            r.OnStart = () => { throw new InvalidDataException("private"); };
            Reject<InvalidDataException>(() => login(), "配置或身份异常直接上报");
            Check(r.Starts == 5 && delays.Count == 0 && !File.ReadAllText(log).Contains("private"),
                "永久故障不重试，日志不含异常原文");
            r.OnStart = () => { throw new Basalt.EarlyExitException(); };
            var shared = ServiceStartup.Run(r.Engine, null, true, Drive, ms => r.Occupied = true);
            Check(shared.Mode == Mode.Handoff && r.Starts == 6, "退避期间有显卡交接则停止启动");
            r.Occupied = false;
            File.WriteAllText(log, new string('x', 65536));
            var reused = ServiceStartup.Run(r.Engine, null, true, Drive, ms => r.Data.Instance = "external");
            Check(reused.Mode == Mode.Ready && r.Starts == 7 && new FileInfo(log).Length < 65536,
                "退避时出现服务则复用，限制启动日志大小");
            File.Delete(log);
            File.Delete(Path.Combine(Drive, "idle-minutes.txt"));
        }
    }
}
