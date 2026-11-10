# REA Studio Assembly Web API

This is the web-first boundary for the audio-driven assembly engine. It exposes durable voiceover
parse jobs and keeps media/script processing on the server.

```powershell
python -m venv .venv
.\.venv\Scripts\pip install -r requirements.txt
$env:REA_STUDIO_DATA_DIR = "$PWD\.appdata" # optional: SQLite jobs and uploaded audio
uvicorn app.main:app --app-dir . --reload
```

`POST /api/v1/jobs/voiceover/parse` accepts either JSON (`audio_file_url` is currently an approved
local `file://` URL) or multipart (`metadata` containing the request JSON plus `audio_file`). It
returns `202`. Poll the returned status URL or open `/stream` for SSE state changes. SQLite is the
durable queue source of truth; pending/processing jobs are re-queued on API restart.

The initial worker probes WAV with the standard library and MP3 with server-side `ffprobe`. Keyword
extraction is deterministic local logic until a separately configured Gemini adapter is approved.

FastAPI exposes the complete OpenAPI document at `/openapi.json`. To export the exact JSON Schema
generated from the Pydantic contracts for another client or repository, run
`python export_contracts.py contracts/voiceover.schemas.json` from this directory.
