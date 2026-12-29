[CmdletBinding()]
param(
    [switch]$SelfContained,
    [string]$Configuration = "Release",
    [switch]$SkipTests
)

$ErrorActionPreference = "Stop"

$repoRoot = Split-Path -Parent $PSScriptRoot
$solutionPath = Join-Path $repoRoot "G6ControlCenter.sln"
$csprojPath = Join-Path $repoRoot "src\G6ControlCenter\G6ControlCenter.csproj"
$issPath = Join-Path $repoRoot "installer\G6ControlCenter.iss"
$publishDir = Join-Path $repoRoot "publish\win-x64"
$outputDir = Join-Path $repoRoot "installer\Output"

function Find-Iscc {
    $fromPath = Get-Command ISCC.exe -ErrorAction SilentlyContinue | Select-Object -ExpandProperty Source -First 1
    $candidates = @(
        $fromPath,
        "C:\Program Files (x86)\Inno Setup 6\ISCC.exe",
        "C:\Program Files\Inno Setup 6\ISCC.exe",
        $(if ($env:LOCALAPPDATA) { Join-Path $env:LOCALAPPDATA "Programs\Inno Setup 6\ISCC.exe" } else { $null })
    )

    foreach ($candidate in $candidates) {
        if ($candidate -and (Test-Path -LiteralPath $candidate -PathType Leaf)) {
            return $candidate
        }
    }

    return $null
}

function Get-AppVersion {
    param([string]$CsprojFile, [string]$ModelFile)

    if (Test-Path -LiteralPath $CsprojFile -PathType Leaf) {
        [xml]$xml = Get-Content -LiteralPath $CsprojFile -Raw
        $versionNode = $xml.SelectSingleNode("/Project/PropertyGroup/Version")
        if ($versionNode -and -not [string]::IsNullOrWhiteSpace($versionNode.InnerText)) {
            return $versionNode.InnerText.Trim()
        }
    }

    if (Test-Path -LiteralPath $ModelFile -PathType Leaf) {
        $content = Get-Content -LiteralPath $ModelFile -Raw
        if ($content -match 'public\s+const\s+string\s+Version\s*=\s*"([^"]+)"') {
            return $Matches[1].Trim()
        }
    }

    return "3.3.0"
}

# 1. Locate Inno Setup Compiler (ISCC.exe)
$iscc = Find-Iscc
if (-not $iscc) {
    Write-Host "ERROR: Inno Setup 6 compiler (ISCC.exe) was not found." -ForegroundColor Red
    Write-Host "Install it using: winget install JRSoftware.InnoSetup" -ForegroundColor Yellow
    exit 1
}

# 2. Read current app version dynamically
$versionModelPath = Join-Path $repoRoot "src\G6ControlCenter\Models\HardwareCapabilityModel.cs"
$version = Get-AppVersion -CsprojFile $csprojPath -ModelFile $versionModelPath
Write-Host "Building G6 Control Center installer v$version ($Configuration, SelfContained=$($SelfContained.IsPresent))" -ForegroundColor Cyan
Write-Host "Using ISCC: $iscc"

# 3. Build solution and optionally run tests
Write-Host "`n[1/4] Building solution..." -ForegroundColor Cyan
dotnet build "$solutionPath" -c $Configuration
if ($LASTEXITCODE -ne 0) {
    Write-Error "dotnet build failed with exit code $LASTEXITCODE."
    exit $LASTEXITCODE
}

if (-not $SkipTests) {
    Write-Host "`n[2/4] Running tests..." -ForegroundColor Cyan
    dotnet test "$solutionPath" -c $Configuration --no-build --blame-hang-timeout 15s
    if ($LASTEXITCODE -ne 0) {
        Write-Error "dotnet test failed with exit code $LASTEXITCODE."
        exit $LASTEXITCODE
    }
}
else {
    Write-Host "`n[2/4] Skipping tests (-SkipTests specified)." -ForegroundColor Yellow
}

# 4. Clean publish\win-x64 and publish application
Write-Host "`n[3/4] Publishing win-x64 artifacts..." -ForegroundColor Cyan
if (Test-Path -LiteralPath $publishDir) {
    Remove-Item -LiteralPath $publishDir -Recurse -Force
}
New-Item -ItemType Directory -Path $publishDir -Force | Out-Null

$selfContainedValue = if ($SelfContained.IsPresent) { "true" } else { "false" }
dotnet publish "$csprojPath" -c $Configuration -r win-x64 "--self-contained:$selfContainedValue" -o "$publishDir"
if ($LASTEXITCODE -ne 0) {
    Write-Error "dotnet publish failed with exit code $LASTEXITCODE."
    exit $LASTEXITCODE
}

# 5. Compile Inno Setup installer
Write-Host "`n[4/4] Compiling Inno Setup installer..." -ForegroundColor Cyan
if (-not (Test-Path -LiteralPath $outputDir)) {
    New-Item -ItemType Directory -Path $outputDir -Force | Out-Null
}

& $iscc "/DAppVersion=$version" "/DPublishDir=$publishDir" "$issPath"
if ($LASTEXITCODE -ne 0) {
    Write-Error "ISCC.exe failed with exit code $LASTEXITCODE."
    exit $LASTEXITCODE
}

# 6. Print final installer metadata
$installerPath = Join-Path $outputDir "G6ControlCenter-Setup-$version.exe"
if (-not (Test-Path -LiteralPath $installerPath -PathType Leaf)) {
    Write-Error "Expected installer output was not found: $installerPath"
    exit 1
}

$fileInfo = Get-Item -LiteralPath $installerPath
$sizeMb = [Math]::Round($fileInfo.Length / 1MB, 2)
$sha256 = (Get-FileHash -LiteralPath $installerPath -Algorithm SHA256).Hash

Write-Host "`nInstaller created successfully!" -ForegroundColor Green
Write-Host "  Path   : $($fileInfo.FullName)"
Write-Host "  Size   : $sizeMb MB"
Write-Host "  SHA-256: $sha256"
