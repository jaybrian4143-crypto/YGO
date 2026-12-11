using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

static class HostControls {
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern IntPtr CreateDesktop(string name,IntPtr device,IntPtr mode,int flags,uint access,IntPtr security);
    [DllImport("user32.dll")] static extern bool SetThreadDesktop(IntPtr desktop);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern IntPtr FindWindow(string cls,string title);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hwnd,uint msg,IntPtr w,IntPtr l);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd,out uint pid);
    static void Expect(bool ok,string message){if(!ok)throw new Exception(message);}
    static void Until(Func<bool> condition){
        var timer=Stopwatch.StartNew();
        while(!condition()){
            Application.DoEvents();Thread.Sleep(10);
            if(timer.Elapsed.TotalSeconds>12)throw new Exception("Host control test timed out");
        }
    }
    internal static void Check(string dir,Link loopback){
        Exception error=null;
        var thread=new Thread(delegate(){try{CheckOnDesktop(dir,loopback);}catch(Exception ex){error=ex;}});
        thread.IsBackground=true;thread.SetApartmentState(ApartmentState.STA);thread.Start();
        if(!thread.Join(45000))throw new Exception("Isolated UI timed out");
        if(error!=null)throw new Exception("Host control test failed",error);
    }
    static void AnswerStop(Button action,bool yes){
        bool answered=false;
        using(var timer=new System.Windows.Forms.Timer{Interval=70}){
            timer.Tick+=(s,e)=>{
                var dialog=FindWindow("#32770","結束主機");uint pid;
                if(dialog!=IntPtr.Zero && GetWindowThreadProcessId(dialog,out pid)!=0 && pid==Process.GetCurrentProcess().Id){
                    answered=PostMessage(dialog,0x111,new IntPtr(yes?6:7),IntPtr.Zero);timer.Stop();
                }
            };
            timer.Start();action.PerformClick();
        }
        Expect(answered,"Expected active-session confirmation");
    }
    static void CheckOnDesktop(string dir,Link loopback){
        var desktop=CreateDesktop("YGO-controls-"+Guid.NewGuid().ToString("N"),IntPtr.Zero,IntPtr.Zero,0,0x1ff,IntPtr.Zero);
        if(desktop==IntPtr.Zero || !SetThreadDesktop(desktop))throw new Exception("Isolated test desktop unavailable");
        const BindingFlags fields=BindingFlags.NonPublic|BindingFlags.Instance;
        var profile=typeof(Game).GetField("Profile",BindingFlags.NonPublic|BindingFlags.Static);
        profile.SetValue(null,Path.Combine(dir,"fixture-profile"));
        using(var form=new Lobby()){
            form.Show();
            var buttons=form.Controls.OfType<Button>().ToArray();
            var action=buttons.Single(b=>b.Text=="開設主機");
            var reload=buttons.Single(b=>b.Text=="重新整理主機");
            var join=buttons.Single(b=>b.Text=="加入主機");var invite=buttons.Single(b=>b.Text=="複製邀請碼");
            var net=form.Controls.OfType<ComboBox>().Single();net.Items.Add(loopback);net.SelectedItem=loopback;
            Until(()=>action.Enabled && join.Enabled);
            Expect(!reload.Enabled,"Guest must not have host refresh");
            typeof(Lobby).GetField("dir",fields).SetValue(form,dir);
            action.PerformClick();
            Expect(action.Text=="結束主機" && action.Enabled,"Cannot end during preparation");
            action.PerformClick();Until(()=>action.Text=="開設主機" && action.Enabled);
            Expect(form.Visible && join.Enabled && !invite.Enabled,"Cancel did not restore idle lobby");
            string ready=Path.Combine(dir,"fixture-port");
            using(var host=Process.Start(new ProcessStartInfo(Assembly.GetExecutingAssembly().Location,"--host-fixture \""+ready+"\""){UseShellExecute=false,CreateNoWindow=true})){
                try{
                    // The fixture may still hold the file it is writing: such a read counts as "not ready yet".
                    int port=0;Until(()=>{try{return File.Exists(ready) && int.TryParse(File.ReadAllText(ready),out port);}catch(IOException){return false;}});
                    Expect(Beacon.PortOpen(IPAddress.Loopback,port),"TCP fixture not ready");
                    using(var beacon=new Beacon(loopback,()=>!host.HasExited,0)){
                        int udp=beacon.BoundPort;
                        typeof(Lobby).GetField("beacon",fields).SetValue(form,beacon);
                        typeof(Lobby).GetField("ownServer",fields).SetValue(form,true);
                        typeof(Lobby).GetField("server",fields).SetValue(form,Process.GetProcessById(host.Id));
                        typeof(Lobby).GetMethod("UpdateControls",fields).Invoke(form,null);
                        Expect(action.Text=="結束主機" && invite.Enabled,"Cannot end active host");
                        Expect(reload.Enabled,"Host refresh unavailable");
                        reload.PerformClick();
                        Until(()=>reload.Enabled && form.Controls.OfType<Label>().Any(l=>l.Text=="fixture refreshed"));
                        Expect(!host.HasExited && invite.Enabled,"Refreshing stopped host or discovery");
                        string game=Path.Combine(dir,"masterduel.exe");
                        File.Copy(Assembly.GetExecutingAssembly().Location,game,true);
                        using(var client=Process.Start(new ProcessStartInfo(game,"--host-fixture \""+ready+".client\""){UseShellExecute=false,CreateNoWindow=true})){
                            try{
                                Until(()=>File.Exists(ready+".client"));
                                AnswerStop(action,false);
                                Expect(!host.HasExited && invite.Enabled,"Declining stop did not keep host active");
                                AnswerStop(action,true);Until(()=>action.Text=="開設主機" && action.Enabled);
                                Expect(!client.HasExited,"Ending host also terminated game");
                            }finally{if(!client.HasExited){client.Kill();client.WaitForExit();}}
                        }
                        Expect(host.HasExited && !Beacon.PortOpen(IPAddress.Loopback,port),"Host TCP listener still active");
                        using(var rebound=new UdpClient(new IPEndPoint(IPAddress.Any,udp))){}
                        Expect(form.Visible && join.Enabled && net.Enabled && !invite.Enabled,"Stop did not restore lobby");
                    }
                }finally{if(!host.HasExited)host.Kill();}
            }
        }
    }
}
