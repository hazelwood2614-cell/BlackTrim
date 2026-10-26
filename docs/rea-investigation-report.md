# REA investigation report

Short record of what REA (Reverse Engineer Anything) was used for in Mission 001, what it
established, and what it did not.

## Environment

- REA CLI **6.7.0**, npm global install at
  `C:\Users\hazel\AppData\Roaming\npm\node_modules\rea-agents`; skill v42 aligned; 153 CLI
  commands, 207 MCP tools.
- `rea doctor --json` → `healthy: true`, `environment_healthy: true`.
- Native engine: **Ghidra 12.1.4** at `C:\Users\hazel\tools\ghidra_12.1.4_PUBLIC` with JDK
  21.0.12.1; headless launcher and native decompiler verified; Windows Job Object / private DACL
  authority verified.
- Not configured: Hopper (macOS-only), IDA, JADX, Kuna. None is needed for a native Windows PE.
- REA MCP tools are **not attached to this agent session**; per the skill's guidance the CLI was
  used, which is the supported fallback. Registrations for `antigravity`, `codex`, `copilot_cli`,
  `dsh`, `gemini_cli` and `vscode` are all `aligned`.

## Read-only executions

1. Readiness test — a Microsoft binary unrelated to the task, to prove the engine executes:

   ```
   rea analyze "C:\Windows\System32\where.exe" --format md
   → evidence_id ev_eb916f840606162efefc66cf019d7c3774d4e9ed3527de36031cbcdd8448990b
     format pe, architecture x86_64, provider rea-workflow → ghidra 12.1.4, exit 0
   ```

2. Target identity — the shipped CapCut launcher, read-only inventory:

   ```
   rea analyze "…\Apps\9.2.0.3931\CapCut.exe" --format json
   → evidence_id ev_7cfc4d980b41f740e1c21458fd659580326a7e79546bc1c07b722735d7ba44a0
     subject.digest.sha256 93bab62ca35ea354a0400b2f160398f005e35b8732e2c21dfc5da96bf8cef9ca
     authority shipped-artifact; 8 segments, 323 procedures, 226 strings
   ```

   Raw evidence is kept at `analysis/rea/capcut-analyze.json` (stderr file is empty, exit 0).

## What REA settled

- The launcher is a native **PE32+ x86-64** binary with a PDB reference (`CapCut.pdb`, GUID
  `f9d00abd-…`), i.e. one more confirmation that the reference application is native, not managed
  or Electron.
- Its section map (`.text` 0x140001000–0x140006c00, `.rdata`, `.rsrc` …) put the launcher's own
  size in context: the launcher is a small shell around `VECreator.dll` (255 MB) and the Qt stack,
  so the editor logic is not in the launcher at all.
- A specific technical question — "is the thing named `ffmpeg` in this install a real media
  pipeline?" — was answered by the import tables of those two files
  (`avcodec-61 / avformat-61 / avutil-59 / swscale-8 / swresample-5`, plus `libvecrptor.dll`), not
  by decompilation. REA's part was the artifact identity and layout that made those reads
  trustworthy and citable.

## What REA was not used for, and why

- **No decompilation of application logic.** The workflow questions (trim semantics, timeline
  placement, preview mapping, export configuration) were answered from CapCut's own persisted
  project files and configuration. Decompiling UI/business logic would not have answered them more
  accurately, and the mission forbids extracting proprietary code.
- **No runtime instrumentation of CapCut.** The reference application was never launched by this
  mission, so no behaviour was "observed live"; the investigation report labels every inference.

## Limits of this use

- The Ghidra session database is ephemeral and is discarded on cancel; results here are inventory
  level, not a retained analysis project.
- The PDB is referenced but not provided, so no original type or symbol names were recovered, and
  an empty name search would not prove a function is absent.
- Ghidra on this host accepts native x86/x64/ARM PE work; managed and hostile targets are out of
  its admitted scope, which is why no managed analysis path was attempted.
- CLI output is what it is: for this mission the useful facts came from PE structure and imports,
  so no `function`/`decompile` calls were made and none are claimed.
