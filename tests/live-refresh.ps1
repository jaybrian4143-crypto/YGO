param([Parameter(Mandatory)][string]$Package)
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$dir=[IO.Path]::Combine([IO.Path]::GetTempPath(),'YGO-refresh-check-'+[guid]::NewGuid().ToString('N'))
[IO.Compression.ZipFile]::ExtractToDirectory($Package,$dir)
try {
    $mod=[IO.Path]::Combine($dir,'YgoMaster')
    $data=[IO.Path]::Combine($mod,'Data')
    $a=[Reflection.Assembly]::Load([IO.File]::ReadAllBytes([IO.Path]::Combine($mod,'YgoMaster.exe')))
    $f=[Reflection.BindingFlags]'Public,NonPublic,Static,Instance'
    $g=$a.GetType('YgoMaster.GameServer')
    $a.GetType('YgoMaster.ItemID',$true).GetMethod('Load',$f).Invoke($null,@($data))
    $hostState=[Activator]::CreateInstance($g,$true)
    $players=[IO.Path]::Combine($data,'Players')
    foreach($kv in @{dataDirectory=$data;playersDirectory=$players;MultiplayerEnabled=$true}.GetEnumerator()){$g.GetField($kv.Key,$f).SetValue($hostState,$kv.Value)}
    foreach($n in 'DefaultItems','CardFiles','StructureDecks','CardRare'){
        $field=$g.GetField($n,$f);$field.SetValue($hostState,[Activator]::CreateInstance($field.FieldType))
    }
    $pc=[uint32]123456
    $player=[Activator]::CreateInstance($a.GetType('YgoMaster.Player'),[object[]]@($pc))
    $g.GetField('playersById',$f).GetValue($hostState).Add($pc,$player)
    $parent=[IO.Path]::Combine($players,[string]$pc);$decks=[IO.Path]::Combine($parent,'Decks')
    [void][IO.Directory]::CreateDirectory($decks);$file=[IO.Path]::Combine($parent,'Player.json')
    $utf8=[Text.UTF8Encoding]::new($false)
    function Write-Json($path,$value){[IO.File]::WriteAllText($path,($value|ConvertTo-Json -Depth 45 -Compress),$utf8)}
    function Read-Json($path){[IO.File]::ReadAllText($path)|ConvertFrom-Json}
    function Reload { $g.GetMethod('RefreshPlayers',$f).Invoke($hostState,@()) }
    function Assert($value,$msg){if(!$value){throw $msg}}
    Write-Json $file @{Code=123456;Token='offline-test-value';Name='Before';Rank=1;Gems=100;Cards=@{'3401'=@{n=1;tn=1}};ExtraLocalField='keep'}
    $first=[IO.Path]::Combine($decks,'first.json');Write-Json $first @{name='First';m=@{ids=@(3401);r=@(1)}}
    $g.GetMethod('LoadPlayer',$f).Invoke($hostState,@($player))
    $originalDeckId=@($player.Decks.Keys)[0]
    $player.Gems=105;$g.GetMethod('SavePlayerNow',$f).Invoke($hostState,@($player))
    $external=Read-Json $file;Assert ($external.Gems -eq 105) 'Baseline save failed'
    $external.Gems=500;$external.Name='New name';$external.Cards.'3401'.n=6;$external.Cards.'3401'.tn=6
    Write-Json $file $external
    # The normal game save between direct editing and pressing Refresh must not overwrite the edit.
    $player.Gems=112;$player.Exp=27;$g.GetMethod('SavePlayerNow',$f).Invoke($hostState,@($player))
    $disk=Read-Json $file
    Assert ($disk.Gems -eq 507 -and $disk.Exp -eq 27 -and $disk.Name -eq 'New name' -and $disk.Cards.'3401'.n -eq 6 -and $disk.ExtraLocalField -eq 'keep') 'Lost concurrent progress, external edit or unknown key'
    Write-Json $first @{name='Renamed';m=@{ids=@(3401);r=@(1)}}
    $second=[IO.Path]::Combine($decks,'second.json');Write-Json $second @{name='Second';m=@{ids=@(3403);r=@(1)}}
    $edit=[Activator]::CreateInstance($a.GetType('YgoMaster.GameServerWebRequest'),$true);$edit.Player=$player;$edit.ActName='Deck.update_deck_reg'
    $g.GetMethod('RunPlayerAct',$f).Invoke($hostState,@($edit,[Action]{throw 'Stale deck edit reached dispatch'}))
    Assert ($edit.ResultCode -ne 0) 'Stale deck edit should wait for reload'
    $msg=Reload;Assert ($msg.StartsWith('OK ') -and $player.Gems -eq 507 -and $player.Exp -eq 27 -and $player.Cards.GetCount(3401) -eq 6 -and $player.Name -eq 'New name') ("Reload failed: "+$msg)
    Assert ($player.Decks.Count -eq 2 -and $player.Decks[[int]$originalDeckId].Name -eq 'Renamed') 'Stable deck IDs or new deck failed'
    $req=[Activator]::CreateInstance($a.GetType('YgoMaster.GameServerWebRequest'),$true);$req.Player=$player;$req.ActName='Shop.get_list'
    $req.Response=[Collections.Generic.Dictionary[string,object]]::new()
    $revision=$g.GetMethod('AttachRefreshedState',$f).Invoke($hostState,@($req))
    Assert ($revision -gt 0 -and $req.Response['Item']['have']['1'] -eq 507 -and $req.Response['Cards']['have']['3401']['n'] -eq 6 -and $req.Response['Deck']['list'].Count -eq 2) 'Client snapshot incomplete'
    $unchanged=Reload;Assert ($unchanged -like 'OK * 0 *') ('Refresh not idempotent: '+$unchanged)
    $valid=[IO.File]::ReadAllText($file)
    [IO.File]::WriteAllText($file,'{"Cards":',$utf8)
    $err=Reload;Assert ($err.StartsWith('ERR ') -and $player.Name -eq 'New name' -and $player.Cards.GetCount(3401) -eq 6) 'Invalid save changed running player'
    [IO.File]::WriteAllText($file,$valid,$utf8)
    $changed=Read-Json $file;$changed.Name='After duel';Write-Json $file $changed
    $state=$player.GetType().GetField('Refresh',$f).GetValue($player)
    $state.GetType().GetField('InDuel',$f).SetValue($state,$true)
    Assert ((Reload).StartsWith('ERR ') -and $player.Name -eq 'New name') 'Reload interrupted duel'
    $state.GetType().GetField('InDuel',$f).SetValue($state,$false)
    Assert ((Reload).StartsWith('OK ') -and $player.Name -eq 'After duel') 'Post-duel retry failed'
    $valid=[IO.File]::ReadAllText($file)
    $bad=Read-Json $file;$bad.Code=42;Write-Json $file $bad
    Assert ((Reload).StartsWith('ERR ') -and $player.Code -eq $pc) 'Identity edit was accepted'
    [IO.File]::WriteAllText($file,$valid,$utf8)
    [IO.File]::Delete($second);Assert ((Reload).StartsWith('OK ') -and $player.Decks.Count -eq 1) 'Deleted deck was not removed'
    'PASS live refresh: stable player and deck ID, edited gems 500 plus 7 earned = 507, profile, cards, deck add/change/delete, response, idempotence and invalid-input isolation.'
} finally {
    if((Split-Path $dir -Leaf) -notmatch '^YGO-refresh-check-[0-9a-f]{32}$'){throw 'Unexpected fixture path'}
    [IO.Directory]::Delete($dir,$true)
}
