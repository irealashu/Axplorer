# Axplorer

[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](LICENSE)
[![Platform: Windows 11 x64](https://img.shields.io/badge/Platform-Windows%2011%20x64-0078D4.svg)](https://github.com/irealashu/Axplorer)
[![Engine: Axil Stage 8 Win64 DLL](https://img.shields.io/badge/Engine-Axil%20Stage%208%20DLL%20(14%20KB)-38BDF8.svg)](https://github.com/irealashu/Axil)
[![UI: WinUI 3](https://img.shields.io/badge/UI-WinUI%203%20%2F%20.NET%209-8B5CF6.svg)](https://github.com/irealashu/Axplorer)

A true native Windows 11 File Explorer combining a **14.0 KB in-process Win64 PE32+ native engine written in [Axil](https://github.com/irealashu/Axil)** with a clean, modern **C# WinUI 3 (Windows App SDK 1.6)** desktop interface.

---

## Benchmarks vs. Windows Explorer

Measured head-to-head on Windows 11 x64 using [`scripts/benchmark_vs_explorer.ps1`](scripts/benchmark_vs_explorer.ps1) against `Shell.Application` and PowerShell:

| Workload | Scope / Items | Axplorer (Axil Stage 8 DLL) | Windows Explorer / Baseline | Speedup |
| :--- | :--- | ---: | ---: | :---: |
| **User Profile** | 49 items | **`0.07 ms`** | `60.90 ms` | **814.2×** |
| **Drives / This PC** | 2 drives | **`0.04 ms`** | `29.67 ms` | **693.2×** |
| **File Hash** | `Axplorer.exe` (294.9 KB) | **`0.49 ms`** | `147.38 ms` | **297.9×** |
| **Recursive Deep Search** | `axil-lang` (22 hits) | **`0.64 ms`** | `32.79 ms` | **51.2×** |
| **Recursive Folder Stats** | 62 files / 15 dirs | **`0.78 ms`** | `29.25 ms` | **37.4×** |
| **`C:\Windows\System32`** | 4,870 items | **`1.88 ms`** | `18.76 ms` | **10.0×** |
| **`C:\Windows\WinSxS`** | 25,916 items | **`22.00 ms`** | `136.65 ms` | **6.21×** |

---

## Features

### Native Axil Stage 8 Win64 Engine (`engine/axplorer_engine_dll.axil` → `14.0 KB` DLL)
- **Zero child processes & zero pipes**: Loaded directly in-process via P/Invoke (`~2 ns` call overhead).
- **11-Arg Direct `ntdll!NtQueryDirectoryFile`**: 1 MB bulk NTFS kernel directory enumeration (`axil_list_nt`).
- **6-Arg `FindFirstFileExW (FindExInfoBasic | FIND_FIRST_EX_LARGE_FETCH)`**: Recursive BFS search (`axil_deep_search_w`) and folder size/count (`axil_folder_stats`).
- **1 MB Streaming Native File Copy & 64-bit FNV-1a Hashing**: `axil_copy_file_w`, `axil_hash_file_w`, `axil_drives`, `axil_mkdir_w`, `axil_move_w`.
- **100% Native UTF-16LE Unicode**: Full lossless support for Hindi (Devanagari), CJK, Arabic, Cyrillic, and Emoji filenames.

### Modern Windows 11 WinUI 3 Interface
- **Mica Alt Backdrop & Multi-Tab Title Bar**: Drag/reorder tabs (`Ctrl+T`, `Ctrl+W`, `Ctrl+Tab`), automatic **Tab Session Restore**, and Dark/Light theme switching.
- **Dual-Pane Split View (`F3`)**: Independent second pane with one-click **Copy →** / **Move →** transfer actions.
- **Real Windows Shell Thumbnails**: Async `IShellItemImageFactory` live thumbnails for images, videos, PDFs, `.exe`, and `.lnk` in **Details**, **Tiles**, and **Large Icons** views.
- **Instant Global Index Search (`All`)** + **Subfolder Deep Search (`Deep`)** + **Live In-Folder Filter** (`Ctrl+F`).
- **Built-in `.zip` Virtual Browsing**: Double-click `.zip` archives to browse inside like normal folders, plus Compress to ZIP and Extract All.
- **100% Native In-App Recycle Bin**: Parses NTFS `$Recycle.Bin` across all drives with *Restore selected*, *Restore all*, and *Empty Recycle Bin* — never opens `explorer.exe`.
- **100% Native Fluent File Properties (`Alt+Enter`)**: Live rename, editable Read-only/Hidden attributes, Axil folder stats, and FNV-1a + SHA-256 checksums.
- **Quick Look (`Spacebar`)**, **Non-Blocking Background Transfer Progress Bar**, **Git Branch Pill**, **Smart Stem-Only Rename (`F2`)**, **Group By**, **Undo (`Ctrl+Z`)**, **Drag & Drop**, **Windows System Clipboard Sync**, **OneDrive & WSL**, and **Quick Jump (`Ctrl+K`)**.

---

## Keyboard Shortcuts

| Shortcut | Action |
| :--- | :--- |
| `Ctrl+T` / `Ctrl+W` / `Ctrl+Tab` | New tab / Close tab / Next tab |
| `F3` | Toggle Dual-Pane Split View |
| `Spacebar` | Quick Look file preview |
| `Alt+Enter` | Native Properties dialog |
| `Alt+P` | Toggle Details / Preview Pane |
| `Ctrl+K` | Quick Jump & Command Palette |
| `Ctrl+L` / `F4` | Edit address bar path |
| `Ctrl+F` | Focus search bar |
| `Ctrl+Shift+N` | New folder |
| `F2` | Smart rename (selects filename stem) |
| `Ctrl+X` / `Ctrl+C` / `Ctrl+V` / `Ctrl+D` | Cut / Copy / Paste / Duplicate |
| `Ctrl+Z` | Undo last rename or move |
| `Delete` / `Shift+Delete` | Move to Recycle Bin / Permanent delete |
| `Alt+Left` / `Alt+Right` / `Alt+Up` / `Backspace` | Back / Forward / Up |

---

## Installation

Download the latest **`Axplorer-Setup-x64.exe`** or portable **`Axplorer-win-x64.zip`** from the [Releases](https://github.com/irealashu/Axplorer/releases) page.

The installer installs per-user into `%LOCALAPPDATA%\Programs\Axplorer` with Start Menu & Desktop shortcuts, `Win+R` → `axplorer`, *"Open in Axplorer"* folder context menu, and full Windows **Installed Apps** uninstall support.

---

## Building From Source

### Prerequisites
- Windows 10/11 x64
- [.NET 9 SDK](https://dotnet.microsoft.com/download/dotnet/9.0)
- Python 3 + [Axil](https://github.com/irealashu/Axil) (only needed if modifying `engine/axplorer_engine_dll.axil`)

### Build Commands
```powershell
# 1. (Optional) Recompile the Axil Stage 8 Win64 DLL
powershell -ExecutionPolicy Bypass -File .\scripts\build_engine.ps1

# 2. Publish self-contained Axplorer (Release win-x64)
dotnet publish .\src\Axplorer.App\Axplorer.App.csproj -c Release -r win-x64 --self-contained true -p:Platform=x64 -o .\dist\Axplorer-win-x64

# 3. Package ZIP & build standalone Windows Setup installer
Compress-Archive -Path .\dist\Axplorer-win-x64\* -DestinationPath .\dist\Axplorer-1.0.0-win-x64.zip -Force
dotnet publish .\installer\Axplorer.Setup\Axplorer.Setup.csproj -c Release -r win-x64 -p:PublishSingleFile=true --self-contained false -o .\dist\setup
```

---

## License

Licensed under the [MIT License](LICENSE) — Copyright © 2026 **Ashutosh Singh**.
