# Agent Orchestrator (C# / .NET 8 Port)

[English](#english) | [Русский](#русский)

---

<a id="english"></a>

## English

**Agent Orchestrator** is a desktop multi-agent workspace for Windows (WPF, .NET 8) designed for working with local GGUF models and remote OpenAI-compatible / OpenRouter / Ollama / LM Studio APIs across **Chat**, **Code**, and autonomous **Project Run** modes.

This repository is a C# port of [An0sTheGreat/Y-LAI_Lab](https://github.com/An0sTheGreat/Y-LAI_Lab), ported and localized using **Google AI Studio (Gemini)**.

### What Changed in This Port

Compared to the original `Y-LAI_Lab` repository (which relied on a Python `orchestrator.py` backend alongside a WPF launcher):

1. **Pure C# In-Process Engine (`Engine/`):**
   - The entire agent orchestrator (`orchestrator.py`) was rewritten in native C# (`Engine/ChatAndProjectEngine.cs`, `Engine/CodeLoopEngine.cs`, `Engine/CodeTools.cs`, `Engine/ApiClient.cs`, `Engine/LlamaManager.cs`, `Engine/ConfigAndRoles.cs`, `Engine/ContextAndHistory.cs`, `Engine/WebAndMathTools.cs`, `Engine/InProcessRunner.cs`).
   - Chat turns, coding loops, file/terminal/web tools, context compaction, and `llama-server` orchestration run directly in-process with **no Python installation required**.
2. **Full Bilingual Localization (English / Russian):**
   - Added runtime UI & web companion localization (`Localization.cs`, `Locales/en.json`, `Locales/ru.json`, and localized `web/` UI) with instant language switching in Settings.
3. **Clean Visual Studio Solution Layout:**
   - Reorganized into a single-solution `.NET 8` layout (`AgentOrchestrator.sln` + `AgentOrchestrator/`) with workflow templates, system prompts, and built-in skills cleanly isolated under `AgentOrchestrator/Workflow/`.
4. **Verified Test Suites:**
   - Built-in `--self-test`, `--webapp-smoke`, and `--ui-smoke` suites were updated and verified for the C# engine and localized UI.

### Features & Usage

- **Multi-Role Orchestration:** Configure **Planner**, **Implementer**, **Reviewer**, **Voice**, and custom workers, with per-role model, quantization, context length, reasoning/thinking settings, and prompt overrides.
- **Local & Remote Backends:**
  - Built-in **Models Hub** for browsing Hugging Face GGUF / image models, hardware VRAM/RAM fit checks, and resumable downloads.
  - Managed `llama.cpp` (`llama-server`) runtime or external OpenRouter / OpenAI-compatible / Ollama / LM Studio endpoints with encrypted key storage.
- **Three Workspaces:**
  - **Chat:** General conversation with file/image attachments, thinking foldouts, live token/speed metrics, and web search.
  - **Code:** Interactive coding assistant with scoped read/write folders, diff viewer, integrated terminal (`xterm.js`), in-app browser, and optional Pi mode.
  - **Project Run:** Autonomous task execution over `PROJECT.md` / `STATE.md` with review rounds and sandboxed command approvals.
- **Voice, Speech & Companion Web App:**
  - Local offline dictation (`sherpa-onnx`), TTS (`Kokoro` / `Chatterbox`), voice call mode, and a Tailnet-ready mobile web companion (`WebServer.cs` + `web/`).

### Project Structure

```text
├── AgentOrchestrator/
│   ├── Engine/         # Native C# orchestrator, tool loop, API client, llama-server manager
│   ├── Locales/        # UI localization dictionaries (en.json, ru.json)
│   ├── Workflow/       # Default config.json, prompts/, skills/, pi/, and project .md templates
│   ├── web/            # Embedded companion web app
│   ├── Assets/, Fonts/, Terminal/
│   └── AgentOrchestrator.csproj
├── AgentOrchestrator.sln
├── .gitignore
├── LICENSE
└── README.md
```

### Building & Running

**Requirements:**
- Windows 10 / Windows 11 (x64)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (or Visual Studio 2022+ with `.NET desktop development` workload)

**Visual Studio (recommended):**
1. Open `AgentOrchestrator.sln` in Visual Studio 2022+.
2. Select `Debug` or `Release` configuration (`Any CPU`) and press **F5** (or **Build → Build Solution** / **Publish**).

**Build & Run via CLI:**
```powershell
dotnet build AgentOrchestrator.sln
dotnet run --project AgentOrchestrator\AgentOrchestrator.csproj --no-launch-profile
```

**Publish Release:**
```powershell
dotnet publish AgentOrchestrator\AgentOrchestrator.csproj -c Release -r win-x64 --self-contained false
```

**Run Built-in Tests:**
```powershell
cd AgentOrchestrator
dotnet run --no-launch-profile -- --self-test
dotnet run --no-launch-profile -- --webapp-smoke
dotnet run --no-launch-profile -- --ui-smoke
```

### License

Distributed under the **MIT License**. See [LICENSE](LICENSE) for details.
Based on [Y-LAI_Lab](https://github.com/An0sTheGreat/Y-LAI_Lab) by An0sTheGreat.

---

<a id="русский"></a>

## Русский

**Agent Orchestrator** — настольное приложение для Windows (WPF, .NET 8) для работы с локальными GGUF-моделями и удалёнными API (OpenRouter, OpenAI-совместимые серверы, Ollama, LM Studio) в режимах **Чат**, **Код** и автономного **Запуска проекта**.

Этот репозиторий является портом проекта [An0sTheGreat/Y-LAI_Lab](https://github.com/An0sTheGreat/Y-LAI_Lab) на C#, выполненным с помощью **Google AI Studio (Gemini)**.

### Отличия от оригинального проекта

По сравнению с оригиналом `Y-LAI_Lab` (где WPF-оболочка запускала внешний Python-движок `orchestrator.py`):

1. **Движок полностью переписан на C# (`Engine/`):**
   - Вся логика оркестратора перенесена из Python в нативный C# (`Engine/ChatAndProjectEngine.cs`, `Engine/CodeLoopEngine.cs`, `Engine/CodeTools.cs`, `Engine/ApiClient.cs`, `Engine/LlamaManager.cs`, `Engine/ConfigAndRoles.cs`, `Engine/ContextAndHistory.cs`, `Engine/WebAndMathTools.cs`, `Engine/InProcessRunner.cs`).
   - Чат, цикл разработки, инструменты работы с файлами/терминалом/вебом, сжатие контекста и управление `llama-server` работают в одном процессе — **установка Python не требуется**.
2. **Полная двуязычная локализация (RU / EN):**
   - Добавлена локализация настольного интерфейса и веб-приложения (`Localization.cs`, `Locales/en.json`, `Locales/ru.json`, `web/`) с мгновенным переключением языка в настройках.
3. **Чистая структура решения Visual Studio:**
   - Проект оформлен как стандартное решение `.NET 8` (`AgentOrchestrator.sln` + `AgentOrchestrator/`), а шаблоны проектов, промпты, встроенные навыки и `config.json` вынесены в отдельную папку `AgentOrchestrator/Workflow/`.
4. **Адаптированные и проверенные автотесты:**
   - Встроенные проверки `--self-test`, `--webapp-smoke` и `--ui-smoke` обновлены под C#-движок и локализованный интерфейс и проходят с кодом `0`.

### Возможности и использование

- **Мультиролевой оркестратор:** настройка ролей **Planner**, **Implementer**, **Reviewer**, **Voice** и пользовательских воркеров с отдельными моделями, контекстом, параметрами рассуждений и редактируемыми промптами.
- **Локальные и облачные модели:**
  - Встроенный **Models Hub** для поиска и докачки GGUF и моделей генерации изображений с Hugging Face с оценкой совместимости по VRAM/RAM.
  - Управление локальным `llama.cpp` (`llama-server`) или подключение OpenRouter / OpenAI-compatible / Ollama / LM Studio с шифрованным локальным хранением ключей.
- **Три рабочих режима:**
  - **Чат:** диалог с прикреплением файлов и изображений, сворачиваемым ходом рассуждений, живой статистикой скорости генерации и веб-поиском.
  - **Код:** ассистент разработки с разграничением прав папок (`read`/`write`), просмотром diff-изменений, встроенным терминалом (`xterm.js`), встроенным браузером и поддержкой режима Pi.
  - **Запуск проекта:** автономное выполнение задач по `PROJECT.md` / `STATE.md` с циклами ревью и подтверждением команд в песочнице.
- **Голос и мобильный веб-доступ:**
  - Офлайн-диктовка (`sherpa-onnx`), синтез речи (`Kokoro` / `Chatterbox`), голосовой режим и встроенный веб-интерфейс (`WebServer.cs` + `web/`).

### Структура проекта

```text
├── AgentOrchestrator/
│   ├── Engine/         # C#-оркестратор, инструменты, API-клиент, менеджер llama-server
│   ├── Locales/        # Словари локализации (en.json, ru.json)
│   ├── Workflow/       # Базовый config.json, prompts/, skills/, pi/ и шаблоны .md
│   ├── web/            # Встроенное веб-приложение
│   ├── Assets/, Fonts/, Terminal/
│   └── AgentOrchestrator.csproj
├── AgentOrchestrator.sln
├── .gitignore
├── LICENSE
└── README.md
```

### Сборка и запуск

**Требования:**
- Windows 10 / Windows 11 (x64)
- [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) (или Visual Studio 2022+ с компонентом разработки классических приложений .NET)

**Visual Studio (рекомендуется):**
1. Откройте `AgentOrchestrator.sln` в Visual Studio 2022+.
2. Выберите конфигурацию `Debug` или `Release` (`Any CPU`) и нажмите **F5** (или **Сборка → Собрать решение** / **Опубликовать**).

**Сборка и запуск из командной строки:**
```powershell
dotnet build AgentOrchestrator.sln
dotnet run --project AgentOrchestrator\AgentOrchestrator.csproj --no-launch-profile
```

**Публикация Release-сборки:**
```powershell
dotnet publish AgentOrchestrator\AgentOrchestrator.csproj -c Release -r win-x64 --self-contained false
```

**Запуск встроенных тестов:**
```powershell
cd AgentOrchestrator
dotnet run --no-launch-profile -- --self-test
dotnet run --no-launch-profile -- --webapp-smoke
dotnet run --no-launch-profile -- --ui-smoke
```

### Лицензия

Проект распространяется по лицензии **MIT**. Подробнее см. в файле [LICENSE](LICENSE).
Основан на оригинальном проекте [Y-LAI_Lab](https://github.com/An0sTheGreat/Y-LAI_Lab) (An0sTheGreat).
