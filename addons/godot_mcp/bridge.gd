@tool
extends RefCounted

# Each connection carries one request and one response. Only complete frames reach the editor.
const VERSION := 1
const MAX_BYTES := 1024 * 1024
const CHUNK := 64 * 1024
const MAX_PEERS := 8
const TIMEOUT_MS := 5000

class Peer:
	var socket: StreamPeerTCP
	var deadline := Time.get_ticks_msec() + TIMEOUT_MS
	var incoming := PackedByteArray()
	var outgoing := PackedByteArray()
	var sent := 0

	func _init(connection: StreamPeerTCP) -> void:
		socket = connection


var _server := TCPServer.new()
var _peers: Array[Peer] = []
var _crypto := Crypto.new()
var _token: String
var _project: String
var _session_file: String


func start() -> Error:
	var directory := OS.get_environment("GODOT_MCP_SESSION_DIR")
	if directory.is_empty():
		var profile := OS.get_environment("USERPROFILE")
		if profile.is_empty():
			return ERR_UNCONFIGURED
		directory = profile.path_join("AppData/Local/GodotMcp/sessions")
	directory = directory.replace("\\", "/").simplify_path()
	if not directory.is_absolute_path() or directory.contains("://"):
		return ERR_INVALID_PARAMETER
	var err := DirAccess.make_dir_recursive_absolute(directory)
	if err != OK:
		return err
	_token = _crypto.generate_random_bytes(32).hex_encode()
	if _token.length() != 64:
		return ERR_UNAVAILABLE
	_project = ProjectSettings.globalize_path("res://").replace("\\", "/").trim_suffix("/")
	err = _server.listen(0, "127.0.0.1")
	if err != OK:
		return err
	_session_file = directory.path_join("%d.json" % OS.get_process_id())
	err = _publish()
	if err != OK:
		_server.stop()
	return err


func _publish() -> Error:
	# Publish atomically so concurrent discovery cannot read a partially written token.
	var temporary := _session_file + ".tmp"
	var file := FileAccess.open(temporary, FileAccess.WRITE)
	if file == null:
		return FileAccess.get_open_error()
	var stored := file.store_string(JSON.stringify({
		"version": VERSION, "project": _project, "pid": OS.get_process_id(),
		"port": _server.get_local_port(), "token": _token,
	}))
	file.close()
	var err := DirAccess.rename_absolute(temporary, _session_file) if stored else ERR_FILE_CANT_WRITE
	if err != OK:
		DirAccess.remove_absolute(temporary)
	return err


func stop() -> void:
	_server.stop()
	for peer in _peers:
		peer.socket.disconnect_from_host()
	_peers.clear()
	if FileAccess.file_exists(_session_file):
		DirAccess.remove_absolute(_session_file)
	_token = ""


func poll(dispatch: Callable) -> void:
	while _peers.size() < MAX_PEERS and _server.is_connection_available():
		var connection := _server.take_connection()
		if connection == null:
			break
		_peers.append(Peer.new(connection))

	# Finish pending sends but dispatch at most one editor operation per frame.
	var handled := false
	for peer in _peers.duplicate():
		peer.socket.poll()
		if Time.get_ticks_msec() >= peer.deadline or peer.socket.get_status() != StreamPeerTCP.STATUS_CONNECTED:
			_close(peer)
			continue
		if peer.outgoing.is_empty() and not handled:
			_read(peer, dispatch)
			handled = not peer.outgoing.is_empty()
		if not peer.outgoing.is_empty():
			_write(peer)


func _close(peer: Peer) -> void:
	peer.socket.disconnect_from_host()
	_peers.erase(peer)


func _read(peer: Peer, dispatch: Callable) -> void:
	var available := peer.socket.get_available_bytes()
	if available <= 0:
		return
	var part := peer.socket.get_partial_data(mini(CHUNK, available))
	if part[0] != OK:
		_close(peer)
		return
	var bytes: PackedByteArray = part[1]
	var newline := bytes.find(10)
	if newline != -1 and newline != bytes.size() - 1:
		_close(peer)
		return
	if newline != -1:
		bytes.resize(newline)
	if peer.incoming.size() + bytes.size() > MAX_BYTES:
		_close(peer)
		return
	peer.incoming.append_array(bytes)
	if newline == -1:
		return
	var text := peer.incoming.get_string_from_utf8()
	if text.to_utf8_buffer() != peer.incoming:
		_close(peer)
		return
	peer.incoming.clear()
	var parser := JSON.new()
	if parser.parse(text) != OK or not parser.data is Dictionary:
		_close(peer)
		return
	var request: Dictionary = parser.data
	var id: Variant = request.get("id")
	if not id is String or id.is_empty() or id.length() > 128:
		_close(peer)
		return
	peer.outgoing = _encode(id, _dispatch(request, dispatch))
	if peer.outgoing.size() > MAX_BYTES + 1:
		peer.outgoing = _encode(id, failure("FRAME_TOO_LARGE", "Reduce the requested result size."))


func _dispatch(request: Dictionary, dispatch: Callable) -> Dictionary:
	var token: Variant = request.get("token")
	if not token is String or token.length() != 64 or not _crypto.constant_time_compare(
		_token.to_utf8_buffer(), token.to_utf8_buffer()
	):
		return failure("AUTH_FAILED", "Invalid editor session.")
	var version: Variant = request.get("version")
	if typeof(version) not in [TYPE_FLOAT, TYPE_INT] or version != VERSION:
		return failure("VERSION_MISMATCH", "Incompatible bridge protocol version.")
	var project: Variant = request.get("project")
	if not project is String or project.replace("\\", "/").trim_suffix("/").to_lower() != _project.to_lower():
		return failure("PROJECT_MISMATCH", "The requested project does not match this editor.")
	if not request.get("method") is String or not request.get("params") is Dictionary:
		return failure("INVALID_REQUEST", "Expected a method and parameters object.")
	# A paused editor may accept a queued request after the MCP call has timed out.
	if request.has("expires_at_ms"):
		var expires: Variant = request.expires_at_ms
		if typeof(expires) not in [TYPE_FLOAT, TYPE_INT] or expires <= Time.get_unix_time_from_system() * 1000:
			return failure("TIMEOUT", "The editor received an expired request.")
	return dispatch.call(request.method, request.params)


func _write(peer: Peer) -> void:
	var end := mini(peer.sent + CHUNK, peer.outgoing.size())
	var part := peer.socket.put_partial_data(peer.outgoing.slice(peer.sent, end))
	if part[0] != OK:
		_close(peer)
		return
	peer.sent += part[1]
	if peer.sent == peer.outgoing.size():
		_close(peer)


static func _encode(id: String, reply: Dictionary) -> PackedByteArray:
	reply["version"] = VERSION
	reply["id"] = id
	return (JSON.stringify(reply) + "\n").to_utf8_buffer()


static func failure(code: String, message: String) -> Dictionary:
	return {"error": {"code": code, "message": message}}
