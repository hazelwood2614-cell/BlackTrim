"""Minimal external readiness probe for the local REA Studio Web API.

The API must already be listening on 127.0.0.1:8000. This script intentionally uses only Python's
standard library so it can run from the project virtual environment without test-framework setup.
"""

from __future__ import annotations

import json
import os
import sys
from urllib.error import HTTPError, URLError
from urllib.request import urlopen


BASE_URL = os.environ.get("REA_WEB_API_BASE_URL", "http://127.0.0.1:8000").rstrip("/")


def fetch(path: str) -> dict:
    try:
        with urlopen(BASE_URL + path, timeout=5) as response:  # nosec B310: fixed loopback health endpoint
            if response.status != 200:
                raise RuntimeError(f"{path} returned HTTP {response.status}")
            return json.loads(response.read().decode("utf-8"))
    except (HTTPError, URLError, TimeoutError, OSError, json.JSONDecodeError) as error:
        raise RuntimeError(f"{path} failed: {error}") from error


def main() -> int:
    try:
        health = fetch("/health")
        if health.get("status") != "healthy":
            raise RuntimeError(f"/health returned unexpected payload: {health}")
        if health.get("service") != "blacktrim-backend":
            raise RuntimeError(f"/health returned unexpected service identity: {health}")

        schema = fetch("/openapi.json")
        paths = schema.get("paths", {})
        required = {
            "/api/v1/jobs/voiceover/parse",
            "/api/v1/jobs/voiceover/{job_id}",
            "/api/v1/jobs/voiceover/{job_id}/stream",
        }
        missing = sorted(required - set(paths))
        if missing:
            raise RuntimeError("OpenAPI document is missing route(s): " + ", ".join(missing))
        print("web API verification: PASS (/health and /openapi.json)")
        return 0
    except RuntimeError as error:
        print(f"web API verification: FAIL — {error}", file=sys.stderr)
        return 1


if __name__ == "__main__":
    raise SystemExit(main())
