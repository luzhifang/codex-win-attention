"""Read one Codex hook event and launch the Windows card host."""
import base64
import fcntl
import hashlib
import json
import os
from pathlib import Path
import re
import secrets
import shutil
import subprocess
import sys
import tempfile
import time

SOURCE = Path(__file__).with_name("win-attention.cs")
EVENTS = {
    "PermissionRequest": ("需要授权", "⚠", "#FBBF24", "8"),
    "Stop": ("本轮已结束", "✓", "#34D399", "2"),
    "PostCompact": ("对话已压缩", "≡", "#60A5FA", "2"),
    "PreToolUse": ("需要你确认", "?", "#C084FC", "8"),
}
WINDOWS_CWD = "/mnt/c"


def clean(value, limit=140):
    if not isinstance(value, str):
        return ""
    value = " ".join(value.split())
    return value if len(value) <= limit else value[:limit - 1] + "…"


def summarize(event, data):
    tool_input = data.get("tool_input")
    if not isinstance(tool_input, dict):
        tool_input = {}
    if event == "PermissionRequest":
        return clean(tool_input.get("description")) or clean(data.get("tool_name"))
    if event == "Stop":
        return clean(data.get("last_assistant_message"))
    if event == "PostCompact":
        return {"manual": "手动压缩", "auto": "自动压缩"}.get(data.get("trigger"), "")
    questions = tool_input.get("questions")
    if isinstance(questions, list) and questions and isinstance(questions[0], dict):
        return clean(questions[0].get("question"))
    return ""


def find_tty():
    # The hook's stdin is a JSON pipe. The foreground TUI owns the PTY.
    pid = os.getppid()
    while pid > 1:
        proc = Path("/proc") / str(pid)
        for fd in ("0", "1", "2"):
            try:
                target = os.readlink(proc / "fd" / fd)
            except OSError:
                continue
            if re.fullmatch(r"/dev/pts/\d+", target):
                return target
        try:
            pid = int((proc / "stat").read_text().rsplit(")", 1)[1].split()[1])
        except (OSError, ValueError, IndexError):
            break
    return ""


def find_thread_name(session):
    if not session:
        return ""
    home = Path(os.environ.get("CODEX_HOME") or Path.home() / ".codex").expanduser()
    name = ""
    try:
        with (home / "session_index.jsonl").open(encoding="utf-8", errors="replace") as index:
            for line in index:
                try:
                    entry = json.loads(line)
                except ValueError:
                    continue
                if isinstance(entry, dict) and entry.get("id") == session:
                    name = clean(entry.get("thread_name"))
    except OSError:
        return ""
    return name


def convert_path(path, direction):
    return subprocess.check_output(["wslpath", direction, str(path)], encoding="utf-8").strip()


def app_dir():
    # -EncodedCommand avoids quoting across the WSL interop boundary. Read the
    # PowerShell result as UTF-8 even when the Windows profile name is Unicode.
    command = '[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false); [Console]::Write($env:LOCALAPPDATA)'
    encoded = base64.b64encode(command.encode("utf-16-le")).decode("ascii")
    output = subprocess.check_output(
        ["powershell.exe", "-NoProfile", "-NonInteractive", "-EncodedCommand", encoded],
        cwd=WINDOWS_CWD, timeout=10, encoding="utf-8",
    )
    directory = Path(convert_path(output.strip(), "-u")) / "codex-win-attention"
    directory.mkdir(parents=True, exist_ok=True)
    return directory


def ensure_exe(directory):
    source = SOURCE.read_bytes()
    version = hashlib.sha256(source).hexdigest()[:16]
    executable = directory / f"codex-attention-{version}.exe"
    if executable.is_file():
        return executable

    compiler = Path(WINDOWS_CWD) / "Windows/Microsoft.NET/Framework64/v4.0.30319/csc.exe"
    with tempfile.TemporaryDirectory(prefix="build-", dir=directory) as temp:
        work = Path(temp)
        source_path = work / SOURCE.name
        source_path.write_bytes(source)
        output = work / executable.name
        wpf = convert_path(compiler.parent / "WPF", "-w")
        refs = ["PresentationFramework", "PresentationCore", "WindowsBase", "UIAutomationClient", "UIAutomationTypes"]
        result = subprocess.run(
            [str(compiler), "/nologo", "/target:winexe", "/optimize+", "/codepage:65001",
             "/out:" + convert_path(output, "-w"),
             *[f"/r:{wpf}\\{ref}.dll" for ref in refs],
             "/r:System.Xaml.dll", "/r:System.Drawing.dll", "/r:System.Web.Extensions.dll",
             convert_path(source_path, "-w")],
            cwd=work, capture_output=True, timeout=45,
        )
        if result.returncode:
            (directory / "build.log").write_bytes(result.stdout + result.stderr)
            raise RuntimeError("Windows host compilation failed; see build.log")
        try:
            output.replace(executable)
        except PermissionError:
            if not executable.is_file():
                raise
    return executable


def read_marker(path):
    try:
        return path.read_text(encoding="utf-8-sig").strip()
    except (FileNotFoundError, PermissionError):
        return ""


def probe_tab(directory, probe, terminal):
    ready = directory / f"ready-{probe}"
    found = directory / f"found-{probe}"
    try:
        deadline = time.monotonic() + 15
        while time.monotonic() < deadline:
            if found.exists():
                return
            marker = read_marker(ready)
            if marker.isascii() and marker.isdecimal() and 1 <= int(marker) <= 99:
                break
            time.sleep(0.05)
        else:
            return

        deadline = time.monotonic() + 6
        try:
            while time.monotonic() < deadline and not found.exists():
                terminal.write(f"\x1b]9;4;1;{marker}\x07".encode("ascii"))
                time.sleep(0.1)
        finally:
            restore = read_marker(found)
            if not re.fullmatch(r"[0-4];\d{1,3}", restore):
                restore = "0;0"
            terminal.write(f"\x1b]9;4;{restore}\x07".encode("ascii"))
    finally:
        ready.unlink(missing_ok=True)
        found.unlink(missing_ok=True)


def show_card(payload, tty):
    directory = app_dir()
    executable = ensure_exe(directory)
    with open(tty or os.devnull, "wb", buffering=0) as terminal:
        if tty:
            # Lock the PTY inode across concurrent hooks, without a lock file.
            fcntl.flock(terminal, fcntl.LOCK_EX)
            payload["probe"] = secrets.token_hex(10)
        encoded = base64.b64encode(json.dumps(payload, ensure_ascii=False).encode("utf-8"))
        subprocess.Popen(
            [str(executable), encoded.decode("ascii")], cwd=WINDOWS_CWD, start_new_session=True,
            stdin=subprocess.DEVNULL, stdout=subprocess.DEVNULL, stderr=subprocess.DEVNULL,
        )
        if tty:
            probe_tab(directory, payload["probe"], terminal)


def dispatch(data, demo=False):
    if not os.environ.get("WSL_DISTRO_NAME") or not shutil.which("powershell.exe"):
        return
    event = data.get("hook_event_name")
    if event not in EVENTS or (event == "PreToolUse" and data.get("tool_name") != "request_user_input"):
        return
    if event == "Stop" and data.get("stop_hook_active"):
        return
    label, glyph, color, progress = EVENTS[event]
    tty = find_tty() if os.environ.get("WT_SESSION") else ""
    project = clean(Path(data.get("cwd") or os.getcwd()).name, 50) or "/"
    session = data.get("session_id") or os.environ.get("WT_SESSION") or tty or project
    payload = {
        "key": event + ":" + session, "project": project, "label": label,
        "summary": summarize(event, data), "glyph": glyph, "color": color,
        "progress": progress, "demo": "1" if demo else "0",
        "thread_name": find_thread_name(data.get("session_id")),
    }
    if demo:
        show_card(payload, tty)
        return

    log_dir = os.environ.get("PLUGIN_DATA")
    if log_dir:
        Path(log_dir).mkdir(parents=True, exist_ok=True)
    log = (Path(log_dir) / "notify.log").open("ab") if log_dir else open(os.devnull, "ab")
    with log:
        worker = subprocess.Popen(
            [sys.executable, str(SOURCE.with_name("notify.py")), "--worker", tty],
            stdin=subprocess.PIPE, stdout=subprocess.DEVNULL, stderr=log, start_new_session=True,
        )
        with worker.stdin:
            worker.stdin.write(json.dumps(payload).encode("utf-8"))


def main():
    if sys.argv[1:2] == ["--worker"]:
        show_card(json.load(sys.stdin), sys.argv[2])
        return
    demo = sys.argv[1:] == ["--demo"]
    try:
        data = json.load(sys.stdin)
        if isinstance(data, dict):
            dispatch(data, demo)
    except (OSError, ValueError, RuntimeError, subprocess.SubprocessError) as error:
        if demo:
            raise
        print(f"codex-win-attention: {error}", file=sys.stderr)
    if not demo:
        print("{}")


if __name__ == "__main__":
    main()
