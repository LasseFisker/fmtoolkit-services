import argparse
import json
from http import HTTPStatus
from http.server import BaseHTTPRequestHandler, ThreadingHTTPServer
from urllib.parse import parse_qs, urlparse

from fm_bridge import FMBridgeError, FMBridgeTimeout, export_current_screen


class FMRequestHandler(BaseHTTPRequestHandler):
    server_version = "FMLivePoC/1.0"

    def do_OPTIONS(self) -> None:
        self.send_response(HTTPStatus.NO_CONTENT)
        self._send_common_headers("application/json; charset=utf-8", 0)
        self.end_headers()

    def do_GET(self) -> None:
        request = urlparse(self.path)
        if request.path == "/health":
            self._send_json(HTTPStatus.OK, {"status": "ok"})
            return

        if request.path != "/api/fm/current-screen":
            self._send_json(HTTPStatus.NOT_FOUND, {"error": "Endpoint not found"})
            return

        try:
            query = parse_qs(request.query)
            timeout = self._parse_timeout(query)
            table = query.get("table", ["auto"])[0].lower()
            response = export_current_screen(timeout=timeout, table=table)
            self._send_json(HTTPStatus.OK, response)
        except ValueError as error:
            self._send_json(HTTPStatus.BAD_REQUEST, {"error": str(error)})
        except FMBridgeTimeout as error:
            self._send_json(HTTPStatus.GATEWAY_TIMEOUT, {"error": str(error)})
        except FMBridgeError as error:
            self._send_json(HTTPStatus.CONFLICT, {"error": str(error)})
        except Exception as error:
            self.log_error("Unhandled export error: %s", error)
            self._send_json(
                HTTPStatus.INTERNAL_SERVER_ERROR,
                {"error": "Unexpected server error"},
            )

    @staticmethod
    def _parse_timeout(query: dict[str, list[str]]) -> float:
        raw_value = query.get("timeout", ["30"])[0]
        try:
            timeout = float(raw_value)
        except ValueError as error:
            raise ValueError("timeout must be a number") from error
        if not 1 <= timeout <= 120:
            raise ValueError("timeout must be between 1 and 120 seconds")
        return timeout

    def _send_json(self, status: HTTPStatus, payload: object) -> None:
        body = json.dumps(payload, ensure_ascii=False, indent=2).encode("utf-8")
        self.send_response(status)
        self._send_common_headers("application/json; charset=utf-8", len(body))
        self.end_headers()
        self.wfile.write(body)

    def _send_common_headers(self, content_type: str, content_length: int) -> None:
        self.send_header("Content-Type", content_type)
        self.send_header("Content-Length", str(content_length))
        self.send_header("Access-Control-Allow-Origin", "*")
        self.send_header("Access-Control-Allow-Methods", "GET, OPTIONS")
        self.send_header("Access-Control-Allow-Headers", "Content-Type")
        self.send_header("Cache-Control", "no-store")


def main() -> None:
    parser = argparse.ArgumentParser(description="Expose the FM26 screen-export bridge over HTTP.")
    parser.add_argument("--host", default="127.0.0.1")
    parser.add_argument("--port", type=int, default=8765)
    arguments = parser.parse_args()

    server = ThreadingHTTPServer((arguments.host, arguments.port), FMRequestHandler)
    print(f"FM26 Python PoC listening on http://{arguments.host}:{arguments.port}")
    print("GET /api/fm/current-screen")
    print("Press Ctrl+C to stop.")
    try:
        server.serve_forever()
    except KeyboardInterrupt:
        print("\nStopping server...")
    finally:
        server.server_close()


if __name__ == "__main__":
    main()
