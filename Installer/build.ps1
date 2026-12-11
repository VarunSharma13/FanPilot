# Builds FanPilot and packs it into its installer.
# Leaves exactly one file behind: Release\FanPilot Setup <version>.exe
# (the app itself is never left loose in the project folder; it only exists where Setup installs it).
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
$env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'

[xml]$proj = Get-Content (Join-Path $root 'FanPilot.csproj')
$version = ($proj.Project.PropertyGroup | Where-Object { $_.Version } | Select-Object -First 1).Version
Write-Host "Building FanPilot $version"

$work = Join-Path $root '.build'
$appDir = Join-Path $work 'app'
$release = Join-Path $root 'Release'

function Remove-BuildLeftovers {
    # temporary build folders, plus the old output folders from earlier versions of this script
    foreach ($name in '.build', 'bin', 'obj', 'publish', 'dist', 'publish.log') {
        Remove-Item -Recurse -Force (Join-Path $root $name) -ErrorAction SilentlyContinue
    }
}

Push-Location $root
try {
    Remove-BuildLeftovers
    dotnet publish -c Release -o $appDir -nologo -v q
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }

    $iscc = @("$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe", "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe", "$env:ProgramFiles\Inno Setup 6\ISCC.exe") |
        Where-Object { Test-Path $_ } | Select-Object -First 1
    if (-not $iscc) { throw "Inno Setup 6 not found" }

    # only the newest setup is kept, so there's never a question of which one to run
    New-Item -ItemType Directory -Force $release | Out-Null
    Get-ChildItem $release -Filter 'FanPilot Setup *.exe' | Remove-Item -Force

    & $iscc /Q "/DAppVersion=$version" "/DAppBuildDir=$appDir" (Join-Path $PSScriptRoot 'FanPilot.iss')
    if ($LASTEXITCODE -ne 0) { throw "Inno Setup failed" }
}
finally {
    Remove-BuildLeftovers
    Pop-Location
}

$setup = Get-Item (Join-Path $release "FanPilot Setup $version.exe")
Write-Host "Done: $($setup.FullName)  ($([math]::Round($setup.Length / 1MB, 1)) MB)"
