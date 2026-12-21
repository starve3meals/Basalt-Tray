using System;
using System.IO;

namespace BasaltTray
{
    // 同一对象模拟接口与互斥协议，任何未持锁的写入都让测试失败。
    internal static partial class Tests
    {
        private sealed class Rig : IService, IGuard, IDisposable
        {
            internal readonly Snapshot Data = new Snapshot {
                Instance = "server-A", Model = "example", Loaded = true, Last = 1000, Requests = 2
            };
            internal readonly LocalStore Store;
            internal long Time = 1100;
            internal Controller Engine;
            internal bool Occupied, Refuse, FailPause, Stuck, TakeOver;
            internal int Pauses, Starts, Resumes, Unloads, Locks;
            internal long? Used = 22000;
            private bool held;
            internal Action OnLock;
            internal Rig()
            {
                Store = new LocalStore(Drive);
                Store.Owner = null;
                Store.Minutes = 30;
                Restart();
            }
            internal void Restart() { Engine = new Controller(this,this,Store,()=>Time); }
            internal View Run(View press=null) { return Engine.Step(press); }
            internal View Look() { return Engine.Step(null,false,true); }
            public bool Reserved { get { return Occupied; } }
            public IDisposable TryAcquire()
            {
                Locks++;
                if (Refuse) return null;
                if (held) throw new InvalidOperationException("重复获取显卡锁");
                held = true;
                if (OnLock != null) OnLock();
                return this;
            }
            public void Dispose() { held=false; }
            private void RequireLock(Snapshot s)
            {
                if (!held || Occupied || (s != null && Data.Instance!=s.Instance)) throw new InvalidOperationException("无锁写入");
            }
            public Snapshot Read()
            {
                return new Snapshot {Instance=Data.Instance,Model=Data.Model,Started=Data.Started,
                    Loaded=Data.Loaded,Busy=Data.Busy,Loading=Data.Loading,Starting=Data.Starting,
                    Held=Data.Held,Paused=Data.Paused,Last=Data.Last,Requests=Data.Requests};
            }
            public long? Dedicated(Snapshot s) { return Used; }
            public void Start() { RequireLock(null); Starts++; }
            public void Unload(Snapshot s)
            {
                RequireLock(s); Unloads++;
                Data.Loaded=false;
            }
            public string Pause(Snapshot s)
            {
                RequireLock(s); Pauses++;
                Data.Paused=true;
                if (FailPause) throw new IOException("故障演练");
                if (s.Busy || Stuck) return "busy";
                Data.Loaded=false;
                Used=0;
                if (TakeOver) Data.Instance="server-B";
                return s.Loaded ? "unloaded" : "not loaded";
            }
            public void Resume(Snapshot s)
            {
                RequireLock(s); Resumes++;
                Data.Paused=false; Data.Loaded=true;
            }
        }

        private static void Scenarios()
        {
            var st=new LocalStore(Drive);
            Check(st.Minutes==30,"默认时长");
            foreach (int choice in LocalStore.Choices)
            {
                st.Minutes=choice;
                Check(new LocalStore(Drive).Minutes==choice,"重开保留 " + choice);
            }
            Reject<ArgumentOutOfRangeException>(()=>st.Minutes=-1,"非法时长");
            var r=new Rig();r.Time=2799;
            Check(r.Run().Mode==Mode.Ready && r.Locks==0,"1799 秒保持，轮询不抢锁");
            r.Time++;
            Check(r.Look().Mode==Mode.Ready && r.Locks==0,"只读查询不执行");
            Check(r.Run().Mode==Mode.Cold && r.Unloads==1 && !r.Data.Paused,"1800 秒执行普通卸载");
            r.Data.Loaded=true;
            Check(r.Run().Mode==Mode.Ready && r.Unloads==1,"下次已加载不立刻再卸载");
            r.Time+=1800;r.Store.Minutes=0;r.Run();
            Check(r.Unloads==1,"从不卸载");

            r=new Rig(); r.Data.Last=0;r.Time=9999;
            Check(r.Run().Mode==Mode.Ready,"缺少最后时间时从发现开始");
            r.Time+=1800;r.Data.Busy=true;
            Check(r.Run().Mode==Mode.Busy && r.Unloads==0,"忙碌不卸载");
            r.Data.Busy=false;
            Check(r.Run().Mode==Mode.Ready && r.Unloads==0,"忙碌结束重新计时");
            r.Data.Held=true;
            Check(r.Run().Mode==Mode.External && r.Look().Action==ActionKind.None,"不干预外部休眠");
            r=new Rig();r.Time=9500;r.Data.Loading=true;
            Check(r.Run().Mode==Mode.Busy && r.Unloads==0,"加载不卸载");
            r=new Rig();r.Time=9500;r.Data.Starting=true;
            Check(r.Run().Mode==Mode.Starting && r.Unloads==0,"启动期间不操作");
            r=new Rig();r.Time=3000;r.OnLock=()=>r.Data.Requests++;
            r.Run();Check(r.Unloads==0,"卸载前有新请求");
            r=new Rig();r.Time=3000;r.OnLock=()=>r.Data.Busy=true;
            r.Run();Check(r.Unloads==0,"检查后开始推理");
            r=new Rig();r.Time=3000;r.OnLock=()=>r.Occupied=true;
            Check(r.Run().Mode==Mode.Handoff && r.Unloads==0,"锁内出现占用记录");

            r=new Rig();r.Data.Instance="";
            var start=r.Run();
            Check(start.Mode==Mode.Offline && r.Starts==0,"离线不自拉起");
            Check(r.Engine.Step(null,true).Mode==Mode.Starting && r.Starts==1,"登录静默启动一次");
            r.Run(start);r.Time+=60;
            Check(r.Run().Mode==Mode.Offline && r.Starts==1,"启动失败不死循环");
            r.Run(r.Look());Check(r.Starts==2,"用户可以重试");
            r=new Rig();r.Data.Instance="";r.Occupied=true;
            Check(r.Engine.Step(null,true).Mode==Mode.Handoff && r.Starts==0,"交接时登录不抢服务");
            r=new Rig();
            Check(r.Engine.Step(null,true).Mode==Mode.Ready && r.Starts==0,"登录复用");
            var startPause=r.Look();r.Data.Instance="server-C";r.Run(startPause);
            Check(r.Pauses==0,"切换实例后旧点击失效");
            startPause=r.Look();r.Refuse=true;
            Check(r.Run(startPause).Mode==Mode.Handoff && r.Pauses==0,"互斥冲突不暂停");
            r=new Rig();r.Data.Paused=true;
            Check(r.Run().Mode==Mode.External && r.Look().Action==ActionKind.None,"外部暂停无法托盘恢复");

            r=new Rig();r.Data.Busy=true;
            Check(r.Run(r.Look()).Mode==Mode.Draining && r.Pauses==1,"先停新请求");
            r.Time+=500;
            Check(r.Run().Action==ActionKind.None && r.Pauses==1,"长推理不强制释放");
            r.Data.Busy=false;
            Check(r.Run().Mode==Mode.Draining && r.Pauses==2,"长任务结束后自动释放并等待读数");
            r.Time+=3;
            var resume=r.Run();
            Check(resume.Mode==Mode.Paused && resume.Detail.Contains("GiB") && !r.Data.Loaded,"按进程核实释放量");
            r.Restart();
            Check(r.Run().Action==ActionKind.Resume && r.Resumes==0,"退出重开保留暂停");
            r.Occupied=true;
            Check(r.Run(resume).Mode==Mode.Handoff && r.Resumes==0,"交接禁止恢复");
            r.Occupied=false;
            Check(r.Run(resume).Mode==Mode.Ready && r.Resumes==1 && r.Store.Owner==null,"同实例手动恢复");
            r.Run(resume);
            Check(r.Resumes==1 && r.Unloads==0,"按钮重复点击不反转");
            r=new Rig();r.Data.Loaded=false;r.Used=null;
            Check(r.Run(r.Look()).Action==ActionKind.Resume && !r.Data.Loaded,"待命时也能阻止后台请求");
            r.Data.Instance="server-B";
            Check(r.Run().Mode==Mode.External && r.Store.Owner==null,"暂停后换进程不能继承");
            r=new Rig();r.TakeOver=true;
            Check(r.Run(r.Look()).Mode==Mode.External && r.Store.Owner==null,"确认前已换实例");
            r=new Rig();r.FailPause=true;
            Reject<IOException>(()=>r.Run(r.Look()),"中途掉线");
            Check(r.Run().Mode==Mode.External && r.Store.Owner==null,"未确认绝不恢复");
            r=new Rig();r.Run(r.Look());r.Time+=3;resume=r.Run();
            r.Data.Requests++;
            Check(r.Run(resume).Mode==Mode.External && r.Resumes==0,"暂停后曾有新活动失去归属");
            r=new Rig();r.Run(r.Look());r.Time+=3;resume=r.Run();
            r.OnLock=()=>r.Data.Held=true;
            Check(r.Run(resume).Mode==Mode.External && r.Resumes==0,"获取锁后发现他方接手");
            r=new Rig();r.Stuck=true;r.Run(r.Look());
            for(int i=0;i<8;i++) {r.Time+=4;r.Run();}
            Check(r.Pauses==5 && r.Look().Action==ActionKind.Finish,"持续忙时限次不假报成功");
            r.Stuck=false;r.Run(r.Look());r.Time+=3;
            Check(r.Run().Mode==Mode.Paused && r.Pauses==6,"用户重试可恢复流程");
            r.Store.Owner=null;
            File.Delete(Path.Combine(Drive,"idle-minutes.txt"));
        }
    }
}
