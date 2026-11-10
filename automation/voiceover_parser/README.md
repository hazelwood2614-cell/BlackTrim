# Voiceover parser reference module

This standalone Python reference turns a versioned narration manifest into a provider-neutral
assembly draft. It intentionally has no dependency on the WinForms editor, FFmpeg, Gemini, or
ElevenLabs. `contracts.ts` is the matching TypeScript shape for a future web/service implementation.

Run it with Python 3.11+:

```powershell
python automation/voiceover_parser/voiceover_parser.py narration.json assembly-draft.json
```

An input needs `version: 1`, a `.mp3` or `.wav` `voiceover_path`, and either timed `sentences` or
timed `words` under `transcript`. The parser uses supplied timing only: FFmpeg/WAV silence analysis
will be introduced as an ingestion adapter behind this same contract.
