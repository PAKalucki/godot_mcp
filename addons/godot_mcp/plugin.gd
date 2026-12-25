@tool
extends EditorPlugin

const Bridge = preload("bridge.gd")
const SceneTools = preload("scene_tools.gd")
const READS := ["godot_status", "godot_scene_tree", "godot_selection", "godot_inspect_node"]
const WRITES := ["godot_create_node", "godot_set_property", "godot_save_scene"]

var _bridge: Bridge
var _tools: SceneTools
var _toggle: CheckButton


func _enter_tree() -> void:
	# Imports also load editor plugins. Only the integration fixture needs headless access.
	if DisplayServer.get_name() == "headless" and OS.get_environment("GODOT_MCP_TEST_HEADLESS") != "1":
		return

	_bridge = Bridge.new()
	var err := _bridge.start()
	if err != OK:
		push_error("Godot MCP could not start the local bridge (%s)." % error_string(err))
		_bridge = null
		return

	_tools = SceneTools.new(get_undo_redo())
	scene_changed.connect(_on_scene_changed)
	_toggle = CheckButton.new()
	_toggle.text = "MCP writes"
	_toggle.tooltip_text = "Allow the local MCP server to edit and save this project's active scene until disabled or restarted."
	add_control_to_container(CONTAINER_TOOLBAR, _toggle)
	add_to_group("godot_mcp_plugin")
	set_process(true)


func _exit_tree() -> void:
	set_process(false)
	if _bridge == null:
		return
	remove_from_group("godot_mcp_plugin")
	_bridge.stop()
	_bridge = null
	scene_changed.disconnect(_on_scene_changed)
	_tools.dispose()
	_tools = null
	remove_control_from_container(CONTAINER_TOOLBAR, _toggle)
	_toggle.queue_free()
	_toggle = null


func _on_scene_changed(_root: Node) -> void:
	_tools.scene_changed()


func _process(_delta: float) -> void:
	# Godot auto-enables processing after _enter_tree(), including skipped imports.
	if _bridge == null:
		set_process(false)
		return
	_bridge.poll(_handle)


func set_writes_enabled(enabled: bool) -> void:
	_toggle.button_pressed = enabled


func _handle(method: String, params: Dictionary) -> Dictionary:
	if method in WRITES:
		if not _toggle.button_pressed:
			return Bridge.failure("WRITES_DISABLED", "Enable MCP writes in the Godot toolbar.")
	elif method not in READS:
		return Bridge.failure("UNKNOWN_METHOD", "Unknown Godot tool.")

	var reply := _tools.handle(method, params)
	if method == "godot_status" and reply.has("result"):
		reply.result.writes_enabled = _toggle.button_pressed
	return reply
