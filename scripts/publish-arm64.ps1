param(
    [string]$Configuration = "Release",
    [string]$Runtime = "linux-arm64",
    [switch]$SelfContained = $true,
    [string]$OutputDir = "$PSScriptRoot\..\publish\$Runtime"
)

$ErrorActionPreference = "Stop"

$repoRoot = Resolve-Path (Join-Path $PSScriptRoot "..")
$cliProject = Join-Path $repoRoot "src\MacroStack.Cli\MacroStack.Cli.csproj"
$versionFile = Join-Path $repoRoot "version.txt"

# Bump the build number (4th segment) in version.txt before each publish.
$current = (Get-Content $versionFile -Raw).Trim()
if ($current -notmatch '^\d+\.\d+\.\d+\.\d+$') {
    throw "version.txt does not match MAJOR.MINOR.PATCH.BUILD: '$current'"
}
$parts = $current.Split('.')
$parts[3] = ([int]$parts[3] + 1).ToString()
$newVersion = ($parts -join '.')
Set-Content -Path $versionFile -Value $newVersion -NoNewline -Encoding utf8
Write-Host "Bumped version: $current -> $newVersion"

# Pick up the current commit SHA so MSBuild can stamp it into the informational version.
$commit = (& git -C $repoRoot rev-parse HEAD).Trim()
if ($LASTEXITCODE -ne 0 -or [string]::IsNullOrWhiteSpace($commit)) {
    $commit = "unknown"
}

$scFlag = if ($SelfContained) { "--self-contained" } else { "--no-self-contained" }

Write-Host "Publishing MacroStack.Cli for $Runtime ($Configuration, SelfContained=$SelfContained, Version=$newVersion, Commit=$commit)..."
dotnet publish $cliProject `
    -c $Configuration `
    -r $Runtime `
    $scFlag `
    -p:PublishSingleFile=false `
    -p:Version=$newVersion `
    -p:SourceRevisionId=$commit `
    -o $OutputDir

$runnerSh = @"
#!/usr/bin/env bash
set -euo pipefail
SCRIPT_DIR="`$(cd "`$(dirname "`${BASH_SOURCE[0]}")" && pwd)"
# Cap .NET GC heap at ~272 MB to leave headroom for OS + libgphoto2 on 512 MB Pi Zero 2W
export DOTNET_GCHeapHardLimit=0x11000000
exec "`$SCRIPT_DIR/MacroStack.Cli" "`$@"
"@

Set-Content -Path (Join-Path $OutputDir "macrostack.sh") -Value $runnerSh -NoNewline
Write-Host "Published to $OutputDir"

# Commit and push the version bump so git history tracks what was built.
& git -C $repoRoot add version.txt
if ($LASTEXITCODE -ne 0) { throw "git add version.txt failed" }
& git -C $repoRoot commit -m "Bump build to $newVersion"
if ($LASTEXITCODE -ne 0) { throw "git commit of version bump failed" }
& git -C $repoRoot push
if ($LASTEXITCODE -ne 0) { throw "git push of version bump failed" }
Write-Host "Committed and pushed version bump $newVersion"

Write-Host "Copy folder to Pi Zero 2W and run: chmod +x MacroStack.Cli macrostack.sh && ./macrostack.sh detect"
