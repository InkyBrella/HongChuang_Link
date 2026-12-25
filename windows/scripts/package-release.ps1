[CmdletBinding()]
param(
    [string]$Version = "0.1.0-beta.4",
    [string]$OutputRoot = "",
    [switch]$SkipTests,
    [switch]$RequireInstaller
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$repoRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
if ([string]::IsNullOrWhiteSpace($OutputRoot)) {
    $OutputRoot = Join-Path $repoRoot "artifacts"
}
$resolvedOutputRoot = [System.IO.Path]::GetFullPath($OutputRoot, (Get-Location).ProviderPath)
$pathRoot = [System.IO.Path]::GetPathRoot($resolvedOutputRoot)
if ($resolvedOutputRoot.TrimEnd('\', '/') -eq $pathRoot.TrimEnd('\', '/') -or
    $resolvedOutputRoot.TrimEnd('\', '/') -eq $repoRoot.TrimEnd('\', '/')) {
    throw "Refusing to use unsafe OutputRoot '$resolvedOutputRoot'."
}
$OutputRoot = $resolvedOutputRoot

$cleanVersion = $Version.Trim()
if ($cleanVersion.StartsWith("v", [System.StringComparison]::OrdinalIgnoreCase)) {
    $cleanVersion = $cleanVersion.Substring(1)
}
if ($cleanVersion -notmatch '^(?<core>\d+\.\d+\.\d+)(?:[-+][0-9A-Za-z.-]+)?$') {
    throw "Invalid semantic version '$Version'. Expected format like '1.0.0' or 'v1.0.0'."
}
$fourPartVersion = "$($Matches['core']).0"

$publishDir = Join-Path $OutputRoot "publish\win-x64"
$buildBinDir = (Join-Path $OutputRoot "build-bin") + "\"
$stagingRoot = Join-Path $OutputRoot "staging"
$portableFolderName = "HongChuangLink-$cleanVersion-win-x64"
$portableStagingDir = Join-Path $stagingRoot $portableFolderName
$releaseDir = Join-Path $OutputRoot "release"

$appProj = Join-Path $repoRoot "windows\HongChuangLink.App\HongChuangLink.App.csproj"
$testProj = Join-Path $repoRoot "windows\HongChuangLink.Tests\HongChuangLink.Tests.csproj"
$issPath = Join-Path $repoRoot "windows\installer\HongChuangLink.iss"

Write-Host "==> Preparing clean output directories under $OutputRoot"
foreach ($dir in @($publishDir, $buildBinDir, $stagingRoot, $releaseDir)) {
    if (Test-Path $dir) {
        Remove-Item -Path $dir -Recurse -Force
    }
}
New-Item -ItemType Directory -Path $publishDir -Force | Out-Null
New-Item -ItemType Directory -Path $stagingRoot -Force | Out-Null
New-Item -ItemType Directory -Path $releaseDir -Force | Out-Null

if (-not $SkipTests) {
    Write-Host "==> Running xUnit regression tests"
    & dotnet test $testProj -c Release --logger "console;verbosity=minimal"
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet test failed with exit code $LASTEXITCODE."
    }
}

Write-Host "==> Publishing self-contained win-x64 Release ($cleanVersion / $fourPartVersion)"
& dotnet publish $appProj `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:WindowsAppSDKSelfContained=true `
    -p:BaseOutputPath=$buildBinDir `
    -p:Version=$cleanVersion `
    -p:AssemblyVersion=$fourPartVersion `
    -p:FileVersion=$fourPartVersion `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $publishDir
if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

Get-ChildItem -Path $publishDir -Filter "*.pdb" -Recurse -File -ErrorAction SilentlyContinue |
    Remove-Item -Force

foreach ($requiredFile in @("HongChuangLink.App.exe", "coreclr.dll", "Microsoft.ui.xaml.dll", "ShellExt\HongChuangLink.ShellExt.comhost.dll")) {
    $candidate = Join-Path $publishDir $requiredFile
    if (-not (Test-Path $candidate)) {
        throw "Self-contained verification failed: missing '$requiredFile' in publish output."
    }
}

foreach ($noticeFile in @("LICENSE", "NOTICE", "THIRD-PARTY-NOTICES.md")) {
    $src = Join-Path $repoRoot $noticeFile
    if (Test-Path $src) {
        Copy-Item -Path $src -Destination (Join-Path $publishDir $noticeFile) -Force
    }
}

$portableZipName = "HongChuangLink-Portable-$cleanVersion-win-x64.zip"
$portableZipPath = Join-Path $releaseDir $portableZipName
Write-Host "==> Creating portable archive $portableZipName"
Copy-Item -Path $publishDir -Destination $portableStagingDir -Recurse -Force
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory(
    $stagingRoot,
    $portableZipPath,
    [System.IO.Compression.CompressionLevel]::Optimal,
    $false)
Remove-Item -Path $stagingRoot -Recurse -Force

$isccCandidates = @(
    (Get-Command iscc -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -ErrorAction SilentlyContinue),
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe",
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe"
) | Where-Object { $_ -and (Test-Path $_) }

$isccExe = $isccCandidates | Select-Object -First 1
if ($isccExe) {
    Write-Host "==> Building Inno Setup installer via $isccExe"
    & $isccExe "/DAppVersion=$cleanVersion" "/DPublishDir=$publishDir" "/DOutputDir=$releaseDir" $issPath
    if ($LASTEXITCODE -ne 0) {
        throw "Inno Setup compilation failed with exit code $LASTEXITCODE."
    }
    $expectedSetup = Join-Path $releaseDir "HongChuangLink-Setup-$cleanVersion-win-x64.exe"
    if (-not (Test-Path $expectedSetup)) {
        throw "Expected installer '$expectedSetup' was not produced."
    }
} elseif ($RequireInstaller) {
    throw "Inno Setup compiler (ISCC.exe) was not found. Install Inno Setup 6 (e.g. 'winget install JRSoftware.InnoSetup')."
} else {
    Write-Warning "ISCC.exe not found locally; skipped Setup .exe generation (install via 'winget install JRSoftware.InnoSetup')."
}

$checksumLines = New-Object System.Collections.Generic.List[string]
$artifacts = Get-ChildItem -Path $releaseDir -File |
    Where-Object { $_.Name -ne "SHA256SUMS.txt" } |
    Sort-Object Name

foreach ($item in $artifacts) {
    $hash = (Get-FileHash -Path $item.FullName -Algorithm SHA256).Hash.ToLowerInvariant()
    $checksumLines.Add("$hash  $($item.Name)")
}

$shaFile = Join-Path $releaseDir "SHA256SUMS.txt"
$utf8NoBom = New-Object System.Text.UTF8Encoding($false)
[System.IO.File]::WriteAllLines($shaFile, $checksumLines, $utf8NoBom)

Write-Host "==> Release artifacts ready in ${releaseDir}:"
Get-ChildItem -Path $releaseDir -File | Sort-Object Name | ForEach-Object {
    $sizeMb = [Math]::Round($_.Length / 1MB, 2)
    Write-Host ("  - {0} ({1} MB)" -f $_.Name, $sizeMb)
}
