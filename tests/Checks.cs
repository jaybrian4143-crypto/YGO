using System;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Threading;
using System.Linq;
using System.Collections.Generic;
using System.Reflection;

static class Checks {
    static void Expect(bool ok,string message){if(!ok)throw new InvalidOperationException(message);}
    [STAThread] public static int Main(string[] args){
        if(args.Length==2 && args[0]=="--host-fixture"){
            HostRefreshChannel.Listen(()=>"OK fixture refreshed");
            var listener=new TcpListener(IPAddress.Loopback,0);listener.Start();
            File.WriteAllText(args[1],((IPEndPoint)listener.LocalEndpoint).Port.ToString());
            Thread.Sleep(45000);listener.Stop();return 0;
        }
        var output=args[0];
        // This diagnostic writes only to its own isolated fixture.
        string dir=Path.Combine(Path.GetTempPath(),"YGO-LAN-test-"+Guid.NewGuid().ToString("N"));
        try {
            Directory.CreateDirectory(Path.Combine(dir,"masterduel_Data"));File.WriteAllBytes(Path.Combine(dir,"masterduel.exe"),new byte[0]);
            var engine=Path.Combine(dir,@"masterduel_Data\Plugins\x86_64\duel.dll");Directory.CreateDirectory(Path.GetDirectoryName(engine));
            using(var file=File.Create(engine))file.SetLength(Release.EngineSize);
            Game.Install(dir);
            CheckPveText(dir);
            var client=Path.Combine(Game.Mod(dir),@"Data\ClientData\ClientSettings.json");
            Game.Configure(dir,IPAddress.Loopback,true);var first=File.ReadAllText(client);
            Game.Configure(dir,IPAddress.Loopback,false);
            var guest=File.ReadAllText(client);Expect(first!=guest,"Hosting identity sent to a peer");
            Game.Configure(dir,IPAddress.Loopback,false);Expect(guest==File.ReadAllText(client),"Guest identity changed on reconnect");
            Game.Configure(dir,IPAddress.Loopback,true);Expect(first==File.ReadAllText(client),"Host identity lost");
            var player=Path.Combine(Game.Mod(dir),@"Data\Players\fixture\test.txt");Game.Write(player,new byte[]{9,7,4});
            File.WriteAllText(Path.Combine(Game.Mod(dir),".ygo-lan-version"),"old");Game.Install(dir);
            Expect(first==File.ReadAllText(client) && File.ReadAllBytes(player)[2]==4,"Settings or save overwritten");
            var installed=new Version("1.0.0");
            Expect(ReleaseFeed.Newer("v1.1.0",installed)!=null && ReleaseFeed.Newer("v1.0.0",installed)==null &&
                   ReleaseFeed.Newer("v0.9.0",installed)==null && ReleaseFeed.Newer("v1.1.0-beta",installed)==null,"Release comparison");
            CheckUpdater(dir,args[1]);
            Link.All();
            var target=new Link {IP=IPAddress.Loopback,Index=NetworkInterface.LoopbackInterfaceIndex};
            using(var beacon=new Beacon(target,()=>true,0)){
                var peers=Beacon.Discover(IPAddress.Loopback,beacon.BoundPort);
                Expect(peers.Count==1 && peers[0].Compatible,"Discovery handshake");
                peers[0].Catalog="different";Expect(!peers[0].Compatible,"Catalog mismatch accepted");
            }
            var ip=IPAddress.Parse("10.42.0.17");Expect(Beacon.ParseInvite(Beacon.Invite(ip)).Equals(ip),"Invite roundtrip");
            HostControls.Check(dir,target);
            File.WriteAllText(output,"PASS install, identity and save retention, catalog hash, release decisions, updater integrity rejection, atomic rollback, UDP handshake, mismatch rejection, invite roundtrip; host button cancels preparation, stops the fixture process, releases TCP/UDP ports and restores lobby actions.");return 0;
        }catch(Exception ex){File.WriteAllText(output,"FAIL "+ex.ToString());return 1;}
        finally{if(Directory.Exists(dir))Directory.Delete(dir,true);}
    }
    static void CheckPveText(string dir){
        var asm=Assembly.Load(File.ReadAllBytes(Path.Combine(Game.Mod(dir),"YgoMasterClient.exe")));
        var type=asm.GetType("YgoMasterClient.PveText",true);
        const BindingFlags flags=BindingFlags.Static|BindingFlags.NonPublic;
        var configured=new Dictionary<string,object>{{"CustomTextDeckEditClearDeck","keep"}};
        type.GetMethod("Apply",flags).Invoke(null,new object[]{configured,"Text/ClientSettings.en.json"});
        Expect(Equals(configured["CustomTextDuelStarterStartingPlayer"],"先攻玩家") &&
               Equals(configured["CustomTextRandom"],"隨機") && Equals(configured["CustomTextDeckEditClearDeck"],"keep"),"PvE language scope");
        int count=0;
        foreach(var t in asm.GetTypes().Where(e=>e.IsEnum && new[]{"DuelType","DuelCpuParam","DuelLimitedType"}.Contains(e.Name))){
            var display=type.GetMethod("Label",flags).MakeGenericMethod(t);
            var value=type.GetMethod("Value",flags).MakeGenericMethod(t);
            foreach(var raw in Enum.GetNames(t)){
                var label=(string)display.Invoke(null,new object[]{raw});
                Expect(label!=raw && Equals(value.Invoke(null,new object[]{label}),raw),"PvE setting round trip: "+t.Name+"."+raw);
                count++;
            }
        }
        Expect(count>30,"Missing PvE option families");
        foreach(string raw in new[]{"Random","Default","P1's duel field","P2's duel field","3","BGM_DUEL_NORMAL_03"}){
            var label=type.GetMethod("MusicLabel",flags).Invoke(null,new object[]{raw});
            Expect(Equals(type.GetMethod("MusicValue",flags).Invoke(null,new object[]{label}),raw),"Music preset changed: "+raw);
        }
        var custom=new Dictionary<string,object>{{"CustomTextRandom","my translation"}};
        type.GetMethod("Apply",flags).Invoke(null,new object[]{custom,"Text/custom.json"});
        Expect(custom.Count==1 && Equals(custom["CustomTextRandom"],"my translation"),"Custom language file overwritten");
        Console.WriteLine("PvE options: "+count+" round trips");
    }
    static void CheckUpdater(string dir,string package){
        string dest=Path.Combine(dir,"portable.exe"), staged=Path.Combine(dir,"staged.tmp");
        File.Copy(package,dest);File.Copy(package,staged);
        var release=new Published{Size=new FileInfo(package).Length,Digest=Game.HashFile(package),Version=ReleaseFeed.LauncherVersion(package)};
        ReleaseFeed.Verify(release,staged);
        using(var f=File.OpenWrite(staged)){f.WriteByte(0);}
        bool rejected=false;try{ReleaseFeed.Verify(release,staged);}catch(InvalidDataException){rejected=true;}
        Expect(rejected && Game.HashFile(dest)==release.Digest,"Corrupt package accepted");
        File.Copy(package,staged,true);
        // An older fixture with the same assembly identity and different bytes exercises rollback on a real replaced file.
        var helper=new Microsoft.CSharp.CSharpCodeProvider();
        var compiler=new System.CodeDom.Compiler.CompilerParameters {OutputAssembly=Path.Combine(dir,"YGO-LAN.exe"),GenerateExecutable=true};
        var result=helper.CompileAssemblyFromSource(compiler,"[assembly:System.Reflection.AssemblyVersion(\"1.0.0.0\")] class Entry {static void Main(){}}");
        if(result.Errors.HasErrors)throw new Exception("Cannot build rollback fixture");
        File.Copy(compiler.OutputAssembly,dest,true);string before=Game.HashFile(dest);
        bool rolledBack=false;
        try{Install.Replace(dest,new Version("1.0.0"),release,staged,delegate{throw new IOException("fixture apply failure");});}
        catch(IOException){rolledBack=true;}
        Expect(rolledBack && Game.HashFile(dest)==before,"Launcher rollback failed");
    }
}
