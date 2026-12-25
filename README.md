# Godot editor MCP

Inspect a running Godot 4.8 editor from a local MCP client on Windows x64. The server sees unsaved edits and the editor selection. Editing is off by default.

## Signal Bay sample in Codex

The [sample project](sample/project.godot) opens a lighthouse scene with 74 editable nodes. The plugin is enabled in the project settings. Open [main.tscn](sample/main.tscn) in the editor and keep the editor running.

On a **fresh checkout**, build the packages as described below, then install the packaged addon into the sample. This local copy is ignored by Git. Register the server once from the repository root using a free server name.

```powershell
Expand-Archive -LiteralPath ./artifacts/godot_mcp.zip -DestinationPath ./sample
codex mcp add godot -- (Resolve-Path ./artifacts/server/GodotMcp.exe).Path --project (Resolve-Path ./sample).Path
```

In a new Codex chat, try “Use Godot MCP to inspect Beacon and tell me its position.” The original Beacon is a Node2D at `[280, 164]`. Select a different node in the Scene dock and ask Codex which node is selected.

Run `./scripts/verify-codex.ps1` from PowerShell 7 to repeat the checks. It starts an ephemeral Codex app-server thread and calls the four read tools on the registered `godot` server. Use `-Server <name>` for another registration. To disconnect the sample, run `codex mcp remove godot`.

## Connect a project

1. Extract **godot_mcp.zip** into the directory containing `project.godot`. Verify that `addons/godot_mcp/plugin.cfg` exists. Enable **Godot MCP** in **Project → Project Settings → Plugins**. Open a scene.
2. Extract **GodotMcp-win-x64.zip** outside the game project. Keep the executable and DLLs together. The server requires the .NET 10 x64 runtime. From this checkout you can use `artifacts/server/GodotMcp.exe` directly.
3. Add a **stdio** server to your MCP client. Supply the executable as the command and pass `--project` and the absolute project directory as separate arguments. For clients using JSON, adjust both paths in this example.

```json
{
  "mcpServers": {
    "godot": {
      "command": "C:/Tools/GodotMcp/GodotMcp.exe",
      "args": ["--project", "C:/Games/My Project"]
    }
  }
}
```

4. Call `godot_status`. Expect `online: true` and the open scene path. Select a node in Godot and call `godot_selection`. The client can stay connected while Godot restarts.

## Tools

| Tool | Inputs and behavior |
| --- | --- |
| `godot_status` | Reports connectivity, editor version, project, active scene and both write switches. Works offline. |
| `godot_scene_tree` | Live paths and classes, scene ID and revision. Optional `max_depth` 0–64 and `max_nodes` 1–1000 default to 8 and 200. Check `truncated`. |
| `godot_selection` | Returns selected paths relative to the scene root. |
| `godot_inspect_node` | Supply `path`, such as `.` for the root or `Player/Sprite`. Returns owner, class and supported properties. |
| `godot_create_node` | Supply `parent_path`, `name` and `node_type` of Node, Node2D or Node3D. |
| `godot_set_property` | Supply `path`, `property` and `value`. Use a boolean for `visible`, or a 2D or 3D numeric array for `position`. |
| `godot_save_scene` | Supply `confirm: true` only with user approval. Saves **all pending changes** to the active scene's existing project path. |

### Enable edits

Append `--allow-writes` to the server arguments and restart the MCP server. Turn on **MCP writes** in the Godot toolbar for this session. Both switches are required. The toggle resets when the plugin or editor restarts.

For each write, include the exact string values of `scene_id` and `revision` from the last scene read or successful edit. Refresh with `godot_scene_tree` after switching tabs, undoing or editing. Creation and property edits enter Godot's undo history. They remain unsaved until someone saves. Scripted targets and nested scene internals are excluded.

The save confirmation is a tool argument. Configure client approval for saves if the client can act autonomously. A timeout or disconnect can leave a write's outcome unknown. Inspect the scene before trying again.

## Local access

Use only with trusted projects and clients. The plugin binds an ephemeral port on `127.0.0.1` and publishes a per-session token under `%USERPROFILE%\AppData\Local\GodotMcp\sessions`. Keep that directory private. Anyone running as your Windows user can potentially read it. Both processes can use `GODOT_MCP_SESSION_DIR` to select the same private absolute directory outside source control.

- **Offline** — Check the project path, plugin state and shared session directory. The server never starts or chooses another editor.
- **Ambiguous session** — Close duplicate editor instances of the same project.
- **Version mismatch** — Update the server and addon together.
- **Removal** — Disable the plugin, remove the client's server entry and delete the extracted addon and server directories.

## Build and verify

Use PowerShell 7+, .NET SDK 10 and Godot 4.8. The first restore needs NuGet access. The tests default to the Godot 4.8 Mono console executable under `%USERPROFILE%\AppData\Local\Programs\Godot`. Set `GODOT_EXE` to override it.

```powershell
dotnet restore GodotMcp.slnx -m:1 --locked-mode
dotnet build GodotMcp.slnx -m:1 --no-restore
./scripts/package.ps1 -NoRestore
$env:GODOT_MCP_PACKAGES = (Resolve-Path ./artifacts).Path
dotnet test GodotMcp.slnx -m:1 --no-build

# Repeat live selection, edits, undo, redo, save and restart in the desktop editor.
$env:GODOT_MCP_TEST_GUI = '1'
dotnet test GodotMcp.slnx -m:1 --no-build --filter FullyQualifiedName~PublishedTools
Remove-Item Env:GODOT_MCP_TEST_GUI, Env:GODOT_MCP_PACKAGES
```

Without `GODOT_MCP_PACKAGES`, tests use the local build and addon sources. Use `--filter Category!=Editor` for transport tests alone. The integration harness stages disposable projects in `.scratch/` and launches the SDK client over stdio. Only the harness enables headless sessions with `GODOT_MCP_TEST_HEADLESS=1`. Standard imports do not start a listener. Headless saves skip preview thumbnails.
