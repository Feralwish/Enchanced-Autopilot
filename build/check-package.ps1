# Read only. Inspect local package metadata without loading any plugin code.
param(
    [string]$Package="$PSScriptRoot/../bin/Package/EnhancedAutopilot",
    [string]$Peer,
    [string]$GameDir
)
$ErrorActionPreference='Stop'
function Read-NativePackage([string]$path){
    $path=(Resolve-Path -LiteralPath $path).Path
    $manifest=([xml](Get-Content -LiteralPath "$path/filelist.xml" -Raw)).contentpackage
    if($manifest.PluginInfo.file -cne '%ModDir%/PluginInfo.xml'){
        throw "Missing native PluginInfo entry in filelist.xml ($path). Check for an older package."
    }
    $raw=Get-Content -LiteralPath "$path/PluginInfo.xml" -Raw
    $plugins=([xml]$raw).PluginInfos
    if($plugins.notsyncedinmultiplayer -cne 'false' -or $plugins.MainAssemblyInfo.Count -ne 2){
        throw "Expected a synchronized client/server plugin pair in $path"
    }
    if($raw -cnotmatch '<!-- BASU SHA256 Client=([0-9A-F]{64}) Server=([0-9A-F]{64}) -->'){
        throw "Missing build fingerprints in $path/PluginInfo.xml"
    }
    $stamp=@{Client=$Matches[1];Server=$Matches[2]}
    $version=[version]$manifest.modversion
    if($version.Revision -lt 0){$version=[version]"$version.0"}
    foreach($side in 'Client','Server'){
        $rel="Plugins/$side/EnhancedAutopilot.$side.dll"
        $entry=$plugins.SelectSingleNode("MainAssemblyInfo[@targets='$side']")
        if($entry.assemblypath -cne "%ModDir%/$rel"){throw "Wrong $side assembly path in $path/PluginInfo.xml"}
        if(!(Test-Path -LiteralPath "$path/$rel" -PathType Leaf)){throw "Missing $path/$rel"}
        if((Get-FileHash -LiteralPath "$path/$rel").Hash -cne $stamp[$side]){throw "Stale or incomplete $side DLL at $path"}
        $info=[Reflection.AssemblyName]::GetAssemblyName("$path/$rel")
        if($info.Version -ne $version -or $info.Name -cne "EnhancedAutopilot.$side"){throw "Wrong version or name in $path/$rel"}
    }
    foreach($legacy in 'ModConfig.xml','bin/Client/Windows/WindowsLoader.cs','bin/Server/Loader/ServerLoader.cs'){
        if(Test-Path -LiteralPath "$path/$legacy"){throw "Mixed installation. Found legacy file $path/$legacy"}
    }
    [pscustomobject]@{Version=$manifest.modversion;Game=$manifest.gameversion;Workshop=$manifest.steamworkshopid
        Client=$stamp.Client;Server=$stamp.Server;Declaration=(Get-FileHash -LiteralPath "$path/PluginInfo.xml").Hash}
}
$primary=Read-NativePackage $Package
if($Peer){
    $other=Read-NativePackage $Peer
    foreach($field in 'Version','Game','Workshop','Client','Server','Declaration'){
        if($primary.$field -cne $other.$field){throw "Different $field values for client and server packages. Install the same build on both sides."}
    }
}
if($GameDir){
    $found=$false
    foreach($file in 'Barotrauma.dll','DedicatedServer.dll'){
        if(!(Test-Path -LiteralPath "$GameDir/$file")){continue}
        $found=$true
        $actual=[Reflection.AssemblyName]::GetAssemblyName((Resolve-Path -LiteralPath "$GameDir/$file").Path).Version
        if($actual -ne [version]$primary.Game){Write-Warning "$file targets $actual, package built for $($primary.Game)."}
    }
    if(!$found){throw 'Game directory does not contain a client or dedicated server assembly.'}
}
$primary
