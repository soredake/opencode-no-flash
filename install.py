#!/usr/bin/env python3
"""Install the opencode-no-flash shim in front of opencode without changing the
real opencode binaries.

Targets:
  1. Stable PATH shim: copies the shim to
     %LOCALAPPDATA%\\Programs\\opencode-no-flash\\opencode.exe and puts that
     folder first in the user PATH. WinGet updates only touch its own package
     folder and WinGet\\Links, so they do not replace this shim. On each start
     the shim finds the current real opencode.exe through the WinGet link or
     the newest WinGet package folder.
  2. The desktop app's bundled opencode-cli.exe: the real file is renamed to
     opencode-cli.real.exe, the shim is copied as opencode-cli.exe, and the
     target path goes into opencode-cli.exe.target.

The user PATH edit is small and type-preserving: it keeps the registry value
type (REG_SZ or REG_EXPAND_SZ), keeps all existing entries and variables as
written, adds one folder at the front, and removes only that added entry on
uninstall.

Usage:
  python install.py [--uninstall]
"""
import argparse
import ctypes
import json
import os
import shutil
import subprocess
import sys
import winreg
from ctypes import wintypes
from pathlib import Path

HERE = Path(__file__).resolve().parent
SHIM = HERE / "OpenCodeShim.exe"
ENV_KEY_NAME = "Environment"
MAX_ENV_VALUE = 32767
WINGET_PACKAGE_PREFIX = "anomaly.opencode_"


def local_app_data() -> Path:
    return Path(os.environ.get("LOCALAPPDATA", str(Path.home() / "AppData" / "Local")))


def stable_dir() -> Path:
    return local_app_data() / "Programs" / "opencode-no-flash"


def stable_exe() -> Path:
    return stable_dir() / "opencode.exe"


def state_file() -> Path:
    return stable_dir() / "install-state.json"


def winget_link() -> Path:
    return local_app_data() / "Microsoft" / "WinGet" / "Links" / "opencode.exe"


def desktop_dir() -> Path:
    return local_app_data() / "Programs" / "ai.opencode.desktop"


def move_aside(path: Path):
    """Rename a running exe so its original path becomes free."""
    for suffix in (".old", f".{os.getpid()}.old"):
        old = Path(str(path) + suffix)
        try:
            if old.exists() or old.is_symlink():
                old.unlink()
        except OSError:
            pass
        if old.exists() or old.is_symlink():
            continue
        try:
            path.rename(old)
            return True
        except OSError:
            continue
    return False


def copy_shim(dst: Path):
    dst.parent.mkdir(parents=True, exist_ok=True)
    try:
        shutil.copyfile(SHIM, dst)
    except PermissionError:
        # A running shim locks its exe against overwrite; rename it first.
        if not move_aside(dst):
            raise
        shutil.copyfile(SHIM, dst)


def remove_file(path: Path):
    try:
        path.unlink()
        return True
    except FileNotFoundError:
        return True
    except PermissionError:
        if move_aside(path):
            return True
        print(f"Cannot remove running file: {path}; restart OpenCode and delete it later.", file=sys.stderr)
        return False
    except OSError as exc:
        print(f"Cannot remove {path}: {exc}", file=sys.stderr)
        return False


def load_state():
    path = state_file()
    if path.exists():
        try:
            return json.loads(path.read_text(encoding="utf-8"))
        except Exception:
            pass
    return {}


def save_state(state):
    path = state_file()
    path.parent.mkdir(parents=True, exist_ok=True)
    path.write_text(json.dumps(state, indent=2) + "\n", encoding="utf-8")


# --- Windows user PATH handling ------------------------------------------------

def broadcast_env_change():
    try:
        user32 = ctypes.WinDLL("user32", use_last_error=True)
        send = user32.SendMessageTimeoutW
        send.argtypes = [
            wintypes.HWND, wintypes.UINT, wintypes.WPARAM, wintypes.LPARAM,
            wintypes.UINT, wintypes.UINT, ctypes.POINTER(ctypes.c_size_t),
        ]
        send.restype = ctypes.c_size_t
        result = ctypes.c_size_t()
        text = ctypes.create_unicode_buffer("Environment")
        lparam = ctypes.cast(text, ctypes.c_void_p).value
        send(0xFFFF, 0x001A, 0, lparam, 0x0002, 5000, ctypes.byref(result))
    except Exception:
        pass


def read_user_path():
    """Return (raw_value_or_None, registry_type, value_existed).

    Read the registry value directly. Do not use os.environ: it contains the
    merged and expanded process PATH, not the user PATH value.
    """
    try:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, ENV_KEY_NAME, 0, winreg.KEY_QUERY_VALUE) as key:
            try:
                value, value_type = winreg.QueryValueEx(key, "Path")
            except FileNotFoundError:
                return None, winreg.REG_EXPAND_SZ, False
            if not isinstance(value, str):
                raise RuntimeError(f"Unexpected user PATH value type: {type(value)}")
            return value, value_type, True
    except FileNotFoundError:
        return None, winreg.REG_EXPAND_SZ, False


def write_user_path(value: str, value_type: int):
    if value_type not in (winreg.REG_SZ, winreg.REG_EXPAND_SZ):
        raise RuntimeError(f"Unsupported user PATH registry type: {value_type}")
    if len(value) > MAX_ENV_VALUE:
        raise RuntimeError(f"User PATH is too long ({len(value)} chars); not changing it.")
    with winreg.CreateKeyEx(winreg.HKEY_CURRENT_USER, ENV_KEY_NAME, 0, winreg.KEY_SET_VALUE) as key:
        winreg.SetValueEx(key, "Path", 0, value_type, value)
    broadcast_env_change()


def delete_user_path_value():
    try:
        with winreg.OpenKey(winreg.HKEY_CURRENT_USER, ENV_KEY_NAME, 0, winreg.KEY_SET_VALUE) as key:
            winreg.DeleteValue(key, "Path")
        broadcast_env_change()
    except FileNotFoundError:
        pass


def normalize_path_entry(entry: str) -> str:
    """Normalize an entry for comparison only; the raw text is never changed."""
    text = entry.strip()
    if len(text) >= 2 and text[0] == '"' and text[-1] == '"':
        text = text[1:-1].strip()
    if not text:
        return ""
    try:
        text = os.path.expandvars(text)
        text = os.path.normpath(text)
    except Exception:
        pass
    return os.path.normcase(text)


def path_entry_matches(entry: str, directory: Path) -> bool:
    norm = normalize_path_entry(entry)
    target = normalize_path_entry(str(directory))
    return bool(norm) and norm == target


def ensure_user_path_entry(raw, directory: Path):
    """Return (new_raw, changed, added).

    Add directory at the front only when the first real entry is not already
    this directory. Existing text, order, empty entries, quotes and variables
    stay exactly as they are.
    """
    raw = raw or ""
    for entry in raw.split(";"):
        if not normalize_path_entry(entry):
            continue
        if path_entry_matches(entry, directory):
            return raw, False, False
        break
    directory_text = str(directory)
    if not raw:
        return directory_text, True, True
    return directory_text + ";" + raw, True, True


def remove_user_path_entry(raw, directory: Path):
    """Remove the first entry that matches directory. Keep all other text."""
    if not raw:
        return raw, False
    parts = raw.split(";")
    for index, entry in enumerate(parts):
        if path_entry_matches(entry, directory):
            return ";".join(parts[:index] + parts[index + 1:]), True
    return raw, False


# --- WinGet / desktop target handling -----------------------------------------

def find_winget_package_exe():
    packages = local_app_data() / "Microsoft" / "WinGet" / "Packages"
    if not packages.is_dir():
        return None
    candidates = []
    try:
        for item in packages.iterdir():
            if not item.is_dir():
                continue
            if not item.name.lower().startswith(WINGET_PACKAGE_PREFIX):
                continue
            exe = item / "opencode.exe"
            if not exe.is_file():
                continue
            try:
                stamp = exe.stat().st_mtime
            except OSError:
                stamp = 0
            candidates.append((stamp, item.name.lower(), exe))
    except OSError:
        return None
    if not candidates:
        return None
    candidates.sort(reverse=True)
    return candidates[0][2]


def restore_winget_link():
    """Restore a WinGet link that the old installer replaced with the shim."""
    link = winget_link()
    target_file = Path(str(link) + ".target")
    if not target_file.exists():
        return False
    real = None
    try:
        text = target_file.read_text(encoding="utf-8").strip()
        if text:
            real = Path(text)
    except OSError:
        pass
    if real is not None and not real.is_absolute():
        real = link.parent / real
    if real is None or not real.exists():
        real = find_winget_package_exe()
    if real is None or not real.exists():
        print(f"Cannot restore WinGet link {link}: real binary not found.", file=sys.stderr)
        return False

    link.parent.mkdir(parents=True, exist_ok=True)
    try:
        if link.is_symlink():
            if not link.exists():
                link.unlink()
        elif link.exists():
            link.unlink()
    except PermissionError:
        # The old shim can still be running from the WinGet link path.
        if not move_aside(link):
            print(f"Cannot move old WinGet link {link}; close OpenCode and try again.", file=sys.stderr)
            return False
    except OSError as exc:
        print(f"Cannot replace WinGet link {link}: {exc}", file=sys.stderr)
        return False

    if not (link.exists() or link.is_symlink()):
        try:
            os.symlink(str(real), str(link))
        except OSError:
            shutil.copyfile(real, link)
    try:
        target_file.unlink()
    except OSError as exc:
        print(f"Cannot remove old target file {target_file}: {exc}", file=sys.stderr)
    print(f"WinGet link restored: {link} -> {real}")
    return True


def install_stable(state):
    directory = stable_dir()
    exe = stable_exe()
    if ";" in str(directory):
        print(f"Stable folder path contains ';'; PATH not changed: {directory}", file=sys.stderr)
        return False
    copy_shim(exe)
    raw, value_type, existed = read_user_path()
    if value_type not in (winreg.REG_SZ, winreg.REG_EXPAND_SZ):
        print(f"Unsupported user PATH registry type {value_type}; PATH not changed.", file=sys.stderr)
        return False
    new_raw, changed, added = ensure_user_path_entry(raw, directory)
    if changed:
        write_user_path(new_raw, value_type)
        print(f"User PATH updated: added {directory} at the front")
    else:
        print(f"User PATH already starts with {directory}")
    path_existed = state.get("path_existed", existed)
    path_added = bool(state.get("path_added")) or added
    state.clear()
    state["path_existed"] = path_existed
    state["path_added"] = path_added
    save_state(state)
    print(f"Stable shim installed: {exe}")
    return True


def install_desktop():
    d = desktop_dir()
    exe = d / "opencode-cli.exe"
    real = d / "opencode-cli.real.exe"
    target_file = Path(str(exe) + ".target")
    if target_file.exists() and exe.exists() and real.exists():
        copy_shim(exe)
        print(f"Desktop shim updated: {exe}")
        return
    if not exe.exists():
        print(f"Desktop opencode-cli.exe not found; skipping desktop shim: {exe}")
        return
    if real.exists():
        print(f"{real} already exists but shim is not complete; skipping desktop shim.", file=sys.stderr)
        return
    exe.rename(real)
    copy_shim(exe)
    target_file.write_text(real.name, encoding="utf-8")
    print(f"Desktop shim installed: {exe} -> {real}")


def uninstall_stable_path(state):
    raw, value_type, existed = read_user_path()
    if raw is None:
        return
    if value_type not in (winreg.REG_SZ, winreg.REG_EXPAND_SZ):
        print(f"Unsupported user PATH registry type {value_type}; PATH not changed.", file=sys.stderr)
        return
    if not state:
        if any(path_entry_matches(part, stable_dir()) for part in raw.split(";")):
            print(f"Install state is missing; PATH entry kept: {stable_dir()}", file=sys.stderr)
        return
    if not state.get("path_added"):
        if any(path_entry_matches(part, stable_dir()) for part in raw.split(";")):
            print(f"User PATH entry was present before install; kept: {stable_dir()}")
        return
    new_raw, removed = remove_user_path_entry(raw, stable_dir())
    if not removed:
        print(f"User PATH entry not found: {stable_dir()}")
        return
    if new_raw == "" and state.get("path_existed") is False:
        delete_user_path_value()
    else:
        write_user_path(new_raw, value_type)
    print(f"User PATH restored: removed {stable_dir()}")


def uninstall_desktop():
    exe = desktop_dir() / "opencode-cli.exe"
    real = desktop_dir() / "opencode-cli.real.exe"
    target_file = Path(str(exe) + ".target")
    if target_file.exists() and real.exists():
        if exe.exists():
            remove_file(exe)
        try:
            real.rename(exe)
        except OSError as exc:
            print(f"Cannot restore desktop binary {exe}: {exc}", file=sys.stderr)
            return
        try:
            target_file.unlink()
        except OSError:
            pass
        print(f"Desktop shim removed: {exe}")


def remove_stable_files():
    directory = stable_dir()
    try:
        state_file().unlink()
    except FileNotFoundError:
        pass
    except OSError:
        pass
    remove_file(stable_exe())
    try:
        directory.rmdir()
    except OSError:
        pass


def restart_service():
    """Restart through the installed shim, not a stale inherited PATH."""
    try:
        result = subprocess.run([str(stable_exe()), "service", "restart"], check=False, timeout=30)
        if result.returncode == 0:
            print("OpenCode service restart command completed; verify the service if needed.")
            return
        detail = f"exit code {result.returncode}"
    except (OSError, subprocess.TimeoutExpired) as exc:
        detail = str(exc)
    print(f"Could not restart OpenCode service ({detail}); run 'opencode service restart' manually.", file=sys.stderr)


def main() -> int:
    parser = argparse.ArgumentParser()
    parser.add_argument("--uninstall", action="store_true")
    args = parser.parse_args()
    if not SHIM.exists():
        print(f"Shim not built: {SHIM}", file=sys.stderr)
        return 1
    state = load_state()
    if args.uninstall:
        uninstall_stable_path(state)
        restore_winget_link()
        uninstall_desktop()
        remove_stable_files()
        return 0
    restore_winget_link()
    if not install_stable(state):
        return 1
    install_desktop()
    restart_service()
    print("OpenChamber is not restarted automatically. Fully quit and reopen OpenChamber to load the updated PATH.")
    return 0


if __name__ == "__main__":
    raise SystemExit(main())
