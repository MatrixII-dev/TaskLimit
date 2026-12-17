# ProcessLimiter / TaskLimit Usage Guide

Keep a specified process's CPU usage as low as possible on Windows while ensuring it stays alive and is never killed. Targets can be selected by image name or PID; limits can be removed and original settings restored.

## Requirements

- Windows 10 1809+ / Windows 11, Windows PowerShell 5.1 (built in, no modules needed)
- No admin rights required for your own processes; administrator privileges needed for system processes or other users' processes
- Single-file tool: copy ProcessLimiter.ps1 or tasklimit.cmd to use on any machine

## Quick Start (taskkill-style, CMD/PowerShell)

```powershell
:: Call the .ps1 directly from PowerShell
powershell -ExecutionPolicy Bypass -File .\ProcessLimiter.ps1 -Im notepad

:: Or use the cmd wrapper in the same folder (recommended for CMD)
tasklimit.cmd -Im notepad
```

```powershell
:: Limit by PID, cap at 0.5%
tasklimit.cmd -Pid 1234 -CpuRate 0.5

:: View managed processes and live usage
tasklimit.cmd -Status

:: Remove limits and restore (by name)
tasklimit.cmd -Restore -Im notepad

:: Remove limits for all managed processes
tasklimit.cmd -Restore
```

## Parameter Reference

| Short | Long | Description | Default |
|---|---|---|---|
| -Im | -Image | Target image name | — |
| -Pid | -ProcessId | Target PID | — |
| -CpuRate | — | Job Object CPU hard cap, percent of whole machine, 0.01–100 | 1 |
| -Affinity | — | one = pin to 1 logical core / half = pin to half the cores / none = leave unchanged | one |
| -Priority | — | Priority class after limiting: Idle / BelowNormal / Normal | Idle |
| -NoEcoQos | — | Do not apply EcoQoS power throttling | Off (applied by default) |
| -NoLowIo | — | Do not lower IO priority | Off (lowered by default) |
| -NoJobCap | — | Do not use the Job Object hard cap (soft measures only) | Off (used by default) |
| -AllowCritical | — | Allow handling critical system processes (refused by default) | Off |
| -Status | — | Show managed processes and current usage | — |
| -Restore | -Remove | Remove limits and restore | — |

## Two Ways to Invoke

Both are fully equivalent with identical parameters; pick whichever you prefer:

| Method | Example |
|---|---|
| **Direct PowerShell** | .\ProcessLimiter.ps1 -Im notepad |
| **CMD wrapper** | tasklimit.cmd -Im notepad |

Both run the same underlying script and accept the same arguments. In CMD or batch environments, tasklimit.cmd is recommended—it locates the .ps1 in the same directory automatically, so you don't have to build the path yourself.

## Limiting Mechanisms (combined, all reversible)

1. **Job Object CPU rate hard cap**: limits the process's usable CPU share within a 1-second window—the primary lever for driving usage down. A hidden guard process holds the Job handle, so the process keeps running normally even while throttled.
2. **CPU affinity tightening**: by default the process may only be scheduled on 1 logical core, further reducing parallelism.
3. **Base priority reduction**: Idle by default, yielding scheduling weight to foreground programs.
4. **EcoQoS power throttling**: via ProcessPowerThrottling (ExecutionSpeed), letting the system schedule the process under energy-efficiency policy.
5. **IO priority VeryLow**: lowers disk access priority, indirectly reducing CPU wakeups.

On Restore, the tool first lifts the Job rate cap, then restores the original affinity mask and priority class, and turns off EcoQoS / IO downgrades.

## Measured Results (16 logical cores, test process was a single-threaded CPU-saturating loop)

| Stage | Whole-machine CPU usage | Process state |
|---|---|---|
| Baseline before limiting | 6.25% (~1 core saturated) | Running normally |
| After limiting with CpuRate=1 | 0.93% – 1.06% | Running normally, no crash |
| After Restore | 5.76% – 6.17% | Running normally |

Both the PID path and the image-name path were verified.

## Notes

- CpuRate is a percentage of the whole machine, not of a single core. On a 16-core machine, 1 ≈ 0.16 of a core; very small values (e.g. 0.05) leave the process alive but barely moving.
- The process runs significantly slower—that is the design goal and does not affect survivability.
- The tool never ends, suspends, or kills the target process; it only slows it down.
- Critical system processes (svchost, lsass, dwm, etc.) are refused by default; they require an explicit -AllowCritical and are not recommended.
- Managed state is recorded in %LOCALAPPDATA%\ProcessLimiter\pid_PID.json. If the tool exits abnormally, run -Restore once to revert.
- After a reboot, the Job cap expires automatically (the guard process ends), but modified priority, affinity, etc. remain in the records—run -Restore once after rebooting to clean up leftovers.
