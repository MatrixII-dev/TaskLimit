# TaskLimit

> 一个基于 C# 的 Windows 进程限速工具：把指定进程的 CPU 占用压到极低，同时保证进程存活。

TaskLimit 通过 **Job Object CPU 硬上限、EcoQoS 能效节流、IO 优先级降级、CPU 亲和性绑定、进程优先级下调** 等多种手段，将目标进程的资源占用压制到接近“冻结”的状态，但不会终止它。命令行语法刻意与 `taskkill` 保持一致，方便替代或配合使用。

> ⚠️ 本工具会修改目标进程的运行状态，请勿对关键系统进程使用（默认已内置拦截）。

---

## 特性

- 🎯 **多手段叠加限速**：Job Object 硬上限 + EcoQoS + IO 优先级 + 亲和性 + 优先级，逐层压制。
- 🧊 **只限不杀**：目标进程始终存活，适合后台保活、临时让出资源的场景。
- 🔁 **可逆**：所有改动均记录到本地状态文件，支持一键还原。
- 🖥️ **taskkill 兼容语法**：`/F`、`/IM`、`/PID`、`/T` 等参数可直接沿用。
- 🛡️ **关键进程保护**：默认拒绝对 `lsass`、`csrss`、`svchost` 等系统进程操作。
- 🌐 **通配符匹配**：`/IM chrome*` 可一次命中多个进程。
- 📝 **中文输出不乱码**：自动识别控制台代码页，重定向时使用 UTF-8。
- 🧹 **守护进程自动脱离**：不阻塞调用方 shell，脚本里调用也干净。

---

## 环境要求

- Windows 10 / Windows 11
- .NET Framework 4.x 或对应版本的 .NET 运行时
- 修改系统级进程或高权限进程时，需要**管理员权限**

---

## 编译

若仓库内只有源码 `tasklimit.cs`，可用 `csc` 直接编译：

```bat
csc /optimize+ /out:tasklimit.exe tasklimit.cs
```

或用 .NET SDK 新建控制台项目后放入源码编译：

```bat
dotnet build -c Release
```

---

## 使用方法

### 查看帮助

```bat
tasklimit /?
```

### 限制进程

```bat
tasklimit /F /IM notepad.exe
tasklimit /PID 1234 /CPU 0.5
tasklimit /IM chrome.exe /AFFINITY one /PRIORITY idle
```

### 解除限制并还原

```bat
tasklimit /R /IM notepad.exe
tasklimit /R /PID 1234
tasklimit /R
```

不带 `/IM` 或 `/PID` 时，`/R` 会还原**全部**受管进程。

### 查看状态

```bat
tasklimit /STATUS
```

---

## 参数说明

| 参数 | 说明 |
| --- | --- |
| `/IM <name>` | 目标映像名，可带或不带 `.exe`，支持 `*` 和 `?` 通配 |
| `/PID <n>` | 目标进程 ID，优先于 `/IM` |
| `/F` | 强制（taskkill 兼容，可省略，本工具默认即最强限制） |
| `/CPU <n>` | Job Object CPU 硬上限，整机百分比 `0.01-100`，默认 `1` |
| `/AFFINITY` | `one`（默认）\| `half` \| `none` |
| `/PRIORITY` | `idle`（默认）\| `below` \| `normal` |
| `/NOJOB` | 不使用 Job Object 硬上限 |
| `/NOECOQOS` | 不施加 EcoQoS 能效节流 |
| `/NOLOWIO` | 不降低 IO 优先级 |
| `/ALLOWCRITICAL` | 允许处理关键系统进程（默认拒绝） |
| `/R` | 解除限制并还原（`/RESTORE`、`/UNDO`、`/REMOVE` 亦可） |
| `/STATUS` | 查看受管进程与当前占用（`/LIST` 亦可） |
| `/?` | 显示帮助 |

---

## 工作原理

TaskLimit 对每个目标进程依次施加以下手段，任一步骤失败都会记录告警但不中断整体流程：

1. **CPU 亲和性绑定**：将进程绑定到单个或半数逻辑核心（`/AFFINITY`）。
2. **进程优先级下调**：默认降至 `IDLE_PRIORITY_CLASS`（`/PRIORITY`）。
3. **EcoQoS 能效节流**：通过 `SetProcessInformation` 启用电源节流。
4. **IO 优先级降级**：通过 `NtSetInformationProcess` 设为 `VeryLow`。
5. **Job Object CPU 硬上限**：由独立守护进程持有 Job 句柄，按 `/CPU` 设定硬性封顶。

其中第 5 步需要一个**守护进程**维持 Job 句柄存活，因此主程序会以 `/_guard` 模式另起一个自身实例，并通过状态文件与停止文件与主进程通信。

---

## 状态与还原机制

- 状态文件保存在 `%LOCALAPPDATA%\TaskLimit\pid_<PID>.json`。
- 记录内容包括：原始优先级、原始亲和性、施加的限制参数、守护进程 PID、停止文件路径、施加时间等。
- `/R` 会先通知守护进程退出以解除 Job 上限，再逐项还原亲和性、优先级、EcoQoS、IO 优先级，最后删除状态文件。
- 若目标进程已退出，`/R` 仅清理记录。

---

## 关键进程保护

以下进程默认被拒绝处理，除非显式传入 `/ALLOWCRITICAL`：

```
system, idle, registry, memcompression, smss, csrss, wininit, winlogon,
services, lsass, lsaiso, dwm, svchost, sihost, fontdrvhost, audiodg
```

> 强烈不建议对上述进程使用 `/ALLOWCRITICAL`，可能导致系统不稳定甚至蓝屏。

---

## 输出示例

```
[已限制] PID 4321 (notepad)：绑核 0x1 / 优先级→idle / EcoQoS 节能节流 / IO 优先级 VeryLow / Job CPU 硬上限 1%
           当前 CPU 占用约 0.02%（占整机）
```

```
PID 4321 (notepad)：CPU 约 0.03%（占整机）  Job上限=1%[存活]  施加时间=2026-12-17T10:30:00
```

```
[已还原] PID 4321 (notepad)：已解除 Job CPU 上限 / 亲和性已还原 / 优先级已还原 / EcoQoS 已关闭 / IO 优先级已还原
           当前 CPU 占用约 0.50%（占整机）
```

---

## 注意事项

1. **需要管理员权限**的场景：目标进程以更高权限运行、系统级进程、跨会话进程。
2. **Job Object 限制**：若目标进程已被其他 Job 管理且不允许嵌套，挂载可能失败，此时仅其余手段生效。
3. **重复施加**：对同一进程再次执行限制时，会先停掉上一轮守护进程，避免多个 Job 上限叠加导致还原遗漏。
4. **重启后失效**：进程重启后限制自然消失，状态文件会残留，可用 `/R` 清理。
5. **不要滥用**：长期压制关键业务进程可能引发超时、看门狗重启等副作用。

---

## 常见问题

### 提示“没有运行的任务匹配指定标准”？

确认映像名拼写正确（可省略 `.exe`），或改用 `/PID` 指定。返回码为 `128`。

### 提示“无法打开进程”？

通常是权限不足。请以管理员身份运行终端后重试。

### 限制后 CPU 仍不为 0？

Job Object 硬上限是**整机百分比**，且系统调度存在粒度；`/CPU 0.01` 已是理论最低档，实际观测会有小幅波动。

### 守护进程是什么？可以手动结束吗？

守护进程是 TaskLimit 自身以 `/_guard` 模式启动的实例，负责持有 Job 句柄。手动结束后 Job 上限会随之解除，但状态文件仍存在，建议用 `/R` 正规还原。

---

## 许可证

请参照仓库根目录的 `LICENSE` 文件。
