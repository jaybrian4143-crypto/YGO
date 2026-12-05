using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

sealed class Link {
    public IPAddress IP, Broadcast;
    public int Index;
    public string Name;
    public override string ToString() { return Name+" ("+IP+")"; }
    public static Link[] All() {
        var links=new List<Link>();
        foreach(var nic in NetworkInterface.GetAllNetworkInterfaces()) {
            if(nic.OperationalStatus!=OperationalStatus.Up || nic.NetworkInterfaceType==NetworkInterfaceType.Loopback)continue;
            if(!nic.Supports(NetworkInterfaceComponent.IPv4))continue;
            IPInterfaceProperties properties; IPv4InterfaceProperties v4;
            try {properties=nic.GetIPProperties();v4=properties.GetIPv4Properties();}
            catch(NetworkInformationException){continue;}
            if(v4==null)continue;
            foreach(var u in properties.UnicastAddresses) {
                if(u.Address.AddressFamily!=AddressFamily.InterNetwork || u.IPv4Mask==null) continue;
                byte[] ip=u.Address.GetAddressBytes(), mask=u.IPv4Mask.GetAddressBytes();
                if(ip[0]==169 && ip[1]==254)continue;
                byte[] broadcast=new byte[4];for(int i=0;i<4;i++)broadcast[i]=(byte)(ip[i]|~mask[i]);
                links.Add(new Link {IP=u.Address,Broadcast=new IPAddress(broadcast), Index=v4.Index,Name=nic.Name});
            }
        }
        return links.ToArray();
    }
}
sealed class Host {
    public IPAddress Address;
    public string Version, Catalog;
    public override string ToString(){return "YGO主機  "+Address+"  ·  v"+Version;}
    public bool Compatible { get { return Version==Release.Version && Catalog==Release.ShopHash; } }
}
sealed class Beacon : IDisposable {
    public const int Port=4987;
    readonly Socket listener;
    volatile bool done;
    readonly Link link;
    readonly Func<bool> alive;
    internal int BoundPort {get{return ((IPEndPoint)listener.LocalEndPoint).Port;}}
    public Beacon(Link chosen,Func<bool> aliveCheck,int port=Port){
        link=chosen;alive=aliveCheck;
        listener=new Socket(AddressFamily.InterNetwork,SocketType.Dgram,ProtocolType.Udp);
        try{
            listener.SetSocketOption(SocketOptionLevel.IP,SocketOptionName.PacketInformation,true);
            listener.Bind(new IPEndPoint(IPAddress.Any,port));
            new Thread(Serve){IsBackground=true}.Start();
        } catch {listener.Dispose();throw;}
    }
    void Serve() {
        byte[] buf=new byte[256]; EndPoint remote=new IPEndPoint(IPAddress.Any,0);
        while(!done)try{
            var flags=SocketFlags.None; IPPacketInformation info;
            int n=listener.ReceiveMessageFrom(buf,0,buf.Length,ref flags,ref remote,out info);
            if(info.Interface!=link.Index || n!=37 || !alive())continue;
            string s=Encoding.ASCII.GetString(buf,0,n); Guid nonce;
            if(!s.StartsWith("YGO?1",StringComparison.Ordinal) || !Guid.TryParseExact(s.Substring(5),"N",out nonce))continue;
            var msg=Encoding.ASCII.GetBytes("YGO!1 "+nonce.ToString("N")+" "+Release.Version+" "+Release.ShopHash);
            listener.SendTo(msg,remote);
        } catch(SocketException){if(!done)Thread.Sleep(30);} catch(ObjectDisposedException){return;} catch(InvalidOperationException){return;}
    }
    public void Dispose(){done=true; listener.Close();}
    public static IPAddress ParseInvite(string s) {
        s=(s??"").Trim(); if(!s.StartsWith("YGO1-",StringComparison.OrdinalIgnoreCase) || s.Length!=13)throw new FormatException("請貼上朋友傳來的完整YGO邀請碼。");
        var bytes=new byte[4];for(int i=0;i<4;i++) bytes[i]=Convert.ToByte(s.Substring(5+i*2,2),16);
        if(bytes[0]==0 || bytes[0]>=224 || bytes[0]==127)throw new FormatException("邀請碼的主機位址無效。");
        return new IPAddress(bytes);
    }
    public static string Invite(IPAddress ip){return "YGO1-"+BitConverter.ToString(ip.GetAddressBytes()).Replace("-","");}
    static List<Host> Ask(IPAddress local,IPAddress dest,int port) {
        var list=new List<Host>();string nonce=Guid.NewGuid().ToString("N");var query=Encoding.ASCII.GetBytes("YGO?1"+nonce);
        using(var udp=new UdpClient(new IPEndPoint(local,0))) {
            udp.EnableBroadcast=true;udp.Send(query,query.Length,new IPEndPoint(dest,port));
            var timer=Stopwatch.StartNew();
            while(timer.ElapsedMilliseconds<1250) {
                if(!udp.Client.Poll(80000,SelectMode.SelectRead)) continue;
                var r=new IPEndPoint(IPAddress.Any,0);byte[] bytes=udp.Receive(ref r);
                if(bytes.Length>200 || (!IPAddress.Any.Equals(local) && r.Address.Equals(local)))continue;
                if(local.Equals(IPAddress.Any) && !dest.Equals(r.Address)) continue;
                var parts=Encoding.ASCII.GetString(bytes).Split(' '); Version version;
                if(parts.Length==4 && parts[0]=="YGO!1" && parts[1]==nonce && System.Version.TryParse(parts[2],out version) &&
                   parts[3].Length==64 && parts[3].All(Uri.IsHexDigit))list.Add(new Host{Address=r.Address,Version=parts[2],Catalog=parts[3]});
            }
        }
        return list;
    }
    public static List<Host> Discover(IPAddress invite=null,int port=Port) {
        if(invite!=null)return Ask(IPAddress.Any,invite,port);
        var results=new List<Host>();
        Parallel.ForEach(Link.All(),link=>{
            if(link.Broadcast.Equals(link.IP))return;
            try {var hosts=Ask(link.IP,link.Broadcast,port);lock(results)results.AddRange(hosts);}catch(SocketException){}
        });
        return results.GroupBy(h=>h.Address).Select(g=>g.First()).ToList();
    }
    public static bool PortOpen(IPAddress ip,int port) {
        using(var tcp=new TcpClient())try {return tcp.ConnectAsync(ip,port).Wait(800) && tcp.Connected;}catch(AggregateException){return false;}
    }
}
