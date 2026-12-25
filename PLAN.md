# Godot editor MCP implementation plan

**Implemented** — See [README.md](README.md) for setup, tool usage and verification commands. The steps below record the design and acceptance criteria.

**First milestone** — An MCP client can inspect the selected nodes and unsaved scene tree in one explicitly chosen Godot project. The editor can restart without restarting the client. Editing follows as a separate, opt-in milestone.

## Architecture

```text
MCP client  <-- stdio -->  .NET 10 server  <-- authenticated loopback TCP -->  Godot 4.8 editor plugin
```

Use the [official C# MCP SDK](https://csharp.sdk.modelcontextprotocol.io/v2/concepts/getting-started.html) for protocol negotiation, tool schemas and cancellation. The client launches the built executable with `--project <absolute project directory>`. Reserve stdout for MCP, log to stderr and exit on stdin EOF.

Use a [GDScript EditorPlugin](https://docs.godotengine.org/en/4.8/tutorials/plugins/editor/making_plugins.html) for live editor access. This keeps MCP dependencies outside the game and works without adding a C# project to it. Mark the plugin and its helpers `@tool`. Scope v1 to trusted local projects on Windows.

## 0. Prepare the build

| Local check | Result and action |
|---|---|
| Godot | Verified `4.8.stable.mono.official.6b1d9928d`. Use the console executable below for tests. Allow a `GODOT_EXE` override. |
| Compiler | .NET SDK `10.0.101` and runtime `10.0.1` passed. No additional workload, Python or Node.js required. |
| Dependencies | Restored [ModelContextProtocol 2.5.0](https://www.nuget.org/packages/ModelContextProtocol/2.5.0) and [Microsoft.Extensions.Hosting 11.0.1](https://www.nuget.org/packages/Microsoft.Extensions.Hosting/11.0.1) in a temporary project. Pin both and commit NuGet lock files. First restore needs network access to NuGet. |
| Git | This checkout uses SHA-256. The installed SDK fails on Git's `objectformat` extension. Set `<EnableSourceControlManagerQueries>false</EnableSourceControlManagerQueries>` in repository `Directory.Build.props`. This tested workaround skips automatic Git metadata collection and leaves Git unchanged. |

```powershell
if (!$env:GODOT_EXE) {
    $env:GODOT_EXE = "$env:USERPROFILE\AppData\Local\Programs\Godot\Godot_v4.8-stable_mono_win64_console.exe"
}
& $env:GODOT_EXE --headless --version
dotnet --list-sdks
```

Create `src/GodotMcp/`, `addons/godot_mcp/`, `tests/GodotMcp.Tests/` and `tests/fixture/`. Stage the addon into a disposable fixture copy for each test. Verify a clean restore, build and test. Use `dotnet restore --locked-mode` after generating the lock files.

**Verification** — The [integration tests](tests/GodotMcp.Tests/EditorTests.cs) launch an SDK client, the server and real Godot editors against temporary projects. Set `GODOT_MCP_PACKAGES` to test the release archives.

## 1. Connect the editor

1. Enable the addon per project. In `_enter_tree()`, start [TCPServer](https://docs.godotengine.org/en/4.8/classes/class_tcpserver.html) with `listen(0, "127.0.0.1")`. Headless imports also load plugins, so require a test-only opt-in for headless sessions. Close sockets and remove the session file in `_exit_tree()`.
2. Publish the canonical project root, PID, port, protocol version and a fresh random token in a user-private file under `%USERPROFILE%\AppData\Local\GodotMcp\sessions`. This sandbox redirects `LOCALAPPDATA` per process. Support a shared `GODOT_MCP_SESSION_DIR` override for tests. Keep tokens out of logs, tool results and source control. Match only the configured project, ignore dead sessions and reject ambiguous matches. Authenticate before accepting commands.
3. Exchange newline-delimited UTF-8 JSON with string request IDs, a version, method and parameters. Limit frames to 1 MiB and calls to 5 seconds initially. Handle partial reads and writes without blocking. Dispatch bounded work on the editor main thread. Return structured tool errors on disconnect, timeout or version mismatch. Never replay a write automatically.

**Pass** — Tools list while Godot is closed. `godot_status` reports offline, connects to the selected editor, then reconnects after restart. Wrong tokens and other projects fail closed.

## 2. Ship read-only inspection

Use [EditorInterface](https://docs.godotengine.org/en/4.8/classes/class_editorinterface.html) to read the live edited scene. Return structured results with a short text summary.

| Tool | Result |
|---|---|
| `godot_status` | Connection, engine version, project name, active scene and write permission |
| `godot_scene_tree` | Scene ID and revision, root-relative paths and classes, bounded by depth and node count with a truncation flag |
| `godot_selection` | Selected paths in the active scene, including an empty selection |
| `godot_inspect_node` | Class, ownership and approved built-in properties for a relative node path |

Reject paths outside the edited root. Handle no open scene, missing nodes, Unicode, large trees and tab changes. Exclude arbitrary script evaluation, general file operations and game execution.

**Pass** — In the desktop editor, add and select an unsaved node. A real MCP client sees it immediately. Inspection leaves the scene file and undo history unchanged.

## 3. Add opt-in editing

Require both `--allow-writes` and a session toggle in Godot. Invalidate the revision on scene switches, edits, undo and redo. Recheck the scene ID and revision immediately before each mutation. Reject stale requests, scripted targets and nested scene internals.

- `godot_create_node` starts with Node, Node2D and Node3D. Set [owner after adding the child](https://docs.godotengine.org/en/4.8/tutorials/plugins/running_code_in_the_editor.html) so it persists.
- `godot_set_property` starts with typed position and visibility changes. Record each edit as one [EditorUndoRedoManager](https://docs.godotengine.org/en/4.8/classes/class_editorundoredomanager.html) action.
- `godot_save_scene` saves only the active scene at its existing project path after explicit confirmation. Saving includes the user's pending changes. Never autosave.

**Pass** — Create, move, undo, redo, explicitly save and reopen the fixture. Verify ownership and position. Disabled writes, stale requests and rejected paths leave state unchanged.

## 4. Package and verify

Publish a Windows x64 executable and an addon ZIP. Document plugin activation, client command and arguments, troubleshooting and removal. Run the SDK client against the published executable and a fresh headless fixture, then repeat the selection and undo checks in the GUI. Cover malformed frames, cancellation, lost replies, two open projects, plugin disable and editor restart.
