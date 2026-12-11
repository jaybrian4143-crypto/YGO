using System;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Security.Principal;
using System.Text;
using System.Threading;

static class Firewall {
    public static void Ensure(Link link,CancellationToken token) {
        var setup=Script(link.IP.ToString(),link.Index.ToString(CultureInfo.InvariantCulture),WindowsIdentity.GetCurrent().User.Value);
        token.ThrowIfCancellationRequested();
        if(Run(setup,false)==0)return;
        token.ThrowIfCancellationRequested();
        if(Run(setup,true)!=0)throw new InvalidOperationException("Windows未完成所選網路的防火牆或HTTP設定。");
    }
    // Checks the selected network's firewall rules and HTTP registration, and repairs them when $apply is set (Run).
    // Windows keeps a rule's remote addresses as 26.0.0.0/255.0.0.0 and a single address without /32, so they are put in
    // the routes' prefix form before the comparison; compared as stored they never matched, and every host start asked
    // for UAC to rewrite the same rule.
    internal static string Script(string ip,string index,string sid) {
        return @"$ErrorActionPreference='Stop'
$ip='"+ip+@"'; $sid='"+sid+@"'; $idx="+index+@"
function ConvertTo-Prefix([string]$address){
  $p=$address.Split('/'); $mask=$null
  if($p.Count -eq 1){return $address+'/32'}
  if($p.Count -ne 2 -or $p[1] -match '^\d+$' -or ![Net.IPAddress]::TryParse($p[1],[ref]$mask)){return $address}
  $bits=0; foreach($b in $mask.GetAddressBytes()){$bits+=[Convert]::ToString($b,2).Replace('0','').Length}
  return $p[0]+'/'+$bits
}
$a=Get-NetIPAddress -AddressFamily IPv4 -IPAddress $ip -InterfaceIndex $idx -ErrorAction Stop
$name=$a.InterfaceAlias; $uri='http://'+$ip+':4989/'
$routes=@(Get-NetRoute -InterfaceIndex $idx -AddressFamily IPv4 | ForEach-Object {$_.DestinationPrefix} |
  Where-Object {$_ -notmatch '^(0\.|127\.|22[4-9]\.|23[0-9]\.|255\.)' -and [int]($_.Split('/')[1]) -gt 1} | Sort-Object -Unique)
if(!$routes.Count){throw 'No usable LAN or VPN route'}
$all=$true
foreach($proto in 'TCP','UDP') {
  $id='YGO-LAN-'+$ip+'-'+$proto; $r=Get-NetFirewallRule -Name $id -ErrorAction SilentlyContinue
  if(!$r -or $r.Enabled -ne 'True'){ $all=$false }
  elseif(Compare-Object $routes @((Get-NetFirewallAddressFilter -AssociatedNetFirewallRule $r).RemoteAddress | ForEach-Object {ConvertTo-Prefix $_} | Sort-Object -Unique)){$all=$false}
}
$acl=(& netsh.exe http show urlacl ('url='+$uri) | Out-String)
$hasAcl=$acl.Contains($uri) -and $acl.Contains($sid)
if($all -and $hasAcl){exit 0}
if(!$apply){exit 2}
if(!$hasAcl) {
  & netsh.exe http add urlacl ('url='+$uri) ('sddl=D:(A;;GX;;;'+$sid+')') | Out-Null
  if($LASTEXITCODE -ne 0){throw 'HTTP registration failed'}
}
foreach($proto in 'TCP','UDP') {
  $id='YGO-LAN-'+$ip+'-'+$proto
  $r=Get-NetFirewallRule -Name $id -ErrorAction SilentlyContinue
  if($r){Set-NetFirewallRule -Name $id -Enabled True -RemoteAddress $routes; continue}
  $argsRule=@{Name=$id; DisplayName=('YGO LAN '+$name+' '+$proto); InterfaceAlias=[Management.Automation.WildcardPattern]::Escape($name); RemoteAddress=$routes; Profile='Any'; Direction='Inbound'; Action='Allow'; Protocol=$proto}
  if($proto -eq 'TCP'){ $argsRule.LocalPort=@('4988','4989');$argsRule.LocalAddress=$ip } else {$argsRule.LocalPort='4987'}
  New-NetFirewallRule @argsRule | Out-Null
}
exit 0";
    }
    static int Run(string script,bool apply) {
        var code="$apply=$"+(apply?"true":"false")+"\n"+script;
        string powershell=System.IO.Path.Combine(Environment.SystemDirectory,@"WindowsPowerShell\v1.0\powershell.exe");
        var options=new ProcessStartInfo(powershell,"-NoLogo -NoProfile -NonInteractive -EncodedCommand "+Convert.ToBase64String(Encoding.Unicode.GetBytes(code))) {
            UseShellExecute=apply, CreateNoWindow=!apply, WindowStyle=ProcessWindowStyle.Hidden
        };
        if(apply)options.Verb="runas";
        using(var p=Process.Start(options)){p.WaitForExit();return p.ExitCode;}
    }
}
