# Fork notes: SH7058 (37805-R42) flashing fixes

> [!CAUTION]
> ## DISCLAIMER: USE AT YOUR OWN RISK, THE AUTHOR IS NOT RESPONSIBLE
> **This modified tool is shared for educational and research purposes only. The author accepts NO responsibility and
> NO liability for any damage, loss, injury, fine or legal consequence resulting from its use.** Reflashing an ECU can
> brick it and damage the vehicle; modifying a vehicle can be illegal where you live. Everything is provided "AS IS",
> with no warranty of any kind. Tested on one ECU (37805-R42-A240) and one adapter only. Not affiliated with Honda.
>
> **By using this tool you accept the full [DISCLAIMER](DISCLAIMER.md). If you do not accept it, do not use it.**

This fork of [bouletmarc/HondaReflashTool](https://github.com/bouletmarc/HondaReflashTool) holds the changes made to
flash a 2011 Honda Accord ECU 37805-R42-A240 (Renesas SH7058, 1 MB, Keihin) with a GODIAG J2534 adapter. The whole
project (method, knowledge base, firmware files, logs): **[CIS-C0/accord-k24z3-ecu-tuning](https://github.com/CIS-C0/accord-k24z3-ecu-tuning)**.

Tested on one car and one adapter only. Use at your own risk.

## Changes

| File | Change |
|---|---|
| `Class_FlashEngine.cs` (new) | Flash engine with **software ISO-TP over a raw CAN channel** (`J2534RawTransport`). The GODIAG ISO 15765 channel hangs on any multi-frame request, which left an ECU erased. Raw CAN pass filter uses `TxFlags = CAN_29BIT_ID`. Also `FirmwareValidator`: rwd header, file checksum, start 0x8000 / size 0xF8000, CAN address, exactly one part number, supported versions, `ECUS_KEYS.txt` entry. |
| `Class_FlashSelfTest.cs` (new) | Simulated ECU replaying the real UDS sequence (session, seed/key, erase, request download, 496 transfer blocks, exit, dependency check) plus file checks: 52 tests. Run: `FlashToolTest.exe --selftest <stock.gz> <stock.bin> <custom.rwd> <custom.bin> <log>` (exit code = number of failures). |
| `Class_Checksums.cs` | 1 MB SH7058: the byte at ROM 0x8400 makes the firmware area 0x8000-0xFFFFF sum to **0 mod 256** (proven on the A240 and A220 stock files). The previous mod-255 rule was wrong for this ECU. |
| `ClassEditor.cs` | Checksum fixed before saving. |
| `GForm_Main.cs` | Flash through the new engine; VIN read with a multi-frame request; dry run while `FLASH_DRYRUN.txt` exists next to the exe; pin 12 programming voltage only with `FLASH_PIN12.txt`; battery voltage checks (refuses below 11.5 V); per-flash log of every CAN frame in `flash_logs\`; standard Windows MessageBox for flash confirmations (default = No). |
| `Class_Cypher.cs` | `GetKey41`: one key set per algorithm byte for all 37 level 0x41 algorithms found in Honda's rewrite files (see README). Fixes the upstream rotate counts for 0x1A (RDX) and 0x20 (Freed) and the missing adder for 0x08 (CR-V). Checked against the KeiFlash key code on 148 seeds and against the key a real 37805-RK2 accepted. |
| `GForm_Main.cs` (27 42) | The level 0x41 key is sent as `27 42 K3 K2 K1 K0 alg`; upstream sent two key bytes then the algorithm. |
| `Class_Startup.cs` | `--selftest` command line entry. |
| `FlashToolTest.csproj` | New files added. |

## Build (no Visual Studio)

```
MSBuild.exe FlashToolTest.csproj /t:Rebuild /p:Configuration=Debug /p:OutputPath=..\build\ /p:CscToolPath=<roslyn>\tasks\net472 /p:CscToolExe=csc.exe
```

MSBuild from the .NET Framework 4 folder, Roslyn from its compiler NuGet package.

## Protocol accepted by 37805-R42-A240

`10 03` -> `27 01` seed / `27 02` key (low byte first) -> `10 02` -> `31 01 FF 00` erase -> `2E F1 01` firmware keys ->
`34 00 44 00 00 80 00 00 0F 80 00` -> 496 x `36` (0x800 bytes) -> `37` -> `31 01 FF 01`. CAN 500 kbit/s, 29-bit IDs
`18DA10F1` / `18DAF110`. Details and evidence in the project repository's `docs/KNOWLEDGE.md`.

The upstream project has no license file; this fork only adds the changes above.
