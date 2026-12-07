using System;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

internal static class HostRefreshChannel
{
    [DllImport("kernel32.dll", SetLastError=true)]
    static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint pid);
    static string Name(Process host)
    {
        return "YGO-LAN-refresh-1-" + host.Id + "-" + host.StartTime.ToUniversalTime().Ticks;
    }

    // The host and launcher run as the same Windows user. No game-network port is opened.
    internal static void Listen(Func<string> refresh)
    {
        string name;
        using (var self = Process.GetCurrentProcess()) name = Name(self);
        var access = new PipeSecurity();
        access.SetAccessRuleProtection(true, false);
        access.AddAccessRule(new PipeAccessRule(new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl, AccessControlType.Deny));
        using (var me = WindowsIdentity.GetCurrent())
            access.AddAccessRule(new PipeAccessRule(me.User, PipeAccessRights.FullControl, AccessControlType.Allow));
        var thread = new Thread(delegate() {
            while (true)
            {
                try
                {
                    using (var pipe = new NamedPipeServerStream(name, PipeDirection.Out, 1,
                        PipeTransmissionMode.Byte, PipeOptions.None, 0, 4096, access))
                    {
                        pipe.WaitForConnection();
                        string result;
                        try { result = refresh(); }
                        catch (Exception) { result = "ERR 主機無法完成重新整理，請檢查存檔後重試。"; }
                        var bytes = Encoding.UTF8.GetBytes(result + "\n");
                        pipe.Write(bytes, 0, bytes.Length);
                    }
                }
                catch (IOException) { Thread.Sleep(150); }
                catch (UnauthorizedAccessException) { return; }
            }
        });
        thread.IsBackground = true;
        thread.Name = "YGO local host refresh";
        thread.Start();
    }

    internal static string Request(Process host)
    {
        if (host == null || host.HasExited) throw new IOException("主機已結束。");
        using (var pipe = new NamedPipeClientStream(".", Name(host), PipeDirection.In, PipeOptions.Asynchronous))
        {
            pipe.Connect(4000);
            uint pid;
            if(!GetNamedPipeServerProcessId(pipe.SafePipeHandle,out pid) || pid!=host.Id)
                throw new IOException("無法確認回覆的是目前這台主機。");
            using (var reader = new StreamReader(pipe, Encoding.UTF8))
            {
                var read = reader.ReadLineAsync();
                if (!read.Wait(60000)) throw new IOException("主機尚未回覆，請稍後再按一次確認。");
                var reply = read.Result;
                if (reply == null || !reply.StartsWith("OK ", StringComparison.Ordinal))
                    throw new IOException(reply != null && reply.StartsWith("ERR ", StringComparison.Ordinal)
                        ? reply.Substring(4) : "主機回覆不完整。");
                return reply.Substring(3);
            }
        }
    }
}
