using System;
using System.Diagnostics;
using System.IO;
using System.Threading;

static class Install {
    internal static Process Start(string file,string arguments,bool output=false) {
        return Process.Start(new ProcessStartInfo(file,arguments) {
            UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(file),RedirectStandardOutput=output,
            StandardOutputEncoding=output?System.Text.Encoding.UTF8:null,CreateNoWindow=output
        });
    }
    internal static bool OpenCurrent(string target,bool offline=false) {
        using(var running=FindRunning(target)){if(running!=null)return false;}
        using(Start(target,offline?"--play-offline":"--play"))return true;
    }
    static Process FindRunning(string target) {
        foreach(var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(target))){
            try { if(string.Equals(p.MainModule.FileName,target,StringComparison.OrdinalIgnoreCase))return p; }
            catch(System.ComponentModel.Win32Exception){}catch(InvalidOperationException){}
            p.Dispose();
        }
        return null;
    }
    static void CheckIdle(string target) {
        var dir=Path.GetDirectoryName(target);
        var profile=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),@"YGO-LAN\game-dir");
        if(!File.Exists(Path.Combine(dir,"masterduel.exe")) && File.Exists(profile))
            dir=File.ReadAllText(profile).Trim();
        if(string.IsNullOrEmpty(dir))return;
        foreach(var name in new[]{"masterduel.exe",@"YgoMaster\YgoMaster.exe"}){
            using(var p=FindRunning(Path.Combine(dir,name))){
                if(p!=null)throw new IOException("請等玩家離線並關閉遊戲與區網主機，再按「更新」。");
            }
        }
    }
    internal static void CloseLauncher(string target) {
        CheckIdle(target);
        using(var p=FindRunning(target)){
            if(p!=null && !p.HasExited){
                if(!p.CloseMainWindow() || !p.WaitForExit(5000))
                    throw new IOException("請先關閉舊版啟動器，再按「更新」。");
            }
        }
    }
    static void ApplyPackage(string target) {
        using(var p=Start(target,"--apply-existing",true)){
            string message=p.StandardOutput.ReadToEnd().Trim();
            p.WaitForExit();
            if(p.ExitCode!=0)throw new IOException(string.IsNullOrEmpty(message)?"無法安裝遊戲套件，請先關閉主機與遊戲。":message);
        }
    }
    internal static void Replace(string target,Version original,Published release,string staged,Action<string> apply) {
        ReleaseFeed.Verify(release,staged);
        if(ReleaseFeed.LauncherVersion(target)!=original || release.Version<=original)
            throw new IOException("本機版本在下載期間已變更，請重新開啟更新器。");
        var backup=staged+".previous";
        File.Replace(staged,target,backup);
        try {apply(target);}
        catch(Exception error){
            try {File.Replace(backup,target,null);}
            catch(Exception restore){throw new IOException("無法還原啟動器。舊檔保存在 "+backup,new AggregateException(error,restore));}
            throw new IOException("安裝未完成，已還原原版啟動器。"+Environment.NewLine+error.Message,error);
        }
        TryRemove(backup);
    }
    internal static void DownloadAndApply(string target,Version original,Published release,Action<int> progress) {
        // Staging on the target volume allows an atomic replacement even for a renamed portable launcher.
        string staged=Path.Combine(Path.GetDirectoryName(target),".ygo-"+Guid.NewGuid().ToString("N")+".tmp");
        try {
            CheckIdle(target);
            ReleaseFeed.Download(release,staged,progress);
            ReleaseFeed.Verify(release,staged);
            CloseLauncher(target);
            Replace(target,original,release,staged,ApplyPackage);
        } finally {TryRemove(staged);}
    }
    static void TryRemove(string file) {
        try {File.Delete(file);}catch(IOException){}catch(UnauthorizedAccessException){}
    }
}
