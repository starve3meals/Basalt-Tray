using System;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;

namespace BasaltTray
{
    // 仅隔离托盘新建的启动进程及其子进程。监听确认后解除限制，日常退出托盘不会终止服务。
    internal static class Launch
    {
        private const uint Suspended = 0x00000004, NoWindow = 0x08000000;
        private const uint KillOnClose = 0x2000;
        private const uint WaitTimeout = 0x00000102;
        private const int ExtendedLimits = 9;

        [StructLayout(LayoutKind.Sequential)]
        private struct StartupInfo
        {
            internal int Size;
            internal IntPtr Reserved, Desktop, Title;
            internal uint X,Y,Width,Height,Columns,Rows,Attributes,Flags;
            internal ushort Show,Count;
            internal IntPtr Extra,Input,Output,Error;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Child
        {
            internal IntPtr Process, Thread;
            internal uint Pid,Tid;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct Limits
        {
            internal long ProcessTime,JobTime;
            internal uint Flags;
            internal UIntPtr MinSet,MaxSet;
            internal uint ActiveLimit;
            internal UIntPtr Affinity;
            internal uint Priority,Scheduling;
            internal ulong Reads,Writes,Other,ReadBytes,WriteBytes,OtherBytes;
            internal UIntPtr ProcessMemory,JobMemory,PeakProcess,PeakJob;
        }

        [DllImport("kernel32.dll",SetLastError=true)]
        private static extern IntPtr CreateJobObjectW(IntPtr security,IntPtr name);
        [DllImport("kernel32.dll",SetLastError=true)]
        private static extern bool SetInformationJobObject(IntPtr job,int kind,ref Limits info,int size);
        [DllImport("kernel32.dll",SetLastError=true,CharSet=CharSet.Unicode)]
        private static extern bool CreateProcessW(string exe,StringBuilder cmd,IntPtr security,IntPtr threadSecurity,
            bool inherit,uint flags,IntPtr env,string folder,ref StartupInfo startup,out Child child);
        [DllImport("kernel32.dll",SetLastError=true)]
        private static extern bool AssignProcessToJobObject(IntPtr job,IntPtr process);
        [DllImport("kernel32.dll",SetLastError=true)]
        private static extern uint ResumeThread(IntPtr thread);
        [DllImport("kernel32.dll",SetLastError=true)]
        private static extern bool TerminateProcess(IntPtr process,uint code);
        [DllImport("kernel32.dll",SetLastError=true)]
        private static extern uint WaitForSingleObject(IntPtr handle,uint timeout);
        [DllImport("kernel32.dll",SetLastError=true)]
        private static extern bool GetExitCodeProcess(IntPtr process,out uint exitCode);
        [DllImport("kernel32.dll")]
        private static extern bool CloseHandle(IntPtr handle);

        private static void SetPending(IntPtr job, bool pending)
        {
            var limits = new Limits { Flags = pending ? KillOnClose : 0 };
            if (!SetInformationJobObject(job,ExtendedLimits,ref limits,Marshal.SizeOf(typeof(Limits))))
                throw new Win32Exception();
        }

        // 必须先挂接再放行首条指令，杜绝启动器已派生 Python 进程才被纳入作业的竞态。
        internal static void UntilReady(string exe, string args, string directory, Func<uint,bool> check, int timeoutMs)
        {
            IntPtr job = CreateJobObjectW(IntPtr.Zero,IntPtr.Zero);
            if (job == IntPtr.Zero) throw new Win32Exception();
            var child = new Child();
            bool ready = false;
            try
            {
                SetPending(job,true);
                var data = new StartupInfo { Size = Marshal.SizeOf(typeof(StartupInfo)) };
                var command = new StringBuilder("\"" + exe + "\" " + args);
                if (!CreateProcessW(exe,command,IntPtr.Zero,IntPtr.Zero,false,Suspended|NoWindow,
                                    IntPtr.Zero,directory,ref data,out child)) throw new Win32Exception();
                if (!AssignProcessToJobObject(job,child.Process))
                {
                    int error = Marshal.GetLastWin32Error();
                    if (!TerminateProcess(child.Process,1)) throw new Win32Exception();
                    throw new Win32Exception(error);
                }
                if (ResumeThread(child.Thread) == UInt32.MaxValue) throw new Win32Exception();
                Basalt.WaitForBinding(() => check(child.Pid), ms => {
                    uint result = WaitForSingleObject(child.Process,(uint)ms);
                    if (result == UInt32.MaxValue) throw new Win32Exception();
                    return result == 0;
                },timeoutMs);
                SetPending(job,false);
                ready = true;
            }
            finally
            {
                // 失败时先关闭唯一作业句柄，使仍未就绪的启动树失效，再向外层归还交接锁。
                CloseHandle(job);
                if (child.Thread!=IntPtr.Zero) CloseHandle(child.Thread);
                if (child.Process!=IntPtr.Zero)
                {
                    if (!ready) WaitForSingleObject(child.Process,5000);
                    CloseHandle(child.Process);
                }
            }
        }

        /// <summary>
        /// 在无窗口作业隔离下同步执行外部工具并返回退出码；超时关闭作业自动终止全部派生子进程。
        /// </summary>
        internal static int RunProcess(string exe, string args, string directory, int timeoutMs)
        {
            IntPtr job = CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
            if (job == IntPtr.Zero) throw new Win32Exception();
            var child = new Child();
            bool finished = false;
            try
            {
                SetPending(job, true);
                var data = new StartupInfo { Size = Marshal.SizeOf(typeof(StartupInfo)) };
                var command = new StringBuilder("\"" + exe + "\" " + args);
                if (!CreateProcessW(exe, command, IntPtr.Zero, IntPtr.Zero, false, Suspended | NoWindow,
                                    IntPtr.Zero, directory, ref data, out child))
                    throw new Win32Exception();
                if (!AssignProcessToJobObject(job, child.Process))
                {
                    int error = Marshal.GetLastWin32Error();
                    TerminateProcess(child.Process, 1);
                    throw new Win32Exception(error);
                }
                if (ResumeThread(child.Thread) == UInt32.MaxValue) throw new Win32Exception();
                uint wait = WaitForSingleObject(child.Process, (uint)Math.Max(1, timeoutMs));
                if (wait == UInt32.MaxValue) throw new Win32Exception();
                if (wait == WaitTimeout)
                    throw new TimeoutException(I18n.T("外部工具执行超时", "External tool execution timed out"));
                uint code;
                if (!GetExitCodeProcess(child.Process, out code)) throw new Win32Exception();
                finished = true;
                return unchecked((int)code);
            }
            finally
            {
                CloseHandle(job);
                if (child.Thread != IntPtr.Zero) CloseHandle(child.Thread);
                if (child.Process != IntPtr.Zero)
                {
                    if (!finished) WaitForSingleObject(child.Process, 3000);
                    CloseHandle(child.Process);
                }
            }
        }

        /// <summary>
        /// 在无窗口作业保护下读取短命令（如 `--version`）的首行标准输出，超时或失败返回空串。
        /// </summary>
        internal static string ReadFirstLine(string exe, string args, string directory, int timeoutMs)
        {
            IntPtr job = CreateJobObjectW(IntPtr.Zero, IntPtr.Zero);
            if (job == IntPtr.Zero) return "";
            try
            {
                SetPending(job, true);
                var info = new ProcessStartInfo(exe, args) {
                    WorkingDirectory = directory,
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                    StandardOutputEncoding = Encoding.UTF8
                };
                using (var proc = Process.Start(info))
                {
                    if (proc == null) return "";
                    try { AssignProcessToJobObject(job, proc.Handle); }
                    catch (Win32Exception) { }
                    Task<string> lineTask = proc.StandardOutput.ReadLineAsync();
                    if (!proc.WaitForExit(timeoutMs)) return "";
                    if (!lineTask.Wait(1000)) return "";
                    return proc.ExitCode == 0 && lineTask.Result != null ? lineTask.Result.Trim() : "";
                }
            }
            catch (Exception) { return ""; }
            finally { CloseHandle(job); }
        }
    }
}
