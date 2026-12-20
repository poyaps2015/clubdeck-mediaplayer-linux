$ErrorActionPreference = 'Stop'

function Invoke-DotNet {
    param([Parameter(Mandatory = $true)][string[]]$Arguments)
    Write-Host "`n> dotnet $($Arguments -join ' ')" -ForegroundColor Cyan
    & dotnet @Arguments
    if ($LASTEXITCODE -ne 0) {
        throw "Command failed with exit code $LASTEXITCODE: dotnet $($Arguments -join ' ')"
    }
}

try {
    if (-not $IsWindows -and $env:OS -ne 'Windows_NT') {
        throw 'This is a Windows WPF application. Run this script on Windows 10/11, not Linux or macOS.'
    }

    $project = Join-Path $PSScriptRoot 'src\ClubdeckMediaPlayer\ClubdeckMediaPlayer.csproj'
    $miniAppIndex = Join-Path $PSScriptRoot 'src\ClubdeckMediaPlayer\MiniApp\index.html'
    $ytDlp = Join-Path $PSScriptRoot 'src\ClubdeckMediaPlayer\yt-dlp.exe'
    $publishDir = Join-Path $PSScriptRoot 'release\win-x64'
    $zipPath = Join-Path $PSScriptRoot 'ClubdeckMediaPlayer-win-x64.zip'

    if (-not (Test-Path $project)) { throw "Project file not found: $project" }
    if (-not (Test-Path $miniAppIndex)) { throw "Mini App entry file not found: $miniAppIndex" }
    if (-not (Test-Path $ytDlp)) { throw "yt-dlp.exe not found: $ytDlp" }
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        throw 'The .NET SDK is not installed. Install the .NET 8 SDK from https://dotnet.microsoft.com/download/dotnet/8.0 and run this script again.'
    }

    $sdkList = (& dotnet --list-sdks 2>&1 | Out-String)
    if ($LASTEXITCODE -ne 0 -or $sdkList -notmatch '(?m)^8\.') {
        throw ".NET 8 SDK was not found. Installed SDKs:`n$sdkList`nInstall the .NET 8 SDK and retry."
    }

    Write-Host 'Clubdeck Media Player 8.3 + Always-On Ping Monitor 0.8.15 - Windows x64 build' -ForegroundColor Green
    Write-Host 'Target: Windows 10/11 x64, .NET 8 self-contained publish' -ForegroundColor Gray

    if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
    if (Test-Path $zipPath) { Remove-Item $zipPath -Force }

    Invoke-DotNet @('restore', $project, '-r', 'win-x64')
    Invoke-DotNet @('build', $project, '-c', 'Release', '-r', 'win-x64', '--no-restore', '-p:SelfContained=true')
    Invoke-DotNet @('publish', $project, '-c', 'Release', '-r', 'win-x64', '--self-contained', 'true', '--no-restore', '--no-build', '-o', $publishDir)

    $requiredFiles = @(
        (Join-Path $publishDir 'ClubdeckMediaPlayer.exe'),
        (Join-Path $publishDir 'MiniApp\index.html'),
        (Join-Path $publishDir 'yt-dlp.exe')
    )
    $missing = @($requiredFiles | Where-Object { -not (Test-Path $_) })
    if ($missing.Count -gt 0) {
        throw "Publish output is incomplete. Missing files:`n$($missing -join "`n")"
    }

    Compress-Archive -Path (Join-Path $publishDir '*') -DestinationPath $zipPath -Force

    Write-Host "`nBUILD AND PACKAGE CHECKS PASSED" -ForegroundColor Green
    Write-Host "Executable: $(Join-Path $publishDir 'ClubdeckMediaPlayer.exe')" -ForegroundColor Green
    Write-Host "Release ZIP: $zipPath" -ForegroundColor Green
    Write-Host 'Note: this verifies compilation and required publish files. Launch the app on the target PC and test audio/Voicemeeter/Telegram behavior separately.' -ForegroundColor Yellow
}
catch {
    Write-Host "`nBUILD FAILED: $($_.Exception.Message)" -ForegroundColor Red
    exit 1
}
