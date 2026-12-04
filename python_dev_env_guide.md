# Python Development Environment Setup Guide

- This guide walks through building an isolated Python development environment on **Windows, macOS, and Linux** while minimizing system dependencies and storage overhead.
- It is designed for Python (including MicroPython) workflows in data science, IoT, AI, robotics (ROS2), and automated control.
- **CodeNix** automates every step in this guide (installation and updates); this document explains the underlying architecture and how to set it up manually.

## 1. CLI Essentials (PowerShell / Zsh / Bash)

> Building and maintaining your own development environment requires familiarity with basic Command Line Interface (CLI) commands.

- A **CLI** lets you control the operating system and developer tools using text commands.
  - **Windows**: **PowerShell 7 (`pwsh`)** is recommended over Command Prompt (`cmd`) because it is modern and closely aligned with Unix shells. (Press `Win + R`, type `pwsh` or `powershell`, and press `Enter`.)
  - **macOS / Linux**: Use **`zsh`** in your terminal (built in on macOS; `zsh` or `bash` on Linux).
- Operating systems organize files and folders in a **tree structure**.
  - The top-level directory is the **root**: Windows includes a drive letter (e.g., `C:\`), while macOS and Linux start at `/`.
  - Path separators: Windows uses `\` (or `/`); macOS and Linux use `/`.

```text
<install-root> (e.g., C:\VSCode or ~/.codenix)
├─ Code.exe (or code / Visual Studio Code.app)
├─ launcher(.exe)
└─ data/
   ├─ bin/                 # pip wrapper, oh-my-posh, Modern Unix tools
   ├─ extensions/          # VS Code extensions
   ├─ user-data/           # VS Code settings and terminal history
   ├─ venvs/global/        # CodeNix global Python virtual environment
   ├─ cache/               # uv package cache and shell init cache
   ├─ codenix.env          # Shared environment variables (KEY=VALUE)
   ├─ env.ps1 / env.zsh    # Shell environment loader scripts
   └─ lib/
      ├─ fonts/            # Coding fonts (.ttf)
      ├─ uv/               # uv binary
      ├─ python/           # uv-managed standalone CPython runtimes
      └─ pwsh/ or zsh/     # Terminal profiles and themes
```

- **Special Path Symbols**
  - `.` : Current working directory
  - `..` : Parent directory
  - `~` : Home directory (Windows: `C:\Users\<username>`, macOS: `/Users/<username>`, Linux: `/home/<username>`)
- **Absolute vs. Relative Paths**
  - Absolute path: Full path starting from the root (e.g., `C:\VSCode\data\lib\python`, `~/.codenix/data/lib/python`)
  - Relative path: Path relative to the current (`.`) or parent (`..`) directory (e.g., `..\..\data`)

### Core Navigation and File Commands

```bash
cd ~                  # Move to the home directory
pwd                   # Print the absolute path of the current directory
ls                    # List files and folders in the current directory
mkdir VS_Code         # Create a directory (md also works on Windows)
mv VS_Code VSCode     # Rename or move a file/directory
rm -r VSCode          # Remove a directory (also works in PowerShell)
```

&lt;details&gt;
&lt;summary&gt;Basic Commands Summary&lt;/summary&gt;

| Command (Windows / Unix) | Description |
| :--- | :--- |
| **cd** | Change working directory |
| **cls / clear** | Clear the terminal screen |
| **dir / ls** | List directory contents |
| **pwd** | Print current working directory |
| **echo** | Print text or environment variables |
| **exit** | Close the current shell |
| **hostname** | Display the computer's host name |
| **tasklist / ps** | List running processes |
| **taskkill / kill** | Terminate a process |
| **which** | Show the full path of a command |

&lt;/details&gt;

&lt;details&gt;
&lt;summary&gt;File Commands Summary&lt;/summary&gt;

| Command (Windows / Unix) | Description |
| :--- | :--- |
| **cp / copy** | Copy files |
| **mv / move** | Move or rename files and folders |
| **rm / del** | Delete files or folders |
| **mkdir / md** | Create a new directory |
| **cat / type** | Display text file contents |
| **find / fd** | Search for files |
| **grep / rg** | Search text with regular expressions |
| **tree** | Display directory structure as a tree |

&lt;/details&gt;

&lt;details&gt;
&lt;summary&gt;Network Commands Summary&lt;/summary&gt;

| Command (Windows / Unix) | Description |
| :--- | :--- |
| **ipconfig / ip a** | Display IP network configuration |
| **ping** | Test network connectivity and latency |
| **netstat / ss** | Display active TCP/IP ports and connections |
| **nslookup** | Query DNS records |
| **tracert / traceroute** | Trace network routes |
| **curl / xh** | Send HTTP requests and download files |
| **ssh** | Connect to a remote server over SSH |

&lt;/details&gt;

## 2. Manual Setup Procedure

### 2.1 Install VS Code (Portable / Isolated Data Layout)

Use the official archive distribution instead of a system installer so extensions and user data stay isolated inside the installation folder.

1. Download the latest VS Code archive for your OS:
   - **Windows (x64)**: `https://update.code.visualstudio.com/latest/win32-x64-archive/stable` (`.zip`)
   - **macOS (Apple Silicon / Intel)**: `darwin-arm64` or `darwin` (`.zip`)
   - **Linux (x64 / arm64)**: `linux-x64` or `linux-arm64` (`.tar.gz`)
2. Extract the archive into your chosen root directory:
   - Windows recommended path: `C:\VSCode` (avoid Desktop or OneDrive-synced folders)
   - macOS / Linux recommended path: `~/.codenix`
   - On macOS, extract with `/usr/bin/ditto -x -k` to preserve `.app` symbolic links, then clear quarantine attributes: `xattr -dr com.apple.quarantine "Visual Studio Code.app"`
3. Create the `data` directory tree (`data/extensions`, `data/user-data`, `data/lib`, `data/bin`, `data/venvs`, `data/cache`) inside the install root.
   - Launching VS Code with `--extensions-dir <root>/data/extensions --user-data-dir <root>/data/user-data` keeps it completely isolated from any system-installed VS Code instance.

### 2.2 Install `uv` and a Standalone CPython Runtime

Instead of the legacy Windows Embeddable Python + `._pth` edit + `get-pip.py` approach, use **`uv`** for a unified cross-platform layout that stays completely isolated from OS system Python (and bypasses PEP 668 `EXTERNALLY-MANAGED` restrictions on Linux and macOS).

1. Download the `uv` release for your platform from [astral-sh/uv Releases](https://github.com/astral-sh/uv/releases/latest) and extract it to `data/lib/uv/`:
   - Windows: `uv-x86_64-pc-windows-msvc.zip` (`uv.exe`)
   - macOS: `uv-aarch64-apple-darwin.tar.gz` (Apple Silicon) / `uv-x86_64-apple-darwin.tar.gz`
   - Linux: `uv-x86_64-unknown-linux-gnu.tar.gz` / `uv-aarch64-unknown-linux-gnu.tar.gz`
2. Set the isolated environment variables, install the latest stable CPython runtime, and create the global virtual environment (`data/venvs/global`):

**Windows (PowerShell)**

```powershell
$env:VSCODE_PORTABLE = "C:\VSCode\data"
$env:UV_PYTHON_INSTALL_DIR = "$env:VSCODE_PORTABLE\lib\python"
$env:UV_CACHE_DIR = "$env:VSCODE_PORTABLE\cache\uv"
$env:UV_PYTHON_PREFERENCE = "only-managed"

C:\VSCode\data\lib\uv\uv.exe python install 3.14 --no-config --no-bin --no-registry
C:\VSCode\data\lib\uv\uv.exe venv --python 3.14 --relocatable --allow-existing --no-python-downloads --no-config --no-project "$env:VSCODE_PORTABLE\venvs\global"
```

**macOS / Linux (Zsh / Bash)**

```bash
export VSCODE_PORTABLE="$HOME/.codenix/data"
export UV_PYTHON_INSTALL_DIR="$VSCODE_PORTABLE/lib/python"
export UV_CACHE_DIR="$VSCODE_PORTABLE/cache/uv"
export UV_PYTHON_PREFERENCE="only-managed"

"$VSCODE_PORTABLE/lib/uv/uv" python install 3.14 --no-config --no-bin --no-registry
"$VSCODE_PORTABLE/lib/uv/uv" venv --python 3.14 --relocatable --allow-existing --no-python-downloads --no-config --no-project "$VSCODE_PORTABLE/venvs/global"
```

### 2.3 Install the `pip` Wrapper (`pip.ps1` / `pip.sh`)

Install the `pip` wrapper from [PlanXLab/utils](https://github.com/PlanXLab/utils) so familiar `pip install` commands seamlessly delegate to `uv pip`. It automatically targets an **active project `.venv`** when present, and falls back to `data/venvs/global` otherwise.

- **Windows**: Save `pip.ps1` to `data\lib\pwsh\bin\pip.ps1`
- **macOS / Linux**: Save `pip.sh` to `data/bin/pip` and make it executable (`chmod +x data/bin/pip && ln -sf pip data/bin/pip3`)

### 2.4 Isolated Environment Configuration (`codenix.env`, `env.ps1`, `env.zsh`)

Modifying the global OS `PATH` via `setx /m PATH` can conflict with other tools and breaks when the folder is moved. Instead, keep environment definitions self-contained inside `data/`:

- `data/codenix.env`: Shared `KEY=VALUE` definitions (`VSCODE_PORTABLE`, `UV_PYTHON_INSTALL_DIR`, `UV_CACHE_DIR`, `UV_TOOL_DIR`, `UV_TOOL_BIN_DIR`, `UV_PYTHON_PREFERENCE=only-managed`, etc.) referenced by `replx`, `replx-ui`, and `replx-agent`.
- `data/env.ps1` (Windows) / `data/env.zsh` (macOS & Linux): Dynamically resolves its own directory (`$PSScriptRoot`, etc.), strips conflicting `PYENV*`, `CONDA_*`, `PYTHONHOME`, and `PYTHONPATH` variables, and prepends CodeNix paths (`data/bin`, `data/venvs/global/Scripts` or `bin`, `data/lib/uv`) to `PATH`.
- Both terminal profiles (`Microsoft.PowerShell_profile.ps1` and `codenix.zshrc`) automatically load this script on startup, so **integrated terminals restore the full environment even when VS Code is launched directly without the launcher**.

### 2.5 Install Coding Fonts

Install `0xProto Nerd Font` (for clear `I`/`l`/`1` distinction and terminal icons) together with `DalseoHealing` (for clean Korean typography).

1. Download the bundled archive: [fonts.zip (PlanXLab/tOS)](https://github.com/PlanXLab/tOS/raw/refs/heads/main/res/fonts.zip)
2. Extract both `.ttf` files (`0xProtoNerdFont-Regular.ttf`, `DalseoHealingMedium.ttf`) into `data/lib/fonts/`.
3. Register them in your user font directory (no administrator privileges required):
   - **Windows**: Select both `.ttf` files → right-click → **Install** (or register under `HKCU\SOFTWARE\Microsoft\Windows NT\CurrentVersion\Fonts`)
   - **macOS**: `cp data/lib/fonts/*.ttf ~/Library/Fonts/`
   - **Linux**: `mkdir -p ~/.local/share/fonts/codenix && cp data/lib/fonts/*.ttf ~/.local/share/fonts/codenix/ && fc-cache -f`

### 2.6 Enhanced Terminal Environment

#### Windows (Portable PowerShell 7 + Oh My Posh)

1. Download `PowerShell-<ver>-win-x64.zip` from [PowerShell 7 Releases](https://github.com/PowerShell/PowerShell/releases/latest) and extract it to `data\lib\pwsh\`.
2. Download `oh-my-posh.exe` from [Oh My Posh Releases](https://github.com/JanDeDobbeleer/oh-my-posh/releases/latest) and place it in `data\lib\pwsh\bin\`.
3. Install the PowerShell modules `PSFzf` and `modern-unix-win` under `data\lib\pwsh\Modules\`.
   - `Terminal-Icons` and `posh-git` are no longer used (`lsd` and `oh-my-posh` handle icons and Git status directly).
   - If the `lsd.exe` bundled in `modern-unix-win` is older than `1.2.0`, replace it with the official `lsd 1.2.0` binary for Windows ACL compatibility.
4. Download `tos.omp.json` (→ `data\lib\pwsh\ohmyposh\themes\`) and `Microsoft.PowerShell_profile.ps1` (→ `data\lib\pwsh\`) from [PlanXLab/utils](https://github.com/PlanXLab/utils).

#### macOS / Linux (`zsh` + `ZDOTDIR` Isolation + Oh My Posh)

1. `zsh` is pre-installed on macOS; on Linux, install it via your package manager if absent (e.g., `sudo apt install -y zsh`).
2. Download the OS binary (`posh-darwin-arm64` / `posh-linux-amd64`, etc.) from [Oh My Posh Releases](https://github.com/JanDeDobbeleer/oh-my-posh/releases/latest) to `data/bin/oh-my-posh` and run `chmod +x`.
3. Download `tos.omp.json` (→ `data/lib/ohmyposh/themes/`) and `codenix.zshrc` (→ `data/lib/zsh/.zshrc`) from [PlanXLab/utils](https://github.com/PlanXLab/utils).
   - Because the VS Code terminal profile sets `ZDOTDIR` to `<root>/data/lib/zsh`, your existing `~/.zshrc` remains completely untouched.
4. Place the OS binaries for Modern Unix tools (`fzf`, `zoxide`, `lsd`, `bat`, `fd`, `rg`, `jq`, `delta`, `sd`, `duf`, `dust`, `btm`, `xh`) in `data/bin/`.

&lt;details&gt;
&lt;summary&gt;Key Terminal Shortcuts and Modern Unix Aliases (Cross-Platform)&lt;/summary&gt;

| Command / Shortcut | Underlying Tool / Action | Description |
| :--- | :--- | :--- |
| `Ctrl+R` | `fzf` | Fuzzy search command history |
| `Ctrl+T` | `fzf` + `fd` | Fuzzy file picker |
| `ls` / `ll` / `la` | `lsd` | Colorized directory listing with icons |
| `cat` | `bat` | Syntax-highlighted file viewer with Git integration |
| `grep` | `rg` | Fast recursive regex search |
| `find` | `fd` | User-friendly file search |
| `sed` | `sd` | Intuitive find-and-replace |
| `du` / `df` | `dust` / `duf` | Visual disk usage tree and free space overview |
| `ps` / `top` | `procs` / `btm` | Modern process list and system monitor |
| `ping` / `http` | `gping` / `xh` | Real-time ping graph and HTTP client |
| `z <dir>` / `zi` | `zoxide` | Jump quickly to frequent directories |
| `??` | CodeNix help | List installed Modern Unix commands |
| `clh` | Clear history | Wipe terminal command history |

&lt;/details&gt;

### 2.7 VS Code Settings and Standard Extensions

1. Copy [PlanXLab/utils/settings.json](https://github.com/PlanXLab/utils/blob/main/settings.json) to `data/user-data/User/settings.json`.
   - Configures Ayu Dark theme, `0xProto Nerd Font Mono` + `DalseoHealing` fonts, isolated OS terminal profiles, `WORKSPACE_ROOT`, and `python-envs.alwaysUseUv: true`.
   - Pylance automatically resolves `site-packages` from the selected interpreter (project `.venv` or global venv) without hardcoded `extraPaths`.
2. Install the 7 standard CodeNix extensions:
   - `teabyii.ayu` (Ayu color & icon theme)
   - `ms-python.python` (Python language support)
   - `ms-python.vscode-pylance` (Static analysis & IntelliSense)
   - `ms-python.vscode-python-envs` (`uv`-powered environment management and terminal auto-activation)
   - `ms-python.debugpy` (Python debugger)
   - `KevinRose.vsc-python-indent` (Python indentation helper)
   - `usernamehw.errorlens` (Inline error and warning highlights)

## 3. Installing Course Packages and Running Scripts

Opening the integrated terminal connects to the global virtual environment (`data/venvs/global`) by default. Use `pip install` for global packages, or `uv init` + `uv add` for isolated per-project environments.

```bash
# 1. Desktop mouse/keyboard automation
pip install pyautogui

# 2. IoT MQTT messaging
pip install paho-mqtt

# 3. MicroPython board development & execution tool (installs replx-agent and pyserial automatically)
pip install replx

# 4. Computer vision & Deep learning 
pip install mediapipe # install opencv-contrib-python automatically
pip install torch torchvision onnx onnxruntime-directml
```

### Recommended Per-Project Virtual Environments (`uv`)

```bash
uv init --python 3.14
uv add numpy replx
uv run main.py
```

### Direct `.py` Execution and `#!replx` Support

In a CodeNix terminal, you can execute Python scripts directly without typing `python`. If the first line of the file is `#!replx`, the profile automatically runs it with `replx` from the active (or global) environment.

```python
#!replx
print("Hello from MicroPython via replx!")
```

```bash
foo.py
./ch1/foo.py
```

## 4. Verification and Package Backup

```bash
# Verify Python and pip
python -c "import this"
python --version
pip -V

# Export installed packages to requirements.txt
pip freeze > requirements.txt

# Recreate the same package set from requirements.txt
pip install -r requirements.txt
```

> **Linux Note**: To access MicroPython boards over USB serial ports (`/dev/ttyUSB*`, `/dev/ttyACM*`), add your user to the `dialout` group once and log back in: `sudo usermod -aG dialout $USER`
