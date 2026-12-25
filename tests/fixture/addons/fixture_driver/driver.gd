@tool
extends EditorPlugin

# Test-only. The runner supplies a private directory outside the copied project.
const MAIN := "res://main.tscn"
const SECOND := "res://second.tscn"
var _directory: String


func _enter_tree() -> void:
	_directory = OS.get_environment("GODOT_MCP_FIXTURE_DIR").replace("\\", "/")
	set_process(_directory.is_absolute_path() and DirAccess.dir_exists_absolute(_directory))


func _process(_delta: float) -> void:
	var request := _directory.path_join("request.json")
	if not FileAccess.file_exists(request) or EditorInterface.get_resource_filesystem().is_scanning():
		return

	var data := FileAccess.get_file_as_string(request)
	# On Windows a freshly renamed file may still be locked by its writer.
	if data.is_empty() or DirAccess.remove_absolute(request) != OK:
		return
	set_process(false)
	var parsed = JSON.parse_string(data.trim_prefix("\uFEFF"))
	var command: String = parsed.get("command", "") if parsed is Dictionary else ""
	var message := await _execute(command)
	var response := {"ok": message.is_empty(), "message": message, "display": DisplayServer.get_name()}
	var temp := _directory.path_join("response.tmp")
	var output := FileAccess.open(temp, FileAccess.WRITE)
	output.store_string(JSON.stringify(response))
	output.close()
	if DirAccess.rename_absolute(temp, _directory.path_join("response.json")) != OK:
		push_error("Fixture could not deliver response")
	if command == "quit":
		get_tree().quit()
	else:
		set_process(true)


func _execute(command: String) -> String:
	var root := EditorInterface.get_edited_scene_root()
	var selection := EditorInterface.get_selection()
	match command:
		"ready", "main", "switch":
			var path := SECOND if command == "switch" else MAIN
			if not root or root.scene_file_path != path:
				EditorInterface.open_scene_from_path(path)
			await get_tree().process_frame
			root = EditorInterface.get_edited_scene_root()
			if not root or root.scene_file_path != path:
				return "Failed to activate " + path
		"close_scene":
			# Discard every tab so the test can exercise the no-scene case.
			for path in EditorInterface.get_open_scenes():
				if EditorInterface.close_scene() != OK:
					return "Could not close the active scene"
				await get_tree().process_frame
			if EditorInterface.get_edited_scene_root():
				return "Scene still open"
		"select":
			if not root:
				return "No scene to select in"
			var node := root.get_node_or_null("Unsaved")
			if not node:
				node = Node2D.new()
				node.name = "Unsaved"
				root.add_child(node)
				node.owner = root
				EditorInterface.mark_scene_as_unsaved()
			selection.clear()
			selection.add_node(node)
		"clear_selection":
			selection.clear()
		"populate":
			# Ensure the full tree spans several 64 KiB transport chunks.
			for index in 1050:
				var child := Node.new()
				child.name = "Bulk_%04d_abcdefghijklmnopqrstuvwxyz" % index
				root.add_child(child)
				child.owner = root
			EditorInterface.mark_scene_as_unsaved()
		"enable_writes", "disable_writes":
			var plugin := get_tree().get_first_node_in_group("godot_mcp_plugin")
			if not plugin:
				return "MCP plugin is disabled"
			plugin.set_writes_enabled(command == "enable_writes")
		"undo", "redo":
			if not root:
				return "No scene history"
			var manager := get_undo_redo()
			var history := manager.get_history_undo_redo(manager.get_object_history_id(root))
			# Send the default Windows shortcut to this editor viewport so the
			# manager receives the same notifications as an interactive edit.
			var before := history.get_version()
			var event := InputEventKey.new()
			event.keycode = KEY_Z
			event.ctrl_pressed = true
			event.shift_pressed = command == "redo"
			event.pressed = true
			get_viewport().push_input(event)
			event = event.duplicate()
			event.pressed = false
			get_viewport().push_input(event)
			await get_tree().process_frame
			if history.get_version() == before:
				return "Scene history did not change on " + command
		"enable_plugin", "disable_plugin":
			var enabled := command == "enable_plugin"
			EditorInterface.set_plugin_enabled("godot_mcp", enabled)
			await get_tree().process_frame
			if EditorInterface.is_plugin_enabled("godot_mcp") != enabled:
				return "Plugin state unchanged"
		"quit":
			return ""
		_:
			return "Unknown fixture command"
	return ""
