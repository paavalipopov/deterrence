param([string[]]$Checks=@('smart','arrivals','retreat','organ','surface','victory'),
    [string]$Game='C:\RimTest\game',[string]$Runs='C:\RimTest\runs',[switch]$KeepGames)
$ErrorActionPreference='Stop'
$Checks=@($Checks | ForEach-Object {$_ -split ','})
$project=(Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$stamp=Get-Date -Format 'yyyyMMdd-HHmmss'
$results=[ordered]@{}

# Run one check in a fresh game copy and a new profile.
function Invoke-Check([string]$check,[switch]$off){
    $name=$check+$(if($off){'-off'}else{''})
    $copy=Join-Path $Runs "game-$name-$stamp"
    $profile=Join-Path $Runs "profile-$name-$stamp"
    robocopy $Game $copy /E /XJ /R:1 /W:1 /NFL /NDL /NJH /NJS /NP | Out-Null
    robocopy $project (Join-Path $copy 'Mods\Deterrence') /E /R:1 /W:1 /XD Source Tests Tools docs /NFL /NDL /NJH /NJS /NP | Out-Null
    $argList=@('-NoProfile','-ExecutionPolicy','Bypass','-File',(Join-Path $PSScriptRoot 'Test-InGameChecks.ps1'),'-TestGame',$copy,'-Profile',$profile,'-Check',$check)
    if($off){$argList+='-SettingOff'}
    $ErrorActionPreference='Continue'
    $output=& powershell @argList 2>&1 | ForEach-Object {"$_"}
    $passed=$LASTEXITCODE -eq 0
    $output | Set-Content (Join-Path $Runs "output-$name-$stamp.txt")
    if(!$KeepGames){Remove-Item -LiteralPath $copy -Recurse -Force}
    $measures=@{}
    foreach($line in $output){if($line -match '^MEASURE ([^=]+)=(.*)$'){$measures[$Matches[1]]=$Matches[2]}}
    $results[$name]=[pscustomobject]@{Passed=$passed;Output=$output;Measures=$measures;Profile=$profile}
    "== $name : $(if($passed){'PASS'}else{'FAIL'}) ($profile)"
    $output | Where-Object {$_ -match '^(PASS|FAILED|SUCCESS|MEASURE)'} | ForEach-Object {"   $_"}
}

foreach($check in $Checks){
    Invoke-Check $check
    if($check -in 'arrivals','retreat'){Invoke-Check $check -off}
}

# Compare each setting against the same run with it off.
if($results.Contains('arrivals') -and $results.Contains('arrivals-off')){
    $on=$results['arrivals'].Measures;$off=$results['arrivals-off'].Measures
    foreach($type in 'RaidEnemy','TraderCaravanArrival','VisitorGroup','TravelerGroup','WandererJoin'){
        $a=[int]$on["$type.succeeded"];$b=[int]$off["$type.succeeded"];$s=[int]$on["$type.skipped"]
        "COMPARE arrivals $type : on $a/40 happened ($s skipped), off $b/40 happened"
    }
}
if($results.Contains('retreat') -and $results.Contains('retreat-off')){
    $on=[double]$results['retreat'].Measures['meanLosses'];$off=[double]$results['retreat-off'].Measures['meanLosses']
    "COMPARE retreat mean losses before fleeing : on $on, off $off"
    for($i=0;$i -lt 20;$i++){"   raid$i on $($results['retreat'].Measures["raid$i"]) | off $($results['retreat-off'].Measures["raid$i"])"}
    if(!($on -lt $off)){'COMPARE retreat FAIL: raids did not flee sooner with the setting on';exit 1}
}
if(@($results.Values | Where-Object {!$_.Passed}).Count){exit 1}
