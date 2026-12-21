# StardewMobileIOS (Mobile-Rehost SMAPI for iOS)

Open-source `.NET 8 iOS` runtime host and `Android -> iOS` `Mono.Cecil` bridge aimed at running the **native mobile version of Stardew Valley 1.6.15** with **SMAPI** on iOS/iPadOS (supporting **0% JIT Mono Interpreter** by default + optional **ARM64 JIT** via StikDebug).

> **0% copyrighted game files:** This repository contains **no** game assets or binaries from ConcernedApe LLC. Users supply their own legally owned game files.

## Architecture

- **`src/StardewMobileHost.iOS`** — `.NET 8 iOS` (`net8.0-ios`, `UseInterpreter=true`) MonoGame + SkiaSharp + Maui.Essentials host with `UIFileSharingEnabled=true`, JIT detection (`csops`/`CS_DEBUGGED`), and dynamic `AssemblyLoadContext`.
- **`src/StardewMobile.AndroidShim`** — Lightweight `Mono.Android` API shim implemented on top of `Microsoft.iOS` (`UIKit`, `Foundation`, `AudioToolbox`, `Documents/`).
- **`src/AndroidToIosRewriter`** — `Mono.Cecil` rewriter that remaps mobile `StardewValley.dll` references from `Mono.Android` to `StardewMobile.AndroidShim` and emits a missing-member audit report.
- **`tools/IpaInspector`** — Phase 0 forensic tool for inspecting App Store `.ipa` Mach-O headers, FairPlay status, and `.dll` IL integrity.
- **`tools/ApkInspector`** — Inspector/extractor for Android `.apk`/`.xapk` (`assemblies.blob` + built-in LZ4 for `XALZ`) auditing all `Android`/`Java` references.
- **`tools/GameDataPrep`** — Extracts unencrypted `Content/` assets from a legally owned iOS `.ipa`.

## Local Tests (Windows / macOS / Linux)

```powershell
dotnet test tests/StardewMobile.Tests/StardewMobile.Tests.csproj -c Release
```

## CI Build (`StardewMobileHost-PoC.ipa`)

Push to `main` or run the **Build StardewMobileHost iOS (PoC IPA)** GitHub Actions workflow (`macos-15`) to download an unsigned `StardewMobileHost-PoC.ipa` artifact ready for SideStore / LiveContainer / Feather.
