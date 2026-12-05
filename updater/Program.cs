using System;
using System.Diagnostics;
using System.Drawing;
using System.IO;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;

static class UpdateApp {
    static string NearbyLauncher() {
        var dir=AppDomain.CurrentDomain.BaseDirectory;
        foreach(var name in new[]{"YGO-LAN.exe","YGO區網版.exe"}){
            var file=Path.Combine(dir,name);if(File.Exists(file))return file;
        }
        throw new IOException("請將YGO-Update.exe放在原本的YGO啟動器旁，再開啟一次。");
    }
    [STAThread] public static int Main(string[] args) {
        Application.EnableVisualStyles();Application.SetCompatibleTextRenderingDefault(false);
        ServicePointManager.SecurityProtocol=SecurityProtocolType.Tls12;
        try {
            bool migrate=args.Length==0 || (args.Length==2 && args[0]=="--migrate");
            if(!migrate && !(args.Length==3 && args[0]=="--check"))throw new ArgumentException("無法辨識更新參數。");
            var target=Path.GetFullPath(args.Length==0?NearbyLauncher():args[1]);
            if(!target.EndsWith(".exe",StringComparison.OrdinalIgnoreCase) || !File.Exists(target))
                throw new IOException("找不到原本的YGO啟動器。");
            var original=ReleaseFeed.LauncherVersion(target);
            if(!migrate){
                int pid;if(!int.TryParse(args[2],out pid))throw new ArgumentException("啟動程序編號無效。");
                try{using(var parent=Process.GetProcessById(pid)){
                    if(!parent.HasExited && string.Equals(parent.MainModule.FileName,target,StringComparison.OrdinalIgnoreCase) && !parent.WaitForExit(5000))
                        throw new IOException("原啟動器尚未關閉，請稍後再試。");
                }}catch(ArgumentException){}catch(InvalidOperationException){}
            }
            if(migrate && original>=new Version(1,0,2)){
                using(Install.Start(target,""))return 0;
            }
            string mutexName;
            using(var sha=SHA256.Create())mutexName=BitConverter.ToString(sha.ComputeHash(Encoding.UTF8.GetBytes(target.ToUpperInvariant()))).Replace("-","");
            bool first;
            using(var guard=new Mutex(true,@"Local\YGO-Update-"+mutexName,out first)){
                if(!first){MessageBox.Show("這份YGO的更新器已經開啟。","YGO區網版");return 0;}
                Published release;
                try{release=ReleaseFeed.Latest(original);}
                catch(WebException){Install.OpenCurrent(target,true);return 0;}
                catch(Exception ex){
                    MessageBox.Show("無法使用這次發行的更新檔。"+Environment.NewLine+ex.Message,"YGO更新");
                    Install.OpenCurrent(target,true);return 0;
                }
                if(release==null){Install.OpenCurrent(target);return 0;}
                using(var prompt=new UpdatePrompt(target,original,release,migrate)){
                    Application.Run(prompt);
                    if(prompt.Play)Install.OpenCurrent(target);
                }
            }
            return 0;
        }catch(Exception ex){MessageBox.Show(ex.Message,"YGO更新",MessageBoxButtons.OK,MessageBoxIcon.Warning);return 1;}
    }
}
sealed class UpdatePrompt : Form {
    readonly Label status=new Label();
    readonly ProgressBar progress=new ProgressBar();
    readonly Button update=new Button{Text="更新"}, later=new Button();
    readonly string target;
    readonly Version original;
    readonly Published release;
    bool working;
    internal bool Play;
    internal UpdatePrompt(string path,Version from,Published next,bool migration) {
        target=path;original=from;release=next;Text="YGO有新版本";
        Font=new Font("Microsoft JhengHei UI",10);AutoScaleMode=AutoScaleMode.Dpi;
        ClientSize=new Size(410,166);FormBorderStyle=FormBorderStyle.FixedDialog;MinimizeBox=false;MaximizeBox=false;StartPosition=FormStartPosition.CenterScreen;
        status.SetBounds(18,14,374,72);status.Text="v"+from+" → v"+next.Version+Environment.NewLine+"按「更新」下載並安裝。存檔、牌組與玩家設定會保留。";
        progress.SetBounds(18,89,374,13);progress.Visible=false;update.SetBounds(208,117,86,32);later.SetBounds(306,117,86,32);later.Text=migration?"取消":"稍後遊玩";
        Controls.AddRange(new Control[]{status,progress,update,later});AcceptButton=update;CancelButton=later;
        later.Click+=(s,e)=>{Play=!migration;Close();};update.Click+=async(s,e)=>await Apply();
        FormClosing+=(s,e)=>{if(working)e.Cancel=true;};
    }
    async Task Apply() {
        if(working)return;working=true;update.Enabled=later.Enabled=false;progress.Visible=true;
        var reporting=new Progress<int>(value=>{if(!IsDisposed && working){
            progress.Value=value;if(value==100)status.Text="下載完成，正在核對並安裝v"+release.Version+"…";
        }});
        status.Text="正在下載v"+release.Version+"並核對發行檔…";
        try {
            await Task.Run(()=>Install.DownloadAndApply(target,original,release,((IProgress<int>)reporting).Report));
            working=false;Play=true;Close();
        }catch(Exception ex){
            working=false;progress.Value=0;progress.Visible=false;update.Enabled=later.Enabled=true;
            status.Text=ex.Message;
            MessageBox.Show(this,ex.Message,"更新未完成",MessageBoxButtons.OK,MessageBoxIcon.Warning);
        }
    }
}
