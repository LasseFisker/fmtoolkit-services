import json
import os
import threading
import time
import uuid
from pathlib import Path, PureWindowsPath
from typing import Any


class FMBridgeError(RuntimeError):
    pass


class FMBridgeTimeout(FMBridgeError):
    pass


_bridge_lock = threading.Lock()


def get_documents_directory() -> Path:
    """Resolve Windows' configured Documents directory, including redirection."""
    bridge_directory = os.getenv("FMLIVE_BRIDGE_DIR")
    if bridge_directory:
        return Path(bridge_directory)

    import winreg

    key_path = (
        r"Software\Microsoft\Windows\CurrentVersion"
        r"\Explorer\User Shell Folders"
    )
    with winreg.OpenKey(winreg.HKEY_CURRENT_USER, key_path) as key:
        documents, _ = winreg.QueryValueEx(key, "Personal")
    return Path(os.path.expandvars(documents))


def export_current_screen(timeout: float = 30.0, table: str = "auto") -> dict[str, Any]:
    """Request the active FM26 player table and return its JSON response."""
    if table not in {"auto", "shortlist"}:
        raise ValueError("table must be 'auto' or 'shortlist'")
    configured_bridge_directory = os.getenv("FMLIVE_BRIDGE_DIR")
    if configured_bridge_directory:
        bridge_directory = Path(configured_bridge_directory)
    else:
        bridge_directory = (
            get_documents_directory()
            / "Sports Interactive"
            / "Football Manager 2026"
            / "FmLiveBridge"
        )
    bridge_directory.mkdir(parents=True, exist_ok=True)

    request_id = uuid.uuid4().hex
    request_path = bridge_directory / "export.request"
    temporary_request = bridge_directory / f"export.{request_id}.tmp"
    response_path = bridge_directory / f"response.{request_id}.json"
    response_request_path = _response_request_path(response_path)

    with _bridge_lock:
        try:
            temporary_request.write_text(
                f"{request_id}\n{response_request_path}\n{table}\n",
                encoding="utf-8",
            )
            os.replace(temporary_request, request_path)

            deadline = time.monotonic() + timeout
            while time.monotonic() < deadline:
                if response_path.exists():
                    try:
                        response = json.loads(response_path.read_text(encoding="utf-8"))
                    except (json.JSONDecodeError, OSError):
                        time.sleep(0.1)
                        continue

                    if response.get("requestId") != request_id:
                        time.sleep(0.1)
                        continue
                    if error := response.get("error"):
                        raise FMBridgeError(error)
                    return response

                time.sleep(0.1)

            raise FMBridgeTimeout(
                "FM26 did not respond. Confirm the game is running, plugin 1.6.0 "
                "is loaded, and a supported player table is open."
            )
        finally:
            temporary_request.unlink(missing_ok=True)
            response_path.unlink(missing_ok=True)
            _remove_owned_request(request_path, request_id)


def _remove_owned_request(request_path: Path, request_id: str) -> None:
    try:
        if not request_path.exists():
            return
        lines = request_path.read_text(encoding="utf-8").splitlines()
        if lines and lines[0] == request_id:
            request_path.unlink()
    except OSError:
        pass


def _response_request_path(response_path: Path) -> str:
    host_bridge_directory = os.getenv("FMLIVE_BRIDGE_HOST_DIR")
    if not host_bridge_directory:
        return str(response_path)

    return str(PureWindowsPath(host_bridge_directory) / response_path.name)
