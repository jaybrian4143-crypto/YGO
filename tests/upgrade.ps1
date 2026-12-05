# Run in Windows PowerShell 5.1. -Published checks the public asset through the actual Update button.
param(
    [Parameter(Mandatory)][string]$PreviousExe,
    [Parameter(Mandatory)][string]$CandidateExe,
    [switch]$Published
)
$ErrorActionPreference = 'Stop'
[Net.ServicePointManager]::SecurityProtocol=[Net.SecurityProtocolType]::Tls12
$folder=[IO.Path]::Combine([IO.Path]::GetTempPath(),('YGO-upgrade-'+[guid]::NewGuid().ToString('N')))
[void][IO.Directory]::CreateDirectory($folder)
try {
    $flags=[Reflection.BindingFlags]'Static,Instance,Public,NonPublic'
    $candidate=[Reflection.Assembly]::Load([IO.File]::ReadAllBytes($CandidateExe))
    $embedded=$candidate.GetManifestResourceStream('YGO-Update.exe')
    $buffer=New-Object IO.MemoryStream
    try{$embedded.CopyTo($buffer);$helper=[Reflection.Assembly]::Load($buffer.ToArray())}finally{$buffer.Dispose();$embedded.Dispose()}
    $old=[Reflection.Assembly]::Load([IO.File]::ReadAllBytes($PreviousExe))
    $target=[IO.Path]::Combine($folder,'YGO test launcher.exe')
    [IO.File]::Copy($PreviousExe,$target)
    [IO.File]::WriteAllBytes((Join-Path $folder 'masterduel.exe'),[byte[]]@())
    $plugins=Join-Path $folder 'masterduel_Data\Plugins\x86_64'
    [void][IO.Directory]::CreateDirectory($plugins)
    $engine=[IO.File]::Create((Join-Path $plugins 'duel.dll'))
    try{$engine.SetLength($old.GetType('Release').GetField('EngineSize',$flags).GetRawConstantValue())}finally{$engine.Dispose()}
    $old.GetType('Game').GetMethod('Install', [type[]]@([string])).Invoke($null,@($folder))
    $data=Join-Path $folder 'YgoMaster\Data'
    $player=Join-Path $data 'Players\fixture'
    [void][IO.Directory]::CreateDirectory((Join-Path $player 'Decks'))
    [IO.File]::WriteAllText((Join-Path $player 'Player.json'),'{"fixture":"existing progress"}')
    [IO.File]::WriteAllText((Join-Path $player 'Decks\deck.json'),'{"fixture":"existing deck"}')
    $files=@('Players\fixture\Player.json','Players\fixture\Decks\deck.json','Settings.json','ClientData\ClientSettings.json')
    function Read-FixtureHashes { foreach($file in $files){(Get-FileHash -LiteralPath (Join-Path $data $file)).Hash} }
    $before=@(Read-FixtureHashes)
    $from=[version]($old.GetName().Version.ToString(3))
    $to=[version]($candidate.GetName().Version.ToString(3))
    $publishedType=$helper.GetType('Published')
    if($Published){
        $offer=$helper.GetType('ReleaseFeed').GetMethod('Latest',$flags).Invoke($null,@($from))
        if(!$offer -or $publishedType.GetField('Version',$flags).GetValue($offer) -ne $to){throw 'Published version does not match the candidate'}
        Add-Type -ReferencedAssemblies System.Windows.Forms,System.Drawing -TypeDefinition @'
using System;
using System.Reflection;
using System.Threading;
using System.Windows.Forms;
using System.Runtime.InteropServices;
public static class ReleaseUiCheck {
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern IntPtr CreateDesktop(string name,IntPtr device,IntPtr mode,int flags,uint access,IntPtr security);
    [DllImport("user32.dll")] static extern bool SetThreadDesktop(IntPtr desktop);
    public static string Click(Assembly helper,string path,Version from,object offer){
        string result="Update dialog did not finish";
        var worker=new Thread(delegate(){
            try{
                var desk=CreateDesktop("YgoFixture"+Guid.NewGuid().ToString("N"),IntPtr.Zero,IntPtr.Zero,0,0x1ff,IntPtr.Zero);
                if(desk==IntPtr.Zero || !SetThreadDesktop(desk))throw new Exception("Cannot create isolated test desktop");
                var t=helper.GetType("UpdatePrompt");var flags=BindingFlags.Public|BindingFlags.NonPublic|BindingFlags.Instance;
                using(var form=(Form)Activator.CreateInstance(t,flags,null,new object[]{path,from,offer,true},null)){
                    string clicked=null;
                    form.Shown+=(s,e)=>form.BeginInvoke(new Action(delegate{
                        foreach(Control c in form.Controls)if(c is Button && c.Text=="更新"){clicked=c.Text;((Button)c).PerformClick();return;}
                    }));
                    Application.Run(form);
                    if(clicked!=null && (bool)t.GetField("Play",flags).GetValue(form))result="Clicked 更新; install completed.";
                }
            }catch(Exception e){result=e.GetBaseException().Message;}
        });worker.IsBackground=true;worker.SetApartmentState(ApartmentState.STA);worker.Start();
        if(!worker.Join(90000))throw new Exception("Timed out waiting for isolated update dialog");
        return result;
    }
}
'@
        $result=[ReleaseUiCheck]::Click($helper,$target,$from,$offer)
        if($result -ne 'Clicked 更新; install completed.'){throw $result}
        $result
    }else{
        $staged=[IO.Path]::Combine($folder,'candidate.tmp')
        [IO.File]::Copy($CandidateExe,$staged)
        $offer=[Activator]::CreateInstance($publishedType,$true)
        $publishedType.GetField('Size',$flags).SetValue($offer,[long](Get-Item -LiteralPath $staged).Length)
        $publishedType.GetField('Digest',$flags).SetValue($offer,(Get-FileHash $staged).Hash)
        $publishedType.GetField('Version',$flags).SetValue($offer,$to)
        $install=$helper.GetType('Install')
        $apply=[Delegate]::CreateDelegate([Action[string]],$install.GetMethod('ApplyPackage',$flags))
        $install.GetMethod('Replace',$flags).Invoke($null,@($target,$from,$offer,$staged,$apply))
    }
    $installed=(Get-Content -Raw -LiteralPath (Join-Path $folder 'YgoMaster\.ygo-lan-version')).Trim()
    if($installed -ne $to.ToString() -or (Get-FileHash $target).Hash -ne (Get-FileHash $CandidateExe).Hash){throw 'Installed files differ from candidate'}
    if(Compare-Object $before @(Read-FixtureHashes)){throw 'Save, deck or player settings changed'}
    "PASS actual v$from -> v$to; installed launcher hash and package marker match; player save, deck and both settings hashes unchanged."
}finally{
    if((Split-Path $folder -Leaf) -notmatch '^YGO-upgrade-[0-9a-f]{32}$'){throw 'Unexpected fixture path'}
    [IO.Directory]::Delete($folder,$true)
}
