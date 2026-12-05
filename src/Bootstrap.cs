using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;

static class Bootstrap {
    internal static void Check() {
        string target=Assembly.GetExecutingAssembly().Location;
        string helper=Path.Combine(Game.Profile,"updates",Release.Version,"YGO-Update.exe");
        using(var source=Assembly.GetExecutingAssembly().GetManifestResourceStream("YGO-Update.exe")){
            if(!File.Exists(helper) || Game.HashFile(helper)!=Game.Hash(source)){
                source.Position=0;
                using(var buffer=new MemoryStream()){source.CopyTo(buffer);Game.Write(helper,buffer.ToArray());}
            }
        }
        using(var self=Process.GetCurrentProcess())
        using(Process.Start(new ProcessStartInfo(helper,"--check \""+target+"\" "+self.Id){
            UseShellExecute=false,WorkingDirectory=Path.GetDirectoryName(helper)
        })){}
    }
    internal static int ApplyExisting() {
        // Only changes to files actually written by Game.Install need undo data. Existing saves and settings are skipped.
        var undo=new Stack<Action>();
        try {
            var dir=Game.Dir();
            if(!Game.Valid(dir) || !File.Exists(Path.Combine(Game.Mod(dir),"YgoMaster.exe")))return 0;
            Game.Install(dir,delegate(string path,byte[] bytes){
                var before=File.Exists(path)?File.ReadAllBytes(path):null;
                Game.Write(path,bytes);
                undo.Push(delegate{if(before==null)File.Delete(path);else Game.Write(path,before);});
            });
            return 0;
        } catch(Exception ex) {
            var issues=new List<string>{ex.Message};
            while(undo.Count>0)try{undo.Pop()();}catch(Exception rollback){issues.Add(rollback.Message);}
            using(var output=new StreamWriter(Console.OpenStandardOutput(),new System.Text.UTF8Encoding(false))){
                output.WriteLine(string.Join(Environment.NewLine,issues));
            }
            return 1;
        }
    }
}
