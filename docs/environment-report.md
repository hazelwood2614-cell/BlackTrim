# MISSION 001 — Phase 1 Environment Report

All findings below were produced by commands run on this machine during this session.
Nothing here is assumed from memory. "Verified" means a command returned this value.

## 1. REA installation — VERIFIED, healthy

| Item | Value | How verified |
|---|---|---|
| CLI | `rea` 6.7.0 | `rea --version` → `6.7.0` |
| Package root | `C:\Users\hazel\AppData\Roaming\npm\node_modules\rea-agents` | `rea doctor --json` → `identity.installations.paths`, plus `ls` of the npm global dir |
| Entry points | `rea.cmd` / `rea.ps1` / `rea-agents.cmd` (npm shims) → `scripts/rea.mjs` | `rea doctor --json` → `identity.registrations[].command` |
| Skill | installed v42, 207 tools, state `aligned` | `rea doctor --json` → `identity.skill` |
| CLI surface | 153 commands, 207 MCP tools, 6 MCP prompts | `rea doctor --json` → `identity.catalog` |
| Overall health | `healthy: true`, `environment_healthy: true` | `rea doctor --json` |

There is no separate `README`/config file to hand-edit: configuration lives in the per-client
MCP registrations and in REA's environment variables.

### Registered clients (all `aligned`)

`antigravity`, `codex`, `copilot_cli`, `dsh`, `gemini_cli`, `vscode` — each registered to launch
`node .../rea-agents/scripts/rea.mjs mcp`, per `rea doctor --json` → `identity.registrations`.
No `claude_code` / `cursor` registration is present. **REA MCP tools are not exposed as tools in
this agent session**, so everything REA in this mission goes through the `rea` CLI, which the
skill explicitly sanctions as the supported fallback.

### Native analysis engines

| Provider | State | Detail |
|---|---|---|
| Ghidra | healthy | 12.1.4 at `C:\Users\hazel\tools\ghidra_12.1.4_PUBLIC`; headless `support\analyzeHeadless.bat` present; `native_decompiler` verified x86_64 |
| Ghidra Java runtime | healthy | JDK 21.0.12.1 (64-bit full JDK) at `C:\Users\hazel\tools\jdk21\jdk-21.0.12.1+1` |
| Ghidra native authority | healthy | Windows Job Object, private DACL, reparse-safe handle controls, local NTFS |
| Hopper | **missing** | Not applicable — Hopper is macOS-only; irrelevant on win32 x64 |
| IDA | **not configured** | `REA_IDA_MCP_CONFIG` unset. Idle — Ghidra covers native PE work |
| JADX | **not configured** | `REA_JADX_MCP_JAR` unset. Idle — CapCut desktop is native PE, not Android |
| Kuna | **not configured** | `REA_KUNA_COMMAND` unset. Idle |
| WABT | installed by the earlier setup script | Only needed for WASM artifacts; not exercised, out of scope |

**Missing dependencies for this mission: none.** The four non-healthy entries are either
platform-inapplicable (Hopper) or bring-your-own optional engines for targets we do not have
(IDA for decompiler preference, JADX for APKs, Kuna for firmware).

### Proof that REA actually executes (safe, read-only)

```
rea analyze "C:\Windows\System32\where.exe" --format md --token-limit 900
exit=0
evidence_id: ev_eb916f840606162efefc66cf019d7c3774d4e9ed3527de36031cbcdd8448990b
subject.format: pe          subject.architecture: x86_64
provider: rea-workflow → upstream ghidra 12.1.4, target_kind=executable
```

This is a read-only inspection of an unrelated Microsoft binary: no target was executed, no
configuration was changed, nothing was installed. Ghidra completed a real import/analysis pass
and REA emitted a digest-bound Evidence record — so the engine path is live, not merely registered.

## 2. CapCut installation — VERIFIED

| Item | Value | How verified |
|---|---|---|
| Product | CapCut Desktop, `DisplayVersion 9.2.0.3931` | Registry uninstall keys (HKCU/HKLM, incl. WOW6432Node) |
| Install root | `C:\Users\hazel\AppData\Local\CapCut` | Directory listing (no `InstallLocation` in the registry entry) |
| Launcher | `Apps\CapCut.exe`, 4,973,872 bytes, x64 (`machine=0x8664`) | PE header read |
| Active app build | `Apps\9.2.0.3931\CapCut.exe`, x64 (`machine=0x8664`) | PE header read |
| Aux service | `Apps\9.2.0.3931\Service\CapCutService.exe`, x64 | PE header read |
| Product identity | `ProductInfo.xml`: `cid=capcutpc_0`, `appver=9.2.0`, `full_appver=9.2.0.3931`, `release_type=release` | Read of `Apps\ProductInfo.xml` |
| Version store | Six builds retained side by side: 7.3.0.2974, 8.1.1.3417, 8.2.0.3462, 8.7.0.3685, 8.8.0.3774, 9.2.0.3931 | Directory listing of `Apps` |
| Media engine | Bundles `ffmpeg.exe` and `ffmpeg.dll` inside `Apps\9.2.0.3931\` | File listing |
| User data | `User Data\` (drafts/projects), `Videos\` | Directory listing |

**Architecture: native Windows x64, not Electron/WebView2 in the main executable.** The bundled
`ffmpeg.dll` is the same library family our prototype will drive, which is why the FFmpeg-backed
design in Phase 3 is a behaviour match rather than an arbitrary pick. I did **not** inspect its
internals in Phase 1 — that is Phase 2, and only if a specific uncertainty warrants it.

## 3. Development toolchain — VERIFIED

| Tool | Version / path | Note |
|---|---|---|
| .NET SDK | 10.0.402 at `C:\Program Files\dotnet\sdk` | `dotnet --version`, `dotnet --list-sdks` |
| FFmpeg | 9.0.2-full_build (Gyan) `win-x64` | `--enable-libx264 --enable-libx265 --enable-gpl --enable-mediafoundation`, plus `libvpx`, `libaom`, `svt-av1`, NVENC/AMF/QSV encoders |
| ffprobe | same directory as ffmpeg | Used for stream/duration verification |
| Node.js | 24.22.1 (`C:\Program Files\nodejs`) | Required by REA itself |
| Java on PATH | **absent** | Not needed; REA uses its own JDK 21 path directly |
| Python | not audited | Not required by the chosen stack |

FFmpeg is on `PATH`, so no vendoring or download is needed and nothing has to be installed.

**Stack choice for Phase 3: C# / .NET 10 WinForms (`net10.0-windows`), driving `ffmpeg`/`ffprobe`
as child processes.** Justification: it is the only full desktop UI toolchain confirmed present
on this machine; it matches the "native Windows desktop application" requirement; and FFmpeg is
already the media engine the reference app itself ships.

## 4. Isolation

New development directory created, outside the CapCut installation and outside any user project:

```
C:\Users\hazel\Downloads\REA VIDEO EDITOR POC\
  src\      application source
  media\    generated test media
  logs\     raw tool logs
  reports\  machine-readable validation output
  docs\     this report and the investigation report
  analysis\ REA evidence + workflow notes
```

Nothing was installed, and no global system setting, CapCut file or user project was modified
in this phase.

## 5. Limitations carried forward

1. REA MCP tools are not present in this agent session; the CLI is used instead. This bounds
   what REA can do for us, not whether it works.
2. CapCut is a closed commercial product. We will observe a workflow and its *outputs*, and we
   will not extract proprietary code, assets, credentials, DRM or subscription features.
3. Whether CapCut's UI can be driven programmatically on this machine is unknown as of Phase 1
   and is the first thing Phase 2 must establish — rather than assume.
