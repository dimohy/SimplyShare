#!/usr/bin/env pwsh
#Requires -Version 7.4
[CmdletBinding()]
param(
    [ValidateSet('All', 'Build', 'Package')][string] $Stage = 'All',
    [ValidatePattern('^[a-zA-Z0-9][a-zA-Z0-9_-]*$')][string] $Work,
    [string] $ArtifactsTool = (Join-Path (Split-Path -Parent $PSScriptRoot) 'Duxel\scripts\WorkArtifacts.ps1')
)

$ErrorActionPreference = 'Stop'
Set-StrictMode -Version Latest
$project = $PSScriptRoot
$csproj = Join-Path $project 'src\SimplyShare\SimplyShare.csproj'
$sign = Join-Path $project 'SignRelease.cs'
$releaseStage = 'win-x64'
$packageStage = 'package'
[xml]$source = Get-Content -LiteralPath $csproj -Raw
$version = [version]$source.Project.PropertyGroup.Version
if ($version.Build -lt 0 -or $version.Revision -ge 0) { throw 'Version에 세 자리 버전을 지정하세요.' }
$label = if ($version.Build) { "v$version" } else { "v$($version.Major).$($version.Minor)" }
$zipName = "SimplyShare-$label-win-x64.zip"
if (!$Work) {
    if ($Stage -eq 'Package') { throw '빌드에 사용한 -Work 이름을 지정하세요.' }
    $Work = "simplyshare-$(Get-Date -Format yyyyMMdd-HHmmss)"
}
if (!(Test-Path -LiteralPath $ArtifactsTool -PathType Leaf)) {
    throw 'WorkArtifacts.ps1 위치를 -ArtifactsTool로 지정하거나 README의 dotnet 배포 명령을 사용하세요.'
}

# Keep the last three releases. Only retire complete, verified release-only work created by this script.
function Reserve-SimplyShareReleaseSlot {
    $retained = 3
    $builds = @(Get-ChildItem -Path 'artifacts/*/*/win-x64/files/SimplyShare.exe','publish/SimplyShare.exe' -File -ErrorAction SilentlyContinue)
    $archives = @(Get-ChildItem -Path 'artifacts/*/*/package/files/SimplyShare*.zip','artifacts/distribution/SimplyShare*.zip','publish/SimplyShare*.zip' -File -ErrorAction SilentlyContinue)
    $need = [Math]::Max($builds.Count + [int]($Stage -ne 'Package'), $archives.Count + 1) - $retained
    if ($need -le 0) { return }

    $owned = @(Get-ChildItem -LiteralPath 'artifacts/complete' -Directory -ErrorAction SilentlyContinue |
        Where-Object { $_.Name -match '^simplyshare-[0-9]{8}-[0-9]{6}$' -and $_.Name -ne $Work } |
        Sort-Object Name)
    foreach ($folder in $owned) {
        $id = $folder.Name
        if ($need -le 0) { break }
        $stages = @(Get-ChildItem -LiteralPath $folder.FullName -Force | Sort-Object Name)
        if ($stages.Count -ne 2 -or $stages[0].Name -ne $packageStage -or $stages[1].Name -ne $releaseStage) { continue }
        $dir = & $ArtifactsTool Resolve -ProjectRoot $project -Work $id -Stage $releaseStage
        $zips = & $ArtifactsTool Resolve -ProjectRoot $project -Work $id -Stage $packageStage
        if (@(Get-ChildItem -LiteralPath $zips -Filter 'SimplyShare*.zip' -File).Count -ne 1) { continue }
        $binary = Join-Path $dir 'SimplyShare.exe'
        if (Get-Process -Name SimplyShare -ErrorAction SilentlyContinue | Where-Object Path -EQ $binary) { continue }
        $null = dotnet run --file $sign -- verify $dir
        if ($LASTEXITCODE -ne 0) { throw "기존 배포본 서명을 확인할 수 없습니다. $id" }
        $receipt = Join-Path $project "docs/$id-retirement.json"
        $null = & $ArtifactsTool Retire -ProjectRoot $project -Work $id -WorkFinished -ReferencesClosed -Receipt $receipt
        $need--
    }
    if ($need -gt 0) { throw '보관 중인 배포본이 3개입니다. 사용 중이거나 소유권을 확인할 수 없는 파일은 보존했습니다.' }
}

Push-Location -LiteralPath $project
try {
    Write-Host "SimplyShare $label   $Work   $Stage"
    # Check the requested targets before reserving space or retiring an older release.
    $planned = switch ($Stage) {
        'Build' { $releaseStage }
        'Package' { $packageStage }
        'All' { $releaseStage; $packageStage }
    }
    foreach ($name in $planned) {
        foreach ($state in 'active', 'complete') {
            $target = Join-Path $project "artifacts/$state/$Work/$name"
            if (Test-Path -LiteralPath $target) { throw "기존 배포 단계를 보존합니다. $Work/$name" }
        }
    }
    if ($Stage -ne 'Package') {
        dotnet run --file $sign -- check
        if ($LASTEXITCODE -ne 0) { throw '서명 키와 공개 키를 확인해 주세요.' }
    } else {
        $null = & $ArtifactsTool Resolve -ProjectRoot $project -Work $Work -Stage $releaseStage
    }
    Reserve-SimplyShareReleaseSlot
    if ($Stage -ne 'Package') {
        $build = & $ArtifactsTool Begin -ProjectRoot $project -Work $Work -Stage $releaseStage
        dotnet publish $csproj -c Release -r win-x64 --disable-build-servers --warnaserror -o $build
        if ($LASTEXITCODE -ne 0) { throw 'Native AOT 빌드에 실패했습니다.' }
        $exe = Get-Item -LiteralPath (Join-Path $build 'SimplyShare.exe')
        if ($exe.VersionInfo.FileVersion -ne "$version.0") { throw '실행 파일 버전이 프로젝트 버전과 다릅니다.' }
        dotnet run --file $sign -- sign $build
        if ($LASTEXITCODE -ne 0) { throw '배포본에 서명하지 못했습니다.' }
        $verify = {
            param($dir)
            $test = dotnet run --file $sign -- verify $dir
            return ($LASTEXITCODE -eq 0 -and $test -like "PASS signature v$version /*")
        }.GetNewClosure()
        $null = & $ArtifactsTool Complete -ProjectRoot $project -Work $Work -Stage $releaseStage -Check $verify
    }
    $release = & $ArtifactsTool Resolve -ProjectRoot $project -Work $Work -Stage $releaseStage
    $result = dotnet run --file $sign -- verify $release
    if ($LASTEXITCODE -ne 0 -or $result -notlike "PASS signature v$version /*") { throw '배포본 서명이나 버전이 일치하지 않습니다.' }
    Write-Host "$result   $release"
    if ($Stage -ne 'Build') {
        $out = & $ArtifactsTool Begin -ProjectRoot $project -Work $Work -Stage $packageStage
        dotnet run --file $sign -- package $release (Join-Path $out $zipName)
        if ($LASTEXITCODE -ne 0) { throw '배포 ZIP을 만들지 못했습니다.' }
        $verify = {
            param($dir)
            $test = dotnet run --file $sign -- check-zip $release (Join-Path $dir $zipName)
            return ($LASTEXITCODE -eq 0 -and $test -like "PASS ZIP v$version /*")
        }.GetNewClosure()
        $null = & $ArtifactsTool Complete -ProjectRoot $project -Work $Work -Stage $packageStage -Check $verify
        $out = & $ArtifactsTool Resolve -ProjectRoot $project -Work $Work -Stage $packageStage
        Get-FileHash -LiteralPath (Join-Path $out $zipName) -Algorithm SHA256 | Format-List
    }
} finally {
    Pop-Location
}
