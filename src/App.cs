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
    readonly Button reload=new Button{Text="重新整理主機",Enabled=false};
    readonly Button refresh=new Button{Text="尋找主機"}, join=new Button{Text="加入主機"}, create=new Button{Text="開設主機"}, copy=new Button{Text="複製邀請碼",Enabled=false};
    readonly Button agent=new Button{Text="LLM建議設定"};
    // Starts the game again after the player closed it, while the host (or the connection set up by a join) stays as it is.
    readonly Button reopen=new Button{Text="重新開啟遊戲",Enabled=false};
    string client;  // the game starter this launcher run last used; null until a game was started and after the host ended
    // While the lobby stays open: the game sends its public board through the gateway pipe, and the advice window (F9 in a
    // duel) asks with this player's own route and credentials.
    readonly AdvisorHub advisor;
    readonly LlmGateway llm;
    string dir;
    Beacon beacon;
    Process server;
    CancellationTokenSource starting;
    bool busy,ownServer,closing;
    public Lobby(){
        Text="YGO 區網版  v"+Release.Version;AutoScaleMode=AutoScaleMode.Dpi;
        // The Form constructor installed the UI thread's synchronization context; the hub posts every pipe message to it.
        // A duel's label and its answerer come from one read of the settings file (the last argument); the label alone
        // is read again later, to tell the window that the settings have changed since.
        advisor=new AdvisorHub(SynchronizationContext.Current??new WindowsFormsSynchronizationContext(),null,
            ()=>LlmRoutes.Label(LlmSettings.Load(Game.Profile)),()=>LlmSettings.TranscriptFolder(Game.Profile),
            AdvisorRecord.FallbackFolder(Game.Profile),()=>AdvisorPick.From(LlmSettings.Load(Game.Profile)));
        llm=new LlmGateway(LlmGateway.PipeName,advisor);
        ClientSize=new Size(510,464); FormBorderStyle=FormBorderStyle.FixedDialog;MaximizeBox=false;StartPosition=FormStartPosition.CenterScreen;
        Font=new Font("Microsoft JhengHei UI",10);
        var l1=new Label{Text="同一個區網或VPN上的主機"};Place(l1,18,14,323,24);Place(refresh,362,10,130,32);
        Place(hosts,18,50,474,94);
        var l2=new Label{Text="邀請碼（找不到主機時使用）"};Place(l2,18,154,365,25);
        Place(code,18,185,322,28);Place(join,351,181,141,34);
        var l3=new Label{Text="在這個網路開設主機"};Place(l3,18,234,300,24);
        Place(links,18,262,322,29);Place(create,351,257,141,34);
        Place(reload,18,304,150,34);Place(agent,178,304,163,34);Place(copy,351,304,141,34);
        Place(reopen,18,346,150,34);Place(status,18,390,474,65);
        links.Items.AddRange(Link.All());if(links.Items.Count>0)links.SelectedIndex=0;
        hosts.DoubleClick+=async (s,e)=>{if(join.Enabled)await Work(Join);};
        refresh.Click+=async (s,e)=>await Work(Scan);
        join.Click+=async (s,e)=>await Work(Join);
        reload.Click+=async (s,e)=>await Work(Reload);
        reopen.Click+=async (s,e)=>await Work(Reopen);
        create.Click+=async (s,e)=>{
            if(starting!=null){
                starting.Cancel();
                status.Text="正在取消開設，等待目前步驟完成…";
                UpdateControls();
            }else if(server!=null)await Work(StopHost);
            else await Work(Create);
        };
        copy.Click+=(s,e)=>{try { Clipboard.SetText(Beacon.Invite(((Link)links.SelectedItem).IP));status.Text="邀請碼已複製，可以傳給朋友。"; }catch(Exception ex){status.Text=ex.Message;}};
        agent.Click+=(s,e)=>{
            // A settings file that cannot be read now (another program holds it) keeps the dialog shut: opened on empty
            // settings, a save would replace the file.
            LlmSettings settings;
            try{settings=LlmSettings.Load(Game.Profile);}
            catch(IOException ex){MessageBox.Show(this,"暫時無法讀取LLM建議的設定（"+ex.GetType().Name+"），請稍後再試。","YGO區網版");return;}
            catch(UnauthorizedAccessException ex){MessageBox.Show(this,"沒有權限讀取LLM建議的設定（"+ex.GetType().Name+"）。","YGO區網版");return;}
            // A saved transcript folder goes to the hub at once: the settings file may not be readable when a duel ends.
            using(var f=new LlmSettingsForm(settings,llm.Problem))if(f.ShowDialog(this)==DialogResult.OK)advisor.FolderSaved(settings.Transcripts);
        };
        Shown+=async (s,e)=>{dir=Game.Dir();await Work(Scan);};
        // After an update: what changed, once (WhatsNew.cs). Registered second, so the scan has started.
        Shown+=(s,e)=>WhatsNew.ShowIfUpdated(this,Game.Profile);
        FormClosing+=OnClose;
    }
    void Place(Control c,int x,int y,int w,int h){c.SetBounds(x,y,w,h);Controls.Add(c);}
    protected override void Dispose(bool disposing){if(disposing){llm.Dispose();advisor.Dispose();}base.Dispose(disposing);}
    void UpdateControls(){
        bool idle=server==null && starting==null;
        create.Text=idle?"開設主機":"結束主機";
        create.Enabled=starting!=null?!starting.IsCancellationRequested:!busy;
        refresh.Enabled=join.Enabled=links.Enabled=idle && !busy;
        copy.Enabled=beacon!=null && !busy;
        reload.Enabled=beacon!=null && server!=null && !server.HasExited && !busy;
        reopen.Enabled=client!=null && starting==null && !busy;
    }
    // The game is one process per PC: a second start is refused with a note, never stacked on the first. The starter
    // counts too, for the moments before it has brought the game up.
    Task Reopen(){
        if(Game.Running(Path.Combine(dir,"masterduel.exe")) || Game.Running(client)){
            MessageBox.Show(this,"遊戲已經開啟。請先關閉目前的遊戲，再按「重新開啟遊戲」。","YGO區網版");
            return Task.FromResult(0);
        }
        if(server!=null && server.HasExited)throw new IOException("YgoMaster主機已關閉。請先結束主機，再重新開設。");
        Game.Start(client,false).Dispose();
        status.Text="已重新開啟遊戲。請從「DUEL → Duel Room」進入房間。";
        return Task.FromResult(0);
    }
    async Task Reload(){
        var host=server;
        status.Text="正在重讀玩家存檔與牌組…";
        status.Text=await Task.Run(()=>HostRefreshChannel.Request(host));
    }
    async Task Work(Func<Task> run){
        if(busy)return;busy=true;UpdateControls();
        try{await run();}catch(Exception ex){status.Text=ex.Message;if(!IsDisposed)MessageBox.Show(this,ex.Message,"YGO區網版");}
        finally{busy=false;if(!IsDisposed)UpdateControls();}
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
        // A host that cannot be reached changes nothing here: the game can still be reopened on the connection it has.
        await Task.Run(()=>{
            if(!Beacon.PortOpen(target.Address,4988) || !Beacon.PortOpen(target.Address,4989))throw new IOException("已找到主機，但遊戲連接埠4988或4989無法連線。");
        });
        // The connection is about to be rewritten: until the game has started on it, there is nothing to reopen.
        client=null;
        await Task.Run(()=>{
            Game.Install(game);Game.Configure(game,target.Address,false);
            Game.Start(Path.Combine(Game.Mod(game),"YgoMasterClient.exe"),false).Dispose();
        });
        client=Path.Combine(Game.Mod(game),"YgoMasterClient.exe");
        status.Text="已啟動遊戲。請從「DUEL → Duel Room」加入房間。";
    }
    async Task Create(){
        var link=links.SelectedItem as Link;if(link==null)throw new IOException("請先連上區網或VPN。");
        var game=SelectGame();status.Text="正在準備區網主機…";
        starting=new CancellationTokenSource();
        var token=starting.Token;
        UpdateControls();
        try{
            await Task.Yield();
            await Task.Run(()=>Prepare(game,link,token),token);
            // Commit on the UI thread so cancellation cannot race the game launch.
            token.ThrowIfCancellationRequested();
            var host=server;
            beacon=new Beacon(link,()=>!host.HasExited);
            Game.Start(Path.Combine(Game.Mod(game),"YgoMasterClient.exe"),false).Dispose();
            client=Path.Combine(Game.Mod(game),"YgoMasterClient.exe");
            status.Text="主機已開啟。請保留此視窗，進遊戲後選「DUEL → Duel Room」。";
        }catch{
            if(ownServer)Terminate(server);
            ReleaseHost();
            if(!token.IsCancellationRequested)throw;
            status.Text="已取消開設主機。";
        }finally{
            starting.Dispose();starting=null;
        }
    }
    void Prepare(string game,Link link,CancellationToken token){
        Game.Install(game);
        token.ThrowIfCancellationRequested();
        Game.Configure(game,link.IP,true);
        Firewall.Ensure(link,token);
        token.ThrowIfCancellationRequested();
        string exe=Path.Combine(Game.Mod(game),"YgoMaster.exe");
        server=Process.GetProcessesByName("YgoMaster").FirstOrDefault(p=>{try{return string.Equals(p.MainModule.FileName,exe,StringComparison.OrdinalIgnoreCase);}catch{return false;}});
        if(server==null){server=Game.Start(exe,true);ownServer=true;}
        var clock=Stopwatch.StartNew();
        while(!Beacon.PortOpen(link.IP,4988) || !Beacon.PortOpen(link.IP,4989)){
            token.ThrowIfCancellationRequested();
            if(server.HasExited || clock.Elapsed.TotalSeconds>22)throw new IOException("主機未能開啟4988與4989，請確認所選網路仍連線。");
            token.WaitHandle.WaitOne(220);
        }
        if(server.HasExited)throw new IOException("YgoMaster主機已關閉。");
    }
    bool HostInUse(){
        var ip=((Link)links.SelectedItem).IP;
        return Game.Running(Path.Combine(dir,"masterduel.exe")) ||
            System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().GetActiveTcpConnections().Any(c=>
                c.LocalEndPoint.Address.Equals(ip) && (c.LocalEndPoint.Port==4988 || c.LocalEndPoint.Port==4989) &&
                c.State==System.Net.NetworkInformation.TcpState.Established);
    }
    static void Terminate(Process host){
        if(host==null || host.HasExited)return;
        try{host.Kill();}catch(InvalidOperationException){if(!host.HasExited)throw;}
        if(!host.WaitForExit(5000))throw new IOException("主機尚未結束，請稍後再試。");
    }
    void ReleaseHost(){
        if(beacon!=null){beacon.Dispose();beacon=null;}
        if(server!=null){server.Dispose();server=null;}
        ownServer=false;client=null;
    }
    async Task StopHost(){
        if(!server.HasExited){
            string warning=ownServer?"":"這台主機原先由其他程式啟動。";
            if(HostInUse())warning+="仍有遊戲或玩家連線，現在結束會中斷連線，進行中的對局可能無法儲存。";
            if(warning.Length>0 && MessageBox.Show(this,warning+Environment.NewLine+"確定結束主機？","結束主機",
                MessageBoxButtons.YesNo,MessageBoxIcon.Warning,MessageBoxDefaultButton.Button2)!=DialogResult.Yes)return;
            status.Text="正在結束主機…";
            await Task.Run(()=>Terminate(server));
        }
        ReleaseHost();
        status.Text="主機已結束，可重新開設或加入其他主機。";
    }
    void OnClose(object sender,FormClosingEventArgs e){
        if(closing)return;
        if(busy){e.Cancel=true;return;}
        if(server!=null && ownServer && !server.HasExited){
            if(HostInUse()){
                e.Cancel=true;MessageBox.Show(this,"請先退出主機上的遊戲，並等朋友離線後再關閉主機。遊玩時可將此視窗最小化。","主機使用中");return;
            }
            if(MessageBox.Show(this,"目前沒有玩家連線。關閉區網主機？","YGO區網版",MessageBoxButtons.YesNo)!=DialogResult.Yes){e.Cancel=true;return;}
        }
        try{if(ownServer)Terminate(server);ReleaseHost();closing=true;}
        catch(Exception ex){e.Cancel=true;MessageBox.Show(this,ex.Message,"結束主機");}
    }
}
