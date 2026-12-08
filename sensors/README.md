# btop4win-sensors

A small elevated companion that reads hardware sensors with
[LibreHardwareMonitorLib](https://github.com/LibreHardwareMonitor/LibreHardwareMonitor) and publishes them to a named
shared-memory block, so that btop4win can show motherboard temperatures, voltages and fan speeds **without running
elevated itself**.

```
  logon task (highest privileges)                     any unelevated process
 ┌──────────────────────────────┐   Global\btop4win-sensors   ┌───────────────────┐
 │ btop4win-sensors             │ ─────── shared memory ─────▶ │ btop4win          │
 │  LibreHardwareMonitorLib     │   values every --interval    │ btop4win-sensors  │
 │  PawnIO (Super I/O, SMBus)   │   + LHM report every 10 min  │   --dump          │
 └──────────────────────────────┘                              └───────────────────┘
```

## Why a separate process

Reading the Super I/O chip and SMBus needs the PawnIO driver and administrator rights. The `*-LHM` configurations of
btop4win load LibreHardwareMonitor in-process, which forces the whole terminal UI to run elevated. Here only the
publisher is elevated; the block is created with a DACL that gives read access to authenticated users and write access
to SYSTEM and Administrators only.

## Requirements

- Windows 10/11 x64, .NET 10 runtime.
- [PawnIO](https://pawnio.eu/) installed (LibreHardwareMonitor 0.9.5+ uses it instead of WinRing0).

## Build

```powershell
cd sensors
.\get-lhm.ps1          # fetches the pinned LibreHardwareMonitorLib package into .\packages (SHA-256 checked)
dotnet publish -c Release -o C:\portable\btop4win\sensors
```

The project builds against `LibreHardwareMonitorLib 0.9.7-f21.1`, a release of
[fernandoaugusto21/LibreHardwareMonitor](https://github.com/fernandoaugusto21/LibreHardwareMonitor/releases) that adds
board support still pending upstream. Switch `nuget.config`/the package version back to nuget.org once upstream ships it.

## Install

From an **elevated** PowerShell, once:

```powershell
.\install-task.ps1 -Exe C:\portable\btop4win\sensors\btop4win-sensors.exe   # registers and starts the logon task
.\install-task.ps1 -Uninstall                                                # removes it
```

## Use

```powershell
btop4win-sensors --dump | Out-String            # current block, no admin needed
btop4win-sensors --dump --report | Out-String   # plus the LibreHardwareMonitor report
```

`btop4win-sensors` is a windowless executable, so PowerShell does not wait for it unless its output is piped.

| Option | |
|---|---|
| `--interval <ms>` | publish period (default 1000, minimum 100) |
| `--log <file>` | log file (default `btop4win-sensors.log` next to the executable, restarted above 1 MB) |
| `--for <s>` | stop after `<s>` seconds (testing) |
| `--all` | also export sensors the board configuration hides by default |
| `--once` | one update, printed to stdout (needs admin) |
| `--dump [--report]` | read and print the block (no admin) |

Exit codes: `0` ok, `1` error, `2` block missing or stale, `3` another publisher is already running.

## Block format (layout v1)

| Offset | Type | Field |
|---|---|---|
| 0 | u32 | magic `BTSN` (`0x4E535442`) |
| 4 | u32 | layout version (`1`) |
| 8 | u64 | sequence; odd while the publisher writes |
| 16 | i64 | last update, FILETIME UTC |
| 24 | u32 | publisher interval, ms |
| 28 | u32 | publisher process id |
| 32 | u32 | values length, bytes |
| 36 | u32 | report length, bytes |
| 64 | | values, UTF-8 (512 KiB region) |
| 64 + 512 KiB | | report, UTF-8 (512 KiB region) |

Readers copy the header and data, then re-read the sequence; the copy is consistent only when both reads are equal and
even. Values are tab-separated lines compatible with the LHM-CppExport format btop4win already parses, plus a trailing
identifier column:

```
Hardware	Nuvoton NCT6799D	SuperIO	/lpc/nct6799d/0
+12V	Voltage	12.076	/lpc/nct6799d/0/voltage/4
CPU	Temperature	43	/lpc/nct6799d/0/temperature/22
CPU Fan	Fan	2406.417	/lpc/nct6799d/0/fan/1
```

Decimal separator is always `.`; a sensor without a reading has an empty value. Values are LibreHardwareMonitor's raw
ones: `Data` and `SmallData` are in **bytes** (LibreHardwareMonitor #2533; released versions up to 0.9.6 and the
LHM-CppExport DLL use GB/MB instead).
