# Phase 0 Forensic Report: `StardewValley.ipa` (App Store v1.6.15.1)

**Дата анализа:** 2026-12-21  
**Инструмент:** `tools/IpaInspector/inspect_ipa.py`  
**Целевой архив:** `StardewValley.ipa` (347,835,964 байт, 3,757 файлов)

---

## 1. Метаданные бандла (`Info.plist`)

| Параметр | Значение |
| :--- | :--- |
| `CFBundleIdentifier` | `com.chucklefish.stardewvalley` |
| `CFBundleExecutable` | `StardewValley` |
| `CFBundleShortVersionString` | `16.15.5` (App Store 1.6.15.1) |
| `CFBundleVersion` | `0.8` |
| `MinimumOSVersion` | `13.0` |
| `DTSDKName` / `DTXcode` | `iphoneos18.4` / Xcode 16.3 (`1630`) |
| `UIFileSharingEnabled` | `True` (папка Documents уже открыта в приложении «Файлы»!) |
| `LSSupportsOpeningDocumentsInPlace` | `True` |

---

## 2. Главный Mach-O бинарник (`Payload/StardewValley.app/StardewValley`)

- **Размер:** `60,569,552` байт (~60.5 МБ), архитектура `arm64`
- **FairPlay DRM:** `LC_ENCRYPTION_INFO_64` → `cryptid = 1`, `cryptoff = 16384`, `cryptsize = 55,214,080` (весь `__TEXT` сегмент зашифрован)
- **Линковка MonoVM:** `libmonosgen-2.0.dylib` в `Frameworks/` **отсутствует** — рантайм Mono (.NET 8.0) слинкован **статически** внутрь зашифрованного Mach-O
- **Сторонние фреймворки:** только `@rpath/libSkiaSharp.framework/libSkiaSharp` (6.1 МБ, также `cryptid = 1`)
- **Графический стек:** `OpenGLES.framework`, `MonoGame.Framework`, `Microsoft.Maui.Graphics`, `SkiaSharp`
- **AOT-артефакты:** 67 файлов `*.aotdata.arm64` (включая `StardewValley.aotdata.arm64` — 1.57 МБ и `aot-instances.aotdata.arm64` — 3.45 МБ)

---

## 3. Проверка целостности IL в управляемых сборках (КРИТИЧЕСКАЯ НАХОДКА)

| Сборка | Размер | Target Framework | Методов (RVA) | Живой IL (`fat` / `>=16B`) | Заглушки (`06 2a` `ret`) |
| :--- | ---: | :--- | ---: | ---: | ---: |
| `StardewValley.dll` | 3,686,912 B | `.NETCoreApp,Version=v8.0` | 23,686 | **0** | **23,686 (100%)** |
| `MonoGame.Framework.dll` | 662,528 B | `.NETCoreApp,Version=v8.0` | 5,790 | **0** | **5,790 (100%)** |
| `StardewValley.GameData.dll` | 64,512 B | `.NET 8.0` | 505 | **0** | **505 (100%)** |
| `xTile.dll` | 30,720 B | `.NET 8.0` | 358 | **0** | **358 (100%)** |
| `Microsoft.iOS.dll` | 228,352 B | `net8.0-ios` | 2,478 | **0** | **2,478 (100%)** |
| `System.Private.CoreLib.dll` | 1,129,984 B | `.NETCoreApp,Version=v8.0` | 14,504 | **0** | **14,504 (100%)** |

Прямая проверка байтов `.text` в `StardewValley.dll`:
- Метаданные `BSJB` начинаются со смещения `0x38e0` (14.5 КБ из 3.68 МБ — весь файл состоит из таблиц метаданных).
- Все 23,686 методов указывают на 2-байтную заглушку `06 2a` (`TinyMethodHeader(len=1) + ret`), созданную утилитой `mono-cil-strip` при сборке Full-AOT для App Store.

---

## 4. Незашифрованные ресурсы, доступные из App Store `.ipa`

- **`Content/`**: **3,556 файлов** (`.xnb`, текстуры, карты, шрифты, локализации, звук) — полностью не зашифрованы и пригодны для чтения.
- **Метаданные API** iOS-сборки `StardewValley.dll` (все 30,122 сигнатуры методов и типов) — доступны для референса.

---

## 5. Вердикт Gate 0 (Архитектурное решение)

1. **Путь 1 (инъекция `.dylib` в App Store бинарник)** — **технически невозможен** на стоковом/неджейлбрейкнутом iOS (Mach-O зашифрован FairPlay `cryptid=1`, Mono слинкован статически в Full-AOT без интерпретатора, все `.dll` лишены IL).
2. **Путь 2 с использованием `StardewValley.dll` из iOS `.ipa`** — **невозможен**, т.к. в iOS `StardewValley.dll` **0% исполняемого IL-кода** (100% вырезано `mono-cil-strip`).
3. **Рабочие варианты архитектуры для перехода к Фазе 1:**
   - **Вариант A (Рекомендуемый):** Собственный `.NET 8 iOS` хост (MonoVM с `mono_interp` + `smapi_interp_detour_method` + опциональный ARM64 JIT + `MonoGame` для iOS) + легальные **PC-сборки** (`Stardew Valley.dll`, `StardewValley.GameData.dll`, `xTile.dll` — в них 100% живой IL + максимальная совместимость со всеми PC-модами). Ассеты `Content/` берутся из PC-копии (или сопоставляются с версией 1.6.15).
   - **Вариант B (Экспериментальный):** Тот же `.NET 8 iOS` хост + **`StardewValley.dll` из Android APK 1.6.15** (содержит живой мобильный IL с родным touch-UI) + **`Content/` из вашего iOS App Store `.ipa`** + слой шимов `Android → iOS`. Более сложен в поддержке и менее совместим с PC-модами, чем Вариант A.
