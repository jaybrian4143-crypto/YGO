using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;
using Microsoft.Win32;

static class Game {
    static readonly Encoding Utf8 = new UTF8Encoding(false);
    internal static readonly string Profile = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "YGO-LAN");
    public static string Mod(string dir) { return Path.Combine(dir, "YgoMaster"); }
    public static string Dir() {
        var candidates = new List<string> {AppDomain.CurrentDomain.BaseDirectory};
        var saved = Path.Combine(Profile, "game-dir");
        if (File.Exists(saved)) candidates.Add(File.ReadAllText(saved).Trim());
        var steam = Registry.GetValue(@"HKEY_CURRENT_USER\Software\Valve\Steam","SteamPath",null) as string;
        if (!string.IsNullOrEmpty(steam)) {
            var libs = new List<string>{steam};
            var file = Path.Combine(steam, @"steamapps\libraryfolders.vdf");
            if (File.Exists(file)) foreach (Match m in Regex.Matches(File.ReadAllText(file), @"""path""\s+""([^""]+)"""))
                libs.Add(m.Groups[1].Value.Replace(@"\\", @"\"));
            foreach (var lib in libs) {
                var manifest = Path.Combine(lib, @"steamapps\appmanifest_1449850.acf");
                if (!File.Exists(manifest)) continue;
                var m = Regex.Match(File.ReadAllText(manifest), @"""installdir""\s+""([^""\\/]+)""");
                if (m.Success) candidates.Add(Path.Combine(lib, @"steamapps\common", m.Groups[1].Value));
            }
        }
        return candidates.FirstOrDefault(Valid);
    }
    public static bool Valid(string dir) { return !string.IsNullOrEmpty(dir) && File.Exists(Path.Combine(dir,"masterduel.exe")) && Directory.Exists(Path.Combine(dir,"masterduel_Data")); }
    public static string Hash(Stream stream) { using (var sha=SHA256.Create()) return BitConverter.ToString(sha.ComputeHash(stream)).Replace("-","").ToLowerInvariant(); }
    public static string HashFile(string file) { using(var stream=File.OpenRead(file)) return Hash(stream); }
    public static bool Running(string exe) {
        foreach(var p in Process.GetProcessesByName(Path.GetFileNameWithoutExtension(exe))) using(p) {
            try { if (string.Equals(p.MainModule.FileName,exe,StringComparison.OrdinalIgnoreCase)) return true; }
            catch (System.ComponentModel.Win32Exception) { } catch (InvalidOperationException) { }
        }
        return false;
    }
    public static void Write(string dest, byte[] data) {
        Directory.CreateDirectory(Path.GetDirectoryName(dest));
        var tmp = dest+"."+Guid.NewGuid().ToString("N")+".tmp";
        try {
            File.WriteAllBytes(tmp,data);
            if(File.Exists(dest)) File.Replace(tmp,dest,null); else File.Move(tmp,dest);
        } finally { if(File.Exists(tmp)) File.Delete(tmp); }
    }
    static bool IsLocalSetting(string name) {
        return name=="Data/Settings.json" || name=="Data/ClientData/ClientSettings.json";
    }
    static bool IsCatalog(string name) {
        return new[]{"Data/Shop.json","Data/ShopPackOdds.json","Data/ShopPackOddsVisuals.json","Data/CardList.json","Data/Regulation.json","Data/YdkIds.txt","Data/ItemID.json"}.Contains(name);
    }
    static bool MatchesPackage(string mod) {
        for(int i=0;i<Release.Files.GetLength(0);i++){
            string file=Path.Combine(mod,Release.Files[i,0]);
            if(!File.Exists(file) || HashFile(file)!=Release.Files[i,1])return false;
        }
        return true;
    }
    public static void Install(string dir) { Install(dir,Write); }
    internal static void Install(string dir,Action<string,byte[]> write) {
        if(!Valid(dir)) throw new IOException("請選擇已下載完整遊戲資料的Master Duel資料夾。");
        var engine=new FileInfo(Path.Combine(dir,@"masterduel_Data\Plugins\x86_64\duel.dll"));
        if(!engine.Exists || engine.Length!=Release.EngineSize)throw new IOException("這份遊戲的決鬥元件與整合包不相容。請使用本版支援的Steam遊戲資料。");
        var mod=Mod(dir);
        var extras=Path.Combine(mod,@"Data\Shop");
        if(Directory.Exists(extras) && Directory.GetFiles(extras,"*.json").Length!=0)
            throw new IOException("遊戲資料夾裡有額外的自訂商店。請選擇乾淨的遊戲副本，以使用整合版商店。");
        var marker=Path.Combine(mod,".ygo-lan-version");
        bool installed=File.Exists(marker) && File.ReadAllText(marker)==Release.Version;
        if(installed && MatchesPackage(mod))return;
        if(Running(Path.Combine(dir,"masterduel.exe")) || Running(Path.Combine(mod,"YgoMaster.exe")))
            throw new IOException("安裝這個版本前，請先關閉本地遊戲與YgoMaster主機，再試一次。");
        using(var stream=Assembly.GetExecutingAssembly().GetManifestResourceStream("game.zip"))
        using(var zip=new ZipArchive(stream,ZipArchiveMode.Read)){
            foreach(var f in zip.Entries) {
                var name=f.FullName.Substring("YgoMaster/".Length);
                if(name.StartsWith("Data/Players/",StringComparison.OrdinalIgnoreCase)) throw new IOException("套件含有玩家資料，已中止。");
                var dest=Path.Combine(mod,name.Replace('/','\\'));
                bool exists=File.Exists(dest);
                // Adopt an existing v1.80 installation without replacing personal settings or independently updated game assets.
                if(exists && (IsLocalSetting(name) || (!IsCatalog(name) && name.StartsWith("Data/")))) continue;
                byte[] bytes;
                using(var entry=f.Open()) using(var buffer=new MemoryStream()){entry.CopyTo(buffer);bytes=buffer.ToArray();}
                if(exists && new FileInfo(dest).Length==bytes.Length && HashFile(dest)==Hash(new MemoryStream(bytes))) continue;
                write(dest,bytes);
            }
        }
        if(!MatchesPackage(mod))throw new IOException("區網版程式或遊戲資料核對失敗。");
        write(marker,Utf8.GetBytes(Release.Version));
    }
    static string Field(string source,string name,string value,bool boolean=false,bool onlyEmpty=false) {
        var rx=new Regex(@"(?m)^(\s*"""+name+@"""\s*:\s*)"+(boolean?@"(?:true|false)":@"""(?:\\.|[^""\\])*"""));
        if(rx.Matches(source).Count!=1)throw new IOException("無法辨識設定欄位 "+name);
        return rx.Replace(source,delegate(Match m) {
            if(onlyEmpty && !m.Value.EndsWith("\"\""))return m.Value;
            return m.Groups[1].Value+(boolean?value:new JavaScriptSerializer().Serialize(value));
        });
    }
    static string Identity(string mod,string client,IPAddress ip,bool hosting) {
        var vault=Path.Combine(mod,".ygo-lan-identity");
        byte[] home;
        if(File.Exists(vault))home=ProtectedData.Unprotect(File.ReadAllBytes(vault),null,DataProtectionScope.CurrentUser);
        else {
            var match=Regex.Match(client,@"(?m)^\s*""MultiplayerToken""\s*:\s*(""(?:\\.|[^""\\])*"")");
            if(!match.Success)throw new IOException("無法讀取這份遊戲的玩家設定。");
            var original=new JavaScriptSerializer().Deserialize<string>(match.Groups[1].Value);
            home=Utf8.GetBytes(string.IsNullOrEmpty(original)?Guid.NewGuid().ToString("N"):original);
            Write(vault,ProtectedData.Protect(home,null,DataProtectionScope.CurrentUser));
        }
        if(hosting)return Utf8.GetString(home);
        var guestFile=Path.Combine(mod,".ygo-lan-guest");
        byte[] seed;
        if(File.Exists(guestFile))seed=ProtectedData.Unprotect(File.ReadAllBytes(guestFile),null,DataProtectionScope.CurrentUser);
        else{
            seed=new byte[32];using(var random=RandomNumberGenerator.Create())random.GetBytes(seed);
            Write(guestFile,ProtectedData.Protect(seed,null,DataProtectionScope.CurrentUser));
        }
        using(var hmac=new HMACSHA256(seed))
            return BitConverter.ToString(hmac.ComputeHash(Utf8.GetBytes("YGO-LAN/guest/"+ip))).Replace("-","").ToLowerInvariant();
    }
    public static void Configure(string dir,IPAddress ip,bool host) {
        var mod=Mod(dir);string address=ip.ToString();
        if(Running(Path.Combine(dir,"masterduel.exe")))throw new IOException("請先退出正在執行的遊戲，再切換連線。");
        var client=Path.Combine(mod,@"Data\ClientData\ClientSettings.json");
        string old=File.ReadAllText(client);
        string next=Field(Field(Field(old,"BaseIP",address),"DontAutoRunServerExe","true",true),"MultiplayerToken",Identity(mod,old,ip,host));
        if(host) {
            var server=Path.Combine(mod,@"Data\Settings.json");string before=File.ReadAllText(server);
            string after=Field(Field(before,"BaseIP",address),"MultiplayerEnabled","true",true);
            if(after!=before) {
                if(Running(Path.Combine(mod,"YgoMaster.exe")))throw new IOException("請先關閉舊網路上的YgoMaster主機，再切換網路。");
                Write(server,Utf8.GetBytes(after));
            }
        }
        if(next!=old)Write(client,Utf8.GetBytes(next));
    }
    public static Process Start(string exe,bool hidden) {
        return Process.Start(new ProcessStartInfo(exe){WorkingDirectory=Path.GetDirectoryName(exe),UseShellExecute=false,CreateNoWindow=hidden,
            WindowStyle=hidden?ProcessWindowStyle.Hidden:ProcessWindowStyle.Normal});
    }
}
