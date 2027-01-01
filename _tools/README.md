# ZZsnap/_tools

本目录放仓库级辅助脚本（不属于产品代码）。目前只有一项：

## run_silent_desktop.py — 独立隐藏桌面静默启动器

在独立的 Win32 隐藏桌面中运行任意 Windows 控制台 / GUI / WPF 进程（例如 `ZZsnap.Tests.exe`）：**不切换当前桌面、不闪窗、不抢用户前台焦点**，但子进程的输出、退出码、超时与清理都完整可控。

- 零外部依赖：仅 Python 标准库 + `ctypes` Win32 API；需要 Windows 与 Python 3。
- 推荐解释器：`C:\Users\ZJY\miniconda3\python.exe -X utf8`（也可用任意 Python 3.8+）。
- 兼容 Git Bash（MSYS）与 PowerShell / cmd 调用。

### 用法

```text
python -X utf8 ZZsnap/_tools/run_silent_desktop.py [--timeout 180] [--cwd <dir>] [--env KEY=VALUE ...] [--quiet-banner] -- <exe_or_cmd> [args...]
```

| 参数 | 说明 |
| --- | --- |
| `--timeout SECONDS` | 子进程超时（默认 180）；`0` 表示不限时。超时终止整棵进程树并返回 `124` |
| `--cwd DIR` | 子进程工作目录（默认继承当前目录）；相对路径按启动器当前目录解析 |
| `--env KEY=VALUE` | 追加/覆盖子进程环境变量，可重复；变量名按 Windows 规则大小写不敏感覆盖 |
| `--quiet-banner` | 不向 stderr 打印启动/回收提示（子进程自身的 stdout/stderr 不受影响） |
| `-- <exe_or_cmd> [args...]` | 要运行的命令。可写绝对/相对路径或 PATH 中的可执行文件名（如 `dotnet`、`python`），自动解析并补全 `.exe` |

示例：

```bash
# 在隐藏桌面中运行 WPF 测试可执行文件
python -X utf8 ZZsnap/_tools/run_silent_desktop.py --timeout 300 -- ./ZZsnap.Tests.exe

# 指定工作目录 / 环境变量并静音提示
python -X utf8 ZZsnap/_tools/run_silent_desktop.py --cwd ./bin/Release --env ZZ_TEST_MODE=1 --quiet-banner -- dotnet test ZZsnap.Tests.dll
```

### 行为约定

- 子进程 `stdin` 绑定 `NUL`（交互式控制台程序拿不到键盘输入）；`stdout`/`stderr` 经匿名可继承管道由后台线程实时读取，按 UTF-8 增量解码（`errors="replace"`）并转发到启动器自身的 stdout/stderr；子进程输出中的 `\n` 若被 Windows 文本模式转成 `\r\n`，转发时保持原样。
- 启动/回收提示打印在 **stderr**；`--quiet-banner` 只关闭 `start:` / `done:` 两行，超时、中断与警告提示仍会打印。提示不会污染子进程的 stdout。
- 启动器自动向子进程环境注入 `ZZSNAP_SILENT_DESKTOP=1`（调用方通过 `--env ZZSNAP_SILENT_DESKTOP=0` 可显式覆盖）；测试代码据此识别隐藏桌面，在 `EnsureForeground` 中只做一次 `ShowWindow` + 短消息泵后直接走合成消息路径，不再反复空等全局前台焦点。
- 隐藏桌面的全局屏幕 DC 不可用（`CopyFromScreen` 报「句柄无效」）：测试辅助 `CaptureScreenRegion` 在此模式下改为进程内取像素——WPF 窗口用 `RenderTargetBitmap` 渲染根视觉树，`PinWindow` 用同一渲染器的 GDI+ 同构路径生成当前帧，均按目标屏幕区域裁剪。
- 退出码：透传子进程真实退出码；超时 `124`；`Ctrl+C` / `Ctrl+Break` 中断 `130`；找不到可执行文件 `127`；参数 / cwd / 环境变量 / 命令行过长等用法错误 `2`；Win32 启动阶段失败 `1`。
- 启动器创建隐藏桌面 `ZZsnapSilentTest_<launcher_pid>_<8位十六进制>`（所在 WindowStation 通过 `GetProcessWindowStation` + `GetUserObjectInformationW(UOI_NAME)` 读取，通常为 `WinSta0`），并以 `STARTUPINFOW.lpDesktop = "<WindowStation>\\<desktop>"` 启动子进程。**不调用 `SwitchDesktop`**，主桌面始终是当前可见/输入桌面。
- 子进程以 `CREATE_SUSPENDED | CREATE_NO_WINDOW` 创建，先 `AssignProcessToJobObject` 到带 `JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE` 的 Job Object，再 `ResumeThread`；超时、中断或启动器异常退出都会结束整棵进程树（包括孙进程）。
- 清理顺序：关写端句柄 → 关进程/线程句柄 → 关 Job 句柄（触发杀孙进程）→ 等输出线程排空 → 循环重试 `CloseDesktop`（首次可能 `ERROR_BUSY=170`，最多重试 5 秒）→ 打印 `done` 提示。

### Win32 隐藏桌面的实际行为与限制（实测）

- 隐藏桌面上 `CreateWindowExW` / `ShowWindow` / `IsWindowVisible` / `WS_EX_TOPMOST` / `SetActiveWindow` 均正常；`GetThreadDesktop` 得到的桌面名是 `ZZsnapSilentTest_...` 而非 `Default`。
- **`SetForegroundWindow` 在非输入隐藏桌面上通常返回 `FALSE`（`GetLastError()==0`），子进程内 `GetForegroundWindow()` 为 0**：前台窗口属于主桌面的前台队列，系统按前台权限规则只把窗口设为该桌面内的 active window 而不授予全局前台。这正是隐藏桌面不会抢走主桌面焦点（`GetForegroundWindow()` 全程不变）的原因。启动器**不会**调用 `AllowSetForegroundWindow` 去强夺前台（那可能真的把用户前台窗口的焦点抢走）。
- 由此带来的测试限制：依赖全局输入（`SendInput` / `SendKeys` / `keybd_event` / 鼠标钩子）的自动化在隐藏桌面内收不到输入（输入只送输入桌面）；请改用 UI Automation（`InvokePattern`/`ValuePattern` 等）或向目标窗口 `PostMessage` 消息来驱动交互。
- 若调用方进程本身位于一个禁止 breakaway 的 Job 中，`AssignProcessToJobObject` 可能失败（Windows 8+ 支持嵌套 Job，通常无碍）；失败时启动器在 stderr 打印警告并退化为只终止直接子进程，此时**脱离 Job 的孙进程不会被超时/中断清理**。
- 不能直接启动 `.bat` / `.cmd`（会返回 `2`）；请经 `cmd.exe /d /s /c ...` 调用。
- 卸载/启动器进程被强杀时，Job 句柄随进程关闭会触发 `KILL_ON_JOB_CLOSE`，子进程树随之结束；隐藏桌面在内核对象引用归零后由系统回收。

### 无打扰自检（实测记录）

自检完全用内联 `python -c` 完成，不写任何临时测试文件：子进程在隐藏桌面创建 `WS_VISIBLE | WS_EX_TOPMOST` 的 Win32 原生窗口（标题含中文），保持约 2 秒后销毁退出；父进程在其运行期间每 20 ms 轮询主桌面 `GetForegroundWindow()` 并 `EnumWindows` 查找标记窗口。

实测结果（2027-01-01，launcher pid 23392 / child pid 32648）：

- `GetThreadDesktop` 桌面名 `ZZsnapSilentTest_23392_b9ce3736`，与启动横幅中 `WinSta0\ZZsnapSilentTest_...` 一致且非 `Default`；
- 窗口创建成功，`IsWindowVisible=True`、`WS_EX_TOPMOST=True`、`ShowWindow(SW_SHOW)` 返回非零（窗口此前即可见）、`SetActiveWindow`/`GetActiveWindow` 指向该窗口；
- `SetForegroundWindow` 返回 `FALSE`（见上节），`GetForegroundWindow()` 在隐藏桌面内为 0；
- 主桌面前台窗口句柄全程仅 `789116`（标题「原神」）且前后一致，主桌面 `EnumWindows` 未发现标记窗口；
- 中文 stdout、中文 stderr 行完整转发；启动器退出码 `0`；`done: exit=0 ... desktop_closed=True`；退出后 `EnumDesktopsW` 仅剩 `Default`，无 `ZZsnapSilentTest_` 残留。

其它自检（同日内联脚本）：

- `--timeout 1.5` 对「子进程 + 孙进程各睡 60 秒」的进程树：约 1.8 s 返回 `124`，子/孙进程均已退出，隐藏桌面已回收；
- stdout 与 stderr 各约 1.23 MB：无死锁，字节数与内容完整，退出码 `5` 透传，`--quiet-banner` 时 stderr 无提示行；
- `--env ZZ_SMOKE_VAR=中文值`（大小写变体覆盖）、`--cwd`、PATH 解析 `python` / `cmd.exe`、`--cwd` 下相对路径 `.\cmd.exe`、`--cwd` 下 PATH 解析：全部通过；
- 发 `CTRL_BREAK_EVENT`：返回 `130`，子/孙进程均结束，桌面已回收；
- 不存在的命令：返回 `127`。
