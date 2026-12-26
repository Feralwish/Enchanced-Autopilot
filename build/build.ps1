#requires -Version 7.4
param(
    [Parameter(Mandatory)][string]$GameDir,
    [string]$ServerApiDir
)
$ErrorActionPreference='Stop'
$root=Split-Path $PSScriptRoot -Parent
$game=(Resolve-Path -LiteralPath $GameDir).Path
$project=Join-Path $PSScriptRoot 'EnhancedAutopilot.csproj'
$settings=([xml](Get-Content -LiteralPath $project -Raw)).Project.PropertyGroup
$version=$settings.ReleaseVersion
$filelist="$PSScriptRoot/package/filelist.xml"
$expectedName='Enhanced Autopilot'
$expectedId='3821418215'
$pattern='^\d+\.\d+\.\d+$'
$assemblyVersion="$version.0"
$gameVersion=$settings.GameVersion
$manifest=([xml](Get-Content -LiteralPath $filelist -Raw)).contentpackage
if($version -notmatch $pattern -or $manifest.modversion -cne $version -or
    $manifest.gameversion -cne $gameVersion -or $manifest.name -cne $expectedName -or
    $manifest.corepackage -cne 'false' -or $manifest.steamworkshopid -cne $expectedId -or
    $manifest.SelectNodes('*').Count -ne 1 -or $manifest.PluginInfo.file -cne '%ModDir%/PluginInfo.xml' -or
    !(Select-String -LiteralPath "$root/src/Plugin/Mod.cs" -SimpleMatch ('public const string Version = "'+$version+'";') -Quiet)){
    throw 'The project, plugin and manifest disagree.'
}
& dotnet build "$root/build/References/References.csproj" -c Release "-p:GameDir=$game" --nologo -v:q
if($LASTEXITCODE){throw 'Cannot build the local metadata tool.'}
$server=if($ServerApiDir){(Resolve-Path -LiteralPath $ServerApiDir).Path}else{$game}
$serverApi=[Reflection.AssemblyName]::GetAssemblyName("$server/DedicatedServer.dll").Version.ToString()
if($serverApi -notin @($gameVersion,'1.15.38.1')){throw "Unknown dedicated API $serverApi"}
# Compose the embedded catalog without editing the shared languages.
$strings="$root/build/obj/native-text"
[void][IO.Directory]::CreateDirectory($strings)
$catalog=[xml](Get-Content -LiteralPath "$root/localization/catalog.xml" -Raw -Encoding utf8)
$extra=[xml](Get-Content -LiteralPath "$root/localization/plugin.xml" -Raw -Encoding utf8)
foreach($language in $catalog.localization.language.id){
    $translation=[xml](Get-Content -LiteralPath "$root/localization/$language.xml" -Raw -Encoding utf8)
    foreach($message in $extra.localization.message){
        if(!$message.$language -or $message.id -cin $translation.translations.message.id){throw "Missing or duplicate plugin message $($message.id) in $language"}
        $node=$translation.CreateElement('message')
        $node.SetAttribute('id',$message.id)
        $node.InnerText=$message.$language
        [void]$translation.DocumentElement.AppendChild($node)
    }
    $translation.Save("$strings/$language.xml")
}
foreach($message in $extra.localization.message){
    $node=$catalog.CreateElement('message')
    $node.SetAttribute('id',$message.id)
    foreach($alias in $message.SelectNodes('alias')){[void]$node.AppendChild($catalog.ImportNode($alias,$true))}
    [void]$catalog.DocumentElement.AppendChild($node)
}
$catalog.Save("$strings/catalog.xml")
$files=[ordered]@{'filelist.xml'=$filelist;'PluginInfo.xml'="$PSScriptRoot/package/PluginInfo.xml"}
foreach($sound in 'operator-alert','selection') {
    $files["assets/sounds/$sound.ogg"]="$root/assets/sounds/$sound.ogg"
}
$plugins=([xml](Get-Content -LiteralPath "$PSScriptRoot/package/PluginInfo.xml" -Raw)).PluginInfos
if($plugins.notsyncedinmultiplayer -cne 'false' -or $plugins.SelectNodes('*').Count -ne 2){throw 'Expected two synchronized plugin entries.'}
[void][Reflection.Assembly]::LoadFrom("$game/Mono.Cecil.dll")
foreach($side in 'Client','Server') {
    $sources=if($side -eq 'Client'){$game}else{$server}
    $api=if($side -eq 'Client'){$gameVersion}else{$serverApi}
    & dotnet "$root/build/References/bin/Release/net8.0/References.dll" $sources $api $side
    if($LASTEXITCODE){throw "Cannot read $side game metadata."}
    $name="EnhancedAutopilot.$side"
    $target="Plugins/$side/$name.dll"
    $platforms=if($side -eq 'Client'){'Windows'}else{'Windows,Linux'}
    $plugin=$plugins.SelectSingleNode("MainAssemblyInfo[@targets='$side']")
    if($plugin.assemblypath -cne "%ModDir%/$target" -or $plugin.platforms -cne $platforms){throw "Wrong plugin entry for $side"}
    & dotnet build $project -c Release "-p:Side=$side" "-p:GameDir=$sources" "-p:ServerApiVersion=$serverApi" --nologo -v:q
    if($LASTEXITCODE){throw "Cannot build $side"}
    $source="$root/bin/$side/Windows/$name.dll"
    $assembly=[Mono.Cecil.AssemblyDefinition]::ReadAssembly($source)
    try {
        $metadata=@{}
        foreach($attr in $assembly.CustomAttributes){
            if($attr.AttributeType.Name -eq 'AssemblyMetadataAttribute'){
                $metadata[$attr.ConstructorArguments[0].Value]=$attr.ConstructorArguments[1].Value
            }
        }
        $module=$assembly.MainModule
        $apiName=if($side -eq 'Client'){'Barotrauma'}else{'DedicatedServer'}
        $bound=$module.AssemblyReferences | Where-Object Name -eq $apiName
        if($bound.Version.ToString() -cne $api -or ($side -eq 'Server' -and $metadata.ServerApiVersion -cne $api)){
            throw "$side must reference $apiName $api"
        }
        $main=$module.GetType('EnhancedAutopilot.Mod')
        $wrongSide=if($side -eq 'Server'){'Barotrauma|MonoGame.*'}else{'DedicatedServer'}
        $forbidden=@($module.AssemblyReferences.Name | Where-Object {$_ -match "^(?:$wrongSide)$|LuaCs|MoonSharp"})
        if($forbidden.Count -or $assembly.Name.Name -cne $name -or $assembly.Name.Version.ToString() -cne $assemblyVersion -or
            ($main.Fields | Where-Object Name -eq Version).Constant -cne $version -or
            $metadata.GameVersion -cne $gameVersion -or $main.Interfaces.InterfaceType.FullName -notcontains 'Barotrauma.Plugins.IBarotraumaPlugin' -or
            @($module.Resources | Where-Object Name -like 'EnhancedAutopilot.Localization.*').Count -lt 7){
            throw "Unexpected assembly, metadata or dependencies for $side ($forbidden)"
        }
    } finally { $assembly.Dispose() }
    $files[$target]=$source
}
$stage="$root/bin/Package/EnhancedAutopilot"
# Barotrauma hashes the plugin declaration, without reading the DLL bytes
# into the package hash. Different internal revisions must not match each
# other when joining a server, even when both were built locally.
$fingerprints=foreach($side in 'Client','Server') {
    $hash=(Get-FileHash -LiteralPath $files["Plugins/$side/EnhancedAutopilot.$side.dll"]).Hash
    "$side=$hash"
}
$stamp="<!-- BASU SHA256 $($fingerprints -join ' ') -->"
$declaration=[IO.File]::ReadAllText("$PSScriptRoot/package/PluginInfo.xml").TrimEnd().Replace("`r`n","`n")
[IO.File]::WriteAllText("$root/bin/PluginInfo.xml","$declaration`n$stamp`n")
$files['PluginInfo.xml']="$root/bin/PluginInfo.xml"
foreach($entry in $files.GetEnumerator()){
    $to=Join-Path $stage $entry.Key
    New-Item -ItemType Directory -Force -Path (Split-Path $to -Parent) | Out-Null
    Copy-Item -LiteralPath $entry.Value -Destination $to -Force
    if((Get-FileHash -LiteralPath $entry.Value).Hash -cne (Get-FileHash -LiteralPath $to).Hash){throw "Staging failed for $to"}
}
if(@(Get-ChildItem -LiteralPath $stage -Recurse -File -Force).Count -ne $files.Count){throw 'Unexpected files in the package.'}
Write-Output "Staged $version for $gameVersion ($($files.Count) files) in $stage"

# Package the six runtime files in a stable order.
$name="EnhancedAutopilot-$version.zip"
$prefix=$expectedName
$entries=@('filelist.xml','PluginInfo.xml','Plugins/Client/EnhancedAutopilot.Client.dll',
    'Plugins/Server/EnhancedAutopilot.Server.dll','assets/sounds/selection.ogg','assets/sounds/operator-alert.ogg')
$digest=@{}
$bytes=[IO.MemoryStream]::new()
$zip=[IO.Compression.ZipArchive]::new($bytes,[IO.Compression.ZipArchiveMode]::Create,$true)
try {
    foreach($path in $entries){
        $digest[$path]=(Get-FileHash -LiteralPath "$stage/$path").Hash
        $part=$zip.CreateEntry("$prefix/$path",[IO.Compression.CompressionLevel]::Optimal)
        # A rebuild of the same inputs must give the same ZIP as the tested candidate.
        $part.LastWriteTime=[DateTimeOffset]::new(2000,1,1,0,0,0,[TimeSpan]::Zero)
        $output=$part.Open()
        try {
            $inputFile=[IO.File]::OpenRead("$stage/$path")
            try {$inputFile.CopyTo($output)} finally {$inputFile.Dispose()}
        } finally {$output.Dispose()}
    }
} finally {$zip.Dispose()}
$bytes.Position=0
$reader=[IO.Compression.ZipArchive]::new($bytes,[IO.Compression.ZipArchiveMode]::Read,$true)
try {
    if($reader.Entries.Count -ne $entries.Count){throw 'Unexpected file count'}
    foreach($path in $entries) {
        $inputFile=$reader.GetEntry("$prefix/$path").Open()
        try {
            if([Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($inputFile)) -cne $digest[$path]){
                throw "Incorrect archive payload $path"
            }
        } finally {$inputFile.Dispose()}
    }
} finally {$reader.Dispose()}
$bytes.Position=0
$sha=[Convert]::ToHexString([Security.Cryptography.SHA256]::HashData($bytes))

$out=Join-Path $root "bin/$name"
[IO.File]::WriteAllBytes($out,$bytes.ToArray())
$bytes.Dispose()
if((Get-FileHash -LiteralPath $out).Hash -cne $sha){throw 'Archive verification failed.'}
Write-Output "Archive $out"
Write-Output "SHA256 $sha"
