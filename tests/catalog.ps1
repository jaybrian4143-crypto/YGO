param([Parameter(Mandatory)][string]$Package)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem
$folder = Join-Path ([IO.Path]::GetTempPath()) ('YGO-catalog-' + [guid]::NewGuid().ToString('N'))
[IO.Compression.ZipFile]::ExtractToDirectory($Package, $folder)
try {
    $mod = Join-Path $folder 'YgoMaster'
    # Loading from bytes releases the disposable fixture after the test.
    $assembly = [Reflection.Assembly]::Load([IO.File]::ReadAllBytes((Join-Path $mod 'YgoMaster.exe')))
    $flags = [Reflection.BindingFlags]'Public,NonPublic,Instance,Static'
    $type = $assembly.GetType('YgoMaster.GameServer', $true)
    $server = [Activator]::CreateInstance($type,$true)
    $type.GetField('dataDirectory',$flags).SetValue($server,(Join-Path $mod 'Data'))
    foreach ($name in 'LoadStructureDecks','LoadShop') {
        $type.GetMethod($name,$flags,$null,[type[]]@(),$null).Invoke($server,@())
    }
    $shop = $type.GetField('Shop',$flags).GetValue($server)
    $counts = @{}
    foreach ($name in 'PackShop','StructureShop','AccessoryShop','SpecialShop') {
        $counts[$name] = $shop.$name.Count
    }
    $cases = @(
        @(40021035,3000,20,2205,'UltraRare'), @(40022021,1600,10,2205,'SuperRare'),
        @(40021036,1800,10,1088,'UltraRare'), @(40021037,3000,20,1089,'UltraRare'),
        @(40021038,1600,10,1089,'SuperRare'), @(40021017,3000,20,2156,'UltraRare'),
        @(40021018,1800,10,2209,'UltraRare'), @(40022004,1600,10,2156,'SuperRare')
    )
    foreach ($case in $cases) {
        $deal = $shop.SpecialShop[[int]$case[0]]
        if (!$deal) {throw "Bundle missing: $($case[0])"}
        $pool = $type.GetMethod('GetBundlePack',$flags).Invoke($server,@($deal))
        $rare = $type.GetMethod('GetBundleRarityGuarantee',$flags).Invoke($server,@($deal))
        if ($deal.Prices[0].Price -ne $case[1] -or $deal.Prices[0].PopArgs[0] -ne $case[2] -or
            $pool.Id -ne $case[3] -or $rare.ToString() -ne $case[4] -or $deal.SetItems.Count -lt 1) {
            throw "Unexpected bundle $($case[0]): price=$($deal.Prices[0].Price) packs=$($deal.Prices[0].PopArgs[0]) pool=$($pool.Id) rarity=$rare"
        }
    }
    $singles = @{31000051=300;31010173=50;31070211=100;31101021=100;31130166=250;31010169=50;31070206=100;31070207=100;31070208=100;31130161=250;31130162=250}
    foreach($id in $singles.Keys){if($shop.AccessoryShop[$id].Prices[0].Price -ne $singles[$id]){throw "Accessory mismatch: $id"}}
    "YgoMaster shop load: $($counts|ConvertTo-Json -Compress); validated $($cases.Count) bundles and $($singles.Count) individual offers."
} finally {
    # Only the unique temporary fixture just created by this test is eligible.
    if ((Split-Path $folder -Leaf) -notmatch '^YGO-catalog-[0-9a-f]{32}$') {throw 'Unexpected fixture directory'}
    [IO.Directory]::Delete($folder,$true)
}
