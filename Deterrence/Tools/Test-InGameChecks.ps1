param([Parameter(Mandatory)][string]$TestGame,[Parameter(Mandatory)][string]$Profile,
    [Parameter(Mandatory)][ValidateSet('smart','arrivals','retreat','organ','surface','victory')][string]$Check,
    [switch]$SettingOff,[string]$HarmonyPath = (Join-Path $TestGame 'Mods\Harmony\1.6\Assemblies\0Harmony.dll'))
$ErrorActionPreference='Stop'
# Fall back to Harmony under its Workshop ID, as packed for the test bed.
$workshopHarmony=Join-Path $TestGame 'Mods\2009463077\1.6\Assemblies\0Harmony.dll'
if (!(Test-Path -LiteralPath $HarmonyPath) -and (Test-Path -LiteralPath $workshopHarmony)) {$HarmonyPath=$workshopHarmony}
$project=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$testBin=Join-Path $TestGame 'Mods\DeterrenceInGameTest'
$about=Join-Path $testBin 'About'
$assemblies=Join-Path $testBin 'Assemblies'
$production='C:\Program Files (x86)\Steam\steamapps\common\RimWorld'
if ((Resolve-Path $TestGame).Path -eq $production -or !(Test-Path (Join-Path $TestGame 'Mods\Deterrence\About\About.xml'))) {throw 'Supply a disposable RimWorld copy containing Harmony and Deterrence.'}
if (Test-Path -LiteralPath $testBin) {throw 'Use a fresh game copy for each run.'}
if (Test-Path -LiteralPath $Profile) {throw 'Use a new test profile.'}
$config=Join-Path $Profile Config
New-Item -ItemType Directory -Path $config,$about,$assemblies -Force|Out-Null
'<ModMetaData><name>Deterrence in-game checks</name><author>Local tests</author><packageId>local.deterrenceingametest</packageId><supportedVersions><li>1.6</li></supportedVersions></ModMetaData>'|Set-Content (Join-Path $about 'About.xml')
'<ModsConfigData><version>1.6.4871 rev590</version><activeMods><li>brrainz.harmony</li><li>ludeon.rimworld</li><li>ludeon.rimworld.royalty</li><li>ludeon.rimworld.ideology</li><li>ludeon.rimworld.biotech</li><li>pavel.deterrence</li><li>local.deterrenceingametest</li></activeMods><knownExpansions/></ModsConfigData>'|Set-Content (Join-Path $config 'ModsConfig.xml')

# Install the checkout's assembly into the copy, then compile the test mod against it.
$cloneMod=Join-Path $TestGame 'Mods\Deterrence'
foreach($name in 'Assemblies\Deterrence.dll','About\About.xml'){Copy-Item -LiteralPath (Join-Path $project $name) -Destination (Join-Path $cloneMod $name) -Force}
$managed=Join-Path $TestGame 'RimWorldWin64_Data\Managed'
$sdkLine=@(& dotnet --list-sdks)[-1]
$ver=($sdkLine -split ' ')[0];$sdkRoot=$sdkLine.Substring($sdkLine.IndexOf('[')+1).TrimEnd(']')
$csc=Join-Path $sdkRoot "$ver\Roslyn\bincore\csc.dll"
$cc=@('/noconfig','/nostdlib+','/target:library','/nologo',('/out:'+(Join-Path $assemblies 'InGameChecks.dll')))
$cc+=Get-ChildItem -LiteralPath $managed -Filter *.dll|ForEach-Object {'/reference:'+$_.FullName}
$cc+='/reference:'+(Join-Path $project 'Assemblies\Deterrence.dll')
$cc+='/reference:'+(Resolve-Path -LiteralPath $HarmonyPath).Path
$cc+=Join-Path $project 'Tests\InGameChecks.cs'
& dotnet $csc @cc
if($LASTEXITCODE -ne 0){exit $LASTEXITCODE}

# Run the check in a hidden quicktest game.
$env:DETERRENCE_CHECK=$Check
$env:DETERRENCE_SETTING_OFF=if($SettingOff){'1'}else{'0'}
$env:DETERRENCE_TEST_RESULT=Join-Path $Profile ('result-'+[Guid]::NewGuid().ToString('N')+'.txt')
$exe=Join-Path $TestGame 'RimWorldWin64.exe'
$log=Join-Path $Profile 'ingame-test.log'
$proc=Start-Process -FilePath $exe -WorkingDirectory $TestGame -WindowStyle Hidden -PassThru -ArgumentList @('-quicktest','-batchmode',('-savedatafolder="'+$Profile+'"'),'-logFile',('"'+$log+'"'))
"Started isolated game $($proc.Id) for $Check$(if($SettingOff){' (setting off)'})"
try{
    $limit=[DateTime]::UtcNow.AddMinutes(12)
    while (!(Test-Path -LiteralPath $env:DETERRENCE_TEST_RESULT) -and !$proc.HasExited -and [DateTime]::UtcNow -lt $limit) {Start-Sleep -Seconds 2}
    if(!(Test-Path -LiteralPath $env:DETERRENCE_TEST_RESULT)){Get-Content -LiteralPath $log -Tail 25;throw 'The game did not report a test result.'}
    $result=@(Get-Content -LiteralPath $env:DETERRENCE_TEST_RESULT)
    $result
    if($result[-1] -ne 'SUCCESS'){throw "$Check check failed."}
} finally {
    if(!$proc.HasExited -and !$proc.WaitForExit(5000) -and $proc.Path -eq $exe){$proc.Kill()}
}
$measures=@{}
foreach($line in $result){if($line -match '^MEASURE ([^=]+)=(.*)$'){$measures[$Matches[1]]=$Matches[2]}}

# Confirm from the log and the saved games.
Start-Sleep -Seconds 1
$logText=Get-Content -LiteralPath $log
$errors=@($logText | Where-Object {$_ -match 'Exception' -and $_ -match 'Deterrence'})
if($errors.Count){$errors|Select-Object -First 5;throw 'The log holds Deterrence exceptions.'}
function Read-Save([string]$name){[xml][IO.File]::ReadAllText((Join-Path $Profile "Saves\$name.rws"))}
switch($Check){
    'arrivals' {
        $logged=@($logText | Where-Object {$_ -like '`[Deterrence`] Skipped *'}).Count
        $reported=[int]$measures['skipMessages']+[int]$measures['skipMessagesOutside']
        if($logged -ne $reported){throw "Log holds $logged skip lines; the game reported $reported."}
        "PASS log file holds $logged skip lines, one per reported skip"
    }
    'organ' {
        $save=Read-Save 'DeterrenceOrganAway'
        $tagged=@($save.SelectNodes("//caravan//*[antiwealthPrisonerHarvest='True']"))
        if(!$tagged.Count){$tagged=@($save.SelectNodes("//*[antiwealthPrisonerHarvest='True']"))}
        if(!$tagged.Count){throw 'The save made while away holds no tagged organ.'}
        "PASS save made while the caravan is away holds the tagged organ"
        $returned=Read-Save 'DeterrenceOrganReturned'
        $entry=$returned.SelectSingleNode("//antiwealthEntries/li[sourceKey='organs:local']")
        if(!$entry -or [double]$entry.balance -le 0){throw 'The final save holds no organ stock entry.'}
        "PASS final save holds organ stock balance $($entry.balance)"
    }
    'victory' {
        $save=Read-Save 'DeterrenceVictories'
        foreach($mapId in $measures['homeMaps'] -split ','){
            $entry=$save.SelectSingleNode("//antiwealthEntries/li[key='reputation:violence:$mapId']")
            if(!$entry){throw "No Reputation entry for colony map $mapId."}
            $base=@($entry.SelectNodes("reputationShares/li[sourceKey='bump:baseDestroyed']")).Count
            $site=@($entry.SelectNodes("reputationShares/li[sourceKey='bump:siteCleared']")).Count
            if($base -ne 1 -or $site -ne 1){throw "Colony map $mapId saved $base base and $site site shares."}
            "PASS saved Reputation of colony map $mapId has one base share and one site share"
        }
    }
}
