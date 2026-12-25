#requires -Version 7.0
param([string] $Server = 'godot')

# Exercise the registered server through Codex itself. No configuration overrides,
# model requests or direct connections to the Godot bridge are needed.
$ErrorActionPreference = 'Stop'
$start = [Diagnostics.ProcessStartInfo]::new((Get-Command codex -CommandType Application | Select-Object -First 1).Source)
$start.WorkingDirectory = Split-Path -Parent $PSScriptRoot
$start.ArgumentList.Add('app-server')
$start.ArgumentList.Add('--stdio')
$start.UseShellExecute = $false
$start.CreateNoWindow = $true
$start.RedirectStandardInput = $true
$start.RedirectStandardOutput = $true
$start.StandardInputEncoding = [Text.UTF8Encoding]::new($false)
$start.StandardOutputEncoding = [Text.Encoding]::UTF8

function Invoke-CodexRequest([string] $Method, [hashtable] $Parameters) {
    $id = [guid]::NewGuid().ToString('N')
    $request = @{ id = $id; method = $Method; params = $Parameters }
    $process.StandardInput.WriteLine(($request | ConvertTo-Json -Depth 10 -Compress))
    $timer = [Diagnostics.Stopwatch]::StartNew()
    while ($timer.Elapsed.TotalSeconds -lt 40) {
        $read = $process.StandardOutput.ReadLineAsync()
        if (!$read.Wait(40000 - [int]$timer.ElapsedMilliseconds)) { break }
        if ($null -eq $read.Result) { throw "Codex stopped during $Method." }
        $reply = $read.Result | ConvertFrom-Json -AsHashtable
        if ($reply.id -ne $id) { continue }
        if ($reply.error) { throw "$Method failed. $($reply.error.message)" }
        return $reply.result
    }
    throw "Codex timed out during $Method."
}

function Invoke-GodotRead([string] $Tool, [hashtable] $Arguments = @{}) {
    $reply = Invoke-CodexRequest 'mcpServer/tool/call' @{
        threadId = $threadId; server = $Server; tool = $Tool; arguments = $Arguments
    }
    if ($reply.isError) { throw "$Tool failed. $($reply.content[0].text)" }
    if (!$reply.structuredContent) { throw "Missing structured output from $Tool." }
    return $reply.structuredContent
}

$process = [Diagnostics.Process]::Start($start)
try {
    $null = Invoke-CodexRequest 'initialize' @{
        clientInfo = @{ name = 'godot_mcp_check'; version = '1.0.0' }
        capabilities = @{ experimentalApi = $true }
    }
    $process.StandardInput.WriteLine('{"method":"initialized"}')
    $thread = Invoke-CodexRequest 'thread/start' @{
        cwd = $start.WorkingDirectory; ephemeral = $true; sandbox = 'read-only'
    }
    $threadId = $thread.thread.id
    $catalog = Invoke-CodexRequest 'mcpServerStatus/list' @{
        threadId = $threadId; serverName = $Server; detail = 'toolsAndAuthOnly'
    }
    $entry = $catalog.data | Where-Object { $_.name -eq $Server } | Select-Object -First 1
    if (!$entry) { throw "Codex did not find the registered server '$Server'." }
    if ($entry.toolsError) { throw $entry.toolsError }
    $tools = @($entry.tools.Keys | Sort-Object)
    Write-Output "Codex discovered $($tools.Count) tools on $Server."
    Write-Output ($tools -join ', ')
    $status = Invoke-GodotRead 'godot_status'
    if (!$status.online) { throw 'Open the sample in Godot and enable the Godot MCP plugin.' }
    if ($status.project_name -ne 'Signal Bay' -or $status.active_scene -ne 'res://main.tscn') {
        throw "Expected Signal Bay / main.tscn. Got $($status.project_name) / $($status.active_scene)."
    }
    $tree = Invoke-GodotRead 'godot_scene_tree'
    $beacon = Invoke-GodotRead 'godot_inspect_node' @{ path = 'Beacon' }
    $selection = Invoke-GodotRead 'godot_selection'
    if ($tree.nodes[0].name -ne 'SignalBay' -or 'Beacon' -notin $tree.nodes.path -or
        $beacon.class -ne 'Node2D' -or $beacon.scene_id -ne $tree.scene_id) {
        throw 'Unexpected scene hierarchy or active scene changed during verification.'
    }
    Write-Output "Connected to $($status.project_name) in Godot $($status.engine_version). Writes enabled = $($status.writes_enabled)."
    Write-Output "$($status.active_scene) has $($tree.nodes.Count) reported nodes. Truncated = $($tree.truncated)."
    Write-Output "Beacon is a $($beacon.class) at [$($beacon.properties.position -join ', ')]."
    Write-Output "Selection contains $($selection.paths.Count) nodes."
} finally {
    $process.StandardInput.Close()
    if (!$process.WaitForExit(5000)) { $process.Kill($true) }
    $process.Dispose()
}
