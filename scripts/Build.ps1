param(
    [string] $Dotnet = 'dotnet',
    [ValidatePattern('^\d{17,20}$')][string] $DiscordApplicationId,
    [string] $OutputDirectory
)

$ErrorActionPreference = 'Stop'
$project = Split-Path $PSScriptRoot
$dist = if ($OutputDirectory) { [IO.Path]::GetFullPath($OutputDirectory) } else { Join-Path $project 'dist' }
$staging = Join-Path $dist 'win-x64'
$zip = Join-Path $dist 'VelvetCast-win-x64.zip'

$publishArgs = @('publish', (Join-Path $project 'src/VelvetCast.csproj'), '-c', 'Release', '-r', 'win-x64',
    '--self-contained', 'true', '-p:PublishSingleFile=true', '-p:DebugType=None', '-o', $staging)
if ($DiscordApplicationId) { $publishArgs += "-p:VelvetCastDiscordApplicationId=$DiscordApplicationId" }
& $Dotnet @publishArgs
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed with exit code $LASTEXITCODE" }

Copy-Item -LiteralPath (Join-Path $project 'browser') -Destination $staging -Recurse -Force
foreach ($file in 'README.md', 'LICENSE', 'THIRD-PARTY-NOTICES.md') {
    Copy-Item -LiteralPath (Join-Path $project $file) -Destination $staging -Force
}
Copy-Item -LiteralPath (Join-Path $project 'assets/lucide/LICENSE') -Destination (Join-Path $staging 'LICENSE-Lucide.txt')

Compress-Archive -Path (Join-Path $staging '*') -DestinationPath $zip -CompressionLevel Optimal -Force
$hash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash.ToLowerInvariant()
Set-Content -LiteralPath "$zip.sha256" -Encoding Ascii -Value "$hash  VelvetCast-win-x64.zip"
Write-Output $zip
