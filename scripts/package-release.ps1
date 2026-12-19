param(
    [Parameter(Mandatory = $true, Position = 0)]
    [string]$Version,
    [string]$Configuration = "Release"
)

$ErrorActionPreference = "Stop"
$desktop = Split-Path -Parent $PSScriptRoot
$project = Join-Path $desktop "PiDesk.csproj"

$normalized = $Version.Trim()
if ($normalized.StartsWith("v") -or $normalized.StartsWith("V")) {
    $normalized = $normalized.Substring(1)
}
if (-not $normalized -or $normalized -notmatch '^[0-9]+\.[0-9]+\.[0-9]+([-.][0-9A-Za-z.-]+)?$') {
    throw "Invalid version '$Version'. Expected a semantic version such as 1.2.0."
}

$dist = Join-Path $desktop "dist"
$zipName = "PiDesk-v$normalized-win-x64.zip"
$zipPath = Join-Path $dist $zipName
$checksumPath = "$zipPath.sha256"
$stageRoot = Join-Path $desktop "obj\release\$([Guid]::NewGuid().ToString('N'))"
$stageApp = Join-Path $stageRoot "PiDesk"
$tempZip = Join-Path $dist ".$zipName.$([Guid]::NewGuid().ToString("N")).tmp"

try {
    if (-not (Test-Path -LiteralPath $project -PathType Leaf)) {
        throw "Cannot find $project"
    }
    Set-Location -LiteralPath $desktop
    [Environment]::CurrentDirectory = $desktop

    New-Item -ItemType Directory -Path $stageApp -Force | Out-Null
    New-Item -ItemType Directory -Path $dist -Force | Out-Null

    $dotnet = (Get-Command dotnet.exe -CommandType Application).Source
    & $dotnet publish $project -c $Configuration -o $stageApp --nologo "-p:Version=$normalized" -p:DebugType=None -p:DebugSymbols=false
    if ($LASTEXITCODE -ne 0) {
        throw "dotnet publish failed with exit code $LASTEXITCODE"
    }

    Get-ChildItem -LiteralPath $stageApp -Recurse -File -Filter "*.pdb" | Remove-Item -Force
    foreach ($name in @("README.md", "LICENSE")) {
        $source = Join-Path $desktop $name
        if (-not (Test-Path -LiteralPath $source -PathType Leaf)) {
            throw "Cannot find $name"
        }
        Copy-Item -LiteralPath $source -Destination (Join-Path $stageApp $name) -Force
    }

    $required = @(
        "PiDesk.exe",
        "README.md",
        "LICENSE",
        "broker.sha256",
        "terminal\broker.mjs",
        "terminal\terminal-worker.mjs",
        "terminal\recovery.mjs",
        "core\history.mjs",
        "pidesk-core.mjs",
        "pidesk-mcp.mjs",
        "pidesk-ctl.mjs",
        "web\input.js",
        "web\links.js",
        "web\terminal.js",
        "web\terminal.css",
        "terminal\node_modules\node-pty\prebuilds\win32-x64\conpty\conpty.dll",
        "terminal\node_modules\node-pty\lib\worker\conoutSocketWorker.js",
        "web\terminal.html"
    )
    foreach ($item in $required) {
        if (-not (Test-Path -LiteralPath (Join-Path $stageApp $item) -PathType Leaf)) {
            throw "Published package is missing $item"
        }
    }
    $pdb = @(Get-ChildItem -LiteralPath $stageApp -Recurse -File -Filter "*.pdb")
    if ($pdb.Count -gt 0) {
        throw "Published package still contains PDB files"
    }

    $entries = @(Get-ChildItem -LiteralPath $stageApp -Force -Name)
    [IO.File]::WriteAllLines((Join-Path $stageApp "pidesk-files.txt"), [string[]]$entries, (New-Object System.Text.UTF8Encoding($false)))
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    if (Test-Path -LiteralPath $tempZip) {
        Remove-Item -LiteralPath $tempZip -Force
    }
    [System.IO.Compression.ZipFile]::CreateFromDirectory(
        $stageApp,
        $tempZip,
        [System.IO.Compression.CompressionLevel]::Optimal,
        $true
    )
    if (-not (Test-Path -LiteralPath $tempZip -PathType Leaf)) {
        throw "Failed to create archive $tempZip"
    }
    Move-Item -LiteralPath $tempZip -Destination $zipPath -Force

    $hash = (Get-FileHash -LiteralPath $zipPath -Algorithm SHA256).Hash.ToLowerInvariant()
    [IO.File]::WriteAllText($checksumPath, "$hash  $zipName`n", (New-Object System.Text.UTF8Encoding($false)))
    Write-Host "Created $zipPath"
    Write-Host "SHA256 $hash"
} finally {
    if (Test-Path -LiteralPath $tempZip) {
        Remove-Item -LiteralPath $tempZip -Force -ErrorAction SilentlyContinue
    }
    if (Test-Path -LiteralPath $stageRoot) {
        Remove-Item -LiteralPath $stageRoot -Recurse -Force -ErrorAction SilentlyContinue
    }
}
