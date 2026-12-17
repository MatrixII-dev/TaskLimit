---
AIGC:
    Label: "1"
    ContentProducer: 001191440300708461136T1XGW3
    ProduceID: 8ca0227f6ccc7f80426783234fee8cb3_aa9a0a30f95c11f181d1525400cd780f
    ReservedCode1: H/vjZ4/3bl4ROQF9gTubhmj8yLKVXnQrD1ztAOmxPLvY5Q26fr14oezNwEmddchq6f3jwmqli76TymXNVs52vrXCMHSj22fKIMTyFsqQg2NAqAYiKHxWRKPFN6GTdTyjRe7sPcGgDWHtVIiolWWTrY9krrGPbmZo9xWzK57ALiWL/rsloSVv6HDxvZU=
    ContentPropagator: 001191440300708461136T1XGW3
    PropagateID: 8ca0227f6ccc7f80426783234fee8cb3_aa9a0a30f95c11f181d1525400cd780f
    ReservedCode2: H/vjZ4/3bl4ROQF9gTubhmj8yLKVXnQrD1ztAOmxPLvY5Q26fr14oezNwEmddchq6f3jwmqli76TymXNVs52vrXCMHSj22fKIMTyFsqQg2NAqAYiKHxWRKPFN6GTdTyjRe7sPcGgDWHtVIiolWWTrY9krrGPbmZo9xWzK57ALiWL/rsloSVv6HDxvZU=
---

﻿# ProcessLimiter / TaskLimit 使用说明

在 Windows 上把指定进程的 CPU 占用压到尽可能低，同时保证进程存活、不被杀死。支持按进程名或 PID 指定目标，支持取消限制并还原。

## 环境要求

- Windows 10 1809+ / Windows 11，Windows PowerShell 5.1（系统自带即可，无需安装模块）
- 处理当前用户自己的进程无需管理员；处理系统进程或其他用户进程需以管理员身份运行
- 单文件工具，拷贝 ProcessLimiter.ps1 或 tasklimit.cmd 均可在其他机器使用

## 快速使用（taskkill 风格 CMD/PowerShell）

`powershell
:: PowerShell 中可直接调用 .ps1
powershell -ExecutionPolicy Bypass -File .\ProcessLimiter.ps1 -Im notepad

:: 或者用同目录的 cmd 包装器（推荐在 CMD 中使用）
tasklimit.cmd -Im notepad
`

`powershell
:: 按 PID 限制，上限 0.5%
tasklimit.cmd -Pid 1234 -CpuRate 0.5

:: 查看当前受管进程与实时占用
tasklimit.cmd -Status

:: 取消限制并还原（按名）
tasklimit.cmd -Restore -Im notepad

:: 取消全部受管进程的限制
tasklimit.cmd -Restore
`

## 参数速查表

| 短参 | 长参 | 说明 | 默认 |
|---|---|---|---|
| -Im | -Image | 目标进程镜像名 | — |
| -Pid | -ProcessId | 目标 PID | — |
| -CpuRate | — | Job Object CPU 硬上限，整机百分比，0.01–100 | 1 |
| -Affinity | — | one 绑 1 个逻辑核 / half 绑一半核心 / 
one 不改亲和性 | one |
| -Priority | — | 限制后优先级类：Idle / BelowNormal / Normal | Idle |
| -NoEcoQos | — | 不施加 EcoQoS 能效节流 | 关闭（即默认施加） |
| -NoLowIo | — | 不降低 IO 优先级 | 关闭（即默认降低） |
| -NoJobCap | — | 不使用 Job Object 硬上限（只靠软手段） | 关闭（即默认使用） |
| -AllowCritical | — | 允许处理关键系统进程（默认拒绝） | 关闭 |
| -Status | — | 查看受管进程与当前占用 | — |
| -Restore | -Remove | 取消并还原 | — |

## 两种调用方式对比

两种方式完全等效、参数一致；选择你顺手的即可：

| 方式 | 命令示例 |
|---|---|
| **PowerShell 直调** | .\ProcessLimiter.ps1 -Im notepad |
| **CMD 包装器** | 	asklimit.cmd -Im notepad |

两者底层都是同一个脚本，参数全部通用。推荐在 CMD / 批处理环境中用 	asklimit.cmd，它会自动定位同目录下的 .ps1，无需手动拼路径。

## 限制手段（组合使用，全部可还原）

1. **Job Object CPU 速率硬上限**：1 秒窗口内限制进程可用 CPU 比例，是压低占用的主力手段。由隐藏的守护进程持有 Job 句柄，因此进程即使被限速也照常存活。
2. **CPU 亲和性收紧**：默认只允许在 1 个逻辑核心上调度，进一步压缩并行度。
3. **基础优先级降级**：默认 Idle，让出调度权重给前台程序。
4. **EcoQoS 进程能效节流**：通过 ProcessPowerThrottling（ExecutionSpeed）让系统按能效策略调度该进程。
5. **IO 优先级 VeryLow**：降低磁盘访问优先级，间接减少 CPU 唤醒。

取消限制时执行 Restore，工具会先解除 Job 速率上限，再还原原有的亲和性掩码、优先级类，并关闭 EcoQoS / IO 降级。

## 本机实测结果（16 逻辑核心，测试进程为 CPU 满载单线程循环）

| 阶段 | 整机 CPU 占用 | 进程状态 |
|---|---|---|
| 限制前基线 | 6.25%（约 1 个核满载） | 正常运行 |
| CpuRate=1 限制后 | 0.93% - 1.06% | 正常运行，未崩溃 |
| Restore 还原后 | 5.76% - 6.17% | 正常运行 |

按 PID 与按进程名两条路径均已验证。

## 注意事项

- CpuRate 是整机百分比，不是单核百分比。16 核机器上取 1 约等于 0.16 个核；数值过小（如 0.05）会让进程活着但几乎不动。
- 进程运行速度会显著变慢，这是设计目标，不影响存活性。
- 工具不会结束、挂起或杀死目标进程，只做降速。
- 关键系统进程（svchost、lsass、dwm 等）默认拒绝处理，需显式加 -AllowCritical，不建议对系统进程使用。
- 受管状态记录在 %LOCALAPPDATA%\ProcessLimiter\pid_PID.json。若工具异常退出，执行一次 -Restore 即可还原。
- 重启电脑后 Job 上限自动失效（守护进程结束），但优先级、亲和性等已修改项仍在记录中，建议重启后执行一次 -Restore 清理残留记录。
*（内容由AI生成，仅供参考）*
