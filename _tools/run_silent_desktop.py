#!/usr/bin/env python3
# -*- coding: utf-8 -*-
r"""在独立 Win32 隐藏桌面中静默运行 GUI / WPF 自动化测试进程。

机制：
- CreateDesktopW 新建唯一命名的隐藏桌面（不调用 SwitchDesktop），子进程通过
  STARTUPINFOW.lpDesktop = "<WindowStation>\<desktop>" 运行其上：窗口能正常创建、
  显示并获得桌面内前台焦点，但不会出现在用户当前桌面，也不会抢走主桌面焦点。
- 子进程 stdout / stderr 重定向到匿名可继承管道，由后台线程持续读取、增量 UTF-8
  解码（errors="replace"）并实时转发到当前控制台，避免管道写满导致子进程死锁。
- 子进程以 CREATE_SUSPENDED 启动，先放入 Job Object（KILL_ON_JOB_CLOSE）再恢复，
  超时、Ctrl+C 或启动器异常退出时整棵进程树（含孙进程）都会被结束。
- 子进程退出并关闭全部句柄后，循环重试 CloseDesktop（首次可能 ERROR_BUSY），
  确保隐藏桌面被干净回收。

用法：
    python -X utf8 ZZsnap/_tools/run_silent_desktop.py ^
        [--timeout 180] [--cwd <dir>] [--env KEY=VALUE]... [--quiet-banner] ^
        -- <exe_or_cmd> [args...]

退出码：透传子进程退出码；超时为 124；Ctrl+C / Ctrl+Break 为 130；
未找到可执行文件为 127；用法或启动失败为 2 / 1。
"""
from __future__ import annotations

import argparse
import codecs
import ctypes
import os
import secrets
import shutil
import signal
import subprocess
import sys
import threading
import time
from ctypes import wintypes

if os.name != "nt":
    raise SystemExit("run_silent_desktop.py 仅支持 Windows")

# ---------------------------------------------------------------------------
# Win32 常量
# ---------------------------------------------------------------------------
DESKTOP_ALL_ACCESS = 0x000F01FF
STARTF_USESTDHANDLES = 0x00000100
CREATE_SUSPENDED = 0x00000004
CREATE_NO_WINDOW = 0x08000000
CREATE_UNICODE_ENVIRONMENT = 0x00000400
JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE = 0x00002000
JOB_OBJECT_EXTENDED_LIMIT_INFO_CLASS = 9
HANDLE_FLAG_INHERIT = 0x00000001
UOI_NAME = 2
GENERIC_READ = 0x80000000
FILE_SHARE_READ = 0x00000001
FILE_SHARE_WRITE = 0x00000002
OPEN_EXISTING = 3
ERROR_INVALID_HANDLE = 6
ERROR_BROKEN_PIPE = 109
ERROR_BUSY = 170
WAIT_OBJECT_0 = 0
WAIT_TIMEOUT = 0x00000102
INVALID_HANDLE_VALUE = ctypes.c_void_p(-1).value
PUMP_JOIN_TIMEOUT_S = 10.0
DESKTOP_CLOSE_TIMEOUT_S = 5.0

# ---------------------------------------------------------------------------
# Win32 结构体
# ---------------------------------------------------------------------------


class SECURITY_ATTRIBUTES(ctypes.Structure):
    _fields_ = [
        ("nLength", wintypes.DWORD),
        ("lpSecurityDescriptor", wintypes.LPVOID),
        ("bInheritHandle", wintypes.BOOL),
    ]


class STARTUPINFOW(ctypes.Structure):
    _fields_ = [
        ("cb", wintypes.DWORD),
        ("lpReserved", wintypes.LPWSTR),
        ("lpDesktop", wintypes.LPWSTR),
        ("lpTitle", wintypes.LPWSTR),
        ("dwX", wintypes.DWORD),
        ("dwY", wintypes.DWORD),
        ("dwXSize", wintypes.DWORD),
        ("dwYSize", wintypes.DWORD),
        ("dwXCountChars", wintypes.DWORD),
        ("dwYCountChars", wintypes.DWORD),
        ("dwFillAttribute", wintypes.DWORD),
        ("dwFlags", wintypes.DWORD),
        ("wShowWindow", wintypes.WORD),
        ("cbReserved2", wintypes.WORD),
        ("lpReserved2", ctypes.POINTER(ctypes.c_byte)),
        ("hStdInput", wintypes.HANDLE),
        ("hStdOutput", wintypes.HANDLE),
        ("hStdError", wintypes.HANDLE),
    ]


class PROCESS_INFORMATION(ctypes.Structure):
    _fields_ = [
        ("hProcess", wintypes.HANDLE),
        ("hThread", wintypes.HANDLE),
        ("dwProcessId", wintypes.DWORD),
        ("dwThreadId", wintypes.DWORD),
    ]


class JOBOBJECT_BASIC_LIMIT_INFORMATION(ctypes.Structure):
    _fields_ = [
        ("PerProcessUserTimeLimit", ctypes.c_int64),
        ("PerJobUserTimeLimit", ctypes.c_int64),
        ("LimitFlags", wintypes.DWORD),
        ("MinimumWorkingSetSize", ctypes.c_size_t),
        ("MaximumWorkingSetSize", ctypes.c_size_t),
        ("ActiveProcessLimit", wintypes.DWORD),
        ("Affinity", ctypes.c_size_t),
        ("PriorityClass", wintypes.DWORD),
        ("SchedulingClass", wintypes.DWORD),
    ]


class IO_COUNTERS(ctypes.Structure):
    _fields_ = [
        ("ReadOperationCount", ctypes.c_uint64),
        ("WriteOperationCount", ctypes.c_uint64),
        ("OtherOperationCount", ctypes.c_uint64),
        ("ReadTransferCount", ctypes.c_uint64),
        ("WriteTransferCount", ctypes.c_uint64),
        ("OtherTransferCount", ctypes.c_uint64),
    ]


class JOBOBJECT_EXTENDED_LIMIT_INFORMATION(ctypes.Structure):
    _fields_ = [
        ("BasicLimitInformation", JOBOBJECT_BASIC_LIMIT_INFORMATION),
        ("IoInfo", IO_COUNTERS),
        ("ProcessMemoryLimit", ctypes.c_size_t),
        ("JobMemoryLimit", ctypes.c_size_t),
        ("PeakProcessMemoryUsed", ctypes.c_size_t),
        ("PeakJobMemoryUsed", ctypes.c_size_t),
    ]


class LaunchError(RuntimeError):
    """启动器在 Win32 准备 / 启动阶段失败。"""


# ---------------------------------------------------------------------------
# Win32 API 原型
# ---------------------------------------------------------------------------
kernel32 = ctypes.WinDLL("kernel32", use_last_error=True)
user32 = ctypes.WinDLL("user32", use_last_error=True)

kernel32.CreatePipe.argtypes = [
    ctypes.POINTER(wintypes.HANDLE),
    ctypes.POINTER(wintypes.HANDLE),
    wintypes.LPVOID,
    wintypes.DWORD,
]
kernel32.CreatePipe.restype = wintypes.BOOL
kernel32.SetHandleInformation.argtypes = [wintypes.HANDLE, wintypes.DWORD, wintypes.DWORD]
kernel32.SetHandleInformation.restype = wintypes.BOOL
kernel32.CloseHandle.argtypes = [wintypes.HANDLE]
kernel32.CloseHandle.restype = wintypes.BOOL
kernel32.ReadFile.argtypes = [
    wintypes.HANDLE,
    wintypes.LPVOID,
    wintypes.DWORD,
    ctypes.POINTER(wintypes.DWORD),
    wintypes.LPVOID,
]
kernel32.ReadFile.restype = wintypes.BOOL
kernel32.CreateFileW.argtypes = [
    wintypes.LPCWSTR,
    wintypes.DWORD,
    wintypes.DWORD,
    wintypes.LPVOID,
    wintypes.DWORD,
    wintypes.DWORD,
    wintypes.HANDLE,
]
kernel32.CreateFileW.restype = wintypes.HANDLE
kernel32.CreateJobObjectW.argtypes = [wintypes.LPVOID, wintypes.LPCWSTR]
kernel32.CreateJobObjectW.restype = wintypes.HANDLE
kernel32.SetInformationJobObject.argtypes = [wintypes.HANDLE, ctypes.c_int, wintypes.LPVOID, wintypes.DWORD]
kernel32.SetInformationJobObject.restype = wintypes.BOOL
kernel32.AssignProcessToJobObject.argtypes = [wintypes.HANDLE, wintypes.HANDLE]
kernel32.AssignProcessToJobObject.restype = wintypes.BOOL
kernel32.TerminateJobObject.argtypes = [wintypes.HANDLE, wintypes.UINT]
kernel32.TerminateJobObject.restype = wintypes.BOOL
kernel32.TerminateProcess.argtypes = [wintypes.HANDLE, wintypes.UINT]
kernel32.TerminateProcess.restype = wintypes.BOOL
kernel32.CreateProcessW.argtypes = [
    wintypes.LPCWSTR,
    wintypes.LPWSTR,
    wintypes.LPVOID,
    wintypes.LPVOID,
    wintypes.BOOL,
    wintypes.DWORD,
    wintypes.LPVOID,
    wintypes.LPCWSTR,
    ctypes.POINTER(STARTUPINFOW),
    ctypes.POINTER(PROCESS_INFORMATION),
]
kernel32.CreateProcessW.restype = wintypes.BOOL
kernel32.ResumeThread.argtypes = [wintypes.HANDLE]
kernel32.ResumeThread.restype = wintypes.DWORD
kernel32.WaitForSingleObject.argtypes = [wintypes.HANDLE, wintypes.DWORD]
kernel32.WaitForSingleObject.restype = wintypes.DWORD
kernel32.GetExitCodeProcess.argtypes = [wintypes.HANDLE, ctypes.POINTER(wintypes.DWORD)]
kernel32.GetExitCodeProcess.restype = wintypes.BOOL
user32.GetProcessWindowStation.argtypes = []
user32.GetProcessWindowStation.restype = wintypes.HANDLE
user32.GetUserObjectInformationW.argtypes = [
    wintypes.HANDLE,
    ctypes.c_int,
    wintypes.LPVOID,
    wintypes.DWORD,
    ctypes.POINTER(wintypes.DWORD),
]
user32.GetUserObjectInformationW.restype = wintypes.BOOL

user32.CreateDesktopW.argtypes = [
    wintypes.LPCWSTR,
    wintypes.LPCWSTR,
    wintypes.LPVOID,
    wintypes.DWORD,
    wintypes.DWORD,
    wintypes.LPVOID,
]
user32.CreateDesktopW.restype = wintypes.HANDLE
user32.CloseDesktop.argtypes = [wintypes.HANDLE]
user32.CloseDesktop.restype = wintypes.BOOL

# ---------------------------------------------------------------------------
# 小工具
# ---------------------------------------------------------------------------


def _winerr(err: int) -> str:
    try:
        msg = ctypes.FormatError(err).strip()
    except Exception:
        msg = ""
    return f"winerror {err}" + (f": {msg}" if msg else "")


def _close_handle(handle) -> None:
    if handle:
        try:
            kernel32.CloseHandle(handle)
        except Exception:
            pass


def _ignore_console_interrupts() -> None:
    for name in ("SIGINT", "SIGBREAK"):
        sig = getattr(signal, name, None)
        if sig is None:
            continue
        try:
            signal.signal(sig, signal.SIG_IGN)
        except (ValueError, OSError):
            pass


def _install_console_interrupts() -> None:
    """让 Ctrl+C（SIGINT）与 Ctrl+Break（SIGBREAK）都走 KeyboardInterrupt 清理路径。"""
    for name in ("SIGINT", "SIGBREAK"):
        sig = getattr(signal, name, None)
        if sig is None:
            continue
        try:
            signal.signal(sig, signal.default_int_handler)
        except (ValueError, OSError):
            pass


# ---------------------------------------------------------------------------
# 管道读取与实时转发
# ---------------------------------------------------------------------------


def _write_text(stream, text: str) -> None:
    if not text:
        return
    try:
        binary = getattr(stream, "buffer", None)
        if binary is not None:
            binary.write(text.encode("utf-8", "replace"))
            binary.flush()
        else:
            stream.write(text)
            stream.flush()
    except (BrokenPipeError, OSError, ValueError):
        # 父进程自己的输出端被关闭时安静丢弃，继续排空管道避免子进程阻塞
        pass


def _pump_pipe(read_handle, stream, errors) -> None:
    """后台线程：持续读取管道并实时转发，直到写端全部关闭（EOF）。"""
    decoder = codecs.getincrementaldecoder("utf-8")("replace")
    buf = ctypes.create_string_buffer(65536)
    nread = wintypes.DWORD(0)
    try:
        while True:
            ok = kernel32.ReadFile(read_handle, buf, len(buf), ctypes.byref(nread), None)
            if not ok:
                err = ctypes.get_last_error()
                if err not in (ERROR_BROKEN_PIPE, ERROR_INVALID_HANDLE):
                    errors.append(err)
                break
            if nread.value == 0:
                break
            _write_text(stream, decoder.decode(buf.raw[: nread.value]))
        _write_text(stream, decoder.decode(b"", final=True))
    except Exception as exc:  # 线程内异常不能让主线程死等 EOF
        errors.append(exc)


# ---------------------------------------------------------------------------
# 隐藏桌面 / 管道 / Job Object 创建与回收
# ---------------------------------------------------------------------------


def _get_window_station_name() -> str:
    h_winsta = user32.GetProcessWindowStation()
    if not h_winsta:
        return "WinSta0"
    buf = ctypes.create_unicode_buffer(256)
    needed = wintypes.DWORD(0)
    if user32.GetUserObjectInformationW(h_winsta, UOI_NAME, buf, ctypes.sizeof(buf), ctypes.byref(needed)):
        return buf.value or "WinSta0"
    return "WinSta0"


def _create_hidden_desktop(winsta_name: str):
    desktop_name = f"ZZsnapSilentTest_{os.getpid()}_{secrets.token_hex(4)}"
    h_desktop = user32.CreateDesktopW(desktop_name, None, None, 0, DESKTOP_ALL_ACCESS, None)
    if not h_desktop:
        err = ctypes.get_last_error()
        raise LaunchError(f"CreateDesktopW({desktop_name!r}) 失败 ({_winerr(err)})")
    return desktop_name, h_desktop


def _create_pipe(sa):
    r = wintypes.HANDLE()
    w = wintypes.HANDLE()
    if not kernel32.CreatePipe(ctypes.byref(r), ctypes.byref(w), ctypes.byref(sa), 0):
        err = ctypes.get_last_error()
        raise LaunchError(f"CreatePipe 失败 ({_winerr(err)})")
    # 读端只留在启动器进程内，不能被继承；写端保留继承标志给子进程
    if not kernel32.SetHandleInformation(r, HANDLE_FLAG_INHERIT, 0):
        err = ctypes.get_last_error()
        _close_handle(r.value)
        _close_handle(w.value)
        raise LaunchError(f"SetHandleInformation 失败 ({_winerr(err)})")
    return r.value, w.value


def _open_nul_stdin(sa):
    h = kernel32.CreateFileW("NUL", GENERIC_READ, FILE_SHARE_READ | FILE_SHARE_WRITE, ctypes.byref(sa), OPEN_EXISTING, 0, None)
    if not h or h == INVALID_HANDLE_VALUE:
        err = ctypes.get_last_error()
        raise LaunchError(f"打开 NUL 作为 stdin 失败 ({_winerr(err)})")
    return h


def _create_kill_on_close_job():
    h_job = kernel32.CreateJobObjectW(None, None)
    if not h_job:
        err = ctypes.get_last_error()
        raise LaunchError(f"CreateJobObjectW 失败 ({_winerr(err)})")
    info = JOBOBJECT_EXTENDED_LIMIT_INFORMATION()
    info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE
    if not kernel32.SetInformationJobObject(
        h_job,
        JOB_OBJECT_EXTENDED_LIMIT_INFO_CLASS,
        ctypes.byref(info),
        ctypes.sizeof(info),
    ):
        err = ctypes.get_last_error()
        _close_handle(h_job)
        raise LaunchError(f"SetInformationJobObject 失败 ({_winerr(err)})")
    return h_job


def _close_desktop_with_retry(h_desktop, timeout_s: float = DESKTOP_CLOSE_TIMEOUT_S):
    """CloseDesktop 循环重试：子进程退出瞬间窗口句柄异步释放，首次可能返回 ERROR_BUSY(170)。"""
    deadline = time.monotonic() + timeout_s
    delay = 0.01
    while True:
        if user32.CloseDesktop(h_desktop):
            return True, 0
        err = ctypes.get_last_error()
        remaining = deadline - time.monotonic()
        if err != ERROR_BUSY or remaining <= 0:
            return False, err
        time.sleep(min(delay, remaining))
        delay = min(delay * 1.5, 0.1)


def _terminate_tree(h_proc, h_job, code: int) -> bool:
    if h_job:
        kernel32.TerminateJobObject(h_job, code)
    else:
        kernel32.TerminateProcess(h_proc, code)
    return kernel32.WaitForSingleObject(h_proc, 5000) == WAIT_OBJECT_0


# ---------------------------------------------------------------------------
# 命令行 / 环境解析
# ---------------------------------------------------------------------------


def _apply_env_overrides(base_env: dict, overrides: dict) -> None:
    # Windows 环境变量名大小写不敏感：覆盖时先移除旧的大小写变体，避免环境块重复键
    for key, value in overrides.items():
        stale = [k for k in base_env if k.upper() == key.upper()]
        for k in stale:
            del base_env[k]
        base_env[key] = value


def _resolve_executable(name: str, cwd: str, env: dict):
    """按 --cwd 优先、再按 PATH 解析可执行文件，返回绝对路径或 None。"""
    if not name or "\0" in name:
        return None
    if os.path.isabs(name) or ("\\" in name or "/" in name):
        candidate = name if os.path.isabs(name) else os.path.join(cwd, name)
    else:
        candidate = os.path.join(cwd, name)
    candidate = os.path.abspath(candidate)
    if os.path.isfile(candidate):
        return candidate
    if not os.path.splitext(candidate)[1] and os.path.isfile(candidate + ".exe"):
        return candidate + ".exe"
    path_value = next((v for k, v in env.items() if k.upper() == "PATH"), None)
    found = shutil.which(name, path=path_value)
    return os.path.abspath(found) if found else None


# ---------------------------------------------------------------------------
# 主流程
# ---------------------------------------------------------------------------


def run(cmd, cwd: str, env_overrides: dict, timeout, quiet_banner: bool) -> int:
    # 自动注入隐藏桌面标记（调用方可用 --env 显式覆盖），供测试进程跳过无法获得的前台焦点争夺
    if not any(key.upper() == "ZZSNAP_SILENT_DESKTOP" for key in env_overrides):
        env_overrides = dict(env_overrides)
        env_overrides["ZZSNAP_SILENT_DESKTOP"] = "1"
    base_env = os.environ.copy()
    _apply_env_overrides(base_env, env_overrides)

    exe = _resolve_executable(cmd[0], cwd, base_env)
    if not exe:
        print(f"[silent-desktop] 错误: 找不到可执行文件 {cmd[0]!r}（已尝试 --cwd 与 PATH）", file=sys.stderr, flush=True)
        return 127
    if exe.lower().endswith((".bat", ".cmd")):
        print(f"[silent-desktop] 错误: 无法直接启动批处理 {exe!r}，请改为经 cmd.exe /d /s /c 调用", file=sys.stderr, flush=True)
        return 2

    cmdline = subprocess.list2cmdline([exe] + list(cmd[1:]))
    if len(cmdline) > 32767:
        print("[silent-desktop] 错误: 命令行长度超过 Windows 32767 字符上限", file=sys.stderr, flush=True)
        return 2

    env_buf = None
    if env_overrides:
        for key, value in base_env.items():
            if "\0" in key or "\0" in value:
                print(f"[silent-desktop] 错误: 环境变量 {key!r} 含 NUL 字符", file=sys.stderr, flush=True)
                return 2
        block = "\0".join(
            f"{k}={v}" for k, v in sorted(base_env.items(), key=lambda kv: kv[0].upper())
        ) + "\0\0"
        env_buf = ctypes.create_unicode_buffer(block)

    winsta_name = _get_window_station_name()
    desktop_name, h_desktop = _create_hidden_desktop(winsta_name)
    desktop_path = f"{winsta_name}\\{desktop_name}"

    h_out_r = h_out_w = h_err_r = h_err_w = h_nul = None
    h_job = None
    h_proc = None
    h_thread = None
    pump_threads = []
    pump_errors = []
    job_assigned = False
    process_exited = False
    announced = False
    desktop_closed = False
    exit_code = 1
    interrupted = False
    timed_out = False
    child_started = time.monotonic()

    try:
        sa_inherit = SECURITY_ATTRIBUTES()
        sa_inherit.nLength = ctypes.sizeof(SECURITY_ATTRIBUTES)
        sa_inherit.lpSecurityDescriptor = None
        sa_inherit.bInheritHandle = True

        h_out_r, h_out_w = _create_pipe(sa_inherit)
        h_err_r, h_err_w = _create_pipe(sa_inherit)
        h_nul = _open_nul_stdin(sa_inherit)
        h_job = _create_kill_on_close_job()

        desktop_buf = ctypes.create_unicode_buffer(desktop_path)
        si = STARTUPINFOW()
        si.cb = ctypes.sizeof(STARTUPINFOW)
        si.lpDesktop = ctypes.cast(desktop_buf, wintypes.LPWSTR)
        si.dwFlags = STARTF_USESTDHANDLES
        si.hStdInput = h_nul
        si.hStdOutput = h_out_w
        si.hStdError = h_err_w

        creation_flags = CREATE_SUSPENDED | CREATE_NO_WINDOW
        env_ptr = None
        if env_buf is not None:
            creation_flags |= CREATE_UNICODE_ENVIRONMENT
            env_ptr = ctypes.cast(env_buf, wintypes.LPVOID)
        cmdline_buf = ctypes.create_unicode_buffer(cmdline)
        cwd_buf = ctypes.create_unicode_buffer(cwd)

        pi = PROCESS_INFORMATION()
        ok = kernel32.CreateProcessW(
            None,
            ctypes.cast(cmdline_buf, wintypes.LPWSTR),
            None,
            None,
            True,
            creation_flags,
            env_ptr,
            ctypes.cast(cwd_buf, wintypes.LPCWSTR),
            ctypes.byref(si),
            ctypes.byref(pi),
        )
        if not ok:
            err = ctypes.get_last_error()
            raise LaunchError(f"CreateProcessW 失败 ({_winerr(err)})，命令行: {cmdline}")
        h_proc, h_thread = pi.hProcess, pi.hThread

        # 父进程关闭子端句柄副本，保证子进程退出后管道出现 EOF
        _close_handle(h_out_w)
        h_out_w = None
        _close_handle(h_err_w)
        h_err_w = None
        _close_handle(h_nul)
        h_nul = None

        if kernel32.AssignProcessToJobObject(h_job, h_proc):
            job_assigned = True
        else:
            err = ctypes.get_last_error()
            print(
                f"[silent-desktop] 警告: AssignProcessToJobObject 失败 ({_winerr(err)})，"
                "将退化为仅终止直接子进程（常见于被更严格的父 Job 限制嵌套）",
                file=sys.stderr,
                flush=True,
            )
            _close_handle(h_job)
            h_job = None

        pump_threads = [
            threading.Thread(
                target=_pump_pipe,
                args=(h_out_r, sys.stdout, pump_errors),
                name="silent-desktop-stdout",
                daemon=True,
            ),
            threading.Thread(
                target=_pump_pipe,
                args=(h_err_r, sys.stderr, pump_errors),
                name="silent-desktop-stderr",
                daemon=True,
            ),
        ]
        for thread in pump_threads:
            thread.start()

        if kernel32.ResumeThread(h_thread) == 0xFFFFFFFF:
            err = ctypes.get_last_error()
            raise LaunchError(f"ResumeThread 失败 ({_winerr(err)})")

        child_started = time.monotonic()
        deadline = None if timeout is None else child_started + timeout
        announced = True
        if not quiet_banner:
            print(
                f"[silent-desktop] start: desktop={desktop_path} pid={int(pi.dwProcessId)} cwd={cwd} cmd={cmdline}",
                file=sys.stderr,
                flush=True,
            )

        try:
            while True:
                wr = kernel32.WaitForSingleObject(h_proc, 200)
                if wr == WAIT_OBJECT_0:
                    process_exited = True
                    break
                if wr != WAIT_TIMEOUT:
                    raise LaunchError(f"WaitForSingleObject 失败 ({_winerr(ctypes.get_last_error())})")
                if deadline is not None and time.monotonic() >= deadline:
                    timed_out = True
                    break
        except KeyboardInterrupt:
            interrupted = True
            _ignore_console_interrupts()
            print(
                "\n[silent-desktop] 收到中断（Ctrl+C / Ctrl+Break），正在终止子进程树并回收隐藏桌面...",
                file=sys.stderr,
                flush=True,
            )
            _terminate_tree(h_proc, h_job if job_assigned else None, 130)
            process_exited = True
            exit_code = 130

        if timed_out:
            print(
                f"[silent-desktop] 超过 --timeout {timeout:g}s，正在终止子进程树并回收隐藏桌面...",
                file=sys.stderr,
                flush=True,
            )
            _ignore_console_interrupts()
            _terminate_tree(h_proc, h_job if job_assigned else None, 124)
            process_exited = True
            exit_code = 124
        elif not interrupted:
            ec = wintypes.DWORD(0)
            if kernel32.GetExitCodeProcess(h_proc, ctypes.byref(ec)):
                exit_code = int(ec.value)
            else:
                exit_code = 1

        return exit_code
    finally:
        _ignore_console_interrupts()
        if h_proc and not process_exited:
            # 异常路径（例如 ResumeThread 失败）：子进程可能仍挂起或运行中
            try:
                _terminate_tree(h_proc, h_job if job_assigned else None, exit_code if exit_code else 1)
            except Exception:
                pass

        _close_handle(h_out_w)
        h_out_w = None
        _close_handle(h_err_w)
        h_err_w = None
        _close_handle(h_nul)
        h_nul = None
        _close_handle(h_thread)
        h_thread = None
        _close_handle(h_proc)
        h_proc = None
        # 关闭 Job 句柄：KILL_ON_JOB_CLOSE 会立刻结束作业内仍存活的孙进程
        _close_handle(h_job)
        h_job = None

        # 等管道泵把剩余输出转发完（EOF 出现在所有写端关闭后）
        pump_deadline = time.monotonic() + PUMP_JOIN_TIMEOUT_S
        for thread in pump_threads:
            remaining = pump_deadline - time.monotonic()
            thread.join(timeout=max(0.0, remaining))
        if any(t.is_alive() for t in pump_threads):
            print(
                "[silent-desktop] 警告: 输出转发线程未在超时内退出（可能有脱离 Job 的孙进程仍持有管道）",
                file=sys.stderr,
                flush=True,
            )
            _close_handle(h_out_r)
            h_out_r = None
            _close_handle(h_err_r)
            h_err_r = None
            for thread in pump_threads:
                thread.join(timeout=1.0)
        _close_handle(h_out_r)
        h_out_r = None
        _close_handle(h_err_r)
        h_err_r = None

        if h_desktop:
            ok, err = _close_desktop_with_retry(h_desktop)
            if ok:
                desktop_closed = True
            else:
                print(
                    f"[silent-desktop] 警告: CloseDesktop 失败 ({_winerr(err)})，隐藏桌面 {desktop_path} 可能残留",
                    file=sys.stderr,
                    flush=True,
                )
            h_desktop = None

        if pump_errors:
            print(f"[silent-desktop] 警告: 输出读取异常: {pump_errors!r}", file=sys.stderr, flush=True)

        if announced and not quiet_banner:
            print(
                f"[silent-desktop] done: exit={exit_code} elapsed={time.monotonic() - child_started:.2f}s desktop_closed={desktop_closed}",
                file=sys.stderr,
                flush=True,
            )


def build_parser() -> argparse.ArgumentParser:
    parser = argparse.ArgumentParser(
        prog="run_silent_desktop.py",
        formatter_class=argparse.RawDescriptionHelpFormatter,
        description="在独立 Win32 隐藏桌面中运行任意 GUI / WPF 自动化测试进程：不切换当前桌面、不闪窗、不抢前台焦点。",
        epilog=(
            "示例:\n"
            "  python -X utf8 ZZsnap/_tools/run_silent_desktop.py --timeout 180 -- <path-to>/ZZsnap.Tests.exe\n"
            "  python -X utf8 ZZsnap/_tools/run_silent_desktop.py --cwd <dir> --env KEY=VAL --quiet-banner -- dotnet test <proj>\n"
            "\n"
            "退出码：透传子进程退出码；超时 124；Ctrl+C / Ctrl+Break 130；找不到命令 127；用法/启动失败 2/1。"
        ),
    )
    parser.add_argument(
        "--timeout",
        type=float,
        default=180.0,
        metavar="SECONDS",
        help="子进程超时秒数，0 表示不限时（默认 180）；超时强杀整棵进程树并返回 124",
    )
    parser.add_argument("--cwd", default=None, metavar="DIR", help="子进程工作目录（默认继承当前目录）；相对路径按启动器当前目录解析")
    parser.add_argument(
        "--env",
        action="append",
        default=[],
        metavar="KEY=VALUE",
        help="追加 / 覆盖子进程环境变量，可重复",
    )
    parser.add_argument("--quiet-banner", action="store_true", help="不打印启动 / 回收提示到 stderr（子进程输出不受影响）")
    parser.add_argument("command", nargs=argparse.REMAINDER, metavar="-- <exe_or_cmd> [args...]", help="要运行的命令及其参数")
    return parser


def main(argv=None) -> int:
    parser = build_parser()
    ns = parser.parse_args(argv)

    cmd = list(ns.command)
    if cmd and cmd[0] == "--":
        cmd = cmd[1:]
    if not cmd:
        parser.error("缺少要执行的命令；请用 -- <exe_or_cmd> [args...] 指定")
    if ns.timeout < 0:
        parser.error("--timeout 不能为负数（0 表示不限时）")
    timeout = None if ns.timeout == 0 else float(ns.timeout)

    cwd = os.path.abspath(ns.cwd) if ns.cwd else os.getcwd()
    if not os.path.isdir(cwd):
        print(f"[silent-desktop] 错误: --cwd 目录不存在: {cwd}", file=sys.stderr, flush=True)
        return 2

    env_overrides = {}
    for item in ns.env or []:
        if "=" not in item:
            parser.error(f"--env 需要 KEY=VALUE 形式: {item!r}")
        key, value = item.split("=", 1)
        if not key:
            parser.error(f"--env 的 KEY 不能为空: {item!r}")
        env_overrides[key] = value

    _install_console_interrupts()
    try:
        return run(cmd, cwd, env_overrides, timeout, ns.quiet_banner)
    except LaunchError as exc:
        print(f"[silent-desktop] 错误: {exc}", file=sys.stderr, flush=True)
        return 1
    except KeyboardInterrupt:
        return 130


if __name__ == "__main__":
    sys.exit(main())
