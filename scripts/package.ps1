#requires -Version 7.0
param([switch] $NoRestore)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$artifacts = Join-Path $root 'artifacts'
$project = Join-Path $root 'src/GodotMcp/GodotMcp.csproj'

# Use a fresh publish directory so unrelated files in artifacts/server never
# enter the distribution. Replace only the named archives and published files.
$stage = New-Item -ItemType Directory -Path (Join-Path $artifacts ([guid]::NewGuid().ToString('N')))
Push-Location -LiteralPath $root
try {
    if (!$NoRestore) {
        dotnet restore $project --locked-mode
        if ($LASTEXITCODE) { throw 'Locked restore failed' }
    }

    $publish = Join-Path $stage.FullName 'server'
    dotnet publish $project -c Release --no-restore -m:1 --disable-build-servers -o $publish
    if ($LASTEXITCODE) { throw 'Server publish failed' }

    $serverZip = Join-Path $stage.FullName 'GodotMcp-win-x64.zip'
    [IO.Compression.ZipFile]::CreateFromDirectory($publish, $serverZip)
    $addonZip = Join-Path $stage.FullName 'godot_mcp.zip'
    $archive = [IO.Compression.ZipFile]::Open($addonZip, 'Create')
    try {
        foreach ($file in 'plugin.cfg', 'plugin.gd', 'bridge.gd', 'scene_tools.gd') {
            $entry = "addons/godot_mcp/$file"
            [void][IO.Compression.ZipFileExtensions]::CreateEntryFromFile($archive, (Join-Path $root $entry), $entry)
        }
    } finally {
        $archive.Dispose()
    }

    [IO.Compression.ZipFile]::ExtractToDirectory($serverZip, (Join-Path $artifacts 'server'), $true)
    Copy-Item -LiteralPath $serverZip, $addonZip -Destination $artifacts -Force
    Write-Output "Published server and both packages in $artifacts"
} finally {
    Pop-Location
    if ($stage.Parent.FullName -eq $artifacts -and $stage.Name -match '^[0-9a-f]{32}$') {
        Remove-Item -LiteralPath $stage.FullName -Recurse -Force
    }
}
