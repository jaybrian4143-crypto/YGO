using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Reflection;
using System.Security.Cryptography;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

sealed class Published {
    internal Version Version;
    internal string Url, Digest;
    internal long Size;
}
static class ReleaseFeed {
    const string Repo="jaybrian4143-crypto/YGO";
    internal const string LatestUrl="https://api.github.com/repos/"+Repo+"/releases/latest";
    const long Limit=128L*1024*1024;
    internal static Version Newer(string tag,Version installed) {
        Version v;
        return tag!=null && Regex.IsMatch(tag,@"^v(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)\z") &&
            Version.TryParse(tag.Substring(1),out v) && v>installed?v:null;
    }
    internal static Published Parse(string json,Version installed) {
        var root=new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(json);
        if(!Equals(root["draft"],false) || !Equals(root["prerelease"],false))return null;
        var tag=root["tag_name"] as string;var v=Newer(tag,installed);
        if(v==null)return null;
        var asset=((IEnumerable)root["assets"]).Cast<Dictionary<string,object>>().SingleOrDefault(a=>Equals(a["name"],"YGO-LAN.exe"));
        string url="https://github.com/"+Repo+"/releases/download/"+tag+"/YGO-LAN.exe";
        if(asset==null || !Equals(asset["browser_download_url"],url) || !Equals(asset["state"],"uploaded"))
            throw new InvalidDataException("正式版缺少可安裝的YGO-LAN.exe。");
        string digest=asset.ContainsKey("digest")?asset["digest"] as string:null;
        long size=Convert.ToInt64(asset["size"]);
        if(digest==null || !Regex.IsMatch(digest,@"^sha256:[0-9a-fA-F]{64}\z") || size<=0 || size>Limit)
            throw new InvalidDataException("發行檔缺少有效的SHA-256或檔案大小。");
        return new Published{Version=v,Url=url,Size=size,Digest=digest.Substring(7)};
    }
    static HttpWebRequest Request(Uri url) {
        var req=(HttpWebRequest)WebRequest.Create(url);
        req.UserAgent="YGO-LAN-Updater";req.Timeout=10000;req.ReadWriteTimeout=15000;
        req.AllowAutoRedirect=false;
        return req;
    }
    internal static Published Latest(Version installed) {
        var req=Request(new Uri(LatestUrl));req.Accept="application/vnd.github+json";
        try {
            using(var resp=(HttpWebResponse)req.GetResponse())using(var reader=new StreamReader(resp.GetResponseStream())) {
                if(resp.StatusCode!=HttpStatusCode.OK)throw new IOException("讀取GitHub發行資訊失敗。");
                return Parse(reader.ReadToEnd(),installed);
            }
        } catch(WebException e) {
            using(var resp=e.Response as HttpWebResponse){if(resp!=null && resp.StatusCode==HttpStatusCode.NotFound)return null;}throw;
        }
    }
    static HttpWebResponse AssetResponse(string url) {
        var uri=new Uri(url);
        for(int hop=0;hop<5;hop++){
            if(uri.Scheme!="https" || !uri.IsDefaultPort || uri.UserInfo!="" ||
                !(uri.Host=="github.com" || uri.Host=="release-assets.githubusercontent.com" || uri.Host=="objects.githubusercontent.com"))
                throw new InvalidDataException("發行檔的下載位置未通過核對。");
            var resp=(HttpWebResponse)Request(uri).GetResponse();
            if(resp.StatusCode==HttpStatusCode.OK)return resp;
            using(resp){
                if((int)resp.StatusCode<300 || (int)resp.StatusCode>=400 || string.IsNullOrEmpty(resp.Headers["Location"]))
                    throw new IOException("GitHub未傳回發行檔。");
                uri=new Uri(uri,resp.Headers["Location"]);
            }
        }
        throw new IOException("下載重新導向次數過多。");
    }
    internal static void Download(Published release,string dest,Action<int> progress) {
        using(var resp=AssetResponse(release.Url))using(var input=resp.GetResponseStream()) {
            if(resp.ContentLength>=0 && resp.ContentLength!=release.Size)throw new InvalidDataException("下載長度與發行紀錄不同。");
            using(var output=new FileStream(dest,FileMode.CreateNew,FileAccess.Write,FileShare.None)){
                byte[] buf=new byte[65536];int n,previous=-1;long total=0;
                while((n=input.Read(buf,0,buf.Length))>0){
                    total+=n;if(total>release.Size)throw new InvalidDataException("下載超過預期大小。");
                    output.Write(buf,0,n);int percent=(int)(100*total/release.Size);
                    if(percent!=previous){progress(percent);previous=percent;}
                }
                if(total!=release.Size)throw new EndOfStreamException("下載中斷，請再試一次。");
                output.Flush(true);
            }
        }
    }
    internal static Version LauncherVersion(string path) {
        var asm=AssemblyName.GetAssemblyName(path);
        if(asm.Name!="YGO-LAN" || asm.Version.Build<0 || asm.Version.Revision!=0)
            throw new InvalidDataException("選定檔案不是支援的YGO區網版。");
        return new Version(asm.Version.ToString(3));
    }
    internal static void Verify(Published release,string path) {
        using(var file=File.OpenRead(path))using(var sha=SHA256.Create()){
            string hash=BitConverter.ToString(sha.ComputeHash(file)).Replace("-","");
            if(file.Length!=release.Size || !hash.Equals(release.Digest,StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("下載檔案的SHA-256或大小與GitHub發行紀錄不同。");
        }
        if(LauncherVersion(path)!=release.Version)throw new InvalidDataException("下載檔案的程式版號與發行標籤不同。");
    }
}
