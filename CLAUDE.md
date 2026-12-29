# CLAUDE.md

This file provides guidance to Claude Code (claude.ai/code) when working with code in this repository.

> 詳細規範請參考 [docs/](docs/) 目錄下的文件：
> - [docs/architecture.md](docs/architecture.md) — 系統架構、Steamworks 整合、Cache 設計、語言支援
> - [docs/development-guide.md](docs/development-guide.md) — 實作規範、測試寫法、套件升級注意事項、Debugging Tips
> - [TODO.md](TODO.md) — 唯一的待辦清單。新的待辦只加在這裡；整理時從檔案內記錄的 commit 之後看起，不必重掃整個 repo

## Project Overview

AchievoLab is a 64-bit Steam achievement management GUI built with Avalonia 12 (UI) on .NET 10, published as Native AOT (`win-x64`, self-contained). The solution contains three independent executables:

1. **AnSAM** - Main game library interface that discovers Steam games and launches the achievement manager
2. **RunGame** - Per-game achievement/stats editor (launched by AnSAM with AppID as parameter)
3. **MyOwnGames** - Steam Web API-based personal game collection manager (can be used for AnSAM)

All three share the **CommonUtilities** project for common services (image caching, HTTP client, logging).

## Build Commands

### Building the Solution
```powershell
# Build entire solution (Debug configuration)
dotnet build AnSAM.sln -c Debug

# Build entire solution (Release configuration)
dotnet build AnSAM.sln -c Release

# Clean build artifacts
dotnet clean AnSAM.sln
```

### Building Individual Projects
```powershell
dotnet build AnSAM/AnSAM.csproj -c Debug
dotnet build RunGame/RunGame.csproj -c Debug
dotnet build MyOwnGames/MyOwnGames.csproj -c Debug
```

### Running Tests
The test projects use xunit.v3 on Microsoft.Testing.Platform (MTP), which `global.json` selects for `dotnet test`. Run it from the repo root, where `global.json` is found:
```powershell
# All four test projects
dotnet test --solution AnSAM.sln

# One project
dotnet test --project RunGame.Tests/RunGame.Tests.csproj

# One class (run the built test app directly)
.\RunGame.Tests\bin\Debug\net10.0\RunGame.Tests.exe -class RunGame.Tests.StorePlanTests
```
Test projects reference only `CommonUtilities`; they link individual AnSAM / MyOwnGames / RunGame source files with `<Compile Include="../RunGame/..." Link="..." />`. When a test needs an app source file that isn't linked yet, add a matching `<Compile Include>` line to the test .csproj.

### Running the Applications
```powershell
.\output\Debug\x64\net10.0\AnSAM\AnSAM.exe
.\output\Debug\x64\net10.0\RunGame\RunGame.exe <AppID>
.\output\Debug\x64\net10.0\MyOwnGames\MyOwnGames.exe
```

### Publishing (Native AOT)
```powershell
# All three executables (Release, win-x64, self-contained, AOT) + PDB cleanup
.\publish.ps1

# Single project
dotnet publish AnSAM/AnSAM.csproj -c Release -r win-x64 --self-contained true -p:PublishAot=true -o publish/AnSAM
```

## Platform Requirements

- **Target Framework**: net10.0
- **UI / Runtime**: Avalonia 12, .NET 10, Native AOT (`PublishAot=true`)
- **Minimum OS**: Windows 10 version 2004 (10.0.19041.0)
- **Architecture**: x64 only (Steam client is 64-bit)

## Python 環境規範

- 本機系統全域 Python 已移除，所有 Python 環境統一由 `uv` 管理（預設使用 Python 3.12）。
- 執行腳本請一律使用 `uv run python <script.py>`，或透過 `uv run --with <pkg> python <script.py>` 載入臨時依賴。
- 專案依賴請使用 `uv add <package>` 或 `uv sync` 管理。
- 禁止直接呼叫全域 `python`、`python3` 或 `pip` 指令。
- 本專案目前沒有 Python 依賴；一次性腳本請使用 `uv run --no-project`，不要為此在 repo 中建立 `pyproject.toml` 或 `.venv`。
