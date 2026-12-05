using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

static class Updates {
    const string Repo="jaybrian4143-crypto/YGO";
    public static readonly string Releases="https://github.com/"+Repo+"/releases";
    public static Version Newer(string tag,string current) {
        if(tag==null || !Regex.IsMatch(tag,@"^v(0|[1-9]\d*)\.(0|[1-9]\d*)\.(0|[1-9]\d*)$"))return null;
        Version incoming;
        return Version.TryParse(tag.Substring(1),out incoming) && incoming>new Version(current)?incoming:null;
    }
    public static Version Latest() {
        var req=(HttpWebRequest)WebRequest.Create("https://api.github.com/repos/"+Repo+"/releases/latest");
        req.UserAgent="YGO-LAN/"+Release.Version;req.Accept="application/vnd.github+json";req.Timeout=5000;
        try {using(var response=req.GetResponse())using(var reader=new StreamReader(response.GetResponseStream())){
            var obj=new JavaScriptSerializer().Deserialize<Dictionary<string,object>>(reader.ReadToEnd());
            return Newer(obj["tag_name"] as string,Release.Version);
        }} catch(WebException e) {var r=e.Response as HttpWebResponse;if(r!=null && r.StatusCode==HttpStatusCode.NotFound){r.Dispose();return null;}throw;}
    }
    public static void Open(Version version) {
        Process.Start(new ProcessStartInfo(Releases+"/tag/v"+version.ToString()){UseShellExecute=true});
    }
}
