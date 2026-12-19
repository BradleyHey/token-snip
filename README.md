# TokenSnip

A general-purpose, cross-platform desktop screenshot utility built in **C# (.NET 11 + Avalonia UI)** that drastically reduces AI vision token usage while keeping screenshots crisp and understandable.

## Why TokenSnip?

AI vision models (Claude, OpenAI, Gemini) bill image tokens primarily by **pixel dimensions and tile counts**, not file size. TokenSnip combines **100% offline native OS OCR**, **automatic desktop layout detection**, and **content-aware pixel compaction** to:

- Detect common app layouts (modals/dialogs, centered documents, sidebar + main workspaces, browser/app chrome, dashboards/tables, dense text/terminals).
- Physically remove dead margins, dimmed modal backdrops, and empty horizontal/vertical bands (replacing collapsed gaps with clean seam indicators).
- Protect text, alerts/errors, and non-text graphics (charts, icons, UI glitches), with OCR-guided safe downscaling and AI tile-boundary snapping.
- Show a live **Cut-Map overlay** (red = cut, green = kept, amber = alert, black = redacted) and real-time estimated tokens for **Claude**, **OpenAI**, and **Gemini**.
- Output in three modes: **Compact Image**, **Hybrid (OCR Markdown + Visual-Only Crop)**, or **OCR-Only Markdown**.
- Keep sensitive data strictly private: memory-first processing, zero background screenshot history, stdin-piped zero-disk OCR, owner-only ephemeral capture files immediately zero-filled and deleted, plus automatic secret/PII detection and click-to-redact.

## Tech Stack

- **Runtime:** .NET 11 (C#)
- **Desktop UI:** Avalonia UI + CommunityToolkit.Mvvm
- **Image Engine:** SkiaSharp (MIT)
- **Native Offline OCR:** Apple Vision (`VNRecognizeTextRequest` via stdin on macOS) & `Windows.Media.Ocr` (on Windows)
- **Tests:** xUnit

## Project Structure

```text
.
├── .github/workflows/          # Cross-platform CI (Linux, macOS, Windows)
├── src/
│   ├── TokenSnip.Core/         # Pure .NET 11 layout detection, salience, compaction, token math, Markdown
│   ├── TokenSnip.Platform/     # Hardened ephemeral storage + macOS/Windows OCR & capture adapters
│   └── TokenSnip.App/          # Cross-platform Avalonia desktop Snipping Tool UI
├── tools/mac-ocr/              # Zero-disk Swift Apple Vision OCR CLI helper (compiled on macOS)
├── tests/TokenSnip.Core.Tests/ # Unit, multi-layout synthetic screenshot, security, & macOS OCR tests
└── TokenSnip.sln
```

## Getting Started

### Prerequisites

- [.NET 11 SDK](https://dotnet.microsoft.com/download/dotnet/11.0)
- **macOS:** Xcode Command Line Tools (`swiftc`) for building the native Apple Vision OCR helper; Screen Recording permission for capturing other windows (Paste / Open File work without it).
- **Windows:** Windows 10 19041+ / Windows 11 for native `Windows.Media.Ocr`.

### Build & Run

```bash
dotnet build TokenSnip.sln
dotnet run --project src/TokenSnip.App/TokenSnip.App.csproj
```

### Test

```bash
dotnet test TokenSnip.sln --verbosity normal
```

## License

This project is licensed under the MIT License — see [LICENSE](LICENSE) for details.
