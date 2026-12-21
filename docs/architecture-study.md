# Архитектурный разбор: `Garden-Launcher-iOS` vs `SMAPI-Android`

**Дата:** 2026-12-21  
**Контекст:** По итогам [Фазы 0](ipa-forensics-report.md) выяснилось, что iOS App Store `StardewValley.ipa` содержит 0% живого IL (все 23,686 методов заменены на `06 2a` `ret` через `mono-cil-strip`) и статически слинкованный Full-AOT Mono под FairPlay DRM. Ниже — разбор двух актуальных open-source архитектур, решающих задачу моддинга Stardew Valley 1.6 на мобильных ОС.

---

## 1. `Garden-Launcher-iOS` (`hanprm9-dot/Garden-Launcher-iOS`, MIT, v3.0.15)

Полностью открытый рабочий проект под **iOS / iPadOS 14–27+**, запускающий **Stardew Valley PC 1.6.15 + SMAPI 4.5.2** (0% файлов игры в репозитории).

### Ключевые архитектурные решения
1. **Собственный `.NET 8.0.33` (MonoVM) + MonoGame хост поверх PC-сборок:**
   - Пользователь импортирует собственные легальные PC-файлы (Steam/GOG `Content/` + `.dll` с живым IL).
   - Устраняет сразу две проблемы App Store IPA: `mono-cil-strip` и FairPlay DRM, а заодно даёт **100% совместимость с PC-модами** (SVE, Ridgeside Village, SpaceCore, UI Info Suite 2, GMCM, кастомные шейдеры MGFX9 и LAN/VPN-мультиплеер).
2. **Двойной движок Harmony (`ModGarden/HarmonyEngine.m` — 45 КБ Obj-C/C):**
   - **Режим 1 — 0% JIT (по умолчанию на стоковом iOS 14–27+):**
     - Использует **Mono 8.0.33 Interpreter Detour через `MINT_TIER_ENTER_METHOD`**.
     - При старте отключает `INTERP_OPT_TIERING` (иначе интерпретатор падает с `MINT_TIER_PATCHPOINT NULL SIGSEGV` и `tiering.c:102 SIGABRT`).
     - Перенаправляет `InterpMethod` исключительно в обычной RW-памяти (0 записей в RX-память — W^X не нарушается!), выполняет безопасный Coop GC переход для P/Invoke, применяет выборочный `no_inline` и обход проверок видимости (`skip_visibility` / `Family`).
   - **Режим 2 — ARM64 Mono JIT (`scripts/jit/main_jit.m` + `scripts/patch_harmony_v3/`):**
     - 5-уровневый нативный ARM64-патчер (атомарный 4-байтный `B #imm26` + proximity trampolines).
     - Поддержка **iOS 26/27 TXM** через multi-slab mirrored pool (96–128 МБ demand-paged до detach) и принудительный `MONO_THREADS_SUSPEND=coop`.
     - Встроенный **Harmony IL Sanitizer (`patch_harmony_v3`)**, исправляющий стековые/типовые несовместимости IL под ARM64 JIT (например, `InvalidProgramException` в `SpaceCore` `NPC.draw`).
3. **Touch-управление и оптимизации как встроенный SMAPI-мод (`ModGarden/SDVMobileControls/`):**
   - Вместо переписывания игры на уровне бинарника мобильное управление реализовано модульным C#-модом:
     - `PathFinder.cs` (tap-to-move), `AutoToolAndCombat.cs`, `VerticalToolbar.cs`, `MobileInventoryShopHelper.cs`, `MobileMinigamePad.cs`, `ExternalInputBridge.cs` (геймпады/клавиатура), `MapRamOptimizer.cs` (защита от iOS Jetsam OOM), `LanCoopHelper.cs`.
4. **Нативный UIKit-лаунчер и оверлей (`ModGarden/Garden.m`, `main.m`, `RamMonitor.m`, `BugReport.m`):**
   - Вызывается двойным тапом 3 пальцами; импорт `.zip`/`.rar`/`.7z`/`.xnb`, визуальный редактор `config.json`, профили, автоисправление регистра файлов под чувствительный к регистру APFS, живая консоль SMAPI и отправка баг-репортов.

---

## 2. `SMAPI-Android` (`NRTnarathip/SMAPI-Android`, LGPL-3.0, SMAPI 4.5.2)

Актуальный порт SMAPI на Android (`net9.0-android35.0`, ARM64-only) в связке с `SMAPI-Android-Launcher` и `MonoMod-Android`.

### Ключевые архитектурные решения
1. **Работает поверх официального мобильного Play Store APK:**
   - На Android Google Play APK **не** применяет `mono-cil-strip` и не запрещает JIT, поэтому `SMAPI-Android-Launcher` (`AssemblyStore` + `LibPatcher`) извлекает оригинальные сборки мобильной игры прямо на устройстве и грузит `StardewModdingAPI.dll` в кастомный рантайм.
2. **Производительность и мобильная совместимость:**
   - Постоянный кэш `Mono.Cecil` реврайтинга (`.smapi/rewrite-cache/`) для быстрого повторного старта.
   - Пошаговая покадровая загрузка сохранений и фоновая инициализация (защита от ANR).
   - Отдельный порт `MonoMod-Android` под ARM64.
   - Широкий набор Cecil-реврайтеров для сглаживания различий между мобильным и PC API `StardewValley.dll`.

---

## 3. Сравнительная таблица и выводы для нашего проекта

| Критерий | `Garden-Launcher-iOS` (PC-файлы) | `SMAPI-Android` (Play Store APK) | App Store iOS `.ipa` (наша Фаза 0) |
| :--- | :--- | :--- | :--- |
| **Живой IL в `StardewValley.dll`** | ✅ 100% | ✅ 100% | ❌ 0% (`mono-cil-strip`) |
| **Работает на стоковом iOS (0% JIT)** | ✅ Да (`MINT_TIER_ENTER_METHOD`) | N/A (Android JIT) | ❌ Невозможно без замены IL |
| **Совместимость с PC-модами (SVE и др.)** | ✅ Максимальная (~95%+) | ⚠️ Высокая (нужны мобильные шимы) | ❌ Нет |
| **Родной мобильный UI** | ⚠️ Эмулируется C#-модом `SDVMobileControls` | ✅ Нативный мобильный UI | ✅ Нативный (но без модов) |
| **Лицензия исходников** | **MIT** (открыт полностью!) | **LGPL-3.0** | Закрытый проприетарный |

### Практические варианты дальнейших действий
1. **Использовать готовый `Garden-Launcher-iOS`** (если главная цель — просто играть с модами на iOS, проект уже зрелый и обновляется буквально сегодня, v3.0.15 — нужны только PC-файлы Stardew Valley 1.6.15).
2. **Форкнуть `Garden-Launcher-iOS` (MIT)** и развивать/кастомизировать под свои задачи (например, локализация на русский, улучшение UI/управления, интеграция наработок или эксперимент с запуском Android `StardewValley.dll` + ассетов из вашего iOS `.ipa`).
3. **Построить собственный минималистичный порт с нуля**, опираясь на изученные в `HarmonyEngine.m` и `SMAPI-Android` инженерные приёмы (учебный/исследовательский проект).
