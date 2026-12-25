@tool
extends RefCounted

const FIELDS := {
	"godot_status": [],
	"godot_scene_tree": ["max_depth", "max_nodes"],
	"godot_selection": [],
	"godot_inspect_node": ["path"],
	"godot_create_node": ["scene_id", "revision", "parent_path", "node_type", "name"],
	"godot_set_property": ["scene_id", "revision", "path", "property", "value"],
	"godot_save_scene": ["scene_id", "revision", "confirm"],
}

# Instance IDs can recur after an editor restart. Bind them to this plugin lifetime.
var _session := Crypto.new().generate_random_bytes(16).hex_encode()
var _revision := 0
var _undo: EditorUndoRedoManager
var _history: UndoRedo
var _tree := Engine.get_main_loop() as SceneTree
var _observed_root: Node


func _init(undo_manager: EditorUndoRedoManager) -> void:
	_undo = undo_manager
	_undo.history_changed.connect(_invalidate)
	_undo.version_changed.connect(_invalidate)
	_tree.node_added.connect(_on_structure_changed)
	_tree.node_removed.connect(_on_structure_changed)
	_tree.node_renamed.connect(_on_structure_changed)


func _invalidate() -> void:
	_revision += 1


func _on_structure_changed(node: Node) -> void:
	# Tool scripts may change the live tree without recording an undo action.
	# The editor's own UI shares this SceneTree, so ignore unrelated nodes.
	if is_instance_valid(_observed_root) and (node == _observed_root or _observed_root.is_ancestor_of(node)):
		_invalidate()


func scene_changed(_scene: Node = null) -> void:
	_observed_root = null
	if is_instance_valid(_history):
		_history.version_changed.disconnect(_invalidate)
	_history = null
	_invalidate()


func dispose() -> void:
	scene_changed()
	_tree.node_added.disconnect(_on_structure_changed)
	_tree.node_removed.disconnect(_on_structure_changed)
	_tree.node_renamed.disconnect(_on_structure_changed)
	_undo.history_changed.disconnect(_invalidate)
	_undo.version_changed.disconnect(_invalidate)


func _failure(code: String, message: String) -> Dictionary:
	return {"error": {"code": code, "message": message}}


func _scene_id(root: Node) -> String:
	# Save As can change the destination without switching tabs or replacing the root.
	return _session + "-" + str(root.get_instance_id()) + "-" + root.scene_file_path if root else ""


func _result(root: Node, data: Dictionary) -> Dictionary:
	data["scene_id"] = _scene_id(root)
	data["revision"] = str(_revision)
	return {"result": data}


func handle(method: String, params: Dictionary) -> Dictionary:
	if not FIELDS.has(method):
		return _failure("INVALID_ARGUMENT", "Unknown editor operation.")
	for key in params:
		if key not in FIELDS[method]:
			return _failure("INVALID_ARGUMENT", "Unexpected parameter.")

	var root := EditorInterface.get_edited_scene_root()
	_observed_root = root
	if root and not is_instance_valid(_history):
		# Direct calls to UndoRedo can bypass the manager's version_changed signal.
		_history = _undo.get_history_undo_redo(_undo.get_object_history_id(root))
		if _history:
			_history.version_changed.connect(_invalidate)
	if method == "godot_status":
		return _result(root, {
			"project_name": ProjectSettings.get_setting("application/config/name", ""),
			"engine_version": Engine.get_version_info()["string"],
			"active_scene": root.scene_file_path if root else "",
		})
	if not root:
		return _failure("NO_SCENE", "Open a scene in the editor first.")

	match method:
		"godot_scene_tree":
			return _scene_tree(root, params)
		"godot_selection":
			var paths := []
			for node in EditorInterface.get_selection().get_selected_nodes():
				if node == root or root.is_ancestor_of(node):
					paths.append(str(root.get_path_to(node)))
			return _result(root, {"paths": paths})
		"godot_inspect_node":
			return _node_operation(root, method, params)

	if (not params.get("scene_id") is String or not params.get("revision") is String
			or params.scene_id != _scene_id(root) or params.revision != str(_revision)):
		return _failure("STALE_SCENE", "Read the current scene tree before editing.")
	if method == "godot_save_scene":
		return _save(root, params)
	return _node_operation(root, method, params)


func _within(value: Variant, low: int, high: int) -> bool:
	# Godot's JSON parser represents numbers as floats.
	return (value is float or value is int) and value >= low and value <= high and value == floor(value)


func _scene_tree(root: Node, params: Dictionary) -> Dictionary:
	var depth: Variant = params.get("max_depth", 8)
	var count: Variant = params.get("max_nodes", 200)
	if not _within(depth, 0, 64) or not _within(count, 1, 1000):
		return _failure("INVALID_ARGUMENT", "Use max_depth 0–64 and max_nodes 1–1000.")
	# Reserve space for the envelope and bound long paths independently of node count.
	var data := {"nodes": [], "truncated": false, "remaining": 900 * 1024}
	_visit(root, root, int(depth), int(count), data)
	data.erase("remaining")
	return _result(root, data)


func _visit(root: Node, node: Node, depth: int, limit: int, data: Dictionary) -> void:
	var entry := {"path": str(root.get_path_to(node)), "name": str(node.name), "class": node.get_class()}
	data.remaining -= JSON.stringify(entry).to_utf8_buffer().size() + 1
	if data.remaining < 0:
		data.truncated = true
		return
	data.nodes.append(entry)
	for index in node.get_child_count():
		if depth == 0 or data.nodes.size() == limit or data.remaining < 0:
			data.truncated = true
			return
		_visit(root, node.get_child(index), depth - 1, limit, data)


func _valid_path(path: Variant) -> bool:
	if not path is String or path.is_empty() or path.length() > 4096:
		return false
	if path == ".":
		return true
	# Exclude absolute paths, traversal, unique-name lookups and resource subnames.
	for part in path.split("/"):
		if part.is_empty() or part in [".", ".."] or part.begins_with("%") or ":" in part or "\\" in part:
			return false
	return true


func _node_operation(root: Node, method: String, params: Dictionary) -> Dictionary:
	var path: Variant = params.get("parent_path" if method == "godot_create_node" else "path")
	if not _valid_path(path):
		return _failure("INVALID_PATH", "Use a node path relative to the scene root, or '.' for the root.")
	var node := root.get_node_or_null(NodePath(path))
	if node == null:
		return _failure("NODE_NOT_FOUND", "Node not found in the edited scene.")
	if node != root and not root.is_ancestor_of(node):
		return _failure("INVALID_PATH", "Node is outside the edited scene.")
	if method == "godot_inspect_node":
		return _inspect(root, node)
	if node.get_script() != null:
		return _failure("TARGET_RESTRICTED", "Cannot edit a scripted node.")
	var ancestor := node
	while ancestor != root:
		if ancestor.owner != root or not ancestor.scene_file_path.is_empty():
			return _failure("TARGET_RESTRICTED", "Edit only nodes owned directly by the active scene.")
		ancestor = ancestor.get_parent()
	if method == "godot_create_node":
		return _create(root, node, params)
	return _set_property(root, node, params)


func _inspect(root: Node, node: Node) -> Dictionary:
	var properties := {}
	if node is Node2D:
		properties["position"] = [node.position.x, node.position.y]
	elif node is Node3D:
		properties["position"] = [node.position.x, node.position.y, node.position.z]
	if node is CanvasItem or node is Node3D:
		properties["visible"] = node.visible
	return _result(root, {
		"path": str(root.get_path_to(node)),
		"name": str(node.name),
		"class": node.get_class(),
		"owner": str(root.get_path_to(node.owner)) if node.owner else null,
		"properties": properties,
	})


func _create(root: Node, parent: Node, params: Dictionary) -> Dictionary:
	var child_name: Variant = params.get("name")
	if (not child_name is String or child_name.is_empty() or child_name.length() > 255
			or child_name != child_name.strip_edges() or child_name != child_name.validate_node_name()
			or child_name != child_name.strip_escapes()):
		return _failure("INVALID_ARGUMENT", "Use a valid node name of 1–255 characters.")
	if parent.has_node(NodePath(child_name)):
		return _failure("INVALID_ARGUMENT", "A sibling already has this name.")
	var child: Node
	match params.get("node_type"):
		"Node": child = Node.new()
		"Node2D": child = Node2D.new()
		"Node3D": child = Node3D.new()
		_: return _failure("INVALID_ARGUMENT", "Use Node, Node2D or Node3D.")
	child.name = child_name
	_undo.create_action("MCP Create Node", UndoRedo.MERGE_DISABLE, root)
	_undo.add_do_method(parent, "add_child", child)
	_undo.add_do_method(child, "set_owner", root)
	_undo.add_do_reference(child)
	_undo.add_undo_method(parent, "remove_child", child)
	_undo.commit_action()
	return _result(root, {"path": str(root.get_path_to(child))})


func _set_property(root: Node, node: Node, params: Dictionary) -> Dictionary:
	var key: Variant = params.get("property")
	var value: Variant = params.get("value")
	if not key is String:
		return _failure("INVALID_ARGUMENT", "Expected a property name.")
	if key == "visible" and (node is CanvasItem or node is Node3D):
		if not value is bool:
			return _failure("INVALID_ARGUMENT", "Visibility requires a boolean.")
	elif key == "position" and (node is Node2D or node is Node3D):
		var dimensions := 2 if node is Node2D else 3
		if not value is Array or value.size() != dimensions:
			return _failure("INVALID_ARGUMENT", "Position requires %d coordinates." % dimensions)
		for component in value:
			if not (component is int or component is float) or not is_finite(component):
				return _failure("INVALID_ARGUMENT", "Coordinates must be finite numbers.")
		if dimensions == 2:
			value = Vector2(value[0], value[1])
		else:
			value = Vector3(value[0], value[1], value[2])
		if not value.is_finite():
			return _failure("INVALID_ARGUMENT", "Coordinates are out of range.")
	else:
		return _failure("INVALID_ARGUMENT", "Unsupported property for this node.")
	_undo.create_action("MCP Set " + key, UndoRedo.MERGE_DISABLE, root)
	_undo.add_do_property(node, key, value)
	_undo.add_undo_property(node, key, node.get(key))
	_undo.commit_action()
	return _inspect(root, node)


func _save(root: Node, params: Dictionary) -> Dictionary:
	if not params.get("confirm") is bool or not params.confirm:
		return _failure("CONFIRMATION_REQUIRED", "Confirm saving all pending edits to this scene.")
	var path := root.scene_file_path
	if (not path.begins_with("res://") or path != path.simplify_path()
			or path.get_extension().to_lower() not in ["tscn", "scn"] or not FileAccess.file_exists(path)):
		return _failure("TARGET_RESTRICTED", "Save the scene once in the project using the editor.")
	if DisplayServer.get_name() == "headless":
		# The dummy renderer has no viewport texture for the default save thumbnail.
		EditorInterface.save_scene_as(path, false)
	else:
		var error := EditorInterface.save_scene()
		if error != OK:
			return _failure("SAVE_FAILED", error_string(error))
	if path in EditorInterface.get_unsaved_scenes():
		return _failure("SAVE_FAILED", "The editor still reports unsaved changes.")
	return _result(root, {"path": path})
