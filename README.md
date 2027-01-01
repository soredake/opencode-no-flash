# opencode-no-flash

Windows fix for visible console window flashes when OpenCode starts or restarts its background service.

Fixes: https://github.com/anomalyco/opencode/issues/52266

The installer puts a small stable shim at `%LOCALAPPDATA%\Programs\opencode-no-flash\opencode.exe` and adds that folder to the front of your user `PATH`. The shim finds the real WinGet binary at every start, so WinGet updates do not replace the shim. The real OpenCode binaries are not changed for the `PATH` fix.

It also wraps the desktop app's bundled `opencode-cli.exe` the same way. After a successful installation, the installer restarts the OpenCode service through the installed shim. If the restart fails, it reports how to restart it manually.

OpenChamber is **not** restarted automatically. Fully quit and reopen OpenChamber after installation so it inherits the updated `PATH`; its Settings > General > Server > Restart server option restarts its server, but does not necessarily refresh the desktop app's environment.

## Super install

Open PowerShell and run one command:

```powershell
irm https://raw.githubusercontent.com/soredake/opencode-no-flash/main/install.ps1 | iex
```

## Super uninstall

Open PowerShell and run one command:

```powershell
& ([scriptblock]::Create((irm https://raw.githubusercontent.com/soredake/opencode-no-flash/main/install.ps1))) -Uninstall
```

Then restart OpenCode, OpenChamber, and your terminal so they load the restored `PATH`.

## Requirements

- Windows 10 or Windows 11
- Python 3 on `PATH` (`py -3` or `python`)
- OpenCode installed with WinGet

The one-line commands download `install.ps1`, `install.py`, and `OpenCodeShim.exe` from this repo into a temporary folder and run the Python installer. The temporary folder is removed after the run.

## What the installer changes

- Copies the shim to `%LOCALAPPDATA%\Programs\opencode-no-flash\opencode.exe`.
- Adds that folder to the front of the current user `PATH` in `HKCU\Environment`.
- Keeps the existing `PATH` value type, order, quotes, and `%VARIABLE%` text. It adds one entry. Uninstall removes only that entry.
- Wraps `%LOCALAPPDATA%\Programs\ai.opencode.desktop\opencode-cli.exe` when that desktop app file exists. The original file is renamed to `opencode-cli.real.exe`.
- Restores an old replaced WinGet link, if one exists.
- Does not replace or patch WinGet package binaries.

## How the shim works

- `opencode serve --service` gets a hidden console and stays alive as the parent of the real service binary.
- `opencode service start` and `opencode service restart` start the service without a visible console window.
- Interactive commands such as `opencode`, `opencode tui`, and `opencode run` make sure the hidden service is already running before they start.
- All other commands go to the real binary with the same input, output, and exit code.
- The real binary is found from the WinGet link, or from the newest WinGet package folder when the link is missing.

## Manual install and uninstall

If you cloned the repo instead:

```powershell
git clone https://github.com/soredake/opencode-no-flash.git
cd opencode-no-flash
python install.py
```

Uninstall:

```powershell
python install.py --uninstall
```

## Verify

Open a new terminal and run:

```powershell
(Get-Command opencode).Source
opencode --version
```

The first command should print:

```text
C:\Users\<you>\AppData\Local\Programs\opencode-no-flash\opencode.exe
```

Then start the service and check that no console window flashes:

```powershell
opencode service restart
```

Fully quit and reopen OpenChamber after install or uninstall so it inherits the updated `PATH`. The installer does not restart the OpenChamber desktop app.

## Files

- `OpenCodeShim.cs` - source code for the shim.
- `OpenCodeShim.exe` - compiled shim used by the installer.
- `install.py` - portable installer and uninstaller.
- `install.ps1` - one-line PowerShell downloader and runner.

## Build the shim

Build with the C# compiler that comes with Windows:

```powershell
cd opencode-no-flash
C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe -nologo -target:exe -out:OpenCodeShim.exe OpenCodeShim.cs
```
