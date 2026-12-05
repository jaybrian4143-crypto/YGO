using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Linq;
using System.Net;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

static class App {
    [STAThread] public static int Main(string[] args) {
        ServicePointManager.SecurityProtocol=SecurityProtocolType.Tls12;
        if(args.Length==1 && args[0]=="--apply-existing")return Bootstrap.ApplyExisting();
        bool offline=args.Length==1 && args[0]=="--play-offline";
        bool first;
        using(var owner=new Mutex(true,@"Local\YGO-LAN-Launcher",out first)){
            if(!first){MessageBox.Show("YGO區網版已經開啟。","YGO");return 0;}
            Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
            if(!offline && !(args.Length==1 && args[0]=="--play")){
                try{Bootstrap.Check();return 0;}
                catch(Exception ex){MessageBox.Show("無法啟動更新器。"+Environment.NewLine+ex.Message,"YGO區網版");offline=true;}
            }
            var lobby=new Lobby();
            if(offline)lobby.Text+="（更新檢查暫時無法連線）";
            Application.Run(lobby);
        }
        return 0;
    }
}

sealed class Lobby : Form {
    readonly ComboBox links=new ComboBox{DropDownStyle=ComboBoxStyle.DropDownList};
    readonly ListBox hosts=new ListBox();
    readonly TextBox code=new TextBox();
    readonly Label status=new Label{AutoSize=false};
    readonly Button refresh=new Button{Text="尋找主機"}, join=new Button{Text="加入主機"}, create=new Button{Text="開設主機"}, copy=new Button{Text="複製邀請碼",Enabled=false};
    string dir;
    Beacon beacon;
    Process server;
    bool busy,ownServer,closing;
    public Lobby(){
        Text="YGO 區網版  v"+Release.Version;AutoScaleMode=AutoScaleMode.Dpi;
        ClientSize=new Size(510,395); FormBorderStyle=FormBorderStyle.FixedDialog;MaximizeBox=false;StartPosition=FormStartPosition.CenterScreen;
        Font=new Font("Microsoft JhengHei UI",10);
        var l1=new Label{Text="同一個區網或VPN上的主機"};Place(l1,18,14,323,24);Place(refresh,362,10,130,32);
        Place(hosts,18,50,474,94);
        var l2=new Label{Text="邀請碼（找不到主機時使用）"};Place(l2,18,154,365,25);
        Place(code,18,185,322,28);Place(join,351,181,141,34);
        var l3=new Label{Text="在這個網路開設主機"};Place(l3,18,234,300,24);
        Place(links,18,262,322,29);Place(create,351,257,141,34);
        Place(copy,351,304,141,34);Place(status,18,304,315,82);
        links.Items.AddRange(Link.All());if(links.Items.Count>0)links.SelectedIndex=0;
        hosts.DoubleClick+=async (s,e)=>await Work(Join);
        refresh.Click+=async (s,e)=>await Work(Scan);
        join.Click+=async (s,e)=>await Work(Join);
        create.Click+=async (s,e)=>await Work(Create);
        copy.Click+=(s,e)=>{try { Clipboard.SetText(Beacon.Invite(((Link)links.SelectedItem).IP));status.Text="邀請碼已複製，可以傳給朋友。"; }catch(Exception ex){status.Text=ex.Message;}};
        Shown+=async (s,e)=>{dir=Game.Dir();await Work(Scan);};
        FormClosing+=OnClose;
    }
    void Place(Control c,int x,int y,int w,int h){c.SetBounds(x,y,w,h);Controls.Add(c);}
    async Task Work(Func<Task> run){
        if(busy)return;busy=true;join.Enabled=create.Enabled=refresh.Enabled=false;
        try{await run();}catch(Exception ex){status.Text=ex.Message;if(!IsDisposed)MessageBox.Show(this,ex.Message,"YGO區網版");}
        finally{busy=false;if(!IsDisposed){refresh.Enabled=true;join.Enabled=create.Enabled=beacon==null;}}
    }
    async Task Scan(){
        status.Text="正在尋找區網主機…";var found=await Task.Run(()=>Beacon.Discover());
        hosts.Items.Clear();hosts.Items.AddRange(found.ToArray());if(found.Count>0)hosts.SelectedIndex=0;
        status.Text=beacon!=null?"主機運作中。朋友進入遊戲後即可建立或加入房間。":found.Count==0?"尚未找到主機。可開設主機，或貼上朋友的邀請碼。":"選取朋友的主機後按「加入主機」。";
    }
    string SelectGame(){
        if(!Game.Valid(dir)){
            using(var f=new OpenFileDialog{Title="選取你已安裝的Master Duel",Filter="Master Duel|masterduel.exe",CheckFileExists=true}){
                if(f.ShowDialog(this)!=DialogResult.OK)throw new IOException("已取消選取遊戲。");
                dir=Path.GetDirectoryName(f.FileName);
            }
        }
        if(!Game.Valid(dir))throw new IOException("找不到完整的Master Duel安裝。");
        Directory.CreateDirectory(Game.Profile);File.WriteAllText(Path.Combine(Game.Profile,"game-dir"),dir);return dir;
    }
    async Task Join(){
        Host target=hosts.SelectedItem as Host;
        if(!string.IsNullOrWhiteSpace(code.Text)){
            var ip=Beacon.ParseInvite(code.Text);
            var found=await Task.Run(()=>Beacon.Discover(ip));target=found.FirstOrDefault();
        } else if(target!=null){
            var ip=target.Address;
            target=(await Task.Run(()=>Beacon.Discover(ip))).FirstOrDefault();
        }
        if(target==null)throw new IOException("找不到主機。請確認雙方已連上同一網路且朋友已開設主機。");
        if(!target.Compatible)throw new IOException("雙方版本或商店不同。請先從同一個GitHub Release下載相同版本。");
        var game=SelectGame();status.Text="正在連線至 "+target.Address;
        await Task.Run(()=>{
            if(!Beacon.PortOpen(target.Address,4988) || !Beacon.PortOpen(target.Address,4989))throw new IOException("已找到主機，但遊戲連接埠4988或4989無法連線。");
            Game.Install(game);Game.Configure(game,target.Address,false);
            Game.Start(Path.Combine(Game.Mod(game),"YgoMasterClient.exe"),false).Dispose();
        });
        status.Text="已啟動遊戲。請從「DUEL → Duel Room」加入房間。";
    }
    async Task Create(){
        var link=links.SelectedItem as Link;if(link==null)throw new IOException("請先連上區網或VPN。");
        var game=SelectGame();status.Text="正在準備區網主機…";
        await Task.Run(()=>{
            Game.Install(game);Game.Configure(game,link.IP,true);Firewall.Ensure(link);
            string exe=Path.Combine(Game.Mod(game),"YgoMaster.exe");
            server=Process.GetProcessesByName("YgoMaster").FirstOrDefault(p=>{try{return string.Equals(p.MainModule.FileName,exe,StringComparison.OrdinalIgnoreCase);}catch{return false;}});
            if(server==null){server=Game.Start(exe,true);ownServer=true;}
            try {
                var clock=Stopwatch.StartNew();
                while(!Beacon.PortOpen(link.IP,4988) || !Beacon.PortOpen(link.IP,4989)){
                    if(server.HasExited || clock.Elapsed.TotalSeconds>22)throw new IOException("主機未能開啟4988與4989，請確認所選網路仍連線。");
                    Thread.Sleep(220);
                }
                if(server.HasExited)throw new IOException("YgoMaster主機已關閉。");
                beacon=new Beacon(link,()=>server!=null && !server.HasExited);
                Game.Start(Path.Combine(Game.Mod(game),"YgoMasterClient.exe"),false).Dispose();
            }catch{if(beacon!=null){beacon.Dispose();beacon=null;}if(ownServer && !server.HasExited)server.Kill();ownServer=false;throw;}
        });
        links.Enabled=false;copy.Enabled=true;
        status.Text="主機已開啟。請保留此視窗，進遊戲後選「DUEL → Duel Room」。";
    }
    void OnClose(object sender,FormClosingEventArgs e){
        if(closing)return;
        if(busy){e.Cancel=true;return;}
        if(beacon!=null && ownServer && !server.HasExited){
            var ip=((Link)links.SelectedItem).IP;
            var sessions=System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections();
            if(Game.Running(Path.Combine(dir,"masterduel.exe")) || sessions.Any(c=>c.LocalEndPoint.Address.Equals(ip) &&
                (c.LocalEndPoint.Port==4988 || c.LocalEndPoint.Port==4989) && c.State==System.Net.NetworkInformation.TcpState.Established)){
                e.Cancel=true;MessageBox.Show(this,"請先退出主機上的遊戲，並等朋友離線後再關閉主機。遊玩時可將此視窗最小化。","主機使用中");return;
            }
            if(MessageBox.Show(this,"目前沒有玩家連線。關閉區網主機？","YGO區網版",MessageBoxButtons.YesNo)!=DialogResult.Yes){e.Cancel=true;return;}
        }
        closing=true;if(beacon!=null)beacon.Dispose();
        if(ownServer && server!=null && !server.HasExited)server.Kill();
        if(server!=null)server.Dispose();
    }
}
