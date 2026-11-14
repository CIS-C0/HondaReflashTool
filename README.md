# HondaReflashTool (SH7058 / 37805-R42 edition)

> [!CAUTION]
> ## DISCLAIMER: USE AT YOUR OWN RISK, THE AUTHOR IS NOT RESPONSIBLE
> **This modified tool is shared for educational and research purposes only. The author accepts NO responsibility and
> NO liability for any damage, loss, injury, fine or legal consequence resulting from its use.** Reflashing an ECU can
> brick it and damage the vehicle; modifying a vehicle can be illegal where you live. Everything is provided "AS IS",
> with no warranty of any kind. Tested on one ECU (37805-R42-A240) and one adapter only. Not affiliated with Honda.
>
> **By using this tool you accept the full [DISCLAIMER](DISCLAIMER.md). If you do not accept it, do not use it.**

Open-source CAN bus J2534 reflash tool for Honda/Acura ECUs, based on
[bouletmarc/HondaReflashTool](https://github.com/bouletmarc/HondaReflashTool), with the fixes needed to flash a
2011 Honda Accord ECU **37805-R42-A240** (Renesas SH7058, 1 MB, Keihin) reliably with a low-cost **GODIAG J2534**
adapter.

The full project behind it (method with an AI agent, ECU knowledge base, firmware files, logs):
[CIS-C0/accord-k24z3-ecu-tuning](https://github.com/CIS-C0/accord-k24z3-ecu-tuning).

## What this version changes

| Area | Change |
|---|---|
| Transport | Flashing uses **software ISO-TP over a raw CAN channel** (`Class_FlashEngine.cs`). The GODIAG ISO 15765 channel hangs on multi-frame requests, which can leave an ECU erased. |
| Checksum | 1 MB SH7058: the byte at ROM 0x8400 makes 0x8000-0xFFFFF sum to **0 mod 256** (`Class_Checksums.cs`). The previous mod-255 rule was wrong for this ECU. |
| File checks | `FirmwareValidator`: rwd header and file checksum, start 0x8000 / size 0xF8000, CAN address, exactly one part number, supported versions, security key entry present. |
| Safety | Dry run (unlock only) while `FLASH_DRYRUN.txt` is next to the exe; battery voltage checked (refuses below 11.5 V); confirmation dialogs default to **No**; pin 12 programming voltage off unless `FLASH_PIN12.txt` exists. |
| Logs | Every CAN frame of each flash in `flash_logs\flash_<date>.log`. |
| Self test | Simulated ECU replaying the full UDS sequence, 52 checks: `FlashToolTest.exe --selftest <stock.gz> <stock.bin> <custom.rwd> <custom.bin> <log>` (exit code = failures). |
| Other | VIN read with a multi-frame request; checksum fixed before saving in the editor; startup purchase pop-up removed. |

Details: [FORK_NOTES.md](FORK_NOTES.md).

## Build

> [!WARNING]
> No prebuilt binary is included. Build from source: an exe from the upstream releases does **not** contain these
> changes.

No Visual Studio needed (.NET Framework 4.5):

```
MSBuild.exe FlashToolTest.csproj /t:Rebuild /p:Configuration=Debug /p:OutputPath=..\build\ /p:CscToolPath=<roslyn>\tasks\net472 /p:CscToolExe=csc.exe
```

MSBuild from the .NET Framework 4 folder, Roslyn from its compiler NuGet package. If the build folder lacks them, copy
`ECUS_KEYS.txt`, `Definitions/` and the other support files (from the repo root and `bin/Debug`) next to the built exe. Run the self test before anything else.

## Flash procedure used (37805-R42-A240)

1. Battery on a charger, everything electrical off, laptop on AC power, HDS and any other J2534 program closed.
2. Connect ECU: check the VIN and calibration ID.
3. Send a multi-frame request (e.g. `22 F1 90 F1 81 F1 8C F1 87`) and check it is answered.
4. Dry run with `FLASH_DRYRUN.txt` present: unlock must succeed, nothing is erased.
5. Remove `FLASH_DRYRUN.txt`, flash the `.rwd` (about 3 minutes), ignition off 10 s, start, read DTCs in all modules.

Keep the verified stock `.rwd.gz` of your ECU ready: the same unlock and download sequence works on an erased ECU
(bootloader), which is how a failed flash was recovered.

## How firmware files work

- **Unlock 0x27,0x01** (most 2007+ Honda/Acura): writes a firmware update file (`.rwd` / `.rwd.gz`), not a full `.bin`,
  and cannot read the ROM.
- **Unlock 0x27,0x41** (only the ECUs listed below): can also read the ROM and write a full `.bin`.
- `.rwd` files are partial, encrypted ROM images without the bootloader. The tool decrypts a `.rwd` (0x5A format) to
  a `.bin`, and builds a new `.rwd` from a modified `.bin`, which can then be flashed with unlock 0x27,0x01.
- Firmware update files come with Honda's HDS "J2534 Rewrite" software, or from
  [bouletmarc/HondaCalibFiles](https://github.com/bouletmarc/HondaCalibFiles). Use only the file that matches your
  ECU part number exactly.

## Features (from upstream)

| Status | Feature |
|---|---|
| Done | Read ECU ROM (unlock 0x27,0x41 ECUs only) |
| Done | Write ECU binary (`.bin`) |
| Done | Write ECU firmware (`.rwd`) |
| Done | Checksum for 1 MB `.bin` (SH7058; mod-256 rule in this version) |
| Done | Checksum for 2 MB `.bin` (SH72531 / MPC5554) and 4 MB `.bin` (MED17.9.3 / TC179X) |
| Not done | Checksum for 512 KB (SH7055), 1.5 MB (SH7059), 3 MB (MPC5556) |
| Done | Seed/key unlock 0x27,0x01 |
| Partial | Seed/key unlock 0x27,0x41 (listed ECUs only) |
| Not done | Seed/key unlock 0x27,0x03 and 0x27,0x05 |
| Done | `.rwd` to `.bin` and `.bin` to `.rwd` for 0x5A files (0x31 files: not done) |
| Done | Extract definitions and `.bin` files from FPM |
| Done | OBD2 scan tools, ROM table editor with definitions |
| Not done | Immobilizer tool |

## Adapters

| Adapter | Status |
|---|---|
| GODIAG J2534 (FW 1.14) | **Tested** with this version. Its ISO 15765 channel hangs on multi-frame requests; this version flashes over raw CAN instead. Replug the USB if it stops answering. |
| Others (GNA600, Mongoose, Tactrix OpenPort 2.0...) | Reported to work with the upstream tool; **not tested** with this version. |

## Unlock 0x27,0x41 ECUs (from upstream)

| Car | Years | Algorithm | Key 1 | Key 2 |
|---|---|---|---|---|
| Honda Civic (all?) | 2006-2010 | 0x01 | AE 0D 23 FF | 40 65 58 B3 |
| Honda Ridgeline | 2006-2013 | 0x04 | 16 A4 AB B0 | BF E8 5A 6D |
| Honda CR-V | 2007-2010 | 0x08 | 6D 75 32 AC | 9D 62 3B 64 |
| Acura RDX (in progress) | 2007-2012 | 0x1A | 67 E9 76 C1 | 78 3E 17 39 |
| Honda Freed (in progress) | 2011-2013 | 0x20 | 95 58 3E 2C | F3 96 B5 6F |

The key bytes can be found in the ECU ROM.

## Credits

Original tool by Bouletmarc (BMDevs): [bouletmarc/HondaReflashTool](https://github.com/bouletmarc/HondaReflashTool).
Credits listed in the tool: Nii-Saan (RomRaider), Greg Hogan, Kalisto2002, Dmitry. The upstream repository has no
license file; this repository only adds the changes described above.
