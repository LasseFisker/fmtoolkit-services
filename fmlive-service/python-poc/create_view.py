import argparse
import json
import os
import time
import uuid
from pathlib import Path

from fm_bridge import get_documents_directory


def parse_columns(values: list[str]) -> list[str]:
    columns: list[str] = []
    for value in values:
        columns.extend(part.strip() for part in value.split(",") if part.strip())
    if not columns:
        raise ValueError("at least one column is required")
    return columns


def create_view(name: str, columns: list[str], output: Path, timeout: float) -> dict:
    bridge = (
        get_documents_directory()
        / "Sports Interactive"
        / "Football Manager 2026"
        / "FmLiveBridge"
    )
    bridge.mkdir(parents=True, exist_ok=True)

    request_id = uuid.uuid4().hex
    request_path = bridge / "view.request"
    temporary_request = bridge / f"view.{request_id}.tmp"
    output = output.resolve()
    output.parent.mkdir(parents=True, exist_ok=True)

    lines = [request_id, str(output), name, *columns]
    temporary_request.write_text("\n".join(lines) + "\n", encoding="utf-8")
    os.replace(temporary_request, request_path)

    deadline = time.monotonic() + timeout
    while time.monotonic() < deadline:
        if output.exists():
            try:
                result = json.loads(output.read_text(encoding="utf-8"))
            except (json.JSONDecodeError, OSError):
                time.sleep(0.1)
                continue
            if result.get("requestId") != request_id:
                time.sleep(0.1)
                continue
            if error := result.get("error"):
                raise RuntimeError(error)
            return result
        time.sleep(0.1)

    raise TimeoutError(
        "FM26 did not respond. Confirm plugin 1.6.0 is loaded and the shortlist is open."
    )


def main() -> None:
    parser = argparse.ArgumentParser(
        description="Create an FM26 custom shortlist view from friendly column names."
    )
    parser.add_argument("--name", required=True, help="Name shown in FM's view selector")
    parser.add_argument(
        "--columns",
        required=True,
        nargs="+",
        help="Comma-separated names, or separate quoted column names",
    )
    parser.add_argument(
        "--output",
        type=Path,
        default=Path("view-result.json"),
        help="Diagnostic result containing resolved FM column IDs and export data",
    )
    parser.add_argument("--timeout", type=float, default=30.0)
    args = parser.parse_args()

    columns = parse_columns(args.columns)
    result = create_view(args.name, columns, args.output, args.timeout)
    print(f"Created FM view: {result['viewName']}")
    for column in result["columns"]:
        print(f"  {column['name']} -> {column['id']}")
    print(f"Diagnostic result: {args.output.resolve()}")
    print("The view is now available in FM's custom-view selector.")


if __name__ == "__main__":
    main()
