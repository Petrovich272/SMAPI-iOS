<p align="center">
  <img src="docs/assets/icon.png" width="128" height="128" alt="SMAPI iOS Icon" style="border-radius: 28px;" />
</p>

<h1 align="center">SMAPI iOS</h1>

<p align="center">
  <strong>Run Stardew Valley 1.6 with SMAPI 4.5.2 &amp; full C# / Harmony mods on iOS — no jailbreak, no JIT, no PC required.</strong>
</p>

<p align="center">
  <a href="#installation-no-pc-required">English Guide</a> ·
  <a href="#установка-на-iphone-без-пк">Инструкция на русском</a> ·
  <a href="#screenshots">Screenshots</a> ·
  <a href="#how-it-works">How It Works</a> ·
  <a href="#faq">FAQ</a>
</p>

---

## Features

- **0% JIT — Works on Stock iOS:** Powered by a custom `.NET 10` Mono Interpreter detour engine (`HarmonyEngine.m`) that patches methods purely in RW heap memory. Works out-of-the-box with **SideStore**, **AltStore**, **Feather**, and **LiveContainer** — no TrollStore, no jailbreak, no JIT debugger needed.
- **Full C# & Harmony Mod Support:** Runs heavy content & code mods including **Stardew Valley Expanded (SVE)**, **Frontier Farm**, **Content Patcher**, **Farm Type Manager (FTM)**, and **CJB Cheats Menu**.
- **Zero-PC On-Device Setup:** Install one `.ipa`, select your legally owned Android `Stardew Valley` `.apk` / `.apks` / `.xapk` right in the iOS Files app — `SMAPI iOS` extracts assets, unpacks `.NET` assemblies, rewrites Android APIs to iOS on-device, and configures SMAPI automatically.
- **Native Mobile UI & Music:** Full touch controls, pinch-to-zoom, safe-area layout, and on-demand `Music.xwb` MS-ADPCM soundtrack streaming.
- **Native iOS Launcher & Mod Manager:** Authentic iOS Settings-style UI (Light & Dark mode, English & Russian auto-detected) with one-tap `.zip` / `.7z` / `.rar` mod installation, toggle switches, built-in `config.json` visual & raw JSON editor, swipe-to-delete, Auto-Launch, and SMAPI log viewer.
- **Clean Screen + 3-Finger Tap Mod Hotkeys:** Zero clutter while playing — **tap anywhere with 3 fingers** to summon a frosted-glass floating keybind HUD that automatically detects keybinds from your enabled mods' `config.json` files (plus custom keys & chords like `Ctrl+P`).

---

## Screenshots

| Native iOS Launcher & Mod Manager | SMAPI 4.5.2 on iOS |
| :---: | :---: |
| ![Launcher](docs/assets/launcher.jpg) | ![Title Screen](docs/assets/title.jpg) |

| Stardew Valley Expanded — Frontier Farm (iPhone, 0% JIT) | 3-Finger Tap Mod Hotkeys HUD |
| :---: | :---: |
| ![Frontier Farm](docs/assets/sve-farm.jpg) | ![Mod Hotkeys HUD](docs/assets/sve-hotkeys.jpg) |

---

## Tested Mods (iPhone, iOS, 0% JIT)

| Mod | Type | Status |
| :--- | :--- | :--- |
| **Stardew Valley Expanded (1.15.11)** | C# + Harmony + CP + FTM | Works |
| **Frontier Farm (1.15.11)** | Content Pack (CP + FTM) | Works |
| **Content Patcher (2.9.1)** | C# Framework | Works |
| **Farm Type Manager (1.26.1)** | C# + Harmony | Works |
| **CJB Cheats Menu (1.42.0)** | C# + Hotkey UI | Works |

> Most PC & Android SMAPI 4.x mods that work on SMAPI-Android will work here too. Mods requiring desktop-only native libraries (`.dll`/`.so` P/Invokes) are not supported on iOS.

---

## Installation (No PC Required)

### Requirements
- An iPhone or iPad running **iOS / iPadOS 15.0+**
- Any sideloading tool (**LiveContainer**, **SideStore**, **AltStore**, **Feather**, or developer signing)
- Your own legally purchased **Android Stardew Valley 1.6.15+** package (`.apk`, `.apks`, or `.xapk`)

### 2-Step Setup
1. **Install `SMAPI-iOS.ipa`** from the [Releases](../../releases) page using LiveContainer, SideStore, Feather, or AltStore.
2. **Import your game file:** Open **SMAPI iOS**, tap **Select Game File (.apk / .apks)**, and pick your Android `Stardew Valley` `.apk` / `.apks` / `.xapk` from iOS Files. Wait ~15–30 seconds while it unpacks assets and adapts the game for iOS.
3. **Add mods & play:** Tap **Add Mod (.zip / .7z / .rar)** to import mods from Nexus Mods, toggle them on, and tap **Play with SMAPI**!

### Controls & Tips
- **Open/close mod hotkeys in-game:** Tap anywhere on screen with **3 fingers simultaneously**. (You can also enable an optional floating keyboard button in **Settings & Tools → Floating Hotkeys Button**.)
- **Return to Mod Manager with Auto-Launch enabled:** Tap **Mods & Settings** during the 1.5s splash screen on startup.
- **Edit mod configs:** Tap any mod row in the launcher to edit its `config.json` (visual toggles or raw JSON). Swipe left on a mod to delete it.
- **Saves:** Stored in `Documents/Saves/` (standard Stardew Valley save format, compatible with iOS, Android, and PC). Accessible via the iOS Files app.

---

## Инструкция на русском

### Что нужно
- iPhone или iPad с **iOS / iPadOS 15.0+** (джейлбрейк и JIT **не нужны**)
- Любой способ установки `.ipa`: **LiveContainer**, **SideStore**, **AltStore**, **Feather** и т.д.
- Файл Android-версии **Stardew Valley 1.6.15+** (`.apk`, `.apks` или `.xapk`)

### Установка на iPhone без ПК
1. Скачайте **`SMAPI-iOS.ipa`** из раздела [Releases](../../releases) и установите через LiveContainer / SideStore / Feather.
2. Откройте **SMAPI iOS**, нажмите **«Выбрать файл игры (.apk / .apks)»** и укажите свой `.apk` / `.apks` / `.xapk` в приложении «Файлы». Подождите 15–30 секунд — приложение само распакует ассеты и адаптирует игру под iOS.
3. Нажмите **«Добавить мод (.zip / .7z / .rar)»**, чтобы добавить моды с Nexus Mods (например, Content Patcher, Farm Type Manager, Stardew Valley Expanded, CJB Cheats Menu), и жмите **«Играть с SMAPI»**.

### Управление и советы
- **Горячие клавиши модов в игре:** коснитесь экрана **тремя пальцами одновременно** — откроется полупрозрачная панель с биндами установленных модов (при желании в разделе «Дополнительно» можно включить постоянную кнопку на экране).
- **Загрузка больших сборок (SVE):** при загрузке сохранения со Stardew Valley Expanded (80+ локаций) на экране «Загрузка мира…» нужно подождать около **30–50 секунд** — это нормально для режима 0% JIT.
- **Возврат в менеджер модов:** при включённом автозапуске нажмите кнопку **«Моды и настройки»** на стартовом экране.

---

## How It Works

Official App Store Stardew Valley for iOS is statically AOT-compiled (`NativeAOT` / full AOT), which strips IL and makes loading C# SMAPI mods impossible.

**SMAPI iOS** takes a clean **Mobile-Rehost** approach:
1. **On-Device Rewriter (`AndroidApkImporter`):** Streams the user's Android `.apk`/`.apks`, unpacks `assets/Content/` (which is byte-identical across mobile platforms) and Xamarin/.NET `XABA`/`XALZ` assembly stores, then rewrites `Mono.Android` / `Java.Interop` references onto our lightweight native iOS shim (`StardewMobile.AndroidShim`) using `Mono.Cecil`.
2. **`.NET 10` iOS Mono Interpreter Host (`StardewMobileHost.iOS`):** Runs the rewritten mobile game and bundled **SMAPI 4.5.2** on top of `MonoGame.Framework.iOS` with `UseInterpreter=true` — **0% JIT**, zero `RX` memory writes.
3. **0% JIT Harmony Detour Engine (`Native/HarmonyEngine.m` + `HarmonyNativeBridge.cs`):**
   - Disables `INTERP_OPT_INLINE`, `INTERP_OPT_TIERING`, and `INTERP_OPT_SSA` in an early `__attribute__((constructor))` before Mono initializes.
   - Routes `0Harmony.dll` (`DMDCecilGenerator`) detours directly through Mono 10's `MINT_TIER_ENTER_METHOD` (`0x027e`) → `InterpMethod.optimized_imethod` in pure RW heap memory.
   - Scans DMD IL tokens before method transformation to widen `Family` (`protected`) / `FamANDAssem` visibility flags (working around Mono's `can_access_member` `IgnoresAccessChecksTo` gap).
4. **Mobile XNB & XACT Streaming (`MobileTexture2DReader` + `XactMusicStreaming`):** Software-decodes packed mobile textures (including DXT1/DXT3/DXT5) for iOS OpenGLES and streams all 137 MS-ADPCM tracks on demand from `Music.xwb`.

---

## FAQ

- **Does this require JIT (StikDebug / AltJIT / SideJITServer)?**  
  No! It runs at 0% JIT using the .NET 10 Mono Interpreter.
- **Why does loading a Stardew Valley Expanded save take ~30–50 seconds?**  
  Deserializing a large SVE XML save with 80+ locations under the Mono Interpreter takes ~30–50 seconds. A native **Loading world…** indicator is displayed while it loads.
- **Can I transfer my saves from PC, Android, or App Store iOS?**  
  Yes! Copy your save folder into `Documents/Saves/` using the iOS Files app (or LiveContainer's container folder).
- **Where are the SMAPI patches?**  
  In compliance with LGPL-3.0, our exact SMAPI-iOS modifications are in [docs/smapi-ios.patch](docs/smapi-ios.patch) and [docs/SMAPI.iOS.csproj](docs/SMAPI.iOS.csproj).

---

## Building From Source

The iOS `.ipa` is built automatically on `macos-15` via GitHub Actions (`.github/workflows/build-ios-host.yml`) using `.NET 10.0` (`net10.0-ios`) and Xcode 26.0.  
Unit tests for the Android rewriter & shim run on any OS with `.NET 8+`:

```bash
dotnet test tests/StardewMobile.Tests/StardewMobile.Tests.csproj -c Release
```

---

## Credits & Legal

- **Stardew Valley** is created by **ConcernedApe**. Please support the developer and buy the game legally.
- **SMAPI** by [Pathoschild](https://github.com/Pathoschild/SMAPI) & **SMAPI-Android** by [NRTnarathip](https://github.com/NRTnarathip/SMAPI-Android-1.6) (LGPL-3.0).
- See [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md) and [LICENSE](LICENSE) (MIT) for full licensing details.

> **Disclaimer:** This repository contains **zero** copyrighted Stardew Valley game files or assets. It is an open-source compatibility host and mod loader framework only.
