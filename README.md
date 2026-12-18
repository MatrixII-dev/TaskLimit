# TaskLimit

> A C# command-line tool for Windows that throttles a target process's CPU usage to near zero while keeping it alive.

TaskLimit combines **Job Object CPU hard cap, EcoQoS power throttling, IO priority demotion, CPU affinity binding, and process priority reduction** to push a target process into an almost "frozen" state without terminating it. The command-line syntax deliberately mirrors `taskkill`, so it can be used as a drop-in replacement or alongside it.

> ⚠️ This tool modifies the runtime state of target processes. Do not use it on critical system processes (blocked by default).

---
[Video](https://www.bilibili.com/video/BV1DvmZznEDH/)
## Features

- 🎯 **Layered throttling**: Job Object hard cap + EcoQoS + IO priority + affinity + priority, applied in sequence.
- 🧊 **Throttle, never kill**: The target process stays alive — ideal for background keep-alive or temporarily yielding resources.
- 🔁 **Reversible**: All changes are recorded in local state files and can be restored with a single command.
- 🖥️ **taskkill-compatible syntax**: `/F`, `/IM`, `/PID`, `/T` work as expected.
- 🛡️ **Critical process protection**: Refuses to touch `lsass`, `csrss`, `svchost`, etc. by default.
- 🌐 **Wildcard matching**: `/IM chrome*` hits multiple processes at once.
- 📝 **Correct Chinese output**: Auto-detects console code page; uses UTF-8 when redirected.
- 🧹 **Detached guard process**: Does not block the calling shell, safe to invoke from scripts.

---

## Requirements

- Windows 10 / Windows 11
- .NET Framework 4.x or a compatible .NET runtime
- **Administrator privileges** required for system-level or high-privilege processes

---

## Build

If only `tasklimit.cs` is present, compile directly with `csc`:

```bat
csc /optimize+ /out:tasklimit.exe tasklimit.cs
```

Or create a console project with the .NET SDK and build:

```bat
dotnet build -c Release
```

---

## Usage

### Show help

```bat
tasklimit /?
```

### Throttle a process

```bat
tasklimit /F /IM notepad.exe
tasklimit /PID 1234 /CPU 0.5
tasklimit /IM chrome.exe /AFFINITY one /PRIORITY idle
```

### Restore

```bat
tasklimit /R /IM notepad.exe
tasklimit /R /PID 1234
tasklimit /R
```

Without `/IM` or `/PID`, `/R` restores **all** managed processes.

### Check status

```bat
tasklimit /STATUS
```

---

## Parameters

| Parameter | Description |
| --- | --- |
| `/IM <name>` | Target image name, with or without `.exe`; supports `*` and `?` wildcards |
| `/PID <n>` | Target process ID; takes precedence over `/IM` |
| `/F` | Force (taskkill-compatible, optional; this tool always applies maximum throttling) |
| `/CPU <n>` | Job Object CPU hard cap as a percentage of total machine CPU, `0.01-100`, default `1` |
| `/AFFINITY` | `one` (default) \| `half` \| `none` |
| `/PRIORITY` | `idle` (default) \| `below` \| `normal` |
| `/NOJOB` | Skip the Job Object hard cap |
| `/NOECOQOS` | Skip EcoQoS power throttling |
| `/NOLOWIO` | Skip IO priority demotion |
| `/ALLOWCRITICAL` | Allow operating on critical system processes (denied by default) |
| `/R` | Restore (aliases: `/RESTORE`, `/UNDO`, `/REMOVE`) |
| `/STATUS` | Show managed processes and current usage (alias: `/LIST`) |
| `/?` | Show help |

---

## How It Works

For each target process, TaskLimit applies the following measures in order. Any failure is logged as a warning but does not abort the whole operation:

1. **CPU affinity binding**: Bind the process to a single logical core or half of them (`/AFFINITY`).
2. **Priority reduction**: Lower to `IDLE_PRIORITY_CLASS` by default (`/PRIORITY`).
3. **EcoQoS throttling**: Enable power throttling via `SetProcessInformation`.
4. **IO priority demotion**: Set to `VeryLow` via `NtSetInformationProcess`.
5. **Job Object CPU hard cap**: A separate guard process holds the Job handle and enforces the cap specified by `/CPU`.

Step 5 requires a **guard process** to keep the Job handle alive. The main program therefore spawns another instance of itself in `/_guard` mode, communicating through a state file and a stop file.

---

## State & Restore

- State files are stored at `%LOCALAPPDATA%\TaskLimit\pid_<PID>.json`.
- Each record contains: original priority, original affinity, applied parameters, guard PID, stop file path, timestamp, etc.
- `/R` first signals the guard process to exit (releasing the Job cap), then restores affinity, priority, EcoQoS, and IO priority one by one, and finally deletes the state file.
- If the target process has already exited, `/R` simply cleans up the record.

---

## Critical Process Protection

The following processes are refused unless `/ALLOWCRITICAL` is explicitly passed:

```
system, idle, registry, memcompression, smss, csrss, wininit, winlogon,
services, lsass, lsaiso, dwm, svchost, sihost, fontdrvhost, audiodg
```

> Using `/ALLOWCRITICAL` on these processes is strongly discouraged — it may cause system instability or even a blue screen.

---

## Sample Output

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

> Note: console messages are currently in Chinese; the sample above shows the raw output format.

---

## Caveats

1. **Administrator privileges needed** when the target runs at higher privilege, is a system process, or lives in another session.
2. **Job Object limits**: If the target is already inside another non-nestable Job, attaching may fail; other measures still apply.
3. **Re-applying**: Running throttle again on the same process stops the previous guard first, preventing stacked Job caps and missed restores.
4. **Lost after restart**: Throttling disappears when the process restarts; stale state files can be cleaned with `/R`.
5. **Don't abuse it**: Long-term throttling of critical business processes may trigger timeouts or watchdog restarts.

---

## FAQ

### "No running tasks match the specified criteria"?

Check the image name spelling (`.exe` is optional), or use `/PID` instead. Exit code is `128`.

### "Unable to open process"?

Usually insufficient privileges. Re-run from an elevated terminal.

### CPU usage isn't exactly 0 after throttling?

The Job Object hard cap is a **percentage of total machine CPU**, and OS scheduling has granularity. `/CPU 0.01` is already the practical minimum; small fluctuations are expected.

### What is the guard process? Can I kill it manually?

The guard process is a TaskLimit instance launched in `/_guard` mode that holds the Job handle. Killing it releases the Job cap, but the state file remains — prefer `/R` for a clean restore.

---

## License

See the `LICENSE` file in the repository root.
