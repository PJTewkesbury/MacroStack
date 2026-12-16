param(
    [string]$Configuration = "Release",
    [string]$Runtime = "linux-arm64",
    [switch]$SelfContained = $true,
    [string]$OutputDir = "$PSScriptRoot\..\publish\$Runtime"
)

$ErrorActionPreference = "Stop"

$cliProject = Join-Path $PSScriptRoot "..\src\MacroStack.Cli\MacroStack.Cli.csproj"

$scFlag = if ($SelfContained) { "--self-contained" } else { "--no-self-contained" }

Write-Host "Publishing MacroStack.Cli for $Runtime ($Configuration, SelfContained=$SelfContained)..."
dotnet publish $cliProject `
    -c $Configuration `
    -r $Runtime `
    $scFlag `
    -p:PublishSingleFile=false `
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
Write-Host "Copy folder to Pi Zero 2W and run: chmod +x MacroStack.Cli macrostack.sh && ./macrostack.sh detect"
