"""Export the precise Pydantic JSON Schemas used by the Web API.

Run after installing requirements:
    python export_contracts.py contracts/voiceover.schemas.json
"""

from __future__ import annotations

import json
import sys
from pathlib import Path

from app.domain import JobStatusResponse, VoiceoverParseRequest, VoiceoverParseResult


def main(argv: list[str]) -> int:
    output = Path(argv[1]) if len(argv) == 2 else Path("contracts/voiceover.schemas.json")
    output.parent.mkdir(parents=True, exist_ok=True)
    payload = {
        "$schema": "https://json-schema.org/draft/2020-12/schema",
        "title": "REA Studio Voiceover API Contracts",
        "schemas": {
            "VoiceoverParseRequest": VoiceoverParseRequest.model_json_schema(),
            "VoiceoverParseResult": VoiceoverParseResult.model_json_schema(),
            "JobStatusResponse": JobStatusResponse.model_json_schema(),
        },
    }
    output.write_text(json.dumps(payload, indent=2) + "\n", encoding="utf-8")
    return 0


if __name__ == "__main__":
    raise SystemExit(main(sys.argv))
