#requires -Version 7.4
$ErrorActionPreference='Stop'
$projects=@(Get-ChildItem -LiteralPath $PSScriptRoot -Directory | ForEach-Object {
    Get-ChildItem -LiteralPath $_.FullName -File -Filter '*.csproj'
} | Sort-Object FullName)
if (!$projects.Count) { throw 'No test projects found.' }
foreach ($project in $projects) {
    Write-Output $project.BaseName
    & dotnet run --project $project.FullName -c Release
    if ($LASTEXITCODE) { throw "$($project.Name) failed." }
}
